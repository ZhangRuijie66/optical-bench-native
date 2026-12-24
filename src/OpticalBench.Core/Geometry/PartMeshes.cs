using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Geometry;

/// <summary>
/// 零件网格：底座 / 接杆支架 / 接杆 / 镜架 / 压块 / 螺丝，各自独立成件。
/// 主路径用嵌入的 Thorlabs 官方 STEP 模型（<see cref="OfficialModels"/>），缺失时按网站 app.js 的程序化几何回退。
/// <para>
/// 位姿全部来自 <see cref="AssemblyResolver"/>：套筒底面坐在 <c>BottomZ</c>、接杆底端 = 套筒底面 + 插入深度、
/// 镜架用解析出的中心与朝向（<see cref="ElementBasis"/>）烘焙、压块绕装配体轴线旋转、螺丝沿腰形槽滑动。
/// 单独摆在桌面上（没挂到父零件上）的接杆会平躺，光学件平躺由 <see cref="SceneGeometry"/> 处理。
/// </para>
/// <para>
/// 全部零件 <c>IsPickable = true</c>、<c>IsBody = false</c>（IsBody 只给光学件本体），Tag = 零件 id。
/// </para>
/// </summary>
public static class PartMeshes
{
    /// <summary>生成一个零件的全部网格。</summary>
    /// <param name="scene">场景（查镜架里装的光学件）</param>
    /// <param name="resolved">装配解析结果</param>
    /// <param name="part">零件</param>
    /// <param name="isDark">深色主题</param>
    /// <param name="back">背光侧符号（±1），只影响镜架的朝向细节</param>
    public static IReadOnlyList<MeshPart> Build(Scene scene, ResolvedScene resolved, Part part,
        bool isDark, int back = 1)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(part);

        var state = resolved.Part(part.Id);
        if (state is null) return [];

        var parts = new List<MeshPart>();
        void AddPart(MeshData data, MaterialSpec mat, string? role = null)
        {
            if (data.VertexCount == 0 || data.Indices.Length == 0) return;
            parts.Add(new MeshPart
            {
                Tag = role is null ? part.Id : part.Id + "#" + role,
                Positions = data.Positions,
                Normals = data.Normals,
                Indices = data.Indices,
                Uvs = data.Uvs,
                Material = mat,
                IsBody = false,
                IsPickable = true,
            });
        }

        bool Official(string key, Func<MeshData, MeshData> transform, MaterialSpec? overrideMaterial = null, string? role = null)
        {
            var m = OfficialModels.Get(key);
            if (m is null) return false;
            var data = transform(MeshData.FromArrays(m.Positions, m.Normals, m.Indices));
            AddPart(data, overrideMaterial ?? MeshMaterials.Official(m.Material, isDark), role);
            return true;
        }

        var axis = new Vector3(state.Axis.X, state.Axis.Y, 0f);

