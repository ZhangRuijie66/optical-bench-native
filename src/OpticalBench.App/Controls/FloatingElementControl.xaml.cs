using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpticalBench.Core.Model;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Text;

namespace OpticalBench.App.Controls;

/// <summary>
/// 元件浮动控制条。chip 形态用于未选中；选中后展开六自由度步进面板。
/// 步进：常态 1，Shift 0.1；RepeatButton 原生 380 ms 首次延迟 + 70 ms 连续。
/// </summary>
public sealed partial class FloatingElementControl : UserControl
{
    private static readonly (string Key, string Label, string Unit)[] DOFS =
    [
        ("pos.x", "X", "mm"),
        ("pos.y", "Y", "mm"),
        ("pos.z", "高度", "mm"),
        ("yaw", "方位", "°"),
        ("pitch", "俯仰", "°"),
        ("roll", "滚转", "°"),
    ];

    private readonly TextBlock[] _values = new TextBlock[DOFS.Length];
    private bool _shiftAtPress;

    public FloatingElementControl()
    {
        InitializeComponent();
        SelectButton.Click += (_, _) => SelectRequested?.Invoke(ElementId);
        DeselectButton.Click += (_, _) => DeselectRequested?.Invoke(ElementId);
        Chip.PointerEntered += (_, _) => NameText.Visibility = Visibility.Visible;
        Chip.PointerExited += (_, _) => NameText.Visibility = Visibility.Collapsed;
        BuildRows();
    }

    public string ElementId { get; set; } = string.Empty;

    public event Action<string>? SelectRequested;
    public event Action<string>? DeselectRequested;

    /// <summary>key 为 DOFS 的 Key（如 pos.x / yaw），delta 为 ±1，fine 表示 Shift 精调 0.1。</summary>
    public event Action<string, string, double, bool>? StepRequested;

    /// <summary>长按开始/结束，主程序据此冻结面板位置并在结束时补一次全量重建。</summary>
    public event Action<bool>? HoldChanged;

    public void SetSelected(bool selected)
    {
        Chip.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        Panel.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetDot(Brush brush) => Dot.Fill = brush;

    public void SetName(string name)
    {
        NameText.Text = name;
        PanelName.Text = name;
        ToolTipService.SetToolTip(Chip, $"{name}（点击选中）");
        ToolTipService.SetToolTip(SelectButton, "选中该元件");
        ToolTipService.SetToolTip(DeselectButton, "取消选中（Esc）");
    }

    public void UpdateValues(OpticalElement el)
    {
        double[] v = [el.Pos.X, el.Pos.Y, el.Pos.Z, el.Yaw, el.Pitch, el.Roll];
        for (int i = 0; i < _values.Length; i++)
            _values[i].Text = Format(v[i]);
    }

    private static string Format(double value)
    {
        if (Math.Abs(value - Math.Round(value)) < 1e-9) return Math.Round(value).ToString();
        return value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
            .TrimEnd('0').TrimEnd('.');
    }

    private void BuildRows()
    {
        for (int i = 0; i < DOFS.Length; i++)
        {
            var (key, label, unit) = DOFS[i];
            var row = new Grid { Height = (double)App.Current.Resources["ObHeightRow"] };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)App.Current.Resources["ObHudLabelWidth"]) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)App.Current.Resources["ObHudButtonSize"]) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)App.Current.Resources["ObHudValueWidth"]) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)App.Current.Resources["ObHudButtonSize"]) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength((double)App.Current.Resources["ObHudUnitWidth"]) });
            row.ColumnSpacing = (double)App.Current.Resources["ObSpacingXS"];

            row.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                Foreground = (Brush)App.Current.Resources["ObNeutralForeground2"],
                VerticalAlignment = VerticalAlignment.Center,
            });

            double size = (double)App.Current.Resources["ObHudButtonSize"];
            var minus = MakeStepButton("−", size, "减小（Shift 精调 0.1，长按连续）");
            minus.Click += (_, _) => StepRequested?.Invoke(ElementId, key, -1, _shiftAtPress);
            row.Children.Add(minus);

            var valueText = new TextBlock
            {
                FontFamily = (FontFamily)App.Current.Resources["ObNumericFont"],
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                FontWeight = new FontWeight(600),
                Foreground = (Brush)App.Current.Resources["ObNeutralForeground1"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Text = "0",
            };
            _values[i] = valueText;
            Grid.SetColumn(valueText, 2);
            row.Children.Add(valueText);

            var plus = MakeStepButton("+", size, "增大（Shift 精调 0.1，长按连续）");
            plus.Click += (_, _) => StepRequested?.Invoke(ElementId, key, +1, _shiftAtPress);
            Grid.SetColumn(plus, 3);
            row.Children.Add(plus);

            var unitText = new TextBlock
            {
                Text = unit,
                FontSize = (double)App.Current.Resources["ObFontSizeBase100"],
                Foreground = (Brush)App.Current.Resources["ObNeutralForeground3"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(unitText, 4);
            row.Children.Add(unitText);

            HookHold(minus);
            HookHold(plus);
            RowsHost.Children.Add(row);
        }
    }

    private static RepeatButton MakeStepButton(string content, double size, string tip)
    {
        var b = new RepeatButton
        {
            Content = content,
            Width = size,
            Height = size,
            Padding = new Thickness(0),
            Delay = 380,
            Interval = 70,
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
        };
        ToolTipService.SetToolTip(b, tip);
        return b;
    }

    private void HookHold(RepeatButton button)
    {
        button.PointerPressed += (_, _) =>
        {
            _shiftAtPress = IsShiftPressed();
            HoldChanged?.Invoke(true);
        };
        void release() => HoldChanged?.Invoke(false);
        button.PointerReleased += (_, _) => release();
        button.PointerCanceled += (_, _) => release();
    }

    private static bool IsShiftPressed()
    {
        var s = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        return (s & CoreVirtualKeyStates.Down) != 0;
    }
}
