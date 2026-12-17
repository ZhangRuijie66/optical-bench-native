using System.Numerics;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Geometry;

/// <summary>一份烘焙后的网格（世界坐标）。UV 与贴图配套时才有值。</summary>
public readonly record struct MeshData(Vector3[] Positions, Vector3[] Normals, uint[] Indices, Vector2[]? Uvs)
{
    public static MeshData Empty => new([], [], [], null);

    public int VertexCount => Positions.Length;
    public int TriangleCount => Indices.Length / 3;

    /// <summary>由官方模型数组构造（局部坐标，尚未烘焙）。</summary>
    public static MeshData FromArrays(Vector3[] positions, Vector3[] normals, uint[] indices) =>
        new(positions, normals, indices, null);

    /// <summary>平移；法线不变。</summary>
    public MeshData Translate(Vector3 delta) => Transform(p => p + delta, n => n);

    /// <summary>非均匀缩放；法线按逆转置变换（(sx,sy,sz) → (n.x/sx, n.y/sy, n.z/sz)）。</summary>
    public MeshData Scale(float sx, float sy, float sz)
    {
        if (sx <= 0 || sy <= 0 || sz <= 0) throw new ArgumentOutOfRangeException("缩放必须为正");
        return Transform(p => new Vector3(p.X * sx, p.Y * sy, p.Z * sz),
            n => SafeNormalize(new Vector3(n.X / sx, n.Y / sy, n.Z / sz)));
    }

    /// <summary>绕 Z 轴旋转（角度）。</summary>
    public MeshData RotateZ(double degrees)
    {
        var a = (float)(degrees * Math.PI / 180d);
        float c = MathF.Cos(a), s = MathF.Sin(a);
        return Transform(p => new Vector3(c * p.X - s * p.Y, s * p.X + c * p.Y, p.Z),
            n => new Vector3(c * n.X - s * n.Y, s * n.X + c * n.Y, n.Z));
    }

    /// <summary>绕 Y 轴旋转（角度）。用于分束膜的 45° 斜面。</summary>
    public MeshData RotateY(double degrees)
    {
        var a = (float)(degrees * Math.PI / 180d);
        float c = MathF.Cos(a), s = MathF.Sin(a);
        return Transform(p => new Vector3(c * p.X + s * p.Z, p.Y, -s * p.X + c * p.Z),
            n => new Vector3(c * n.X + s * n.Z, n.Y, -s * n.X + c * n.Z));
    }

    /// <summary>绕 X 轴旋转（角度）。用于棱镜笼式框架的竖轴转换。</summary>
    public MeshData RotateX(double degrees)
    {
        var a = (float)(degrees * Math.PI / 180d);
        float c = MathF.Cos(a), s = MathF.Sin(a);
        return Transform(p => new Vector3(p.X, c * p.Y - s * p.Z, s * p.Y + c * p.Z),
            n => new Vector3(n.X, c * n.Y - s * n.Z, s * n.Y + c * n.Z));
    }

    /// <summary>
    /// 把局部网格烘焙到元件世界系：local (x=宽, y=高, z=法向) →
    /// world = Pos + U·x + V·y + W·z。U/V/W 正交，法线同向旋转。
    /// </summary>
    public MeshData Bake(ElementBasis basis, Vector3? worldOffset = null)
    {
        var origin = basis.Pos + (worldOffset ?? Vector3.Zero);
        return Transform(
            p => origin + basis.U * p.X + basis.V * p.Y + basis.W * p.Z,
            n => SafeNormalize(basis.U * n.X + basis.V * n.Y + basis.W * n.Z));
    }

    /// <summary>用单位阵（世界轴）烘焙，origin 为平移量。</summary>
    public MeshData BakeWorld(Vector3 origin) => Transform(p => p + origin, n => n);

    public MeshData WithUvs(Vector2[] uvs) => this with { Uvs = uvs };

    private MeshData Transform(Func<Vector3, Vector3> positionMap, Func<Vector3, Vector3> normalMap)
    {
        var p = new Vector3[Positions.Length];
        var n = new Vector3[Positions.Length];
        for (int i = 0; i < Positions.Length; i++)
        {
            p[i] = positionMap(Positions[i]);
            n[i] = normalMap(Normals[i]);
        }
        return new MeshData(p, n, (uint[])Indices.Clone(), Uvs is null ? null : (Vector2[])Uvs.Clone());
    }

    private static Vector3 SafeNormalize(Vector3 v) =>
        v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.UnitZ;
}

