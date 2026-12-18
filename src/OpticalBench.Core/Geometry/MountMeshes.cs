using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Geometry;

/// <summary>
/// 结构件网格：套管+卡环、笼板+笼杆、接杆支架+接杆+底座、运动学镜架、XY 位移台、棱镜平台、
/// 以及桌面默认装配的 BE1/M 底座转接件 + CF125C/M 叉式压块 + 松不脱螺丝。
/// 主路径使用嵌入的 Thorlabs 官方 STEP 模型（<see cref="OfficialModels"/>），
/// 缺失/加载失败时按网站 app.js 的程序化回退几何生成。
/// <para>
/// 高度装配完全来自 <see cref="HeightAssembly.ComputeStack"/>（zBase / 支架 / 接杆插入深度 slide）：
/// 支架底面坐在 zBase（BE1 圆盘顶面 = <see cref="PartCatalog.Be1H"/>，不是含螺柱的 bbox 顶），
/// 接杆定长、底端 = zBase + slide，在支架内滑动；头部不再自行推算高度。
/// </para>
/// <para>
/// 压块与螺丝按 <see cref="ForkClamp"/> 的即时状态摆放：压块绕支架轴线（<see cref="ForkClamp.AxisCenter"/>）
/// 旋转 AngleDeg 度（等价于网站 <c>forkG.rotation.z = (angle + 90)°</c>），螺丝沿槽滑到 ScrewR，
/// 动画中叠加 Lift（上升）/ Spin（自转）/ Opacity（淡出）/ Visible（是否生成）。
/// </para>
/// <para>
/// 角色 Tag（界面按角色点选）：本体/支架/接杆/底座 = 元件 id；压块 = <c>{id}#clamp</c>；
/// 螺丝 = <c>{id}#screw</c>。全部结构件 IsPickable = true、IsBody = false（IsBody 只给元件本体）。
/// </para>
/// </summary>
public static class MountMeshes
{
    /// <summary>压块角色 Tag 后缀。</summary>
    public const string ClampTagSuffix = "#clamp";
    /// <summary>螺丝角色 Tag 后缀。</summary>
    public const string ScrewTagSuffix = "#screw";

