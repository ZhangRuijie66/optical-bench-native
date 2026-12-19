#!/usr/bin/env python3
"""追加模式：把若干 Thorlabs 官方 STEP 模型转换并追加进现有的模型包。

依赖：cadquery-ocp (OCP) + numpy。系统 Python 3.11 已具备。
用法：
    python append_models.py --pack <models.json 路径> --steps <STEP 目录> --config <参数 JSON> [--out <输出目录>]

行为：
  * 读入 --pack 指向的 models.json 及同目录的 models.bin（输入包只读）；
  * 网格化 / 归一化 / 编码（float32 顶点、int8 法线、uint16/uint32 索引、体积为负则同时翻转）
    与仓库 tools/thorlabs/convert_step_models.py 是同一套实现（几何函数逐字拷贝自该脚本）；
  * 既有模型的 JSON 条目逐字段原样保留，既有 bin 字节（输入 bin 的整个前缀）原样保留；
  * 新模型的数据只追加到 bin 末尾（4 字节对齐），JSON 中追加新条目并更新 totalTris / generated；
  * 写出前对“待写出的字节”做严格自检：重新解析输出，逐字段 / 逐字节比对输入；
    任何一条不满足即抛错退出，不创建、不覆盖任何输出文件；
  * --out 缺省时原地更新 --pack 所在目录（先写同目录临时文件并复核，再原子替换；
    先换 bin 再换 json——即使中途掉电，旧 json + 新 bin 的前缀仍是自洽的旧包）。
"""
from __future__ import annotations

import argparse
import copy
import hashlib
import json
import math
import os
import sys
import tempfile
import time
from pathlib import Path
from typing import Any

import numpy as np

from OCP.STEPControl import STEPControl_Reader
from OCP.IFSelect import IFSelect_RetDone
from OCP.BRepMesh import BRepMesh_IncrementalMesh
from OCP.TopExp import TopExp_Explorer
from OCP.TopAbs import TopAbs_FACE, TopAbs_REVERSED
from OCP.TopoDS import TopoDS
from OCP.BRep import BRep_Tool
from OCP.TopLoc import TopLoc_Location

for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding='utf-8', errors='replace')
    except Exception:  # noqa: BLE001
        pass

# models.json 每个条目的字段（顺序即写出顺序，与全量转换脚本 emit() 完全一致）
FIELDS = ("part", "file", "material", "verts", "tris", "idx16", "pos", "nrm", "idx", "bbox", "volume")
REQUIRED_CFG = ("file", "part", "material", "lin", "ang", "origin_raw", "rot_rows")
OPTIONAL_CFG = ("axis", "notes")


class PackError(RuntimeError):
    """输入不合法、网格化失败或自检不通过。抛出时保证尚未写出任何输出文件。"""


# ---------------------------------------------------------------------------
# 以下 5 个函数（load_shape / mesh_shape / extract_mesh / signed_volume / make_affine）
# 逐字拷贝自仓库 tools/thorlabs/convert_step_models.py，保证与既有 47 个模型是同一套网格化与数值口径。
# ---------------------------------------------------------------------------
def load_shape(path):
    r = STEPControl_Reader()
    st = r.ReadFile(path)
    if st != IFSelect_RetDone:
        raise RuntimeError(f'STEP 读取失败 {st}: {path}')
    r.TransferRoots()
    return r.OneShape()


def mesh_shape(shape, lin_defl, ang_defl):
    BRepMesh_IncrementalMesh(shape, lin_defl, False, ang_defl, True)
    all_pos, all_nrm, all_idx = [], [], []
    base = 0
    exp = TopExp_Explorer(shape, TopAbs_FACE)
    while exp.More():
        face = TopoDS.Face_s(exp.Current())
        loc = TopLoc_Location()
        tri = BRep_Tool.Triangulation_s(face, loc)
        if tri is None or tri.NbTriangles() == 0:
            exp.Next()
            continue
        trsf = loc.Transformation()
        n = tri.NbNodes()
        pts = np.empty((n, 3), dtype=np.float64)
        for i in range(1, n + 1):
            p = tri.Node(i).Transformed(trsf)
            pts[i - 1] = (p.X(), p.Y(), p.Z())
        rev = face.Orientation() == TopAbs_REVERSED
        tris = np.empty((tri.NbTriangles(), 3), dtype=np.int64)
        for k in range(1, tri.NbTriangles() + 1):
            a, b, c = tri.Triangle(k).Get()
            tris[k - 1] = (a - 1, c - 1, b - 1) if rev else (a - 1, b - 1, c - 1)
        used = np.unique(tris)
        remap = -np.ones(n, dtype=np.int64)
        remap[used] = np.arange(len(used))
        tris = remap[tris]
        p = pts[used]
        v0, v1, v2 = p[tris[:, 0]], p[tris[:, 1]], p[tris[:, 2]]
        fn = np.cross(v1 - v0, v2 - v0)
        vn = np.zeros_like(p)
        for c in range(3):
            np.add.at(vn, tris[:, c], fn)
        ln = np.linalg.norm(vn, axis=1, keepdims=True)
        ln[ln < 1e-12] = 1.0
        vn /= ln
        all_pos.append(p.astype(np.float32))
        all_nrm.append(vn.astype(np.float32))
        all_idx.append((tris + base).astype(np.uint32))
        base += len(p)
        exp.Next()
    pos = np.concatenate(all_pos)
    nrm = np.concatenate(all_nrm)
    idx = np.concatenate(all_idx)
    return pos, nrm, idx


