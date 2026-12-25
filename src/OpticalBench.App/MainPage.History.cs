using Microsoft.UI.Xaml;
using Microsoft.UI.Input;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Projects;

namespace OpticalBench.App;

/// <summary>
/// 撤销 / 重做的界面接线（A4）：统一提交助手、历史基线，以及撤销 / 重做后的界面刷新。
/// <para>
/// 约定：会改场景的操作完成并刷新 / 解析后调用 <see cref="CommitChange"/> 记一步；
/// 连续拖动 / 长按用同一个非空 coalesceKey 合并为一步（key 带手势序号，两次独立手势不会被合并）。
/// 新建 / 打开 / 导入后调用 <see cref="ResetHistoryBaseline"/> 建立新基线；
/// 显式保存与失焦 / 门户前自动保存统一走「更新已保存签名 + 标历史保存点」，<b>都保留</b>撤销历史（A11）；
/// 载入预设只追加一步、不重置基线。
/// </para>
/// </summary>
public sealed partial class MainPage
{
    /// <summary>场景撤销 / 重做历史栈（默认容量 100 份状态，含基线）。只在 UI 线程使用。</summary>
    private readonly SceneHistory _history = new(SceneHistory.DefaultCapacity);

    // 连续手势的合并键：每次开始新的手势都换一个序号。
    // SceneHistory 只在「本次 key 与上次 Push 相同」时替换栈顶，所以两次独立拖动必须用不同的 key，
    // 否则第二次拖动会把第一次拖动的结果覆盖掉（两步并成一步）。
    private long _gestureSeq;
    private string? _gestureKey;       // 当前指针手势（移动 / 压块转角 / 螺丝沿槽滑动）的合并键
    private bool _gestureChanged;      // 当前指针手势是否真的改动了场景
    private string? _hudGestureKey;    // 浮动条按钮按住期间（含单击）的合并键
    private bool _hudGestureChanged;
    private string? _adjustKey;        // 3D 里按住 / 拖动拧螺丝的合并键
    private bool _adjustGestureChanged;

    /// <summary>程序自己回写文本框（波长 → 颜色跟随、点色块同步）时置位：仍改参数、刷新，但不额外记一步历史。</summary>
    private bool _suppressHistoryCommit;

    private string NewGestureKey(string prefix) => $"{prefix}:{++_gestureSeq}";

    /// <summary>
    /// 建立新基线（新建 / 打开 / 导入后）：清空历史，把当前（已解析的）场景记为第 0 个状态并标为保存点，不带 coalesceKey。
    /// 显式保存与失焦 / 门户前自动保存都<b>不</b>调用它：它们只更新已保存签名并 <see cref="MarkHistorySavePoint"/>。
    /// </summary>
    private void ResetHistoryBaseline()
    {
        _history.Clear();
        try
        {
            _history.Push(_scene);
            _history.MarkSavePoint();
        }
        catch (Exception ex)
        {
            App.CrashLog("HistoryBaselineFailed", ex);
        }
        UpdateHistoryButtons();
    }

    /// <summary>
    /// 保存前确保历史栈顶与即将落盘的场景一致（A12）：A8 之后拖动 / 长按微调途中不记快照，
    /// 半途失焦或按 Ctrl+S 会把中间态写盘；若直接标保存点，保存点仍指向拖动前的状态，
    /// 撤销到它会提示「回到保存点」却与脏判定矛盾，同键合并还可能把保存点清掉，使磁盘内容在历史中不可达。
    /// 这里在落盘前补一步终态快照（替换当前合并键的栈顶，保证整段手势仍只算一步），再标保存点。
    /// </summary>
    private void FlushGestureBeforeSave()
    {
        if (_suppressHistoryCommit) return;
        bool midGesture = _mode != DragMode.None || _gestureChanged || _hudGestureChanged ||
                          _adjustGestureChanged || _adjustPart is not null || _screwActive.Count > 0;
        if (!midGesture) return;
        try
        {
            _resolved = AssemblyResolver.Resolve(_scene);
            // 用当前手势键替换栈顶（若之前没有记过则追加一步），使栈顶快照与落盘内容一致。
            _history.Push(_scene, _gestureKey ?? _hudGestureKey ?? _adjustKey);
        }
        catch (Exception ex)
        {
            App.CrashLog("SaveGestureFlushFailed", ex);
        }
    }

