using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 旧模型 → 零件装配体的转换。
/// <para>
/// 旧模型里「一个元件自带一整套结构件参数」（mount / post / holder / stage / tube / postSlide +
/// 压块三件套），这里按这些参数为每个元件生成一条完整的零件链：
/// 底座 → 接杆支架 → 接杆 → 镜架（→ 光学件），桌面默认组合再补上压块与螺丝。
/// 生成的零件位置与旧模型的几何完全一致（轴线取 <see cref="ForkClamp.AxisCenter"/>，
/// 插入深度取 <see cref="HeightAssembly.ComputeStack"/>），所以转换前后画面与追迹结果不变。
/// </para>
/// <para>
/// <c>mount == "none"</c> 的元件不生成任何零件——它们会变成「单独摆在桌面上、还没装上镜架」的光学件，
/// 按新规则不参与追迹。
/// </para>
/// </summary>
public static class LegacyAssembly
{
    /// <summary>把旧模型场景转换成零件装配体。场景里已经有零件时什么都不做并返回 false。</summary>
    public static bool Convert(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (scene.Parts.Count > 0) return false;

        foreach (var el in scene.Elements)
        {
            var stack = HeightAssembly.ComputeStack(el);
            if (stack is null) continue;   // mount == "none"：没有结构件

            var axis = ForkClamp.AxisCenter(el, 1);
            var origin = new Vector3(axis.X, axis.Y, 0f);
            var stage = el.GetString("stage", "none");

            Part? root = null;
            if (stage == "xy2" || stage == "er1")
            {
                root = NewPart(scene, stage == "xy2" ? "DT12XY" : "RP005", origin);
            }
            else
            {
                root = NewPart(scene, "BE1", origin);
            }

            var holder = NewPart(scene, StripSlashM(stack.HolderKey), origin);
            if (root is not null) holder.ParentId = root.Id;

            var post = NewPart(scene, stack.PostKey, origin);
            post.ParentId = holder.Id;
            post.Params.Set("slide", stack.Slide);

            var mount = NewPart(scene, MountKeyFor(el), origin);
            mount.ParentId = post.Id;
            mount.Params.Set("yaw", el.Yaw);

            el.MountPartId = mount.Id;

            if (stage != "xy2" && stage != "er1")
            {
                var clamp = NewPart(scene, "CF125C", origin);
                clamp.ParentId = root is null ? holder.Id : root.Id;
                clamp.Params.Set("angle", el.GetDouble("forkAngle", ForkClamp.DefaultForkAngle));

                var screw = NewPart(scene, "CF125C-SCREW", origin);
                screw.ParentId = clamp.Id;
                screw.Params.Set("screwR", el.GetDouble("screwR", ForkClamp.DefaultScrewR));
                screw.Params.Set("fixed", el.GetBool("forkFixed", true));
                // 旧存档的压块角度按网站那套孔阵算的；换算到当前台面格点，保证已拧紧的螺丝正对孔。
                if (screw.GetBool("fixed", false)) ClampRig.Realign(clamp, screw, origin);
            }
        }
        return true;
    }

    /// <summary>按旧参数（安装方式 + 元件类型 + 口径）挑出等价的镜架型号。</summary>
    public static string MountKeyFor(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        var mount = PartCatalog.MountOf(el);
        double d = PartCatalog.OpticDiameter(el);

        switch (mount)
        {
            case "sm1":
                return PartCatalog.TubeFor(el)?.Key ?? (d > 27 ? "LMR2" : "LMR1");

            case "cage30":
            {
                bool isCube = (el.Type == ElementType.BeamSplitter || el.Type == ElementType.Dichroic)
                              && string.Equals(el.GetString("shape", "plate"), "cube", StringComparison.Ordinal);
                if (isCube || el.Type == ElementType.Prism) return "C4W";
                if (el.Type == ElementType.Mirror) return "KCB1";
                return PartCatalog.CageFor(el).Key;
            }

            case "kb1":
                return d > 27 ? "KM200" : "KM100";

            default:
                if (el.Type == ElementType.Prism) return "PLATFORM";
                if (el.Type is ElementType.Screen or ElementType.Fluorophore
                    or ElementType.Dump or ElementType.Grating) return "PLATE";
                if (Scene.IsSource(el.Type)) return "HOUSING";
                return d > 27 ? "LMR2" : "LMR1";
        }
    }

