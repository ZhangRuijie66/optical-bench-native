using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 回归：<see cref="CoaxialGroup.Rotate"/> 整组旋转只能把增量累加到光学件的<strong>基准</strong>朝向（el.Yaw）。
/// <para>
/// 旧缺陷：写成 <c>el.Yaw = o.Yaw + deltaDeg</c>，其中 o.Yaw 是解析后的朝向
/// = 基准 + 底座旋转台继承旋转（adjRot）+ 镜架偏摆螺丝微调（adjYaw）。
/// 把解析值写回基准 = 把继承旋转与螺丝微调固化进基准，下次解析再叠一次 →
/// 每转一次都漂移（转 90° 实际变了 90° + 继承 + 微调），且不可逆。
/// </para>
/// <para>
/// 夹具每条装配体：RP005 旋转台（adjRot，继承旋转）→ PH100 支架 → TR100 接杆 → K5X1 五轴调整架
/// （adjPitch / adjYaw / adjX / adjY / adjAxial 全部非零）→ 透镜（基准 yaw 也不为 0）。
/// </para>
/// </summary>
public class CoaxialGroupRotationDriftTests
{
    private static readonly string[] ScrewKeys = ["adjPitch", "adjYaw", "adjX", "adjY", "adjAxial"];

    private static void AssertClose(double expected, double actual, double tol, string what) =>
        Assert.True(Math.Abs(expected - actual) <= tol,
            $"{what}：期望 {expected:R}，实际 {actual:R}，差 {actual - expected:R}，容差 {tol:R}");