/// <summary>
/// 网格累积器。渲染层约定「顺时针为正面」（FrontCounterClockwise=false），
/// 因此这里统一按"从外侧看逆时针"传入顶点，内部自动翻成顺时针并写入朝外法线。
/// </summary>
public sealed class MeshBuilder
{
    private readonly List<Vector3> _positions = [];
    private readonly List<Vector3> _normals = [];
    private readonly List<uint> _indices = [];
    private readonly List<Vector2> _uvs = [];
    private bool _hasUvs;

    public int VertexCount => _positions.Count;

    /// <summary>平面着色三角形（三顶点同一法线）。</summary>
    public void AddFlat(Vector3 a, Vector3 b, Vector3 c, Vector3 normal,
        Vector2 ua = default, Vector2 ub = default, Vector2 uc = default) =>
        AddCore(a, b, c, normal, normal, normal, ua, ub, uc);

    /// <summary>平滑着色三角形（每顶点独立法线）。</summary>
    public void AddSmooth(Vector3 a, Vector3 b, Vector3 c, Vector3 na, Vector3 nb, Vector3 nc,
        Vector2 ua = default, Vector2 ub = default, Vector2 uc = default) =>
        AddCore(a, b, c, na, nb, nc, ua, ub, uc);

    public void AddQuadFlat(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal,
        Vector2 ua = default, Vector2 ub = default, Vector2 uc = default, Vector2 ud = default)
    {
        AddFlat(a, b, c, normal, ua, ub, uc);
        AddFlat(a, c, d, normal, ua, uc, ud);
    }

    public void AddQuadSmooth(Vector3 a, Vector3 b, Vector3 c, Vector3 d,
        Vector3 na, Vector3 nb, Vector3 nc, Vector3 nd,
        Vector2 ua = default, Vector2 ub = default, Vector2 uc = default, Vector2 ud = default)
    {
        AddSmooth(a, b, c, na, nb, nc, ua, ub, uc);
        AddSmooth(a, c, d, na, nc, nd, ua, uc, ud);
    }

    /// <summary>把另一份网格追加进来（自动追加索引偏移）。</summary>
    public void Add(MeshData other)
    {
        uint offset = (uint)_positions.Count;
        _positions.AddRange(other.Positions);
        _normals.AddRange(other.Normals);
        foreach (var i in other.Indices) _indices.Add(i + offset);
        if (other.Uvs is not null)
        {
            if (!_hasUvs)
            {
                _hasUvs = true;
                for (int i = 0; i < offset; i++) _uvs.Add(Vector2.Zero);
            }
            _uvs.AddRange(other.Uvs);
        }
        else if (_hasUvs)
        {
            for (int i = 0; i < other.Positions.Length; i++) _uvs.Add(Vector2.Zero);
        }
    }

    public MeshData Build() => new(_positions.ToArray(), _normals.ToArray(), _indices.ToArray(),
        _hasUvs ? _uvs.ToArray() : null);

    private void AddCore(Vector3 a, Vector3 b, Vector3 c, Vector3 na, Vector3 nb, Vector3 nc,
        Vector2 ua, Vector2 ub, Vector2 uc)
    {
        var geometric = Vector3.Cross(b - a, c - a);
        var reference = na + nb + nc;
        if (reference.LengthSquared() < 1e-10f) reference = geometric;
        bool flip = Vector3.Dot(geometric, reference) > 0f;

        uint i0 = (uint)_positions.Count;
        _positions.Add(a);
        _positions.Add(flip ? c : b);
        _positions.Add(flip ? b : c);
        _normals.Add(na);
        _normals.Add(flip ? nc : nb);
        _normals.Add(flip ? nb : nc);

        if (_hasUvs || ua != default || ub != default || uc != default)
        {
            _hasUvs = true;
            while (_uvs.Count < i0) _uvs.Add(Vector2.Zero);
            _uvs.Add(ua);
            _uvs.Add(flip ? uc : ub);
            _uvs.Add(flip ? ub : uc);
        }

        _indices.Add(i0);
        _indices.Add(i0 + 1);
        _indices.Add(i0 + 2);
    }
}

