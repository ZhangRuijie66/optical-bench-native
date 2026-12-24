using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>一个零件解析后的世界状态。</summary>
/// <param name="Id">零件 id</param>
/// <param name="Kind">零件种类</param>
/// <param name="ModelKey">型号键</param>
/// <param name="ParentId">父零件 id（null = 单独摆在桌面上）</param>
/// <param name="Axis">竖直轴线的世界 XY（Z 恒为 0；接杆 / 套筒 / 底座 / 压块 / 螺丝都绕它）</param>
/// <param name="BottomZ">零件底面高度（mm，台面为 0）</param>
/// <param name="TopZ">零件顶面高度；接杆取有效支撑高度（= 底面 + L − 1）</param>
/// <param name="Center">参考中心：镜架 = 镜架中心的标称光学中心（套管的滑环调焦已并入；五轴调整架的 X/Y/Z 平移只挪可动座与光学件，不并入）；其余 = 轴线底点</param>
/// <param name="Yaw">镜架朝向（没装光学件时用零件自己的 yaw）</param>
/// <param name="Pitch">镜架俯仰</param>
/// <param name="Roll">镜架滚转</param>
/// <param name="FaceBase">镜架是否面朝基准姿态</param>
/// <param name="Slide">接杆插入深度（mm）</param>
/// <param name="SlideMin">接杆最小插入深度</param>
/// <param name="SlideMax">接杆最大插入深度</param>
/// <param name="OpticId">装在镜架里的光学件 id</param>
/// <param name="OnPost">镜架是否已经装在接杆上（决定里面的光学件是否参与追迹）</param>
public sealed record ResolvedPart(
    string Id, PartKind Kind, string ModelKey, string? ParentId,
    Vector3 Axis, double BottomZ, double TopZ, Vector3 Center,
    double Yaw, double Pitch, double Roll, bool FaceBase,
    double Slide, double SlideMin, double SlideMax,
    string? OpticId, bool OnPost);

/// <summary>一个光学件解析后的状态。</summary>
/// <param name="Id">元件 id</param>
/// <param name="Mounted">是否已经装进镜架</param>
/// <param name="Traced">是否参与光路追迹（装进镜架且镜架装在接杆上）</param>
/// <param name="Pos">世界位置（装进镜架时由镜架决定）</param>
/// <param name="MountPartId">所在镜架 id</param>
public sealed record ResolvedOptic(
    string Id, bool Mounted, bool Traced, Vector3 Pos,
    double Yaw, double Pitch, double Roll, bool FaceBase, string? MountPartId);

/// <summary>整个场景解析后的结果。</summary>
public sealed class ResolvedScene
{
    public required IReadOnlyDictionary<string, ResolvedPart> Parts { get; init; }
    public required IReadOnlyDictionary<string, ResolvedOptic> Optics { get; init; }

    /// <summary>只含「已装到接杆上」的光学件、且位姿已解析的场景——追迹 / 图案 / 成像都跑在它上面。</summary>
    public required Scene TraceScene { get; init; }

    public ResolvedPart? Part(string id) => Parts.TryGetValue(id, out var p) ? p : null;
    public ResolvedOptic? Optic(string id) => Optics.TryGetValue(id, out var o) ? o : null;
}

/// <summary>
/// 装配解析器：把「零件树 + 光学件」换算成世界位姿。
/// <para>
/// 竖直方向完全由装配链决定：底座放在桌面（z = 0）→ 接杆支架坐在底座顶面（或直接坐在桌面）→
/// 接杆插在支架里、插入深度 <c>slide</c> 可调 → 镜架底面坐在接杆顶端 → 光学件中心在镜架几何中心。
/// 水平方向：子零件跟随父零件的轴线，只有根零件的桌面坐标有意义；
/// 光学件中心 = 轴线 − W × 镜架的凸耳偏移（<see cref="MountSpecs.LugOffset"/>）。
/// </para>
/// <para>
/// 解析会<strong>回写</strong>已装进镜架的光学件的 <see cref="OpticalElement.Pos"/>（与旧的高度装配一致：
/// 位置是派生量），单独摆在桌面上的光学件不动。
/// </para>
/// </summary>
public static class AssemblyResolver
{
    /// <summary>底座顶面高度（mm）：BE1 取圆盘厚度，位移台取官方模型高度。</summary>
    public static double BaseHeight(string modelKey) => modelKey switch
    {
        "DT12XY" => OfficialModels.Has("DT12XY") ? OfficialModels.Get("DT12XY")!.Bbox[5] : 16d,
        "RP005" => OfficialModels.Has("RP005") ? OfficialModels.Get("RP005")!.Bbox[5] : 24d,
        _ => PartCatalog.Be1H,
    };

    /// <summary>接杆支架高度（mm）。</summary>
    public static double HolderHeight(string modelKey)
    {
        foreach (var kv in PartCatalog.PostHolders)
            if (string.Equals(kv.Value.Key, modelKey, StringComparison.Ordinal)) return kv.Value.Height;
        return 50d;
    }

