#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""按实体拆分的 STEP → 模型包「追加模式」转换脚本。

把一个 STEP 里的实体（TopExp_Explorer(shape, TopAbs_SOLID) 的遍历序号，从 0 起）
按配置分组，每个 group 网格化 / 归一化 / 编码成一个**新的**模型条目，追加进现有模型包；
既有条目逐字段不变、既有 bin 前缀逐字节不变，新数据只落在 bin 末尾。

用法：
    python split_models.py --pack <models.json> --steps <STEP 目录> --config <配置 JSON> [--out <输出目录>]

配置（每个 STEP 可产出多个模型）：
{
  "K5X1": {                                   # STEP 键（仅用于日志/追溯）
    "file": "K5X1.step",                      # --steps 下的文件名
    "material": "black",
    "lin": 0.24, "ang": 0.62,
    "origin_raw": [25.4, 25.4, -13.05],
    "rot_rows": [[0,1,0],[-1,0,0],[0,0,1]],
    "groups": {
      "K5X1-FIXED": { "part": "K5X1", "solids": [0, 1, 2] },   # 键 = 追加进 models 的新 key
      "K5X1-CELL":  { "part": "K5X1", "solids": [5, 6] }
    }
  }
}

本脚本不判断任何实体“是什么”，只按编号取实体。
追加、编码与严格自检直接复用同目录的 append_models.py（同一套网格化 / 归一化 / 编码口径，
同一个 run_self_check），自身只负责：配置校验、SOLID 遍历编号、按 group 取实体建 compound、
网格化后交给 append_models 的 normalize_rigid / encode_entry / run_self_check / _atomic_write。
任何一项校验或自检不通过：ERROR 写 stderr、退出码 1、不创建/不覆盖任何输出文件。

