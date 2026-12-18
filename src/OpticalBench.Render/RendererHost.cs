using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpticalBench.Core.Render;
using Vortice.DXGI;
using WinRT;

namespace OpticalBench.Render;

/// <summary>
/// WinUI 3 SwapChainPanel 宿主：把 <see cref="Renderer"/> 渲染到合成交换链并挂到面板上。
/// <para>
/// 职责：创建 / 释放 <c>CreateSwapChainForComposition</c> 交换链、通过 <c>ISwapChainPanelNative.SetSwapChain</c> 绑定面板、
/// 监听 Loaded / Unloaded / SizeChanged / CompositionScaleChanged、按 DPI 缩放缓冲区（像素尺寸 = DIP 尺寸 × CompositionScale）、
/// 合并重绘请求（<see cref="Invalidate"/>）。渲染器与设备由调用方持有并在最后 Dispose。
/// </para>
/// <para>
/// <b>设备丢失与重建契约</b>：驱动重置 / 休眠唤醒 / 切换显卡会让 D3D11 设备失效。
/// 本宿主检测到后触发 <see cref="DeviceLost"/> 事件、释放交换链，并<strong>停止后续渲染</strong>
/// （不再每帧抛异常），直到调用方重建。调用方应：
/// <list type="number">
/// <item><c>host.Dispose()</c>（解绑面板、释放交换链）</item>
/// <item><c>renderer.Dispose()</c>（释放旧设备上的全部 GPU 资源）</item>
/// <item><c>var renderer = new Renderer();</c></item>
/// <item><c>var host = new RendererHost(renderer, panel);</c> 并重新订阅 <see cref="DeviceLost"/> / <see cref="RenderFailed"/></item>
/// <item><c>host.IsDark = …;</c> 再 <c>host.SetScene(scene, camera);</c>（重建后必须重设主题与场景）</item>
/// </list>
/// 非设备丢失类的失败照旧走 <see cref="RenderFailed"/>，宿主继续工作。
/// </para>
/// <para>线程约定：所有成员需在 UI 线程调用（面板事件天然在 UI 线程）。</para>
/// </summary>
public sealed class RendererHost : IDisposable
{
    /// <summary>
    /// 连续渲染失败多少次就按「设备丢失」处理。
    /// 设备丢失不一定都报成标准 HRESULT（有些驱动只给一个笼统的失败码），
    /// 连续失败同样说明这个设备已经不可用——与其每帧抛异常，不如让调用方重建。
    /// </summary>
    public const int DeviceLostFailureThreshold = 3;

    /// <summary>WinUI 3 / UWP 共用的 ISwapChainPanelNative（microsoft.ui.xaml.media.dxinterop.h）。</summary>
    [ComImport]
    [Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISwapChainPanelNative
    {
        [PreserveSig]
        int SetSwapChain(IntPtr swapChain);
    }

    private readonly Renderer _renderer;
    private SwapChainPanel? _panel;
    private IDXGISwapChain2? _swapChain;
    private RenderScene? _scene;
    private CameraState? _camera;
    private bool _loaded;
    private bool _disposed;
    private bool _renderQueued;
    private bool _deviceLost;
    private int _consecutiveFailures;
    private int _pixelWidth;
    private int _pixelHeight;
    private float _dpiScaleX = 1f;

    /// <summary>把它挂到 <paramref name="panel"/> 上；若面板已加载会立即建交换链并渲染首帧。</summary>
    public RendererHost(Renderer renderer, SwapChainPanel panel)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(panel);
        _renderer = renderer;
        Attach(panel);
    }

    /// <summary>渲染器（主题切换用 <see cref="IsDark"/>，释放由调用方负责）。</summary>
    public Renderer Renderer => _renderer;

    /// <summary>当前挂接的面板（卸载或 Dispose 后为 null）。</summary>
    public SwapChainPanel? Panel => _panel;

    /// <summary>要绘制的场景。赋值后自动请求重绘（合并到下一次调度）。</summary>
    public RenderScene? Scene
    {
        get => _scene;
        set
        {
            _scene = value;
            Invalidate();
        }
    }

    /// <summary>当前相机。赋值后自动请求重绘。</summary>
    public CameraState? Camera
    {
        get => _camera;
        set
        {
            _camera = value;
            Invalidate();
        }
    }

    /// <summary>是否深色主题：直接切渲染器配色并请求重绘，不重建设备或交换链。</summary>
    public bool IsDark
    {
        get => _renderer.IsDark;
        set
        {
            if (_renderer.IsDark == value) return;
            _renderer.IsDark = value;
            Invalidate();
        }
    }

    /// <summary>交换链是否已建立并绑定到面板（面板 Loaded 且尺寸有效）。</summary>
    public bool IsAttached => !_disposed && _loaded && _swapChain is not null;

    /// <summary>交换链缓冲区的像素宽。</summary>
    public int PixelWidth => _pixelWidth;

    /// <summary>交换链缓冲区的像素高。</summary>
    public int PixelHeight => _pixelHeight;

    /// <summary>当前设备像素比（CompositionScaleX；线宽 = 1.6 CSS px × DPI）。</summary>
    public float DpiScale => _dpiScaleX;