def extract_mesh(path, lin_defl, ang_defl):
    return mesh_shape(load_shape(path), lin_defl, ang_defl)


def signed_volume(pos, idx):
    v0 = pos[idx[:, 0]].astype(np.float64)
    v1 = pos[idx[:, 1]].astype(np.float64)
    v2 = pos[idx[:, 2]].astype(np.float64)
    return float(np.einsum('ij,ij->i', v0, np.cross(v1, v2)).sum() / 6.0)


def make_affine(R, t):
    R = np.asarray(R, dtype=np.float64)
    t = np.asarray(t, dtype=np.float64)
    assert abs(np.linalg.det(R) - 1.0) < 1e-6, f'R 非旋转矩阵 det={np.linalg.det(R)}'

    def apply(pos, nrm):
        p = pos.astype(np.float64) @ R.T + t
        n = nrm.astype(np.float64) @ R.T
        ln = np.linalg.norm(n, axis=1, keepdims=True)
        ln[ln < 1e-12] = 1.0
        n = n / ln
        return p.astype(np.float32), n.astype(np.float32)

    return apply


# ---------------------------------------------------------------------------
# 小工具：类型严格比较 / 严格 JSON 读取
# ---------------------------------------------------------------------------
def _is_int(x: Any) -> bool:
    return type(x) is int


def _is_num(x: Any) -> bool:
    return type(x) in (int, float) and math.isfinite(float(x))


def _is_str(x: Any) -> bool:
    return type(x) is str


def strict_equal(a: Any, b: Any) -> bool:
    """类型 + 值都相同才算相同（True 与 1、1 与 1.0 均视为不同）。"""
    if type(a) is not type(b):
        return False
    if isinstance(a, dict):
        if list(a.keys()) != list(b.keys()):
            return False
        return all(strict_equal(a[k], b[k]) for k in a)
    if isinstance(a, (list, tuple)):
        return len(a) == len(b) and all(strict_equal(x, y) for x, y in zip(a, b))
    if isinstance(a, float) and math.isnan(a):
        return math.isnan(b)
    return a == b


def _no_dup_pairs(pairs):
    d = {}
    for k, v in pairs:
        if k in d:
            raise PackError(f'JSON 中存在重复键: {k!r}')
        d[k] = v
    return d


def load_json_strict(path: Path, what: str) -> Any:
    try:
        text = Path(path).read_text(encoding='utf-8-sig')
    except OSError as e:
        raise PackError(f'无法读取{what} {path}: {e}') from e
    try:
        return json.loads(text, object_pairs_hook=_no_dup_pairs)
    except PackError:
        raise
    except Exception as e:  # noqa: BLE001
        raise PackError(f'{what} 不是合法 JSON {path}: {e}') from e


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


