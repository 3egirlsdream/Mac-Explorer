using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using MacExplorer.Assets;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views.Dialogs;

public partial class ConversionOptionsDialog : DialogWindow
{
    private readonly ConversionDialogPayload _payload;
    private readonly List<FileConversionFormat> _formats = [];
    private readonly List<(string Name, string Path)> _orderedFiles = [];
    private double _imageRatio = 1;
    private bool _updatingDimensions = true;
    private bool _subfolderTouched;

    private string _resizeMode = "original";
    private string _pdfLayout = "fit-image";
    private int _pdfDpi = 144;
    private string _pdfCompressLevel = "balanced";
    private string _videoPreset = "balanced";
    private string _videoCodec = "h264";
    private int _audioBitrate = 192;
    private int _gifFps = 10;
    private int _gifMaxWidth = 640;

    public ConversionOptionsDialog() : this(new ConversionDialogPayload()) { }

    public ConversionOptionsDialog(ConversionDialogPayload payload)
    {
        _payload = payload;
        InitializeComponent();
        for (var i = 0; i < payload.FilePaths.Length; i++)
        {
            var name = i < payload.FileNames.Length ? payload.FileNames[i] : Path.GetFileName(payload.FilePaths[i]);
            _orderedFiles.Add((name, payload.FilePaths[i]));
        }
        foreach (var raw in payload.AvailableFormats)
            if (Enum.TryParse<FileConversionFormat>(raw, ignoreCase: true, out var format))
                _formats.Add(format);

        if (payload.ImageWidth is > 0 && payload.ImageHeight is > 0)
        {
            _imageRatio = (double)payload.ImageWidth.Value / payload.ImageHeight.Value;
            var scale = Math.Min(1d, Math.Min(8192d / Math.Max(payload.ImageWidth.Value, payload.ImageHeight.Value),
                Math.Sqrt(32_000_000d / ((double)payload.ImageWidth.Value * payload.ImageHeight.Value))));
            WidthInput.Value = Math.Max(1, (int)Math.Floor(payload.ImageWidth.Value * scale));
            HeightInput.Value = Math.Max(1, (int)Math.Floor(payload.ImageHeight.Value * scale));
        }
        else
        {
            WidthInput.Value = 1920;
            HeightInput.Value = 1080;
        }
        _updatingDimensions = false;
        SubfolderToggle.IsChecked = payload.DefaultSubfolder;
        SubfolderToggle.IsCheckedChanged += (_, _) => _subfolderTouched = true;
        ExportAllSheetsToggle.IsCheckedChanged += (_, _) =>
        {
            if (!_subfolderTouched && SelectedFormat is FileConversionFormat.Csv or FileConversionFormat.Tsv or FileConversionFormat.Json)
                SubfolderToggle.IsChecked = ExportAllSheetsToggle.IsChecked == true;
        };

        ApplyLocalization();
        PopulateFormatCombo();
        RenderReorderList();
        UpdateVisibleSections();

        var language = LocalizationService.Current;
        if (language != null)
        {
            language.LanguageChanged += OnLanguageChanged;
            Closed += (_, _) => language.LanguageChanged -= OnLanguageChanged;
        }
    }

    internal FileConversionFormat SelectedFormat
        => FormatCombo.SelectedIndex >= 0 && FormatCombo.SelectedIndex < _formats.Count
            ? _formats[FormatCombo.SelectedIndex]
            : _formats.FirstOrDefault();

    private void OnLanguageChanged()
    {
        var previous = SelectedFormat;
        ApplyLocalization();
        PopulateFormatCombo(previous);
        UpdateVisibleSections();
    }

