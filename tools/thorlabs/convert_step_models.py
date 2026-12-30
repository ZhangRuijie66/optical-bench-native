#!/usr/bin/env python3
"""把 Thorlabs 官方 STEP 模型转换为光学平台使用的紧凑网格包。

依赖：cadquery-ocp (OCP) + vtk（仅用于 STEP 读取/三角化）、numpy。
用法：python tools/thorlabs/convert_step_models.py --steps <STEP 目录> --out assets/thorlabs

输出：
  assets/thorlabs/models.json  每个模型的元数据（包围盒、顶点数、偏移、原材料型号/URL）
  assets/thorlabs/models.bin   顶点 float32 + 法向 int8 + 索引 uint16/uint32
  tools/thorlabs/manifest.json 型号 → Thorlabs 官方 STEP 来源清单（可追溯）
"""
import argparse
import hashlib
import json
import math
import os
import sys
import time

import numpy as np

from OCP.STEPControl import STEPControl_Reader
from OCP.IFSelect import IFSelect_RetDone
from OCP.BRepMesh import BRepMesh_IncrementalMesh
from OCP.TopExp import TopExp_Explorer
from OCP.TopAbs import TopAbs_FACE, TopAbs_REVERSED, TopAbs_SOLID
from OCP.TopoDS import TopoDS
from OCP.BRep import BRep_Tool
from OCP.TopLoc import TopLoc_Location
from OCP.Bnd import Bnd_Box
from OCP.BRepBndLib import BRepBndLib

SQ = 1 / math.sqrt(2)

SM1_TUBES = ['SM1L03', 'SM1L05', 'SM1L10', 'SM1L15', 'SM1L20', 'SM1L25', 'SM1L30', 'SM1L35', 'SM1L40']
SM2_TUBES = ['SM2L03', 'SM2L05', 'SM2L10', 'SM2L15', 'SM2L20', 'SM2L27', 'SM2L30']
POSTS = ['TR50', 'TR100', 'TR150', 'TR200', 'TR250', 'TR300']

# R 的三行分别是“应用坐标系 X/Y/Z 轴在原始 STEP 坐标系中的方向”；t 为平移。
# 目标约定（与 app 的元件/结构件局部系一致）：
#   Z = 光轴 / 竖直向上轴，Y = 高度轴（向上，装接杆的一侧在 -Y），原点 = 光学中心或几何中心。
SPECS = []
for p in SM1_TUBES:
    SPECS.append(dict(key=p, part=p, file=f'{p}.step', material='black', lin=0.18, ang=0.55, norm='axis_center'))
for p in SM2_TUBES:
    SPECS.append(dict(key=p, part=p, file=f'{p}.step', material='black', lin=0.20, ang=0.55, norm='axis_center'))
for i, p in enumerate(POSTS):
    SPECS.append(dict(key=p, part=f'{p}/M', file=f'{p}_M.step', material='silver', lin=0.12, ang=0.5, norm='axis_y_bottom'))