    /// <summary>接杆总长 L（mm，含顶端螺柱）；官方模型缺失时按目录长度 + 4.95 兜底。</summary>
    public static double PostLength(string modelKey)
    {
        var info = OfficialModels.Get(modelKey);
        if (info is not null) return info.Bbox[5] - info.Bbox[2];
        var wire = modelKey + "/M";
        return (PartCatalog.Posts.TryGetValue(wire, out var h) ? h : 100d) + 4.95;
    }

    /// <summary>接杆在支架内的可调插入深度范围（mm），口径同网站 stackLimits。</summary>
    public static (double Min, double Max) SlideRange(double holderHeight, double postLength)
    {
        double e = postLength - 1d;
        double min = Math.Max(0d, holderHeight + HeightAssembly.HolderTopClear - e);
        double max = Math.Max(min, holderHeight - PartCatalog.PostMinEngage);
        return (min, max);
    }

    /// <summary>解析整个场景。</summary>
    public static ResolvedScene Resolve(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var parts = new Dictionary<string, ResolvedPart>(StringComparer.Ordinal);
        foreach (var part in scene.Parts)
            ResolvePart(scene, part, parts, 0);

        var optics = new Dictionary<string, ResolvedOptic>(StringComparer.Ordinal);
        var traceScene = new Scene();

        foreach (var el in scene.Elements)
        {
            var mount = el.MountPartId is null ? null : scene.FindPart(el.MountPartId);
            ResolvedPart? mountState = mount is not null && parts.TryGetValue(mount.Id, out var m) ? m : null;

            bool mounted = mountState is not null;
            bool traced = mounted && mountState!.OnPost;
            Vector3 pos = mounted ? MountedOpticPos(mount!, mountState!) : el.Pos;
            // 装进镜架后朝向跟着镜架走：镜架的微调螺丝（俯仰 / 偏摆）与底座旋转台都体现在这里。
            double yaw = mounted ? mountState!.Yaw : el.Yaw;
            double pitch = mounted ? mountState!.Pitch : el.Pitch;
            double roll = mounted ? mountState!.Roll : el.Roll;
            bool faceBase = mounted ? mountState!.FaceBase : el.FaceBase;

            if (mounted) el.Pos = pos;   // 位置是派生量：回写，保证追迹 / 界面 / 存档看到同一个值

            optics[el.Id] = new ResolvedOptic(
                el.Id, mounted, traced, pos, yaw, pitch, roll, faceBase,
                mounted ? mount!.Id : null);

            if (traced)
            {
                var clone = el.Clone();
                clone.Pos = pos;
                clone.Yaw = yaw;
                clone.Pitch = pitch;
                clone.Roll = roll;
                clone.FaceBase = faceBase;
                traceScene.Elements.Add(clone);
            }
        }

        return new ResolvedScene
        {
            Parts = parts,
            Optics = optics,
            TraceScene = traceScene,
        };
    }

    private static ResolvedPart ResolvePart(Scene scene, Part part,
        Dictionary<string, ResolvedPart> done, int depth)
    {
        if (done.TryGetValue(part.Id, out var cached)) return cached;
        if (depth > 32)
        {
            // 装配树成环（正常操作不会发生）：当成根零件处理，避免死循环。
            var looped = LoosePart(scene, part);
            done[part.Id] = looped;
            return looped;
        }

        Part? parent = part.ParentId is null ? null : scene.FindPart(part.ParentId);
        ResolvedPart? parentState = parent is null ? null : ResolvePart(scene, parent, done, depth + 1);

        var resolved = parentState is null
            ? LoosePart(scene, part)
            : Attach(scene, part, parent!, parentState);

        done[part.Id] = resolved;
        return resolved;
    }

    /// <summary>单独摆在桌面上的零件。</summary>
    private static ResolvedPart LoosePart(Scene scene, Part part)
    {
        var axis = new Vector3(part.Pos.X, part.Pos.Y, 0f);

        switch (part.Kind)
        {
            case PartKind.Base:
            {
                double h = BaseHeight(part.ModelKey);
                // DT12XY 位移台：载物面相对底座平移，立在它上面的一切（套筒 → 接杆 → 镜架 → 光学件）跟着走。
                var stageAxis = axis + StageOffset(part);
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    stageAxis, 0d, h, stageAxis, 0, 0, 0, true, 0, 0, 0, null, false);
            }

            case PartKind.Holder:
            {
                double h = HolderHeight(part.ModelKey);
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, 0d, h, axis, 0, 0, 0, true, 0, 0, 0, null, false);
            }