    private void ApplyLocalization()
    {
        var baseTitle = LocalizationText.Get("文件转换");
        var suffix = _payload.FileNames.Length switch
        {
            0 => "",
            1 => " · " + _payload.FileNames[0],
            _ => " · " + LocalizationText.Get("{0} 个文件", _payload.FileNames.Length)
        };
        Title = baseTitle + suffix;
        TitleBarText.Text = Title;

        TargetFormatLabel.Text = LocalizationText.Get("目标格式");
        QualityLabel.Text = LocalizationText.Get("画质");
        ResizeModeLabel.Text = LocalizationText.Get("尺寸");
        BtnResizeOriginal.Content = LocalizationText.Get("原尺寸");
        BtnResizeScale.Content = LocalizationText.Get("按比例");
        BtnResizeMaxEdge.Content = LocalizationText.Get("限制长边");
        BtnResizeExact.Content = LocalizationText.Get("自定义");
        ScalePercentLabel.Text = LocalizationText.Get("缩放比例");
        MaxEdgeLabel.Text = LocalizationText.Get("最长边");
        ExactSizeLabel.Text = LocalizationText.Get("宽高");
        StripMetadataLabel.Text = LocalizationText.Get("去除位置与相机信息");
        ToolTip.SetTip(StripMetadataRow, LocalizationText.Get("导出时移除 GPS 定位、相机型号等 EXIF 元数据"));

        PdfLayoutLabel.Text = LocalizationText.Get("页面布局");
        BtnPdfFitImage.Content = LocalizationText.Get("按图片尺寸");
        BtnPdfA4.Content = LocalizationText.Get("A4 居中");
        PdfReorderLabel.Text = LocalizationText.Get("合并顺序");
        PdfPageRangeLabel.Text = LocalizationText.Get("页码范围");
        PdfPageRangeBox.PlaceholderText = LocalizationText.Get("全部（例如 1-5, 8）");
        PdfDpiLabel.Text = LocalizationText.Get("清晰度");
        BtnDpi144.Content = LocalizationText.Get("标准");
        BtnDpi216.Content = LocalizationText.Get("高清");
        BtnDpi300.Content = LocalizationText.Get("打印");
        PdfCompressLabel.Text = LocalizationText.Get("压缩强度");
        BtnPdfLight.Content = LocalizationText.Get("轻度");
        BtnPdfBalanced.Content = LocalizationText.Get("均衡");
        BtnPdfSmall.Content = LocalizationText.Get("极小");
        PdfOcrLabel.Text = LocalizationText.Get("扫描页自动文字识别 (OCR)");

        ExportAllSheetsLabel.Text = LocalizationText.Get("导出全部工作表");
        NormalizeLineEndingsLabel.Text = LocalizationText.Get("统一为 LF 换行符");

        VideoPresetLabel.Text = LocalizationText.Get("画质预设");
        BtnVideoHigh.Content = LocalizationText.Get("高画质");
        BtnVideoBalanced.Content = LocalizationText.Get("均衡 1080p");
        BtnVideoSmall.Content = LocalizationText.Get("紧凑 720p");
        VideoCodecLabel.Text = LocalizationText.Get("视频编码");
        AudioBitrateLabel.Text = LocalizationText.Get("音频码率");
        GifFpsLabel.Text = LocalizationText.Get("帧率");
        GifWidthLabel.Text = LocalizationText.Get("最大宽度");
        GifSecondsLabel.Text = LocalizationText.Get("时长上限");
        GifSecondsUnit.Text = LocalizationText.Get("秒");

        SubfolderLabel.Text = LocalizationText.Get("输出到独立子文件夹");
        CancelButton.Content = LocalizationText.Get("ui.094");
        ConfirmButton.Content = LocalizationText.Get("开始转换");
    }

    private void PopulateFormatCombo(FileConversionFormat? preferred = null)
    {
        var items = _formats.Select(FormatDisplayName).ToArray();
        FormatCombo.ItemsSource = items;
        var target = preferred ?? (Enum.TryParse<FileConversionFormat>(_payload.DefaultFormat, true, out var parsed)
            ? parsed : _formats.FirstOrDefault());
        var index = _formats.IndexOf(target);
        FormatCombo.SelectedIndex = index >= 0 ? index : (_formats.Count > 0 ? 0 : -1);
    }