    /// <summary>
    /// 生成某元件的全部结构件网格（IsBody = false，IsPickable = true）。
    /// </summary>
    /// <param name="element">元件（会先经 <see cref="HeightAssembly.ComputeStack"/> 同步高度）</param>
    /// <param name="isDark">深色主题</param>
    /// <param name="back">背光侧符号（+1 / −1），由 <see cref="SceneGeometry"/> 的 HitSides 判定后传入</param>
    public static IReadOnlyList<MeshPart> Build(OpticalElement element, bool isDark, int back = 1)
    {
        ArgumentNullException.ThrowIfNull(element);
        var mount = PartCatalog.MountOf(element);
        if (mount == "none") return [];

        // 物理高度装配：ComputeStack 把 el.Pos.Z 同步为装配后的元件高度，并给出 zBase / 支架 / 接杆 / slide。
        var stack = HeightAssembly.ComputeStack(element);
        if (stack is null) return [];

        var parts = new List<MeshPart>();
        var basis = ElementBasis.Of(element);          // 已按 ComputeStack 后的 Pos.Z
        float dOpt = (float)PartCatalog.OpticDiameter(element);
        float r = MathF.Max(1f, dOpt * 0.5f);

        void AddPart(MeshData data, MaterialSpec mat, string? roleSuffix = null)
        {
            if (data.VertexCount == 0 || data.Indices.Length == 0) return;
            parts.Add(new MeshPart
            {
                Tag = roleSuffix is null ? element.Id : element.Id + roleSuffix,
                Positions = data.Positions,
                Normals = data.Normals,
                Indices = data.Indices,
                Uvs = data.Uvs,
                Material = mat,
                IsBody = false,
                IsPickable = true,
            });
        }

        // 官方模型优先，失败则回退。transform 负责把模型局部系烘焙到世界。
        bool Official(string key, Func<MeshData, MeshData> transform, MaterialSpec? overrideMaterial = null)
        {
            var m = OfficialModels.Get(key);
            if (m is null) return false;
            var data = transform(MeshData.FromArrays(m.Positions, m.Normals, m.Indices));
            AddPart(data, overrideMaterial ?? MeshMaterials.Official(m.Material, isDark));
            return true;
        }

        void Head(MeshData local, MaterialSpec mat) => AddPart(local.Bake(basis), mat);

        void AddCollar(float rr, float zc = 0f)
        {
            // 网站 fallback：环抱式安装环 + 下方凸耳
            Head(MeshPrimitives.Torus(rr + 2, 2.6f, 10, 44).Translate(new Vector3(0, 0, zc)),
                MeshMaterials.Anodized(isDark));
            Head(MeshPrimitives.Box(14, 16, 10, new Vector3(0, -(rr + 8), zc)),
                MeshMaterials.Anodized(isDark));
        }

        switch (mount)
        {
            case "sm1":
            {
                var tube = PartCatalog.TubeFor(element);
                if (tube is null)
                {
                    AddCollar(r);
                    break;
                }
                var R = (float)tube.Value.BodyOd * 0.5f;
                bool hasTube = Official(tube.Value.Key, d => d.Bake(basis));
                if (!hasTube)
                {
                    Head(MeshPrimitives.Cylinder(R, (float)tube.Value.Length, 40),
                        MeshMaterials.Anodized(isDark));
                    foreach (var zz in new[] { -0.42, -0.28, 0.28, 0.42 })
                        Head(MeshPrimitives.Torus(R, 1.1f, 8, 40)
                                .Translate(new Vector3(0, 0, (float)(zz * tube.Value.Length))),
                            MeshMaterials.MatteDark(isDark));
                    Head(MeshPrimitives.Box(22, 16, 14, new Vector3(0, -(R + 6), 0)),
                        MeshMaterials.Anodized(isDark));
                    break;
                }
                // 官方套管 + 官方滑环（SM1RC / SM2RC，凸耳在 -Y 下方）
                var ringKey = tube.Value.Series == "SM2" ? "SM2RC" : "SM1RC";
                var ring = OfficialModels.Get(ringKey);
                if (ring is not null) Official(ringKey, d => d.Bake(basis));
                else
                    Head(MeshPrimitives.Box(14, 16, 10, new Vector3(0, -(R + 6), 0)),
                        MeshMaterials.Anodized(isDark));
                break;
            }

            case "cage30":
            {
                bool isCube = (element.Type == ElementType.BeamSplitter || element.Type == ElementType.Dichroic)
                    && ElementMeshes.IsCube(element);
                bool isPrism = element.Type == ElementType.Prism;

                if (isCube || isPrism)
                {
                    // 棱镜 faceBase=false：笼立方绕局部 X +90°，使其"Y 向上"对齐棱镜的局部 Z（竖直）
                    Func<MeshData, MeshData> pg = isPrism
                        ? d => d.RotateX(90).Bake(basis)
                        : d => d.Bake(basis);
                    var cube = OfficialModels.Get("C4W");
                    if (cube is null)
                    {
                        var box = MeshPrimitives.Box(40, 40, 40);
                        AddPart(isPrism ? box.RotateX(90).Bake(basis) : box.Bake(basis),
                            new MaterialSpec(MaterialKind.Anodized, MeshMaterials.Color("MountAnodized", isDark),
                                0.25f, 0.5f, 0.6f));
                    }
                    else Official("C4W", pg);

                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int sy = -1; sy <= 1; sy += 2)
                        {
                            if (!Official("ER2", d => pg(d.Translate(new Vector3(sx * 15, sy * 15, 0)))))
                            {
                                var rod = MeshPrimitives.Cylinder(3, 50.8f, 16)
                                    .Translate(new Vector3(sx * 15, sy * 15, 0));
                                AddPart(isPrism ? rod.RotateX(90).Bake(basis) : rod.Bake(basis),
                                    MeshMaterials.Steel(isDark));
                            }
                        }
                    // 凸耳在最下方（bottom 由 HeightAssembly.MountBottomOffset 负责）
                    float cubeBottom = cube is not null ? cube.Bbox[1] : -32f;
                    var lugLocal = MeshPrimitives.Box(16, 20, 10, new Vector3(0, cubeBottom - 4 - 4, 0));
                    AddPart(isPrism ? lugLocal.RotateX(90).Bake(basis) : lugLocal.Bake(basis),
                        MeshMaterials.Anodized(isDark));
                    break;
                }

                if (element.Type == ElementType.Mirror)
                {
                    var kcb = OfficialModels.Get("KCB1");
                    if (kcb is not null)
                    {
                        Official("KCB1", d => d.Bake(basis));
                        // KCB1 两条正交笼轴在局部 (X+Z)/√2 与 (-X+Z)/√2，各穿 4 根 ER2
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
                                    if (!Official("ER2", d => d.RotateY(MathF.Atan2(dx, dz) * 180f / MathF.PI)
                                            .Translate(new Vector3(x, y, z)).Bake(basis)))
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
                }

                // 普通笼板：CP33（30 mm）或 LCP34/M（60 mm）
                var cage = PartCatalog.CageFor(element);
                var plate = OfficialModels.Get(cage.Key);
                float lb;
                if (plate is not null)
                {
                    Official(cage.Key, d => d.Bake(basis));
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
                        if (!Official(cage.RodKey, d => d.Translate(new Vector3(sx * sp, sy * sp, 0)).Bake(basis)))
                        {
                            Head(MeshPrimitives.Cylinder((float)cage.RodDiameter * 0.5f, 50.8f, 16)
                                    .Translate(new Vector3(sx * sp, sy * sp, 0)),
                                MeshMaterials.Steel(isDark));
                        }
                    }
                Head(MeshPrimitives.Box(16, 20, 10, new Vector3(0, lb - 4, 0)),
                    MeshMaterials.Anodized(isDark));
                break;
            }

            case "kb1":
            {
                var key = dOpt > 27 ? "KM200" : "KM100";
                var km = OfficialModels.Get(key);
                if (km is not null)
                {
                    Official(key, d => (back < 0 ? d.RotateY(180) : d).Bake(basis));
                }
                else
                {
                    Head(MeshPrimitives.Torus(r + 3, 2.6f, 10, 44), MeshMaterials.Anodized(isDark));
                    var backPlate = MeshPrimitives.Ring(r + 0.5f, r + 12, 48)
                        .Translate(new Vector3(0, 0, back * 5));
                    Head(backPlate, MeshMaterials.Anodized(isDark));
                    foreach (var ang in new[] { 60, 120 })
                    {
                        float a = ang * MathF.PI / 180f;
                        Head(MeshPrimitives.Cylinder(3, 8, 14)
                                .Translate(new Vector3((r + 6) * MathF.Cos(a), (r + 6) * MathF.Sin(a), back * 9)),
                            MeshMaterials.Steel(isDark));
                    }
                    Head(MeshPrimitives.Cylinder(4, 10, 16)
                            .Translate(new Vector3(0, -(r + 6), back * 8)),
                        MeshMaterials.Steel(isDark));
                    Head(MeshPrimitives.Box(16, 22, 12, new Vector3(0, -(r + 17), back * 4)),
                        MeshMaterials.Anodized(isDark));
                }
                break;
            }

            default: // post / housing / 未识别安装方式
            {
                if (element.Type == ElementType.Prism)
                {
                    var poly = ElementMeshes.PrismPolygon(element);
                    float minX = poly.Min(p => p.X), maxX = poly.Max(p => p.X);
                    float minY = poly.Min(p => p.Y), maxY = poly.Max(p => p.Y);
                    float ph = (float)Math.Max(1, element.GetDouble("height", 50));
                    Head(MeshPrimitives.Box(maxX - minX + 14, maxY - minY + 14, 6,
                            new Vector3(0, 0, -(ph * 0.5f + 3f))),
                        MeshMaterials.Anodized(isDark));
                }
                else if (element.Type is ElementType.Screen or ElementType.Fluorophore
                         or ElementType.Dump or ElementType.Grating)
                {
                    float hh = (float)Math.Max(1, element.GetDouble("height", 80));
                    Head(MeshPrimitives.Box(24, 10, 8, new Vector3(0, -(hh * 0.5f + 5), back * 2.5f)),
                        MeshMaterials.Anodized(isDark));
                }
                else if (Scene.IsSource(element.Type))
                {
                    float len = element.Type == ElementType.Point ? 36 : 80;
                    AddCollar(r, -(len * 0.5f + 4f));
                }
                else
                {
                    var lmKey = dOpt > 27 ? "LMR2" : "LMR1";
                    var lm = OfficialModels.Get(lmKey);
                    if (lm is not null) Official(lmKey, d => d.Bake(basis));
                    else AddCollar(r);
                }
                break;
            }
        }

        // 底座/接杆/支架的轴线中心（凸耳投影处，世界轴向）：与 ForkClamp 同一口径
        var axis = ForkClamp.AxisCenter(element, back);
        var baseOrigin = new Vector3(axis.X, axis.Y, 0f);
        var zBase = (float)stack.ZBase;
        var stageMode = element.GetString("stage", "none");
        bool stageSupported = stageMode is "xy2" or "er1";

        // ---- 底座 / 位移台 ----
        // 网站：stage xy2/er1 → 位移台；否则 BE1/M 底座转接件（桌面默认）。模型底面 ≈ 0，不额外抬升。
        Action<MeshData, MaterialSpec> addBase = (data, mat) => AddPart(data, mat);
        if (stageSupported)
        {
            var stageKey = PartCatalog.StageKeyOf(element);
            if (!Official(stageKey, d => d.BakeWorld(baseOrigin)))
                BuildProceduralStage(addBase, stageKey, baseOrigin, isDark);
        }
        else
        {
            // BE1/M 底座转接件（官方模型 z 0.001 → 12.32 含螺柱，圆盘顶 = Be1H = zBase）
            if (!Official("BE1", d => d.BakeWorld(baseOrigin)))
                BuildProceduralStage(addBase, "BE1", baseOrigin, isDark);
        }

        // ---- 接杆支架：底面坐在 zBase 上（官方 PH 模型 z 0 → H，原样平移） ----
        if (PartCatalog.PostHolders.TryGetValue(stack.HolderKey, out var holderSpec))
        {
            Official(holderSpec.Key, d => d.BakeWorld(baseOrigin + new Vector3(0, 0, zBase)));
        }

        // ---- 接杆：定长、竖直，底端 = zBase + slide（插入深度），顶端比头部最低点低 E = L − 1 ----
        var postZ = zBase + (float)stack.Slide;
        if (!Official(stack.PostKey, d => d.BakeWorld(baseOrigin + new Vector3(0, 0, postZ))))
        {
            // 程序化回退：等长圆柱，z 从 postZ 到 postZ + L
            var postMesh = MeshPrimitives.Cylinder((float)PartCatalog.PostDiameter * 0.5f,
                    (float)stack.PostHeight, 24,
                    new Vector3(0, 0, postZ + (float)stack.PostHeight * 0.5f))
                .BakeWorld(baseOrigin);
            AddPart(postMesh, MeshMaterials.Steel(isDark));
        }

        // ---- 桌面默认：CF125C/M 叉式压块 + 独立螺丝（位移台模式无压块） ----
        if (!stageSupported)
            AddForkClamp(element, isDark, baseOrigin, AddPart);

        return parts;
    }