# ---------------------------------------------------------------------------
# 输入校验
# ---------------------------------------------------------------------------
def validate_input_meta(meta: Any, bin_len: int) -> None:
    if not isinstance(meta, dict):
        raise PackError('输入 models.json 顶层必须是对象')
    for f in ('source', 'generated', 'totalTris', 'models'):
        if f not in meta:
            raise PackError(f'输入 models.json 缺少顶层字段 {f}')
    if not _is_str(meta['source']) or not _is_str(meta['generated']):
        raise PackError('输入 models.json 的 source/generated 必须是字符串')
    if not _is_int(meta['totalTris']) or meta['totalTris'] < 0:
        raise PackError('输入 models.json 的 totalTris 必须是非负整数')
    models = meta['models']
    if not isinstance(models, dict):
        raise PackError('输入 models.json 的 models 必须是对象')
    sum_tris = 0
    for key, e in models.items():
        if not _is_str(key) or not key:
            raise PackError('输入 models.json 存在空/非字符串 key')
        if not isinstance(e, dict):
            raise PackError(f'输入条目 {key} 不是对象')
        missing = [f for f in FIELDS if f not in e]
        if missing:
            raise PackError(f'输入条目 {key} 缺少字段 {missing}')
        for f in ('part', 'file', 'material'):
            if not _is_str(e[f]) or not e[f]:
                raise PackError(f'输入条目 {key} 的 {f} 必须是非空字符串')
        for f in ('verts', 'tris', 'pos', 'nrm', 'idx'):
            if not _is_int(e[f]):
                raise PackError(f'输入条目 {key} 的 {f} 必须是整数，实际 {e[f]!r}')
        if not (e['verts'] > 0 and e['tris'] > 0):
            raise PackError(f'输入条目 {key} 的 verts/tris 必须为正')
        if type(e['idx16']) is not bool:
            raise PackError(f'输入条目 {key} 的 idx16 必须是布尔值')
        if not isinstance(e['bbox'], list) or len(e['bbox']) != 6 or not all(_is_num(x) for x in e['bbox']):
            raise PackError(f'输入条目 {key} 的 bbox 必须是 6 个有限数值')
        if not _is_num(e['volume']) or e['volume'] <= 0:
            raise PackError(f'输入条目 {key} 的 volume 必须是正的有限数值')
        # 段区间必须落在输入 bin 内、4 字节对齐
        v, t, is16 = e['verts'], e['tris'], e['idx16']
        segs = (
            ('pos', e['pos'], v * 12),
            ('nrm', e['nrm'], v * 3),
            ('idx', e['idx'], t * 3 * (2 if is16 else 4)),
        )
        for name, off, size in segs:
            if off % 4 != 0:
                raise PackError(f'输入条目 {key} 的 {name} 偏移 {off} 未按 4 字节对齐')
            if off < 0 or off + size > bin_len:
                raise PackError(f'输入条目 {key} 的 {name} 区间 [{off},{off + size}) 越出输入 bin（{bin_len} 字节）')
        sum_tris += t
    if sum_tris != meta['totalTris']:
        raise PackError(f"输入包不一致：totalTris={meta['totalTris']} ≠ Σtris={sum_tris}")


def validate_config(cfg: Any, existing: dict) -> dict:
    if not isinstance(cfg, dict) or not cfg:
        raise PackError('--config 必须是非空 JSON 对象（键 = 新模型 key）')
    out = {}
    for key, val in cfg.items():
        if not _is_str(key) or not key.strip():
            raise PackError(f'config 中存在非法模型 key: {key!r}')
        if key in existing:
            raise PackError(f'config 的 key {key!r} 已存在于模型包中：追加模式只允许新增，不会覆盖既有条目')
        if not isinstance(val, dict):
            raise PackError(f'config[{key}] 必须是对象')
        missing = [f for f in REQUIRED_CFG if f not in val]
        if missing:
            raise PackError(f'config[{key}] 缺少必填字段 {missing}')
        unknown = [f for f in val if f not in REQUIRED_CFG and f not in OPTIONAL_CFG]
        if unknown:
            raise PackError(f'config[{key}] 含未知字段 {unknown}（允许 {list(REQUIRED_CFG + OPTIONAL_CFG)}）')
        c = {}
        for f in ('file', 'part', 'material'):
            if not _is_str(val[f]) or not val[f].strip():
                raise PackError(f'config[{key}].{f} 必须是非空字符串')
            c[f] = val[f]
        if val['file'] != os.path.basename(val['file']) or val['file'] in ('.', '..'):
            raise PackError(f'config[{key}].file 必须是 --steps 目录下的文件名（不能含路径）: {val["file"]!r}')
        for f in ('lin', 'ang'):
            if not _is_num(val[f]) or float(val[f]) <= 0:
                raise PackError(f'config[{key}].{f} 必须是正有限数值，实际 {val[f]!r}')
            c[f] = float(val[f])
        o = val['origin_raw']
        if not isinstance(o, list) or len(o) != 3 or not all(_is_num(x) for x in o):
            raise PackError(f'config[{key}].origin_raw 必须是 3 个有限数值的数组')
        c['origin_raw'] = [float(x) for x in o]
        rr = val['rot_rows']
        if (not isinstance(rr, list) or len(rr) != 3
                or not all(isinstance(row, list) and len(row) == 3 and all(_is_num(x) for x in row) for row in rr)):
            raise PackError(f'config[{key}].rot_rows 必须是 3×3 数值矩阵（行数组）')
        R = np.asarray(rr, dtype=np.float64)
        if np.max(np.abs(R @ R.T - np.eye(3))) > 1e-6:
            raise PackError(f'config[{key}].rot_rows 不是正交矩阵：R·Rᵀ 偏离单位阵 {np.max(np.abs(R @ R.T - np.eye(3))):.3g}')
        det = float(np.linalg.det(R))
        if abs(det - 1.0) > 1e-6:
            raise PackError(f'config[{key}].rot_rows 必须是 det=+1 的纯旋转（当前 det={det:.9g}）')
        c['rot_rows'] = [[float(x) for x in row] for row in rr]
        if 'axis' in val:
            if not _is_str(val['axis']) or val['axis'].upper() not in ('X', 'Y', 'Z'):
                raise PackError(f'config[{key}].axis 仅接受 "X"/"Y"/"Z"，实际 {val["axis"]!r}')
            c['axis'] = val['axis']
        if 'notes' in val:
            if not _is_str(val['notes']):
                raise PackError(f'config[{key}].notes 必须是字符串')
            c['notes'] = val['notes']
        out[key] = c
    return out