    internal static string FormatDisplayName(FileConversionFormat format) => format switch
    {
        FileConversionFormat.Png => "PNG",
        FileConversionFormat.Jpg => "JPG",
        FileConversionFormat.Webp => "WebP",
        FileConversionFormat.Heic => "HEIC",
        FileConversionFormat.Tiff => "TIFF",
        FileConversionFormat.Ico => LocalizationText.Get("Windows 图标 (.ico)"),
        FileConversionFormat.Icns => LocalizationText.Get("macOS 图标 (.icns)"),
        FileConversionFormat.ImagesToPdf => LocalizationText.Get("合并为 PDF (.pdf)"),
        FileConversionFormat.PdfMerge => LocalizationText.Get("合并为单个 PDF (.pdf)"),
        FileConversionFormat.PdfCompress => LocalizationText.Get("压缩瘦身 PDF (.pdf)"),
        FileConversionFormat.PdfToPng => LocalizationText.Get("逐页导出 PNG"),
        FileConversionFormat.PdfToJpg => LocalizationText.Get("逐页导出 JPG"),
        FileConversionFormat.PdfToTxt => LocalizationText.Get("提取纯文本 (.txt)"),
        FileConversionFormat.PdfToMarkdown => LocalizationText.Get("提取 Markdown (.md)"),
        FileConversionFormat.Pdf => "PDF (.pdf)",
        FileConversionFormat.Docx => "Word (.docx)",
        FileConversionFormat.Html => LocalizationText.Get("独立网页 (.html)"),
        FileConversionFormat.Markdown => "Markdown (.md)",
        FileConversionFormat.Txt => LocalizationText.Get("纯文本 (.txt)"),
        FileConversionFormat.Xlsx => "Excel (.xlsx)",
        FileConversionFormat.Csv => "CSV (.csv)",
        FileConversionFormat.Tsv => "TSV (.tsv)",
        FileConversionFormat.Json => "JSON (.json)",
        FileConversionFormat.Yaml => "YAML (.yaml)",
        FileConversionFormat.Xml => "XML (.xml)",
        FileConversionFormat.Utf8 => LocalizationText.Get("UTF-8 编码文本"),
        FileConversionFormat.Mp4 => "MP4 (.mp4)",
        FileConversionFormat.M4a => LocalizationText.Get("M4A 音频 (.m4a)"),
        FileConversionFormat.Wav => LocalizationText.Get("WAV 无损音频 (.wav)"),
        FileConversionFormat.Gif => LocalizationText.Get("GIF 动图 (.gif)"),
        FileConversionFormat.VideoFramePng => LocalizationText.Get("封面截图 (.png)"),
        _ => format.ToString()
    };