    /// <summary>
    /// 叉式压块 + 松不脱螺丝（CF125C / CF125C-SCREW）。压块绕支架轴线旋转 (AngleDeg + 90)°，
    /// 螺丝沿压块腰形槽滑到 ScrewR、可随动画上升 Lift / 自转 Spin / 淡出 Opacity。
    /// </summary>
    private static void AddForkClamp(OpticalElement element, bool isDark, Vector3 baseOrigin,
        Action<MeshData, MaterialSpec, string?> addPart)
    {
        var forkModel = OfficialModels.Get("CF125C");
        if (forkModel is null) return;   // 网站：没有官方模型就不生成压块

        // 网站 buildMountMesh：已固定 → 启动时对齐最近孔位（等价于 Realign；动画中跳过）。
        ForkClamp.Realign(element, baseOrigin);
        var state = ForkClamp.ReadState(element);
        var anim = ForkClamp.TryGetAnim(element);
        double angle = anim?.AngleDeg ?? state.AngleDeg;
        double screwR = anim?.ScrewR ?? state.ScrewR;
        double lift = anim?.Lift ?? 0;
        double spin = anim?.Spin ?? 0;
        double opacity = anim?.Opacity ?? 1;
        bool screwPresent = (anim?.Visible ?? state.Fixed) && opacity > 0.01;

        // 压块：绕支架轴线（世界 Z）旋转 (angle + 90)°——模型长臂在局部 −Y，转后指向 angle 方向。
        var forkMesh = MeshData.FromArrays(forkModel.Positions, forkModel.Normals, forkModel.Indices)
            .RotateZ(angle + 90).Translate(baseOrigin);
        addPart(forkMesh, MeshMaterials.Official(forkModel.Material, isDark), ClampTagSuffix);

        if (!screwPresent) return;
        var screwModel = OfficialModels.Get("CF125C-SCREW");
        if (screwModel is null) return;

        // 螺丝：先绕自身轴自转 spin，再放到压块局部 (0, −screwR, lift)，最后跟着压块一起转 (angle+90)°。
        var screwMesh = MeshData.FromArrays(screwModel.Positions, screwModel.Normals, screwModel.Indices)
            .RotateZ(spin)
            .Translate(new Vector3(0, -(float)screwR, (float)lift))
            .RotateZ(angle + 90)
            .Translate(baseOrigin);
        var screwMat = MeshMaterials.Official(screwModel.Material, isDark) with { Opacity = (float)opacity };
        addPart(screwMesh, screwMat, ScrewTagSuffix);
    }

