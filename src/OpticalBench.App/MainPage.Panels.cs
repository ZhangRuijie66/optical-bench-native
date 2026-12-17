using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OpticalBench.App.Controls;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Tracing;
using OpticalBench.Render;
using Windows.UI;
using Windows.UI.Text;

namespace OpticalBench.App;

/// <summary>界面面板部分：场景元件列表、数据驱动属性、理想成像、光屏取景、浮动控制条。</summary>
public sealed partial class MainPage
{
    private static ResourceDictionary? _tokens;

    private static ResourceDictionary Tokens =>
        _tokens ??= new ResourceDictionary { Source = new Uri("ms-appx:///Themes/Tokens.g.xaml") };

    /// <summary>按当前页面主题解析 Ob* 画刷（ObFoo → ObColorFoo），避免 Application.Resources 的默认主题偏差。</summary>
    private static Brush TBrush(string key)
    {
        string theme = App.CurrentApp.ThemeMode switch
        {
            ThemeChoice.Light => "Light",
            ThemeChoice.Dark => "Dark",
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light",
        };
        var dict = (ResourceDictionary)Tokens.ThemeDictionaries[theme];
        var color = (Color)dict["ObColor" + key.Substring(2)];
        return new SolidColorBrush(color);
    }

    private Brush TypeBrush(ElementType type) => TBrush(type switch
    {
        ElementType.Laser => "ObBrandForeground1",
        ElementType.Collimated or ElementType.Point or ElementType.Diverging => "ObMountBrass",
        ElementType.Lens or ElementType.Prism or ElementType.BeamSplitter
            or ElementType.Dichroic or ElementType.Filter => "ObGlassTint",
        ElementType.Mirror => "ObMirrorCoating",
        ElementType.Aperture or ElementType.Dump => "ObMountAnodized",
        ElementType.Grating => "ObBrandStroke1",
        ElementType.Screen or ElementType.Fluorophore => "ObNeutralStrokeAccessible",
        _ => "ObNeutralForeground2",
    });

    // ── 场景元件列表 ────────────────────────────────────────────────────────

