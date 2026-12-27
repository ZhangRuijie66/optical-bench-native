using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

#pragma warning disable CS8601 // Release<T> 把已释放的字段置空；个别调用点 T 被推断为非空类型，此处为有意的泛型置空

namespace OpticalBench.Render;

/// <summary>渲染器运行期统计快照（诊断 / 无窗口验证用）。</summary>
public sealed class RenderStats
{
    /// <summary>已完成的帧数。</summary>
    public long FramesRendered { get; init; }

    /// <summary>当前仍由渲染器持有的 D3D11 COM 对象数（创建 +1，Dispose −1）。</summary>
    public int LiveGpuResources { get; init; }

    /// <summary>当前缓存的网格条目数（每个条目 = 顶点缓冲 + 索引缓冲 [+ 贴图]）。</summary>
    public int CachedMeshes { get; init; }

    /// <summary>当前缓存的图案贴图数。</summary>
    public int CachedTextures { get; init; }

    /// <summary>累计创建的网格缓冲对数（增量更新时应只在场景新增网格时增长）。</summary>
    public long MeshUploads { get; init; }

    /// <summary>累计创建的顶点缓冲数。</summary>
    public long VertexBufferUploads { get; init; }

    /// <summary>累计创建的索引缓冲数。</summary>
    public long IndexBufferUploads { get; init; }

    /// <summary>累计上传的图案贴图数。</summary>
    public long TextureUploads { get; init; }

    /// <summary>台面几何重建次数。</summary>
    public int TableUploads { get; init; }

    /// <summary>渲染目标（MSAA 颜色 / 深度 / 解析 / 读回）重建次数。</summary>
    public int TargetResizes { get; init; }

    /// <summary>主题切换次数（不需要重建设备）。</summary>
    public int ThemeSwitches { get; init; }

    /// <summary>实际使用的 MSAA 采样数（4 或 1）。</summary>
    public int SampleCount { get; init; }

    /// <summary>最近一帧的像素尺寸。</summary>
    public int LastFrameWidth { get; init; }
    public int LastFrameHeight { get; init; }

    public int LastOpaqueDraws { get; init; }
    public int LastTransparentDraws { get; init; }
    public int LastRaySegments { get; init; }
    public int LastRingSegments { get; init; }
    public int LastOutlineSegments { get; init; }
}

/// <summary>
/// 光学平台 D3D11 渲染器：网格（不透明/透明/台面）、屏幕空间光线、选中线框与台面光环、离屏读回。
/// <para>
/// 线程约定：非线程安全，所有公开方法需在同一线程（WinUI 宿主为 UI 线程）调用。
/// 颜色纪律：所有配色来自 <see cref="ScenePalette"/> 或 <see cref="MaterialSpec.BaseColor"/>，着色器不硬编码颜色。
/// </para>
/// </summary>
public sealed class Renderer : IDisposable
{
    // ---- 线宽与阈值（CSS px） ----
    private const float RayWidthCss = 2.0f;
    private const float RayGlowWidthCss = 6.0f;
    private const float RayGlowOpacity = 0.16f;
    private const float OutlineWidthCss = 2.4f;
    private const float RayOpacityFloor = 0.08f;
    private const float RayIntensityCutoff = 1e-3f;
    private const int RingSegments = 96;
    private const float TableBevel = 2.2f;

    // 台面程序化几何在着色器 gMaterial.x 中的编码：避开 MaterialKind 枚举值 0..8（含 Beam = 8）
    private const int TableTopKind = 100;
    private const int TableEdgeKind = 101;

    private const int MeshVertexStride = 32; // Vector3 位置 + Vector3 法线 + Vector2 UV
    private const int LineVertexStride = 56; // Vector3 A + Vector3 B + Vector4 Color + Vector4 Corner

    // ---- 设备与上下文 ----
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private bool _disposed;
    private bool _isDark;
    private int _liveResources;
    private readonly uint _sampleCount;

    // ---- 着色器与输入布局 ----
    private ID3D11VertexShader _backdropVS = null!, _meshVS = null!, _lineVS = null!, _blitVS = null!;
    private ID3D11PixelShader _backdropPS = null!, _meshPS = null!, _linePS = null!, _blitPS = null!;
    private ID3D11PixelShader _glowMaskPS = null!, _glowBlurPS = null!, _glowCompositePS = null!;
    private ID3D11InputLayout _meshLayout = null!, _lineLayout = null!;

    // ---- 管线状态 ----
    private ID3D11RasterizerState _rsBackCull = null!, _rsNoCull = null!;
    private ID3D11BlendState _bsOpaque = null!, _bsAlpha = null!, _bsPremul = null!, _bsAdditive = null!;
    private ID3D11DepthStencilState _dsDepthWrite = null!, _dsDepthRead = null!, _dsDepthOff = null!;
    private ID3D11SamplerState _samplerLinear = null!;

    // ---- 常量缓冲 ----
    private ID3D11Buffer _frameCB = null!, _meshCB = null!;

    // ---- 渲染目标（按尺寸缓存） ----
    private int _targetWidth, _targetHeight;
    private ID3D11Texture2D _msaaColor = null!;
    private ID3D11RenderTargetView _msaaRtv = null!;
    private ID3D11Texture2D _depthTex = null!;
    private ID3D11DepthStencilView _dsv = null!;
    private ID3D11Texture2D _resolvedTex = null!;
    private ID3D11RenderTargetView _resolvedRtv = null!;
    private ID3D11ShaderResourceView _resolvedSrv = null!;
    private ID3D11Texture2D _stagingTex = null!;

    // ---- 选中辉光：半分辨率浮点目标（A = 掩膜 / 模糊结果，B = 模糊中转） ----
    private int _glowWidth, _glowHeight;
    private ID3D11Texture2D _glowTexA = null!, _glowTexB = null!;
    private ID3D11RenderTargetView _glowRtvA = null!, _glowRtvB = null!;
    private ID3D11ShaderResourceView _glowSrvA = null!, _glowSrvB = null!;
    private FrameConstants _frameConstants;
    private readonly List<GpuMesh> _glowScratch = new();

    // ---- 网格缓存（按数组引用增量识别） ----
    private readonly Dictionary<MeshKey, GpuMesh> _meshCache = new();
    private readonly List<GpuMesh> _frameMeshes = new();
    private readonly List<GpuMesh> _opaqueScratch = new();
    private readonly List<GpuMesh> _transparentScratch = new();
    private readonly List<MeshKey> _staleKeys = new();
    private long _frameGeneration;

    // ---- 台面 ----
    private TableSpec? _tableSpec;
    private ID3D11Buffer _tableVB = null!, _tableIB = null!;
    private int _tableTopIndexCount, _tableEdgeIndexCount;

    // ---- 动态线条 ----
    private ID3D11Buffer _lineVB = null!, _lineIB = null!;
    private int _lineQuadCapacity;
    private readonly List<LineVertex> _lineVertices = new();
    private readonly List<RayLineDraw> _rayDraws = new();

    private readonly record struct RayLineDraw(Vector3 A, Vector3 B, Vector3 LinearRgb, float Intensity);

    // ---- 统计 ----
    private long _framesRendered, _meshUploads, _vbUploads, _ibUploads, _textureUploads;
    private int _tableUploads, _targetResizes, _themeSwitches;
    private int _lastWidth, _lastHeight, _lastOpaque, _lastTransparent, _lastRays, _lastRings, _lastOutlines;
    private float _aspect = 1.6f;

    // ============================================================================================
    // 公开属性
    // ============================================================================================

    /// <summary>是否深色主题。切换后下一次渲染自动改取 ScenePalette.Dark 并切换光线混合模式；不重建设备。</summary>
    public bool IsDark
    {
        get => _isDark;
        set
        {
            if (_isDark == value) return;
            _isDark = value;
            _themeSwitches++;
        }
    }

    /// <summary>最近一次渲染使用的宽高比（<see cref="Pick(RenderScene, CameraState, float, float)"/> 使用）。</summary>
    public float AspectRatio => _aspect;

    /// <summary>实际使用的 MSAA 采样数（4；驱动不支持时退化为 1）。</summary>
    public int SampleCount => (int)_sampleCount;

    /// <summary>当前适配器名称（诊断用）。</summary>
    public string AdapterName { get; private set; } = "unknown";

    /// <summary>统计快照。</summary>
    public RenderStats Stats => new()
    {
        FramesRendered = _framesRendered,
        LiveGpuResources = _liveResources,
        CachedMeshes = _meshCache.Count,
        CachedTextures = _textureUploads == 0 ? 0 : _meshCache.Values.Count(m => m.Texture != null),
        MeshUploads = _meshUploads,
        VertexBufferUploads = _vbUploads,
        IndexBufferUploads = _ibUploads,
        TextureUploads = _textureUploads,
        TableUploads = _tableUploads,
        TargetResizes = _targetResizes,
        ThemeSwitches = _themeSwitches,
        SampleCount = (int)_sampleCount,
        LastFrameWidth = _lastWidth,
        LastFrameHeight = _lastHeight,
        LastOpaqueDraws = _lastOpaque,
        LastTransparentDraws = _lastTransparent,
        LastRaySegments = _lastRays,
        LastRingSegments = _lastRings,
        LastOutlineSegments = _lastOutlines,
    };

