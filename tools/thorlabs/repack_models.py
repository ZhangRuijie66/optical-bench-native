#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""重建模型包：用「拆分后」的条目顶替既有 key，其余条目的原始字节原样搬运、紧密重排。

典型场景：五轴调整架 K5X1 / KC5X1 从「一个整体网格」换成「固定镜架 frame + 可动座 cell」
两份网格（由 split_models.py 先按实体拆出来，以临时 key 追加到一份副包里）。追加模式
不允许覆盖既有 key，所以最后一步用本脚本重建：删掉整体条目，把 frame 那份顶替原 key，
再加 `<key>-CELL`。

用法：
    python repack_models.py --pack <原 models.json> --repacked <split 产出的 models.json> \
        --map <替换映射 JSON> [--out <输出目录>]

replace 映射 JSON（有序；「新 key → 来源」）：
{
  "replace": [                      # 顶替既有 key：输出里去掉原 key 的旧条目，改用 --repacked 里的 src
    {"key": "K5X1",   "from": "K5X1",  "src": "K5X1-FRAME-NEW"},   # from 必须 == 被顶替的既有 key
    {"key": "KC5X1",  "from": "KC5X1", "src": "KC5X1-FRAME-NEW"}
  ],
  "remove": ["..."],                # 可选：只删原包里的 key（不再出现）。拆分产生的临时 key 不用 remove：
                                    #   它们没被 replace/add 引用就不会进输出
  "add": [                          # 新增 key：src 条目改名后加入
    {"key": "K5X1-CELL",  "src": "K5X1-CELL-NEW"},
    {"key": "KC5X1-CELL", "src": "KC5X1-CELL-NEW"}
  ],
  "order": ["...可选：输出 models 的 key 顺序（保留 key + 新 key 的一个排列）..."]  # 缺省 = 原序(顶替原位)+add 末尾
}

做法：
  * 从 --pack 读出每个**保留**条目的三段原始字节（pos = verts*12，nrm = verts*3，
    idx = tris*3*(2|4)），不重新编码、不重新计算 bbox/volume —— 原样 memcpy；
  * 从 --repacked 读出被引用（顶替 / 新增）的条目，连同它的三段原始字节一起读出来；
  * 按「原 models 键序（顶替者在原位）…，最后按 add 顺序」重新紧密排布：每个条目
    pos → nrm → 补零到 4 字节 → idx，条目之间同样 4 字节对齐，不留空缝；
  * 重算每个条目的 pos/nrm/idx 偏移；verts/tris/idx16/bbox/volume/part/file/material
    等其余字段原样带过去；totalTris = Σ tris；
  * 严格自检（任何一条不满足 → 报错退出，不写任何文件）：
      ① 其余 49 个条目（未列入 replace/remove/add 的）三段字节与原包逐字节相同（原字节搬运，
         不是「重新编码后相同」），且其 JSON 条目逐字段（含类型）相同；
      ② 新条目（顶替 + 新增）的三段字节与 --repacked 里来源条目逐字节相同，JSON 字段也相同
         （只改 key）；
      ③ 条目总数 = 原数 − 顶替数 − 删除数 + 新增数（K5X1/KC5X1 场景：49 + 4 = 53）；
      ④ totalTris = Σ 各项 tris；totalTris 必须等于原 totalTris − 被删条目 tris + 新条目 tris；
      ⑤ JSON 序列化往返一致（解析回来逐字段 strict_equal）且偏移/区间自洽（无重叠、无空洞、
         4 字节对齐、末段结束 == bin 长度）；
      ⑥ 原条目之间、新旧条目之间的 bbox/体积等数值自洽（从搬运后的字节解码重算）。
  * 全部通过后才原子写出（先 bin 后 json），并回读确认。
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

for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding='utf-8', errors='replace')
    except Exception:  # noqa: BLE001
        pass

# 与 append_models.FIELDS / convert_step_models.emit() 的字段顺序一致
FIELDS = ('part', 'file', 'material', 'verts', 'tris', 'idx16', 'pos', 'nrm', 'idx', 'bbox', 'volume')


class PackError(RuntimeError):
    """输入不合法或自检不通过。抛出时保证尚未写出任何输出文件。"""


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _is_int(x: Any) -> bool:
    return type(x) is int


