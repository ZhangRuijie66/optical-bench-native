using System.Numerics;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Tracing;

/// <summary>
/// 几何光线追迹引擎：逐条移植自网站 js/optics.js
/// （traceScene / tracePath / emitRays / hitElement / filterT / dichroicR / gratingT）。
/// 追迹采用队列 + 分束：每条光线带强度 I、线性偏振态 pol（平行输运近似）与 kind（激发 src / 发射 em）。
/// 所有物理口径、阈值、遍历顺序均与原件一致。
/// </summary>
public static class RayTracer
{
    private const double WeakIntensity = 1e-3;   // 弱光截断：I < 1e-3 记入 blocked 并结束该光线
    private const double EmitPreviewLength = 2000; // EmitRays 输出的示意折线长度（mm）

    private static readonly SceneColor DefaultSourceColor = SceneColor.FromHex("#ff3b30");
    // 白光拆成 450/546/656 三波长时的固定色（不是 wlToColor 的计算值）
    private static readonly SceneColor WhiteBlue = SceneColor.FromHex("#3b82f6");
    private static readonly SceneColor WhiteGreen = SceneColor.FromHex("#22c55e");
    private static readonly SceneColor WhiteRed = SceneColor.FromHex("#ef4444");

    // ======================================================================
    //  公共 API
    // ======================================================================

    /// <summary>
    /// 追迹整个场景。只处理 Visible 元件（与网站 computeTrace 的 sources/optics 过滤一致），
    /// 光源按元素顺序先发射，其余元件按元素顺序作为 optics。
    /// </summary>
    public static TraceResult Trace(Scene scene, TraceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var opt = options ?? new TraceOptions();
        return new TraceContext(scene, opt).Run();
    }

    /// <summary>
    /// 发射光源的光线（对应 optics.js emitRays）。返回两点折线：
    /// Points[0] 为出射点（世界坐标），Points[1] = 出射点 + 方向 × 2000 mm，方向 = normalize(Points[1] - Points[0])；
    /// Intensity = 1，IsEmission = false。白光已按 450/546/656 展开。
    /// </summary>
    public static IReadOnlyList<RayPolyline> EmitRays(OpticalElement source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var raw = new List<EmittedRay>(16);
        EmitCore(source, raw);
        var result = new RayPolyline[raw.Count];
        for (int i = 0; i < raw.Count; i++)
        {
            EmittedRay r = raw[i];
            result[i] = new RayPolyline(
                new[] { r.O.ToVector3(), (r.O + r.D * EmitPreviewLength).ToVector3() },
                r.Color,
                1f,
                false);
        }
        return result;
    }

    /// <summary>滤光片透射率（optics.js filterT）：nd / lp / sp / bp，其余类型透射 1。</summary>
    public static double FilterT(OpticalElement el, double wavelengthNm)
    {
        ArgumentNullException.ThrowIfNull(el);
        FilterKind kind = el.GetString("ftype", string.Empty) switch
        {
            "nd" => FilterKind.Nd,
            "lp" => FilterKind.Lp,
            "sp" => FilterKind.Sp,
            "bp" => FilterKind.Bp,
            _ => FilterKind.None,
        };
        return OpticalResponse.Filter(
            kind,
            el.GetDouble("OD", 1),
            el.GetDouble("cutoff", 550),
            el.GetDouble("bandwidth", 20),
            wavelengthNm);
    }

    /// <summary>二向色镜反射率（optics.js dichroicR）：短波高反、长波高透，截止区 tanh 平滑过渡。</summary>
    public static double DichroicR(OpticalElement el, double wavelengthNm)
    {
        ArgumentNullException.ThrowIfNull(el);
        return OpticalResponse.Dichroic(
            el.GetDouble("cutoff", 505),
            el.GetDouble("transition", 10),
            el.GetDouble("Rshort", 0.98),
            el.GetDouble("Rlong", 0.04),
            wavelengthNm);
    }

