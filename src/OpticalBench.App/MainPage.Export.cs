using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpticalBench.Core.Export;
using OpticalBench.Render;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace OpticalBench.App;

/// <summary>导出部分：型号清单（CSV）与当前视角的场景图片（PNG）。</summary>
public sealed partial class MainPage
{
    private void ExportButton_Click(object sender, RoutedEventArgs e) => _ = ShowExportDialogAsync();

    private async Task ShowExportDialogAsync()
    {
        var dialog = new ContentDialog
        {
            Title = "导出",
            Content = new TextBlock
            {
                Text = "型号清单：结构件按型号、光学件按类型归并计数，可直接当采购表。\n场景图片：按当前视角与显示开关导出一张 PNG。",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "型号清单（CSV）",
            SecondaryButtonText = "场景图片（PNG）",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary) await ExportBomAsync();
        else if (result == ContentDialogResult.Secondary) await ExportPngAsync();
    }

    /// <summary>导出文件名主干：优先当前项目名，去掉文件名非法字符。</summary>
    private string SuggestExportBaseName()
    {
        string name = string.IsNullOrWhiteSpace(_currentProjectName) ? "光学平台" : _currentProjectName!;
        foreach (char c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Trim();
    }

    private async Task ExportBomAsync()
    {
        try
        {
            var rows = BomExport.Build(_scene);
            if (rows.Count == 0)
            {
                _statusExtra = "场景里还没有元件，没有可导出的型号清单";
                UpdateStatus();
                return;
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"{SuggestExportBaseName()}-型号清单",
            };
            InitPicker(picker);
            picker.FileTypeChoices.Add("CSV 表格", new List<string> { ".csv" });
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            // 带 UTF-8 BOM，Excel 直接双击打开中文不乱码
            string csv = BomExport.ToCsv(rows);
            byte[] bytes = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv)];
            await FileIO.WriteBytesAsync(file, bytes);
            _statusExtra = $"已导出型号清单：{file.Name}（{rows.Count} 行）";
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _statusExtra = $"导出型号清单失败：{ex.Message}";
            UpdateStatus();
        }
    }

    private async Task ExportPngAsync()
    {
        try
        {
            if (_renderScene is null)
            {
                _statusExtra = "场景还没准备好，稍后再试";
                UpdateStatus();
                return;
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = $"{SuggestExportBaseName()}-场景",
            };
            InitPicker(picker);
            picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            // 按视口宽高比导出 2 倍分辨率：宽度取视口的 2 倍并钳在 1600–3200，线宽按 dpr 2 保持与屏幕一致的比例
            double vw = Math.Max(1, Viewport.ActualWidth), vh = Math.Max(1, Viewport.ActualHeight);
            int width = (int)Math.Clamp(Math.Round(vw * 2), 1600, 3200);
            int height = (int)Math.Clamp(Math.Round(width * vh / vw), 400, 3200);
            var image = _renderer.RenderToImage(_renderScene, _camera, width, height, 2f);
            byte[] png = PngWriter.EncodeBgra(image.Pixels, image.Width, image.Height, image.Stride);
            await FileIO.WriteBytesAsync(file, png);
            _host?.Invalidate();   // 离屏渲染改过目标尺寸，让屏上下一帧按视口尺寸重建
            _statusExtra = $"已导出场景图片：{file.Name}（{image.Width}×{image.Height}）";
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _statusExtra = $"导出场景图片失败：{ex.Message}";
            UpdateStatus();
        }
    }
}