/// <summary>基础体生成器。全部输出局部坐标：X=宽、Y=高、Z=光轴/拉伸轴；单位 mm。</summary>
public static class MeshPrimitives
{
    /// <summary>盒（可指定中心）。</summary>
    public static MeshData Box(float width, float height, float depth, Vector3? center = null)
    {
        var o = center ?? Vector3.Zero;
        float x = width * 0.5f, y = height * 0.5f, z = depth * 0.5f;
        var b = new MeshBuilder();
        // +Z / -Z
        b.AddQuadFlat(o + new Vector3(-x, -y, z), o + new Vector3(x, -y, z), o + new Vector3(x, y, z), o + new Vector3(-x, y, z), Vector3.UnitZ);
        b.AddQuadFlat(o + new Vector3(-x, -y, -z), o + new Vector3(x, -y, -z), o + new Vector3(x, y, -z), o + new Vector3(-x, y, -z), -Vector3.UnitZ);
        // +X / -X
        b.AddQuadFlat(o + new Vector3(x, -y, -z), o + new Vector3(x, y, -z), o + new Vector3(x, y, z), o + new Vector3(x, -y, z), Vector3.UnitX);
        b.AddQuadFlat(o + new Vector3(-x, -y, -z), o + new Vector3(-x, y, -z), o + new Vector3(-x, y, z), o + new Vector3(-x, -y, z), -Vector3.UnitX);
        // +Y / -Y
        b.AddQuadFlat(o + new Vector3(-x, y, -z), o + new Vector3(x, y, -z), o + new Vector3(x, y, z), o + new Vector3(-x, y, z), Vector3.UnitY);
        b.AddQuadFlat(o + new Vector3(-x, -y, -z), o + new Vector3(x, -y, -z), o + new Vector3(x, -y, z), o + new Vector3(-x, -y, z), -Vector3.UnitY);
        return b.Build();
    }

    /// <summary>圆角盒：竖直边倒圆（XY 平面圆角矩形沿 Z 拉伸）。</summary>
    public static MeshData RoundedBox(float width, float height, float depth, float radius,
        Vector3? center = null, int cornerSegments = 5)
    {
        radius = MathF.Min(MathF.Min(radius, width * 0.5f), height * 0.5f);
        float x = width * 0.5f - radius, y = height * 0.5f - radius;
        var poly = new List<Vector2>();
        var corners = new[] { new Vector2(x, y), new Vector2(-x, y), new Vector2(-x, -y), new Vector2(x, -y) };
        float[] starts = [0f, MathF.PI * 0.5f, MathF.PI, MathF.PI * 1.5f];
        for (int k = 0; k < 4; k++)
            for (int s = 0; s <= cornerSegments; s++)
            {
                var a = starts[k] + (MathF.PI * 0.5f) * s / cornerSegments;
                poly.Add(corners[k] + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius);
            }
        var mesh = ExtrudePolygon(poly, depth);
        return center is null ? mesh : mesh.Translate(center.Value);
    }

    /// <summary>圆柱，轴沿 Z，中心在 <paramref name="center"/>。</summary>
    public static MeshData Cylinder(float radius, float height, int segments = 48, Vector3? center = null) =>
        Cone(radius, radius, height, segments, center);

    /// <summary>圆锥/圆台，下底半径 <paramref name="bottomRadius"/>、上底 <paramref name="topRadius"/>，轴沿 Z。</summary>
    public static MeshData Cone(float bottomRadius, float topRadius, float height, int segments = 48, Vector3? center = null)
    {
        var o = center ?? Vector3.Zero;
        segments = Math.Max(3, segments);
        var b = new MeshBuilder();
        float hz = height * 0.5f;
        var slope = Vector3.UnitZ * (bottomRadius - topRadius);
        for (int i = 0; i < segments; i++)
        {
            float a0 = MathF.Tau * i / segments, a1 = MathF.Tau * (i + 1) / segments;
            var c0 = MathF.Cos(a0); var s0 = MathF.Sin(a0);
            var c1 = MathF.Cos(a1); var s1 = MathF.Sin(a1);
            var n0 = Vector3.Normalize(new Vector3(c0, s0, 0) + slope / height);
            var n1 = Vector3.Normalize(new Vector3(c1, s1, 0) + slope / height);
            var p0 = o + new Vector3(c0 * bottomRadius, s0 * bottomRadius, -hz);
            var p1 = o + new Vector3(c1 * bottomRadius, s1 * bottomRadius, -hz);
            var p2 = o + new Vector3(c1 * topRadius, s1 * topRadius, hz);
            var p3 = o + new Vector3(c0 * topRadius, s0 * topRadius, hz);
            b.AddQuadSmooth(p0, p1, p2, p3, n0, n1, n1, n0,
                new Vector2((float)i / segments, 0), new Vector2((float)(i + 1) / segments, 0),
                new Vector2((float)(i + 1) / segments, 1), new Vector2((float)i / segments, 1));
            if (bottomRadius > 1e-5f)
            {
                b.AddFlat(o + new Vector3(0, 0, -hz), p1, p0, -Vector3.UnitZ);
            }
            if (topRadius > 1e-5f)
            {
                b.AddFlat(o + new Vector3(0, 0, hz), p3, p2, Vector3.UnitZ);
            }
        }
        return b.Build();
    }