    /// <summary>保存成功（显式或自动）后在现有历史里标出保存点：不清历史、不打断当前合并键之外的后续步进。</summary>
    private void MarkHistorySavePoint()
    {
        _history.MarkSavePoint();
        UpdateHistoryButtons();
    }

    /// <summary>
    /// 一次改场景的操作完成后调用：先让 <see cref="AssemblyResolver.Resolve"/> 把派生量回写活场景，
    /// 再把解析后的场景压入历史。<paramref name="coalesceKey"/> 非空时与上一次同 key 的 Push 合并（替换栈顶）。
    /// </summary>
    private void CommitChange(string? coalesceKey = null)
    {
        if (_suppressHistoryCommit) return;
        try
        {
            // 解析会把「已装光学件位置 / 接杆插入深度」等派生量回写活场景；先回写再快照，保证撤销还原出解析后的状态。
            _resolved = AssemblyResolver.Resolve(_scene);
            _history.Push(_scene, coalesceKey);
        }
        catch (Exception ex)
        {
            App.CrashLog("HistoryPushFailed", ex);
            _statusExtra = $"操作已生效，但撤销记录失败：{ex.Message}";
            UpdateStatus();
        }
        UpdateHistoryButtons();
    }

    /// <summary>
    /// 撤销 / 重做 / 切换场景前，停掉并复位所有临时交互状态：
    /// 拧螺丝动画与按住连续微调抓着旧 <see cref="OpticalBench.Core.Model.Part"/> 实例（还原后已不在场景里）；
    /// 指针拖动状态机（<c>_mode</c> / <c>_dragId</c> / 起点与组员起点）若不清掉，还原后再移动会按撤销前的
    /// 起点重算位移导致零件瞬移、组员错位（A9）。所以这里一并复位模式、释放指针捕获、解冻 HUD。
    /// </summary>
    private void AbortTransientInteractions()
    {
        _adjustTimer?.Stop();
        _adjustPart = null;
        _adjustDef = null;
        _adjustDragging = false;
        _adjustKey = null;
        _adjustGestureChanged = false;

        _screwTimer?.Stop();
        _screwActive.Clear();
        _clampRotating = false;

        _mode = DragMode.None;
        _dragId = null;
        _dragIsPart = false;
        _dragStartPos = default;
        _dragGroupStarts.Clear();
        _planeStart = null;
        _lockAxis = null;
        _pressMoved = false;
        _pressWasEmpty = false;
        _attachCandidateId = null;
        _gestureKey = null;
        _gestureChanged = false;

        _hudFrozen = false;
        _hudGestureKey = null;
        _hudGestureChanged = false;

        // B16：从零件库拖出途中（_pendingLibraryKey / _libraryDragging）被撤销 / 重做 / 换场景打断时，
        // 库拖放状态也要一并复位：否则松手仍会把库零件放进还原后的场景。
        if (_pendingLibraryKey is not null || _libraryDragging) _libraryDragAborted = true;
        _pendingLibraryKey = null;
        _libraryDragging = false;
        if (DragGhost is not null) DragGhost.Visibility = Visibility.Collapsed;
        ClearLibraryAttachPreview();

        if (_ready)
        {
            try { Viewport.ReleasePointerCaptures(); } catch { /* 视口已释放时忽略 */ }
            SetCursor(InputSystemCursorShape.Arrow);
        }
    }

    /// <summary>Ctrl+Z：撤销一步。历史为空时在状态栏给出提示而不是静默。</summary>
    private void Undo()
    {
        try
        {
            if (!_history.CanUndo)
            {
                _statusExtra = "没有可撤销的操作";
                UpdateStatus();
                return;
            }

            AbortTransientInteractions();
            bool ok;
            try
            {
                ok = _history.Undo(_scene);   // 就地替换场景内容；还原出来的元素 / 零件是全新对象实例
            }
            catch (Exception ex)
            {
                App.CrashLog("UndoFailed", ex);
                _statusExtra = $"撤销失败：{ex.Message}";
                UpdateStatus();
                return;
            }
            if (!ok)
            {
                _statusExtra = "没有可撤销的操作";
                UpdateStatus();
                return;
            }
            AfterHistoryRestore(_history.IsAtSavePoint ? "已撤销（回到保存点）" : "已撤销");
        }
        finally
        {
            // 无论成功、失败还是空历史提前返回，都按历史栈的真实状态刷新顶栏按钮可用性。
            UpdateHistoryButtons();
        }
    }