    private void OnFormatSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        ErrorText.IsVisible = false;
        if (!_subfolderTouched)
        {
            SubfolderToggle.IsChecked = SelectedFormat is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg
                || (_payload.Category == "spreadsheet" && ExportAllSheetsToggle.IsChecked == true);
        }
        if (SelectedFormat is FileConversionFormat.Webp or FileConversionFormat.Heic && QualitySlider.Value == 90)
            QualitySlider.Value = 85;
        else if (SelectedFormat == FileConversionFormat.Jpg && QualitySlider.Value == 85)
            QualitySlider.Value = 90;
        UpdateVisibleSections();
    }

    private void UpdateVisibleSections()
    {
        var format = SelectedFormat;

        var isImageRaster = format is FileConversionFormat.Png or FileConversionFormat.Jpg
            or FileConversionFormat.Webp or FileConversionFormat.Heic or FileConversionFormat.Tiff;
        var isIcon = format is FileConversionFormat.Ico or FileConversionFormat.Icns;
        ImageOptionsGroup.IsVisible = isImageRaster || isIcon;
        QualityRow.IsVisible = format is FileConversionFormat.Jpg or FileConversionFormat.Webp or FileConversionFormat.Heic;
        ResizeModeRow.IsVisible = isImageRaster;
        ScalePercentRow.IsVisible = isImageRaster && _resizeMode == "scale";
        MaxEdgeRow.IsVisible = isImageRaster && _resizeMode == "max-edge";
        ExactSizeRow.IsVisible = isImageRaster && _resizeMode == "exact";
        StripMetadataRow.IsVisible = isImageRaster;
        SetDivider(ResizeModeRow, ScalePercentRow.IsVisible || MaxEdgeRow.IsVisible || ExactSizeRow.IsVisible || StripMetadataRow.IsVisible);
        SetDivider(QualityRow, ResizeModeRow.IsVisible || StripMetadataRow.IsVisible);

        var isPdf = format is FileConversionFormat.ImagesToPdf or FileConversionFormat.PdfMerge
            or FileConversionFormat.PdfCompress or FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg
            or FileConversionFormat.PdfToTxt or FileConversionFormat.PdfToMarkdown;
        PdfOptionsGroup.IsVisible = isPdf;
        PdfLayoutRow.IsVisible = format == FileConversionFormat.ImagesToPdf;
        PdfReorderRow.IsVisible = _payload.CanReorder && _orderedFiles.Count > 1
            && format is FileConversionFormat.ImagesToPdf or FileConversionFormat.PdfMerge;
        PdfPageRangeRow.IsVisible = format is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg;
        PdfDpiRow.IsVisible = format is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg;
        PdfCompressRow.IsVisible = format == FileConversionFormat.PdfCompress;
        PdfOcrRow.IsVisible = format is FileConversionFormat.PdfToTxt or FileConversionFormat.PdfToMarkdown;
        SetDivider(PdfLayoutRow, PdfReorderRow.IsVisible);
        SetDivider(PdfReorderRow, false);
        SetDivider(PdfPageRangeRow, PdfDpiRow.IsVisible);

        var isXlsxExport = _payload.Category == "spreadsheet"
            && format is FileConversionFormat.Csv or FileConversionFormat.Tsv or FileConversionFormat.Json;
        var isUtf8 = format == FileConversionFormat.Utf8;
        ExportAllSheetsRow.IsVisible = isXlsxExport;
        NormalizeLineEndingsRow.IsVisible = isUtf8;
        DocumentOptionsGroup.IsVisible = isXlsxExport || isUtf8;

        var isMedia = format is FileConversionFormat.Mp4 or FileConversionFormat.M4a or FileConversionFormat.Gif;
        MediaOptionsGroup.IsVisible = isMedia;
        VideoPresetRow.IsVisible = format == FileConversionFormat.Mp4;
        VideoCodecRow.IsVisible = format == FileConversionFormat.Mp4;
        AudioBitrateRow.IsVisible = format == FileConversionFormat.M4a;
        GifFpsRow.IsVisible = format == FileConversionFormat.Gif;
        GifWidthRow.IsVisible = format == FileConversionFormat.Gif;
        GifSecondsRow.IsVisible = format == FileConversionFormat.Gif;
    }

    private static void SetDivider(Border border, bool hasDivider)
    {
        if (hasDivider)
        {
            if (!border.Classes.Contains("settings-divider")) border.Classes.Add("settings-divider");
        }
        else border.Classes.Remove("settings-divider");
    }

    private void RenderReorderList()
    {
        ReorderListPanel.Children.Clear();
        for (var i = 0; i < _orderedFiles.Count; i++)
        {
            var index = i;
            var item = _orderedFiles[i];
            var row = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("20,*,Auto,Auto"),
                ColumnSpacing = 4,
                Margin = new Thickness(0, 1)
            };
            row.Children.Add(new TextBlock
            {
                Text = (i + 1).ToString(),
                Classes = { "settings-description" },
                VerticalAlignment = VerticalAlignment.Center
            });
            var nameText = new TextBlock
            {
                Text = item.Name,
                Classes = { "settings-label" },
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameText, 1);
            row.Children.Add(nameText);

            var upBtn = new AppButton
            {
                Classes = { "icon-action" },
                IsEnabled = index > 0,
                Width = 24,
                Height = 24,
                Content = new PathIcon { Data = Geometry.Parse(Icons.Up), Width = 12, Height = 12 }
            };
            upBtn.Click += (_, _) => MoveItem(index, index - 1);
            Grid.SetColumn(upBtn, 2);
            row.Children.Add(upBtn);

            var downBtn = new AppButton
            {
                Classes = { "icon-action" },
                IsEnabled = index < _orderedFiles.Count - 1,
                Width = 24,
                Height = 24,
                Content = new PathIcon { Data = Geometry.Parse(Icons.Down), Width = 12, Height = 12 }
            };
            downBtn.Click += (_, _) => MoveItem(index, index + 1);
            Grid.SetColumn(downBtn, 3);
            row.Children.Add(downBtn);

            ReorderListPanel.Children.Add(row);
        }
    }

    private void MoveItem(int from, int to)
    {
        if (to < 0 || to >= _orderedFiles.Count || from == to) return;
        (_orderedFiles[from], _orderedFiles[to]) = (_orderedFiles[to], _orderedFiles[from]);
        RenderReorderList();
    }

    private void OnQualityChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (QualityValueText != null)
            QualityValueText.Text = $"{(int)Math.Round(e.NewValue)}%";
    }

    private void OnResizeModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag) return;
        _resizeMode = tag;
        SetActiveSegment([BtnResizeOriginal, BtnResizeScale, BtnResizeMaxEdge, BtnResizeExact], button);
        UpdateVisibleSections();
    }

    private void OnPdfLayoutClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag) return;
        _pdfLayout = tag;
        SetActiveSegment([BtnPdfFitImage, BtnPdfA4], button);
    }

    private void OnPdfDpiClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag || !int.TryParse(tag, out var dpi)) return;
        _pdfDpi = dpi;
        SetActiveSegment([BtnDpi144, BtnDpi216, BtnDpi300], button);
    }

    private void OnPdfCompressClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag) return;
        _pdfCompressLevel = tag;
        SetActiveSegment([BtnPdfLight, BtnPdfBalanced, BtnPdfSmall], button);
    }

    private void OnVideoPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag) return;
        _videoPreset = tag;
        SetActiveSegment([BtnVideoHigh, BtnVideoBalanced, BtnVideoSmall], button);
    }

    private void OnVideoCodecClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag) return;
        _videoCodec = tag;
        SetActiveSegment([BtnCodecH264, BtnCodecHevc], button);
    }

    private void OnAudioBitrateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag || !int.TryParse(tag, out var bitrate)) return;
        _audioBitrate = bitrate;
        SetActiveSegment([BtnBitrate128, BtnBitrate192, BtnBitrate256, BtnBitrate320], button);
    }

    private void OnGifFpsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag || !int.TryParse(tag, out var fps)) return;
        _gifFps = fps;
        SetActiveSegment([BtnGif8, BtnGif10, BtnGif15], button);
    }

    private void OnGifWidthClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not AppButton button || button.Tag is not string tag || !int.TryParse(tag, out var width)) return;
        _gifMaxWidth = width;
        SetActiveSegment([BtnGif480, BtnGif640, BtnGif800], button);
    }

    private static void SetActiveSegment(AppButton[] buttons, AppButton active)
    {
        foreach (var button in buttons)
        {
            if (ReferenceEquals(button, active))
            {
                if (!button.Classes.Contains("active")) button.Classes.Add("active");
            }
            else button.Classes.Remove("active");
        }
    }

    private void OnWidthChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_updatingDimensions || WidthInput.Value == null || _payload.FileNames.Length != 1 || _payload.ImageWidth == null) return;
        _updatingDimensions = true;
        HeightInput.Value = Math.Clamp((decimal)Math.Round((double)WidthInput.Value / _imageRatio), 1, 8192);
        _updatingDimensions = false;
    }

    private void OnHeightChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_updatingDimensions || HeightInput.Value == null || _payload.FileNames.Length != 1 || _payload.ImageHeight == null) return;
        _updatingDimensions = true;
        WidthInput.Value = Math.Clamp((decimal)Math.Round((double)HeightInput.Value * _imageRatio), 1, 8192);
        _updatingDimensions = false;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var result = BuildParameters();
            Close(result);
        }
        catch (InvalidOperationException ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.IsVisible = true;
        }
    }

    internal Dictionary<string, JsonElement> BuildParameters()
    {
        if (_formats.Count == 0)
            throw new InvalidOperationException(LocalizationText.Get("当前文件没有可用的转换格式。"));

        var format = SelectedFormat;
        var parameters = new Dictionary<string, JsonElement>
        {
            ["targetFormat"] = JsonSerializer.SerializeToElement(format.ToString(), PluginJsonContext.Default.String),
            ["outputToSubfolder"] = JsonSerializer.SerializeToElement(SubfolderToggle.IsChecked == true, PluginJsonContext.Default.Boolean)
        };

        if (QualityRow.IsVisible)
            parameters["quality"] = JsonSerializer.SerializeToElement((int)Math.Round(QualitySlider.Value), PluginJsonContext.Default.Int32);

        if (ResizeModeRow.IsVisible)
        {
            parameters["resizeMode"] = JsonSerializer.SerializeToElement(_resizeMode, PluginJsonContext.Default.String);
            if (_resizeMode == "scale")
            {
                var scale = (int)(ScalePercentInput.Value ?? 100);
                if (scale is < 10 or > 200)
                    throw new InvalidOperationException(LocalizationText.Get("缩放比例须在 10% 到 200% 之间。"));
                parameters["scalePercent"] = JsonSerializer.SerializeToElement(scale, PluginJsonContext.Default.Int32);
            }
            else if (_resizeMode == "max-edge")
            {
                var edge = (int)(MaxEdgeInput.Value ?? 1920);
                if (edge is < 64 or > 8192)
                    throw new InvalidOperationException(LocalizationText.Get("最长边须在 64 到 8192 像素之间。"));
                parameters["maxEdge"] = JsonSerializer.SerializeToElement(edge, PluginJsonContext.Default.Int32);
            }
            else if (_resizeMode == "exact")
            {
                if (WidthInput.Value == null || HeightInput.Value == null)
                    throw new InvalidOperationException(LocalizationText.Get("请输入宽度和高度。"));
                var size = new ConversionImageSize((int)WidthInput.Value, (int)HeightInput.Value);
                size.Validate();
                parameters["width"] = JsonSerializer.SerializeToElement(size.Width, PluginJsonContext.Default.Int32);
                parameters["height"] = JsonSerializer.SerializeToElement(size.Height, PluginJsonContext.Default.Int32);
            }
        }

        if (StripMetadataRow.IsVisible)
            parameters["stripMetadata"] = JsonSerializer.SerializeToElement(StripMetadataToggle.IsChecked == true, PluginJsonContext.Default.Boolean);

        if (PdfLayoutRow.IsVisible)
            parameters["pdfPageLayout"] = JsonSerializer.SerializeToElement(_pdfLayout, PluginJsonContext.Default.String);

        if (PdfReorderRow.IsVisible && _orderedFiles.Count > 1)
            parameters["orderedSourcePaths"] = JsonSerializer.SerializeToElement(
                _orderedFiles.Select(item => item.Path).ToArray(), PluginJsonContext.Default.StringArray);

        if (PdfPageRangeRow.IsVisible)
        {
            var range = (PdfPageRangeBox.Text ?? "").Trim();
            if (range.Length > 0 && !Regex.IsMatch(range, @"^\d+(\s*-\s*\d+)?(\s*[,，]\s*\d+(\s*-\s*\d+)?)*$"))
                throw new InvalidOperationException(LocalizationText.Get("页码范围格式无效，请输入如 1-5, 8 的格式。"));
            parameters["pageRange"] = JsonSerializer.SerializeToElement(range, PluginJsonContext.Default.String);
        }

        if (PdfDpiRow.IsVisible)
            parameters["pdfDpi"] = JsonSerializer.SerializeToElement(_pdfDpi, PluginJsonContext.Default.Int32);

        if (PdfCompressRow.IsVisible)
            parameters["pdfCompressionLevel"] = JsonSerializer.SerializeToElement(_pdfCompressLevel, PluginJsonContext.Default.String);

        if (PdfOcrRow.IsVisible)
            parameters["enableOcr"] = JsonSerializer.SerializeToElement(PdfOcrToggle.IsChecked == true, PluginJsonContext.Default.Boolean);

        if (ExportAllSheetsRow.IsVisible)
            parameters["exportAllSheets"] = JsonSerializer.SerializeToElement(ExportAllSheetsToggle.IsChecked == true, PluginJsonContext.Default.Boolean);

        if (NormalizeLineEndingsRow.IsVisible)
            parameters["normalizeLineEndings"] = JsonSerializer.SerializeToElement(NormalizeLineEndingsToggle.IsChecked == true, PluginJsonContext.Default.Boolean);

        if (VideoPresetRow.IsVisible)
            parameters["videoPreset"] = JsonSerializer.SerializeToElement(_videoPreset, PluginJsonContext.Default.String);

        if (VideoCodecRow.IsVisible)
            parameters["videoCodec"] = JsonSerializer.SerializeToElement(_videoCodec, PluginJsonContext.Default.String);

        if (AudioBitrateRow.IsVisible)
            parameters["audioBitrateKbps"] = JsonSerializer.SerializeToElement(_audioBitrate, PluginJsonContext.Default.Int32);

        if (GifFpsRow.IsVisible)
            parameters["gifFps"] = JsonSerializer.SerializeToElement(_gifFps, PluginJsonContext.Default.Int32);

        if (GifWidthRow.IsVisible)
            parameters["gifMaxWidth"] = JsonSerializer.SerializeToElement(_gifMaxWidth, PluginJsonContext.Default.Int32);

        if (GifSecondsRow.IsVisible)
            parameters["gifMaxSeconds"] = JsonSerializer.SerializeToElement((int)(GifSecondsInput.Value ?? 30), PluginJsonContext.Default.Int32);

        return parameters;
    }
}