    private void RebuildElementList()
    {
        ElementListHost.Children.Clear();
        ElementCount.Text = _scene.Elements.Count.ToString(CultureInfo.InvariantCulture);
        double thin = (double)App.Current.Resources["ObStrokeThin"];
        double xs = (double)App.Current.Resources["ObSpacingXS"];
        double s = (double)App.Current.Resources["ObSpacingS"];
        double fs200 = (double)App.Current.Resources["ObFontSizeBase200"];
        double fs300 = (double)App.Current.Resources["ObFontSizeBase300"];

        foreach (var el in _scene.Elements)
        {
            bool selected = el.Id == _selectedId;
            var row = new Border
            {
                Height = (double)App.Current.Resources["ObHeightRow"],
                CornerRadius = (CornerRadius)App.Current.Resources["ObCornerMedium"],
                Padding = new Thickness(s, 0, xs, 0),
                Background = selected ? TBrush("ObBrandBackground2") : new SolidColorBrush(Colors.Transparent),
                BorderBrush = selected ? TBrush("ObBrandStroke1") : new SolidColorBrush(Colors.Transparent),
                BorderThickness = selected ? new Thickness(thin) : new Thickness(0),
            };

            var g = new Grid { ColumnSpacing = xs };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(s) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            g.Children.Add(new Ellipse
            {
                Width = s,
                Height = s,
                Fill = DotBrush(el),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var name = new TextBlock
            {
                Text = el.Name,
                FontSize = fs300,
                FontWeight = selected ? new FontWeight(600) : new FontWeight(400),
                Foreground = el.Visible ? TBrush("ObNeutralForeground1") : TBrush("ObNeutralForegroundDisabled"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(name, 1);
            g.Children.Add(name);

            var vis = new Button
            {
                Content = el.Visible ? "隐" : "显",
                FontSize = fs200,
                Padding = new Thickness(xs, 0, xs, 0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
            };
            AutomationProperties.SetName(vis, "显示/隐藏");
            vis.Click += (_, _) => ToggleVisibility(el.Id);
            Grid.SetColumn(vis, 2);
            g.Children.Add(vis);

            var del = new Button
            {
                Content = "删",
                FontSize = fs200,
                Padding = new Thickness(xs, 0, xs, 0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Foreground = TBrush("ObBrandForeground1"),
            };
            AutomationProperties.SetName(del, "删除（Delete）");
            del.Click += (_, _) => DeleteElement(el.Id);
            Grid.SetColumn(del, 3);
            g.Children.Add(del);

            row.Child = g;
            row.Tapped += (_, e) => { Select(el.Id); e.Handled = true; };
            ElementListHost.Children.Add(row);
        }
    }

    // ── 属性面板（数据驱动） ────────────────────────────────────────────────

    private TextBlock GroupHeader(string text) => new()
    {
        Text = text,
        FontSize = (double)App.Current.Resources["ObFontSizeBase300"],
        FontWeight = new FontWeight(600),
        Foreground = TBrush("ObNeutralForeground2"),
        Margin = new Thickness(0, (double)App.Current.Resources["ObSpacingS"], 0,
            (double)App.Current.Resources["ObSpacingXS"]),
    };

    private StackPanel FieldRow(string label)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, (double)App.Current.Resources["ObSpacingXS"]),
        };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Width = (double)App.Current.Resources["ObPropLabelWidth"],
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }

    private void RebuildProps()
    {
        PropsHost.Children.Clear();
        _colorBox = null;
        var el = _scene.FindById(_selectedId ?? string.Empty);
        if (el is null)
        {
            SelNameText.Text = string.Empty;
            foreach (var tip in new[]
            {
                "点元件上方的浮动条、左侧列表或画布中的元件即可选中",
                "选中后用浮动条或方向键微调六个自由度（1 mm / 1°，Shift 精调 0.1）",
                "Esc 取消选中 · Delete 删除 · 拖拽时按住 Shift 锁轴",
            })
                PropsHost.Children.Add(new TextBlock
                {
                    Text = tip,
                    FontSize = (double)App.Current.Resources["ObFontSizeBase400"],
                    Foreground = TBrush("ObNeutralForeground2"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, (double)App.Current.Resources["ObSpacingS"]),
                });
            return;
        }

        SelNameText.Text = el.Name;

        // 名称
        PropsHost.Children.Add(GroupHeader("名称"));
        var nameBox = new TextBox { Text = el.Name, Height = (double)App.Current.Resources["ObHeightControl"] };
        nameBox.TextChanged += (_, _) =>
        {
            el.Name = nameBox.Text;
            if (_huds.TryGetValue(el.Id, out var hud)) hud.SetName(el.Name);
            RebuildElementList();
        };
        var nameRow = FieldRow("");
        nameRow.Children.Add(nameBox);
        PropsHost.Children.Add(nameRow);

        // 位姿 6 项
        PropsHost.Children.Add(GroupHeader("位姿"));
        AddNumber(PropsHost, "X 位置", el.Pos.X, "mm", 1, -600, 600, v => el.Pos = new Vector3((float)v, el.Pos.Y, el.Pos.Z));
        AddNumber(PropsHost, "Y 位置", el.Pos.Y, "mm", 1, -400, 400, v => el.Pos = new Vector3(el.Pos.X, (float)v, el.Pos.Z));
        AddHeightRow(el);
        AddNumber(PropsHost, "方位角", el.Yaw, "°", 1, null, null, v => el.Yaw = v);
        AddNumber(PropsHost, "俯仰角", el.Pitch, "°", 1, null, null, v => el.Pitch = v);
        AddNumber(PropsHost, "滚转", el.Roll, "°", 1, null, null, v => el.Roll = v);

        // schema 参数与结构件（Group == "引擎" 的字段不进属性面板，见勘误裁决 §3-2）
        var schema = ElementSchemas.Get(el.Type);
        foreach (var group in schema.Params.Where(p => p.Group != "引擎").GroupBy(p => p.Group))
        {
            PropsHost.Children.Add(GroupHeader(group.Key == "结构件" ? "结构件 (Thorlabs 风格)" : group.Key));
            foreach (var spec in group)
                AddSpec(PropsHost, el, spec);
        }

        // BOM 型号
        var bom = PartCatalog.BomItems(el);
        if (bom.Count > 0)
        {
            PropsHost.Children.Add(GroupHeader("BOM 型号"));
            var wrap = new WrapPanel();
            foreach (var item in bom)
            {
                var chip = new Border
                {
                    Background = TBrush("ObNeutralBackground3"),
                    BorderBrush = TBrush("ObNeutralStroke1"),
                    BorderThickness = new Thickness((double)App.Current.Resources["ObStrokeThin"]),
                    CornerRadius = (CornerRadius)App.Current.Resources["ObCornerSmall"],
                    Padding = new Thickness((double)App.Current.Resources["ObSpacingXS"],
                        (double)App.Current.Resources["ObSpacingXXS"],
                        (double)App.Current.Resources["ObSpacingXS"],
                        (double)App.Current.Resources["ObSpacingXXS"]),
                    Margin = new Thickness((double)App.Current.Resources["ObSpacingXS"]),
                };
                chip.Child = new TextBlock
                {
                    Text = item,
                    FontFamily = (FontFamily)App.Current.Resources["ObMonoFont"],
                    FontSize = (double)App.Current.Resources["ObFontSizeBase100"],
                    Foreground = TBrush("ObNeutralForeground3"),
                };
                wrap.Children.Add(chip);
            }
            PropsHost.Children.Add(wrap);
        }

        // 非光源：理想像标记
        if (!Scene.IsSource(el.Type))
        {
            var chk = new CheckBox
            {
                Content = "理想像标记",
                IsChecked = el.GetBool("showImage", true),
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            };
            chk.Click += (_, _) => el.Params.Set("showImage", chk.IsChecked == true);
            PropsHost.Children.Add(chk);
        }
    }

    private void AddNumber(StackPanel host, string label, double value, string unit,
        double step, double? min, double? max, Action<double> onChanged)
    {
        var row = FieldRow(label);
        var box = new NumberBox
        {
            Value = value,
            SmallChange = step,
            LargeChange = 0.1,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        if (min.HasValue) box.Minimum = min.Value;
        if (max.HasValue) box.Maximum = max.Value;
        box.ValueChanged += (_, e) => onChanged(e.NewValue);
        row.Children.Add(box);
        row.Children.Add(new TextBlock
        {
            Text = unit,
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness((double)App.Current.Resources["ObSpacingXS"], 0, 0, 0),
        });
        host.Children.Add(row);
    }

    private void AddSpec(StackPanel host, OpticalElement el, ParamSpec spec)
    {
        var row = FieldRow(spec.Label);
        switch (spec.Kind)
        {
            case ParamKind.Number:
            {
                double step = spec.Step ?? 0.01;
                var box = new NumberBox
                {
                    Value = el.GetDouble(spec.Key, spec.Default is double d ? d : 0d),
                    SmallChange = step,
                    LargeChange = 0.1,
                    Height = (double)App.Current.Resources["ObHeightControl"],
                };
                if (spec.Min.HasValue) box.Minimum = spec.Min.Value;
                if (spec.Max.HasValue) box.Maximum = spec.Max.Value;
                box.ValueChanged += (_, e) =>
                {
                    if (!double.IsFinite(e.NewValue)) return;
                    el.Params.Set(spec.Key, e.NewValue);
                    AfterSpecChange(el, spec.Key);
                };
                row.Children.Add(box);
                if (spec.Unit.Length > 0)
                    row.Children.Add(new TextBlock
                    {
                        Text = spec.Unit,
                        FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                        Foreground = TBrush("ObNeutralForeground3"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness((double)App.Current.Resources["ObSpacingXS"], 0, 0, 0),
                    });
                break;
            }
            case ParamKind.Checkbox:
            {
                var chk = new CheckBox
                {
                    IsChecked = el.GetBool(spec.Key, spec.Default is bool b && b),
                    FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                };
                chk.Click += (_, _) =>
                {
                    el.Params.Set(spec.Key, chk.IsChecked == true);
                    AfterSpecChange(el, spec.Key);
                };
                row.Children.Add(chk);
                break;
            }
            case ParamKind.Select:
            {
                var options = (spec.Options ?? Array.Empty<string>()).ToArray();
                var combo = new ComboBox
                {
                    ItemsSource = options.Select(o => Labels.Option(spec.Key, o)).ToArray(),
                    SelectedIndex = Array.IndexOf(options,
                        el.GetString(spec.Key, spec.Default as string ?? options.FirstOrDefault() ?? "")),
                    Height = (double)App.Current.Resources["ObHeightControl"],
                };
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedIndex < 0 || combo.SelectedIndex >= options.Length) return;
                    string before = el.GetString(spec.Key, string.Empty);
                    string next = options[combo.SelectedIndex];
                    if (string.Equals(before, next, StringComparison.Ordinal)) return;
                    el.Params.Set(spec.Key, next);
                    AfterSpecChange(el, spec.Key);
                };
                row.Children.Add(combo);
                break;
            }
            case ParamKind.Text:
            {
                var text = new TextBox
                {
                    Text = el.GetString(spec.Key, spec.Default as string ?? string.Empty),
                    Height = (double)App.Current.Resources["ObHeightControl"],
                };
                if (spec.Key == "color") _colorBox = text;
                text.TextChanged += (_, _) =>
                {
                    el.Params.Set(spec.Key, text.Text);
                    AfterSpecChange(el, spec.Key);
                };
                row.Children.Add(text);
                break;
            }
        }
        host.Children.Add(row);
    }

    // ── 理想成像面板 ────────────────────────────────────────────────────────

    private static string FmtS(double x) => double.IsFinite(x)
        ? x.ToString("0.0", CultureInfo.InvariantCulture)
        : x < 0 ? "-∞" : "∞";

    private static string FmtM(double x) => double.IsFinite(x)
        ? (Math.Abs(x) > 999 ? "∞" : x.ToString("0.000", CultureInfo.InvariantCulture))
        : x < 0 ? "-∞" : "∞";

    private void RebuildImaging()
    {
        ImagingHost.Children.Clear();
        var imgs = Imaging.ComputeImaging(_scene);
        if (imgs.Count == 0)
        {
            ImagingHost.Children.Add(new TextBlock
            {
                Text = "无透镜",
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                Foreground = TBrush("ObNeutralForeground3"),
            });
            return;
        }

        var grid = new Grid { ColumnSpacing = (double)App.Current.Resources["ObSpacingXS"] };
        for (int i = 0; i < 4; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = i == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
            });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] heads = ["透镜", "物距 s", "像距 s′", "放大率 m"];
        for (int c = 0; c < heads.Length; c++)
        {
            var tb = new TextBlock
            {
                Text = heads[c],
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                FontWeight = new FontWeight(500),
                Foreground = TBrush("ObNeutralForeground2"),
            };
            Grid.SetColumn(tb, c);
            grid.Children.Add(tb);
        }

        int r = 1;
        foreach (var img in imgs)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string name = Regex.Replace(_scene.FindById(img.LensId)?.Name ?? string.Empty, @"^薄透镜 ?", "透");
            string[] cells =
            [
                name,
                FmtS(img.S),
                img.Real ? FmtS(img.Sp) : FmtS(img.Sp) + " (虚)",
                FmtM(img.M),
            ];
            for (int c = 0; c < cells.Length; c++)
            {
                var tb = new TextBlock
                {
                    Text = cells[c],
                    FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                    Foreground = !img.Real && c == 2 ? TBrush("ObMountBrass") : TBrush("ObNeutralForeground1"),
                    TextWrapping = TextWrapping.Wrap,
                };
                // WinUI 不允许把 FontFamily 设为 null（会抛 COMException）；名称列保留默认字体。
                if (c > 0) tb.FontFamily = (FontFamily)App.Current.Resources["ObNumericFont"];
                Grid.SetColumn(tb, c);
                Grid.SetRow(tb, r);
                grid.Children.Add(tb);
            }
            r++;
        }
        ImagingHost.Children.Add(grid);
    }