# ---------------------------------------------------------------------------
# 归一化与编码（与 convert_step_models.py 的 normalize_spec(R 分支) / emit() 同口径）
# ---------------------------------------------------------------------------
def normalize_rigid(pos, nrm, idx, rot_rows, origin_raw):
    """app = R · (raw − origin_raw)。等价于 make_affine(R, t=−R·origin_raw)。"""
    R = np.asarray(rot_rows, dtype=np.float64)
    origin = np.asarray(origin_raw, dtype=np.float64)
    t = -(R @ origin)
    apply = make_affine(R, t)
    pos, nrm = apply(pos.astype(np.float64), nrm.astype(np.float64))
    pos = np.asarray(pos, dtype=np.float32)
    nrm = np.asarray(nrm, dtype=np.float32)
    vol = signed_volume(pos, idx)
    if vol < 0:
        idx = idx[:, [0, 2, 1]].copy()
        nrm = -nrm
        vol = -vol
    return pos, nrm, idx, vol


def encode_entry(blob: bytearray, cfg: dict, pos, nrm, idx, vol):
    """把新模型编码后追加到 blob 末尾，返回 (JSON 条目, 三段原始字节)。

    JSON 条目字段与顺序同全量脚本 emit()；三段字节留给写出前自检逐字节比对。
    """
    vcount = len(pos)
    use16 = vcount < 65536
    idx_arr = idx.astype(np.uint16) if use16 else idx.astype(np.uint32)
    n8 = np.clip(np.round(nrm * 127.0), -127, 127).astype(np.int8)
    pos_bytes = pos.astype('<f4').tobytes()
    nrm_bytes = n8.tobytes()
    idx_bytes = idx_arr.astype('<u2' if use16 else '<u4').tobytes()
    while len(blob) % 4:
        blob.append(0)
    off_pos = len(blob)
    blob.extend(pos_bytes)
    off_nrm = len(blob)
    blob.extend(nrm_bytes)
    while len(blob) % 4:
        blob.append(0)
    off_idx = len(blob)
    blob.extend(idx_bytes)
    bbox = [float(x) for x in pos.min(0)] + [float(x) for x in pos.max(0)]
    entry = dict(
        part=cfg['part'], file=cfg['file'], material=cfg['material'], verts=int(vcount), tris=int(len(idx)),
        idx16=bool(use16), pos=int(off_pos), nrm=int(off_nrm), idx=int(off_idx),
        bbox=[round(x, 3) for x in bbox], volume=round(float(vol), 1),
    )
    segments = {'pos': pos_bytes, 'nrm': nrm_bytes, 'idx': idx_bytes}
    return entry, segments