    /// <summary>
    /// 结构光栅（振幅型）透射率（optics.js gratingT）：
    /// stripes：T(u) = (1−m) + m·½(1+cos(2πu/Λ + φ))；
    /// hex：T(u,v) = (1−m) + (m/6)·Σ_j cos(2π k_j·(u,v)/Λ + φ)，三束 120° 干涉的六角晶格（结果钳制到 [0,1]）。
    /// </summary>
    public static double GratingT(OpticalElement el, double u, double v)
    {
        ArgumentNullException.ThrowIfNull(el);
        return OpticalResponse.Grating(
            el.GetDouble("period", 3),
            el.GetDouble("depth", 1),
            VecMath.Rad(el.GetDouble("phase", 0)),
            el.GetString("pattern", string.Empty) == "hex",
            u,
            v);
    }

    // ======================================================================
    //  发射（emitRays）
    // ======================================================================

    internal struct EmittedRay
    {
        public Vec3d O;
        public Vec3d D;
        public SceneColor Color;
        public double Wl;
        public Vec3d Pol;
        public bool HasPol;
        /// <summary>发射族：0=网格/锥束，1=水平扇面，2=竖直扇面（用于光束分组，避免把 cross 两族合成实心锥）。</summary>
        public int Family;
    }

    private static EmittedRay CopyWithWavelength(EmittedRay r, double wl, SceneColor color) => new()
    {
        O = r.O,
        D = r.D,
        Color = color,
        Wl = wl,
        Pol = r.Pol,
        HasPol = r.HasPol,
        Family = r.Family,
    };

    private static void PushRay(List<EmittedRay> rays, Vec3d origin, Vec3d d, SceneColor color, double wl,
        bool linear, Vec3d polBase, int family = 0)
    {
        Vec3d dn = Vec3d.Normalize(d);
        Vec3d pol = default;
        bool hasPol = false;
        if (linear) hasPol = VecMath.TransportPol(polBase, dn, out pol);
        rays.Add(new EmittedRay { O = origin, D = dn, Color = color, Wl = wl, Pol = pol, HasPol = hasPol, Family = family });
    }

