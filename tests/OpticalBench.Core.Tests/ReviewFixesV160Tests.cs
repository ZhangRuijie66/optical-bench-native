using System.Text.Json;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// v1.6.0 迭代清单中 Core 层修复的回归测试：A13（换型号种类守卫）、
/// A14（同族换型号保留调节量）、D9（未装镜架显式导出 mount=none）、D10（死代码清理）。
/// </summary>
public class ReviewFixesV160Tests
{
    private static (Scene Scene, Part Mount) BuildMountRig(string modelKey)
    {
        var scene = new Scene();
        var holder = PartLibrary.Create("PH100", scene);
        scene.AddPart(holder);
        var post = PartLibrary.Create("TR100", scene);
        post.ParentId = holder.Id;
        scene.AddPart(post);
        var mount = PartLibrary.Create(modelKey, scene);
        mount.ParentId = post.Id;
        scene.AddPart(mount);
        var lens = ElementLibrary.Create("lens", scene);
        lens.Params.Set("mount", "sm1");
        scene.Add(lens);
        AssemblyRules.MountOptic(lens, mount);
        AssemblyResolver.Resolve(scene);
        return (scene, mount);
    }

    // ── A13：换型号守卫补种类一致性 ─────────────────────────────────────────

    [Fact]
    public void A13_CrossKindModelChange_IsRejectedAtCoreLayer()
    {
        var (scene, mount) = BuildMountRig("KM100");
        // 跨种类但同为 Mount 之外的键（接杆 / 压块 / 底座），Core 层必须直接拒绝
        foreach (var other in new[] { "TR100", "CF125C", "BE1", "DT12XY", "CF125C-SCREW" })
        {
            Assert.False(AssemblyRules.ValidateModelChange(scene, mount, other, out var reason),
                $"跨种类 {other} 应被拒绝");
            Assert.False(string.IsNullOrWhiteSpace(reason));
            Assert.Equal("KM100", mount.ModelKey);
        }
        // 未知键仍按未知型号拒绝
        Assert.False(AssemblyRules.ValidateModelChange(scene, mount, "NO_SUCH_MODEL", out _));
        // 同种类的正常互换仍允许
        Assert.True(AssemblyRules.ValidateModelChange(scene, mount, "KM200", out var okReason), okReason);
    }

    [Fact]
    public void A13_UnknownModelKey_IsRejected()
    {
        var scene = new Scene();
        var part = PartLibrary.Create("LMR1", scene);
        scene.AddPart(part);
        Assert.False(AssemblyRules.ValidateModelChange(scene, part, "NO_SUCH_MODEL", out var reason));
        Assert.Contains("未知", reason);
    }

    // ── A14：同族换型号不清掉仍适用的调节量 ─────────────────────────────────

    [Fact]
    public void A14_KinematicFamilySwap_PreservesPitchAndYaw()
    {
        var (scene, mount) = BuildMountRig("KM100");
        mount.Params.Set("adjPitch", 1.2);
        mount.Params.Set("adjYaw", -0.6);

        string before = mount.ModelKey;
        mount.ModelKey = "KM200";
        int removed = PartAdjustments.ClearAdjustments(mount, before);

        Assert.Equal(0, removed);
        Assert.Equal(1.2, mount.GetDouble("adjPitch"), 6);
        Assert.Equal(-0.6, mount.GetDouble("adjYaw"), 6);
    }

    [Fact]
    public void A14_FiveAxisFamilySwap_PreservesAllFiveAdjustments()
    {
        var (scene, mount) = BuildMountRig("K5X1");
        mount.Params.Set("adjPitch", 2.1);
        mount.Params.Set("adjYaw", -1.7);
        mount.Params.Set("adjX", 0.5);
        mount.Params.Set("adjY", -0.4);
        mount.Params.Set("adjAxial", 2.8);

        string before = mount.ModelKey;
        mount.ModelKey = "KC5X1";
        int removed = PartAdjustments.ClearAdjustments(mount, before);

        Assert.Equal(0, removed);
        Assert.Equal(2.1, mount.GetDouble("adjPitch"), 6);
        Assert.Equal(-1.7, mount.GetDouble("adjYaw"), 6);
        Assert.Equal(0.5, mount.GetDouble("adjX"), 6);
        Assert.Equal(-0.4, mount.GetDouble("adjY"), 6);
        Assert.Equal(2.8, mount.GetDouble("adjAxial"), 6);
        Assert.Equal(2.8, PartAdjustments.FiveAxisOffset(mount).Z, 5);
        AssemblyResolver.Resolve(scene);
    }