    private static Part AddPart(Scene scene, string key, float x = 0, float y = 0, Part? parent = null)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        if (parent is not null) part.ParentId = parent.Id;
        scene.AddPart(part);
        return part;
    }

    private static void SetScrew(Part part, string role, double value)
    {
        Assert.True(PartAdjustments.TryGet(part, role, out var def), $"{part.ModelKey} 没有角色 {role}");
        double applied = PartAdjustments.Set(part, def, value);
        AssertClose(value, applied, 1e-9, $"{part.ModelKey} 螺丝 {role} 设定值");
    }

    private sealed record Arm(Part Base, Part Holder, Part Post, Part Mount, OpticalElement Optic);

    /// <summary>一条装配：RP005 旋转台 → PH100 支架 → TR100 接杆 → K5X1 五轴调整架 → 透镜。</summary>
    private static Arm AddArm(Scene scene, float x, double baseYaw, double rot, double pitch, double yaw,
        double adjX, double adjY, double adjAxial, double pitchBase, double rollBase)
    {
        var b = AddPart(scene, "RP005", x);
        var h = AddPart(scene, "PH100", x, 0, b);
        var p = AddPart(scene, "TR100", 0, 0, h);
        var m = AddPart(scene, "K5X1", 0, 0, p);
        var o = ElementLibrary.Create("lens", scene);
        o.Yaw = baseYaw;
        o.Pitch = pitchBase;
        o.Roll = rollBase;
        scene.Add(o);
        AssemblyRules.MountOptic(o, m);
        // 螺丝微调：旋转台的继承旋转 + 镜架俯仰/偏摆 + 五轴 X/Y/Z 平移
        SetScrew(b, "rot", rot);
        SetScrew(m, "pitch", pitch);
        SetScrew(m, "yaw", yaw);
        SetScrew(m, "x", adjX);
        SetScrew(m, "y", adjY);
        SetScrew(m, "z", adjAxial);
        return new Arm(b, h, p, m, o);
    }

    /// <summary>两条装配体打成同一个同轴组：每条都带非零的继承旋转与全部五颗镜架螺丝微调。</summary>
    private static (Scene Scene, Arm[] Arms) BuildGrouped()
    {
        var scene = new Scene();
        var arms = new[]
        {
            AddArm(scene, -150f, baseYaw: 25d, rot: +1.5d, pitch: +0.4d, yaw: +0.7d,
                adjX: +0.3d, adjY: -0.2d, adjAxial: +0.5d, pitchBase: 3d, rollBase: 2d),
            AddArm(scene, +150f, baseYaw: -10d, rot: -0.8d, pitch: -0.3d, yaw: +0.5d,
                adjX: -0.4d, adjY: +0.2d, adjAxial: -0.6d, pitchBase: -2d, rollBase: 1.5d),
        };
        var resolved = AssemblyResolver.Resolve(scene);   // 先解析一次：确保初始场景本身可解析
        Assert.All(resolved.Optics.Values, o => Assert.True(o.Traced));
        // 直接给根零件打组号：五轴架各条带有不同的俯仰 / adjAxial 微调，光学件实际高度差超过
        // CoaxialAxis 的 0.05 mm 同高容差，「同高自动编组」（CoaxialRoots）在这里不适用；
        // 而整组旋转只依赖根零件上的组号（axisGroup）。同高装配体的自动编组路径由现有 CoaxialSystemTests 覆盖。
        foreach (var a in arms) a.Base.Params.Set(CoaxialGroup.ParamKey, "g-drift");
        var gid = CoaxialGroup.GroupIdOf(scene, arms[0].Base.Id);
        Assert.Equal("g-drift", gid);
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, arms[1].Base.Id));
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, arms[1].Optic.Id));    // 从光学件也问得到组号
        Assert.Equal(2, CoaxialGroup.RootsInGroup(scene, gid!).Count);
        return (scene, arms);
    }

    /// <summary>快照每条装配体上的全部调节量（镜架五颗螺丝 + 旋转台旋转微调），键 = 零件 id:参数名。</summary>
    private static Dictionary<string, double> SnapshotAdjustments(Arm[] arms)
    {
        var d = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var a in arms)
        {
            foreach (var key in ScrewKeys)
            {
                Assert.True(a.Mount.Params.Contains(key), $"K5X1 应存在调节参数 {key}");
                d[a.Mount.Id + ":" + key] = a.Mount.GetDouble(key, double.NaN);
            }
            Assert.True(a.Base.Params.Contains("adjRot"), "RP005 应存在旋转微调参数 adjRot");
            d[a.Base.Id + ":adjRot"] = a.Base.GetDouble("adjRot", double.NaN);
        }
        return d;
    }

    /// <summary>所有螺丝 / 旋转台微调量必须与旋转前逐位完全一致（且夹具里每个值都非零，测得出漂移）。</summary>
    private static void AssertAdjustmentsUntouched(Dictionary<string, double> before, Dictionary<string, double> after,
        string when)
    {
        Assert.Equal(before.Count, after.Count);
        foreach (var (key, value) in before)
        {
            Assert.True(after.ContainsKey(key), $"{when}：缺少调节量 {key}");
            Assert.True(value != 0d, $"{when}：夹具的 {key} 应为非零微调");
            Assert.Equal(value, after[key]);   // 精确相等：旋转根本不该碰这些参数
        }
    }

    private static Dictionary<string, double> MountYawParams(Arm[] arms) =>
        arms.ToDictionary(a => a.Mount.Id, a => a.Mount.GetDouble("yaw", 0d), StringComparer.Ordinal);

    [Fact]
    public void Rotate90_KeepsEveryScrewAdjustment_AndResolvedYawIsBasePlusInheritedPlusAdj()
    {
        var (scene, arms) = BuildGrouped();
        var resolved0 = AssemblyResolver.Resolve(scene);

        var worldYaw0 = new double[arms.Length];
        var worldPitch0 = new double[arms.Length];
        var worldRoll0 = new double[arms.Length];
        var baseYaw0 = new double[arms.Length];
        var basePitch0 = new double[arms.Length];
        var baseRoll0 = new double[arms.Length];
        var pos0 = new Vector3[arms.Length];
        var faceBase0 = new bool[arms.Length];
        var screws0 = SnapshotAdjustments(arms);
        var mountYaw0 = MountYawParams(arms);
        double pivotX = arms[0].Base.Pos.X, pivotY = arms[0].Base.Pos.Y;

        for (int i = 0; i < arms.Length; i++)
        {
            var o = resolved0.Optic(arms[i].Optic.Id)!;
            worldYaw0[i] = o.Yaw;
            worldPitch0[i] = o.Pitch;
            worldRoll0[i] = o.Roll;
            faceBase0[i] = o.FaceBase;
            pos0[i] = o.Pos;
            baseYaw0[i] = arms[i].Optic.Yaw;
            basePitch0[i] = arms[i].Optic.Pitch;
            baseRoll0[i] = arms[i].Optic.Roll;

            // 转前：解析朝向 = 基准 + 底座旋转台继承旋转 + 镜架偏摆螺丝微调（确认夹具真的带上了这两项）
            double inherited = arms[i].Base.GetDouble("adjRot", 0d);
            double adjYaw = arms[i].Mount.GetDouble("adjYaw", 0d);
            Assert.True(Math.Abs(inherited) > 0.1, "夹具应带底座旋转台的继承旋转");
            Assert.True(Math.Abs(adjYaw) > 0.1, "夹具应带镜架偏摆螺丝微调");
            AssertClose(baseYaw0[i] + inherited + adjYaw, worldYaw0[i], 1e-6, $"转前装配体 {i} 的解析朝向");
        }

        // ── 整组转 90° ────────────────────────────────────────────────────────
        Assert.True(CoaxialGroup.Rotate(scene, resolved0, arms[0].Base.Id, 90, out var reason), reason);

        // 1) 螺丝微调量全部原样（adjPitch / adjYaw / adjX / adjY / adjAxial，外加旋转台 adjRot）
        AssertAdjustmentsUntouched(screws0, SnapshotAdjustments(arms), "转 90° 后");

        for (int i = 0; i < arms.Length; i++)
        {
            var el = arms[i].Optic;

            // 2) 基准朝向：只加 90°，没有把继承旋转 / 微调固化进来；Pitch / Roll 基准不动
            AssertClose(baseYaw0[i] + 90d, el.Yaw, 1e-9, $"装配体 {i} 旋转后的基准 yaw");
            Assert.Equal(basePitch0[i], el.Pitch);   // 绕竖直轴转不改变 pitch / roll，基准也不该被碰
            Assert.Equal(baseRoll0[i], el.Roll);

            // 3) 镜架零件那一路仍是「基准 + 增量」：每个镜架自己的 yaw 参数也只加一次 90°
            AssertClose(mountYaw0[arms[i].Mount.Id] + 90d, arms[i].Mount.GetDouble("yaw", 0d), 1e-9,
                $"装配体 {i} 镜架 yaw 参数");
        }

        // 4) 转完再解析：世界朝向 = 基准 + 继承旋转 + 微调，整体相对关系保持
        var resolved1 = AssemblyResolver.Resolve(scene);
        for (int i = 0; i < arms.Length; i++)
        {
            var o = resolved1.Optic(arms[i].Optic.Id)!;
            double inherited = arms[i].Base.GetDouble("adjRot", 0d);
            double adjYaw = arms[i].Mount.GetDouble("adjYaw", 0d);

            AssertClose(baseYaw0[i] + 90d + inherited + adjYaw, o.Yaw, 1e-6,
                $"装配体 {i} 旋转后解析朝向 = 基准 + 继承 + 微调");
            AssertClose(worldYaw0[i] + 90d, o.Yaw, 1e-6, $"装配体 {i} 世界朝向恰好 +90°");
            // pitch / roll / FaceBase 保持（含基准 + 螺丝微调后的俯仰）
            AssertClose(worldPitch0[i], o.Pitch, 1e-6, $"装配体 {i} 世界 pitch 不变");
            AssertClose(worldRoll0[i], o.Roll, 1e-6, $"装配体 {i} 世界 roll 不变");
            Assert.Equal(faceBase0[i], o.FaceBase);
            Assert.True(Math.Abs(arms[i].Mount.GetDouble("adjPitch", 0d)) > 0.1, "夹具应带俯仰螺丝微调");

            // 5) 位置与世界朝向一致：光学件（含五轴 X/Y/Z 平移偏移）绕支点整体转 90°
            const double rad = 90d * Math.PI / 180d;
            double cs = Math.Cos(rad), sn = Math.Sin(rad);
            double dx = pos0[i].X - pivotX, dy = pos0[i].Y - pivotY;
            AssertClose(pivotX + dx * cs - dy * sn, o.Pos.X, 2e-3, $"装配体 {i} 光学件 X 绕支点旋转");
            AssertClose(pivotY + dx * sn + dy * cs, o.Pos.Y, 2e-3, $"装配体 {i} 光学件 Y 绕支点旋转");
            AssertClose(pos0[i].Z, o.Pos.Z, 1e-3, $"装配体 {i} 光学件 Z 不变");
        }

        // 两条装配体世界朝向之差（含各自不同的继承旋转 / 微调）转前转后完全一致
        AssertClose(worldYaw0[0] - worldYaw0[1],
            resolved1.Optic(arms[0].Optic.Id)!.Yaw - resolved1.Optic(arms[1].Optic.Id)!.Yaw,
            1e-6, "两条装配体之间的相对朝向差保持");
    }

    [Fact]
    public void TwoConsecutiveRotations_AddEachDeltaExactlyOnce_NotTwice()
    {
        var (scene, arms) = BuildGrouped();
        var r0 = AssemblyResolver.Resolve(scene);
        var worldYaw0 = arms.Select(a => r0.Optic(a.Optic.Id)!.Yaw).ToArray();
        var baseYaw0 = arms.Select(a => a.Optic.Yaw).ToArray();
        var screws0 = SnapshotAdjustments(arms);

        // 第一次：转 90°
        Assert.True(CoaxialGroup.Rotate(scene, r0, arms[0].Base.Id, 90, out var why1), why1);
        var r1 = AssemblyResolver.Resolve(scene);
        for (int i = 0; i < arms.Length; i++)
        {
            AssertClose(baseYaw0[i] + 90d, arms[i].Optic.Yaw, 1e-9, $"第一次后装配体 {i} 基准 yaw");
            AssertClose(worldYaw0[i] + 90d, r1.Optic(arms[i].Optic.Id)!.Yaw, 1e-6, $"第一次后装配体 {i} 世界朝向");
        }
        AssertAdjustmentsUntouched(screws0, SnapshotAdjustments(arms), "第一次旋转后");

        // 第二次：再转 90°（用第一次之后新解析的 r1）
        Assert.True(CoaxialGroup.Rotate(scene, r1, arms[0].Base.Id, 90, out var why2), why2);
        var r2 = AssemblyResolver.Resolve(scene);
        for (int i = 0; i < arms.Length; i++)
        {
            double inherited = arms[i].Base.GetDouble("adjRot", 0d);
            double adjYaw = arms[i].Mount.GetDouble("adjYaw", 0d);
            Assert.True(Math.Abs(inherited) > 0.1 && Math.Abs(adjYaw) > 0.1, "夹具应带继承旋转与偏摆微调");

            // 基准只累计 +180°：第二次的增量只加一次，不是把（继承 + 微调）再叠一遍
            AssertClose(baseYaw0[i] + 180d, arms[i].Optic.Yaw, 1e-9, $"第二次后装配体 {i} 基准 yaw");
            // 世界朝向累计 +180°；每一步的增量都恰好是 +90°
            double yaw1 = r1.Optic(arms[i].Optic.Id)!.Yaw;
            double yaw2 = r2.Optic(arms[i].Optic.Id)!.Yaw;
            AssertClose(worldYaw0[i] + 180d, yaw2, 1e-6, $"第二次后装配体 {i} 世界朝向");
            AssertClose(90d, yaw1 - worldYaw0[i], 1e-6, $"装配体 {i} 第一步增量");
            AssertClose(90d, yaw2 - yaw1, 1e-6, $"装配体 {i} 第二步增量");
            // 基准 + 继承旋转 + 微调 在两次旋转后依然成立
            AssertClose(arms[i].Optic.Yaw + inherited + adjYaw, yaw2, 1e-6,
                $"两次旋转后装配体 {i} 朝向分解");
        }
        AssertAdjustmentsUntouched(screws0, SnapshotAdjustments(arms), "第二次旋转后");
    }

    [Theory]
    [InlineData(1.5, 0.0)]    // 只有底座旋转台的继承旋转
    [InlineData(0.0, 0.7)]    // 只有镜架偏摆螺丝微调
    [InlineData(1.5, 0.7)]    // 两者同时
    [InlineData(2.5, -1.3)]   // 一正一负
    public void InheritedRotation_And_YawScrew_AreNeverBakedIntoBase(double rot, double adjYaw)
    {
        var scene = new Scene();
        var arms = new[]
        {
            AddArm(scene, -150f, baseYaw: 25d, rot: rot, pitch: 0d, yaw: adjYaw, adjX: 0d, adjY: 0d, adjAxial: 0d,
                pitchBase: 0d, rollBase: 0d),
            AddArm(scene, +150f, baseYaw: -10d, rot: rot, pitch: 0d, yaw: adjYaw, adjX: 0d, adjY: 0d, adjAxial: 0d,
                pitchBase: 0d, rollBase: 0d),
        };
        var r0 = AssemblyResolver.Resolve(scene);
        Assert.Equal(2, CoaxialGroup.Group(scene, r0, arms[0].Base.Id));

        var world0 = arms.Select(a => r0.Optic(a.Optic.Id)!.Yaw).ToArray();
        var base0 = arms.Select(a => a.Optic.Yaw).ToArray();
        for (int i = 0; i < arms.Length; i++)
        {
            // 夹具确实带上了继承旋转 / 偏摆微调：解析朝向 = 基准 + rot + adjYaw
            AssertClose(arms[i].Optic.Yaw + rot + adjYaw, world0[i], 1e-6, $"装配体 {i} 转前解析朝向");
            if (rot != 0d) Assert.True(Math.Abs(rot) > 0.1);
            if (adjYaw != 0d) Assert.True(Math.Abs(adjYaw) > 0.1);
        }

        const double step = 30d;
        Assert.True(CoaxialGroup.Rotate(scene, r0, arms[0].Base.Id, step, out var why), why);
        var r1 = AssemblyResolver.Resolve(scene);
        for (int i = 0; i < arms.Length; i++)
        {
            // 基准只加 step（若把 rot / adjYaw 固化进基准，这里会是 +rot+adjYaw 的额外量）
            AssertClose(base0[i] + step, arms[i].Optic.Yaw, 1e-9,
                $"装配体 {i} 旋转后基准 yaw 只加 {step}°");
            AssertClose(world0[i] + step, r1.Optic(arms[i].Optic.Id)!.Yaw, 1e-6,
                $"装配体 {i} 旋转 30° 后世界朝向恰好 +30°");
            AssertClose(arms[i].Optic.Yaw + rot + adjYaw, r1.Optic(arms[i].Optic.Id)!.Yaw, 1e-6,
                $"装配体 {i} 旋转后：解析朝向 = 基准 + 继承旋转 + 微调");
        }
    }
}