    /// <summary>
    /// emitRays 的内核。布局与 optics.js:447-554 一一对应：
    /// point（horizontal/vertical/cone/cross）、diverging、collimated、laser；光束截面角点压回圆域；
    /// numRays 钳制 [2,400]；白光最后拆成 450/546/656 三波长。
    /// </summary>
    internal static void EmitCore(OpticalElement src, List<EmittedRay> rays)
    {
        Basis3 b = Basis3.From(ElementBasis.Of(src));
        Vec3d dir = Vec3d.Normalize(b.W);
        Vec3d o = b.Pos;
        double rawNum = src.GetDouble("numRays", double.NaN);
        double N = Math.Max(2, Math.Min(400, double.IsNaN(rawNum) ? 15 : rawNum));
        string colorStr = src.GetString("color", string.Empty);
        SceneColor color = colorStr.Length == 0 ? DefaultSourceColor : SceneColor.FromHex(colorStr);
        double wl = src.GetDouble("wavelength", 589); // nm，用于色散
        bool white = src.GetBool("white", false);

        bool linear = src.GetString("pol", "unpol") == "linear";
        Vec3d polBase = default;
        if (linear)
        {
            double polA = VecMath.Rad(src.GetDouble("polAngle", 0));
            polBase = Vec3d.Normalize(b.U * Math.Cos(polA) + b.V * Math.Sin(polA));
        }

        switch (src.Type)
        {
            case ElementType.Point:
            {
                // JS: if (src.numRays > 0 && !src.fan) src.fan = 30;  const fan = rad(src.fan ?? 30);
                double rawFan = src.GetDouble("fan", double.NaN);
                bool hasFan = !double.IsNaN(rawFan);
                bool fanTruthy = hasFan && rawFan != 0;
                if (rawNum > 0 && !fanTruthy) rawFan = 30;
                double fanDeg = hasFan ? rawFan : 30;
                double fan = VecMath.Rad(fanDeg);
                string mode = src.GetString("fanMode", "cross"); // horizontal/vertical/cone/cross

                if (mode == "horizontal" || mode == "cross")
                {
                    for (double i = 0; i < N; i++)
                    {
                        double a = -fan / 2 + (fan * i) / (N - 1);
                        PushRay(rays, o, VecMath.RotateAround(dir, b.V, a), color, wl, linear, polBase, family: 1);
                    }
                }
                if (mode == "vertical" || mode == "cross")
                {
                    for (double i = 0; i < N; i++)
                    {
                        double a = -fan / 2 + (fan * i) / (N - 1);
                        PushRay(rays, o, VecMath.RotateAround(dir, b.U, a), color, wl, linear, polBase, family: 2);
                    }
                }
                if (mode == "cone")
                {
                    double half = fan / 2;
                    for (double i = 0; i < N; i++)
                    {
                        double az = (2 * Math.PI * i) / N;
                        PushRay(rays, o,
                            VecMath.RotateAround(VecMath.RotateAround(dir, b.U, half), b.W, az),
                            color, wl, linear, polBase);
                    }
                }
                break;
            }

            case ElementType.Diverging:
            {
                double R = src.GetDouble("beamDiameter", 20) / 2;
                double theta = VecMath.Rad(src.GetDouble("divergence", 5));
                int grid = Math.Max(1, (int)Math.Floor(Math.Sqrt(N)));
                double tan = Math.Tan(theta);
                for (int i = 0; i < grid; i++)
                {
                    for (int j = 0; j < grid; j++)
                    {
                        double fx = grid == 1 ? 0 : -1 + (2.0 * i) / (grid - 1);
                        double fy = grid == 1 ? 0 : -1 + (2.0 * j) / (grid - 1);
                        double m = Math.Sqrt(fx * fx + fy * fy);
                        if (m > 1.001) { fx /= m; fy /= m; } // 角点压回圆域边缘
                        Vec3d off = b.U * (fx * R) + b.V * (fy * R);
                        Vec3d d = Vec3d.Normalize(dir + (b.U * (fx * tan) + b.V * (fy * tan)));
                        PushRay(rays, o + off, d, color, wl, linear, polBase);
                    }
                }
                break;
            }

            case ElementType.Collimated:
            case ElementType.Laser:
            {
                double R = src.GetDouble("beamDiameter", src.Type == ElementType.Laser ? 2 : 30) / 2;
                int grid = src.Type == ElementType.Laser
                    ? Math.Max(1, Math.Min(25, (int)Math.Floor(Math.Sqrt(N))))
                    : Math.Max(1, (int)Math.Floor(Math.Sqrt(N)));
                double tilt = VecMath.Rad(src.GetDouble("divergence", 0));
                double tan = Math.Tan(tilt);
                for (int i = 0; i < grid; i++)
                {
                    for (int j = 0; j < grid; j++)
                    {
                        double fx = grid == 1 ? 0 : -1 + (2.0 * i) / (grid - 1);
                        double fy = grid == 1 ? 0 : -1 + (2.0 * j) / (grid - 1);
                        double m = Math.Sqrt(fx * fx + fy * fy);
                        if (m > 1.001) { fx /= m; fy /= m; } // 角点压回圆域边缘（激光/平行光束截面都应是圆形）
                        Vec3d off = b.U * (fx * R) + b.V * (fy * R);
                        Vec3d d = Vec3d.Normalize(dir + (b.U * (fx * tan) + b.V * (fy * tan)));
                        PushRay(rays, o + off, d, color, wl, linear, polBase);
                    }
                }
                break;
            }

            default:
                PushRay(rays, o, dir, color, wl, linear, polBase);
                break;
        }

        if (white)
        {
            // 白光：每条主光线拆成 RGB 三段波长做色散（固定色）
            var expanded = new EmittedRay[rays.Count * 3];
            int k = 0;
            for (int i = 0; i < rays.Count; i++)
            {
                EmittedRay r = rays[i];
                expanded[k++] = CopyWithWavelength(r, 450, WhiteBlue);
                expanded[k++] = CopyWithWavelength(r, 546, WhiteGreen);
                expanded[k++] = CopyWithWavelength(r, 656, WhiteRed);
            }
            rays.Clear();
            rays.AddRange(expanded);
        }
    }

    // ======================================================================
    //  追迹上下文（一次 Trace 一个实例；非线程共享，无静态可变状态）
    // ======================================================================