    /// <summary>Ctrl+Y / Ctrl+Shift+Z：重做一步。没有可重做的状态时在状态栏给出提示。</summary>
    private void Redo()
    {
        try
        {
            if (!_history.CanRedo)
            {
                _statusExtra = "没有可重做的操作";
                UpdateStatus();
                return;
            }

            AbortTransientInteractions();
            bool ok;
            try
            {
                ok = _history.Redo(_scene);
            }
            catch (Exception ex)
            {
                App.CrashLog("RedoFailed", ex);
                _statusExtra = $"重做失败：{ex.Message}";
                UpdateStatus();
                return;
            }
            if (!ok)
            {
                _statusExtra = "没有可重做的操作";
                UpdateStatus();
                return;
            }
            AfterHistoryRestore(_history.IsAtSavePoint ? "已重做（回到保存点）" : "已重做");
        }
        finally
        {
            UpdateHistoryButtons();
        }
    }

    /// <summary>
    /// 顶栏「撤销 / 重做」按钮的可用状态跟随历史栈：没有可撤销 / 可重做的状态时置灰。
    /// 所有会改变 CanUndo / CanRedo 的入口都调用它：重置基线（新建 / 打开 / 导入）、
    /// 记一步（含载入预设、清空）、保存 / 自动保存后标保存点、撤销、重做（后两者在 finally 里兜底所有返回路径）。
    /// 保存只标保存点、不清历史（A11），所以保存后按钮仍按真实历史栈显示，不会双双置灰。
    /// </summary>
    private void UpdateHistoryButtons()
    {
        UndoButton.IsEnabled = _history.CanUndo;
        RedoButton.IsEnabled = _history.CanRedo;
    }

    /// <summary>顶栏「撤销」：与 Ctrl+Z 走同一条 Undo 路径（空历史状态栏提示、成功后刷新界面都不变）。</summary>
    private void UndoButton_Click(object sender, RoutedEventArgs e) => Undo();

    /// <summary>顶栏「重做」：与 Ctrl+Y / Ctrl+Shift+Z 走同一条 Redo 路径。</summary>
    private void RedoButton_Click(object sender, RoutedEventArgs e) => Redo();

    /// <summary>
    /// 撤销 / 重做成功后的统一刷新链路：
    /// 丢掉失效几何缓存 → 处理选中（id 还在就保持，否则清空）→ 全量 Refresh(true, realignClamps: false)
    /// （跳过 RealignFixedClamps 对孔改写，直接 Resolve / 追迹 / 重建几何 / 重取 HUD 对应对象 /
    /// 重建光学件列表、零件列表、属性面板、理想成像 / 光屏取景 / 状态栏）→ 按已保存签名更新脏标记。
    /// 属性面板的事件闭包随之用还原后的新对象重建，不会继续引用旧对象。
    /// </summary>
    private void AfterHistoryRestore(string status)
    {
        _geometryCache.Clear();          // 场景内容整体换了：几何 memo 缓存全部失效
        _attachCandidateId = null;

        if (_selectedId is not null &&
            _scene.FindById(_selectedId) is null &&
            _scene.FindPart(_selectedId) is null)
            _selectedId = null;

        _currentPresetId = null;
        ClearPresetHighlight();

        _statusExtra = status;
        Refresh(true, realignClamps: false);
        UpdateDirtyAfterHistory();
    }

    /// <summary>
    /// 撤销 / 重做后重新判定脏标记：拿「当前场景的存档签名」与「上次保存时的已保存签名」比较，
    /// 不再用 <c>_history.Count &gt; 0</c>（那只是「还能撤销几步」：自动保存后历史保留，Count 仍大于 0，却已与磁盘一致）。
    /// 撤销 / 重做回到上次保存的那个状态就不脏，回到更早的状态或重做越过保存点就重新变脏。
    /// 签名算不出来时保守标脏（与 <see cref="IsDirty"/> 同一口径）。
    /// </summary>
    private void UpdateDirtyAfterHistory()
    {
        string? current = TrySaveSignature();
        _dirty = current is null || !string.Equals(_cleanSignature, current, StringComparison.Ordinal);
    }
}
