using System.Numerics;
using System.Reflection;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 五轴调整架 K5X1 / KC5X1 的视口调节旋钮（俯仰 pitch / 偏摆 yaw）。
/// <para>
/// 位置依据：Thorlabs 官方说明里俯仰/偏摆/Z 由三个 1/4"-80 滚花旋钮共同承担（Z = 三者同向等量旋转），
/// 侧面两个小旋钮是 X/Y 平移的 3/16"-100 调节螺丝。下面的期望坐标来自官方 STEP 按归一化参数
/// （app = R·(raw − origin_raw)）后的独立 SOLID 实测：
/// K5X1 的 SOLID 16/17/26（r=7.366、z=34.70..46.13），KC5X1 的 SOLID 3/4/5（r=8.700、z=14.54..18.35）。
/// </para>
/// </summary>
public class FiveAxisKnobTests
{
    private static readonly MethodInfo MountKnobsMethod =
        typeof(PartMeshes).GetMethod("MountKnobs", BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly record struct Knob(string Role, Vector3 Center, char Axis, float Radius, float Length);

    private static IReadOnlyList<Knob> MountKnobs(string modelKey)
    {
        var raw = (System.Collections.IEnumerable)MountKnobsMethod.Invoke(null, [modelKey])!;
        var list = new List<Knob>();
        foreach (var o in raw)
        {
            var t = o!.GetType();
            list.Add(new Knob(
                (string)t.GetProperty("Role")!.GetValue(o)!,
                (Vector3)t.GetProperty("Center")!.GetValue(o)!,
                (char)t.GetProperty("Axis")!.GetValue(o)!,
                (float)t.GetProperty("Radius")!.GetValue(o)!,
                (float)t.GetProperty("Length")!.GetValue(o)!));
        }
        return list;
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void FiveAxisMounts_ExposeExactlyPitchAndYawKnobs(string modelKey)
    {
        var knobs = MountKnobs(modelKey);
        Assert.Equal(2, knobs.Count);
        Assert.Equal(["pitch", "yaw"], knobs.Select(k => k.Role).ToArray());
        Assert.All(knobs, k =>
        {
            Assert.Equal('z', k.Axis);          // 俯仰/偏摆/Z 的 1/4"-80 旋钮轴线沿光轴（+Z）
            Assert.True(k.Radius > 0f);
            Assert.True(k.Length > 0f);
            Assert.True(float.IsFinite(k.Center.X) && float.IsFinite(k.Center.Y) && float.IsFinite(k.Center.Z));
        });
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void FiveAxisKnobCenters_SitInsideOfficialModelBbox(string modelKey)
    {
        var model = OfficialModels.Get(modelKey);
        Assert.NotNull(model);
        float minX = model!.Bbox[0], minY = model.Bbox[1], minZ = model.Bbox[2];
        float maxX = model.Bbox[3], maxY = model.Bbox[4], maxZ = model.Bbox[5];
        foreach (var k in MountKnobs(modelKey))
        {
            Assert.InRange(k.Center.X, minX, maxX);
            Assert.InRange(k.Center.Y, minY, maxY);
            Assert.InRange(k.Center.Z, minZ, maxZ);
        }
    }

    [Fact]
    public void K5X1_KnobsLandOnRealRearQuarterInchKnobs()
    {
        // 三个真实 1/4"-80 旋钮在背面 (−Z)：左下 (-18.67,-19.05)、右上 (19.05,18.67)、左上 (-18.67,18.67)。
        // 左下是底排唯一那颗 → pitch（控制绕 X 的俯仰）；右上是右列唯一那颗 → yaw（控制绕 Y 的偏摆）；
        // 左上直角角点那颗留给未建模的 Z/共模（Z = 三颗同向等量旋转）。
        var knobs = MountKnobs("K5X1");
        var pitch = knobs.Single(k => k.Role == "pitch");
        var yaw = knobs.Single(k => k.Role == "yaw");
        Assert.Equal(new Vector3(-18.67f, -19.05f, 42.55f), pitch.Center);
        Assert.Equal(new Vector3(19.05f, 18.67f, 42.55f), yaw.Center);

        foreach (var k in knobs)
        {
            // 黄铜帽必须完整包住模型滚花头（r=7.366、z=39.0..46.13），盖在真实旋钮上而不是另起一颗。
            Assert.True(k.Radius >= 7.366f, $"{k.Role} 帽半径 {k.Radius} 应不小于真实滚花半径 7.366");
            Assert.True(k.Center.Z - k.Length / 2f <= 39.0f);
            Assert.True(k.Center.Z + k.Length / 2f >= 46.13f);
        }
    }

    [Fact]
    public void KC5X1_KnobsLandOnRealCornerQuarterInchKnobs()
    {
        // 三个真实 1/4"-80 滚花轮夹在前后板之间的三个角：(-25.4,-25.4)、(25.4,-25.4)、(25.4,25.4)，
        // r=8.700、z=14.54..18.35。右上 (25.4,25.4) 为 pitch，左下 (-25.4,-25.4) 为 yaw；
        // 右下 (25.4,-25.4) 留给未建模的 Z/共模。
        var knobs = MountKnobs("KC5X1");
        var pitch = knobs.Single(k => k.Role == "pitch");
        var yaw = knobs.Single(k => k.Role == "yaw");
        Assert.Equal(new Vector3(25.4f, 25.4f, 16.45f), pitch.Center);
        Assert.Equal(new Vector3(-25.4f, -25.4f, 16.45f), yaw.Center);

        foreach (var k in knobs)
        {
            Assert.True(k.Radius >= 8.700f, $"{k.Role} 帽半径 {k.Radius} 应不小于真实滚花轮半径 8.700");
            Assert.True(k.Center.Z - k.Length / 2f <= 14.54f);
            Assert.True(k.Center.Z + k.Length / 2f >= 18.35f);
        }
    }

    [Theory]
    [InlineData("DFM1T3")]
    [InlineData("HCS010")]
    [InlineData("LMR1")]
    [InlineData("NOT_A_MODEL")]
    [InlineData("")]
    public void UnknownModels_StillHaveNoKnobTable(string modelKey)
    {
        Assert.Empty(MountKnobs(modelKey));
    }

    [Fact]
    public void ExistingKnobTables_AreUnchanged()
    {
        Assert.Equal(["pitch", "yaw"], MountKnobs("KM100").Select(k => k.Role).ToArray());
        Assert.Equal(["pitch", "yaw"], MountKnobs("KM200").Select(k => k.Role).ToArray());
        Assert.Equal(["pitch", "yaw"], MountKnobs("KCB1").Select(k => k.Role).ToArray());
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void BrassKnobMeshes_ArePickablePitchAndYawRoles_AtMountKnobsCenters(string modelKey)
    {
        var scene = new Scene();
        var mount = PartLibrary.Create(modelKey, scene);
        scene.AddPart(mount);
        var resolved = AssemblyResolver.Resolve(scene);
        var state = resolved.Part(mount.Id)!;
        var basis = ElementBasis.Of(state.Center, state.Yaw, state.Pitch, state.Roll, state.FaceBase);
        var meshes = PartMeshes.Build(scene, resolved, mount, isDark: true);

        var pitch = meshes.Single(m => m.Tag == mount.Id + "#pitch");
        var yaw = meshes.Single(m => m.Tag == mount.Id + "#yaw");
        // 官方模型两条（固定镜架 + 可动座）+ 两块带角色的黄铜网格（pitch / yaw 各一条）
        Assert.Equal(4, meshes.Count);
        Assert.Equal(MaterialKind.Brass, pitch.Material.Kind);
        Assert.Equal(MaterialKind.Brass, yaw.Material.Kind);
        Assert.True(pitch.IsPickable && yaw.IsPickable);
        Assert.All(meshes, m => Assert.True(m.IsPickable));

        foreach (var knob in MountKnobs(modelKey))
        {
            var mesh = knob.Role == "pitch" ? pitch : yaw;
            // 网格已烘焙到世界坐标；换回镜架局部系（U/V/W 正交）后与 KnobDef.Center 比较。
            // KnobMesh 的端面槽口关于中心对称：顶点包围盒中心 = KnobDef.Center。
            var lo = new Vector3(float.PositiveInfinity);
            var hi = new Vector3(float.NegativeInfinity);
            foreach (var world in mesh.Positions)
            {
                var d = world - basis.Pos;
                var q = new Vector3(Vector3.Dot(d, basis.U), Vector3.Dot(d, basis.V), Vector3.Dot(d, basis.W));
                lo = Vector3.Min(lo, q);
                hi = Vector3.Max(hi, q);
            }
            var center = (lo + hi) * 0.5f;
            Assert.True(Vector3.Distance(center, knob.Center) < 0.02f,
                $"{modelKey}#{knob.Role} 黄铜网格中心 {center} 应与旋钮定义 {knob.Center} 一致");
            // 轴向厚度（含两端槽口外露）覆盖真实旋钮的轴向区间
            Assert.True(hi.Z - lo.Z >= knob.Length);
            Assert.True(lo.X < knob.Center.X && hi.X > knob.Center.X);
            Assert.True(lo.Y < knob.Center.Y && hi.Y > knob.Center.Y);
        }
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    [InlineData("KM100")]
    public void BrassKnobs_FollowTheOfficialModel_WhenBackSideFlipsIt180(string modelKey)
    {
        // km 分支在 back < 0 时把官方模型绕 Y 转 180°；黄铜旋钮必须一起转，否则会与模型脱开。
        var scene = new Scene();
        var mount = PartLibrary.Create(modelKey, scene);
        scene.AddPart(mount);
        var resolved = AssemblyResolver.Resolve(scene);
        var state = resolved.Part(mount.Id)!;
        var basis = ElementBasis.Of(state.Center, state.Yaw, state.Pitch, state.Roll, state.FaceBase);
        var meshes = PartMeshes.Build(scene, resolved, mount, isDark: true, back: -1);

        foreach (var knob in MountKnobs(modelKey))
        {
            var mesh = meshes.Single(m => m.Tag == mount.Id + "#" + knob.Role);
            var lo = new Vector3(float.PositiveInfinity);
            var hi = new Vector3(float.NegativeInfinity);
            foreach (var world in mesh.Positions)
            {
                var d = world - basis.Pos;
                var q = new Vector3(Vector3.Dot(d, basis.U), Vector3.Dot(d, basis.V), Vector3.Dot(d, basis.W));
                lo = Vector3.Min(lo, q);
                hi = Vector3.Max(hi, q);
            }
            var expected = new Vector3(-knob.Center.X, knob.Center.Y, -knob.Center.Z);   // RotateY(180)
            Assert.True(Vector3.Distance((lo + hi) * 0.5f, expected) < 0.02f,
                $"{modelKey}#{knob.Role} back=-1 时黄铜网格中心 {(lo + hi) * 0.5f} 应随模型到 {expected}");
        }
    }
}