    private struct RayTask
    {
        public Vec3d O;
        public Vec3d D;
        public SceneColor Color;
        public double Wl;
        public double I;
        public Vec3d Pol;
        public bool HasPol;
        public bool Polarized;
        public int InsideIndex; // 当前身处其中的棱镜在 _optics 里的下标；-1 表示不在棱镜内
        public int Depth;
        public int Budget;
        public bool IsEmission;
        /// <summary>发出该光线的元件 id（荧光发射为其 fluorophore.Id）。</summary>
        public string SourceId;
        /// <summary>发射族：0=网格/锥束，1=水平扇面，2=竖直扇面。</summary>
        public int Family;
        /// <summary>命中历史链表头（0 = 空）；节点存放在 TraceContext 的 List&lt;HistoryNode&gt; 中。</summary>
        public int History;
    }

    private sealed class TraceContext
    {
        private readonly TraceOptions _opt;
        private readonly int _maxSeg;
        private readonly double _maxLen;
        private readonly int _maxSplit;
        private readonly List<OpticalElement> _elements;
        private readonly PreparedElement[] _optics;
        private readonly List<RayPolyline> _rays;
        private readonly List<double> _intensities;
        private readonly List<BlockedPoint> _blocked = new();
        private readonly Dictionary<string, List<ScreenHit>> _screenHits = new(StringComparer.Ordinal);
        private readonly List<PreparedElement> _hitOrder = new();
        private readonly Queue<RayTask> _queue;
        private Vec3d[] _points;
        private double[] _segIntensities; // 与 _points 同步扩容：各顶点「射出时的强度」（最终点由 Finalize 写入最终强度）
        private readonly Vec3d[] _dirs = new Vec3d[128]; // 荧光发射方向暂存（cross 最多 2×40=80）
        private readonly int[] _dirFamilies = new int[128]; // 与 _dirs 对应的发射族
        private readonly List<EmittedRay> _emitBuf = new();
        private readonly List<TracedRayInfo> _rayInfos = new(256); // 光束分组的逐光线元数据（与 _rays 同序）
        private readonly List<HistoryNode> _history = new(1024);    // 命中历史节点池；0 号为哨兵
        private double[] _segPool = new double[4096];               // 逐光线逐段强度池（避免每条光线单独分配数组）
        private int _segPoolCount;

        public TraceContext(Scene scene, TraceOptions opt)
        {
            _opt = opt;
            _maxSeg = opt.MaxSegments;
            _maxLen = opt.MaxLength;
            _maxSplit = opt.MaxSplits;
            _elements = scene.Elements;

            var optics = new List<PreparedElement>();
            for (int i = 0; i < _elements.Count; i++)
            {
                OpticalElement e = _elements[i];
                if (!e.Visible) continue;
                if (!Scene.IsSource(e.Type)) optics.Add(PreparedElement.Prepare(e, _opt));
            }
            _optics = optics.ToArray();
            _rays = new List<RayPolyline>(256);
            _intensities = new List<double>(256);
            _queue = new Queue<RayTask>(512);
            _points = new Vec3d[Math.Max(4, Math.Min(Math.Max(_maxSeg, 0) + 2, 4096))];
            _segIntensities = new double[_points.Length];
            _history.Add(default); // 0 号哨兵：Previous=0 表示空历史
        }