    // ── 光屏取景窗 ──────────────────────────────────────────────────────────

    private void UpdateInset()
    {
        InsetCanvas.Children.Clear();
        // 取当前选中的光屏；未选中则在所有可见光屏里取命中光斑最多的那个。
        var screens = _scene.Elements.Where(e => e.Type == ElementType.Screen && e.Visible).ToList();
        var target = _selectedId is not null
            ? screens.FirstOrDefault(e => string.Equals(e.Id, _selectedId, StringComparison.Ordinal))
            : null;
        target ??= screens
            .OrderByDescending(e => _trace is not null && _trace.ScreenHits.TryGetValue(e.Id, out var sh)
                ? sh.Count
                : -1)
            .FirstOrDefault();
        if (target is null)
        {
            InsetLabel.Text = "无光屏";
            return;
        }

        var spots = _trace is not null && _trace.ScreenHits.TryGetValue(target.Id, out var sh)
            ? sh
            : (IReadOnlyList<ScreenHit>)Array.Empty<ScreenHit>();
        InsetLabel.Text = $"{target.Name} · {spots.Count} 光斑（原始）";

        float cw = (float)(InsetCanvas.ActualWidth > 0
            ? InsetCanvas.ActualWidth
            : (double)App.Current.Resources["ObInsetWidth"] - 4);
        float ch = (float)(InsetCanvas.ActualHeight > 0
            ? InsetCanvas.ActualHeight
            : (double)App.Current.Resources["ObInsetHeight"]
              - (double)App.Current.Resources["ObInsetTitleHeight"] - 4);
        float sw = (float)target.GetDouble("width", 80);
        float sh2 = (float)target.GetDouble("height", 80);
        float scale = Math.Min((cw - 28f) / Math.Max(sw, 1f), (ch - 28f) / Math.Max(sh2, 1f));
        float cx = cw / 2f, cy = ch / 2f;

        var frame = new Rectangle
        {
            Width = sw * scale,
            Height = sh2 * scale,
            Stroke = TBrush("ObNeutralStroke1"),
            StrokeThickness = (double)App.Current.Resources["ObStrokeThin"],
        };
        Canvas.SetLeft(frame, cx - frame.Width / 2);
        Canvas.SetTop(frame, cy - frame.Height / 2);
        InsetCanvas.Children.Add(frame);

        foreach (var hit in spots)
        {
            double alpha = Math.Clamp(Math.Sqrt(hit.Intensity), 0.15, 1.0);
            var c = hit.Color;
            var brush = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Round(alpha * 255),
                (byte)Math.Clamp(c.R * 255f, 0f, 255f),
                (byte)Math.Clamp(c.G * 255f, 0f, 255f),
                (byte)Math.Clamp(c.B * 255f, 0f, 255f)));
            var dot = new Ellipse { Width = 4.4, Height = 4.4, Fill = brush };
            Canvas.SetLeft(dot, cx + hit.Uv.X * scale - 2.2);
            Canvas.SetTop(dot, cy - hit.Uv.Y * scale - 2.2);
            InsetCanvas.Children.Add(dot);
        }
    }

    // ── 浮动控制条 ──────────────────────────────────────────────────────────

    private void EnsureHuds()
    {
        var visible = _scene.Elements.Where(e => e.Visible).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var dead in _huds.Keys.Where(k => !visible.Contains(k)).ToArray())
        {
            HudCanvas.Children.Remove(_huds[dead]);
            _huds.Remove(dead);
        }
        foreach (var el in _scene.Elements.Where(e => e.Visible))
        {
            if (!_huds.TryGetValue(el.Id, out var hud))
            {
                hud = new FloatingElementControl { ElementId = el.Id };
                hud.SelectRequested += id => Select(id);
                hud.DeselectRequested += id => { if (_selectedId == id) Select(null); };
                hud.StepRequested += (id, key, delta, fine) => Step(id, key, delta, fine);
                hud.HoldChanged += holding =>
                {
                    _hudFrozen = holding;
                    if (!holding) Refresh(false);
                };
                HudCanvas.Children.Add(hud);
                _huds[el.Id] = hud;
            }
            hud.SetName(el.Name);
            hud.SetDot(DotBrush(el));
        }
    }

    private void ClearHuds()
    {
        foreach (var hud in _huds.Values) hud.Visibility = Visibility.Collapsed;
    }

    private void UpdateHudValues()
    {
        foreach (var kv in _huds)
        {
            var el = _scene.FindById(kv.Key);
            if (el is not null) kv.Value.UpdateValues(el);
        }
    }

    private void UpdateHudSelection()
    {
        foreach (var kv in _huds)
        {
            bool selected = kv.Key == _selectedId;
            kv.Value.SetSelected(selected);
            kv.Value.Visibility = _showHud ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetZIndex(kv.Value, selected ? 2 : 1);
        }
    }

    /// <summary>把每个元件的包围盒 8 角投影到屏幕，摆放浮动条；相机背面/画布外则隐藏。</summary>
    private void UpdateHudPositions()
    {
        if (!_ready || _hudFrozen || _renderScene is null) return;
        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        if (w <= 0 || h <= 0) return;
        float aspect = w / h;

        foreach (var kv in _huds)
        {
            var control = kv.Value;
            if (control.Visibility != Visibility.Visible) continue;

            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
            foreach (var mesh in _renderScene.Meshes)
            {
                if (!string.Equals(mesh.Tag, kv.Key, StringComparison.Ordinal)) continue;
                foreach (var p in mesh.Positions)
                {
                    minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X);
                    minY = MathF.Min(minY, p.Y); maxY = MathF.Max(maxY, p.Y);
                    minZ = MathF.Min(minZ, p.Z); maxZ = MathF.Max(maxZ, p.Z);
                }
            }
            if (float.IsPositiveInfinity(minX))
            {
                control.Visibility = Visibility.Collapsed;
                continue;
            }

            float cx = 0f, top = float.PositiveInfinity, bottom = float.NegativeInfinity;
            bool front = false;
            int count = 0;
            foreach (float x in new[] { minX, maxX })
                foreach (float yy in new[] { minY, maxY })
                    foreach (float z in new[] { minZ, maxZ })
                    {
                        var corner = new Vector3(x, yy, z);
                        if (CameraMath.ClipW(_camera, corner, aspect) > 0f) front = true;
                        var pt = CameraMath.WorldToScreen(_camera, corner, w, h);
                        cx += pt.X;
                        top = MathF.Min(top, pt.Y);
                        bottom = MathF.Max(bottom, pt.Y);
                        count++;
                    }
            cx /= Math.Max(1, count);
            if (!front || cx < -40f || cx > w + 40f)
            {
                control.Visibility = Visibility.Collapsed;
                continue;
            }
            control.Visibility = Visibility.Visible;

            bool selected = kv.Key == _selectedId;
            // 资源以 double 装箱；不能直接拆箱成 float（会抛 InvalidCastException）。
            float bw = selected ? (float)(double)App.Current.Resources["ObHudWidth"] : 60f;
            float bh = selected ? 230f : 32f;
            double left = Math.Clamp(cx - bw / 2f, 4f, Math.Max(4f, w - bw - 4f));
            double topPos = top - 10f - bh;
            if (topPos < 4f) topPos = Math.Min(h - bh - 4f, bottom + 10f);
            Canvas.SetLeft(control, left);
            Canvas.SetTop(control, topPos);
        }
        UpdateForkPopPosition();
    }
}