SPECS += [
    dict(key='SM1RC', part='SM1RC', file='SM1RC.step', material='black', lin=0.15, ang=0.5, t=(0, 0, -5.08)),
    dict(key='SM2RC', part='SM2RC/M', file='SM2RC_M.step', material='black', lin=0.18, ang=0.55, t=(0, 0, -6.35)),
    dict(key='LMR1', part='LMR1/M', file='LMR1_M.step', material='black', lin=0.12, ang=0.5, t=(9.52, -8.23, -1.76)),
    dict(key='LMR2', part='LMR2/M', file='LMR2_M.step', material='black', lin=0.15, ang=0.55, t=(31.16, 32.34, -14.5)),
    dict(key='KM100', part='KM100', file='KM100.step', material='black', lin=0.24, ang=0.62, norm='km100'),
    dict(key='KM200', part='KM200', file='KM200.step', material='black', lin=0.35, ang=0.75, norm='km200'),
    dict(key='KCB1', part='KCB1/M', file='KCB1_M.step', material='black', lin=0.38, ang=0.78, norm='kcb1'),
    dict(key='CP33', part='CP33', file='CP33.step', material='black', lin=0.20, ang=0.60),
    dict(key='LCP34', part='LCP34/M', file='LCP34_M.step', material='black', lin=0.28, ang=0.68, t=(2.44, -5.4, 2.38)),
    dict(key='C4W', part='C4W', file='C4W.step', material='black', lin=0.22, ang=0.62),
    dict(key='CCM1-BS013', part='CCM1-BS013/M', file='CCM1-BS013_M.step', material='black', lin=0.22, ang=0.62),
    dict(key='ER2', part='ER2', file='ER2.step', material='silver', lin=0.22, ang=0.6, norm='axis_center'),
    dict(key='PB1', part='PB1', file='PB1.step', material='black', lin=0.15, ang=0.55, norm='pb1'),
    dict(key='DT12XY', part='DT12XY/M', file='DT12XY_M.step', material='black', lin=0.42, ang=0.82, t=(15.22, -18.85, 16.04)),
    dict(key='RP005', part='RP005/M', file='RP005_M.step', material='black', lin=0.45, ang=0.85,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0))),
    dict(key='LPVISE100-A', part='LPVISE100-A', file='LPVISE100-A.step', material='optic', lin=0.10, ang=0.45,
         t=(-1.53, -0.84, 2.23)),
    # Ø12.7 mm 接杆支架（PH 系列，弹簧式六角锁定手拧螺丝）：转成 Z 向上、底面 z=0、螺纹手拧螺丝朝 -Y
    dict(key='PH1', part='PH1/M', file='PH1_M.step', material='black', lin=0.28, ang=0.68,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(0, 0, 12.7)),
    dict(key='PH1.5', part='PH1.5/M', file='PH1.5_M.step', material='black', lin=0.28, ang=0.68,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(0, 0, 19.05)),
    dict(key='PH50', part='PH50/M', file='PH50_M.step', material='black', lin=0.28, ang=0.68,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(0.25, -5.26, 19.17)),
    dict(key='PH75', part='PH75/M', file='PH75_M.step', material='black', lin=0.28, ang=0.68,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(-1.39, -4.76, 31.95)),
    dict(key='PH100', part='PH100/M', file='PH100_M.step', material='black', lin=0.28, ang=0.68,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(-1.39, -4.76, 44.45)),
    dict(key='PH150', part='PH150/M', file='PH150_M.step', material='black', lin=0.28, ang=0.68,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(-1.39, -4.76, 69.45)),
    # BE1/M 底座转接件（Ø31.8 mm 圆盘 + M6 螺柱）：底面 z=0，螺柱朝 +Z 插入接杆支架底部
    dict(key='BE1', part='BE1/M', file='BE1_M.step', material='silver', lin=0.20, ang=0.6,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(0, 0, 4.7)),
    # CF125C/M 叉式压块 + M6 松不脱螺丝：按实体拆成两个网格（压块本体 CF125C 与可动螺丝 CF125C-SCREW）
    # 卧放：U 形卡口圆心在原点、压块本体底面 z=0、长臂朝 -Y；螺丝网格以自身轴心为原点
    dict(key='CF125C', part='CF125C/M', file='CF125C_M.step', material='silver', lin=0.22, ang=0.6,
         R=((1, 0, 0), (0, 0, -1), (0, 1, 0)), t=(0, 0, 6.6), split='fork_screw'),
    # ── 追加的 4 个官方模型（2026-12-19，按 append 模式加入模型包；params = R·(raw − origin)，t = −R·origin） ──
    # ⚠ K5X1 / KC5X1 现在在模型包里是**拆分件**（frame + cell 两条：K5X1 + K5X1-CELL，KC5X1 + KC5X1-CELL），
    #   不是整体网格。本 SPECS 的这两条仍是整体写法（只作原点/旋转参数的出处）；全量重生成前必须按拆分处理：
    #   用 split_models.py（solids 取 groups.frame / groups.cell）→ repack_models.py 两步，
    #   或把这里改成一条出两份 emit。直接跑本脚本会把 K5X1 / KC5X1 还原成整体网格并丢掉 *-CELL。
    # K5X1 五轴调整架：光轴 raw Z 过 (25.4, 25.4)，origin (25.4, 25.4, −13.05)；app_x=raw_y, app_y=−raw_x, app_z=raw_z
    # （绕 Z 转 −90°，把 raw +X 接杆面转到 app −Y）。接杆孔沿光轴 z=+3.398（MountSpecs.LugOffsetMm）。
    dict(key='K5X1', part='K5X1', file='K5X1.step', material='black', lin=0.24, ang=0.62,
         R=((0, 1, 0), (-1, 0, 0), (0, 0, 1)), t=(-25.4, 25.4, 13.05)),
    # KC5X1 五轴调整架（兼容 30 mm 笼式）：光轴 raw X，origin (26.99, 0, 0)；在 frames-confirm 给的 R 上再绕 app Y
    # 转 180°，让机身朝 +Z（与 KM100 / K5X1 一致）。接杆孔沿光轴 z=+7.62（MountSpecs.LugOffsetMm）。
    dict(key='KC5X1', part='KC5X1', file='KC5X1.step', material='black', lin=0.24, ang=0.62,
         R=((0, 1, 0), (0, 0, -1), (-1, 0, 0)), t=(0.0, 0.0, 26.99)),
    # DFM1T3 滤光片立方体插片：X/Z 两通道同构（45° 二向色镜面），取 Z 通道为光轴；origin (4.04, 26.57, 35.33)；无接杆孔。
    dict(key='DFM1T3', part='DFM1T3', file='DFM1T3.step', material='black', lin=0.24, ang=0.62,
         t=(-4.04, -26.57, -35.33)),
    # HCS010 RMS 螺纹物镜座（挠性位移台用）：origin (−7.84, 8.83, 24.95)；无接杆孔；最低点是中央凸榫。
    dict(key='HCS010', part='HCS010', file='HCS010.step', material='black', lin=0.24, ang=0.62,
         t=(7.84, -8.83, -24.95)),
]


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