注意：本脚本是「追加模式」——新条目只能以**新的** key 追加在模型包末尾。要把拆分件顶替
既有 key（如 K5X1 → frame 份）并去掉整体条目，先在本脚本产出的副本上跑 repack_models.py。
"""
from __future__ import annotations

import argparse
import copy
import importlib.util
import json
import os
import sys
import time
from pathlib import Path
from typing import Any

import numpy as np

from OCP.BRep import BRep_Builder
from OCP.TopAbs import TopAbs_SOLID
from OCP.TopExp import TopExp_Explorer
from OCP.TopoDS import TopoDS, TopoDS_Compound

for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding='utf-8', errors='replace')
    except Exception:  # noqa: BLE001
        pass


def _load_append_module():
    """定位并加载已验证的追加管线 append_models.py（只读复用，不修改它；默认与本草稿同目录）。"""
    candidates = []
    env = os.environ.get('SPLIT_MODELS_APPEND_PY')
    if env:
        candidates.append(Path(env))
    here = Path(__file__).resolve().parent
    candidates.append(here / 'append_models.py')            # 同目录（tools/thorlabs/）
    candidates.append(here.parent / 'append' / 'append_models.py')  # 旧开发目录布局的兜底
    for p in candidates:
        if p.is_file():
            spec = importlib.util.spec_from_file_location('append_models', p)
            mod = importlib.util.module_from_spec(spec)
            sys.modules['append_models'] = mod
            spec.loader.exec_module(mod)
            return mod, p
    raise SystemExit('找不到 append_models.py（应与其同目录；也可在环境变量 SPLIT_MODELS_APPEND_PY 中指定其路径）')


am, APPEND_PATH = _load_append_module()
PackError = am.PackError

# ---------------------------------------------------------------------------
# 配置 schema
# ---------------------------------------------------------------------------
STEP_REQUIRED = ('file', 'material', 'lin', 'ang', 'origin_raw', 'rot_rows', 'groups')
STEP_OPTIONAL = ('title', 'axis', 'notes')          # 仅日志/追溯，不写入模型条目
GROUP_REQUIRED = ('part', 'solids')
GROUP_OPTIONAL = ('notes',)                         # 仅日志/追溯

# 新条目的字段（与 append_models.FIELDS 相同，经 encode_entry 产出）
FIELDS = am.FIELDS


def validate_split_config(cfg: Any, existing: dict) -> tuple[dict, list[str]]:
    """校验配置（不读 STEP）。返回 (规范化后的 steps 配置, 按「STEP 配置顺序 × groups 顺序」排列的新 key 列表)。"""
    if not isinstance(cfg, dict) or not cfg:
        raise PackError('--config 必须是非空 JSON 对象（键 = STEP 逻辑名）')
    out: dict = {}
    new_keys: list[str] = []
    for step_name, val in cfg.items():
        if not am._is_str(step_name) or not step_name.strip():
            raise PackError(f'config 中存在非法 STEP 键: {step_name!r}')
        if not isinstance(val, dict):
            raise PackError(f'config[{step_name}] 必须是对象')
        missing = [f for f in STEP_REQUIRED if f not in val]
        if missing:
            raise PackError(f'config[{step_name}] 缺少必填字段 {missing}')
        unknown = [f for f in val if f not in STEP_REQUIRED and f not in STEP_OPTIONAL]
        if unknown:
            raise PackError(f'config[{step_name}] 含未知字段 {unknown}（允许 {list(STEP_REQUIRED + STEP_OPTIONAL)}）')
        c: dict = {}
        for f in ('file', 'material'):
            if not am._is_str(val[f]) or not val[f].strip():
                raise PackError(f'config[{step_name}].{f} 必须是非空字符串')
            c[f] = val[f]
        if val['file'] != os.path.basename(val['file']) or val['file'] in ('.', '..'):
            raise PackError(f'config[{step_name}].file 必须是 --steps 目录下的文件名（不能含路径）: {val["file"]!r}')
        for f in ('lin', 'ang'):
            if not am._is_num(val[f]) or float(val[f]) <= 0:
                raise PackError(f'config[{step_name}].{f} 必须是正有限数值，实际 {val[f]!r}')
            c[f] = float(val[f])
        o = val['origin_raw']
        if not isinstance(o, list) or len(o) != 3 or not all(am._is_num(x) for x in o):
            raise PackError(f'config[{step_name}].origin_raw 必须是 3 个有限数值的数组')
        c['origin_raw'] = [float(x) for x in o]
        rr = val['rot_rows']
        if (not isinstance(rr, list) or len(rr) != 3
                or not all(isinstance(row, list) and len(row) == 3 and all(am._is_num(x) for x in row) for row in rr)):
            raise PackError(f'config[{step_name}].rot_rows 必须是 3×3 数值矩阵（行数组）')
        R = np.asarray(rr, dtype=np.float64)
        if np.max(np.abs(R @ R.T - np.eye(3))) > 1e-6:
            raise PackError(f'config[{step_name}].rot_rows 不是正交矩阵：R·Rᵀ 偏离单位阵 {np.max(np.abs(R @ R.T - np.eye(3))):.3g}')
        det = float(np.linalg.det(R))
        if abs(det - 1.0) > 1e-6:
            raise PackError(f'config[{step_name}].rot_rows 必须是 det=+1 的纯旋转（当前 det={det:.9g}）')
        c['rot_rows'] = [[float(x) for x in row] for row in rr]
        for f in ('title', 'notes'):
            if f in val:
                if not am._is_str(val[f]):
                    raise PackError(f'config[{step_name}].{f} 必须是字符串')
                c[f] = val[f]
        if 'axis' in val:
            if not am._is_str(val['axis']) or val['axis'].upper() not in ('X', 'Y', 'Z'):
                raise PackError(f'config[{step_name}].axis 仅接受 "X"/"Y"/"Z"，实际 {val["axis"]!r}')
            c['axis'] = val['axis']

        groups = val['groups']
        if not isinstance(groups, dict) or not groups:
            raise PackError(f'config[{step_name}].groups 必须是非空对象（键 = 新模型 key）')
        gc: dict = {}
        for key, g in groups.items():
            if not am._is_str(key) or not key.strip():
                raise PackError(f'config[{step_name}].groups 中存在非法模型 key: {key!r}')
            if key in existing:
                raise PackError(f'config 的新模型 key {key!r} 已存在于模型包中：追加模式只允许新增，不会覆盖既有条目')
            if key in new_keys:
                raise PackError(f'config 中新模型 key {key!r} 重复')
            if not isinstance(g, dict):
                raise PackError(f'config[{step_name}].groups[{key}] 必须是对象')
            gmiss = [f for f in GROUP_REQUIRED if f not in g]
            if gmiss:
                raise PackError(f'config[{step_name}].groups[{key}] 缺少必填字段 {gmiss}')
            gunk = [f for f in g if f not in GROUP_REQUIRED and f not in GROUP_OPTIONAL]
            if gunk:
                raise PackError(f'config[{step_name}].groups[{key}] 含未知字段 {gunk}（允许 {list(GROUP_REQUIRED + GROUP_OPTIONAL)}）')
            if not am._is_str(g['part']) or not g['part'].strip():
                raise PackError(f'config[{step_name}].groups[{key}].part 必须是非空字符串')
            solids = g['solids']
            if not isinstance(solids, list) or not solids:
                raise PackError(f'config[{step_name}].groups[{key}].solids 必须是非空整数数组（实体遍历序号，从 0 起）')
            for s in solids:
                if not am._is_int(s):
                    raise PackError(f'config[{step_name}].groups[{key}].solids 含非整数 {s!r}（不允许布尔/浮点/字符串）')
                if s < 0:
                    raise PackError(f'config[{step_name}].groups[{key}].solids 含负数 {s}')
            if len(set(solids)) != len(solids):
                raise PackError(f'config[{step_name}].groups[{key}].solids 含重复编号')
            gg = {'part': g['part'], 'solids': sorted(solids)}   # 组内按编号升序合并（与遍历顺序一致，结果与配置里书写顺序无关）
            if 'notes' in g:
                if not am._is_str(g['notes']):
                    raise PackError(f'config[{step_name}].groups[{key}].notes 必须是字符串')
                gg['notes'] = g['notes']
            gc[key] = gg
            new_keys.append(key)
        c['groups'] = gc
        out[step_name] = c
    return out, new_keys


# ---------------------------------------------------------------------------
# 实体遍历与按组网格化
# ---------------------------------------------------------------------------
def load_solids(step_path: Path):
    """读 STEP，返回 (shape, solids)。solids[i] 即 TopExp_Explorer(shape, TopAbs_SOLID) 遍历顺序的第 i 个实体。"""
    try:
        shape = am.load_shape(str(step_path))
    except Exception as e:  # noqa: BLE001
        raise PackError(f'STEP 读取失败 ({step_path}): {e}') from e
    solids = []
    exp = TopExp_Explorer(shape, TopAbs_SOLID)
    while exp.More():
        solids.append(TopoDS.Solid_s(exp.Current()))
        exp.Next()
    if not solids:
        raise PackError(f'STEP 中没有 SOLID 实体: {step_path}')
    return shape, solids


def build_compound(solids: list, indices: list[int]) -> TopoDS_Compound:
    """把编号对应的实体放进一个新 compound（顺序 = indices 升序）。"""
    comp = TopoDS_Compound()
    builder = BRep_Builder()
    builder.MakeCompound(comp)
    for i in indices:
        builder.Add(comp, solids[i])
    return comp


def mesh_group(solids: list, indices: list[int], lin: float, ang: float):
    """对 group 的实体建 compound → BRepMesh_IncrementalMesh(lin, ang) → 逐面遍历 / 面积加权法线。

    网格化本体直接调用 append_models.mesh_shape（即仓库 convert_step_models.py 的同一实现）。
    """
    comp = build_compound(solids, indices)
    try:
        pos, nrm, idx = am.mesh_shape(comp, lin, ang)
    except Exception as e:  # noqa: BLE001
        raise PackError(f'实体 {indices} 网格化失败: {e}') from e
    return pos, nrm, idx


def split_models(pack_json: Path, steps_dir: Path, config_json: Path, out_dir: Path | None) -> dict:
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
    if out_dir.exists() and not out_dir.is_dir():
        raise PackError(f'--out 已存在且不是目录: {out_dir}')

    t0 = time.time()
    raw_json_bytes = pack_json.read_bytes()
    in_meta = am.load_json_strict(pack_json, '输入 models.json')
    in_blob = bin_path.read_bytes()
    am.validate_input_meta(in_meta, len(in_blob))
    if len(in_blob) % 4 != 0:
        raise PackError(f'输入 models.bin 长度 {len(in_blob)} 不是 4 的倍数，无法无改动地在其末尾对齐追加')
    cfg, new_keys = validate_split_config(am.load_json_strict(config_json, '--config'), in_meta['models'])
    n_groups = len(new_keys)
    print(f'[split] 复用追加管线: {APPEND_PATH}', flush=True)
    print(f'[split] 输入包: {pack_json}  models={len(in_meta["models"])}  totalTris={in_meta["totalTris"]}  '
          f'bin={len(in_blob)} B  sha256(json)={am._sha256(raw_json_bytes)[:16]}…  sha256(bin)={am._sha256(in_blob)[:16]}…', flush=True)
    print(f'[split] 待追加 {n_groups} 个模型条目: {new_keys}', flush=True)

    blob = bytearray(in_blob)
    new_entries: dict = {}
    expected_segments: dict = {}
    solid_inventory: dict = {}
    group_solids: dict = {}
    done = 0
    for step_name, c in cfg.items():
        step_path = steps_dir / c['file']
        if not step_path.is_file():
            raise PackError(f'config[{step_name}].file 指向的 STEP 不存在: {step_path}')
        ts = time.time()
        _shape, solids = load_solids(step_path)
        nsol = len(solids)
        solid_inventory[step_name] = nsol
        print(f'[step] {step_name}: {c["file"]}  实体数(SOLID 遍历序) = {nsol}  material={c["material"]} '
              f'lin={c["lin"]} ang={c["ang"]} origin_raw={c["origin_raw"]}  ({time.time() - ts:.1f}s)', flush=True)

        # 实体编号范围 / 跨组互斥校验
        owner: dict[int, str] = {}
        for key, g in c['groups'].items():
            for s in g['solids']:
                if s >= nsol:
                    raise PackError(f'config[{step_name}].groups[{key}] 的实体编号 {s} 越界（该 STEP 只有 {nsol} 个实体: 0..{nsol - 1}）')
                if s in owner:
                    raise PackError(f'config[{step_name}] 的实体编号 {s} 同时出现在 group {owner[s]!r} 与 {key!r}（同一 STEP 的 group 不得共享实体）')
                owner[s] = key
        used = sorted(owner)
        unassigned = [i for i in range(nsol) if i not in owner]
        print(f'       group 划分: ' + '; '.join(f'{k}(part={g["part"]})={g["solids"]}' for k, g in c['groups'].items()), flush=True)
        print(f'       已分配 {len(used)}/{nsol} 个实体；未分配: {unassigned if unassigned else "无"}', flush=True)

        R = np.asarray(c['rot_rows'], dtype=np.float64)
        o = np.asarray(c['origin_raw'], dtype=np.float64)
        for key, g in c['groups'].items():
            done += 1
            tg = time.time()
            raw_pos, raw_nrm, raw_idx = mesh_group(solids, g['solids'], c['lin'], c['ang'])
            if len(raw_pos) == 0 or len(raw_idx) == 0:
                raise PackError(f'{key}: 实体 {g["solids"]} 网格化为空')
            if not (np.isfinite(raw_pos).all() and np.isfinite(raw_nrm).all()):
                raise PackError(f'{key}: 原始网格含 NaN/Inf')
            raw_bbox = [float(x) for x in raw_pos.min(0)] + [float(x) for x in raw_pos.max(0)]
            pos, nrm, idx, vol = am.normalize_rigid(raw_pos, raw_nrm, raw_idx, R, o)
            if not (np.isfinite(pos).all() and np.isfinite(nrm).all()):
                raise PackError(f'{key}: 归一化后网格含 NaN/Inf')
            entry_cfg = {'part': g['part'], 'file': c['file'], 'material': c['material']}
            entry, segments = am.encode_entry(blob, entry_cfg, pos, nrm, idx, vol)
            if key in new_entries:
                raise PackError(f'内部错误：重复 key {key}')
            new_entries[key] = entry
            expected_segments[key] = segments
            group_solids[key] = list(g['solids'])
            print(f'[{done}/{n_groups}] {key}: part={g["part"]} solids={g["solids"]} ({len(g["solids"])} 个实体)  '
                  f'raw_bbox={[round(x, 3) for x in raw_bbox]}', flush=True)
            print(f'      verts={entry["verts"]} tris={entry["tris"]} {"uint16" if entry["idx16"] else "uint32"} '
                  f'volume={entry["volume"]} app_bbox={entry["bbox"]}  ({time.time() - tg:.1f}s)', flush=True)

    total_tris = in_meta['totalTris'] + sum(e['tris'] for e in new_entries.values())

    # 组装输出 JSON（既有条目对象原样深拷贝；新条目按配置顺序追加在后）
    meta = copy.deepcopy(in_meta)
    meta['generated'] = time.strftime('%Y-%m-%d')
    meta['totalTris'] = total_tris
    meta['models'].update(new_entries)
    newline = '\r\n' if b'\r\n' in raw_json_bytes else '\n'
    out_json_bytes = json.dumps(meta, ensure_ascii=False, indent=1).replace('\n', newline).encode('utf-8')
    out_blob = bytes(blob)

    # ---- 严格自检（直接调用 append_models.run_self_check）：重新解析“即将写出的字节” ----
    reparsed = am.load_json_strict_bytes(out_json_bytes)
    report = am.run_self_check(in_meta, in_blob, reparsed, out_blob, list(new_entries.keys()), expected_segments)
    for key in new_entries:
        if not am.strict_equal(reparsed['models'][key], new_entries[key]):
            raise PackError(f'自检失败: 新条目 {key} 序列化往返后不一致')
    input_json_roundtrip = (json.dumps(in_meta, ensure_ascii=False, indent=1).replace('\n', newline).encode('utf-8')
                            == raw_json_bytes)

    # ---- 全部通过后才写出（先 bin 后 json，原子替换） ----
    out_dir_resolved = out_dir.resolve()
    files = [('models.bin', out_blob), ('models.json', out_json_bytes)]
    am._atomic_write(out_dir, files)
    if (out_dir / 'models.bin').read_bytes() != out_blob or (out_dir / 'models.json').read_bytes() != out_json_bytes:
        raise PackError('写出后回读发现磁盘内容与自检对象不一致（其它进程并发修改？）')

    print('[self-check] 全部通过（append_models.run_self_check）：')
    print(f'  ① 模型总数 = 既有 {report["old_count"]} + 新增 {report["new_count"]} = {report["total_count"]}')
    print(f'  ② 既有 {report["old_count"]} 条 × {len(FIELDS)} 字段逐字段（含类型）与输入完全相同')
    print(f'  ③ bin 既有前缀 {report["old_bin_len"]} B 与输入逐字节相同；复核既有区间 {report["old_segments_checked"]} 段')
    for key, s in report['new_models'].items():
        print(f'  ④ 新条目 {key}: verts={s["verts"]} tris={s["tris"]} {s["idx"]} bbox={s["bbox"]} volume={s["volume"]} '
              f'pos={s["pos"]} nrm={s["nrm"]} idx@{s["idx_off"]} 追加 {s["bytes"]} B；'
              f'法线模长∈[{s["normal_norm_min"]:.4f}, {s["normal_norm_max"]:.4f}]（零法线 {s["zero_normals"]} 个）')
    print(f'  totalTris = {report["old_total_tris"]} + {report["new_tris"]} = {report["total_tris"]}')
    print(f'  bin 长度 = {report["old_bin_len"]} → {report["new_bin_len"]} B（追加 {report["new_bin_len"] - report["old_bin_len"]} B）')
    print(f'  输入 JSON 可被同一序列化器逐字节重现: {input_json_roundtrip}（信息项；硬门槛是逐字段比对）')
    print(f'[write] 输出目录: {out_dir_resolved}')
    print(f'        models.json {len(out_json_bytes)} B sha256={am._sha256(out_json_bytes)}')
    print(f'        models.bin  {len(out_blob)} B sha256={am._sha256(out_blob)}')
    print(f'[done] 模型数 {report["old_count"]} → {report["total_count"]}，耗时 {time.time() - t0:.1f}s')
    return dict(report=report, out_dir=str(out_dir_resolved), json_sha256=am._sha256(out_json_bytes),
                bin_sha256=am._sha256(out_blob), input_json_roundtrip=input_json_roundtrip,
                solid_inventory=solid_inventory, group_solids=group_solids)


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(
        description='按实体拆分 STEP 并追加进现有模型包（models.json / models.bin）；既有条目与既有 bin 前缀保持不变。')
    ap.add_argument('--pack', required=True, help='现有 models.json 路径（models.bin 必须与其同目录）')
    ap.add_argument('--steps', required=True, help='STEP 文件所在目录')
    ap.add_argument('--config', required=True, help='拆分配置 JSON（STEP → groups）')
    ap.add_argument('--out', default=None, help='输出目录（缺省：原地更新 --pack 所在目录；建议显式给 --out 指向副本目录）')
    args = ap.parse_args(argv)
    try:
        split_models(Path(args.pack), Path(args.steps), Path(args.config), Path(args.out) if args.out else None)
    except PackError as e:
        print(f'ERROR: {e}', file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
