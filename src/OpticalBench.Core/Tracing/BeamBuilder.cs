using System.Numerics;
using System.Text;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Tracing;

/// <summary>
/// 单条已输出光线的包络元数据（内部）：点列与 <see cref="RayPolyline.Points"/> 共用同一数组，
/// 另记录命中历史头、发射族与逐段强度在公共池中的偏移。
/// 强度池中每条光线占 Points.Length 个 double：下标 0..n-2 为「进入该段时的强度」，
/// 最后一项为光线终止时的最终强度（对应最后一个边界）。
/// </summary>
internal struct TracedRayInfo
{
    public Vector3[] Points;
    public int SegmentOffset;
    public SceneColor Color;
    public bool IsEmission;
    public string SourceId;
    public int Family;
    public int HistoryHead;
}

/// <summary>命中历史的一个不可变节点（单链表，0 号为哨兵）。分支标记只用于分组键，不改元件 id 本身。</summary>
internal struct HistoryNode
{
    public const byte BranchNone = 0;
    public const byte BranchReflect = 1;  // 分束/二向色反射支：键里记 !R
    public const byte BranchTransmit = 2; // 分束/二向色透射支：键里记 !T

    public int Previous;
    public string ElementId;
    public byte Branch;
}

/// <summary>
/// 光束包络分组器：把追迹期的逐光线记录按
/// 「sourceId + isEmission + 颜色 + 发射族 + 命中序列（含分束分支标记）+ 点数」分组，
/// 每个边界（折线顶点）取质心/最大半径/平均进入强度得到 <see cref="BeamSection"/>；
/// 另在相邻边界之间对会聚光线求最小二乘交点，插入焦点截面（半径≈0），避免把会聚-发散画成直锥。
/// 全程字典 + 线性遍历，不依赖 LINQ。
/// </summary>
internal static class BeamBuilder
{
    /// <summary>组内光线数少于该值时视为细光束，半径用固定 0.6 mm，不按落点退化。</summary>
    private const int ThinBeamRayCount = 3;
    private const float ThinBeamRadius = 0.6f;
    private const double WeakIntensity = 1e-3;

    public static IReadOnlyList<Beam> Build(List<TracedRayInfo> rays, double[] segPool, List<HistoryNode> history)
    {
        var beams = new List<Beam>();
        if (rays.Count == 0) return beams;

        var indexByKey = new Dictionary<string, int>(rays.Count, StringComparer.Ordinal);
        var groups = new List<BeamGroup>(Math.Min(rays.Count, 64));
        var sb = new StringBuilder(128);
        var chain = new List<int>(32);

        // 第一遍：为每条光线生成唯一键并归组（保持首次出现顺序）。
        for (int i = 0; i < rays.Count; i++)
        {
            TracedRayInfo info = rays[i];
            BuildKey(in info, history, chain, sb);
            string key = sb.ToString();
            if (!indexByKey.TryGetValue(key, out int gi))
            {
                gi = groups.Count;
                indexByKey.Add(key, gi);
                groups.Add(new BeamGroup(key, info.SourceId, info.Color, info.IsEmission, info.Family, info.Points.Length));
            }
            groups[gi].RayIndices.Add(i);
        }

        // 第二遍：每个组在公共边界上求质心 / 最大半径 / 平均进入强度。
        var baseSections = new List<BeamSection>(64);
        for (int g = 0; g < groups.Count; g++)
        {
            BeamGroup group = groups[g];
            int count = group.RayIndices.Count;
            int n = group.PointCount;
            if (n < 2) continue;

            // 过滤：组最终强度（各光线最终强度的平均值）< 1e-3 不输出。
            double finalSum = 0;
            for (int r = 0; r < count; r++)
            {
                TracedRayInfo info = rays[group.RayIndices[r]];
                finalSum += segPool[info.SegmentOffset + n - 1];
            }
            if (finalSum / count < WeakIntensity) continue;

            baseSections.Clear();
            for (int k = 0; k < n; k++)
            {
                double sx = 0, sy = 0, sz = 0;
                for (int r = 0; r < count; r++)
                {
                    Vector3 p = rays[group.RayIndices[r]].Points[k];
                    sx += p.X;
                    sy += p.Y;
                    sz += p.Z;
                }
                double cx = sx / count, cy = sy / count, cz = sz / count;

                float radius = ThinBeamRadius;
                if (count >= ThinBeamRayCount)
                {
                    double maxD2 = 0;
                    for (int r = 0; r < count; r++)
                    {
                        Vector3 p = rays[group.RayIndices[r]].Points[k];
                        double dx = p.X - cx, dy = p.Y - cy, dz = p.Z - cz;
                        double d2 = dx * dx + dy * dy + dz * dz;
                        if (d2 > maxD2) maxD2 = d2;
                    }
                    radius = (float)Math.Sqrt(maxD2);
                }

                double iSum = 0;
                for (int r = 0; r < count; r++)
                    iSum += segPool[rays[group.RayIndices[r]].SegmentOffset + k];
                float intensity = (float)(iSum / count);

                baseSections.Add(new BeamSection(new Vector3((float)cx, (float)cy, (float)cz), radius, intensity));
            }

            // 第三遍（仅 ≥3 条光线的组）：在相邻边界之间求会聚交点，插入焦点截面。
            Vector3[]? focusCenters = null;
            float[]? focusRadii = null;
            bool[]? focusFlags = null;
            if (count >= ThinBeamRayCount)
            {
                focusCenters = new Vector3[n];
                focusRadii = new float[n];
                focusFlags = new bool[n];
                for (int k = 0; k + 1 < n; k++)
                {
                    if (TryComputeFocusSection(rays, group.RayIndices, count, k, out Vector3 fc, out float fr))
                    {
                        float minBoundary = Math.Min(baseSections[k].Radius, baseSections[k + 1].Radius);
                        // 只有焦点处的束宽确实不大于两端边界才值得插入（过滤不收敛/近乎平行的伪解）。
                        if (fr <= minBoundary * (1 + 1e-3) + 1e-4)
                        {
                            focusFlags[k] = true;
                            focusCenters[k] = fc;
                            focusRadii[k] = fr;
                        }
                    }
                }
            }

            var sections = new List<BeamSection>(n + 2);
            for (int k = 0; k < n; k++)
            {
                sections.Add(baseSections[k]);
                if (focusFlags != null && focusFlags[k])
                {
                    // 焦点位于第 k 段内部，使用进入第 k 段时的平均强度。
                    sections.Add(new BeamSection(focusCenters![k], focusRadii![k], baseSections[k].Intensity));
                }
            }

            if (sections.Count < 2) continue;
            beams.Add(new Beam
            {
                Key = group.Key,
                Color = group.Color,
                IsEmission = group.IsEmission,
                Sections = sections,
            });
        }
        return beams;
    }