            case PartKind.Post:
            {
                double length = PostLength(part.ModelKey);
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, 0d, length - 1d, axis, 0, 0, 0, true,
                    0d, 0d, 0d, null, false);
            }

            case PartKind.Mount:
            {
                var optic = scene.OpticIn(part.Id);
                var spec = MountSpecs.TryGet(part.ModelKey, out var s)
                    ? s
                    : new MountSpec(part.ModelKey, part.ModelKey, "lmr", null, 0, [], false);
                double yaw = optic is null ? part.GetDouble("yaw", 0d) : optic.Yaw;
                double pitch = optic?.Pitch ?? 0d;
                double roll = optic?.Roll ?? 0d;
                bool faceBase = optic?.FaceBase ?? true;
                yaw += InheritedYaw(scene, part);
                if (optic is not null) ApplyMountScrews(part, ref yaw, ref pitch);
                // 套管滑环调焦（角色 focus）把位移并进 Center（镜架与光学件一起走，这是既有行为）；
                // 五轴调整架的 X/Y/Z 平移（角色 x/y/z）不进 Center：Center 是镜架中心（固定镜架按它烘焙），
                // 可动座与光学件在 Resolve 里按 Center + 模型空间偏移（PartAdjustments.FiveAxisOffset）取。
                double axial = optic is null ? 0d : AxialShift(part);

                double bottom = MountSpecs.BottomOffset(spec, optic);
                double lug = MountSpecs.LugOffset(spec, optic);
                var probe = ElementBasis.Of(Vector3.Zero, yaw, pitch, roll, faceBase);
                var center = new Vector3(
                    axis.X - probe.W.X * (float)lug + probe.W.X * (float)axial,
                    axis.Y - probe.W.Y * (float)lug + probe.W.Y * (float)axial,
                    (float)-bottom + probe.W.Z * (float)axial);

                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, 0d, center.Z, center,
                    yaw, pitch, roll, faceBase, 0, 0, 0, optic?.Id, false);
            }

            case PartKind.Clamp:
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, 0d, 8d, axis, part.GetDouble("angle", ForkClamp.DefaultForkAngle), 0, 0, true,
                    0, 0, 0, null, false);

            default: // Screw
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, 0d, 12d, axis, 0, 0, 0, true, 0, 0, 0, null, false);
        }
    }

    /// <summary>挂在父零件上的零件。</summary>
    private static ResolvedPart Attach(Scene scene, Part part, Part parent, ResolvedPart parentState)
    {
        var axis = parentState.Axis;

        switch (part.Kind)
        {
            case PartKind.Holder:
            {
                double h = HolderHeight(part.ModelKey);
                double bottom = parentState.TopZ;
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, bottom, bottom + h, new Vector3(axis.X, axis.Y, (float)bottom),
                    0, 0, 0, true, 0, 0, 0, null, false);
            }

            case PartKind.Post:
            {
                double holderHeight = parentState.TopZ - parentState.BottomZ;
                double length = PostLength(part.ModelKey);
                var (min, max) = SlideRange(holderHeight, length);
                double slide = part.Params.Contains("slide") && double.IsFinite(part.GetDouble("slide"))
                    ? part.GetDouble("slide")
                    : (min + max) * 0.5d;
                slide = Math.Clamp(slide, min, max);
                part.Params.Set("slide", slide);

                double bottom = parentState.BottomZ + slide;
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, bottom, bottom + length - 1d, new Vector3(axis.X, axis.Y, (float)bottom),
                    0, 0, 0, true, slide, min, max, null, false);
            }

            case PartKind.Mount:
            {
                var optic = scene.OpticIn(part.Id);
                var spec = MountSpecs.TryGet(part.ModelKey, out var s)
                    ? s
                    : new MountSpec(part.ModelKey, part.ModelKey, "lmr", null, 0, [], false);

                // 插片（DFM1T3）插在 30 mm 笼式立方体（C4W）里：不是坐在接杆顶端，
                // 位姿直接取宿主立方体的光学中心与朝向（见 InsertInHost）。
                if (IsInsertInHost(part, parent))
                    return InsertInHost(part, parentState, spec, optic);

                double yaw = optic is null ? part.GetDouble("yaw", 0d) : optic.Yaw;
                double pitch = optic?.Pitch ?? 0d;
                double roll = optic?.Roll ?? 0d;
                bool faceBase = optic?.FaceBase ?? true;
                yaw += InheritedYaw(scene, part);
                if (optic is not null) ApplyMountScrews(part, ref yaw, ref pitch);
                // 同 LoosePart：axial 只来自套管滑环（角色 focus）；五轴调整架的 X/Y/Z 平移（角色 x/y/z）不进 Center，
                // 由 Resolve 的 MountedOpticPos 把光学件按「镜架中心 + 变换后的模型空间偏移」放，镜架中心（本 Center）保持不变。
                double axial = optic is null ? 0d : AxialShift(part);

                double bottom = MountSpecs.BottomOffset(spec, optic);
                double lug = MountSpecs.LugOffset(spec, optic);
                var probe = ElementBasis.Of(Vector3.Zero, yaw, pitch, roll, faceBase);
                double postTop = parentState.TopZ;
                var center = new Vector3(
                    axis.X - probe.W.X * (float)lug + probe.W.X * (float)axial,
                    axis.Y - probe.W.Y * (float)lug + probe.W.Y * (float)axial,
                    (float)(postTop - bottom) + probe.W.Z * (float)axial);

                bool onPost = parent.Kind == PartKind.Post;
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, postTop, center.Z, center,
                    yaw, pitch, roll, faceBase, 0, 0, 0, optic?.Id, onPost);
            }

            case PartKind.Clamp:
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, 0d, 8d, axis, part.GetDouble("angle", ForkClamp.DefaultForkAngle), 0, 0, true,
                    0, 0, 0, null, false);

            default: // Screw
                return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
                    axis, 0d, 12d, axis, 0, 0, 0, true, 0, 0, 0, null, false);
        }
    }

    // ── 插片（DFM1T3）插在 30 mm 笼式立方体（C4W）里 ──────────────────────────

    /// <summary>这个镜架是不是「插在立方体里的插片」：DFM1T3 这一类的插片，父零件是立方体宿主（C4W）。</summary>
    private static bool IsInsertInHost(Part part, Part parent) =>
        parent.Kind == PartKind.Mount && AssemblyRules.IsInsertPart(part) && AssemblyRules.IsInsertHost(parent);

    /// <summary>
    /// 插片在宿主立方体里的位姿口径（装配树里形成「立方体 → 插片」的 mount → mount 关系）；
    /// 立方体自己的位姿照常按「接杆 → 镜架」的挂法算（可能是立在接杆上，也可能单独摆在桌面上），
    /// 下面的一切都直接沿用它的解析结果：
    /// <list type="bullet">
    /// <item><c>Axis</c> / <c>Center</c> = 立方体的 Axis / Center（同轴：同一条竖直轴线；同中心：都在立方体的光学中心）。</item>
    /// <item><c>Yaw</c>/<c>Pitch</c>/<c>Roll</c>/<c>FaceBase</c> = 立方体的同名字段（同朝向，包括立方体自己装的光学件 / 螺丝给的偏摆俯仰）。</item>
    /// <item><c>BottomZ</c> / <c>TopZ</c> = 插片官方模型在竖直方向的底 / 顶：<c>Center.Z + MinY</c> / <c>Center.Z + MaxY</c>
    ///   （minY 同 <see cref="MountSpecs.BottomOffset"/>：「insert」分支按官方模型 MinY）。</item>
    /// <item><c>Slide</c> / <c>SlideMin</c> / <c>SlideMax</c> = 0（插片不套在接杆上，没有插入深度）。</item>
    /// <item><c>OpticId</c> = 装在插片里的滤光片（<see cref="Scene.OpticIn"/>，可为 null）。</item>
    /// <item><c>OnPost</c> = false：插片不在接杆上。追迹口径按 <see cref="ResolvedScene.TraceScene"/> 的规则
    ///   （<c>traced = mounted &amp;&amp; mountState.OnPost</c>）——插片（及装在它里面的滤光片）<strong>不进入</strong> TraceScene，
    ///   <strong>追迹仍由立方体里的光学件决定</strong>（立方体是镜架→接杆，立方体自己的光学件照常 Traced）。</item>
    /// </list>
    /// </summary>
    private static ResolvedPart InsertInHost(Part part, ResolvedPart parentState,
        MountSpec spec, OpticalElement? optic)
    {
        double minY = MountSpecs.BottomOffset(spec, optic);           // 插片模型最低点（局部 −Y）的偏移，负值
        double maxY = OfficialModels.Has(spec.ModelKey ?? string.Empty)
            ? OfficialModels.Get(spec.ModelKey!)!.Bbox[4]             // 官方模型最高点（局部 +Y）
            : -minY;
        double centerZ = parentState.Center.Z;

        return new ResolvedPart(part.Id, part.Kind, part.ModelKey, part.ParentId,
            parentState.Axis, centerZ + minY, centerZ + maxY, parentState.Center,
            parentState.Yaw, parentState.Pitch, parentState.Roll, parentState.FaceBase,
            0, 0, 0, optic?.Id, false);
    }

    // ── 可调螺丝对位姿的作用（每颗螺丝只管自己的那个自由度） ─────────────────

    /// <summary>DT12XY 的 X / Y 千分尺：载物面相对底座的水平平移（mm）。</summary>
    private static Vector3 StageOffset(Part basePart)
    {
        if (basePart.Kind != PartKind.Base) return Vector3.Zero;
        double dx = PartAdjustments.TryGet(basePart, "x", out var dxDef) ? PartAdjustments.Value(basePart, dxDef) : 0d;
        double dy = PartAdjustments.TryGet(basePart, "y", out var dyDef) ? PartAdjustments.Value(basePart, dyDef) : 0d;
        return new Vector3((float)dx, (float)dy, 0f);
    }

    /// <summary>
    /// 运动学调整架的两颗螺丝：各自只动一个自由度——
    /// 俯仰螺丝改 pitch（绕水平轴），偏摆螺丝改 yaw（绕竖直轴）。
    /// </summary>
    private static void ApplyMountScrews(Part mount, ref double yaw, ref double pitch)
    {
        if (PartAdjustments.TryGet(mount, "yaw", out var yawDef)) yaw += PartAdjustments.Value(mount, yawDef);
        if (PartAdjustments.TryGet(mount, "pitch", out var pitchDef)) pitch += PartAdjustments.Value(mount, pitchDef);
    }

    /// <summary>透镜套管滑环（SM1RC / SM2RC）拧动带来的轴向位移（mm，沿光轴 W 平移光学件）。</summary>
    private static double AxialShift(Part mount) =>
        PartAdjustments.TryGet(mount, "focus", out var def) ? PartAdjustments.Value(mount, def) : 0d;

    /// <summary>
    /// 五轴调整架（K5X1 / KC5X1）可动座的模型空间偏移（mm）：<c>(x, y, z)</c>，x / y 沿模型 X / Y（垂直光轴），
    /// z 沿模型 Z（光轴）。<strong>共用</strong> <see cref="PartAdjustments.FiveAxisOffset"/>——几何层
    /// （<c>PartMeshes.BuildMount</c>）用同一个函数把可动座网格平移，两者不会各算各的。
    /// 只认角色 <c>"x"</c> / <c>"y"</c> / <c>"z"</c>（只有这两个型号定义了它们），与套管的 <c>"focus"</c> 滑环调焦互不相干。
    /// </summary>
    private static Vector3 FiveAxisModelOffset(Part mount) => PartAdjustments.FiveAxisOffset(mount);

    /// <summary>
    /// 装进镜架的光学件的世界位置。
    /// 普通镜架 / 套管就用 <see cref="ResolvedPart.Center"/>（套管的滑环调焦已经并进 Center 里，行为不变）；
    /// 五轴调整架的 Center 是「镜架中心」（不含 X/Y/Z 平移——固定镜架模型按它烘焙），
    /// 光学件跟着可动座走：世界位移 = 把模型空间偏移 <see cref="PartAdjustments.FiveAxisOffset"/>
    /// 用镜架的 <see cref="ElementBasis"/> 变换（<c>U·x + V·y + W·z</c>）。
    /// 即：光学件位置 = 镜架中心 + U·x + V·y + W·z。
    /// </summary>
    private static Vector3 MountedOpticPos(Part mount, ResolvedPart state)
    {
        var center = state.Center;
        var offset = FiveAxisModelOffset(mount);
        if (offset == Vector3.Zero) return center;
        var basis = ElementBasis.Of(Vector3.Zero, state.Yaw, state.Pitch, state.Roll, state.FaceBase);
        return center + basis.U * offset.X + basis.V * offset.Y + basis.W * offset.Z;
    }

    /// <summary>底座旋转台（RP005）的旋转微调：沿装配链向上累加的朝向增量（度）。</summary>
    private static double InheritedYaw(Scene scene, Part part)
    {
        double sum = 0d;
        var cur = part.ParentId is null ? null : scene.FindPart(part.ParentId);
        int guard = 0;
        while (cur is not null && guard++ < 16)
        {
            if (cur.Kind == PartKind.Base && string.Equals(cur.ModelKey, "RP005", StringComparison.Ordinal) &&
                PartAdjustments.TryGet(cur, "rot", out var def))
                sum += PartAdjustments.Value(cur, def);
            cur = cur.ParentId is null ? null : scene.FindPart(cur.ParentId);
        }
        return sum;
    }

    // ── 拖放装配：找最近的兼容目标 ────────────────────────────────────────────

    /// <summary>拖动零件时，松手位置附近最合适的装配目标；没有则返回 null。</summary>
    /// <param name="scene">场景</param>
    /// <param name="resolved">解析结果（用目标零件的轴线 / 中心算距离）</param>
    /// <param name="draggedId">正在拖的零件 id</param>
    /// <param name="dropWorld">松手处的世界坐标（取 XY）</param>
    /// <param name="threshold">多远以内算「拖到它身上」（mm）</param>
    public static string? FindAttachTargetForPart(Scene scene, ResolvedScene resolved,
        string draggedId, Vector3 dropWorld, double threshold = 45d)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var child = scene.FindPart(draggedId);
        return child is null ? null : FindAttachTargetForPart(scene, resolved, child, dropWorld, threshold);
    }

    /// <summary>
    /// 同上，但直接拿零件对象 —— 给「从元件库拖出来、还没放进场景的新零件」用：
    /// 拿一个探针零件按同一套装配规则问「这个落点能装到谁身上」。
    /// </summary>
    public static string? FindAttachTargetForPart(Scene scene, ResolvedScene resolved,
        Part child, Vector3 dropWorld, double threshold = 45d)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(child);

        // 按型号的例外也在这里生效：插片（DFM1T3）的允许父类是「镜架」（具体只认 C4W 立方体，
        // 由下面的 CanAttach 按型号判定），不是 AllowedParents(Mount) 的 [Post]。
        var allowed = AssemblyRules.AllowedParentsFor(child);
        if (allowed.Count == 0) return null;

        string? best = null;
        double bestDistance = double.PositiveInfinity;
        foreach (var candidate in scene.Parts)
        {
            if (Array.IndexOf(allowed.ToArray(), candidate.Kind) < 0) continue;
            if (!candidate.Visible) continue;
            if (!AssemblyRules.CanAttach(scene, child, candidate, out _)) continue;
            var state = resolved.Part(candidate.Id);
            if (state is null) continue;

            double dx = state.Axis.X - dropWorld.X, dy = state.Axis.Y - dropWorld.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance > threshold) continue;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate.Id;
            }
        }
        return best;
    }

    /// <summary>拖动光学件时，松手位置附近最合适的镜架；没有则返回 null。</summary>
    public static string? FindMountTargetForOptic(Scene scene, ResolvedScene resolved,
        string elementId, Vector3 dropWorld, double threshold = 45d)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var element = scene.FindById(elementId);
        return element is null ? null : FindMountTargetForOptic(scene, resolved, element, dropWorld, threshold);
    }

    /// <summary>同上，但直接给光学件对象（从元件库拖出的探针光学件，还没放进场景）。</summary>
    public static string? FindMountTargetForOptic(Scene scene, ResolvedScene resolved,
        OpticalElement element, Vector3 dropWorld, double threshold = 45d)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(element);

        string? best = null;
        double bestDistance = double.PositiveInfinity;
        foreach (var mount in scene.Parts)
        {
            if (mount.Kind != PartKind.Mount || !mount.Visible) continue;
            if (!AssemblyRules.CanMountOptic(scene, mount, element, out _)) continue;
            var state = resolved.Part(mount.Id);
            if (state is null) continue;

            // 按镜架的轴线位置（= 它在接杆上 / 桌面上的落点）算距离：光源壳体托架的「中心」是发光点，
            // 在轴线前方 44 mm，用中心算会让「把激光拖到接杆/壳体上」够不着。
            double dx = state.Axis.X - dropWorld.X, dy = state.Axis.Y - dropWorld.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance > threshold) continue;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = mount.Id;
            }
        }
        return best;
    }

    /// <summary>
    /// 删掉一个零件，并让挂在它上面的东西「留在原地」：
    /// <para>
    /// 它的每个子零件成为新的根零件，桌面坐标回填为解析出的轴线 XY（子零件自己的子树仍然挂在它身上，
    /// 跟着它的新位置走）；装在这个镜架上的光学件 <see cref="OpticalElement.Pos"/> 回填为解析出的世界位置，
    /// 再交给 <see cref="Scene.RemovePart"/> 完成脱离（<c>MountPartId</c> 置空）。
    /// </para>
    /// <para>
    /// 注意：镜架被删后光学件只是留在原地，<strong>不再参与追迹</strong>（<see cref="ResolvedOptic.Traced"/>
    /// 要求「装着它的镜架还装在接杆上」）；删中间件（例如接杆支架）时接杆成为新根，镜架仍挂在接杆上
    /// （<c>onPost = parent.Kind == PartKind.Post</c>），光学件照常追迹。
    /// </para>
    /// 找不到零件返回 false，场景不变。
    /// </summary>
    public static bool RemovePart(Scene scene, ResolvedScene resolved, string partId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var part = scene.FindPart(partId);
        if (part is null) return false;

        // 先回填再删：子零件脱离后按自己的 Pos 当根零件解析，Pos 必须就是它刚才的轴线位置。
        foreach (var child in scene.ChildrenOf(partId))
        {
            var state = resolved.Part(child.Id);
            if (state is not null) child.Pos = new Vector3(state.Axis.X, state.Axis.Y, 0f);
        }
        // 装在这个零件上的光学件：解析时本来就会把世界位置回写到 el.Pos，这里再显式保证一次
        // （resolved 可能是删除前拿到的旧快照，这里只信它的世界坐标）。
        foreach (var el in scene.Elements.Where(e => string.Equals(e.MountPartId, partId, StringComparison.Ordinal)))
        {
            var opt = resolved.Optic(el.Id);
            if (opt is not null) el.Pos = opt.Pos;
        }

        // 插片不能单独存在：宿主（立方体）被删时把插片一并删掉，否则它会脱离成「单独摆在桌面上」的非法状态。
        // 插片里的光学件先回填世界位置再随插片一起删零件——光学件留在场景里（与「删镜架不删光学件」一致）。
        foreach (var child in scene.ChildrenOf(partId).Where(AssemblyRules.IsInsertPart).ToList())
        {
            foreach (var el in scene.Elements.Where(e => string.Equals(e.MountPartId, child.Id, StringComparison.Ordinal)))
            {
                var opt = resolved.Optic(el.Id);
                if (opt is not null) el.Pos = opt.Pos;
            }
            scene.RemovePart(child.Id);
        }

        return scene.RemovePart(partId);
    }

    /// <summary>
    /// 把零件从装配体上拆下来并留在原地：脱离父零件，桌面坐标回填为它当前的轴线位置。
    /// <para>
    /// 插片（DFM1T3）除外：它只能插在 C4W 立方体里，拆下来就变成「单独摆在桌面上」的非法状态，这里不拆（直接返回）。
    /// </para>
    /// </summary>
    public static void DetachPart(Scene scene, ResolvedScene resolved, string partId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var part = scene.FindPart(partId);
        if (part is null || part.ParentId is null) return;
        if (AssemblyRules.IsInsertPart(part)) return;   // 插片不能单独摆在桌面上：不能拆
        var state = resolved.Part(partId);
        if (state is not null) part.Pos = new Vector3(state.Axis.X, state.Axis.Y, 0f);
        AssemblyRules.Detach(part);
    }

    /// <summary>
    /// 把光学件从镜架里取出来并留在原地。
    /// 镜架的锁紧环拧着（<c>ringLocked</c>，默认拧紧）时取不出来，返回 false。
    /// </summary>
    public static bool UnmountOptic(Scene scene, ResolvedScene resolved, string elementId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var element = scene.FindById(elementId);
        if (element is null || element.MountPartId is null) return false;
        if (IsOpticLocked(scene, elementId)) return false;
        var state = resolved.Optic(elementId);
        if (state is not null) element.Pos = state.Pos;
        AssemblyRules.UnmountOptic(element);
        return true;
    }

    /// <summary>这个光学件是不是被镜架的锁紧环锁住了（锁着就不能从镜架里取出来）。</summary>
    public static bool IsOpticLocked(Scene scene, string elementId)
    {
        var element = scene.FindById(elementId);
        if (element?.MountPartId is null) return false;
        var mount = scene.FindPart(element.MountPartId);
        return mount is not null && PartAdjustments.TryGet(mount, "ring", out var def) &&
               PartAdjustments.Value(mount, def) > 0.5;
    }

    /// <summary>接杆支架的锁紧螺丝是不是拧着（锁着时接杆高度不能改）。</summary>
    public static bool IsPostLocked(Scene scene, string postId)
    {
        var post = scene.FindPart(postId);
        if (post is null || post.ParentId is null) return false;
        var holder = scene.FindPart(post.ParentId);
        return holder is not null && PartAdjustments.TryGet(holder, "lock", out var def) &&
               PartAdjustments.Value(holder, def) > 0.5;
    }

    /// <summary>装配体的根零件 id（沿着父链一直往上找）；零件自己就是根时返回自己。</summary>
    public static string RootOf(Scene scene, string partId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var current = scene.FindPart(partId);
        int guard = 0;
        while (current?.ParentId is not null && guard++ < 64)
        {
            var parent = scene.FindPart(current.ParentId);
            if (parent is null) break;
            current = parent;
        }
        return current?.Id ?? partId;
    }

    // ── 高度调整（接杆在支架里滑动） ────────────────────────────────────────

    /// <summary>接杆的「插入深度 → 光学件高度」换算所需的中间量。ZOffset 是滑环调焦 / 五轴可动座偏移带来的光学件竖直增量。</summary>
    private readonly record struct HeightLink(
        Part Post, string MountId, string OpticId, double HolderBottom, double Support, double Bottom,
        double ZOffset, double SlideMin, double SlideMax);

    private static List<HeightLink> CollectHeightLinks(Scene scene, ResolvedScene resolved)
    {
        var links = new List<HeightLink>();
        foreach (var post in scene.Parts)
        {
            if (post.Kind != PartKind.Post || post.ParentId is null) continue;
            var postState = resolved.Part(post.Id);
            if (postState is null) continue;

            var mount = scene.ChildrenOf(post.Id).FirstOrDefault(p => p.Kind == PartKind.Mount);
            if (mount is null) continue;
            var mountState = resolved.Part(mount.Id);
            if (mountState?.OpticId is null) continue;
            if (!MountSpecs.TryGet(mount.ModelKey, out var spec)) continue;

            var optic = scene.FindById(mountState.OpticId);
            double bottom = MountSpecs.BottomOffset(spec, optic);
            double support = postState.TopZ - postState.BottomZ;      // E = L − 1
            double holderBottom = postState.BottomZ - postState.Slide;

            // 光学件实际世界 Z 与「标称插深公式（不含偏移项）」的差，对 slide 线性不变：
            // 五轴 Y 平移（含俯仰/滚转投影后的竖直分量）与套管滑环调焦都走这里计入，不再让「已对齐」差一截。
            double nominalAtCurrentSlide = holderBottom + postState.Slide + support - bottom;
            double opticWorldZ = MountedOpticPos(mount, mountState).Z;
            double zOffset = opticWorldZ - nominalAtCurrentSlide;

            links.Add(new HeightLink(post, mount.Id, mountState.OpticId,
                holderBottom, support, bottom, zOffset,
                postState.SlideMin, postState.SlideMax));
        }
        return links;
    }

    private static double HeightFromSlide(HeightLink link, double slide) =>
        link.HolderBottom + slide + link.Support - link.Bottom + link.ZOffset;

    /// <summary>
    /// 把所有「接杆 + 镜架 + 光学件」装配体对齐到同一条光轴高度（预设与旧存档用，口径同网站 alignHeights）：
    /// 目标高度取「请求高度」与各装配体可调下界的最大者；全部超出时退到可调上界。
    /// 返回最终光轴高度。
    /// </summary>
    public static double AlignAxis(Scene scene, double requestedZ)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var resolved = Resolve(scene);
        var links = CollectHeightLinks(scene, resolved);
        if (links.Count == 0) return requestedZ;

        double lo = requestedZ, hi = double.PositiveInfinity;
        foreach (var link in links)
        {
            lo = Math.Max(lo, HeightFromSlide(link, link.SlideMin));
            hi = Math.Min(hi, HeightFromSlide(link, link.SlideMax));
        }
        double target = lo <= hi ? lo : (double.IsFinite(hi) ? hi : requestedZ);

        foreach (var link in links)
        {
            double slide = Math.Clamp(target - link.ZOffset + link.Bottom - link.Support - link.HolderBottom,
                link.SlideMin, link.SlideMax);
            link.Post.Params.Set("slide", slide);
        }
        return target;
    }

    /// <summary>已装到接杆上的光学件的可调高度范围（mm）；没装到接杆上时返回 null。</summary>
    public static (double Min, double Max)? OpticHeightRange(Scene scene, ResolvedScene resolved, string elementId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        var link = CollectHeightLinks(scene, resolved)
            .FirstOrDefault(l => string.Equals(l.OpticId, elementId, StringComparison.Ordinal));
        if (link.Post is null) return null;
        return (HeightFromSlide(link, link.SlideMin), HeightFromSlide(link, link.SlideMax));
    }

    /// <summary>把已装到接杆上的光学件调到指定高度（改接杆插入深度，超出可调范围时钳制）；返回实际高度。</summary>
    public static double SetOpticHeight(Scene scene, ResolvedScene resolved, string elementId, double targetZ)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var element = scene.FindById(elementId);
        if (element?.MountPartId is null) return element?.Pos.Z ?? targetZ;

        var mount = scene.FindPart(element.MountPartId);
        var post = mount?.ParentId is null ? null : scene.FindPart(mount.ParentId);
        if (post is null || post.Kind != PartKind.Post) return element.Pos.Z;
        if (IsPostLocked(scene, post.Id)) return element.Pos.Z;   // 支架锁紧螺丝拧着：高度锁死

        var link = CollectHeightLinks(scene, resolved)
            .FirstOrDefault(l => string.Equals(l.Post.Id, post.Id, StringComparison.Ordinal));
        if (link.Post is null) return element.Pos.Z;

        double slide = Math.Clamp(targetZ - link.ZOffset + link.Bottom - link.Support - link.HolderBottom,
            link.SlideMin, link.SlideMax);
        link.Post.Params.Set("slide", slide);
        return HeightFromSlide(link, slide);
    }

    /// <summary>
    /// 直接设定接杆的插入深度（属性面板用）；钳制到 [SlideMin, SlideMax]，被支架锁紧螺丝锁住时不变。
    /// 返回实际生效的插入深度。
    /// </summary>
    public static double SetPostSlide(Scene scene, ResolvedScene resolved, string postId, double value)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var post = scene.FindPart(postId);
        var state = resolved.Part(postId);
        if (post is null || state is null) return 0d;
        double current = post.Params.Contains("slide") ? post.GetDouble("slide") : state.Slide;
        if (IsPostLocked(scene, postId)) return current;
        double next = Math.Clamp(value, state.SlideMin, state.SlideMax);
        post.Params.Set("slide", next);
        return next;
    }

    /// <summary>接杆插入深度步进（PageUp / PageDown、浮动条用）；返回新的插入深度。</summary>
    public static double StepPostSlide(Scene scene, ResolvedScene resolved, string postId, double delta)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var post = scene.FindPart(postId);
        var state = resolved.Part(postId);
        if (post is null || state is null) return 0d;

        double current = post.Params.Contains("slide") ? post.GetDouble("slide") : state.Slide;
        if (IsPostLocked(scene, postId)) return current;   // 锁紧螺丝拧着：不能滑
        double next = Math.Clamp(Math.Floor((current + delta) * 100d + 0.5d) / 100d, state.SlideMin, state.SlideMax);
        post.Params.Set("slide", next);
        return next;
    }
}