        switch (part.Kind)
        {
            case PartKind.Base:
            {
                if (!Official(part.ModelKey, d => d.BakeWorld(axis)))
                    MountMeshes.BuildProceduralStage((data, mat) => AddPart(data, mat), part.ModelKey, axis, isDark);
                AddBaseKnobs(part, axis, isDark, (data, mat, role) => AddPart(data, mat, role));
                break;
            }

            case PartKind.Holder:
            {
                var origin = axis + new Vector3(0, 0, (float)state.BottomZ);
                if (!Official(part.ModelKey, d => d.BakeWorld(origin)))
                {
                    // 程序化回退：等径圆筒
                    float h = (float)(state.TopZ - state.BottomZ);
                    AddPart(MeshPrimitives.Cylinder(15f, h, 32, new Vector3(0, 0, (float)state.BottomZ + h * 0.5f))
                        .BakeWorld(axis), MeshMaterials.Anodized(isDark));
                }
                AddHolderLockKnob(part, state, axis, isDark, (data, mat, role) => AddPart(data, mat, role));
                break;
            }

            case PartKind.Post:
            {
                bool loose = part.ParentId is null;
                if (loose)
                {
                    // 没插进套筒的接杆平躺在桌面上：模型竖直（z 0→L），绕 Y 转 90° 让它沿 X 躺平。
                    var model = OfficialModels.Get(part.ModelKey);
                    if (model is not null)
                    {
                        var data = MeshData.FromArrays(model.Positions, model.Normals, model.Indices)
                            .RotateY(90)
                            .Translate(axis);
                        AddPart(data, MeshMaterials.Official(model.Material, isDark));
                    }
                    else
                    {
                        float length = (float)AssemblyResolver.PostLength(part.ModelKey);
                        AddPart(MeshPrimitives.Cylinder((float)PartCatalog.PostDiameter * 0.5f, length, 24)
                                .RotateY(90)
                                .Translate(axis),
                            MeshMaterials.Steel(isDark));
                    }
                    parts = RestOnTable(parts);
                }
                else
                {
                    var origin = axis + new Vector3(0, 0, (float)state.BottomZ);
                    if (!Official(part.ModelKey, d => d.BakeWorld(origin)))
                    {
                        float length = (float)AssemblyResolver.PostLength(part.ModelKey);
                        AddPart(MeshPrimitives.Cylinder((float)PartCatalog.PostDiameter * 0.5f, length, 24,
                                new Vector3(0, 0, (float)state.BottomZ + length * 0.5f))
                            .BakeWorld(axis), MeshMaterials.Steel(isDark));
                    }
                }
                break;
            }

            case PartKind.Mount:
                BuildMount(scene, resolved, part, state, isDark, back,
                    (data, mat, role) => AddPart(data, mat, role), Official);
                break;

            case PartKind.Clamp:
            {
                var forkModel = OfficialModels.Get("CF125C");
                if (forkModel is null) break;   // 网站：没有官方模型就不生成压块

                var screw = scene.ChildrenOf(part.Id).FirstOrDefault(p => p.Kind == PartKind.Screw);
                ClampRig.EnsureState(part, screw);
                var st = ClampRig.ReadState(part, screw);
                double angle = st.AngleDeg;
                if (screw is not null && ClampRig.TryGetAnim(screw) is { } anim) angle = anim.AngleDeg;

                var forkMesh = MeshData.FromArrays(forkModel.Positions, forkModel.Normals, forkModel.Indices)
                    .RotateZ(angle + 90)
                    .Translate(axis);
                AddPart(forkMesh, MeshMaterials.Official(forkModel.Material, isDark));
                break;
            }

            case PartKind.Screw:
            {
                var screwModel = OfficialModels.Get("CF125C-SCREW");
                if (screwModel is null) break;

                var clamp = part.ParentId is null ? null : scene.FindPart(part.ParentId);
                if (clamp is null)
                {
                    // 还没装到压块上：立在桌面上
                    var loose = MeshData.FromArrays(screwModel.Positions, screwModel.Normals, screwModel.Indices)
                        .Translate(axis);
                    AddPart(loose, MeshMaterials.Official(screwModel.Material, isDark));
                    parts = RestOnTable(parts);
                    break;
                }

                var clampState = resolved.Part(clamp.Id);
                var st = ClampRig.ReadState(clamp, part);
                var anim = ClampRig.TryGetAnim(part);
                double angle = anim?.AngleDeg ?? st.AngleDeg;
                double screwR = anim?.ScrewR ?? st.ScrewR;
                // 没拧进去的螺丝不消失：悬在槽口正上方（松不脱螺丝不会从压块上拿掉）。
                double lift = anim?.Lift ?? (st.Fixed ? 0d : ClampRig.HoverLift);
                double spin = anim?.Spin ?? 0;
                double opacity = anim?.Opacity ?? 1;
                bool visible = (anim?.Visible ?? true) && opacity > 0.01;
                if (!visible) break;

                var center = clampState is null ? axis : new Vector3(clampState.Axis.X, clampState.Axis.Y, 0f);
                var mesh = MeshData.FromArrays(screwModel.Positions, screwModel.Normals, screwModel.Indices)
                    .RotateZ(spin)
                    .Translate(new Vector3(0, -(float)screwR, (float)lift))
                    .RotateZ(angle + 90)
                    .Translate(center);
                var mat = MeshMaterials.Official(screwModel.Material, isDark) with { Opacity = (float)opacity };
                AddPart(mesh, mat);
                break;
            }
        }

