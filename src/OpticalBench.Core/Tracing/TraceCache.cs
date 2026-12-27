using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tracing;

/// <summary>
/// 追迹结果 memo 缓存：按「输入签名」复用上一次 <see cref="RayTracer.Trace"/> 的结果。
/// <para>
/// 签名覆盖 <c>RayTracer.Trace</c> 读到的全部输入——<c>scene.Elements</c> 的顺序与每个元件的字段 / 参数袋，
/// 以及 <see cref="TraceOptions"/> 的全部选项与贴图内容（见 <see cref="SignatureOf"/>）。
/// 命中时返回的 <see cref="TraceResult"/> 与重新追迹逐项相同：缓存只省计算，不改任何数值。
/// </para>
/// <para>
/// 只保留最近一条：界面每帧最多追迹一次，滚动保留多条没有收益，却会拖住大块结果对象。
/// 场景整体替换时调用方应丢弃本对象或调用 <see cref="Clear"/>；内容不变则签名不变，无需清。
/// </para>
/// <para>
/// 已知边界：按「整场景输入」命中，<b>不做子图重追迹</b>——拖动任一元件期间签名每帧都变，必然未命中。
/// 能命中的是那些不改光路的刷新：选中 / 悬停高亮、面板重建、显示开关、撤销回到同一状态等。
/// </para>
/// </summary>
public sealed class TraceCache
{
    private string? _signature;
    private TraceResult? _result;

    /// <summary>累计命中次数（探针与测试可读）。</summary>
    public long Hits { get; private set; }

    /// <summary>累计未命中次数。</summary>
    public long Misses { get; private set; }

    /// <summary>当前是否缓存了结果。</summary>
    public bool HasEntry => _result is not null;

    /// <summary>
    /// 输入签名。必须覆盖 <see cref="RayTracer.Trace"/> 读到的每一项输入：漏一项就会返回陈旧结果（静默错），
    /// 多写一项只是多算一次（安全）。因此这里刻意写「全部字段」而不是「当前用到的字段」。
    /// </summary>
    public static string SignatureOf(Scene scene, TraceOptions? options)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return GeometrySignature.TraceInputs(scene, options ?? new TraceOptions());
    }

    /// <summary>签名一致则命中并返回缓存的结果；否则未命中（<paramref name="result"/> 为 null）。</summary>
    public bool TryGet(string signature, out TraceResult? result)
    {
        ArgumentNullException.ThrowIfNull(signature);
        if (_result is not null && string.Equals(_signature, signature, StringComparison.Ordinal))
        {
            Hits++;
            result = _result;
            return true;
        }
        Misses++;
        result = null;
        return false;
    }

    /// <summary>写入一条结果（覆盖上一条）。</summary>
    public void Store(string signature, TraceResult result)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(result);
        _signature = signature;
        _result = result;
    }

    /// <summary>丢弃缓存的结果（场景整体替换 / 需要强制重算时调用）。</summary>
    public void Clear()
    {
        _signature = null;
        _result = null;
    }

    /// <summary>
    /// 带缓存的追迹：命中直接返回，未命中则追迹并写入缓存。
    /// <paramref name="cache"/> 为 null 时等价于直接调用 <see cref="RayTracer.Trace"/>。
    /// </summary>
    public static TraceResult TraceCached(Scene scene, TraceOptions? options, TraceCache? cache)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (cache is null) return RayTracer.Trace(scene, options);

        string signature = SignatureOf(scene, options);
        if (cache.TryGet(signature, out TraceResult? cached) && cached is not null) return cached;

        var result = RayTracer.Trace(scene, options);
        cache.Store(signature, result);
        return result;
    }
}