    [Fact]
    public void A14_TubeFamilySwap_PreservesFocus()
    {
        var (scene, mount) = BuildMountRig("SM1L20");
        mount.Params.Set("adjAxial", 3.5);

        string before = mount.ModelKey;
        mount.ModelKey = "SM1L40";
        int removed = PartAdjustments.ClearAdjustments(mount, before);

        Assert.Equal(0, removed);
        Assert.Equal(3.5, mount.GetDouble("adjAxial"), 6);
        Assert.True(PartAdjustments.TryGet(mount, "focus", out var focus));
        Assert.Equal(3.5, PartAdjustments.Value(mount, focus), 6);
        AssemblyResolver.Resolve(scene);
    }

    [Fact]
    public void A14_FiveAxisToTube_StillClearsIncompatibleZAdjustment()
    {
        var (_, mount) = BuildMountRig("K5X1");
        mount.Params.Set("adjPitch", 1.0);
        mount.Params.Set("adjX", 0.3);
        mount.Params.Set("adjAxial", 3.2);   // 五轴 Z（角色 z），与套管 focus 不同义

        string before = mount.ModelKey;
        mount.ModelKey = "SM1L40";
        int removed = PartAdjustments.ClearAdjustments(mount, before);

        Assert.Equal(2, removed);            // adjX / adjAxial（adjY 未设、俯仰 / 偏摆同义保留）
        Assert.False(mount.Params.Contains("adjAxial"));
        Assert.False(mount.Params.Contains("adjX"));
        Assert.False(mount.Params.Contains("adjY"));
        Assert.Equal(1.0, mount.GetDouble("adjPitch"), 6);
        Assert.True(PartAdjustments.TryGet(mount, "focus", out var focus));
        Assert.Equal(0d, PartAdjustments.Value(mount, focus));
    }

    [Fact]
    public void A14_LmrToKm_PreservesRingLockOnlyWhereApplicable()
    {
        var (_, mount) = BuildMountRig("LMR1");
        mount.Params.Set("ringLocked", false);
        mount.Params.Set("adjPitch", 1.5);   // 不属于 LMR1 定义，不应被误删

        string before = mount.ModelKey;
        mount.ModelKey = "KM100";
        int removed = PartAdjustments.ClearAdjustments(mount, before);

        Assert.Equal(1, removed);            // 只删 ringLocked
        Assert.False(mount.Params.Contains("ringLocked"));
        Assert.Equal(1.5, mount.GetDouble("adjPitch"), 6);
    }

    // ── D9：未装镜架的光学件导出显式写 mount = none ──────────────────────────

    [Theory]
    [InlineData("lens")]
    [InlineData("laser")]
    [InlineData("screen")]
    public void D9_UnmountedOptic_ExportsMountNone(string type)
    {
        var scene = new Scene();
        var el = ElementLibrary.Create(type, scene);
        el.Params.Set("mount", "sm1");       // 故意留陈旧默认 mount，导出必须以装配状态为准
        scene.Add(el);

        string json = SceneJson.Save(scene);
        using var doc = JsonDocument.Parse(json);
        var exported = doc.RootElement.GetProperty("elements")[0];
        Assert.Equal("none", exported.GetProperty("mount").GetString());

        // 网页版读回：mount=none 时不画任何默认结构件；原生版读回也不生成零件
        var back = SceneJson.LoadAuto(json);
        Assert.Equal("none", back.Elements[0].GetString("mount"));
        Assert.Empty(back.Parts);
    }

    [Fact]
    public void D9_MountedOptic_StillExportsDerivedMount()
    {
        var (scene, _) = BuildMountRig("KM100");
        string json = SceneJson.Save(scene);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("kb1", doc.RootElement.GetProperty("elements")[0].GetProperty("mount").GetString());
    }

    [Fact]
    public void D9_EmptyScene_StillExportsValidJson()
    {
        var scene = new Scene();
        string json = SceneJson.Save(scene);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(0, doc.RootElement.GetProperty("elements").GetArrayLength());
    }

    // ── D10：清理死代码 ─────────────────────────────────────────────────────

    [Fact]
    public void D10_LegacyAssembly_HasNoDeadWriteBackEntry()
    {
        var method = typeof(LegacyAssembly).GetMethod("WriteBackLegacyParams");
        Assert.Null(method);
    }
}