    /// <summary>底层设备（供 <see cref="RendererHost"/> 建交换链；调用方不要 Dispose）。</summary>
    internal ID3D11Device Device => _device;

    internal ID3D11DeviceContext Context => _context;

    /// <summary>已解析（非 MSAA）的当前帧纹理（BGRA8 UNORM，sRGB 已编码）。</summary>
    internal ID3D11Texture2D ResolvedTexture => _resolvedTex!;

    /// <summary>这个 HRESULT 是不是「设备丢失」类错误（设备被移除 / 挂起 / 驱动重置）。</summary>
    public static bool IsDeviceLostCode(int code) =>
        code == unchecked((int)0x887A0005) ||   // DXGI_ERROR_DEVICE_REMOVED
        code == unchecked((int)0x887A0006) ||   // DXGI_ERROR_DEVICE_HUNG
        code == unchecked((int)0x887A0007);     // DXGI_ERROR_DEVICE_RESET

    // ============================================================================================
    // 构造 / 销毁
    // ============================================================================================

    /// <summary>创建 D3D11 设备（硬件优先，失败退回 WARP）、编译着色器并建立全部管线状态。</summary>
    public Renderer()
    {
        try
        {
            (_device, _context) = CreateDevice(DriverType.Hardware);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning($"[OpticalBench.Render] 硬件 D3D11 设备创建失败，退回 WARP 软件设备：{ex.Message}");
            (_device, _context) = CreateDevice(DriverType.Warp);
        }
        _liveResources += 2; // device + immediate context

        try
        {
            ReadAdapterName();
            _sampleCount = DetectSampleCount();
            CreateShadersAndStates();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static (ID3D11Device, ID3D11DeviceContext) CreateDevice(DriverType driverType)
    {
        var levels = new[]
        {
            FeatureLevel.Level_11_1, FeatureLevel.Level_11_0,
            FeatureLevel.Level_10_1, FeatureLevel.Level_10_0,
        };
        var flags = DeviceCreationFlags.BgraSupport;
        ID3D11Device? device = null;
        try
        {
            device = D3D11.D3D11CreateDevice(driverType, flags, levels);
            var context = device.ImmediateContext;
            if (context is null)
            {
                device.Dispose();
                throw new InvalidOperationException("D3D11CreateDevice 未返回立即上下文。");
            }
            return (device, context);
        }
        catch
        {
            device?.Dispose();
            throw;
        }
    }

    private void ReadAdapterName()
    {
        try
        {
            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            var desc = adapter.Description;
            AdapterName = desc.Description?.TrimEnd('\0') ?? "unknown";
        }
        catch
        {
            AdapterName = "unknown";
        }
    }

    private uint DetectSampleCount()
    {
        // 颜色（UNORM，供 sRGB RTV 使用）与深度都必须支持 4× MSAA，否则退化为 1×
        if (_device.CheckMultisampleQualityLevels(Format.B8G8R8A8_UNorm_SRgb, 4) > 0 &&
            _device.CheckMultisampleQualityLevels(Format.D24_UNorm_S8_UInt, 4) > 0)
            return 4;
        return 1;
    }

    private void CreateShadersAndStates()
    {
        _backdropVS = Track(_device.CreateVertexShader(ShaderLibrary.BackdropVS.Value));
        _backdropPS = Track(_device.CreatePixelShader(ShaderLibrary.BackdropPS.Value));
        _meshVS = Track(_device.CreateVertexShader(ShaderLibrary.MeshVS.Value));
        _meshPS = Track(_device.CreatePixelShader(ShaderLibrary.MeshPS.Value));
        _lineVS = Track(_device.CreateVertexShader(ShaderLibrary.LineVS.Value));
        _linePS = Track(_device.CreatePixelShader(ShaderLibrary.LinePS.Value));
        _blitVS = Track(_device.CreateVertexShader(ShaderLibrary.BlitVS.Value));
        _blitPS = Track(_device.CreatePixelShader(ShaderLibrary.BlitPS.Value));
        _glowMaskPS = Track(_device.CreatePixelShader(ShaderLibrary.GlowMaskPS.Value));
        _glowBlurPS = Track(_device.CreatePixelShader(ShaderLibrary.GlowBlurPS.Value));
        _glowCompositePS = Track(_device.CreatePixelShader(ShaderLibrary.GlowCompositePS.Value));

        var meshElements = new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
        };
        _meshLayout = Track(_device.CreateInputLayout(meshElements, ShaderLibrary.MeshVS.Value));

        var lineElements = new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32B32_Float, 12, 0),
            new InputElementDescription("TEXCOORD", 1, Format.R32G32B32A32_Float, 24, 0),
            new InputElementDescription("TEXCOORD", 2, Format.R32G32B32A32_Float, 40, 0),
        };
        _lineLayout = Track(_device.CreateInputLayout(lineElements, ShaderLibrary.LineVS.Value));