def extract_fork_screw(path, lin_defl, ang_defl):
    """按实体拆分 CF125C/M：最大实体为压块本体，其余实体（螺丝/垫圈/卡簧）合并为可动螺丝。"""
    shape = load_shape(path)
    solids = []
    exp = TopExp_Explorer(shape, TopAbs_SOLID)
    while exp.More():
        solids.append(TopoDS.Solid_s(exp.Current()))
        exp.Next()
    def bbox_vol(s):
        b = Bnd_Box(); BRepBndLib.Add_s(s, b); g = b.Get()
        return max(0.0, g[3] - g[0]) * max(0.0, g[4] - g[1]) * max(0.0, g[5] - g[2])
    fork_i = max(range(len(solids)), key=lambda i: bbox_vol(solids[i]))
    def cat(meshes):
        pos = np.concatenate([m[0] for m in meshes])
        nrm = np.concatenate([m[1] for m in meshes])
        idx = []; base = 0
        for m in meshes:
            idx.append(m[2] + base); base += len(m[0])
        return pos, nrm, np.concatenate(idx)
    fork = mesh_shape(solids[fork_i], lin_defl, ang_defl)
    screw = cat([mesh_shape(s, lin_defl, ang_defl) for i, s in enumerate(solids) if i != fork_i])
    return fork, screw


def signed_volume(pos, idx):
    v0 = pos[idx[:, 0]].astype(np.float64)
    v1 = pos[idx[:, 1]].astype(np.float64)
    v2 = pos[idx[:, 2]].astype(np.float64)
    return float(np.einsum('ij,ij->i', v0, np.cross(v1, v2)).sum() / 6.0)


def rev_axis(dims):
    # 回转体：与轴垂直的两个方向尺寸相等（短套管可能直径 > 长度）
    errs = [abs(dims[(k + 1) % 3] - dims[(k + 2) % 3]) for k in range(3)]
    return int(np.argmin(errs))


def axis_center(pos):
    dims = pos.max(0) - pos.min(0)
    ax = rev_axis(dims)
    if ax == 0:  # x -> z
        p = np.stack([pos[:, 1], pos[:, 2], pos[:, 0]], axis=1)
    elif ax == 1:  # y -> z
        p = np.stack([pos[:, 0], -pos[:, 2], pos[:, 1]], axis=1)
    else:
        p = pos.copy()
    c = (p.max(0) + p.min(0)) / 2
    return p - c, lambda nr: nr


def axis_y_bottom(pos):
    # 接杆：raw Y 为长轴，底部 y=0；映射到 Z 轴，底面在 z=0，XY 居中
    p = np.stack([pos[:, 0], -pos[:, 2], pos[:, 1]], axis=1)
    c = (p.max(0) + p.min(0)) / 2
    p[:, 0] -= c[0]
    p[:, 1] -= c[1]
    p[:, 2] -= p[:, 2].min()
    return p, lambda nr: nr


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


def norm_km100(pos):
    # 原始：光轴 = Y，正面 y=-2.52，孔心 (x=0.08, z=-1.09)，Z 向上
    R = ((-1, 0, 0), (0, 0, 1), (0, 1, 0))
    c = np.array([0.08, -2.52, -1.09])
    t = -(np.asarray(R) @ c)
    return make_affine(R, t)