        return parts;
    }

    /// <summary>镜架网格：按 <see cref="MountSpec.Style"/> 分支，几何口径逐条对应网站 buildMountMesh。</summary>
    private static void BuildMount(Scene scene, ResolvedScene resolved, Part part, ResolvedPart state, bool isDark, int back,
        Action<MeshData, MaterialSpec, string?> addPart,
        Func<string, Func<MeshData, MeshData>, MaterialSpec?, string?, bool> official)
    {
        var spec = MountSpecs.TryGet(part.ModelKey, out var s)
            ? s
            : new MountSpec(part.ModelKey, part.ModelKey, "lmr", null, 0, [], false);

        var optic = scene.OpticIn(part.Id);
        var basis = ElementBasis.Of(state.Center, state.Yaw, state.Pitch, state.Roll, state.FaceBase);
        double dOpt = optic is null ? 25.4d : PartCatalog.OpticDiameter(optic);
        if (optic is null && spec.MaxOpticDiameter > 0) dOpt = Math.Min(dOpt, spec.MaxOpticDiameter);
        float r = MathF.Max(1f, (float)(dOpt * 0.5d));
        double lug = MountSpecs.LugOffset(spec, optic);

        void Head(MeshData local, MaterialSpec mat) => addPart(local.Bake(basis), mat, null);

        void AddCollar(float rr, float zc = 0f)
        {
            Head(MeshPrimitives.Torus(rr + 2, 2.6f, 10, 44).Translate(new Vector3(0, 0, zc)),
                MeshMaterials.Anodized(isDark));
            Head(MeshPrimitives.Box(14, 16, 10, new Vector3(0, -(rr + 8), zc)),
                MeshMaterials.Anodized(isDark));
        }

        switch (spec.Style)
        {
            case "tube":
            {
                var tube = MountSpecs.TubeInfo(spec);
                if (tube is null) { AddCollar(r); break; }
                var (series, ringKey, bodyOd, length) = tube.Value;
                float R = (float)bodyOd * 0.5f;

                if (spec.ModelKey is not null && official(spec.ModelKey, d => d.Bake(basis), null, null))
                {
                    // 官方套管 + 官方滑环（SM1RC / SM2RC，凸耳在 −Y 下方）；滑环可点（角色 slide = 轴向调焦）
                    double ringTurn = PartAdjustments.TryGet(part, "focus", out var focusDef)
                        ? PartAdjustments.Value(part, focusDef) * 45d : 0d;
                    if (!official(ringKey, d => d.RotateZ(ringTurn).Bake(basis), null, "slide"))
                        Head(MeshPrimitives.Box(14, 16, 10, new Vector3(0, -(R + 6), 0)),
                            MeshMaterials.Anodized(isDark));
                    break;
                }

                Head(MeshPrimitives.Cylinder(R, (float)length, 40), MeshMaterials.Anodized(isDark));
                foreach (var zz in new[] { -0.42, -0.28, 0.28, 0.42 })
                    Head(MeshPrimitives.Torus(R, 1.1f, 8, 40)
                            .Translate(new Vector3(0, 0, (float)(zz * length))),
                        MeshMaterials.MatteDark(isDark));
                Head(MeshPrimitives.Box(22, 16, 14, new Vector3(0, -(R + 6), 0)),
                    MeshMaterials.Anodized(isDark));
                break;
            }

            case "cage":
            {
                var cage = spec.Key == "LCP34" ? PartCatalog.Cage60 : PartCatalog.Cage;
                var plate = OfficialModels.Get(cage.Key);
                float lb;
                if (plate is not null)
                {
                    official(cage.Key, d => d.Bake(basis), null, null);
                    lb = plate.Bbox[1];
                }
                else
                {
                    Head(MeshPrimitives.Box((float)cage.Size, (float)cage.Size, (float)cage.Thick),
                        MeshMaterials.Anodized(isDark));
                    lb = -(float)(cage.Size * 0.5 + 4);
                }

                float sp = (float)cage.RodSpacing * 0.5f;
                // 同轴串起来的笼板共用一套笼杆：整条链只由链条第一块（沿轴最靠后的那块）画 4 根贯穿全链的长杆，
                // 杆穿进每一块笼板的笼孔、两端再伸出一截（伸展量 rodExt 可调）；其它笼板自己不画杆。
                var chain = CageChain.ChainOf(scene, resolved, part.Id);
                if (chain.Count >= 2)
                {
                    if (ReferenceEquals(chain[0].Part, part))
                    {
                        double ext = CageChain.RodExtension(scene, chain);
                        double zLo = chain[0].Along - chain[0].HalfThick - ext;
                        double zHi = chain[^1].Along + chain[^1].HalfThick + ext;
                        float len = MathF.Max(1f, (float)(zHi - zLo));
                        float zc = (float)((zLo + zHi) * 0.5);
                        for (int sx = -1; sx <= 1; sx += 2)
                            for (int sy = -1; sy <= 1; sy += 2)
                                Head(MeshPrimitives.Cylinder((float)cage.RodDiameter * 0.5f, len, 16)
                                        .Translate(new Vector3(sx * sp, sy * sp, zc)),
                                    MeshMaterials.Steel(isDark));
                    }
                }
                else
                {
                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int sy = -1; sy <= 1; sy += 2)
                        {
                            if (!official(cage.RodKey, d => d.Translate(new Vector3(sx * sp, sy * sp, 0)).Bake(basis), null, null))
                                Head(MeshPrimitives.Cylinder((float)cage.RodDiameter * 0.5f, 50.8f, 16)
                                        .Translate(new Vector3(sx * sp, sy * sp, 0)),
                                    MeshMaterials.Steel(isDark));
                        }
                }
                Head(MeshPrimitives.Box(16, 20, 10, new Vector3(0, lb - 4, 0)), MeshMaterials.Anodized(isDark));
                break;
            }

            case "cube":
            {
                bool isPrism = optic?.Type == ElementType.Prism;
                // 棱镜 faceBase=false：笼立方绕局部 X +90°，使其「Y 向上」对齐棱镜的局部 Z（竖直）
                Func<MeshData, MeshData> pg = isPrism ? d => d.RotateX(90).Bake(basis) : d => d.Bake(basis);

                var cube = OfficialModels.Get("C4W");
                if (cube is null)
                {
                    var box = MeshPrimitives.Box(40, 40, 40);
                    addPart(isPrism ? box.RotateX(90).Bake(basis) : box.Bake(basis),
                        new MaterialSpec(MaterialKind.Anodized, MeshMaterials.Color("MountAnodized", isDark),
                            0.25f, 0.5f, 0.6f), null);
                }
                else official("C4W", pg, null, null);

                for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        if (!official("ER2", d => pg(d.Translate(new Vector3(sx * 15, sy * 15, 0))), null, null))
                        {
                            var rod = MeshPrimitives.Cylinder(3, 50.8f, 16)
                                .Translate(new Vector3(sx * 15, sy * 15, 0));
                            addPart(isPrism ? rod.RotateX(90).Bake(basis) : rod.Bake(basis),
                                MeshMaterials.Steel(isDark), null);
                        }
                    }

                float cubeBottom = cube is not null ? cube.Bbox[1] : -32f;
                var lugLocal = MeshPrimitives.Box(16, 20, 10, new Vector3(0, cubeBottom - 4 - 4, 0));
                addPart(isPrism ? lugLocal.RotateX(90).Bake(basis) : lugLocal.Bake(basis),
                    MeshMaterials.Anodized(isDark), null);
                break;
            }

            case "kcb1":
            {
                var kcb = OfficialModels.Get("KCB1");
                if (kcb is null)
                {
                    AddCollar(r);
                    break;
                }
                official("KCB1", d => d.Bake(basis), null, null);
                // KCB1 两条正交笼轴在局部 (X+Z)/√2 与 (−X+Z)/√2，各穿 4 根 ER2
                float s2 = MathF.Sqrt(0.5f);
                foreach (var (dx, dz) in new[] { (s2, s2), (-s2, s2) })
                {
                    float px2 = dz, pz2 = -dx;
                    foreach (int sa in new[] { -1, 1 })
                        foreach (int sb in new[] { -1, 1 })
                        {
                            var x = sb * 15 * px2;
                            var y = sa * 15;
                            var z = sb * 15 * pz2;
                            if (!official("ER2", d => d.RotateY(MathF.Atan2(dx, dz) * 180f / MathF.PI)
                                    .Translate(new Vector3(x, y, z)).Bake(basis), null, null))
                            {
                                var rod = MeshPrimitives.Cylinder(3, 50.8f, 16)
                                    .RotateY(MathF.Atan2(dx, dz) * 180f / MathF.PI)
                                    .Translate(new Vector3(x, y, z));
                                Head(rod, MeshMaterials.Steel(isDark));
                            }
                        }
                }
                AddMountKnobs(part, "KCB1", basis, isDark, addPart);
                break;
            }

            case "km":
            {
                var key = spec.ModelKey ?? "KM100";
                if (spec.CellModelKey is not null)
                {
                    // 五轴调整架（K5X1 / KC5X1）：模型拆成「固定镜架 frame + 可动座 cell」两份网格，同一归一化坐标系。
                    // 固定镜架 = spec.ModelKey，按镜架中心烘焙（不动）；可动座 = spec.CellModelKey，
                    // 先在模型空间平移 PartAdjustments.FiveAxisOffset（x/y 垂直光轴、z 沿光轴）再烘焙——
                    // 与 AssemblyResolver 的光学件位移用的是同一个函数，光学件跟着可动座走。
                    var frame = OfficialModels.Get(key);
                    bool frameDrawn = frame is not null &&
                        official(key, d => (back < 0 ? d.RotateY(180) : d).Bake(basis), null, null);

                    var offset = PartAdjustments.FiveAxisOffset(part);
                    var cell = OfficialModels.Get(spec.CellModelKey);
                    // 可动座与固定镜架一样随背光侧 RotateY(180)，再平移 X/Y/Z 偏移（偏移在世界/基座方向与光学件一致），
                    // 否则 back = -1 时可动座会从背面戳出镜架。角色标签保留 "#cell" 仅供区分两份网格；
                    // 它不是调节角色，点按是否进调节模式由界面先查 PartAdjustments.TryGet 决定（B11）。
                    bool cellDrawn = cell is not null &&
                        official(spec.CellModelKey, d => (back < 0 ? d.RotateY(180) : d).Translate(offset).Bake(basis), null, "cell");

                    if (!frameDrawn)
                    {
                        // 官方模型缺失时的兜底：保持 km 的程序化环风格。
                        Head(MeshPrimitives.Torus(r + 3, 2.6f, 10, 44), MeshMaterials.Anodized(isDark));
                        Head(MeshPrimitives.Ring(r + 0.5f, r + 12, 48).Translate(new Vector3(0, 0, back * 5)),
                            MeshMaterials.Anodized(isDark));
                        foreach (var ang in new[] { 60, 120 })
                        {
                            float a = ang * MathF.PI / 180f;
                            Head(MeshPrimitives.Cylinder(3, 8, 14)
                                    .Translate(new Vector3((r + 6) * MathF.Cos(a), (r + 6) * MathF.Sin(a), back * 9)),
                                MeshMaterials.Steel(isDark));
                        }
                        Head(MeshPrimitives.Cylinder(4, 10, 16).Translate(new Vector3(0, -(r + 6), back * 8)),
                            MeshMaterials.Steel(isDark));
                        Head(MeshPrimitives.Box(16, 22, 12, new Vector3(0, -(r + 17), back * 4)),
                            MeshMaterials.Anodized(isDark));
                    }
                    if (!cellDrawn)
                    {
                        // 可动座模型缺失：画一份沿偏移的环（跟随 PartAdjustments.FiveAxisOffset）。
                        Head(MeshPrimitives.Ring(r + 0.5f, r + 12, 48)
                                .Translate(offset + new Vector3(0, 0, back * 5)),
                            MeshMaterials.Anodized(isDark));
                    }
                    AddMountKnobs(part, key, basis, isDark, addPart, back);
                    break;
                }

                var km = OfficialModels.Get(key);
                if (km is not null)
                {
                    official(key, d => (back < 0 ? d.RotateY(180) : d).Bake(basis), null, null);
                }
                else
                {
                    Head(MeshPrimitives.Torus(r + 3, 2.6f, 10, 44), MeshMaterials.Anodized(isDark));
                    Head(MeshPrimitives.Ring(r + 0.5f, r + 12, 48).Translate(new Vector3(0, 0, back * 5)),
                        MeshMaterials.Anodized(isDark));
                    foreach (var ang in new[] { 60, 120 })
                    {
                        float a = ang * MathF.PI / 180f;
                        Head(MeshPrimitives.Cylinder(3, 8, 14)
                                .Translate(new Vector3((r + 6) * MathF.Cos(a), (r + 6) * MathF.Sin(a), back * 9)),
                            MeshMaterials.Steel(isDark));
                    }
                    Head(MeshPrimitives.Cylinder(4, 10, 16).Translate(new Vector3(0, -(r + 6), back * 8)),
                        MeshMaterials.Steel(isDark));
                    Head(MeshPrimitives.Box(16, 22, 12, new Vector3(0, -(r + 17), back * 4)),
                        MeshMaterials.Anodized(isDark));
                }
                AddMountKnobs(part, key, basis, isDark, addPart, back);
                break;
            }

            case "platform":
            {
                var poly = optic is null
                    ? new List<Vector2> { new(-30, -17), new(30, -17), new(0, 34) }
                    : ElementMeshes.PrismPolygon(optic);
                float minX = poly.Min(p => p.X), maxX = poly.Max(p => p.X);
                float minY = poly.Min(p => p.Y), maxY = poly.Max(p => p.Y);
                float ph = (float)Math.Max(1, optic?.GetDouble("height", 50) ?? 50d);
                Head(MeshPrimitives.Box(maxX - minX + 14, maxY - minY + 14, 6,
                        new Vector3(0, 0, -(ph * 0.5f + 3f))),
                    MeshMaterials.Anodized(isDark));
                break;
            }

            case "plate":
            {
                float hh = (float)Math.Max(1, optic?.GetDouble("height", 80) ?? 80d);
                // 夹持座始终画在轴线一侧（局部 z = 凸耳偏移），保证它正好坐在接杆顶端。
                Head(MeshPrimitives.Box(24, 10, 8, new Vector3(0, -(hh * 0.5f + 5), (float)lug)),
                    MeshMaterials.Anodized(isDark));
                break;
            }

            case "housing":
            {
                float len = optic?.Type == ElementType.Point ? 36 : 80;
                AddCollar(r, (float)lug);
                break;
            }

            // 只画官方模型的两类装夹件：滤光片插片（DFM1T3）与 RMS 物镜座（HCS010）。
            // 它们没有接杆孔，也没有程序化的环 / 卡箍（不能沿用 default 分支的 AddRetainingRing）。
            case "insert":
            case "objective":
            {
                var key = spec.ModelKey;
                if (key is null || !official(key, d => (back < 0 ? d.RotateY(180) : d).Bake(basis), null, null))
                    Head(MeshPrimitives.Box(24, 24, 24), MeshMaterials.Anodized(isDark));   // 兜底
                break;
            }

            default: // lmr 透镜安装座
            {
                var key = spec.ModelKey ?? (dOpt > 27 ? "LMR2" : "LMR1");
                if (!official(key, d => d.Bake(basis), null, null)) AddCollar(r);
                AddRetainingRing(part, key, basis, isDark, addPart);
                break;
            }
        }
    }

    // ── 可调螺丝 / 锁紧环 / 滑环的网格（可点；Tag = 零件id#角色） ──────────────

    /// <summary>一颗可点的螺丝旋钮：带两端槽口的圆柱，绕自身轴转 <paramref name="turnDeg"/> 度。</summary>
    private static MeshData KnobMesh(Vector3 center, char axis, float radius, float length, double turnDeg)
    {
        var b = new MeshBuilder();
        b.Add(MeshPrimitives.Cylinder(radius, length, 22));
        var slot = MeshPrimitives.Box(radius * 1.6f, radius * 0.30f, 0.9f);
        b.Add(slot.Translate(new Vector3(0, 0, length * 0.5f + 0.15f)));
        b.Add(slot.Translate(new Vector3(0, 0, -length * 0.5f - 0.15f)));
        var mesh = b.Build().RotateZ(turnDeg);
        mesh = axis switch
        {
            'x' => mesh.RotateY(90),
            'y' => mesh.RotateX(90),
            _ => mesh,
        };
        return mesh.Translate(center);
    }

    private readonly record struct KnobDef(string Role, Vector3 Center, char Axis, float Radius, float Length);

    /// <summary>
    /// 运动学调整架上的两颗螺丝（位置按官方模型网格量出来的真实旋钮位置）：
    /// 上面那颗（y 大）调俯仰 pitch，下面/对角那颗（y 小）调偏摆 yaw——每颗只管自己的自由度。
    /// </summary>
    private static IReadOnlyList<KnobDef> MountKnobs(string modelKey) => modelKey switch
    {
        "KM100" =>
        [
            new("pitch", new Vector3(-19.1f, 18.7f, 36.3f), 'z', 7.3f, 8.6f),
            new("yaw", new Vector3(18.7f, -19.0f, 36.2f), 'z', 7.3f, 8.6f),
        ],
        "KM200" =>
        [
            new("pitch", new Vector3(31.8f, 30.5f, 37.4f), 'z', 8.7f, 12f),
            new("yaw", new Vector3(-30.5f, -31.8f, 37.8f), 'z', 8.7f, 12f),
        ],
        "KCB1" =>
        [
            new("pitch", new Vector3(-15.2f, 16.5f, -13.5f), 'z', 6.3f, 11f),
            new("yaw", new Vector3(15.2f, -16.5f, -13.5f), 'z', 6.3f, 11f),
        ],
        // K5X1 / KC5X1 五轴调整架：侧面两个小旋钮（K5X1：沿 +X / −Y，r=5.21）是 X/Y 平移的
        // 3/16"-100 调节螺丝；真正的俯仰/偏摆/Z 是三个 1/4"-80 滚花旋钮（Z 平移 = 三者同向
        // 等量旋转，没有单独的 Z 螺丝，官方并未把三颗螺丝一一对应到 pitch/yaw）。
        // 黄铜帽只盖在其中两个真实 1/4"-80 旋钮上：pitch 取唯一在横向单侧的旋钮
        // （K5X1 底排仅左下那颗、KC5X1 顶排仅右上那颗），yaw 取另一方向单侧的旋钮
        // （K5X1 右列仅右上那颗、KC5X1 左列仅左下那颗）；两模型的直角角点那颗留给未建模的
        // Z/共模。盖帽半径取模型滚花实测最大值再留 ~0.1 mm 余量，完整包住真实旋钮。
        "K5X1" =>
        [
            // 三个 1/4"-80 旋钮轴线都沿 Z、在 −Z 背面：(-18.67,-19.05)、(19.05,18.67)、(-18.67,18.67)。
            // 滚花头 r=7.366、z=39.0..46.13（颈部 r=5.842、z=35.2..38.0），所以帽长 7.4、中心 z=42.55。
            new("pitch", new Vector3(-18.67f, -19.05f, 42.55f), 'z', 7.5f, 7.4f),   // 左下：底排唯一
            new("yaw", new Vector3(19.05f, 18.67f, 42.55f), 'z', 7.5f, 7.4f),        // 右上：右列唯一
        ],
        "KC5X1" =>
        [
            // 三个 1/4"-80 旋钮夹在前后板之间、位于三个角上：(±25.4,±25.4)，轴向 Z，
            // 外缘 r=8.700、z=14.54..18.35；帽取 r=8.85（22 边形内切 8.76 仍 > 8.70）、长 4.1、中心 z=16.45。
            new("pitch", new Vector3(25.4f, 25.4f, 16.45f), 'z', 8.85f, 4.1f),
            new("yaw", new Vector3(-25.4f, -25.4f, 16.45f), 'z', 8.85f, 4.1f),
        ],
        _ => [],
    };

    /// <summary>底座 / 位移台上的调节螺丝位置（局部系 = 世界系）：DT12XY 的 X / Y 千分尺、RP005 的旋转旋钮。</summary>
    private static IReadOnlyList<KnobDef> BaseKnobs(string modelKey) => modelKey switch
    {
        "DT12XY" =>
        [
            new("x", new Vector3(29.6f, 0f, 28.5f), 'x', 5.1f, 9f),     // X 千分尺：沿 +X 顶出
            new("y", new Vector3(0f, 29.6f, 13.1f), 'y', 5.1f, 9f),     // Y 千分尺：沿 +Y 顶出
        ],
        "RP005" =>
        [
            new("rot", new Vector3(0f, -17.0f, 8.3f), 'y', 5.6f, 8f),   // 旋转微调旋钮：−Y 侧
        ],
        _ => [],
    };

    private static double TurnOf(Part part, string role, double degPerUnit)
    {
        if (!PartAdjustments.TryGet(part, role, out var def)) return 0d;
        return PartAdjustments.Value(part, def) * degPerUnit;
    }

    private static void AddMountKnobs(Part part, string modelKey, ElementBasis basis, bool isDark,
        Action<MeshData, MaterialSpec, string?> addPart, int back = 1)
    {
        foreach (var k in MountKnobs(modelKey))
        {
            // 每 1° 对应旋钮视觉上转 60°：±4° → 最多 ±240°
            var mesh = KnobMesh(k.Center, k.Axis, k.Radius, k.Length, TurnOf(part, k.Role, 60d));
            // km 系列的官方模型在背光侧翻转（back < 0）时会绕 Y 转 180°；旋钮必须跟着一起转，否则会与模型脱开。
            if (back < 0) mesh = mesh.RotateY(180);
            mesh = mesh.Bake(basis);
            addPart(mesh, MeshMaterials.Brass(isDark), k.Role);
        }
    }

    private static void AddBaseKnobs(Part part, Vector3 axis, bool isDark,
        Action<MeshData, MaterialSpec, string?> addPart)
    {
        foreach (var k in BaseKnobs(part.ModelKey))
        {
            double perUnit = k.Role == "rot" ? 24d : 240d;   // 旋转台 15° → 360°；位移台 1 mm → 240°
            var mesh = KnobMesh(k.Center, k.Axis, k.Radius, k.Length, TurnOf(part, k.Role, perUnit)).BakeWorld(axis);
            addPart(mesh, MeshMaterials.Brass(isDark), k.Role);
        }
    }

    /// <summary>接杆支架 −Y 侧的锁紧手拧螺丝：拧紧时槽口朝上，松开时转开 35°。</summary>
    private static void AddHolderLockKnob(Part part, ResolvedPart state, Vector3 axis, bool isDark,
        Action<MeshData, MaterialSpec, string?> addPart)
    {
        if (part.Kind != PartKind.Holder) return;
        double h = state.TopZ - state.BottomZ;
        var mesh = KnobMesh(new Vector3(0f, -18.2f, (float)(h - 12.7)), 'y', 7.2f, 9f,
                TurnOf(part, "lock", 35d))
            .BakeWorld(axis + new Vector3(0, 0, (float)state.BottomZ));
        addPart(mesh, MeshMaterials.Steel(isDark), "lock");
    }

    /// <summary>透镜安装座（LMR1 / LMR2）正面的锁紧环：默认拧紧，点一下松开（缺口转开 35°）。</summary>
    private static void AddRetainingRing(Part part, string modelKey, ElementBasis basis, bool isDark,
        Action<MeshData, MaterialSpec, string?> addPart)
    {
        if (part.Kind != PartKind.Mount) return;
        float major = modelKey == "LMR2" ? 25.4f : 12.7f;
        float minor = modelKey == "LMR2" ? 1.7f : 1.4f;
        float front = (OfficialModels.Has(modelKey) ? OfficialModels.Get(modelKey)!.Bbox[5] : 5.1f) + 0.4f;
        double turn = PartAdjustments.TryGet(part, "ring", out var def) && PartAdjustments.Value(part, def) < 0.5
            ? 35d : 0d;
        var b = new MeshBuilder();
        b.Add(MeshPrimitives.Torus(major, minor, 8, 48).Translate(new Vector3(0, 0, front)));
        b.Add(MeshPrimitives.Box(3.6f, 1.8f, 1.6f, new Vector3(major, 0, front)));   // 扳手位：看得出是否转动
        addPart(b.Build().RotateZ(turn).Bake(basis), MeshMaterials.Steel(isDark), "ring");
    }

    /// <summary>把一组网格整体抬到刚好落在桌面上（最低点 z = 0），返回新的列表。</summary>
    public static List<MeshPart> RestOnTable(IEnumerable<MeshPart> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var parts = source.ToList();
        float minZ = float.PositiveInfinity;
        foreach (var part in parts)
            foreach (var p in part.Positions)
                minZ = MathF.Min(minZ, p.Z);
        if (float.IsPositiveInfinity(minZ) || MathF.Abs(minZ) < 1e-4f) return parts;

        for (int i = 0; i < parts.Count; i++)
        {
            var mesh = parts[i];
            var shifted = new Vector3[mesh.Positions.Length];
            for (int k = 0; k < shifted.Length; k++)
                shifted[k] = mesh.Positions[k] - new Vector3(0, 0, minZ);
            parts[i] = new MeshPart
            {
                Tag = mesh.Tag,
                Positions = shifted,
                Normals = mesh.Normals,
                Indices = mesh.Indices,
                Material = mesh.Material,
                Uvs = mesh.Uvs,
                Texture = mesh.Texture,
                IsBody = mesh.IsBody,
                IsPickable = mesh.IsPickable,
            };
        }
        return parts;
    }
}