        _rsBackCull = Track(_device.CreateRasterizerState(new RasterizerDescription(CullMode.Back, FillMode.Solid)
        {
            FrontCounterClockwise = false, // 顺时针为正面
            DepthClipEnable = true,
            MultisampleEnable = true,
            AntialiasedLineEnable = false,
            DepthBias = 0,
            SlopeScaledDepthBias = 0f,
            DepthBiasClamp = 0f,
            ScissorEnable = false,
        }));
        _rsNoCull = Track(_device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            FrontCounterClockwise = false,
            DepthClipEnable = true,
            MultisampleEnable = true,
            AntialiasedLineEnable = false,
            ScissorEnable = false,
        }));

        _bsOpaque = Track(_device.CreateBlendState(BlendDescription.Opaque));
        _bsAlpha = Track(_device.CreateBlendState(MakeBlend(Blend.SourceAlpha, Blend.InverseSourceAlpha)));   // 直通 alpha（玻璃）
        _bsPremul = Track(_device.CreateBlendState(MakeBlend(Blend.One, Blend.InverseSourceAlpha)));          // 预乘 alpha（浅色光线、选中线）
        _bsAdditive = Track(_device.CreateBlendState(MakeBlend(Blend.One, Blend.One)));                        // 加法混合（深色光线）

        _dsDepthWrite = Track(_device.CreateDepthStencilState(new DepthStencilDescription(true, DepthWriteMask.All, ComparisonFunction.LessEqual)));
        _dsDepthRead = Track(_device.CreateDepthStencilState(new DepthStencilDescription(true, DepthWriteMask.Zero, ComparisonFunction.LessEqual)));
        _dsDepthOff = Track(_device.CreateDepthStencilState(new DepthStencilDescription(false, DepthWriteMask.Zero, ComparisonFunction.LessEqual)));

        _samplerLinear = Track(_device.CreateSamplerState(SamplerDescription.LinearClamp));

        _frameCB = Track(_device.CreateBuffer((uint)Marshal.SizeOf<FrameConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        _meshCB = Track(_device.CreateBuffer((uint)Marshal.SizeOf<MeshConstants>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
    }

    private static BlendDescription MakeBlend(Blend src, Blend dst)
    {
        var d = new BlendDescription(Blend.One, Blend.InverseSourceAlpha);
        var rt = d.RenderTarget[0];
        rt.BlendEnable = true;
        rt.SourceBlend = src;
        rt.DestinationBlend = dst;
        rt.BlendOperation = BlendOperation.Add;
        rt.SourceBlendAlpha = src;
        rt.DestinationBlendAlpha = dst;
        rt.BlendOperationAlpha = BlendOperation.Add;
        rt.RenderTargetWriteMask = ColorWriteEnable.All;
        d.RenderTarget[0] = rt;
        return d;
    }

    /// <summary>释放全部 GPU 资源。可重复调用。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_context is not null)
            {
                _context.ClearState();
                _context.Flush();
            }
        }
        catch
        {
            // 设备已丢失时忽略清理异常
        }

        ReleaseTargets();

        foreach (var gm in _meshCache.Values) DisposeGpuMesh(gm);
        _meshCache.Clear();
        _frameMeshes.Clear();

#pragma warning disable CS8601 // Release 的泛型置空（流分析认为 ref 实参可能为 null）
        Release(ref _tableVB);
        Release(ref _tableIB);
#pragma warning restore CS8601
#pragma warning disable CS8601
        Release(ref _lineVB);
        Release(ref _lineIB);
#pragma warning restore CS8601
        _lineQuadCapacity = 0;

        Release(ref _frameCB);
        Release(ref _meshCB);
        Release(ref _samplerLinear);
        Release(ref _dsDepthOff);
        Release(ref _dsDepthRead);
        Release(ref _dsDepthWrite);
        Release(ref _bsAdditive);
        Release(ref _bsPremul);
        Release(ref _bsAlpha);
        Release(ref _bsOpaque);
        Release(ref _rsNoCull);
        Release(ref _rsBackCull);
        Release(ref _lineLayout);
        Release(ref _meshLayout);
        Release(ref _linePS);
        Release(ref _lineVS);
        Release(ref _blitPS);
        Release(ref _blitVS);
        Release(ref _glowCompositePS);
        Release(ref _glowBlurPS);
        Release(ref _glowMaskPS);
        Release(ref _meshPS);
        Release(ref _meshVS);
        Release(ref _backdropPS);
        Release(ref _backdropVS);

#pragma warning disable CS8601 // Release 的泛型置空（流分析认为 ref 实参可能为 null）
        Release(ref _context);
        Release(ref _device);
#pragma warning restore CS8601

        Debug.Assert(_liveResources == 0, $"渲染器释放后仍残留 {_liveResources} 个 GPU 资源对象。");
    }

    // ---- 资源账本：每个创建的 COM 对象 +1，Dispose 时 −1 ----

    private T Track<T>(T resource) where T : IDisposable
    {
        _liveResources++;
        return resource;
    }

    private void Release<T>(ref T resource) where T : class?
    {
        if (resource is null) return;
        if (resource is IDisposable disposable) disposable.Dispose();
#pragma warning disable CS8601 // 泛型置空：字段均以 null! 初始化并在释放后失效
        resource = default!;
#pragma warning restore CS8601
        _liveResources--;
    }

    private void ReleaseTargets()
    {
        try
        {
            if (_context is not null)
            {
                _context.ClearState();
                _context.Flush();
            }
        }
        catch
        {
            // ignore
        }
        Release(ref _stagingTex);
        Release(ref _glowSrvB);
        Release(ref _glowRtvB);
        Release(ref _glowTexB);
        Release(ref _glowSrvA);
        Release(ref _glowRtvA);
        Release(ref _glowTexA);
        Release(ref _resolvedSrv);
        Release(ref _resolvedRtv);
        Release(ref _resolvedTex);
        Release(ref _dsv);
        Release(ref _depthTex);
        Release(ref _msaaRtv);
        Release(ref _msaaColor);
        _targetWidth = 0;
        _targetHeight = 0;
    }

    // ============================================================================================
    // 内部数据结构
    // ============================================================================================

    [StructLayout(LayoutKind.Sequential)]
    private struct MeshVertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 Uv;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LineVertex
    {
        public Vector3 A;
        public Vector3 B;
        public Vector4 Color;
        public Vector4 Corner; // x = 侧边 ±1，y = 沿线参数 0/1，z = 半线宽 px，w = 柔光晕标志
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameConstants
    {
        public Matrix4x4 ViewProj;
        public Vector4 CameraPos;
        public Vector4 Viewport;
        public Vector4 Background;
        public Vector4 RayParams;
        public Vector4 SelectionColor;
        public Vector4 TableInfo;
        public Vector4 TableTop;
        public Vector4 TableEdge;
        public Vector4 TableHole;
        public Vector4 GlowParams;
        public Vector4 GlowColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MeshConstants
    {
        public Vector4 BaseColor;
        public Vector4 Material;
        public Vector4 Extra;
        public Vector4 Pad;
    }

    /// <summary>网格缓存键：以底层数组引用识别“同一份几何”，重建 RenderScene 但复用数组时不重传顶点。</summary>
    private readonly record struct MeshKey(
        Vector3[] Positions,
        Vector3[] Normals,
        uint[] Indices,
        Vector2[]? Uvs,
        PatternBitmap? Texture,
        bool IsBody,
        MaterialSpec Material,
        string Tag);

    private sealed class GpuMesh
    {
        public required MeshKey Key;
        public ID3D11Buffer VertexBuffer = null!;
        public ID3D11Buffer IndexBuffer = null!;
        public int IndexCount;
        public int VertexCount;
        public MaterialSpec Material;
        public Vector3 Centroid;
        public ID3D11Texture2D Texture = null!;
        public ID3D11ShaderResourceView TextureView = null!;
        public long LastUsed;
        public bool IsTransparent;
        public bool Empty;
    }

    // ============================================================================================
    // 颜色工具
    // ============================================================================================

    /// <summary>sRGB 0..1 → 线性 0..1（IEC 61966-2-1 分段曲线）。</summary>
    internal static float SrgbToLinear(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
    }

    internal static Vector3 ToLinear(SceneColor c) => new(SrgbToLinear(c.R), SrgbToLinear(c.G), SrgbToLinear(c.B));

    internal static Vector4 LinearWithAlpha(SceneColor c, float alpha)
    {
        var lin = ToLinear(c);
        return new Vector4(lin.X, lin.Y, lin.Z, alpha);
    }

    private static Vector4 PaletteLinear(string name, bool dark) => LinearWithAlpha(ScenePalette.Get(name, dark), 1f);

    // ============================================================================================
    // 渲染目标
    // ============================================================================================

    private void EnsureTargets(int width, int height)
    {
        if (_targetWidth == width && _targetHeight == height && _resolvedTex is not null && _stagingTex is not null)
            return;

        ReleaseTargets();

        uint w = (uint)width, h = (uint)height;
        uint samples = _sampleCount;

        // 解析后的非 MSAA 目标（sRGB 格式：硬件在写入时把着色器输出的线性色编码为 sRGB）
        var resolvedDesc = new Texture2DDescription(Format.B8G8R8A8_UNorm_SRgb, w, h, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None, 1, 0);
        _resolvedTex = Track(_device.CreateTexture2D(resolvedDesc));
        _resolvedRtv = Track(_device.CreateRenderTargetView(_resolvedTex));
        _resolvedSrv = Track(_device.CreateShaderResourceView(_resolvedTex));

        if (samples > 1)
        {
            var colorDesc = new Texture2DDescription(Format.B8G8R8A8_UNorm_SRgb, w, h, 1, 1, BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None, samples, 0);
            _msaaColor = Track(_device.CreateTexture2D(colorDesc));
            _msaaRtv = Track(_device.CreateRenderTargetView(_msaaColor));
        }

        var depthDesc = new Texture2DDescription(Format.D24_UNorm_S8_UInt, w, h, 1, 1, BindFlags.DepthStencil, ResourceUsage.Default, CpuAccessFlags.None, samples, 0);
        _depthTex = Track(_device.CreateTexture2D(depthDesc));
        _dsv = Track(_device.CreateDepthStencilView(_depthTex));

        var stagingDesc = new Texture2DDescription(Format.B8G8R8A8_UNorm_SRgb, w, h, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read, 1, 0);
        _stagingTex = Track(_device.CreateTexture2D(stagingDesc));

        // 选中辉光：全分辨率掩膜目标（A = 掩膜 / 模糊结果，B = 模糊中转 / 清晰掩膜）。
        // 用全分辨率是为了让光晕内缘贴着真实的物体轮廓，不出现半分辨率掩膜的锯齿点。
        _glowWidth = Math.Max(1, width);
        _glowHeight = Math.Max(1, height);
        var glowDesc = new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)_glowWidth, (uint)_glowHeight, 1, 1,
            BindFlags.RenderTarget | BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None, 1, 0);
        _glowTexA = Track(_device.CreateTexture2D(glowDesc));
        _glowRtvA = Track(_device.CreateRenderTargetView(_glowTexA));
        _glowSrvA = Track(_device.CreateShaderResourceView(_glowTexA));
        _glowTexB = Track(_device.CreateTexture2D(glowDesc));
        _glowRtvB = Track(_device.CreateRenderTargetView(_glowTexB));
        _glowSrvB = Track(_device.CreateShaderResourceView(_glowTexB));

        _targetWidth = width;
        _targetHeight = height;
        _targetResizes++;
    }

    // ============================================================================================
    // 网格缓存（增量更新）
    // ============================================================================================

    private void SyncMeshes(RenderScene scene)
    {
        long gen = ++_frameGeneration;
        _frameMeshes.Clear();
        var meshes = scene.Meshes;
        for (int i = 0; i < meshes.Count; i++)
        {
            var mesh = meshes[i];
            if (mesh is null) continue;
            var key = new MeshKey(mesh.Positions, mesh.Normals, mesh.Indices, mesh.Uvs, mesh.Texture, mesh.IsBody, mesh.Material, mesh.Tag ?? string.Empty);
            if (!_meshCache.TryGetValue(key, out var gm))
            {
                gm = CreateGpuMesh(key);
                _meshCache[key] = gm;
            }
            gm.LastUsed = gen;
            _frameMeshes.Add(gm);
        }

        // 释放当前场景不再引用的旧网格（RenderScene 重建后的增量收敛）
        if (_meshCache.Count > _frameMeshes.Count)
        {
            _staleKeys.Clear();
            foreach (var kv in _meshCache)
                if (kv.Value.LastUsed != gen) _staleKeys.Add(kv.Key);
            for (int i = 0; i < _staleKeys.Count; i++)
            {
                if (_meshCache.Remove(_staleKeys[i], out var stale)) DisposeGpuMesh(stale);
            }
            _staleKeys.Clear();
        }
    }

    private GpuMesh CreateGpuMesh(MeshKey key)
    {
        var positions = key.Positions;
        var normals = key.Normals;
        var indices = key.Indices;
        int vertexCount = positions.Length;

        var vertices = new MeshVertex[vertexCount];
        bool normalsOk = normals.Length >= vertexCount;
        if (!normalsOk)
            Trace.TraceWarning($"[OpticalBench.Render] 网格 '{key.Tag}' 的法线数量不足（{normals.Length} < {vertexCount}），缺失部分按 +Z 处理。");
        bool hasUvs = key.Uvs is not null && key.Uvs.Length >= vertexCount;
        for (int i = 0; i < vertexCount; i++)
        {
            vertices[i] = new MeshVertex
            {
                Position = positions[i],
                Normal = normalsOk ? normals[i] : Vector3.UnitZ,
                Uv = hasUvs ? key.Uvs![i] : Vector2.Zero,
            };
        }

        var gm = new GpuMesh
        {
            Key = key,
            Material = key.Material,
            VertexCount = vertexCount,
            IndexCount = indices.Length,
            Empty = vertexCount == 0 || indices.Length == 0,
            // 光束体积（Beam）一律走透明通道（不写深度、独立混合），即使不透明度为 1；
            // 其余网格保持原规则：不透明度 < 1 的（玻璃、分束镜）走透明通道。
            IsTransparent = key.Material.Kind == MaterialKind.Beam || key.Material.Opacity < 0.999f,
        };

        // 包围盒中心（透明网格排序用）
        if (vertexCount > 0)
        {
            Vector3 min = positions[0], max = positions[0];
            for (int i = 1; i < vertexCount; i++)
            {
                min = Vector3.Min(min, positions[i]);
                max = Vector3.Max(max, positions[i]);
            }
            gm.Centroid = (min + max) * 0.5f;
        }

        if (!gm.Empty)
        {
            gm.VertexBuffer = Track(_device.CreateBuffer(vertices, BindFlags.VertexBuffer));
            gm.IndexBuffer = Track(_device.CreateBuffer(indices, BindFlags.IndexBuffer));
            _vbUploads++;
            _ibUploads++;
            _meshUploads++;
        }

        // 可选灰度贴图：必须同时提供 UV；缺失时只警告一次并按无贴图处理
        var bitmap = key.Texture;
        if (bitmap is not null)
        {
            if (key.Uvs is null || key.Uvs.Length < vertexCount)
            {
                Trace.TraceWarning($"[OpticalBench.Render] 网格 '{key.Tag}' 提供了 Texture 但 Uvs 为空或长度不足，已按无贴图处理。");
            }
            else if (bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.Data is null || bitmap.Data.Length < bitmap.Width * bitmap.Height)
            {
                Trace.TraceWarning($"[OpticalBench.Render] 网格 '{key.Tag}' 的贴图数据无效（{bitmap.Width}×{bitmap.Height}），已按无贴图处理。");
            }
            else
            {
                UploadTexture(gm, bitmap);
            }
        }

        return gm;
    }

    private unsafe void UploadTexture(GpuMesh gm, PatternBitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height;
        var desc = new Texture2DDescription(Format.R8_UNorm, (uint)w, (uint)h, 1, 1, BindFlags.ShaderResource, ResourceUsage.Default, CpuAccessFlags.None, 1, 0);
        fixed (byte* p = bitmap.Data)
        {
            var init = new SubresourceData((IntPtr)p, (uint)w, (uint)(w * h));
            gm.Texture = Track(_device.CreateTexture2D(desc, init));
        }
        gm.TextureView = Track(_device.CreateShaderResourceView(gm.Texture));
        _textureUploads++;
    }

    private void DisposeGpuMesh(GpuMesh gm)
    {
        Release(ref gm.TextureView);
        Release(ref gm.Texture);
        Release(ref gm.IndexBuffer);
        Release(ref gm.VertexBuffer);
    }

    // ============================================================================================
    // 台面几何（程序化，仅在 TableSpec 变化时重建）
    // ============================================================================================

    private void EnsureTable(TableSpec spec)
    {
        if (_tableSpec is not null && _tableSpec.Equals(spec) && _tableVB is not null) return;

        float hx = MathF.Max(spec.SizeX, 1f) * 0.5f;
        float hy = MathF.Max(spec.SizeY, 1f) * 0.5f;
        float thick = MathF.Max(spec.Thickness, 0.05f);
        float bevel = MathF.Min(TableBevel, MathF.Min(thick * 0.45f, MathF.Min(hx, hy) * 0.2f));
        float ix = hx - bevel, iy = hy - bevel;

        var verts = new List<MeshVertex>(256);
        var idx = new List<uint>(384);

        // 1) 顶面：一块矩形，孔阵由像素着色器按世界坐标程序化绘制
        AddQuad(verts, idx,
            new Vector3(-ix, -iy, 0f), new Vector3(-ix, iy, 0f), new Vector3(ix, iy, 0f), new Vector3(ix, -iy, 0f),
            Vector3.UnitZ);
        int topIndexCount = idx.Count;

        // 2) 四周倒角（45° 斜面，法线向外向上）
        float inv = 1f / MathF.Sqrt(2f);
        // +X / -X / +Y / -Y
        AddQuad(verts, idx,
            new Vector3(ix, -iy, -bevel), new Vector3(ix, iy, -bevel), new Vector3(hx, hy, -bevel), new Vector3(hx, -hy, -bevel),
            new Vector3(inv, 0f, inv));
        AddQuad(verts, idx,
            new Vector3(-ix, -iy, -bevel), new Vector3(-ix, iy, -bevel), new Vector3(-hx, hy, -bevel), new Vector3(-hx, -hy, -bevel),
            new Vector3(-inv, 0f, inv));
        AddQuad(verts, idx,
            new Vector3(-ix, iy, -bevel), new Vector3(ix, iy, -bevel), new Vector3(hx, hy, -bevel), new Vector3(-hx, hy, -bevel),
            new Vector3(0f, inv, inv));
        AddQuad(verts, idx,
            new Vector3(-ix, -iy, -bevel), new Vector3(ix, -iy, -bevel), new Vector3(hx, -hy, -bevel), new Vector3(-hx, -hy, -bevel),
            new Vector3(0f, -inv, inv));

        // 3) 四个竖直侧面
        AddQuad(verts, idx,
            new Vector3(hx, -hy, -bevel), new Vector3(hx, hy, -bevel), new Vector3(hx, hy, -thick), new Vector3(hx, -hy, -thick),
            Vector3.UnitX);
        AddQuad(verts, idx,
            new Vector3(-hx, -hy, -bevel), new Vector3(-hx, hy, -bevel), new Vector3(-hx, hy, -thick), new Vector3(-hx, -hy, -thick),
            -Vector3.UnitX);
        AddQuad(verts, idx,
            new Vector3(-hx, hy, -bevel), new Vector3(hx, hy, -bevel), new Vector3(hx, hy, -thick), new Vector3(-hx, hy, -thick),
            Vector3.UnitY);
        AddQuad(verts, idx,
            new Vector3(-hx, -hy, -bevel), new Vector3(hx, -hy, -bevel), new Vector3(hx, -hy, -thick), new Vector3(-hx, -hy, -thick),
            -Vector3.UnitY);

        // 4) 底面
        AddQuad(verts, idx,
            new Vector3(-hx, -hy, -thick), new Vector3(-hx, hy, -thick), new Vector3(hx, hy, -thick), new Vector3(hx, -hy, -thick),
            -Vector3.UnitZ);

        // 5) 视觉下沉：结构件底面与台面顶面共面会深度打架（z-fighting）。
        //    模型包里所有底座类模型的 min z 都 ≈ 0（PB1 -0.002、BE1 0.001、CF125C -0.004、
        //    PH 系列 0.000/-0.001/0.005、TR 接杆 0.000、DT12XY 0.001、RP005 -0.000），
        //    而台面顶面正好在 z = 0，两者共面 → 条纹状闪烁。
        //    这里只把台面**渲染**下沉 0.05 mm，不改任何物理量，也不改拾取用的台面盒（z = 0）。
        const float TableVisualDrop = 0.05f;
        for (int i = 0; i < verts.Count; i++)
        {
            var v = verts[i];
            v.Position = new Vector3(v.Position.X, v.Position.Y, v.Position.Z - TableVisualDrop);
            verts[i] = v;
        }

#pragma warning disable CS8601
        Release(ref _tableVB);
        Release(ref _tableIB);
#pragma warning restore CS8601
        _tableVB = Track(_device.CreateBuffer(verts.ToArray(), BindFlags.VertexBuffer));
        _tableIB = Track(_device.CreateBuffer(idx.ToArray(), BindFlags.IndexBuffer));
        _tableTopIndexCount = topIndexCount;
        _tableEdgeIndexCount = idx.Count - topIndexCount;
        _tableSpec = spec;
        _tableUploads++;
    }

    private static void AddQuad(List<MeshVertex> verts, List<uint> idx, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 normal)
    {
        uint b = (uint)verts.Count;
        verts.Add(new MeshVertex { Position = p0, Normal = normal });
        verts.Add(new MeshVertex { Position = p1, Normal = normal });
        verts.Add(new MeshVertex { Position = p2, Normal = normal });
        verts.Add(new MeshVertex { Position = p3, Normal = normal });
        idx.Add(b); idx.Add(b + 1); idx.Add(b + 2);
        idx.Add(b); idx.Add(b + 2); idx.Add(b + 3);
    }

    // ============================================================================================
    // 线条缓冲（光线 + 台面光环 + 选中线框）
    // ============================================================================================

    private void EnsureLineCapacity(int quads)
    {
        if (_lineVB is not null && quads <= _lineQuadCapacity) return;
#pragma warning disable CS8601
        Release(ref _lineVB);
        Release(ref _lineIB);
#pragma warning restore CS8601
        int cap = Math.Max(quads, 1024);
        int pow = 1;
        while (pow < cap) pow <<= 1;
        _lineQuadCapacity = pow;

        var vbDesc = new BufferDescription((uint)(pow * 4 * LineVertexStride), BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write);
        _lineVB = Track(_device.CreateBuffer(vbDesc));

        var indices = new uint[pow * 6];
        for (int q = 0; q < pow; q++)
        {
            uint b = (uint)(q * 4);
            int o = q * 6;
            indices[o] = b;
            indices[o + 1] = b + 1;
            indices[o + 2] = b + 2;
            indices[o + 3] = b + 2;
            indices[o + 4] = b + 1;
            indices[o + 5] = b + 3;
        }
        _lineIB = Track(_device.CreateBuffer(indices, BindFlags.IndexBuffer));
    }

    private void AddLine(Vector3 a, Vector3 b, Vector4 premulColor, float halfWidthPx, bool soft = false)
    {
        float softFlag = soft ? 1f : 0f;
        _lineVertices.Add(new LineVertex { A = a, B = b, Color = premulColor, Corner = new Vector4(-1f, 0f, halfWidthPx, softFlag) });
        _lineVertices.Add(new LineVertex { A = a, B = b, Color = premulColor, Corner = new Vector4(1f, 0f, halfWidthPx, softFlag) });
        _lineVertices.Add(new LineVertex { A = a, B = b, Color = premulColor, Corner = new Vector4(-1f, 1f, halfWidthPx, softFlag) });
        _lineVertices.Add(new LineVertex { A = a, B = b, Color = premulColor, Corner = new Vector4(1f, 1f, halfWidthPx, softFlag) });
    }

    /// <summary>
    /// 构建本帧的全部线条四边形并上传到动态顶点缓冲。返回 (光线段数, 光环段数, 线框段数)。
    /// </summary>
    private unsafe (int Rays, int Rings, int Outlines) BuildLines(RenderScene scene, float dpr)
    {
        _lineVertices.Clear();
        int raySegs = 0, ringSegs = 0, outlineSegs = 0;

        float rayHalf = 0.5f * RayWidthCss * dpr;
        float glowHalf = 0.5f * RayGlowWidthCss * dpr;
        float outlineHalf = 0.5f * OutlineWidthCss * dpr;

        // 1) 光线：实线（不透明度 I^0.6，下限 0.08）+ 同色柔光晕（更宽、不透明度 ≈ 0.16 × 强度）。
        //    先写全部光晕四边形，再写全部实线四边形：同一次 DrawIndexed 中光晕总在实线下方，
        //    深度测试/深度写与实线完全一致（会被结构件遮挡）。
        _rayDraws.Clear();
        var rays = scene.Rays;
        for (int i = 0; i < rays.Count; i++)
        {
            var ray = rays[i];
            if (ray.IsEmission ? !scene.ShowEmissionRays : !scene.ShowIncidentRays) continue;
            float intensity = ray.Intensity;
            if (!(intensity >= RayIntensityCutoff)) continue; // 强度 < 1e-3（或 NaN）不绘制
            _rayDraws.Add(new RayLineDraw(ray.A, ray.B, ToLinear(ray.Color), MathF.Min(intensity, 1f)));
        }
        raySegs = _rayDraws.Count;
        for (int i = 0; i < raySegs; i++)
        {
            var r = _rayDraws[i];
            float glowAlpha = MathF.Min(1f, RayGlowOpacity * r.Intensity);
            AddLine(r.A, r.B, new Vector4(r.LinearRgb * glowAlpha, glowAlpha), glowHalf, soft: true);
        }
        for (int i = 0; i < raySegs; i++)
        {
            var r = _rayDraws[i];
            float alpha = MathF.Min(1f, MathF.Max(RayOpacityFloor, MathF.Pow(r.Intensity, 0.6f)));
            AddLine(r.A, r.B, new Vector4(r.LinearRgb * alpha, alpha), rayHalf);
        }

        // 2) 台面光环与选中线框：一律用 SelectionOutline 色、粗线
        var sel = LinearWithAlpha(ScenePalette.Get("SelectionOutline", _isDark), 1f);

        var rings = scene.Rings;
        for (int i = 0; i < rings.Count; i++)
        {
            var ring = rings[i];
            if (!(ring.Radius > 0f)) continue;
            float step = MathF.Tau / RingSegments;
            for (int s = 0; s < RingSegments; s++)
            {
                float a0 = s * step, a1 = (s + 1) * step;
                var p0 = new Vector3(ring.Center.X + MathF.Cos(a0) * ring.Radius, ring.Center.Y + MathF.Sin(a0) * ring.Radius, ring.Center.Z);
                var p1 = new Vector3(ring.Center.X + MathF.Cos(a1) * ring.Radius, ring.Center.Y + MathF.Sin(a1) * ring.Radius, ring.Center.Z);
                AddLine(p0, p1, sel, outlineHalf);
                ringSegs++;
            }
        }

        var outlines = scene.Outlines;
        for (int i = 0; i < outlines.Count; i++)
        {
            var seg = outlines[i];
            AddLine(seg.A, seg.B, sel, outlineHalf);
            outlineSegs++;
        }

        int quads = raySegs * 2 + ringSegs + outlineSegs;
        if (quads > 0)
        {
            EnsureLineCapacity(quads);
            var mapped = _context.Map(_lineVB!, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
            try
            {
                var dst = new Span<LineVertex>((void*)mapped.DataPointer, _lineVertices.Count);
                CollectionsMarshal.AsSpan(_lineVertices).CopyTo(dst);
            }
            finally
            {
                _context.Unmap(_lineVB!);
            }
        }
        return (raySegs, ringSegs, outlineSegs);
    }

    // ============================================================================================
    // 常量缓冲
    // ============================================================================================

    private unsafe void WriteMeshConstants(in MeshConstants mc)
    {
        var mapped = _context.Map(_meshCB, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            Unsafe.Write((void*)mapped.DataPointer, mc);
        }
        finally
        {
            _context.Unmap(_meshCB);
        }
    }

    private void WriteMeshConstants(MaterialSpec mat, bool hasTexture)
    {
        var mc = new MeshConstants
        {
            BaseColor = new Vector4(ToLinear(mat.BaseColor), mat.Opacity),
            Material = new Vector4((float)mat.Kind, mat.Opacity, mat.Roughness, mat.Metallic),
            Extra = new Vector4(mat.Emissive, hasTexture ? 1f : 0f, 0f, 0f),
            Pad = Vector4.Zero,
        };
        WriteMeshConstants(in mc);
    }

    private void WriteTableConstants(int kind)
    {
        var mc = new MeshConstants
        {
            BaseColor = kind == TableTopKind ? PaletteLinear("TableTop", _isDark) : PaletteLinear("TableEdge", _isDark),
            Material = new Vector4(kind, 1f, 0.85f, 0f),
            Extra = Vector4.Zero,
            Pad = Vector4.Zero,
        };
        WriteMeshConstants(in mc);
    }

    private void WriteFrameConstants(CameraState cam, int width, int height, float dpr, TableSpec table)
    {
        var fc = new FrameConstants
        {
            ViewProj = CameraMath.BuildViewProjection(cam, (float)width / height),
            CameraPos = new Vector4(CameraMath.EyePosition(cam), (float)width / height),
            Viewport = new Vector4(width, height, dpr, 1f),
            Background = PaletteLinear("ViewportBackground", _isDark),
            RayParams = new Vector4(0.5f * RayWidthCss * dpr, 0.5f * OutlineWidthCss * dpr, _isDark ? 1f : 0f, 0f),
            SelectionColor = PaletteLinear("SelectionOutline", _isDark),
            TableInfo = new Vector4(table.SizeX * 0.5f, table.SizeY * 0.5f, MathF.Max(table.HolePitch, 0.001f), MathF.Max(table.HoleDiameter, 0.01f)),
            TableTop = PaletteLinear("TableTop", _isDark),
            TableEdge = PaletteLinear("TableEdge", _isDark),
            TableHole = PaletteLinear("TableHole", _isDark),
            GlowParams = new Vector4(_glowWidth > 0 ? 1f / _glowWidth : 0f, _glowHeight > 0 ? 1f / _glowHeight : 0f,
                _isDark ? 1.7f : 2.6f, 0f),
            GlowColor = PaletteLinear("SelectionOutline", _isDark),
        };
        _frameConstants = fc;
        WriteFrameBuffer(in fc);
    }

    /// <summary>把帧常量整块写进 b0（动态常量缓冲用 Map(WriteDiscard) 写入；UpdateSubresource 对 Dynamic 缓冲不可靠）。</summary>
    private unsafe void WriteFrameBuffer(in FrameConstants fc)
    {
        var copy = fc;
        var mapped = _context.Map(_frameCB, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            unsafe
            {
                Unsafe.Write((void*)mapped.DataPointer, copy);
            }
        }
        finally
        {
            _context.Unmap(_frameCB);
        }
    }

    // ============================================================================================
    // 渲染主流程
    // ============================================================================================

    /// <summary>
    /// 离屏渲染一帧，返回 BGRA 字节（首行顶部、紧凑 stride = width × 4）与尺寸。
    /// </summary>
    /// <param name="scene">场景数据</param>
    /// <param name="cam">相机</param>
    /// <param name="width">像素宽</param>
    /// <param name="height">像素高</param>
    /// <param name="dpr">设备像素比：线宽 = 1.6 CSS px × dpr；离屏默认 1</param>
    public RenderImage RenderToImage(RenderScene scene, CameraState cam, int width, int height, float dpr = 1f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(cam);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (!(dpr > 0f) || float.IsInfinity(dpr)) dpr = 1f;

        RenderFrameCore(scene, cam, width, height, dpr);

        var ctx = _context;
        ctx.CopyResource(_stagingTex!, _resolvedTex!);
        var mapped = ctx.Map(_stagingTex!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowBytes = width * 4;
            var pixels = new byte[rowBytes * height];
            unsafe
            {
                byte* src = (byte*)mapped.DataPointer;
                fixed (byte* dst = pixels)
                {
                    for (int y = 0; y < height; y++)
                        Buffer.MemoryCopy(src + (long)y * mapped.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
                }
            }
            return new RenderImage(pixels, width, height, rowBytes);
        }
        finally
        {
            ctx.Unmap(_stagingTex!, 0);
        }
    }

    /// <summary>
    /// 把最近一次渲染的解析结果呈现到交换链后备缓冲并 Present（供 <see cref="RendererHost"/> 调用）。
    /// 交换链后备缓冲是 UNORM（flip 模型不接受 sRGB 交换链格式），所以用一个全屏 pass 把 sRGB 解析纹理
    /// 重新编码为 sRGB 写入后备缓冲，避免跨格式 CopyResource。
    /// </summary>
    internal Result PresentToSwapChain(IDXGISwapChain1 swapChain)
    {
        ArgumentNullException.ThrowIfNull(swapChain);
        using var backBuffer = swapChain.GetBuffer<ID3D11Texture2D>(0);
        using var backBufferRtv = _device.CreateRenderTargetView(backBuffer);

        var ctx = _context;
        ctx.OMSetRenderTargets(backBufferRtv, null);
        ctx.RSSetViewport(0, 0, _targetWidth, _targetHeight, 0f, 1f);
        ctx.RSSetState(_rsNoCull);
        ctx.OMSetBlendState(_bsOpaque);
        ctx.OMSetDepthStencilState(_dsDepthOff, 0);
        ctx.IASetInputLayout(null!);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_blitVS);
        ctx.PSSetShader(_blitPS);
        ctx.PSSetShaderResource(1, _resolvedSrv);
        ctx.PSSetSampler(1, _samplerLinear);
        ctx.Draw(3, 0);
        ctx.ClearState();

        return swapChain.Present(1, PresentFlags.None);
    }

    /// <summary>核心渲染：不涉及读回或呈现；结束后解析到 <see cref="ResolvedTexture"/>。</summary>
    internal void RenderFrameCore(RenderScene scene, CameraState cam, int width, int height, float dpr)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Renderer));
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(cam);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));

        _aspect = (float)width / height;
        _lastWidth = width;
        _lastHeight = height;

        EnsureTargets(width, height);
        SyncMeshes(scene);
        EnsureTable(scene.Table);
        WriteFrameConstants(cam, width, height, dpr, scene.Table);
        var (raySegs, ringSegs, outlineSegs) = BuildLines(scene, dpr);

        var ctx = _context;
        var renderRtv = _sampleCount > 1 ? _msaaRtv! : _resolvedRtv!;
        var eye = CameraMath.EyePosition(cam);

        // ---- 1) 背景（全屏三角形，深度关闭） ----
        ctx.OMSetRenderTargets(renderRtv, _dsv!);
        ctx.RSSetViewport(0, 0, width, height, 0f, 1f);
        ctx.ClearDepthStencilView(_dsv!, DepthStencilClearFlags.Depth, 1f, 0);
        ctx.RSSetState(_rsNoCull);
        ctx.OMSetBlendState(_bsOpaque);
        ctx.OMSetDepthStencilState(_dsDepthOff, 0);
        ctx.IASetInputLayout(null!);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_backdropVS);
        ctx.PSSetShader(_backdropPS);
        ctx.VSSetConstantBuffer(0, _frameCB);
        ctx.PSSetConstantBuffer(0, _frameCB);
        ctx.Draw(3, 0);

        // ---- 2) 不透明通道：写深度 ----
        _opaqueScratch.Clear();
        _transparentScratch.Clear();
        for (int i = 0; i < _frameMeshes.Count; i++)
        {
            var gm = _frameMeshes[i];
            if (gm.Empty) continue;
            if (gm.IsTransparent) _transparentScratch.Add(gm);
            else _opaqueScratch.Add(gm);
        }

        ctx.IASetInputLayout(_meshLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_meshVS);
        ctx.PSSetShader(_meshPS);
        ctx.VSSetConstantBuffer(0, _frameCB);
        ctx.PSSetConstantBuffer(0, _frameCB);
        ctx.PSSetConstantBuffer(1, _meshCB);
        ctx.PSSetSampler(0, _samplerLinear);
        ctx.OMSetDepthStencilState(_dsDepthWrite, 0);
        ctx.OMSetBlendState(_bsOpaque);

        // 2a) 不透明网格（背面剔除，顺时针为正面）
        ctx.RSSetState(_rsBackCull);
        for (int i = 0; i < _opaqueScratch.Count; i++)
            DrawMesh(_opaqueScratch[i]);

        // 2b) 台面：顶面程序化孔阵 + 侧边/倒角（不剔除，法线显式给出）
        ctx.RSSetState(_rsNoCull);
        if (_tableVB is not null && _tableIB is not null)
        {
            ctx.IASetVertexBuffer(0, _tableVB, MeshVertexStride, 0);
            ctx.IASetIndexBuffer(_tableIB, Format.R32_UInt, 0);
            ctx.PSUnsetShaderResource(0);
            if (_tableTopIndexCount > 0)
            {
                WriteTableConstants(TableTopKind);
                ctx.DrawIndexed((uint)_tableTopIndexCount, 0, 0);
            }
            if (_tableEdgeIndexCount > 0)
            {
                WriteTableConstants(TableEdgeKind);
                ctx.DrawIndexed((uint)_tableEdgeIndexCount, (uint)_tableTopIndexCount, 0);
            }
        }

        // ---- 3) 透明通道：按质心距离从远到近排序（玻璃与光束体积一起排），深度测试开、不写深度 ----
        // 每个网格按材质选择混合：光束体积与光线一致（深色 One/One 加法、浅色 One/InvSrcAlpha 预乘普通混合），
        // 其余透明网格（玻璃）保持直通 alpha（SrcAlpha/InvSrcAlpha）。着色器里 Beam 输出预乘 alpha。
        if (_transparentScratch.Count > 0)
        {
            _transparentScratch.Sort((a, b) =>
                Vector3.DistanceSquared(eye, b.Centroid).CompareTo(Vector3.DistanceSquared(eye, a.Centroid)));

            ctx.IASetInputLayout(_meshLayout);
            ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            ctx.VSSetShader(_meshVS);
            ctx.PSSetShader(_meshPS);
            ctx.VSSetConstantBuffer(0, _frameCB);
            ctx.PSSetConstantBuffer(0, _frameCB);
            ctx.PSSetConstantBuffer(1, _meshCB);
            ctx.PSSetSampler(0, _samplerLinear);
            ctx.RSSetState(_rsBackCull);
            ctx.OMSetDepthStencilState(_dsDepthRead, 0);
            for (int i = 0; i < _transparentScratch.Count; i++)
            {
                var gm = _transparentScratch[i];
                bool isBeam = gm.Material.Kind == MaterialKind.Beam;
                // 光束体积不做背面剔除：背面 N·V < 0 → saturate 后 α = 0，本身不贡献任何亮度；
                // 不剔除可容忍体积包络放样绕序与实体网格相反的情况（玻璃等其余透明网格仍背面剔除）。
                ctx.RSSetState(isBeam ? _rsNoCull : _rsBackCull);
                ctx.OMSetBlendState(isBeam ? (_isDark ? _bsAdditive : _bsPremul) : _bsAlpha);
                DrawMesh(gm);
            }
        }

        // ---- 4) 光线：屏幕空间粗线，在透明通道之后绘制，深度测试开、深度写关 ----
        // 光线只依赖不透明通道写入的深度缓冲做遮挡判断；移到透明通道之后，
        // 浅色主题下光线在玻璃 / 光束前方时不会被半透明层压暗，不透明物体的遮挡关系不变。
        if (raySegs > 0 && _lineVB is not null && _lineIB is not null)
        {
            BindLinePipeline(ctx, _dsDepthRead, _isDark ? _bsAdditive : _bsPremul);
            // 光线：每段 2 个四边形（柔光晕 + 实线），先光晕后实线
            ctx.DrawIndexed((uint)(raySegs * 2 * 6), 0, 0);
        }

        // ---- 5) 选中高亮：台面光环 + 线框，深度测试关闭，始终可见 ----
        int overlaySegs = ringSegs + outlineSegs;
        if (overlaySegs > 0 && _lineVB is not null && _lineIB is not null)
        {
            BindLinePipeline(ctx, _dsDepthOff, _bsPremul);
            ctx.DrawIndexed((uint)(overlaySegs * 6), (uint)(raySegs * 2 * 6), 0);
        }

        // 解绑全部状态，避免上下文继续持有已释放资源的引用
        ctx.ClearState();

        // ---- 6) MSAA 解析 ----
        if (_sampleCount > 1)
            ctx.ResolveSubresource(_resolvedTex!, 0, _msaaColor!, 0, Format.B8G8R8A8_UNorm_SRgb);

        // ---- 7) 选中 / 目标高亮辉光（叠到已解析画面上）----
        RenderGlow(scene, width, height);

        // ---- 统计 ----
        _framesRendered++;
        _lastOpaque = _opaqueScratch.Count;
        _lastTransparent = _transparentScratch.Count;
        _lastRays = raySegs;
        _lastRings = ringSegs;
        _lastOutlines = outlineSegs;
    }

    // ============================================================================================
    // 选中 / 目标高亮：辉光
    // ============================================================================================

    /// <summary>
    /// 给选中的实体（以及拖动装配时的目标）加辉光：把它自己的网格以纯白画进 1/2 分辨率掩膜 →
    /// 两轮可分离高斯模糊 → 以 SelectionOutline 色加色叠回已解析画面。
    /// 取代原来的「特征边红线框 + 台面红圈」。
    /// </summary>
    private void RenderGlow(RenderScene scene, int width, int height)
    {
        string? selected = scene.SelectedTag;
        string? highlight = scene.HighlightTag;
        if (string.IsNullOrEmpty(selected) && string.IsNullOrEmpty(highlight)) return;
        if (_glowTexA is null || _glowWidth <= 0) return;

        _glowScratch.Clear();
        for (int i = 0; i < _frameMeshes.Count; i++)
        {
            var gm = _frameMeshes[i];
            if (gm.Empty) continue;
            string tag = gm.Key.Tag;
            if ((!string.IsNullOrEmpty(selected) && string.Equals(tag, selected, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(highlight) && string.Equals(tag, highlight, StringComparison.Ordinal)))
                _glowScratch.Add(gm);
        }
        if (_glowScratch.Count == 0) return;

        var ctx = _context;

        // 掩膜绘制：选中的网格 → 纯白（无光照、无深度、背面也画）
        void DrawMask(ID3D11RenderTargetView target)
        {
            ctx.OMSetRenderTargets(target, null);
            ctx.ClearRenderTargetView(target, new Color4(0f, 0f, 0f, 1f));
            ctx.RSSetViewport(0, 0, _glowWidth, _glowHeight, 0f, 1f);
            ctx.RSSetState(_rsNoCull);
            ctx.OMSetBlendState(_bsOpaque);
            ctx.OMSetDepthStencilState(_dsDepthOff, 0);
            ctx.IASetInputLayout(_meshLayout);
            ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            ctx.VSSetShader(_meshVS);
            ctx.PSSetShader(_glowMaskPS);
            ctx.VSSetConstantBuffer(0, _frameCB);
            for (int i = 0; i < _glowScratch.Count; i++)
            {
                var gm = _glowScratch[i];
                ctx.IASetVertexBuffer(0, gm.VertexBuffer, MeshVertexStride, 0);
                ctx.IASetIndexBuffer(gm.IndexBuffer, Format.R32_UInt, 0);
                ctx.DrawIndexed((uint)gm.IndexCount, 0, 0);
            }
        }

        // 1) 掩膜进 A
        DrawMask(_glowRtvA!);

        // 2) 模糊：两轮（水平 + 竖直），A → B → A → B → A
        ctx.IASetInputLayout(null!);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_blitVS);
        ctx.PSSetShader(_glowBlurPS);
        ctx.VSSetConstantBuffer(0, _frameCB);
        ctx.PSSetConstantBuffer(0, _frameCB);
        ctx.PSSetSampler(2, _samplerLinear);

        float stepU = 1.6f / _glowWidth;   // 每步 1.6 px，三轮模糊 → 光晕外扩约 10 px
        float stepV = 1.6f / _glowHeight;
        BlurGlowPass(ctx, _glowSrvA!, _glowRtvB!, stepU, 0f);
        BlurGlowPass(ctx, _glowSrvB!, _glowRtvA!, 0f, stepV);
        BlurGlowPass(ctx, _glowSrvA!, _glowRtvB!, stepU, 0f);
        BlurGlowPass(ctx, _glowSrvB!, _glowRtvA!, 0f, stepV);
        BlurGlowPass(ctx, _glowSrvA!, _glowRtvB!, stepU, 0f);
        BlurGlowPass(ctx, _glowSrvB!, _glowRtvA!, 0f, stepV);

        // 3) 清晰掩膜留在 B（合成时用它把轮廓内扣掉，只留轮廓外的光晕）
        DrawMask(_glowRtvB!);

        // 4) 加色合成到已解析画面：t1 = 清晰掩膜，t2 = 模糊掩膜
        ctx.OMSetRenderTargets(_resolvedRtv, null);
        ctx.RSSetViewport(0, 0, width, height, 0f, 1f);
        ctx.RSSetState(_rsNoCull);
        ctx.OMSetBlendState(_bsAdditive);
        ctx.OMSetDepthStencilState(_dsDepthOff, 0);
        ctx.IASetInputLayout(null!);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_blitVS);
        ctx.PSSetShader(_glowCompositePS);
        ctx.VSSetConstantBuffer(0, _frameCB);
        ctx.PSSetConstantBuffer(0, _frameCB);
        ctx.PSSetShaderResource(1, _glowSrvB);
        ctx.PSSetSampler(1, _samplerLinear);
        ctx.PSSetShaderResource(2, _glowSrvA);
        ctx.PSSetSampler(2, _samplerLinear);
        ctx.Draw(3, 0);

        ctx.ClearState();
    }

    private void BlurGlowPass(ID3D11DeviceContext ctx, ID3D11ShaderResourceView source, ID3D11RenderTargetView target,
        float stepU, float stepV)
    {
        var fc = _frameConstants;
        fc.GlowParams = new Vector4(stepU, stepV, fc.GlowParams.Z, 0f);
        WriteFrameBuffer(in fc);

        ctx.OMSetRenderTargets(target, null);
        ctx.RSSetViewport(0, 0, _glowWidth, _glowHeight, 0f, 1f);
        ctx.PSSetShaderResource(2, source);
        ctx.Draw(3, 0);
    }

    private void BindLinePipeline(ID3D11DeviceContext ctx, ID3D11DepthStencilState depthState, ID3D11BlendState blendState)
    {
        ctx.IASetInputLayout(_lineLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_lineVS);
        ctx.PSSetShader(_linePS);
        ctx.VSSetConstantBuffer(0, _frameCB);
        ctx.PSSetConstantBuffer(0, _frameCB);
        ctx.RSSetState(_rsNoCull);
        ctx.OMSetDepthStencilState(depthState, 0);
        ctx.OMSetBlendState(blendState);
        ctx.IASetVertexBuffer(0, _lineVB!, LineVertexStride, 0);
        ctx.IASetIndexBuffer(_lineIB!, Format.R32_UInt, 0);
    }

    private void DrawMesh(GpuMesh gm)
    {
        if (gm.Empty || gm.VertexBuffer is null || gm.IndexBuffer is null) return;
        WriteMeshConstants(gm.Material, gm.TextureView is not null);
        _context.IASetVertexBuffer(0, gm.VertexBuffer, MeshVertexStride, 0);
        _context.IASetIndexBuffer(gm.IndexBuffer, Format.R32_UInt, 0);
        if (gm.TextureView is not null) _context.PSSetShaderResource(0, gm.TextureView);
        else _context.PSUnsetShaderResource(0);
        _context.DrawIndexed((uint)gm.IndexCount, 0, 0);
    }

    // ============================================================================================
    // 拾取
    // ============================================================================================

    /// <summary>按 <see cref="MeshPart.Positions"/> 数组引用缓存的世界坐标 AABB（位姿变化重建数组即自动失效）。</summary>
    private static readonly ConditionalWeakTable<Vector3[], MeshBounds> _pickBounds = new();

    private sealed class MeshBounds
    {
        public Vector3 Min;
        public Vector3 Max;
        public float Pad;
        /// <summary>顶点含非有限坐标时不做预筛，回退到逐三角形求交。</summary>
        public bool Valid;
    }

    /// <summary>
    /// 在最近一次渲染的视口比例下拾取：先用每块网格的世界坐标 AABB 预筛，再对命中的网格做射线-三角形求交（Möller–Trumbore），
    /// 返回最近命中部件的 <see cref="MeshPart.Tag"/>；命中台面或空白返回 null。
    /// <see cref="MeshPart.IsPickable"/> 为 false 的网格（如光束体积）不参与求交，不会挡住其后的元件。
    /// </summary>
    /// <param name="ndcX">NDC x：-1 左 … +1 右</param>
    /// <param name="ndcY">NDC y：-1 下 … +1 上（屏幕顶部为 +1）</param>
    public string? Pick(RenderScene scene, CameraState cam, float ndcX, float ndcY)
        => Pick(scene, cam, ndcX, ndcY, _aspect);

    /// <summary>
    /// 指定宽高比的拾取。<paramref name="aspect"/> = 视口像素宽 / 高。
    /// 台面（程序化几何）比最近网格更近时返回 null；Tag 为 <c>"table"</c> 的网格也视为不可拾取；
    /// <see cref="MeshPart.IsPickable"/> 为 false 的网格（光束体积）直接跳过。
    /// </summary>
    public static string? Pick(RenderScene scene, CameraState cam, float ndcX, float ndcY, float aspect)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(cam);
        var ray = CameraMath.ScreenRay(cam, ndcX, ndcY, aspect);
        var origin = ray.Origin;
        var dir = ray.Direction;

        float bestT = float.PositiveInfinity;
        string? bestTag = null;

        var meshes = scene.Meshes;
        for (int m = 0; m < meshes.Count; m++)
        {
            var mesh = meshes[m];
            if (mesh is null || mesh.Tag is null || !mesh.IsPickable) continue;
            var pos = mesh.Positions;
            var bounds = _pickBounds.GetValue(pos, static p => ComputeBounds(p));
            if (bounds.Valid && !IntersectAabb(origin, dir, bounds)) continue;
            var idx = mesh.Indices;
            for (int i = 0; i + 2 < idx.Length; i += 3)
            {
                uint ia = idx[i], ib = idx[i + 1], ic = idx[i + 2];
                if (ia >= pos.Length || ib >= pos.Length || ic >= pos.Length) continue;
                if (RayTriangle(origin, dir, pos[ia], pos[ib], pos[ic], out float t) && t < bestT)
                {
                    bestT = t;
                    bestTag = mesh.Tag;
                }
            }
        }

        // 台面遮挡判断：射线先撞到台面（盒子）则视为命中台面 → null
        float tableT = IntersectTable(ray, scene.Table);
        if (tableT < bestT - 1e-4f) return null;
        if (bestTag is "table") return null;
        return bestTag;
    }

    /// <summary>计算世界坐标 AABB；外扩量覆盖 RayTriangle 的重心/浮点容差，非有限坐标则标记不预筛。</summary>
    private static MeshBounds ComputeBounds(Vector3[] pos)
    {
        if (pos.Length == 0) return new MeshBounds();
        Vector3 min = pos[0], max = pos[0];
        for (int i = 1; i < pos.Length; i++)
        {
            min = Vector3.Min(min, pos[i]);
            max = Vector3.Max(max, pos[i]);
        }
        bool finite =
            float.IsFinite(min.X) && float.IsFinite(min.Y) && float.IsFinite(min.Z) &&
            float.IsFinite(max.X) && float.IsFinite(max.Y) && float.IsFinite(max.Z);
        return new MeshBounds
        {
            Min = min,
            Max = max,
            Pad = 1e-3f + (max - min).Length() * 1e-4f,
            Valid = finite,
        };
    }

    /// <summary>保守的射线-AABB 求交（slab 法）；不相交则整块网格可跳过三角形循环。</summary>
    private static bool IntersectAabb(Vector3 origin, Vector3 dir, MeshBounds bounds)
    {
        float tmin = 1e-5f, tmax = float.PositiveInfinity;
        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? origin.X : axis == 1 ? origin.Y : origin.Z;
            float d = axis == 0 ? dir.X : axis == 1 ? dir.Y : dir.Z;
            float lo = (axis == 0 ? bounds.Min.X : axis == 1 ? bounds.Min.Y : bounds.Min.Z) - bounds.Pad;
            float hi = (axis == 0 ? bounds.Max.X : axis == 1 ? bounds.Max.Y : bounds.Max.Z) + bounds.Pad;
            if (MathF.Abs(d) < 1e-9f)
            {
                if (o < lo || o > hi) return false;
                continue;
            }
            float t1 = (lo - o) / d;
            float t2 = (hi - o) / d;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tmin) tmin = t1;
            if (t2 < tmax) tmax = t2;
            if (tmin > tmax) return false;
        }
        return true;
    }

    /// <summary>Möller–Trumbore 射线-三角形求交（双面）。</summary>
    private static bool RayTriangle(Vector3 origin, Vector3 dir, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        const float Eps = 1e-7f;
        t = 0f;
        Vector3 e1 = b - a;
        Vector3 e2 = c - a;
        Vector3 p = Vector3.Cross(dir, e2);
        float det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < Eps) return false;
        float inv = 1f / det;
        Vector3 s = origin - a;
        float u = Vector3.Dot(s, p) * inv;
        if (u < -1e-5f || u > 1f + 1e-5f) return false;
        Vector3 q = Vector3.Cross(s, e1);
        float v = Vector3.Dot(dir, q) * inv;
        if (v < -1e-5f || u + v > 1f + 1e-5f) return false;
        float tt = Vector3.Dot(e2, q) * inv;
        if (tt <= 1e-5f) return false;
        t = tt;
        return true;
    }

    /// <summary>射线与台面盒（顶面 z = 0，厚 Thickness）求交，返回最近正向 t；不相交返回 +∞。</summary>
    private static float IntersectTable(Ray ray, TableSpec table)
    {
        if (table is null) return float.PositiveInfinity;
        float hx = MathF.Max(table.SizeX, 1f) * 0.5f;
        float hy = MathF.Max(table.SizeY, 1f) * 0.5f;
        float thick = MathF.Max(table.Thickness, 0.05f);

        float tmin = 0f, tmax = float.PositiveInfinity;
        if (!Slab(ray.Origin.X, ray.Direction.X, -hx, hx, ref tmin, ref tmax)) return float.PositiveInfinity;
        if (!Slab(ray.Origin.Y, ray.Direction.Y, -hy, hy, ref tmin, ref tmax)) return float.PositiveInfinity;
        if (!Slab(ray.Origin.Z, ray.Direction.Z, -thick, 0f, ref tmin, ref tmax)) return float.PositiveInfinity;
        return tmin <= tmax ? tmin : float.PositiveInfinity;

        static bool Slab(float o, float d, float lo, float hi, ref float tmin, ref float tmax)
        {
            if (MathF.Abs(d) < 1e-9f)
                return o >= lo && o <= hi;
            float t1 = (lo - o) / d;
            float t2 = (hi - o) / d;
            if (t1 > t2) (t1, t2) = (t2, t1);
            if (t1 > tmin) tmin = t1;
            if (t2 < tmax) tmax = t2;
            return tmin <= tmax;
        }
    }
}