# ---------------------------------------------------------------------------
# 严格自检：只读输入/输出字节，不信任中间状态
# ---------------------------------------------------------------------------
def run_self_check(in_meta: dict, in_blob: bytes, out_meta: Any, out_blob: bytes, new_keys: list,
                   expected_segments: dict | None = None) -> dict:
    """逐项验证；任何不满足抛 PackError。返回可打印的统计。

    expected_segments（可选）：{key: {'pos': bytes, 'nrm': bytes, 'idx': bytes}}，
    本次网格化/编码算出的期望字节；给出时要求输出 bin 中新模型三段与它逐字节相同。
    """
    def need(cond, msg):
        if not cond:
            raise PackError('自检失败: ' + msg)

    old_models = in_meta['models']
    old_keys = list(old_models.keys())
    need(isinstance(out_meta, dict), '输出 JSON 顶层不是对象')
    out_models = out_meta.get('models')
    need(isinstance(out_models, dict), '输出 JSON 缺少 models 对象')

    # ① 模型总数与 key 顺序
    need(len(out_models) == len(old_models) + len(new_keys),
         f'模型总数 {len(out_models)} ≠ 既有 {len(old_models)} + 新增 {len(new_keys)}')
    need(list(out_models.keys()) == old_keys + list(new_keys), '输出 key 顺序不是「既有 key 原序 + 新增 key」')
    need(len(set(new_keys)) == len(new_keys), '新增 key 有重复')

    # 顶层字段：source 等其他字段不得变化；totalTris 必须等于 既有 + 新增
    for k, v in in_meta.items():
        if k not in ('generated', 'totalTris', 'models'):
            need(k in out_meta and strict_equal(out_meta[k], v), f'顶层字段 {k} 被改动')
    for k in out_meta:
        need(k in in_meta or k in ('generated', 'totalTris', 'models'), f'输出出现非预期顶层字段 {k}')
    need(_is_str(out_meta.get('generated')), '输出 generated 不是字符串')
    need(_is_int(out_meta.get('totalTris')), '输出 totalTris 不是整数')
    new_tris = sum(out_models[k]['tris'] for k in new_keys)
    need(out_meta['totalTris'] == in_meta['totalTris'] + new_tris,
         f"totalTris={out_meta['totalTris']} ≠ 既有 {in_meta['totalTris']} + 新增 {new_tris}")
    need(out_meta['totalTris'] == sum(e['tris'] for e in out_models.values()), 'totalTris ≠ Σ 全部条目 tris')

    # ② 既有条目逐字段（含类型）完全一致
    for key in old_keys:
        a, b = old_models[key], out_models[key]
        need(isinstance(b, dict), f'既有条目 {key} 在输出中不是对象')
        need(list(b.keys()) == list(a.keys()), f'既有条目 {key} 的字段集合/顺序被改动')
        for f in a:
            need(strict_equal(b[f], a[f]), f'既有条目 {key}.{f} 被改动: {a[f]!r} → {b[f]!r}')

    # 新条目 schema
    for key in new_keys:
        b = out_models[key]
        need(isinstance(b, dict) and list(b.keys()) == list(FIELDS), f'新条目 {key} 字段/顺序不符合 schema {FIELDS}')
        for f in ('part', 'file', 'material'):
            need(_is_str(b[f]) and b[f] != '', f'新条目 {key}.{f} 必须是非空字符串')
        for f in ('verts', 'tris', 'pos', 'nrm', 'idx'):
            need(_is_int(b[f]), f'新条目 {key}.{f} 必须是整数')
        need(type(b['idx16']) is bool, f'新条目 {key}.idx16 必须是布尔值')
        need(isinstance(b['bbox'], list) and len(b['bbox']) == 6 and all(type(x) is float for x in b['bbox']),
             f'新条目 {key}.bbox 必须是 6 个浮点数')
        need(type(b['volume']) is float, f'新条目 {key}.volume 必须是浮点数')

    # ③ bin：长度只增不减；既有前缀逐字节相同；并逐个既有模型区间复核
    need(len(out_blob) >= len(in_blob), '输出 bin 比输入短')
    need(out_blob[:len(in_blob)] == in_blob,
         '输出 bin 的既有前缀与输入不逐字节相同（首个差异字节位置: '
         f'{next((i for i, (x, y) in enumerate(zip(out_blob[:len(in_blob)], in_blob)) if x != y), "长度不同")}）')
    old_seg_count = 0
    for key in old_keys:
        e = old_models[key]
        v, t, is16 = e['verts'], e['tris'], e['idx16']
        for name, off, size in (('pos', e['pos'], v * 12), ('nrm', e['nrm'], v * 3), ('idx', e['idx'], t * 3 * (2 if is16 else 4))):
            need(out_blob[off:off + size] == in_blob[off:off + size], f'既有条目 {key} 的 {name} 区间字节被改动')
            old_seg_count += 1

    # ④ 新条目：区间只落在追加区、互不重叠；从输出字节解码后数值自洽
    stats = {}
    old_len = len(in_blob)
    prev_end = old_len
    for key in new_keys:
        e = out_models[key]
        v, t, is16 = e['verts'], e['tris'], e['idx16']
        need(v > 0 and t > 0, f'新条目 {key} 为空网格')
        need(is16 == (v < 65536), f'新条目 {key} 的 idx16={is16} 与 verts={v} 的编码规则不一致')
        sizes = (('pos', v * 12), ('nrm', v * 3), ('idx', t * 3 * (2 if is16 else 4)))
        spans = []
        for name, size in sizes:
            off = e[name]
            need(e[name] % 4 == 0, f'新条目 {key} 的 {name} 偏移 {off} 未按 4 字节对齐')
            need(off >= old_len, f'新条目 {key} 的 {name} 偏移 {off} 落在既有区间内（应 ≥ {old_len}）')
            need(off + size <= len(out_blob), f'新条目 {key} 的 {name} 区间越出输出 bin')
            spans.append((off, off + size, name))
        if expected_segments is not None:
            exp = expected_segments[key]
            for (off, _end, name), size in zip(spans, (s for _n, s in sizes)):
                need(len(exp[name]) == size, f'新条目 {key} 的期望 {name} 字节数 {len(exp[name])} ≠ {size}')
                need(out_blob[off:off + size] == exp[name],
                     f'新条目 {key} 的 {name} 段字节与本次网格化/编码得到的期望字节不一致（写出前数据被改动）')
        need(e['pos'] >= prev_end, f'新条目 {key} 的数据区与前一模型重叠/顺序不符')
        need(spans[0][1] == e['nrm'] and spans[1][1] <= e['idx'],
             f'新条目 {key} 的段布局不连续（pos→nrm→对齐→idx）')
        for (a0, a1, an), (b0, b1, bn) in zip(spans, spans[1:]):
            need(a1 <= b0, f'新条目 {key} 的 {an}/{bn} 段重叠')
        # 旧 bin 末尾到首个新段之间、以及 nrm→idx 之间只允许 0–3 字节的对齐补零
        need(all(x == 0 for x in out_blob[prev_end:e['pos']]), f'新条目 {key} 之前的对齐填充不是全 0')
        need(all(x == 0 for x in out_blob[spans[1][1]:e['idx']]), f'新条目 {key} 的 nrm→idx 对齐填充不是全 0')

        pos_dec = np.frombuffer(out_blob, dtype='<f4', count=v * 3, offset=e['pos']).reshape(v, 3)
        n8_dec = np.frombuffer(out_blob, dtype=np.int8, count=v * 3, offset=e['nrm']).reshape(v, 3)
        idx_dec = np.frombuffer(out_blob, dtype=('<u2' if is16 else '<u4'), count=t * 3, offset=e['idx']).reshape(t, 3).astype(np.int64)
        need(np.isfinite(pos_dec).all(), f'新条目 {key} 的解码顶点含 NaN/Inf')
        need(int(idx_dec.min()) >= 0 and int(idx_dec.max()) < v, f'新条目 {key} 的索引越界（max={int(idx_dec.max())}, verts={v}）')
        need(int(idx_dec.max()) > 0, f'新条目 {key} 的索引全为 0')
        bb = [round(float(x), 3) for x in pos_dec.min(0)] + [round(float(x), 3) for x in pos_dec.max(0)]
        need(strict_equal(bb, e['bbox']), f'新条目 {key}.bbox {e["bbox"]} ≠ 从输出顶点重算的 {bb}')
        need(all(a < b for a, b in zip(e['bbox'][:3], e['bbox'][3:])), f'新条目 {key}.bbox 退化（min ≥ max）')
        vol = signed_volume(pos_dec, idx_dec)
        need(vol > 0, f'新条目 {key} 从输出重算的有符号体积为非正 {vol}')
        need(strict_equal(round(float(vol), 1), e['volume']), f'新条目 {key}.volume {e["volume"]} ≠ 从输出重算的 {round(float(vol), 1)}')
        nn = np.linalg.norm(n8_dec.astype(np.float32) / 127.0, axis=1)
        stats[key] = dict(verts=int(v), tris=int(t), idx='uint16' if is16 else 'uint32', bbox=list(e['bbox']),
                          volume=float(e['volume']), pos=e['pos'], nrm=e['nrm'], idx_off=e['idx'],
                          bytes=spans[2][1] - e['pos'], zero_normals=int((nn < 1e-6).sum()),
                          normal_norm_min=float(nn[nn >= 1e-6].min()) if (nn >= 1e-6).any() else None,
                          normal_norm_max=float(nn.max()))
        prev_end = spans[2][1]
    need(prev_end == len(out_blob), f'输出 bin 末尾存在未引用的多余字节（末段结束 {prev_end}，总长 {len(out_blob)}）')
    return dict(old_count=len(old_models), new_count=len(new_keys), total_count=len(out_models),
                old_total_tris=in_meta['totalTris'], new_tris=new_tris, total_tris=out_meta['totalTris'],
                old_bin_len=len(in_blob), new_bin_len=len(out_blob), old_segments_checked=old_seg_count,
                new_models=stats)