    internal static float BuildProceduralStage(Action<MeshData, MaterialSpec> add,
        string stageKey, Vector3 origin, bool isDark)
    {
        void Add(MeshData local, MaterialSpec mat) => add(local.BakeWorld(origin), mat);
        switch (stageKey)
        {
            case "DT12XY":
            {
                Add(MeshPrimitives.Box(50, 38, 9, new Vector3(0, 0, 4.5f)), MeshMaterials.Anodized(isDark));
                Add(MeshPrimitives.Box(44, 32, 7, new Vector3(0, 0, 12.5f)), MeshMaterials.Anodized(isDark));
                foreach (int sx in new[] { -1, 1 })
                    Add(MeshPrimitives.Cylinder(6, 9, 20).RotateY(90)
                            .Translate(new Vector3(sx * 28, 0, 12.5f)),
                        MeshMaterials.Steel(isDark));
                return 16;
            }
            case "RP005":
            {
                Add(MeshPrimitives.Cone(23.8f, 23.8f, 16, 32, new Vector3(0, 0, 8)), MeshMaterials.Anodized(isDark));
                Add(MeshPrimitives.Cylinder(17, 8, 32, new Vector3(0, 0, 20)), MeshMaterials.Steel(isDark));
                return 24;
            }
            default:
            {
                Add(MeshPrimitives.Cone(21, 19, 8, 28, new Vector3(0, 0, 4)), MeshMaterials.Anodized(isDark));
                return 8;
            }
        }
    }
}
