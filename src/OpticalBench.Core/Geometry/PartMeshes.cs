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
        void AddPart(MeshData data, MaterialSpec mat)
        {
            if (data.VertexCount == 0 || data.Indices.Length == 0) return;
            parts.Add(new MeshPart
            {
                Tag = part.Id,
                Positions = data.Positions,
                Normals = data.Normals,
                Indices = data.Indices,
                Uvs = data.Uvs,
                Material = mat,
                IsBody = false,
                IsPickable = true,
            });
        }

        bool Official(string key, Func<MeshData, MeshData> transform, MaterialSpec? overrideMaterial = null)
        {
            var m = OfficialModels.Get(key);
            if (m is null) return false;
            var data = transform(MeshData.FromArrays(m.Positions, m.Normals, m.Indices));
            AddPart(data, overrideMaterial ?? MeshMaterials.Official(m.Material, isDark));
            return true;
        }

        var axis = new Vector3(state.Axis.X, state.Axis.Y, 0f);

        switch (part.Kind)
        {
            case PartKind.Base:
            {
                if (!Official(part.ModelKey, d => d.BakeWorld(axis)))
                    MountMeshes.BuildProceduralStage((data, mat) => AddPart(data, mat), part.ModelKey, axis, isDark);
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
                BuildMount(scene, part, state, isDark, back, AddPart, Official);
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
    private static void BuildMount(Scene scene, Part part, ResolvedPart state, bool isDark, int back,
        Action<MeshData, MaterialSpec> addPart,
        Func<string, Func<MeshData, MeshData>, MaterialSpec?, bool> official)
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

        void Head(MeshData local, MaterialSpec mat) => addPart(local.Bake(basis), mat);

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

                if (spec.ModelKey is not null && official(spec.ModelKey, d => d.Bake(basis), null))
                {
                    // 官方套管 + 官方滑环（SM1RC / SM2RC，凸耳在 −Y 下方）
                    if (!official(ringKey, d => d.Bake(basis), null))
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
                    official(cage.Key, d => d.Bake(basis), null);
                    lb = plate.Bbox[1];
                }
                else
                {
                    Head(MeshPrimitives.Box((float)cage.Size, (float)cage.Size, (float)cage.Thick),
                        MeshMaterials.Anodized(isDark));
                    lb = -(float)(cage.Size * 0.5 + 4);
                }

                float sp = (float)cage.RodSpacing * 0.5f;
                for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        if (!official(cage.RodKey, d => d.Translate(new Vector3(sx * sp, sy * sp, 0)).Bake(basis), null))
                            Head(MeshPrimitives.Cylinder((float)cage.RodDiameter * 0.5f, 50.8f, 16)
                                    .Translate(new Vector3(sx * sp, sy * sp, 0)),
                                MeshMaterials.Steel(isDark));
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
                            0.25f, 0.5f, 0.6f));
                }
                else official("C4W", pg, null);

                for (int sx = -1; sx <= 1; sx += 2)
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        if (!official("ER2", d => pg(d.Translate(new Vector3(sx * 15, sy * 15, 0))), null))
                        {
                            var rod = MeshPrimitives.Cylinder(3, 50.8f, 16)
                                .Translate(new Vector3(sx * 15, sy * 15, 0));
                            addPart(isPrism ? rod.RotateX(90).Bake(basis) : rod.Bake(basis),
                                MeshMaterials.Steel(isDark));
                        }
                    }

                float cubeBottom = cube is not null ? cube.Bbox[1] : -32f;
                var lugLocal = MeshPrimitives.Box(16, 20, 10, new Vector3(0, cubeBottom - 4 - 4, 0));
                addPart(isPrism ? lugLocal.RotateX(90).Bake(basis) : lugLocal.Bake(basis),
                    MeshMaterials.Anodized(isDark));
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
                official("KCB1", d => d.Bake(basis), null);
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
                                    .Translate(new Vector3(x, y, z)).Bake(basis), null))
                            {
                                var rod = MeshPrimitives.Cylinder(3, 50.8f, 16)
                                    .RotateY(MathF.Atan2(dx, dz) * 180f / MathF.PI)
                                    .Translate(new Vector3(x, y, z));
                                Head(rod, MeshMaterials.Steel(isDark));
                            }
                        }
                }
                break;
            }

            case "km":
            {
                var key = spec.ModelKey ?? "KM100";
                var km = OfficialModels.Get(key);
                if (km is not null)
                {
                    official(key, d => (back < 0 ? d.RotateY(180) : d).Bake(basis), null);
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

            default: // lmr 透镜安装座
            {
                var key = spec.ModelKey ?? (dOpt > 27 ? "LMR2" : "LMR1");
                if (!official(key, d => d.Bake(basis), null)) AddCollar(r);
                break;
            }
        }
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