def norm_km200(pos):
    # 原始：光轴 = Z，正面 z=+11.43，孔心 (38.1, 38.1)
    R = ((-1, 0, 0), (0, 1, 0), (0, 0, -1))
    c = np.array([38.1, 38.1, 11.43])
    t = -(np.asarray(R) @ c)
    return make_affine(R, t)


def norm_kcb1(pos):
    # 原始：45° 光学面法向 = (1,0,1)/√2，立方体中心 (24.13,24.13,24.13)，Y 向上
    # 取 +diag 为 +Z（镜架主体在 +Z 一侧），两个正交笼轴落在 (X±Z)/√2 方向
    c = np.array([24.13, 24.13, 24.13])
    R = np.array([[SQ, 0, -SQ], [0, 1, 0], [SQ, 0, SQ]])
    t = -(R @ c)
    return make_affine(R, t)


def norm_pb1(pos):
    # 原始：薄轴 = Y（圆盘在 XZ 面），圆心 (x=23.6, z=48.14)，底面 y=28.05
    R = ((1, 0, 0), (0, 0, -1), (0, 1, 0))
    c = np.array([23.6, 28.05, 48.14])
    t = -(np.asarray(R) @ c)
    return make_affine(R, t)


NORMS = {
    'axis_center': lambda pos: axis_center(pos),
    'axis_y_bottom': lambda pos: axis_y_bottom(pos),
    'km100': norm_km100,
    'km200': norm_km200,
    'kcb1': norm_kcb1,
    'pb1': norm_pb1,
}