        public TraceResult Run()
        {
            // 1) 所有可见光源依次发射，初始强度 1
            for (int i = 0; i < _elements.Count; i++)
            {
                OpticalElement src = _elements[i];
                if (!src.Visible || !Scene.IsSource(src.Type)) continue;
                _emitBuf.Clear();
                EmitCore(src, _emitBuf);
                for (int k = 0; k < _emitBuf.Count; k++)
                {
                    EmittedRay r = _emitBuf[k];
                    _queue.Enqueue(new RayTask
                    {
                        O = r.O,
                        D = r.D,
                        Color = r.Color,
                        Wl = r.Wl,
                        I = 1,
                        Pol = r.Pol,
                        HasPol = r.HasPol,
                        Polarized = r.HasPol, // JS: polarized: !!r.pol
                        InsideIndex = -1,
                        Depth = 0,
                        Budget = _maxSeg,
                        IsEmission = false, // kind: 'src'
                        SourceId = src.Id,
                        Family = r.Family,
                        History = 0,
                    });
                }
            }

            // 2) 队列主循环：先进先出（分束/发射的子光线排在已入队光线之后），最多出队 _opt.MaxPaths 条路径。
            //    退出时若队列非空，说明撞上了上限：Truncated = true，DroppedPaths = 尚未追迹的队列条数。
            int maxPaths = Math.Max(0, _opt.MaxPaths);
            int processed = 0;
            while (_queue.Count > 0 && processed < maxPaths)
            {
                RayTask task = _queue.Dequeue();
                TracePath(task);
                processed++;
            }
            bool truncated = _queue.Count > 0;
            int droppedPaths = _queue.Count;
            _queue.Clear();

            // 3) 汇总输出
            var screenOut = new Dictionary<string, IReadOnlyList<ScreenHit>>(_screenHits.Count, StringComparer.Ordinal);
            foreach (var kv in _screenHits) screenOut[kv.Key] = kv.Value;

            var elemOut = new Dictionary<string, HitSides>(_hitOrder.Count, StringComparer.Ordinal);
            foreach (PreparedElement pe in _hitOrder)
            {
                if (elemOut.TryGetValue(pe.Id, out HitSides existing))
                    elemOut[pe.Id] = new HitSides(existing.Plus + pe.Plus, existing.Minus + pe.Minus);
                else
                    elemOut[pe.Id] = new HitSides(pe.Plus, pe.Minus);
            }

            // 光束包络：与 RayIntensities 同源的逐光线元数据，一次遍历分组
            IReadOnlyList<Beam> beams = BeamBuilder.Build(_rayInfos, _segPool, _history);

            return new TraceResult
            {
                Rays = _rays,
                ScreenHits = screenOut,
                Blocked = _blocked,
                ElemHits = elemOut,
                RayIntensities = _intensities,
                Beams = beams,
                Truncated = truncated,
                DroppedPaths = droppedPaths,
            };
        }

        private void EnsurePointCapacity(int need)
        {
            if (_points.Length >= need) return;
            int size = _points.Length;
            while (size < need) size *= 2;
            _points = new Vec3d[size];
            _segIntensities = new double[size];
        }

        /// <summary>追加一个历史节点，返回新的链表头。branch 仅分束/二向色使用（反射/透射），其余为 BranchNone。</summary>
        private int AppendHistory(int prev, string elementId, byte branch)
        {
            _history.Add(new HistoryNode { Previous = prev, ElementId = elementId, Branch = branch });
            return _history.Count - 1;
        }

        private void Finalize(int nPoints, SceneColor color, double intensity, bool isEmission,
            string sourceId, int family, int history)
        {
            if (nPoints < 2) return;
            var pts = new Vector3[nPoints];
            for (int i = 0; i < nPoints; i++) pts[i] = _points[i].ToVector3();
            _rays.Add(new RayPolyline(pts, color, (float)intensity, isEmission));
            _intensities.Add(intensity);

            // 逐段强度写入公共池：0..n-2 为进入该段时的强度，最后一个边界写最终强度。
            int segOffset = _segPoolCount;
            int segNeed = segOffset + nPoints;
            if (segNeed > _segPool.Length)
            {
                int size = _segPool.Length;
                while (size < segNeed) size *= 2;
                Array.Resize(ref _segPool, size);
            }
            for (int i = 0; i < nPoints - 1; i++) _segPool[segOffset + i] = _segIntensities[i];
            _segPool[segOffset + nPoints - 1] = intensity;
            _segPoolCount = segNeed;
            _rayInfos.Add(new TracedRayInfo
            {
                Points = pts,
                SegmentOffset = segOffset,
                Color = color,
                IsEmission = isEmission,
                SourceId = sourceId,
                Family = family,
                HistoryHead = history,
            });
        }