    private sealed class BeamGroup
    {
        public readonly string Key;
        public readonly string SourceId;
        public readonly SceneColor Color;
        public readonly bool IsEmission;
        public readonly int Family;
        public readonly int PointCount;
        public readonly List<int> RayIndices = new();

        public BeamGroup(string key, string sourceId, SceneColor color, bool isEmission, int family, int pointCount)
        {
            Key = key;
            SourceId = sourceId;
            Color = color;
            IsEmission = isEmission;
            Family = family;
            PointCount = pointCount;
        }
    }

    /// <summary>
    /// 分组键：<c>sourceId[&gt;hitId[!R|!T]]...|ex|em|f族|颜色位|n点数</c>。
    /// 颜色用 float 位模式避免十进制舍入碰撞；命中序列从光源向末端正向拼接。
    /// </summary>
    private static void BuildKey(in TracedRayInfo info, List<HistoryNode> history, List<int> chain, StringBuilder sb)
    {
        chain.Clear();
        for (int h = info.HistoryHead; h != 0; h = history[h].Previous) chain.Add(h);

        sb.Clear();
        sb.Append(info.SourceId);
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            HistoryNode node = history[chain[i]];
            sb.Append('>').Append(node.ElementId);
            if (node.Branch == HistoryNode.BranchReflect) sb.Append("!R");
            else if (node.Branch == HistoryNode.BranchTransmit) sb.Append("!T");
        }
        sb.Append('|').Append(info.IsEmission ? "em" : "ex");
        sb.Append("|f").Append(info.Family);
        sb.Append("|c");
        AppendHex8(sb, BitConverter.SingleToInt32Bits(info.Color.R));
        AppendHex8(sb, BitConverter.SingleToInt32Bits(info.Color.G));
        AppendHex8(sb, BitConverter.SingleToInt32Bits(info.Color.B));
        sb.Append("|n").Append(info.Points.Length);
    }

    /// <summary>不分配字符串地把 32 位颜色位模式写成 8 位小写十六进制。</summary>
    private static void AppendHex8(StringBuilder sb, int bits)
    {
        for (int shift = 28; shift >= 0; shift -= 4)
        {
            int d = (bits >> shift) & 0xF;
            sb.Append((char)(d < 10 ? '0' + d : 'a' + d - 10));
        }
    }

    /// <summary>
    /// 尝试求第 k 段（边界 k → k+1）内所有光线所在直线的公共最小二乘交点 F：
    /// 最小化 Σ dist(F, line_i)²，法方程为 (Σ(I − d_i d_iᵀ))F = Σ(I − d_i d_iᵀ)P_i。
    /// 要求 F 沿每条光线的正向都落在该段内部，否则视为不收敛返回 false。
    /// 成功时在过 F、法向为平均传播方向 m 的焦平面上取各光线交点，输出质心与最大半径。
    /// </summary>
    private static bool TryComputeFocusSection(List<TracedRayInfo> rays, List<int> rayIndices,
        int count, int k, out Vector3 center, out float radius)
    {
        center = default;
        radius = 0;
        double a00 = 0, a01 = 0, a02 = 0, a11 = 0, a12 = 0, a22 = 0;
        double bx = 0, by = 0, bz = 0;
        double mdx = 0, mdy = 0, mdz = 0;

        for (int r = 0; r < count; r++)
        {
            Vector3[] pts = rays[rayIndices[r]].Points;
            Vector3 p = pts[k];
            Vector3 q = pts[k + 1];
            double dx = (double)q.X - p.X, dy = (double)q.Y - p.Y, dz = (double)q.Z - p.Z;
            double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (len <= 1e-9) return false;
            dx /= len; dy /= len; dz /= len;
            mdx += dx; mdy += dy; mdz += dz;

            a00 += 1 - dx * dx; a01 += -dx * dy; a02 += -dx * dz;
            a11 += 1 - dy * dy; a12 += -dy * dz; a22 += 1 - dz * dz;

            double dp = dx * p.X + dy * p.Y + dz * p.Z;
            bx += p.X - dx * dp;
            by += p.Y - dy * dp;
            bz += p.Z - dz * dp;
        }

        double trace = a00 + a11 + a22;
        double scale = trace / 3.0;
        if (scale <= 1e-12) return false;

        double c00 = a11 * a22 - a12 * a12;
        double c01 = a02 * a12 - a01 * a22;
        double c02 = a01 * a12 - a02 * a11;
        double det = a00 * c00 + a01 * c01 + a02 * c02;
        // 平行光/近乎平行时法方程奇异（det 相对量级过小），不存在有限焦点。
        if (Math.Abs(det) <= 1e-10 * scale * scale * scale) return false;

        double c11 = a00 * a22 - a02 * a02;
        double c12 = a01 * a02 - a00 * a12;
        double c22 = a00 * a11 - a01 * a01;
        double fx = (c00 * bx + c01 * by + c02 * bz) / det;
        double fy = (c01 * bx + c11 * by + c12 * bz) / det;
        double fz = (c02 * bx + c12 * by + c22 * bz) / det;

        double ml = Math.Sqrt(mdx * mdx + mdy * mdy + mdz * mdz);
        if (ml <= 1e-9) return false;
        mdx /= ml; mdy /= ml; mdz /= ml;

        // 交点须沿平均传播方向落在 [k, k+1] 段内（用垂直于平均方向的平面截每条光线），
        // 同时算出各光线在该焦平面上的交点。
        Span<double> xs = count <= 512 ? stackalloc double[count * 3] : new double[count * 3];
        double sx = 0, sy = 0, sz = 0;
        for (int r = 0; r < count; r++)
        {
            Vector3[] pts = rays[rayIndices[r]].Points;
            Vector3 p = pts[k];
            Vector3 q = pts[k + 1];
            double dx = (double)q.X - p.X, dy = (double)q.Y - p.Y, dz = (double)q.Z - p.Z;
            double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (len <= 1e-9) return false;
            dx /= len; dy /= len; dz /= len;
            double denom = dx * mdx + dy * mdy + dz * mdz;
            if (Math.Abs(denom) <= 1e-6) return false;
            double s = ((fx - p.X) * mdx + (fy - p.Y) * mdy + (fz - p.Z) * mdz) / denom;
            if (s <= 1e-6 || s >= len - 1e-6) return false;
            double x = p.X + dx * s, y = p.Y + dy * s, z = p.Z + dz * s;
            xs[r * 3] = x; xs[r * 3 + 1] = y; xs[r * 3 + 2] = z;
            sx += x; sy += y; sz += z;
        }

        double cx = sx / count, cy = sy / count, cz = sz / count;
        double maxD2 = 0;
        for (int r = 0; r < count; r++)
        {
            double dx = xs[r * 3] - cx, dy = xs[r * 3 + 1] - cy, dz = xs[r * 3 + 2] - cz;
            double d2 = dx * dx + dy * dy + dz * dz;
            if (d2 > maxD2) maxD2 = d2;
        }
        center = new Vector3((float)cx, (float)cy, (float)cz);
        radius = (float)Math.Sqrt(maxD2);
        return float.IsFinite(radius) && radius >= 0;
    }
}