def _is_num(x: Any) -> bool:
    return type(x) in (int, float) and math.isfinite(float(x))


def strict_equal(a: Any, b: Any) -> bool:
    if type(a) is not type(b):
        return False
    if isinstance(a, dict):
        if list(a.keys()) != list(b.keys()):
            return False
        return all(strict_equal(a[k], b[k]) for k in a)
    if isinstance(a, (list, tuple)):
        return len(a) == len(b) and all(strict_equal(x, y) for x, y in zip(a, b))
    return a == b


def _no_dup_pairs(pairs):
    d = {}
    for k, v in pairs:
        if k in d:
            raise PackError(f'JSON 中存在重复键: {k!r}')
        d[k] = v
    return d


def load_json_strict_bytes(data: bytes, what: str) -> Any:
    try:
        return json.loads(data.decode('utf-8'), object_pairs_hook=_no_dup_pairs)
    except PackError:
        raise
    except Exception as e:  # noqa: BLE001
        raise PackError(f'{what} 不是合法 JSON: {e}') from e


def load_json_strict(path: Path, what: str) -> Any:
    try:
        return load_json_strict_bytes(Path(path).read_bytes(), what)
    except OSError as e:
        raise PackError(f'无法读取{what} {path}: {e}') from e


# ---------------------------------------------------------------------------
# 条目校验 & 原始字节切片
# ---------------------------------------------------------------------------
def seg_sizes(e: dict) -> tuple[tuple[str, int], tuple[str, int], tuple[str, int]]:
    v, t, is16 = e['verts'], e['tris'], e['idx16']
    return (('pos', v * 12), ('nrm', v * 3), ('idx', t * 3 * (2 if is16 else 4)))


def check_entry_shape(key: str, e: Any) -> None:
    if not isinstance(e, dict):
        raise PackError(f'条目 {key} 不是对象')
    if list(e.keys()) != list(FIELDS):
        raise PackError(f'条目 {key} 的字段/顺序不符合 schema {FIELDS}: {list(e.keys())}')
    for f in ('part', 'file', 'material'):
        if type(e[f]) is not str or not e[f]:
            raise PackError(f'条目 {key}.{f} 必须是非空字符串')
    for f in ('verts', 'tris', 'pos', 'nrm', 'idx'):
        if not _is_int(e[f]):
            raise PackError(f'条目 {key}.{f} 必须是整数')
    if not (e['verts'] > 0 and e['tris'] > 0):
        raise PackError(f'条目 {key} 的 verts/tris 必须为正')
    if type(e['idx16']) is not bool:
        raise PackError(f'条目 {key}.idx16 必须是布尔值')
    if e['idx16'] != (e['verts'] < 65536):
        raise PackError(f'条目 {key} 的 idx16={e["idx16"]} 与 verts={e["verts"]} 的编码规则不一致')
    if not (isinstance(e['bbox'], list) and len(e['bbox']) == 6 and all(_is_num(x) for x in e['bbox'])):
        raise PackError(f'条目 {key}.bbox 必须是 6 个有限数值')
    if not _is_num(e['volume']) or e['volume'] <= 0:
        raise PackError(f'条目 {key}.volume 必须是正的有限数值')


def segment_bytes(blob: bytes, key: str, e: dict, bin_len: int) -> dict[str, bytes]:
    """按偏移从 bin 里切出三段原始字节（只验证区间在内、4 字节对齐）。"""
    out = {}
    for name, size in seg_sizes(e):
        off = e[name]
        if not _is_int(off) or off % 4 != 0:
            raise PackError(f'条目 {key} 的 {name} 偏移 {off!r} 未按 4 字节对齐')
        if off < 0 or off + size > bin_len:
            raise PackError(f'条目 {key} 的 {name} 区间 [{off},{off + size}) 越出 bin（{bin_len} 字节）')
        out[name] = blob[off:off + size]
    return out