    /// <summary>当前交换链的矩阵变换（诊断用；正常应为 1/DPI 的缩放）。</summary>
    public Matrix3x2 SwapChainMatrix => _swapChain?.MatrixTransform ?? default;

    /// <summary>交换链创建、ResizeBuffers 或 Present 失败时触发（参数为可读错误信息）。设备丢失后调用方可重建 Renderer 与 Host。</summary>
    public event EventHandler<string>? RenderFailed;

    /// <summary>
    /// 设备丢失（DXGI_ERROR_DEVICE_REMOVED / HUNG / RESET，或 <c>GetDeviceRemovedReason</c> 判定为丢失）时触发一次。
    /// 触发后本宿主不再渲染，调用方按类注释里的重建契约换一个新的 <see cref="Renderer"/> + <see cref="RendererHost"/>。
    /// </summary>
    public event EventHandler<string>? DeviceLost;

    /// <summary>本宿主是否已经判定设备丢失（丢失后不再渲染，等待调用方重建）。</summary>
    public bool IsDeviceLost => _deviceLost;

    /// <summary>一次性设置场景与相机并请求重绘。</summary>
    public void SetScene(RenderScene scene, CameraState? camera = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        _scene = scene;
        if (camera is not null) _camera = camera;
        Invalidate();
    }