    /// <summary>空心管/环（带内外壁与两端环面），轴沿 Z。</summary>
    public static MeshData Tube(float outerRadius, float innerRadius, float height, int segments = 48, Vector3? center = null)
    {
        var o = center ?? Vector3.Zero;
        segments = Math.Max(3, segments);
        innerRadius = MathF.Max(0f, MathF.Min(innerRadius, outerRadius * 0.999f));
        var b = new MeshBuilder();
        float hz = height * 0.5f;
        for (int i = 0; i < segments; i++)
        {
            float a0 = MathF.Tau * i / segments, a1 = MathF.Tau * (i + 1) / segments;
            var c0 = MathF.Cos(a0); var s0 = MathF.Sin(a0);
            var c1 = MathF.Cos(a1); var s1 = MathF.Sin(a1);
            var ob0 = o + new Vector3(c0 * outerRadius, s0 * outerRadius, -hz);
            var ob1 = o + new Vector3(c1 * outerRadius, s1 * outerRadius, -hz);
            var ot0 = o + new Vector3(c0 * outerRadius, s0 * outerRadius, hz);
            var ot1 = o + new Vector3(c1 * outerRadius, s1 * outerRadius, hz);
            var ib0 = o + new Vector3(c0 * innerRadius, s0 * innerRadius, -hz);
            var ib1 = o + new Vector3(c1 * innerRadius, s1 * innerRadius, -hz);
            var it0 = o + new Vector3(c0 * innerRadius, s0 * innerRadius, hz);
            var it1 = o + new Vector3(c1 * innerRadius, s1 * innerRadius, hz);
            var n0 = new Vector3(c0, s0, 0);
            var n1 = new Vector3(c1, s1, 0);
            b.AddQuadSmooth(ob0, ob1, ot1, ot0, n0, n1, n1, n0);
            b.AddQuadSmooth(ib1, ib0, it0, it1, -n1, -n0, -n0, -n1);
            b.AddQuadFlat(ot0, ot1, it1, it0, Vector3.UnitZ);
            b.AddQuadFlat(ib0, ib1, ob1, ob0, -Vector3.UnitZ);
        }
        return b.Build();
    }

    /// <summary>平面圆环（XY 平面，z=0），双面。</summary>
    public static MeshData Ring(float innerRadius, float outerRadius, int segments = 64)
    {
        segments = Math.Max(3, segments);
        var b = new MeshBuilder();
        innerRadius = MathF.Max(0f, MathF.Min(innerRadius, outerRadius * 0.999f));
        for (int i = 0; i < segments; i++)
        {
            float a0 = MathF.Tau * i / segments, a1 = MathF.Tau * (i + 1) / segments;
            var c0 = MathF.Cos(a0); var s0 = MathF.Sin(a0);
            var c1 = MathF.Cos(a1); var s1 = MathF.Sin(a1);
            var i0 = new Vector3(c0 * innerRadius, s0 * innerRadius, 0);
            var i1 = new Vector3(c1 * innerRadius, s1 * innerRadius, 0);
            var o0 = new Vector3(c0 * outerRadius, s0 * outerRadius, 0);
            var o1 = new Vector3(c1 * outerRadius, s1 * outerRadius, 0);
            b.AddQuadFlat(o0, o1, i1, i0, Vector3.UnitZ);
            b.AddQuadFlat(o1, o0, i0, i1, -Vector3.UnitZ);
        }
        return b.Build();
    }