# ---------------------------------------------------------------------------
# 写出（仅在全部自检通过之后调用）
# ---------------------------------------------------------------------------
def _atomic_write(out_dir: Path, files: list) -> None:
    """files: [(filename, bytes), ...] —— 先写临时文件并复核，再按顺序原子替换。"""
    out_dir.mkdir(parents=True, exist_ok=True)
    tmps = []
    try:
        for name, data in files:
            fd, tmp = tempfile.mkstemp(prefix=f'.{name}.', suffix='.tmp', dir=str(out_dir))
            tmps.append((tmp, out_dir / name, data))
            try:
                with os.fdopen(fd, 'wb') as f:
                    f.write(data)
                    f.flush()
                    os.fsync(f.fileno())
            except BaseException:
                try:
                    os.close(fd)
                except OSError:
                    pass
                raise
        for tmp, _final, data in tmps:
            if Path(tmp).read_bytes() != data:
                raise PackError(f'临时文件 {tmp} 回读校验失败')
        for tmp, final, _data in tmps:
            os.replace(tmp, final)
    finally:
        for tmp, _final, _data in tmps:
            if os.path.exists(tmp):
                try:
                    os.unlink(tmp)
                except OSError:
                    pass


def append_models(pack_json: Path, steps_dir: Path, config_json: Path, out_dir: Path | None) -> dict:
    pack_json = Path(pack_json)
    bin_path = pack_json.parent / 'models.bin'
    steps_dir = Path(steps_dir)
    config_json = Path(config_json)
    out_dir = Path(out_dir) if out_dir is not None else pack_json.parent

    if not pack_json.is_file():
        raise PackError(f'--pack 不存在或不是文件: {pack_json}')
    if not bin_path.is_file():
        raise PackError(f'找不到与 --pack 同目录的 models.bin: {bin_path}')
    if not steps_dir.is_dir():
        raise PackError(f'--steps 不存在或不是目录: {steps_dir}')
    if not config_json.is_file():
        raise PackError(f'--config 不存在或不是文件: {config_json}')

    t0 = time.time()
    raw_json_bytes = pack_json.read_bytes()
    in_meta = load_json_strict(pack_json, '输入 models.json')
    in_blob = bin_path.read_bytes()
    validate_input_meta(in_meta, len(in_blob))
    cfg = validate_config(load_json_strict(config_json, '--config'), in_meta['models'])
    if len(in_blob) % 4 != 0:
        raise PackError(f'输入 models.bin 长度 {len(in_blob)} 不是 4 的字节倍数，无法无改动地在其末尾对齐追加')
    old_total = in_meta['totalTris']
    print(f'[append] 输入包: {pack_json}  models={len(in_meta["models"])}  totalTris={old_total}  '
          f'bin={len(in_blob)} B  sha256(json)={_sha256(raw_json_bytes)[:16]}…  sha256(bin)={_sha256(in_blob)[:16]}…', flush=True)
    print(f'[append] 待追加 {len(cfg)} 个模型: {list(cfg.keys())}', flush=True)

    blob = bytearray(in_blob)
    new_entries = {}
    expected_segments = {}
    n = len(cfg)
    for i, (key, c) in enumerate(cfg.items(), 1):
        step_path = steps_dir / c['file']
        if not step_path.is_file():
            raise PackError(f'config[{key}].file 指向的 STEP 不存在: {step_path}')
        R = np.asarray(c['rot_rows'], dtype=np.float64)
        o = np.asarray(c['origin_raw'], dtype=np.float64)
        print(f'[{i}/{n}] {key}: file={c["file"]} part={c["part"]} material={c["material"]} '
              f'lin={c["lin"]} ang={c["ang"]} origin_raw={c["origin_raw"]} axis={c.get("axis")}', flush=True)
        ts = time.time()
        try:
            raw_pos, raw_nrm, raw_idx = extract_mesh(str(step_path), c['lin'], c['ang'])
        except Exception as e:  # noqa: BLE001
            raise PackError(f'{key}: STEP 网格化失败 ({step_path}): {e}') from e
        if len(raw_pos) == 0 or len(raw_idx) == 0:
            raise PackError(f'{key}: STEP 网格化为空 ({step_path})')
        if not (np.isfinite(raw_pos).all() and np.isfinite(raw_nrm).all()):
            raise PackError(f'{key}: 原始网格含 NaN/Inf')
        raw_bbox = [float(x) for x in raw_pos.min(0)] + [float(x) for x in raw_pos.max(0)]
        pos, nrm, idx, vol = normalize_rigid(raw_pos, raw_nrm, raw_idx, R, o)
        if not (np.isfinite(pos).all() and np.isfinite(nrm).all()):
            raise PackError(f'{key}: 归一化后网格含 NaN/Inf')
        entry, segments = encode_entry(blob, c, pos, nrm, idx, vol)
        if key in new_entries:
            raise PackError(f'内部错误：重复 key {key}')
        new_entries[key] = entry
        expected_segments[key] = segments
        print(f'      raw bbox={[round(x, 3) for x in raw_bbox]}', flush=True)
        print(f'      verts={entry["verts"]} tris={entry["tris"]} {"uint16" if entry["idx16"] else "uint32"} '
              f'volume={entry["volume"]} app_bbox={entry["bbox"]}  ({time.time() - ts:.1f}s)', flush=True)

    total_tris = old_total + sum(e['tris'] for e in new_entries.values())

    # 组装输出 JSON（既有条目对象原样深拷贝；新条目追加在后）
    meta = copy.deepcopy(in_meta)
    meta['generated'] = time.strftime('%Y-%m-%d')
    meta['totalTris'] = total_tris
    meta['models'].update(new_entries)
    newline = '\r\n' if b'\r\n' in raw_json_bytes else '\n'
    out_json_bytes = json.dumps(meta, ensure_ascii=False, indent=1).replace('\n', newline).encode('utf-8')
    out_blob = bytes(blob)

    # ---- 严格自检：重新解析“即将写出的字节” ----
    reparsed = load_json_strict_bytes(out_json_bytes)
    report = run_self_check(in_meta, in_blob, reparsed, out_blob, list(new_entries.keys()), expected_segments)
    # 额外：JSON 序列化前后新条目逐字段一致
    for key in new_entries:
        if not strict_equal(reparsed['models'][key], new_entries[key]):
            raise PackError(f'自检失败: 新条目 {key} 序列化往返后不一致')
    # 附加信息：输入 JSON 能否被同一序列化器逐字节重现（能，则既有条目的 JSON 文本也必然原样保留）
    input_json_roundtrip = (json.dumps(in_meta, ensure_ascii=False, indent=1).replace('\n', newline).encode('utf-8')
                            == raw_json_bytes)

    # ---- 全部通过后才写出 ----
    out_dir_resolved = out_dir.resolve()
    files = [('models.bin', out_blob), ('models.json', out_json_bytes)]  # 先 bin 后 json
    _atomic_write(out_dir, files)
    # 回读最终文件确认落盘内容与自检对象一致
    if (out_dir / 'models.bin').read_bytes() != out_blob or (out_dir / 'models.json').read_bytes() != out_json_bytes:
        raise PackError('写出后回读发现磁盘内容与自检对象不一致（其它进程并发修改？）')

    print('[self-check] 全部通过：')
    print(f'  ① 模型总数 = 既有 {report["old_count"]} + 新增 {report["new_count"]} = {report["total_count"]}')
    print(f'  ② 既有 {report["old_count"]} 条 × {len(FIELDS)} 字段逐字段（含类型）与输入完全相同')
    print(f'  ③ bin 既有前缀 {report["old_bin_len"]} B 与输入逐字节相同；复核既有区间 {report["old_segments_checked"]} 段')
    for key, s in report['new_models'].items():
        print(f'  ④ 新条目 {key}: verts={s["verts"]} tris={s["tris"]} {s["idx"]} bbox={s["bbox"]} volume={s["volume"]} '
              f'pos={s["pos"]} nrm={s["nrm"]} idx@{s["idx_off"]} 追加 {s["bytes"]} B；'
              f'法线模长∈[{s["normal_norm_min"]:.4f}, {s["normal_norm_max"]:.4f}]（零法线 {s["zero_normals"]} 个）')
    print(f'  totalTris = {report["old_total_tris"]} + {report["new_tris"]} = {report["total_tris"]}')
    print(f'  bin 长度 = {report["old_bin_len"]} → {report["new_bin_len"]} B（追加 {report["new_bin_len"] - report["old_bin_len"]} B）')
    print(f'  输入 JSON 可被同一序列化器逐字节重现: {input_json_roundtrip}（信息项；旧条目文本因此未变；硬门槛是逐字段比对）')
    print(f'[write] 输出目录: {out_dir_resolved}')
    print(f'        models.json {len(out_json_bytes)} B sha256={_sha256(out_json_bytes)}')
    print(f'        models.bin  {len(out_blob)} B sha256={_sha256(out_blob)}')
    print(f'[done] 模型数 {report["old_count"]} → {report["total_count"]}，耗时 {time.time() - t0:.1f}s')
    return dict(report=report, out_dir=str(out_dir_resolved), json_sha256=_sha256(out_json_bytes), bin_sha256=_sha256(out_blob),
                input_json_roundtrip=input_json_roundtrip)


def load_json_strict_bytes(data: bytes) -> Any:
    try:
        return json.loads(data.decode('utf-8'), object_pairs_hook=_no_dup_pairs)
    except PackError:
        raise
    except Exception as e:  # noqa: BLE001
        raise PackError(f'自检失败: 输出 JSON 无法重新解析: {e}') from e


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(
        description='追加模式：把 STEP 模型转换并追加进现有 models.json / models.bin，既有模型字节与字段保持不变。')
    ap.add_argument('--pack', required=True, help='现有 models.json 路径（models.bin 必须与其同目录）')
    ap.add_argument('--steps', required=True, help='STEP 文件所在目录')
    ap.add_argument('--config', required=True, help='新模型参数 JSON（键 = 模型 key）')
    ap.add_argument('--out', default=None, help='输出目录（缺省：原地更新 --pack 所在目录）')
    args = ap.parse_args(argv)
    try:
        append_models(Path(args.pack), Path(args.steps), Path(args.config), Path(args.out) if args.out else None)
    except PackError as e:
        print(f'ERROR: {e}', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