    /// <summary>
    /// 只读计算某个光学件对应的旧模型元件参数（不写入活场景）。键按固定顺序给出，
    /// 与 <see cref="WriteBackLegacyParams"/> 的回写顺序完全一致；没有可回写的零件时返回空列表。
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, object>> LegacyParamsFor(Scene scene, OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(el);
        if (scene.Parts.Count == 0) return [];

        var list = new List<KeyValuePair<string, object>>();
        var mount = el.MountPartId is null ? null : scene.FindPart(el.MountPartId);
        if (mount is null) return list;

        void Add(string key, object value) => list.Add(new KeyValuePair<string, object>(key, value));

        Add("mount", LegacyMountString(mount.ModelKey));
        if (MountSpecs.TryGet(mount.ModelKey, out var spec) && spec.Style == "tube")
            Add("tube", mount.ModelKey);

        var post = mount.ParentId is null ? null : scene.FindPart(mount.ParentId);
        if (post is not null)
        {
            Add("post", post.ModelKey + "/M");
            Add("postSlide", post.GetDouble("slide", 0d));
        }

        var holder = post?.ParentId is null ? null : scene.FindPart(post.ParentId);
        if (holder is not null) Add("holder", holder.ModelKey + "/M");

        var root = holder?.ParentId is null ? null : scene.FindPart(holder.ParentId);
        string stage = root?.ModelKey switch
        {
            "DT12XY" => "xy2",
            "RP005" => "er1",
            _ => "none",
        };
        Add("stage", stage);

        string clampParent = root?.Id ?? holder?.Id ?? string.Empty;
        var clamp = scene.Parts.FirstOrDefault(p =>
            p.Kind == PartKind.Clamp &&
            string.Equals(p.ParentId, clampParent, StringComparison.Ordinal));
        if (clamp is not null)
        {
            Add("forkAngle", clamp.GetDouble("angle", ForkClamp.DefaultForkAngle));
            var screw = scene.Parts.FirstOrDefault(p =>
                p.Kind == PartKind.Screw &&
                string.Equals(p.ParentId, clamp.Id, StringComparison.Ordinal));
            if (screw is not null)
            {
                Add("screwR", screw.GetDouble("screwR", ForkClamp.DefaultScrewR));
                Add("forkFixed", screw.GetBool("fixed", false));
            }
        }
        return list;
    }

    /// <summary>
    /// 把零件装配体回写成旧模型的元件参数（存档兼容用）：网站版读档时仍然能画出整套结构件。
    /// 没有零件的场景不动。
    /// </summary>
    public static void WriteBackLegacyParams(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        foreach (var el in scene.Elements)
            foreach (var kv in LegacyParamsFor(scene, el))
                el.Params.SetValue(kv.Key, kv.Value);
    }

    /// <summary>镜架型号 → 旧模型的安装方式字符串。</summary>
    public static string LegacyMountString(string mountModelKey) => mountModelKey switch
    {
        "KM100" or "KM200" => "kb1",
        "CP33" or "LCP34" or "C4W" or "KCB1" => "cage30",
        "HOUSING" => "housing",
        _ => MountSpecs.TryGet(mountModelKey, out var spec) && spec.Style == "tube" ? "sm1" : "post",
    };

    private static Part NewPart(Scene scene, string modelKey, Vector3 origin)
    {
        var part = PartLibrary.Create(modelKey, scene);
        part.Pos = origin;
        scene.AddPart(part);
        return part;
    }

    private static string StripSlashM(string key) =>
        key.EndsWith("/M", StringComparison.Ordinal) ? key[..^2] : key;
}