    /// <summary>圆盘（XY 平面，z=0）。<paramref name="doubleSided"/> 为 true 时双面可见。</summary>
    public static MeshData Disk(float radius, int segments = 56, bool doubleSided = false)
    {
        segments = Math.Max(3, segments);
        var b = new MeshBuilder();
        for (int i = 0; i < segments; i++)
        {
            float a0 = MathF.Tau * i / segments, a1 = MathF.Tau * (i + 1) / segments;
            var p0 = new Vector3(MathF.Cos(a0) * radius, MathF.Sin(a0) * radius, 0);
            var p1 = new Vector3(MathF.Cos(a1) * radius, MathF.Sin(a1) * radius, 0);
            b.AddFlat(Vector3.Zero, p0, p1, Vector3.UnitZ);
            if (doubleSided) b.AddFlat(Vector3.Zero, p1, p0, -Vector3.UnitZ);
        }
        return b.Build();
    }

    /// <summary>球。</summary>
    public static MeshData Sphere(float radius, int latitudeSegments = 20, int longitudeSegments = 32, Vector3? center = null)
    {
        var o = center ?? Vector3.Zero;
        latitudeSegments = Math.Max(2, latitudeSegments);
        longitudeSegments = Math.Max(3, longitudeSegments);
        var b = new MeshBuilder();
        Vector3 At(int la, int lo)
        {
            float theta = MathF.PI * la / latitudeSegments;
            float phi = MathF.Tau * lo / longitudeSegments;
            var n = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Sin(theta) * MathF.Sin(phi), MathF.Cos(theta));
            return o + n * radius;
        }
        for (int la = 0; la < latitudeSegments; la++)
            for (int lo = 0; lo < longitudeSegments; lo++)
            {
                var a = At(la, lo); var bb = At(la + 1, lo);
                var c = At(la + 1, lo + 1); var d = At(la, lo + 1);
                var na = Vector3.Normalize(a - o); var nb = Vector3.Normalize(bb - o);
                var nc = Vector3.Normalize(c - o); var nd = Vector3.Normalize(d - o);
                if (la == 0) b.AddSmooth(a, bb, c, na, nb, nc);
                else if (la == latitudeSegments - 1) b.AddSmooth(a, bb, d, na, nb, nd);
                else b.AddQuadSmooth(a, bb, c, d, na, nb, nc, nd);
            }
        return b.Build();
    }

    /// <summary>圆环面（甜甜圈），轴沿 Z。</summary>
    public static MeshData Torus(float majorRadius, float minorRadius, int radialSegments = 10, int tubularSegments = 48)
    {
        radialSegments = Math.Max(3, radialSegments);
        tubularSegments = Math.Max(3, tubularSegments);
        var b = new MeshBuilder();
        Vector3 Point(int radial, int tubular, out Vector3 normal)
        {
            float v = MathF.Tau * radial / radialSegments;
            float u = MathF.Tau * tubular / tubularSegments;
            normal = new Vector3(MathF.Cos(v) * MathF.Cos(u), MathF.Cos(v) * MathF.Sin(u), MathF.Sin(v));
            return new Vector3((majorRadius + minorRadius * MathF.Cos(v)) * MathF.Cos(u),
                (majorRadius + minorRadius * MathF.Cos(v)) * MathF.Sin(u), minorRadius * MathF.Sin(v));
        }
        for (int t = 0; t < tubularSegments; t++)
            for (int r = 0; r < radialSegments; r++)
            {
                var a = Point(r, t, out var na);
                var b2 = Point(r + 1, t, out var nb);
                var c = Point(r + 1, t + 1, out var nc);
                var d = Point(r, t + 1, out var nd);
                b.AddQuadSmooth(a, b2, c, d, na, nb, nc, nd);
            }
        return b.Build();
    }

    /// <summary>拉伸多边形：XY 截面沿 Z 双向拉伸，自动重心不居中（由调用方控制）。</summary>
    public static MeshData ExtrudePolygon(IReadOnlyList<Vector2> polygon, float depth)
    {
        if (polygon.Count < 3) return Empty;
        var pts = polygon.ToList();
        if (SignedArea(pts) < 0) pts.Reverse();
        var b = new MeshBuilder();
        float hz = depth * 0.5f;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i]; var q = pts[(i + 1) % pts.Count];
            var edge = q - p;
            var n = Vector2.Normalize(new Vector2(edge.Y, -edge.X));
            var p0 = new Vector3(p.X, p.Y, -hz);
            var p1 = new Vector3(q.X, q.Y, -hz);
            var p2 = new Vector3(q.X, q.Y, hz);
            var p3 = new Vector3(p.X, p.Y, hz);
            b.AddQuadFlat(p0, p1, p2, p3, new Vector3(n.X, n.Y, 0));
        }
        foreach (var tri in Triangulate(pts))
        {
            var p = pts[tri.A]; var q = pts[tri.B]; var r = pts[tri.C];
            b.AddFlat(new Vector3(p.X, p.Y, hz), new Vector3(q.X, q.Y, hz), new Vector3(r.X, r.Y, hz), Vector3.UnitZ);
            b.AddFlat(new Vector3(p.X, p.Y, -hz), new Vector3(q.X, q.Y, -hz), new Vector3(r.X, r.Y, -hz), -Vector3.UnitZ);
        }
        return b.Build();
    }

    /// <summary>
    /// 带 UV 的矩形面（z=0），双面可见（网站 THREE.DoubleSide）。
    /// UV 第 0 行对应矩形上沿 v=+h/2，与 PatternBitmap 行序一致；背面水平镜像以免图案翻转。
    /// </summary>
    public static MeshData TexturedRect(float width, float height, Vector3? center = null)
    {
        var o = center ?? Vector3.Zero;
        float x = width * 0.5f, y = height * 0.5f;
        var b = new MeshBuilder();
        b.AddQuadFlat(o + new Vector3(-x, -y, 0), o + new Vector3(x, -y, 0),
            o + new Vector3(x, y, 0), o + new Vector3(-x, y, 0), Vector3.UnitZ,
            new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0), new Vector2(0, 0));
        b.AddQuadFlat(o + new Vector3(x, -y, 0), o + new Vector3(-x, -y, 0),
            o + new Vector3(-x, y, 0), o + new Vector3(x, y, 0), -Vector3.UnitZ,
            new Vector2(1, 1), new Vector2(0, 1), new Vector2(0, 0), new Vector2(1, 0));
        return b.Build();
    }

    private static MeshData Empty => MeshData.Empty;

    private static float SignedArea(IReadOnlyList<Vector2> pts)
    {
        float area = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i]; var q = pts[(i + 1) % pts.Count];
            area += p.X * q.Y - q.X * p.Y;
        }
        return area * 0.5f;
    }

    private readonly record struct Tri(int A, int B, int C);

    /// <summary>耳切法三角化简单多边形（凸多边形亦走同一路径）。</summary>
    private static List<Tri> Triangulate(List<Vector2> pts)
    {
        var result = new List<Tri>();
        var remaining = Enumerable.Range(0, pts.Count).ToList();
        int guard = pts.Count * pts.Count + 8;
        while (remaining.Count > 3 && guard-- > 0)
        {
            bool clipped = false;
            for (int k = 0; k < remaining.Count; k++)
            {
                int ia = remaining[(k - 1 + remaining.Count) % remaining.Count];
                int ib = remaining[k];
                int ic = remaining[(k + 1) % remaining.Count];
                var a = pts[ia]; var b = pts[ib]; var c = pts[ic];
                float cross = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                if (cross <= 1e-8f) continue;
                bool contains = false;
                foreach (int j in remaining)
                {
                    if (j == ia || j == ib || j == ic) continue;
                    var p = pts[j];
                    float s1 = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
                    float s2 = (c.X - b.X) * (p.Y - b.Y) - (c.Y - b.Y) * (p.X - b.X);
                    float s3 = (a.X - c.X) * (p.Y - c.Y) - (a.Y - c.Y) * (p.X - c.X);
                    if (s1 >= 0 && s2 >= 0 && s3 >= 0) { contains = true; break; }
                }
                if (contains) continue;
                result.Add(new Tri(ia, ib, ic));
                remaining.RemoveAt(k);
                clipped = true;
                break;
            }
            if (!clipped) break;
        }
        if (remaining.Count == 3) result.Add(new Tri(remaining[0], remaining[1], remaining[2]));
        return result;
    }
}
