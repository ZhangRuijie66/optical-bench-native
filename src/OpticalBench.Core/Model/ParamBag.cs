namespace OpticalBench.Core.Model;

/// <summary>
/// 元件的参数包：字符串 key → double / string / bool / int。
/// key 与网站存档 JSON 的顶层字段逐字一致（区分大小写）。
/// 所有 Get* 在未命中或类型不匹配时返回调用方提供的默认值，绝不抛异常。
/// </summary>
public sealed class ParamBag
{
    private readonly Dictionary<string, object> _values = new(StringComparer.Ordinal);

    /// <summary>参数项数。</summary>
    public int Count => _values.Count;

    /// <summary>全部 key（顺序不保证，与原站点对象属性顺序无关）。</summary>
    public IEnumerable<string> Keys => _values.Keys;

    public double GetDouble(string key, double fallback = 0d)
    {
        if (key is null || !_values.TryGetValue(key, out var v)) return fallback;
        return v switch
        {
            double d => d,
            int i => i,
            long l => l,
            float f => f,
            _ => fallback,
        };
    }

    public string GetString(string key, string fallback = "")
    {
        if (key is null || !_values.TryGetValue(key, out var v)) return fallback;
        return v is string s ? s : fallback;
    }

    public bool GetBool(string key, bool fallback = false)
    {
        if (key is null || !_values.TryGetValue(key, out var v)) return fallback;
        return v switch
        {
            bool b => b,
            int i => i != 0,
            double d => d != 0d,
            string s => bool.TryParse(s, out var parsed) ? parsed : fallback,
            _ => fallback,
        };
    }

    public int GetInt(string key, int fallback = 0)
    {
        if (key is null || !_values.TryGetValue(key, out var v)) return fallback;
        return v switch
        {
            int i => i,
            long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
            double d when d >= int.MinValue && d <= int.MaxValue => (int)Math.Round(d),
            string s when int.TryParse(s, out var parsed) => parsed,
            bool b => b ? 1 : 0,
            _ => fallback,
        };
    }

    /// <summary>原始值（若存在）。仅供序列化/调试使用。</summary>
    public bool TryGetValue(string key, out object? value)
    {
        if (key is not null && _values.TryGetValue(key, out var v)) { value = v; return true; }
        value = null;
        return false;
    }

    public bool Contains(string key) => key is not null && _values.ContainsKey(key);

    public ParamBag Set(string key, double value) => SetValue(key, value);
    public ParamBag Set(string key, int value) => SetValue(key, value);
    public ParamBag Set(string key, bool value) => SetValue(key, value);
    public ParamBag Set(string key, string value) => SetValue(key, value);

    /// <summary>
    /// 以 object 写入并归一化到 double / int / bool / string 四种类型之一。
    /// 供读档、库按钮增量参数等通用路径使用。
    /// </summary>
    public ParamBag SetValue(string key, object? value)
    {
        ArgumentNullException.ThrowIfNull(key);
        _values[key] = Normalize(value);
        return this;
    }

    public bool Remove(string key) => key is not null && _values.Remove(key);

    public ParamBag Clone()
    {
        var clone = new ParamBag();
        foreach (var kv in _values) clone._values[kv.Key] = kv.Value;
        return clone;
    }

    /// <summary>返回浅拷贝（值本身是 double/string/bool/int，不可变）。</summary>
    public Dictionary<string, object> ToDictionary() => new(_values, StringComparer.Ordinal);

    private static object Normalize(object? value) => value switch
    {
        null => throw new ArgumentNullException(nameof(value)),
        double => value,
        float f => (double)f,
        int => value,
        long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
        long l => (double)l,
        bool => value,
        string => value,
        _ => value.ToString() ?? string.Empty,
    };
}