    /// <summary>合并重绘：投递到 UI 队列去重执行（同一帧多个失效请求只渲染一次）。</summary>
    public void Invalidate()
    {
        if (_disposed || !_loaded || _deviceLost) return;
        if (_renderQueued) return;
        var panel = _panel;
        if (panel is null) return;
        var dispatcher = panel.DispatcherQueue;
        if (dispatcher is null || !dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            _renderQueued = false;
            Render();
        }))
        {
            _renderQueued = false;
            Render();
        }
        else
        {
            _renderQueued = true;
        }
    }

    /// <summary>立即渲染一帧并 Present（必须在 UI 线程调用）。</summary>
    public void Render()
    {
        if (_disposed || !_loaded || _panel is null) return;
        if (_deviceLost) return;   // 设备已丢失：等调用方重建，不再每帧抛异常
        var scene = _scene;
        var camera = _camera;
        if (scene is null || camera is null) return;

        if (!UpdateSurface()) return;
        if (_swapChain is null) return;
        // 交换链每次 Present 前重申逆缩放矩阵，避免 ResizeBuffers / 组合器更新把变换重置为恒等
        ApplyInverseScale(_dpiScaleX);

        try
        {
            _renderer.RenderFrameCore(scene, camera, _pixelWidth, _pixelHeight, _dpiScaleX);
            var result = _renderer.PresentToSwapChain(_swapChain);
            if (result.Failure)
            {
                HandleFailure($"Present 失败：0x{result.Code:X8} {result.Description}", result.Code);
                return;
            }
            _consecutiveFailures = 0;
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            HandleFailure($"渲染失败（可能设备丢失）：{ex.Message}", ex.HResult);
        }
    }

    /// <summary>
    /// 渲染 / 交换链失败时先分清是不是设备丢失：
    /// 设备丢失类 HRESULT，或<strong>连续 <see cref="DeviceLostFailureThreshold"/> 次失败</strong>
    /// （设备丢失不一定都报成标准 HRESULT，连续失败同样说明这个设备已经不可用）
    /// → 置位、释放交换链、触发一次 <see cref="DeviceLost"/>（之后不再渲染）；
    /// 其它错误 → 照旧走 <see cref="RenderFailed"/>，宿主继续工作。
    /// </summary>
    private void HandleFailure(string message, int code = 0)
    {
        if (_disposed || _deviceLost) return;

        _consecutiveFailures++;
        bool lost = Renderer.IsDeviceLostCode(code) || _consecutiveFailures >= DeviceLostFailureThreshold;
        if (!lost)
        {
            RenderFailed?.Invoke(this, message);
            return;
        }

        _deviceLost = true;
        _renderQueued = false;
        ReleaseSwapChain();
        DeviceLost?.Invoke(this, _consecutiveFailures >= DeviceLostFailureThreshold && !Renderer.IsDeviceLostCode(code)
            ? $"{message}（连续 {DeviceLostFailureThreshold} 次失败，按设备丢失处理）"
            : message);
    }

    /// <summary>把渲染器挂到面板：订阅 Loaded / Unloaded / SizeChanged / CompositionScaleChanged。</summary>
    public void Attach(SwapChainPanel panel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(panel);
        if (ReferenceEquals(_panel, panel)) return;
        DetachPanel();

        _panel = panel;
        panel.Loaded += OnLoaded;
        panel.Unloaded += OnUnloaded;
        panel.SizeChanged += OnSizeChanged;
        panel.CompositionScaleChanged += OnCompositionScaleChanged;

        // 有些场景下构造时面板已经 Loaded（IsLoaded == true），直接视为已加载
        if (panel.IsLoaded)
        {
            _loaded = true;
            Render();
        }
    }

    /// <summary>从面板解绑并释放交换链（保留 Renderer，可再次 <see cref="Attach"/>）。</summary>
    public void Detach()
    {
        DetachPanel();
    }

    private void DetachPanel()
    {
        var panel = _panel;
        if (panel is not null)
        {
            panel.Loaded -= OnLoaded;
            panel.Unloaded -= OnUnloaded;
            panel.SizeChanged -= OnSizeChanged;
            panel.CompositionScaleChanged -= OnCompositionScaleChanged;
        }
        _loaded = false;
        ReleaseSwapChain();
        _panel = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed || _deviceLost) return;
        _loaded = true;
        Render();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        _renderQueued = false;
        ReleaseSwapChain();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_disposed || !_loaded || _deviceLost) return;
        // 尺寸变化立即重建/调整交换链并重绘，避免出现空白画布
        Render();
    }

    private void OnCompositionScaleChanged(SwapChainPanel sender, object args)
    {
        if (_disposed || !_loaded || _deviceLost) return;
        Render();
    }

    /// <summary>按面板 DIP 尺寸 × CompositionScale 计算缓冲像素尺寸；必要时创建或调整交换链并更新逆缩放矩阵。</summary>
    private bool UpdateSurface()
    {
        var panel = _panel;
        if (panel is null) return false;

        double widthDip = panel.ActualWidth;
        double heightDip = panel.ActualHeight;
        float scale = (float)panel.CompositionScaleX;
        if (!(scale > 0f) || float.IsInfinity(scale))
            scale = (float)(panel.XamlRoot?.RasterizationScale ?? 1.0);
        if (!(scale > 0f)) scale = 1f;

        int width = (int)Math.Round(widthDip * scale);
        int height = (int)Math.Round(heightDip * scale);
        if (width <= 0 || height <= 0) return false;

        bool scaleChanged = MathF.Abs(scale - _dpiScaleX) > 1e-4f;
        _dpiScaleX = scale;

        try
        {
            if (_swapChain is null)
            {
                CreateSwapChain(width, height, scale);
            }
            else if (width != _pixelWidth || height != _pixelHeight)
            {
                var hr = _swapChain.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                if (hr.Failure)
                {
                    HandleFailure($"交换链 ResizeBuffers 失败：0x{hr.Code:X8} {hr.Description}", hr.Code);
                    return false;
                }
                _pixelWidth = width;
                _pixelHeight = height;
            }
            else if (scaleChanged)
            {
                ApplyInverseScale(scale);
            }
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or COMException or InvalidOperationException)
        {
            HandleFailure($"交换链设置失败：{ex.Message}", ex.HResult);
            return false;
        }
        return _swapChain is not null;
    }

    private void CreateSwapChain(int width, int height, float scale)
    {
        var panel = _panel ?? throw new InvalidOperationException("面板已解绑。");
        using var dxgiDevice = _renderer.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1(
            (uint)width,
            (uint)height,
            Format.B8G8R8A8_UNorm,
            false,
            Usage.RenderTargetOutput,
            2,
            Scaling.Stretch,
            SwapEffect.FlipSequential,
            AlphaMode.Premultiplied,
            SwapChainFlags.None);

        using var swapChain1 = factory.CreateSwapChainForComposition(dxgiDevice, desc);
        var swapChain = swapChain1.QueryInterface<IDXGISwapChain2>();
        float inv = 1f / scale;
        swapChain.MatrixTransform = new Matrix3x2(inv, 0f, 0f, inv, 0f, 0f);

        // 通过 ISwapChainPanelNative 绑定到 WinUI 面板
        var native = panel.As<ISwapChainPanelNative>();
        int hr = native.SetSwapChain(swapChain.NativePointer);
        if (hr < 0)
        {
            swapChain.Dispose();
            Marshal.ThrowExceptionForHR(hr);
        }

        _swapChain = swapChain;
        _pixelWidth = width;
        _pixelHeight = height;
    }

    private void ApplyInverseScale(float scale)
    {
        if (_swapChain is null) return;
        float inv = 1f / scale;
        // 缓冲区已按 DPI 放大，这里用逆缩放把它映射回面板的 DIP 尺寸（标准 SwapChainPanel 做法）
        _swapChain.MatrixTransform = new Matrix3x2(inv, 0f, 0f, inv, 0f, 0f);
    }

    private void ReleaseSwapChain()
    {
        var swapChain = _swapChain;
        _swapChain = null;
        if (swapChain is not null)
        {
            try
            {
                if (_panel is not null)
                {
                    var native = _panel.As<ISwapChainPanelNative>();
                    native.SetSwapChain(IntPtr.Zero);
                }
            }
            catch
            {
                // 面板正在销毁时忽略解绑失败
            }
            try
            {
                _renderer.Context.ClearState();
                _renderer.Context.Flush();
            }
            catch
            {
                // ignore
            }
            swapChain.Dispose();
        }
        _pixelWidth = 0;
        _pixelHeight = 0;
    }

    /// <summary>从面板解绑并释放交换链；不释放构造时传入的 <see cref="Renderer"/>。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _renderQueued = false;
        DetachPanel();
    }
}