def decode_check(key: str, e: dict, seg: dict[str, bytes]) -> None:
    """从三段原始字节解码，核对该条目的 verts/tris/bbox/volume 与其元数据一致。"""
    v, t, is16 = e['verts'], e['tris'], e['idx16']
    pos = np.frombuffer(seg['pos'], dtype='<f4', count=v * 3).reshape(v, 3)
    n8 = np.frombuffer(seg['nrm'], dtype=np.int8, count=v * 3).reshape(v, 3)
    idx = np.frombuffer(seg['idx'], dtype=('<u2' if is16 else '<u4'), count=t * 3).reshape(t, 3).astype(np.int64)
    if not np.isfinite(pos).all():
        raise PackError(f'条目 {key} 的顶点含 NaN/Inf')
    if int(idx.min()) < 0 or int(idx.max()) >= v:
        raise PackError(f'条目 {key} 的索引越界（max={int(idx.max())}, verts={v}）')
    bb = [round(float(x), 3) for x in pos.min(0)] + [round(float(x), 3) for x in pos.max(0)]
    if not strict_equal(bb, e['bbox']):
        raise PackError(f'条目 {key}.bbox {e["bbox"]} ≠ 从字节重算的 {bb}')
    if not all(a < b for a, b in zip(e['bbox'][:3], e['bbox'][3:])):
        raise PackError(f'条目 {key}.bbox 退化（min ≥ max）')
    p = pos.astype(np.float64)
    vol = float(np.einsum('ij,ij->i', p[idx[:, 0]], np.cross(p[idx[:, 1]], p[idx[:, 2]])).sum() / 6.0)
    if vol <= 0:
        raise PackError(f'条目 {key} 从字节重算的有符号体积为非正 {vol}')
    if not strict_equal(round(float(vol), 1), e['volume']):
        raise PackError(f'条目 {key}.volume {e["volume"]} ≠ 从字节重算的 {round(float(vol), 1)}')
    nn = np.linalg.norm(n8.astype(np.float32) / 127.0, axis=1)
    if int((nn < 1e-6).sum()) == v:
        raise PackError(f'条目 {key} 的法线全为 0')


# ---------------------------------------------------------------------------
# 替换映射
# ---------------------------------------------------------------------------
def load_map(map_path: Path, old_models: dict, rep_models: dict) -> tuple[list, list, list]:
    mp = load_json_strict(map_path, '--map')
    if not isinstance(mp, dict):
        raise PackError('--map 必须是 JSON 对象')
    unknown = [k for k in mp if k not in ('replace', 'remove', 'add', 'order')]
    if unknown:
        raise PackError(f'--map 含未知字段 {unknown}')
    rep = mp.get('replace', [])
    rem = mp.get('remove', [])
    add = mp.get('add', [])

    replaced_from = []
    for r in rep:
        if not (isinstance(r, dict) and set(r) == {'key', 'from', 'src'}):
            raise PackError(f'replace 项必须含且仅含 key/from/src: {r!r}')
        if r['key'] not in old_models:
            raise PackError(f'replace.key {r["key"]!r} 不在原包里（顶替只能针对既有 key）')
        if r['from'] != r['key']:
            raise PackError(f'replace.from 必须等于被顶替的既有 key（{r["key"]!r}）: {r["from"]!r}')
        if r['src'] not in rep_models:
            raise PackError(f'replace.src {r["src"]!r} 不在 --repacked 里')
        replaced_from.append(r['key'])
    if len(set(replaced_from)) != len(replaced_from):
        raise PackError('replace 中有重复的 key')

    if not all(type(k) is str for k in rem) or len(set(rem)) != len(rem):
        raise PackError('remove 必须是不重复的字符串数组')
    for k in rem:
        if k not in old_models:
            raise PackError(f'remove 的 key {k!r} 不在原包里（remove 只能删原包里的 key）')
        if k in replaced_from:
            raise PackError(f'{k!r} 同时出现在 replace 与 remove')
        if k in rep_models:
            raise PackError(f'remove 的 key {k!r} 在 --repacked 里也存在（应写成 replace 或 add）')
    # 拆分产出的临时 key 只存在于 --repacked 里：没被 replace/add 引用的，自然不进输出（无需 remove）

    added_keys = []
    for a in add:
        if not (isinstance(a, dict) and set(a) == {'key', 'src'}):
            raise PackError(f'add 项必须含且仅含 key/src: {a!r}')
        if a['key'] in old_models and a['key'] not in replaced_from:
            raise PackError(f'add.key {a["key"]!r} 已存在于原包（新增 key 不得与保留条目冲突）')
        if a['key'] in added_keys:
            raise PackError(f'add.key {a["key"]!r} 重复')
        if a['src'] not in rep_models:
            raise PackError(f'add.src {a["src"]!r} 不在 --repacked 里')
        added_keys.append(a['key'])

    # 「新条目」= 顶替者 + 新增者；每个来源 src 必须恰好用一次
    news = [{'key': r['key'], 'src': r['src']} for r in rep] + [{'key': a['key'], 'src': a['src']} for a in add]
    srcs = [n['src'] for n in news]
    if len(set(srcs)) != len(srcs):
        raise PackError(f'同一个 --repacked 来源条目被引用了多次: {srcs}')
    new_keys = [n['key'] for n in news]
    if len(set(new_keys)) != len(new_keys):
        raise PackError('新条目 key 有重复')

    order = mp.get('order')
    if order is not None:
        kept = [k for k in old_models if k not in replaced_from and k not in rem]
        if not (isinstance(order, list) and sorted(order) == sorted(kept + new_keys) and len(order) == len(kept) + len(new_keys)):
            raise PackError('order 必须是「保留 key + 新 key」的一个排列')
    return news, rem, order


