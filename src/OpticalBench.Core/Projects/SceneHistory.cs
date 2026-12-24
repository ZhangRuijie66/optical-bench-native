using OpticalBench.Core.Model;

namespace OpticalBench.Core.Projects;

/// <summary>
/// 基于场景快照的撤销 / 重做历史栈（Core 层，不碰界面 / 键盘）。
/// <para>
/// 用法约定：
/// <list type="bullet">
/// <item><see cref="Push(Scene, string?)"/> 把<b>当前</b>场景记为一个新状态。打开 / 新建 / 导入项目后先
/// <see cref="Clear"/> 再 <c>Push(scene)</c>（不带 key）并用 <see cref="MarkSavePoint"/> 标保存点建立基线；
/// 之后每次会改动场景的操作完成后 <c>Push(scene)</c> 记一步。显式保存与自动保存都只在现有历史里
/// <see cref="MarkSavePoint"/>，<b>不清空</b>历史（A11）。</item>
/// <item>连续拖动 / 滑块 / 滚轮微调：每次变化后都带同一个非空 <c>coalesceKey</c> 调用 <see cref="Push"/>，
/// 只有第一次追加状态，后面的同 key Push 只替换栈顶那一个状态——整段拖动只占一步。</item>
/// <item><see cref="Undo(Scene)"/> 指针后退一格，把那个状态<b>就地</b>还原进同一个 <see cref="Scene"/> 实例；
/// <see cref="Redo(Scene)"/> 指针前进一格并还原。</item>
/// <item>Undo / Redo 之后，合并链会断开：接下来带任何 key 的 Push 都算新的一步，且 Undo 后第一次 Push
/// 会丢弃原来的 redo 尾巴。</item>
/// </list>
/// </para>
/// <para>
/// 快照由内部 <see cref="SceneSnapshot"/> 用保真二进制序列化保存（每次 Push 只读，不改场景）；
/// 还原时解码出全新的模型对象后整体替换 <see cref="Scene.Elements"/> / <see cref="Scene.Parts"/> 的内容并恢复
/// <see cref="Scene.Table"/>，元素、零件、父子关系、挂载关系、同轴组（以及联动开关）、各类型参数逐位一致。
/// 场景对象自身的自增序号表（<c>NextSequence</c>）不属于场景内容，不随快照回退——保持单调可避免撤销后再新建
/// 元件 / 零件时生成重复 id。
/// </para>
/// <para>本类型不是线程安全的：约定只在 UI 线程使用。</para>
/// </summary>
public sealed class SceneHistory
{
    /// <summary>默认最多保留的状态份数（含基线；因此默认可撤销步数上限为 99）。</summary>
    public const int DefaultCapacity = 100;

    private readonly List<string> _snapshots = new();
    private int _index = -1;
    private string? _lastCoalesceKey;
    private int _savePointIndex = -1;