        /// <summary>
        /// 单条光线的追迹（optics.js tracePath）。o/d/I/pol/polarized/inside 为沿路径可变状态；
        /// points 写到复用的 _points 缓冲，Finalize 时才生成 Vector3[] 输出。
        /// </summary>
        private void TracePath(in RayTask task)
        {
            Vec3d o = task.O;
            Vec3d d = task.D;
            double I = task.I;
            Vec3d pol = task.Pol;
            bool hasPol = task.HasPol;
            bool polarized = task.Polarized;
            int inside = task.InsideIndex;
            int budget = task.Budget;
            string sourceId = task.SourceId ?? string.Empty;
            int family = task.Family;
            int hist = task.History;

            int nPoints = 0;
            EnsurePointCapacity(budget + 2);
            _points[nPoints++] = o;
            double travelled = 0;

            for (int seg = 0; seg < budget; seg++)
            {
                // —— 找最近的命中元件 ——
                int bestIndex = -1;
                Hit best = default;
                for (int i = 0; i < _optics.Length; i++)
                {
                    if (ElementIntersections.HitElement(_optics[i], i, o, d, inside, out Hit hit))
                    {
                        if (bestIndex < 0 || hit.T < best.T)
                        {
                            best = hit;
                            bestIndex = i;
                        }
                    }
                }

                if (bestIndex < 0)
                {
                    // 没有命中：沿当前方向延伸到 2000 mm 或剩余光程
                    double step = travelled > _maxLen ? 10 : Math.Min(2000, _maxLen - travelled);
                    _segIntensities[nPoints - 1] = I; // 从当前点射向延长线终点这一段的强度
                    _points[nPoints++] = o + d * step;
                    break;
                }

                PreparedElement el = _optics[bestIndex];
                _segIntensities[nPoints - 1] = I; // 进入「上一点 → 本命中点」这一段的强度
                o = best.Point;
                _points[nPoints++] = o;
                travelled += best.T;
                if (travelled > _maxLen) break;

                if (_opt.CollectElementHits)
                {
                    // 记录元件被哪一侧击中：plus = 从 -w 侧入射(d·w ≥ 0)，minus = 从 +w 侧入射
                    if (Vec3d.Dot(d, el.B.W) >= 0) el.Plus++;
                    else el.Minus++;
                    if (!el.HitRecorded)
                    {
                        el.HitRecorded = true;
                        _hitOrder.Add(el);
                    }
                }

                // 命中历史：分束/二向色需要把反射支与透射支记成两条不同的键路径；
                // 其余元件直接追加（棱镜入射/出射各记一次，保持沿程顺序）。分支标记只进 Key，不改元件 id。
                int reflHistory = 0;
                if (el.Type == ElementType.BeamSplitter || el.Type == ElementType.Dichroic)
                {
                    int prevHistory = hist;
                    hist = AppendHistory(prevHistory, el.Id, HistoryNode.BranchTransmit);
                    reflHistory = AppendHistory(prevHistory, el.Id, HistoryNode.BranchReflect);
                }
                else
                {
                    hist = AppendHistory(hist, el.Id, HistoryNode.BranchNone);
                }

                switch (el.Type)
                {
                    case ElementType.Lens:
                    {
                        // 薄透镜：斜率-位移模型；逆向穿过（d·w < 0）时光焦度符号翻转
                        Basis3 b = el.B;
                        double dw = Vec3d.Dot(d, b.W);
                        double du = Vec3d.Dot(d, b.U), dv = Vec3d.Dot(d, b.V);
                        Vec3d rel = o - b.Pos;
                        double q0 = Vec3d.Dot(rel, b.U);
                        double q1 = Vec3d.Dot(rel, b.V);
                        if (Math.Abs(dw) >= 1e-9)
                        {
                            double s = dw >= 0 ? 1 : -1;
                            double su = du / dw, sv = dv / dw;
                            double f = el.F;
                            if (Math.Abs(f) > 1e-6)
                            {
                                su -= s * q0 / f;
                                sv -= s * q1 / f;
                            }
                            double fc = el.Cyl;
                            if (Math.Abs(fc) > 1e-6)
                            {
                                double ax0 = el.CylCos, ax1 = el.CylSin;
                                double qAx = q0 * ax0 + q1 * ax1;
                                double dSlope = -s * qAx / fc;
                                su += dSlope * ax0;
                                sv += dSlope * ax1;
                            }
                            d = Vec3d.Normalize(b.U * (su * dw) + b.V * (sv * dw) + b.W * dw);
                        }
                        break;
                    }

                    case ElementType.Mirror:
                    {
                        Basis3 b = el.B;
                        d = VecMath.ReflectDir(d, b.W);
                        o = o + d * 0.01;
                        break;
                    }

                    case ElementType.BeamSplitter:
                    case ElementType.Dichroic:
                    {
                        Basis3 bb = el.Bs;
                        Vec3d n = bb.W;
                        double R = el.Type == ElementType.Dichroic
                            ? OpticalResponse.Dichroic(el.DcCutoff, el.DcTransition, el.DcRShort, el.DcRLong, task.Wl)
                            : el.Reflectivity;
                        Vec3d refl = VecMath.ReflectDir(d, n);
                        if (task.Depth < _maxSplit)
                        {
                            // 反射光入队（带 R 的强度份额）；透射光继续沿原方向并按 1-R 衰减
                            Vec3d childPol = default;
                            bool childHasPol = false;
                            if (hasPol) childHasPol = VecMath.TransportPol(pol, refl, out childPol);
                            _queue.Enqueue(new RayTask
                            {
                                O = o + refl * 0.01,
                                D = refl,
                                Color = task.Color,
                                Wl = task.Wl,
                                I = I * R,
                                Pol = childPol,
                                HasPol = childHasPol,
                                Polarized = polarized,
                                InsideIndex = -1,
                                Depth = task.Depth + 1,
                                Budget = task.Budget - seg,
                                IsEmission = task.IsEmission,
                                SourceId = sourceId,
                                Family = family,
                                History = reflHistory, // 反射支：命中序列含该分束镜并带 !R 标记
                            });
                        }
                        I *= 1 - R;
                        break;
                    }

                    case ElementType.Prism:
                    {
                        double nIor = VecMath.IndexIor(task.Wl, el.PrismN, el.PrismDispersion);
                        if (inside != bestIndex)
                        {
                            // 外部入射：n1/n2 = 1/n
                            if (VecMath.RefractDir(d, best.Normal, 1.0 / nIor, out Vec3d t2))
                            {
                                d = t2;
                                inside = bestIndex;
                            }
                            else
                            {
                                d = VecMath.ReflectDir(d, best.Normal); // 全反射回退反射
                            }
                        }
                        else
                        {
                            // 内部出射：n1/n2 = n/1
                            if (VecMath.RefractDir(d, best.Normal, nIor, out Vec3d t2))
                            {
                                d = t2;
                                inside = -1;
                            }
                            else
                            {
                                d = VecMath.ReflectDir(d, best.Normal);
                                o = o + d * 0.01;
                            }
                        }
                        break;
                    }

                    case ElementType.Polarizer:
                    {
                        // 马吕斯定律：非偏振入射（或偏振态退化）先减半；I *= cos²θ
                        Vec3d t = el.PolAxis;
                        if (!polarized || !hasPol)
                        {
                            I *= 0.5;
                            pol = t;
                            hasPol = true;
                            polarized = true;
                        }
                        else
                        {
                            double c = Vec3d.Dot(pol, t);
                            I *= c * c;
                            pol = t;
                            hasPol = true;
                        }
                        break;
                    }

                    case ElementType.Filter:
                        I *= OpticalResponse.Filter(el.FilterKind, el.FilterOD, el.FilterCutoff, el.FilterBandwidth, task.Wl);
                        break;

                    case ElementType.Grating:
                        I *= OpticalResponse.Grating(el.GratingL, el.GratingM, el.GratingPhi, el.GratingHex, best.U, best.V);
                        break;

                    case ElementType.Fluorophore:
                    {
                        // 荧光样品：只吸收激发带内的光，朝入射侧发射更长波长的荧光（各向同性近似）
                        if (Math.Abs(task.Wl - el.FlExWl) <= el.FlExBw / 2)
                        {
                            Basis3 b = el.B;
                            Vec3d n = b.W * (Vec3d.Dot(d, b.W) >= 0 ? -1.0 : 1.0); // 指向入射侧
                            double N = Math.Max(1, Math.Min(40, el.FlNumRays));
                            double fan = el.FlFanRad;
                            string mode = el.FlEmitMode;
                            double emWL = el.FlEmWl;
                            SceneColor emColor = el.FlColor;

                            // 生成发射方向表
                            int dirCount = 0;
                            if (mode == "horizontal" || mode == "cross")
                            {
                                for (double i = 0; i < N; i++)
                                {
                                    double a = N == 1 ? 0 : -fan / 2 + (fan * i) / (N - 1);
                                    _dirs[dirCount] = VecMath.RotateAround(n, b.V, a);
                                    _dirFamilies[dirCount++] = 1; // 水平扇面
                                }
                            }
                            if (mode == "vertical" || mode == "cross")
                            {
                                for (double i = 0; i < N; i++)
                                {
                                    double a = N == 1 ? 0 : -fan / 2 + (fan * i) / (N - 1);
                                    _dirs[dirCount] = VecMath.RotateAround(n, b.U, a);
                                    _dirFamilies[dirCount++] = 2; // 竖直扇面
                                }
                            }
                            if (mode == "cone")
                            {
                                for (double i = 0; i < N; i++)
                                {
                                    Vec3d seeded = VecMath.RotateAround(n, b.U, fan / 2);
                                    _dirs[dirCount] = VecMath.RotateAround(seeded, b.W, (2 * Math.PI * i) / N);
                                    _dirFamilies[dirCount++] = 0; // 锥束同族
                                }
                            }

                            // 图案采样：pattern 为 uniform 或无位图时恒为 1；否则按样品局部 (u,v) 最近邻取样
                            double patternAt = PatternSampler.Sample(
                                el.Bitmap,
                                el.FlPattern,
                                best.U,
                                best.V,
                                el.FlWidth,
                                el.FlHeight);

                            double Iem = I * el.FlQy * patternAt / dirCount;
                            if (Iem > 1e-6 && task.Depth < _maxSplit)
                            {
                                for (int k = 0; k < dirCount; k++)
                                {
                                    Vec3d dd = _dirs[k];
                                    _queue.Enqueue(new RayTask
                                    {
                                        O = o + dd * 0.01,
                                        D = Vec3d.Normalize(dd),
                                        Color = emColor,
                                        Wl = emWL,
                                        I = Iem,
                                        Pol = default,
                                        HasPol = false,
                                        Polarized = false,
                                        InsideIndex = -1,
                                        Depth = task.Depth + 1,
                                        Budget = task.Budget - seg,
                                        IsEmission = true, // kind: 'em'
                                        SourceId = el.Id,   // 荧光发射由 fluorophore 发出
                                        Family = _dirFamilies[k],
                                        History = 0,        // 发射光的命中序列从空开始（不把 fluorophore 算作沿途命中）
                                    });
                                }
                            }
                            // 激发光被吸收：以强度 0 结束（JS finalize 未传 kind → kind='src'）
                            Finalize(nPoints, task.Color, 0, isEmission: false, sourceId, family, hist);
                            return;
                        }
                        break; // 非激发波长直接透过
                    }

                    case ElementType.Aperture:
                        _blocked.Add(new BlockedPoint(o.ToVector3(), task.Color, I));
                        Finalize(nPoints, task.Color, I, task.IsEmission, sourceId, family, hist);
                        return;

                    case ElementType.Dump:
                        _blocked.Add(new BlockedPoint(o.ToVector3(), task.Color, I));
                        Finalize(nPoints, task.Color, 0, isEmission: false, sourceId, family, hist); // JS 未传 kind → 'src'
                        return;

                    case ElementType.Screen:
                    {
                        List<ScreenHit> hits = el.ScreenHits ??= new List<ScreenHit>();
                        if (!_screenHits.ContainsKey(el.Id)) _screenHits[el.Id] = hits;
                        hits.Add(new ScreenHit(
                            new Vector2((float)best.U, (float)best.V),
                            o.ToVector3(),
                            task.Color,
                            I,
                            task.Wl,
                            task.IsEmission));
                        Finalize(nPoints, task.Color, I, task.IsEmission, sourceId, family, hist);
                        return;
                    }

                    default:
                        break;
                }

                // 弱光截断：I < 1e-3 记入 blocked（强度记 0）并结束该光线
                if (I < WeakIntensity)
                {
                    _blocked.Add(new BlockedPoint(o.ToVector3(), task.Color, 0));
                    Finalize(nPoints, task.Color, I, task.IsEmission, sourceId, family, hist);
                    return;
                }

                if (hasPol) hasPol = VecMath.TransportPol(pol, d, out pol);
            }

            Finalize(nPoints, task.Color, I, task.IsEmission, sourceId, family, hist);
        }
    }
}