def plan_order(old_models: dict, news: list, rem: list, order: list | None) -> list:
    """输出 models 字典的键序：缺省为「原序（顶替者在原位）+ add 追加末尾」。"""
    if order is not None:
        return list(order)
    repl = {n['key'] for n in news if n['key'] in old_models}
    added = [n['key'] for n in news if n['key'] not in old_models]
    out = []
    for k in old_models:
        if k in rem:
            continue
        if k in repl:
            out.append(k)
        else:
            out.append(k)
    # 顶替者原位：repl 的 key 就是原 key，已经在原位
    out.extend(added)
    return out


# ---------------------------------------------------------------------------
# 重建 + 严格自检
# ---------------------------------------------------------------------------
def repack(pack_json: Path, repacked_json: Path, map_json: Path, out_dir: Path | None) -> dict:
    pack_json = Path(pack_json)
    repacked_json = Path(repacked_json)
    map_json = Path(map_json)
    out_dir = Path(out_dir) if out_dir is not None else pack_json.parent

    for p, what in ((pack_json, '--pack'), (repacked_json, '--repacked'), (map_json, '--map')):
        if not p.is_file():
            raise PackError(f'{what} 不存在或不是文件: {p}')
    old_bin_path = pack_json.parent / 'models.bin'
    rep_bin_path = repacked_json.parent / 'models.bin'
    if not old_bin_path.is_file():
        raise PackError(f'找不到与 --pack 同目录的 models.bin: {old_bin_path}')
    if not rep_bin_path.is_file():
        raise PackError(f'找不到与 --repacked 同目录的 models.bin: {rep_bin_path}')
    if out_dir.exists() and not out_dir.is_dir():
        raise PackError(f'--out 已存在且不是目录: {out_dir}')

    t0 = time.time()
    old_json_bytes = pack_json.read_bytes()
    rep_json_bytes = repacked_json.read_bytes()
    old_meta = load_json_strict_bytes(old_json_bytes, '输入 models.json')
    rep_meta = load_json_strict_bytes(rep_json_bytes, '--repacked models.json')
    old_blob = old_bin_path.read_bytes()
    rep_blob = rep_bin_path.read_bytes()

    for meta, blob, tag in ((old_meta, old_blob, '原包'), (rep_meta, rep_blob, '--repacked')):
        if not (isinstance(meta, dict) and isinstance(meta.get('models'), dict)):
            raise PackError(f'{tag} models.json 顶层缺少 models 对象')
        for k in ('source', 'generated', 'totalTris'):
            if k not in meta:
                raise PackError(f'{tag} models.json 缺少顶层字段 {k}')
        s = sum(e['tris'] for e in meta['models'].values())
        if s != meta['totalTris']:
            raise PackError(f'{tag} totalTris={meta["totalTris"]} ≠ Σtris={s}')

    old_models = old_meta['models']
    rep_models = rep_meta['models']
    for k, e in old_models.items():
        check_entry_shape(k, e)
    for k, e in rep_models.items():
        check_entry_shape(k, e)

    news, rem, order = load_map(map_json, old_models, rep_models)
    new_keys = [n['key'] for n in news]
    new_set = set(new_keys)
    # 被顶替的旧条目：同名 old key 的旧数据丢掉（由 news 里的同名项取代）
    replaced_old = [n['key'] for n in news if n['key'] in old_models]
    kept_keys = [k for k in old_models if k not in new_set and k not in rem]
    if set(kept_keys) | set(replaced_old) | set(rem) != set(old_models) \
            or (set(kept_keys) & set(replaced_old)) or (set(kept_keys) & set(rem)):
        raise PackError('内部错误：键划分不闭合（保留 + 被顶替 + 被删 ≠ 原包）')
    out_keys = plan_order(old_models, news, rem, order)
    if sorted(out_keys) != sorted(kept_keys + new_keys) or len(out_keys) != len(kept_keys) + len(new_keys):
        raise PackError('内部错误：输出键序不是「保留 key + 新 key」的排列')

    print(f'[repack] 原包: {pack_json}  models={len(old_models)}  totalTris={old_meta["totalTris"]}  '
          f'bin={len(old_blob)} B  sha256(json)={_sha256(old_json_bytes)[:16]}…  sha256(bin)={_sha256(old_blob)[:16]}…')
    print(f'[repack] 拆分包: {repacked_json}  models={len(rep_models)}  totalTris={rep_meta["totalTris"]}  '
          f'bin={len(rep_blob)} B  sha256(bin)={_sha256(rep_blob)[:16]}…')
    print(f'[repack] 顶替 {len(new_keys)} 个 key: {new_keys}；删除 {len(rem)} 个旧 key: {rem}；'
          f'保留 {len(kept_keys)} 个原条目')
    print(f'[repack] 输出 {len(out_keys)} 个条目')

    # ---- 1) 取三段原始字节（原包 保留条目 / 拆分包 来源条目） ----
    seg_of: dict[str, dict[str, bytes]] = {}
    for k in kept_keys:
        seg_of[k] = segment_bytes(old_blob, k, old_models[k], len(old_blob))
        decode_check(k, old_models[k], seg_of[k])
    for n in news:
        k = n['key']
        src = n['src']
        seg_of[k] = segment_bytes(rep_blob, src, rep_models[src], len(rep_blob))
        decode_check(k, rep_models[src], seg_of[k])

    # ---- 2) 紧密排布：pos → nrm → pad → idx → pad（下一条 4 字节对齐）；条目间无空缝 ----
    out_blob = bytearray()
    out_models: dict[str, dict] = {}
    for k in out_keys:
        is_new = k in new_set
        src_e = rep_models[next(n['src'] for n in news if n['key'] == k)] if is_new else old_models[k]
        seg = seg_of[k]
        while len(out_blob) % 4:
            out_blob.append(0)
        off_pos = len(out_blob)
        out_blob.extend(seg['pos'])
        off_nrm = len(out_blob)
        out_blob.extend(seg['nrm'])
        while len(out_blob) % 4:
            out_blob.append(0)
        off_idx = len(out_blob)
        out_blob.extend(seg['idx'])
        e = copy.deepcopy(src_e)
        e['pos'], e['nrm'], e['idx'] = int(off_pos), int(off_nrm), int(off_idx)
        # 新条目只改 key（JSON 字典的键），字段与来源条目逐字段相同（含 part）
        out_models[k] = e
    out_blob = bytes(out_blob)

    # ---- 3) 顶层元数据 ----
    out_meta = copy.deepcopy(old_meta)
    out_meta['generated'] = time.strftime('%Y-%m-%d')
    out_meta['totalTris'] = sum(e['tris'] for e in out_models.values())
    out_meta['models'] = out_models
    newline = '\r\n' if b'\r\n' in old_json_bytes else '\n'
    out_json_bytes = json.dumps(out_meta, ensure_ascii=False, indent=1).replace('\n', newline).encode('utf-8')

    # ---- 4) 严格自检：只读「即将写出的字节」 ----
    def need(cond, msg):
        if not cond:
            raise PackError('自检失败: ' + msg)

    rep = load_json_strict_bytes(out_json_bytes, '输出 models.json')
    om = rep['models']

    # ③ 条目总数
    need(len(om) == len(kept_keys) + len(new_keys),
         f'条目总数 {len(om)} ≠ 保留 {len(kept_keys)} + 新 {len(new_keys)}')
    need(list(om.keys()) == out_keys, '输出 key 顺序与计划不一致')

    # ④ totalTris
    need(rep['totalTris'] == sum(e['tris'] for e in om.values()), 'totalTris ≠ Σ 各项 tris')
    old_kept_tris = sum(old_models[k]['tris'] for k in kept_keys)
    new_tris = sum(om[k]['tris'] for k in new_keys)
    need(rep['totalTris'] == old_kept_tris + new_tris,
         f'totalTris={rep["totalTris"]} ≠ 保留条目 {old_kept_tris} + 新条目 {new_tris}')
    dropped_tris = sum(old_models[k]['tris'] for k in replaced_old) + sum(old_models[k]['tris'] for k in rem)
    need(rep['totalTris'] == old_meta['totalTris'] - dropped_tris + new_tris,
         f'totalTris={rep["totalTris"]} ≠ 原 totalTris {old_meta["totalTris"]} − 被顶替/删除 {dropped_tris} + 新条目 {new_tris}')
    for k in ('source',):
        need(strict_equal(rep.get(k), old_meta.get(k)), f'顶层字段 {k} 被改动')

    # ① 其余 49 条：三段原始字节逐字节相同（从输出 bin 新偏移切出来比原包切口），JSON 逐字段相同
    old_seg_checked = 0
    for k in kept_keys:
        a, b = old_models[k], om[k]
        need(list(b.keys()) == list(a.keys()), f'保留条目 {k} 字段集合/顺序被改')
        for f in a:
            if f in ('pos', 'nrm', 'idx'):
                continue
            need(strict_equal(b[f], a[f]), f'保留条目 {k}.{f} 被改动: {a[f]!r} → {b[f]!r}')
        for name, size in seg_sizes(a):
            need(out_blob[b[name]:b[name] + size] == old_blob[a[name]:a[name] + size],
                 f'保留条目 {k} 的 {name} 段字节与原包不一致（不是逐字节原样搬运）')
            old_seg_checked += 1
    # 抽样：全量重新比对（不抽样）

    # ② 新条目：数据来自 --repacked 的来源条目（逐字节 + 字段），且来自第 1 步产物
    for n in news:
        k, src = n['key'], n['src']
        se, oe = rep_models[src], om[k]
        need(list(oe.keys()) == list(FIELDS), f'新条目 {k} 字段/顺序不符合 schema')
        for f in FIELDS:
            if f in ('pos', 'nrm', 'idx'):
                continue
            need(strict_equal(oe[f], se[f]), f'新条目 {k}.{f} 与来源 {src} 不一致')
        for name, size in seg_sizes(se):
            need(out_blob[oe[name]:oe[name] + size] == rep_blob[se[name]:se[name] + size],
                 f'新条目 {k} 的 {name} 段字节与来源 {src} 不一致')
        # decode sanity：从输出字节重算 bbox / volume
        decode_check(k, oe, {name: out_blob[oe[name]:oe[name] + seg_sizes(oe)[i][1]]
                             for i, name in enumerate(('pos', 'nrm', 'idx'))})

    # ⑤ 偏移/区间自洽：紧密、无重叠、无空洞、4 字节对齐、首段从 0 起、末段结束 == bin 长度
    cursor = 0
    for i, k in enumerate(out_keys):
        e = om[k]
        need(e['pos'] % 4 == 0, f'条目 {k} 的 pos 未 4 字节对齐')
        need(0 <= e['pos'] - cursor <= 3, f'条目 {k} 的 pos 偏移 {e["pos"]} 与前一末段 {cursor} 之间空隙 > 3 字节')
        need(all(x == 0 for x in out_blob[cursor:e['pos']]), f'条目 {k} 之前的对齐填充不是全 0')
        need(e['nrm'] == e['pos'] + e['verts'] * 12, f'条目 {k} 的 nrm 不紧接 pos')
        need(e['idx'] % 4 == 0 and e['idx'] >= e['nrm'] + e['verts'] * 3, f'条目 {k} 的 idx 未对齐/重叠')
        pad = out_blob[e['nrm'] + e['verts'] * 3:e['idx']]
        need(len(pad) < 4 and all(x == 0 for x in pad), f'条目 {k} 的 nrm→idx 对齐填充不是 0..3 个 0 字节')
        end = e['idx'] + e['tris'] * 3 * (2 if e['idx16'] else 4)
        need(end <= len(out_blob), f'条目 {k} 的 idx 越界')
        cursor = end
    need(cursor <= len(out_blob) and len(out_blob) - cursor < 4 and all(x == 0 for x in out_blob[cursor:]),
         f'输出 bin 末尾有多余字节：末段结束 {cursor}，总长 {len(out_blob)}')
    need(all(x == 0 for x in out_blob[cursor:]), '输出 bin 末尾填充不是 0')
    if cursor != len(out_blob):
        need(len(out_blob) % 4 == 0, '输出 bin 长度未按 4 字节对齐')

    # ⑥ JSON 序列化往返一致：再 dump 一次必须逐字节相同；解析回来与内存对象 strict_equal
    rt = json.dumps(rep, ensure_ascii=False, indent=1).replace('\n', newline).encode('utf-8')
    need(rt == out_json_bytes, 'JSON 序列化往返后字节不一致')
    need(strict_equal(rep, out_meta), 'JSON 解析后与构造对象不 strict_equal')

    # 打印
    print('[self-check] 全部通过：')
    print(f'  ① 保留 {len(kept_keys)} 条：三段字节 {old_seg_checked} 段与输入逐字节相同，字段逐字段（含类型）相同')
    print(f'  ② 新条目 {len(new_keys)} 条的三段字节与 --repacked 来源逐字节相同')
    print(f'  ③ 条目总数 = {len(kept_keys)} + {len(new_keys)} = {len(om)}')
    print(f'  ④ totalTris = {old_kept_tris} + {new_tris} = {rep["totalTris"]}')
    for k in new_keys:
        e = om[k]
        print(f'     {k}: verts={e["verts"]} tris={e["tris"]} {"uint16" if e["idx16"] else "uint32"} '
              f'bbox={e["bbox"]} volume={e["volume"]} pos={e["pos"]} nrm={e["nrm"]} idx={e["idx"]}')
    print(f'  ⑤ 排布自洽：pos 4 字节对齐（≤3 字节 0 填充）、nrm=pos+verts*12、idx 4 字节对齐、无空洞，末段结束 {cursor} == bin 长度')
    print(f'  ⑥ JSON 序列化往返一致')
    print(f'  bin 长度 = {len(old_blob)} → {len(out_blob)} B（{len(out_blob) - len(old_blob):+d} B）')

    # ---- 5) 全部通过后才原子写出（先 bin 后 json） ----
    out_dir_resolved = out_dir.resolve()
    _atomic_write(out_dir, [('models.bin', out_blob), ('models.json', out_json_bytes)])
    if (out_dir / 'models.bin').read_bytes() != out_blob or (out_dir / 'models.json').read_bytes() != out_json_bytes:
        raise PackError('写出后回读发现磁盘内容与自检对象不一致（其它进程并发修改？）')
    print(f'[write] 输出目录: {out_dir_resolved}')
    print(f'        models.json {len(out_json_bytes)} B sha256={_sha256(out_json_bytes)}')
    print(f'        models.bin  {len(out_blob)} B sha256={_sha256(out_blob)}')
    print(f'[done] {len(old_models)} → {len(om)} 条目，耗时 {time.time() - t0:.1f}s')
    return dict(total=len(om), total_tris=rep['totalTris'], bin_len=len(out_blob),
                json_sha256=_sha256(out_json_bytes), bin_sha256=_sha256(out_blob))


def _atomic_write(out_dir: Path, files: list) -> None:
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


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(
        description='重建模型包：顶替既有 key（如 K5X1 → frame 份）+ 新增 key（K5X1-CELL），其余条目原始字节原样搬运重排。')
    ap.add_argument('--pack', required=True, help='原 models.json 路径（models.bin 必须与其同目录）')
    ap.add_argument('--repacked', required=True, help='split_models.py 产出的 models.json 路径（含新条目及其 models.bin）')
    ap.add_argument('--map', required=True, help='替换映射 JSON（replace / remove / add）')
    ap.add_argument('--out', default=None, help='输出目录（缺省：原地覆盖 --pack 所在目录；建议先给副本目录）')
    args = ap.parse_args(argv)
    try:
        repack(Path(args.pack), Path(args.repacked), Path(args.map),
               Path(args.out) if args.out else None)
    except PackError as e:
        print(f'ERROR: {e}', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