def normalize_spec(sp, pos, nrm, idx):
    R = sp.get('R')
    if R is not None:
        apply = make_affine(R, sp.get('t', (0, 0, 0)))
        pos, nrm = apply(pos.astype(np.float64), nrm.astype(np.float64))
    elif sp.get('norm'):
        res = NORMS[sp['norm']](pos.astype(np.float64))
        if isinstance(res, tuple) and callable(res[1]):
            p2, _nfn = res
            if sp['norm'] == 'axis_center':
                d = pos.max(0) - pos.min(0)
                ax = rev_axis(d)
                if ax == 0:
                    nrm = np.stack([nrm[:, 1], nrm[:, 2], nrm[:, 0]], axis=1)
                elif ax == 1:
                    nrm = np.stack([nrm[:, 0], -nrm[:, 2], nrm[:, 1]], axis=1)
            elif sp['norm'] == 'axis_y_bottom':
                nrm = np.stack([nrm[:, 0], -nrm[:, 2], nrm[:, 1]], axis=1)
            pos = p2.astype(np.float32)
            ln = np.linalg.norm(nrm, axis=1, keepdims=True)
            ln[ln < 1e-12] = 1.0
            nrm = (nrm / ln).astype(np.float32)
        else:
            pos, nrm = res(pos.astype(np.float64), nrm.astype(np.float64))
    else:
        tvec = np.asarray(sp.get('t', (0, 0, 0)), dtype=np.float64)
        pos = pos.astype(np.float64) + tvec
    pos = np.asarray(pos, dtype=np.float32)
    nrm = np.asarray(nrm, dtype=np.float32)
    vol = signed_volume(pos, idx)
    if vol < 0:
        idx = idx[:, [0, 2, 1]].copy()
        nrm = -nrm
        vol = -vol
    return pos, nrm, idx, vol


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--steps', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--manifest', default=None)
    ap.add_argument('--force', action='store_true',
                    help='允许覆盖现有模型包里本脚本不认识的条目（例如五轴架拆分出的 *-CELL 条目）')
    args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True)
    asset_index = {}
    for cand in ('assets.json', os.path.join(os.path.dirname(args.steps), 'assets.json')):
        if os.path.exists(cand):
            asset_index = json.load(open(cand, encoding='utf8'))
            break

    blob = bytearray()
    models = {}
    manifest = []
    total_tris = 0
    t0 = time.time()

    def emit(key, sp, part, pos, nrm, idx, vol, title):
        nonlocal total_tris
        vcount = len(pos)
        use16 = vcount < 65536
        idx_arr = idx.astype(np.uint16) if use16 else idx.astype(np.uint32)
        n8 = np.clip(np.round(nrm * 127.0), -127, 127).astype(np.int8)
        while len(blob) % 4:
            blob.append(0)
        off_pos = len(blob)
        blob.extend(pos.astype('<f4').tobytes())
        off_nrm = len(blob)
        blob.extend(n8.tobytes())
        while len(blob) % 4:
            blob.append(0)
        off_idx = len(blob)
        blob.extend(idx_arr.astype('<u2' if use16 else '<u4').tobytes())
        bbox = [float(x) for x in pos.min(0)] + [float(x) for x in pos.max(0)]
        src = asset_index.get(part, {})
        step_asset = next((a for a in src.get('assets', []) if a.get('group', '').lower() == 'step'), None)
        models[key] = dict(
            part=part, file=sp['file'], material=sp['material'], verts=vcount, tris=int(len(idx)),
            idx16=use16, pos=off_pos, nrm=off_nrm, idx=off_idx, bbox=[round(x, 3) for x in bbox],
            volume=round(vol, 1),
        )
        manifest.append(dict(key=key, part=part, title=title, stepFile=step_asset['name'] if step_asset else sp['file'],
                             stepUrl=step_asset['url'] if step_asset else None))
        total_tris += len(idx)
        print(f'{key:14s} v={vcount:6d} t={len(idx):6d} {"u16" if use16 else "u32"} vol={vol:9.1f} bbox={[round(x,1) for x in bbox]}', flush=True)

    for sp in SPECS:
        path = os.path.join(args.steps, sp['file'])
        if not os.path.exists(path):
            print('SKIP (missing file)', sp['key'], path)
            continue
        ts = time.time()
        part = sp['part']
        title = asset_index.get(part, {}).get('title')
        if sp.get('split') == 'fork_screw':
            fork_mesh, screw_mesh = extract_fork_screw(path, sp['lin'], sp['ang'])
            fpos, fnrm, fidx, fvol = normalize_spec(sp, *fork_mesh)
            emit(sp['key'], sp, part, fpos, fnrm, fidx, fvol, title)
            spos, snrm, sidx, svol = normalize_spec(sp, *screw_mesh)
            # 螺丝网格以自身轴心为原点（xy 居中），z 保留归一化后的装配高度（螺丝头在上、螺柱尖在下）
            axis = np.array([(spos[:, 0].min() + spos[:, 0].max()) / 2, (spos[:, 1].min() + spos[:, 1].max()) / 2, 0], dtype=np.float32)
            spos = spos - axis
            svol = signed_volume(spos, sidx)
            emit(sp['key'] + '-SCREW', sp, part, spos, snrm, sidx, svol, (title or '') + '（松不脱螺丝）')
            print(f'  split done in {time.time()-ts:.1f}s', flush=True)
            continue
        pos, nrm, idx = extract_mesh(path, sp['lin'], sp['ang'])
        pos, nrm, idx, vol = normalize_spec(sp, pos, nrm, idx)
        emit(sp['key'], sp, part, pos, nrm, idx, vol, title)

    # 覆盖前守卫：现有包里有本脚本不会生成的条目（如 append / split 产出的 K5X1-CELL）时拒绝静默覆盖，
    # 否则一次全量重生成就会把拆分网格悄悄丢掉，加载器随后找不到可动座。
    existing_json = os.path.join(args.out, 'models.json')
    if os.path.exists(existing_json) and not args.force:
        try:
            old_models = json.load(open(existing_json, encoding='utf8')).get('models', {})
        except Exception:
            old_models = {}
        lost = sorted(k for k in old_models if k not in models)
        if lost:
            raise SystemExit(
                f'拒绝覆盖：{existing_json} 里有本次不会生成的条目 {lost}（可能来自 split/append）。'
                f'确需全量重建请加 --force，或改用 append_models.py 追加新条目。')

    meta = dict(
        source='Thorlabs 官方 3D CAD (STEP) 模型，经 tools/thorlabs/convert_step_models.py 转换为三角网格',
        generated=time.strftime('%Y-%m-%d'),
        totalTris=total_tris,
        binSha256=hashlib.sha256(bytes(blob)).hexdigest(),
        models=models,
    )
    with open(os.path.join(args.out, 'models.json'), 'w', encoding='utf8') as f:
        json.dump(meta, f, ensure_ascii=False, indent=1)
    with open(os.path.join(args.out, 'models.bin'), 'wb') as f:
        f.write(blob)
    if args.manifest:
        os.makedirs(os.path.dirname(args.manifest), exist_ok=True)
        with open(args.manifest, 'w', encoding='utf8') as f:
            json.dump(manifest, f, ensure_ascii=False, indent=1)
    print(f'DONE models={len(models)} tris={total_tris} bin={len(blob)/1e6:.2f} MB elapsed={time.time()-t0:.1f}s')


if __name__ == '__main__':
    main()