    /// <summary>新建历史栈。<paramref name="capacity"/> 是最多保留的状态份数（含基线），至少为 1，默认 100。</summary>
    public SceneHistory(int capacity = DefaultCapacity)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "撤销历史的容量上限至少为 1。");
        Capacity = capacity;
    }

    /// <summary>容量上限：栈里最多保留多少份状态（含当前状态）。</summary>
    public int Capacity { get; }

    /// <summary>当前可撤销的步数（当前状态之前还有多少份状态）。撤销到最初后为 0；清空后为 0。</summary>
    public int Count => _index < 0 ? 0 : _index;

    /// <summary>还能不能撤销（当前位置之前至少还有一份状态）。</summary>
    public bool CanUndo => _index > 0;

    /// <summary>还能不能重做（当前位置之后还有状态，即存在 redo 尾巴）。</summary>
    public bool CanRedo => _index >= 0 && _index < _snapshots.Count - 1;

    /// <summary>是否标过保存点（显式 / 自动保存、新建 / 打开基线）。</summary>
    public bool HasSavePoint => _savePointIndex >= 0 && _savePointIndex < _snapshots.Count;

    /// <summary>当前指针是否正好停在保存点上（A11：显式与自动保存共用同一标记，统一撤销语义）。</summary>
    public bool IsAtSavePoint => HasSavePoint && _index == _savePointIndex;

    /// <summary>
    /// 把当前状态标为保存点，<b>不清空</b>历史：保存后仍可撤销回保存前的操作，保存点本身可重做回来。
    /// </summary>
    public void MarkSavePoint() => _savePointIndex = _index;

    /// <summary>
    /// 把<b>当前</b>场景记为一个新状态（只读快照，不修改场景）。
    /// <para>
    /// 会先丢弃当前位置之后的 redo 尾巴；若超过 <see cref="Capacity"/> 则丢弃最旧的状态。
    /// 若 <paramref name="coalesceKey"/> 非空、上一次 Push 也用了同一个 key、且这中间没有经过 Undo / Redo / Clear，
    /// 则<b>替换</b>栈顶状态而不追加（连续拖动只算一步）。空串按「没有 key」处理。
    /// 注意：基线那次 Push 请<b>不要</b>带 key，否则第二次同 key 的 Push 会按规则替换掉基线。
    /// </para>
    /// </summary>
    public void Push(Scene scene, string? coalesceKey = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        string? key = string.IsNullOrEmpty(coalesceKey) ? null : coalesceKey;

        // 先取快照（只读）；即使序列化抛异常，历史栈也保持原样。
        string snapshot = SceneSnapshot.Capture(scene);

        // 新分支：当前位置之后的 redo 尾巴不再可达；若保存点在被丢弃的尾巴里，标记一并失效（磁盘文件不受影响）。
        if (_index < _snapshots.Count - 1)
        {
            _snapshots.RemoveRange(_index + 1, _snapshots.Count - _index - 1);
            if (_savePointIndex > _index) _savePointIndex = -1;
        }

        if (key is not null && _index >= 0 && string.Equals(key, _lastCoalesceKey, StringComparison.Ordinal))
        {
            // 连续同 key：只替换上一个状态（栈顶），不增加步数；若替换的正是保存点，内容已偏离原保存点，清掉标记。
            if (_index == _savePointIndex) _savePointIndex = -1;
            _snapshots[_index] = snapshot;
        }
        else
        {
            _snapshots.Add(snapshot);
            _index = _snapshots.Count - 1;

            // 超过容量：丢弃最旧的状态，指针跟着左移，确保仍指向当前（栈顶）状态。
            if (_snapshots.Count > Capacity)
            {
                int drop = _snapshots.Count - Capacity;
                _snapshots.RemoveRange(0, drop);
                _index -= drop;
                if (_savePointIndex >= 0) _savePointIndex = Math.Max(-1, _savePointIndex - drop);
            }
        }

        _lastCoalesceKey = key;
    }

    /// <summary>
    /// 指针后退一格，把前一个状态还原进 <paramref name="scene"/>（同一个 Scene 实例，就地替换内容）。
    /// 没有可撤销的状态时返回 false 且不改场景。
    /// </summary>
    public bool Undo(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!CanUndo) return false;

        // 先完整解码，成功后再替换场景内容：解码失败不会让场景半替换。
        var restored = SceneSnapshot.Decode(_snapshots[_index - 1]);
        Apply(scene, restored);
        _index--;
        _lastCoalesceKey = null;
        return true;
    }

    /// <summary>
    /// 指针前进一格并还原那个状态进 <paramref name="scene"/>（同一个 Scene 实例）。
    /// 没有可重做的状态时返回 false 且不改场景。
    /// </summary>
    public bool Redo(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (!CanRedo) return false;

        var restored = SceneSnapshot.Decode(_snapshots[_index + 1]);
        Apply(scene, restored);
        _index++;
        _lastCoalesceKey = null;
        return true;
    }

    /// <summary>清空全部历史（打开 / 新建项目后调用；保存不再清空历史，用 <see cref="MarkSavePoint"/>）。不修改场景。</summary>
    public void Clear()
    {
        _snapshots.Clear();
        _index = -1;
        _lastCoalesceKey = null;
        _savePointIndex = -1;
    }

    /// <summary>把解码好的快照内容就地装回场景：保留 Elements / Parts 两个列表对象本身，只替换元素。</summary>
    private static void Apply(Scene scene, SceneSnapshotData snapshot)
    {
        scene.Elements.Clear();
        scene.Elements.AddRange(snapshot.Elements);
        scene.Parts.Clear();
        scene.Parts.AddRange(snapshot.Parts);
        scene.Table = snapshot.Table;
    }
}
