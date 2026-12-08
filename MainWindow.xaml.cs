using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using CropResize.Models;
using CropResize.Services;
using Microsoft.Win32;

namespace CropResize;

public partial class MainWindow : Window
{
    private readonly FfmpegService _ffmpeg = new();
    private readonly string? _initialFile;

    private VideoInfo? _video;
    private string? _lastExportedFile;

    // Crop rectangle in source video pixel coordinates
    private double _cropX, _cropY, _cropW, _cropH;
    private double? _lockedAspectRatio; // null = free

    // Video display rect inside CropCanvas
    private Rect _imageRect;

    // Dragging state
    private enum DragMode { None, Move, NW, N, NE, E, SE, S, SW, W }
    private DragMode _dragMode = DragMode.None;
    private Point _dragStartMouse;
    private Rect _dragStartCrop;

    // Preview seek debounce
    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _exportCts;
    private bool _isExporting;
    private bool _suppressUiEvents;

    private static readonly string[] SupportedExts = [".mp4", ".mkv", ".mov", ".avi", ".webm", ".flv", ".ts", ".m4v", ".wmv"];

    public MainWindow(string? initialFile = null)
    {
        InitializeComponent();
        _initialFile = initialFile;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        bool ok = await _ffmpeg.DetectAsync();
        if (ok)
        {
            TxtFfmpegStatus.Text = "FFmpeg 就绪";
            TxtFfmpegStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
        }
        else
        {
            TxtFfmpegStatus.Text = "未检测到 FFmpeg";
            TxtFfmpegStatus.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
            MessageBox.Show(
                "未在系统 PATH 或程序目录中找到 ffmpeg.exe / ffprobe.exe。\n请先安装 FFmpeg 并将其 bin 目录加入 PATH。",
                "缺少 FFmpeg", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        if (!string.IsNullOrWhiteSpace(_initialFile) && File.Exists(_initialFile))
        {
            await LoadVideoAsync(_initialFile);
        }
    }

    #region File Loading & Drag-Drop

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (!_isExporting && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isExporting) return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] files &&
            files.Length > 0)
        {
            string path = files[0];
            if (File.Exists(path))
            {
                await LoadVideoAsync(path);
            }
        }
    }

    private async void EmptyDropHint_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        await OpenVideoDialogAsync();
    }

    private async void BtnOpenVideo_Click(object sender, RoutedEventArgs e)
    {
        await OpenVideoDialogAsync();
    }

    private async Task OpenVideoDialogAsync()
    {
        if (_isExporting) return;

        var dlg = new OpenFileDialog
        {
            Title = "选择要裁剪或缩放的视频文件",
            Filter = "视频文件|*.mp4;*.mkv;*.mov;*.avi;*.webm;*.flv;*.ts;*.m4v;*.wmv|所有文件|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            await LoadVideoAsync(dlg.FileName);
        }
    }

    private async Task LoadVideoAsync(string filePath)
    {
        if (!_ffmpeg.IsAvailable)
        {
            MessageBox.Show("未检测到 FFmpeg，无法加载视频。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            TxtFileName.Text = "正在解析视频信息...";
            Mouse.OverrideCursor = Cursors.Wait;

            var info = await _ffmpeg.ProbeVideoAsync(filePath);
            _video = info;
            _lockedAspectRatio = null;

            // Initialize crop to full frame
            _cropX = 0;
            _cropY = 0;
            _cropW = info.Width;
            _cropH = info.Height;

            // Update UI
            _suppressUiEvents = true;
            TxtFileName.Text = System.IO.Path.GetFileName(filePath);
            TxtFileName.ToolTip = filePath;

            double sizeMb = info.FileSizeBytes / (1024.0 * 1024.0);
            TxtVideoMeta.Text = $"{info.Width}×{info.Height} · {info.Fps:0.##} fps · {info.VideoCodec.ToUpperInvariant()} · {sizeMb:0.1} MB";

            TimelineSlider.Minimum = 0;
            TimelineSlider.Maximum = Math.Max(0.1, info.DurationSeconds);
            double initialSeek = info.DurationSeconds > 2 ? Math.Min(1.0, info.DurationSeconds * 0.1) : 0;
            TimelineSlider.Value = initialSeek;
            TimelineSlider.IsEnabled = true;
            PanelSeekButtons.IsEnabled = true;
            TxtTotalTime.Text = FormatTime(info.DurationSeconds);
            TxtCurrentTime.Text = FormatTime(initialSeek);

            // Output defaults: original directory + clean renamed filename
            string dir = System.IO.Path.GetDirectoryName(filePath) ?? string.Empty;
            string stem = System.IO.Path.GetFileNameWithoutExtension(filePath);
            string ext = System.IO.Path.GetExtension(filePath).ToLowerInvariant();
            if (ext != ".mp4" && ext != ".mkv" && ext != ".mov") ext = ".mp4";

            TxtOutputDir.Text = dir;
            TxtOutputFileName.Text = $"{stem}_cropped{ext}";

            CmbResizeMode.SelectedIndex = 0;
            GridResizeInputs.Visibility = Visibility.Collapsed;

            PanelControls.IsEnabled = true;
            BtnExport.IsEnabled = true;
            BtnCopyCmd.IsEnabled = true;
            PanelCompleted.Visibility = Visibility.Collapsed;
            PanelProgress.Visibility = Visibility.Collapsed;

            EmptyDropHint.Visibility = Visibility.Collapsed;
            PreviewImage.Visibility = Visibility.Visible;
            CropCanvas.Visibility = Visibility.Visible;
            _suppressUiEvents = false;

            SyncCropBoxesFromState();
            UpdateFinalResolutionLabel();

            await RequestPreviewFrameAsync(initialSeek, debounceMs: 0);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"加载视频失败：\n{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            if (_video == null)
                TxtFileName.Text = "拖入视频文件到窗口，或点击左侧「打开视频」";
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    #endregion

    #region Preview Frame Seeking

    private async void TimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressUiEvents || _video == null) return;
        TxtCurrentTime.Text = FormatTime(e.NewValue);
        await RequestPreviewFrameAsync(e.NewValue, debounceMs: 80);
    }

    private async void QuickSeek_Click(object sender, RoutedEventArgs e)
    {
        if (_video == null || sender is not Button btn || btn.Tag is not string tag) return;

        double target = TimelineSlider.Value;
        if (tag.StartsWith("pct:") && double.TryParse(tag[4..], NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
        {
            target = _video.DurationSeconds * pct;
        }
        else if (tag.StartsWith("rel:") && double.TryParse(tag[4..], NumberStyles.Float, CultureInfo.InvariantCulture, out double rel))
        {
            target = TimelineSlider.Value + rel;
        }

        target = Math.Clamp(target, 0, Math.Max(0, _video.DurationSeconds - 0.05));
        _suppressUiEvents = true;
        TimelineSlider.Value = target;
        TxtCurrentTime.Text = FormatTime(target);
        _suppressUiEvents = false;

        await RequestPreviewFrameAsync(target, debounceMs: 0);
    }

    private async Task RequestPreviewFrameAsync(double seconds, int debounceMs)
    {
        if (_video == null) return;

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = new CancellationTokenSource();
        _previewCts = cts;

        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, cts.Token);

            var bmp = await _ffmpeg.ExtractPreviewFrameAsync(_video.FilePath, seconds, cts.Token);
            if (bmp != null && !cts.IsCancellationRequested)
            {
                PreviewImage.Source = bmp;
                UpdateImageRectAndOverlay();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during rapid scrubbing
        }
        catch
        {
            // Ignore transient frame extraction failure
        }
    }

    #endregion

    #region Interactive Crop Canvas

    private void StageContainer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateImageRectAndOverlay();
    }

    private void UpdateImageRectAndOverlay()
    {
        if (_video == null || StageContainer.ActualWidth <= 0 || StageContainer.ActualHeight <= 0)
            return;

        double stageW = StageContainer.ActualWidth;
        double stageH = StageContainer.ActualHeight;
        double vidAspect = (double)_video.Width / _video.Height;
        double stageAspect = stageW / stageH;

        double dispW, dispH;
        if (vidAspect > stageAspect)
        {
            dispW = stageW;
            dispH = stageW / vidAspect;
        }
        else
        {
            dispH = stageH;
            dispW = stageH * vidAspect;
        }

        double left = (stageW - dispW) / 2.0;
        double top = (stageH - dispH) / 2.0;
        _imageRect = new Rect(left, top, dispW, dispH);

        RenderCropOverlay();
    }

    private Rect CropToCanvasRect()
    {
        if (_video == null || _imageRect.Width <= 0 || _imageRect.Height <= 0)
            return Rect.Empty;

        double sx = _imageRect.Width / _video.Width;
        double sy = _imageRect.Height / _video.Height;

        return new Rect(
            _imageRect.Left + _cropX * sx,
            _imageRect.Top + _cropY * sy,
            _cropW * sx,
            _cropH * sy);
    }

    private void RenderCropOverlay()
    {
        if (_video == null || _imageRect.Width <= 0) return;

        Rect r = CropToCanvasRect();

        // Masks covering only the video image area outside crop rect
        SetRect(MaskTop, _imageRect.Left, _imageRect.Top, _imageRect.Width, Math.Max(0, r.Top - _imageRect.Top));
        SetRect(MaskBottom, _imageRect.Left, r.Bottom, _imageRect.Width, Math.Max(0, _imageRect.Bottom - r.Bottom));
        SetRect(MaskLeft, _imageRect.Left, r.Top, Math.Max(0, r.Left - _imageRect.Left), r.Height);
        SetRect(MaskRight, r.Right, r.Top, Math.Max(0, _imageRect.Right - r.Right), r.Height);

        // Border
        SetRect(CropBorder, r.Left, r.Top, r.Width, r.Height);

        // Rule of thirds lines
        SetLine(GridV1, r.Left + r.Width / 3.0, r.Top, r.Left + r.Width / 3.0, r.Bottom);
        SetLine(GridV2, r.Left + r.Width * 2.0 / 3.0, r.Top, r.Left + r.Width * 2.0 / 3.0, r.Bottom);
        SetLine(GridH1, r.Left, r.Top + r.Height / 3.0, r.Right, r.Top + r.Height / 3.0);
        SetLine(GridH2, r.Left, r.Top + r.Height * 2.0 / 3.0, r.Right, r.Top + r.Height * 2.0 / 3.0);

        // 8 Handles
        CenterElement(HandleNW, r.Left, r.Top);
        CenterElement(HandleN, r.Left + r.Width / 2.0, r.Top);
        CenterElement(HandleNE, r.Right, r.Top);
        CenterElement(HandleE, r.Right, r.Top + r.Height / 2.0);
        CenterElement(HandleSE, r.Right, r.Bottom);
        CenterElement(HandleS, r.Left + r.Width / 2.0, r.Bottom);
        CenterElement(HandleSW, r.Left, r.Bottom);
        CenterElement(HandleW, r.Left, r.Top + r.Height / 2.0);

        // Floating size pill
        int evenW = FfmpegService.EnsureEven((int)Math.Round(_cropW));
        int evenH = FfmpegService.EnsureEven((int)Math.Round(_cropH));
        TxtCropPill.Text = $"{evenW} × {evenH}";
        CropSizePill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double pillW = CropSizePill.DesiredSize.Width;
        double pillH = CropSizePill.DesiredSize.Height;
        double pillX = Math.Clamp(r.Left + (r.Width - pillW) / 2.0, _imageRect.Left + 4, Math.Max(_imageRect.Left + 4, _imageRect.Right - pillW - 4));
        double pillY = r.Top - pillH - 6;
        if (pillY < _imageRect.Top + 4) pillY = r.Top + 8;
        Canvas.SetLeft(CropSizePill, pillX);
        Canvas.SetTop(CropSizePill, pillY);
    }

    private static void SetRect(Rectangle rect, double x, double y, double w, double h)
    {
        Canvas.SetLeft(rect, x);
        Canvas.SetTop(rect, y);
        rect.Width = Math.Max(0, w);
        rect.Height = Math.Max(0, h);
    }

    private static void SetLine(Line line, double x1, double y1, double x2, double y2)
    {
        line.X1 = x1; line.Y1 = y1; line.X2 = x2; line.Y2 = y2;
    }

    private static void CenterElement(FrameworkElement el, double cx, double cy)
    {
        Canvas.SetLeft(el, cx - el.Width / 2.0);
        Canvas.SetTop(el, cy - el.Height / 2.0);
    }

    private DragMode HitTestCrop(Point pt)
    {
        Rect r = CropToCanvasRect();
        const double hit = 12.0;

        bool nearL = Math.Abs(pt.X - r.Left) <= hit;
        bool nearR = Math.Abs(pt.X - r.Right) <= hit;
        bool nearT = Math.Abs(pt.Y - r.Top) <= hit;
        bool nearB = Math.Abs(pt.Y - r.Bottom) <= hit;

        if (nearL && nearT) return DragMode.NW;
        if (nearR && nearT) return DragMode.NE;
        if (nearR && nearB) return DragMode.SE;
        if (nearL && nearB) return DragMode.SW;

        if (nearT && pt.X >= r.Left - hit && pt.X <= r.Right + hit) return DragMode.N;
        if (nearB && pt.X >= r.Left - hit && pt.X <= r.Right + hit) return DragMode.S;
        if (nearL && pt.Y >= r.Top - hit && pt.Y <= r.Bottom + hit) return DragMode.W;
        if (nearR && pt.Y >= r.Top - hit && pt.Y <= r.Bottom + hit) return DragMode.E;

        if (r.Contains(pt)) return DragMode.Move;
        return DragMode.None;
    }

    private void CropCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_video == null || _isExporting) return;

        Point pt = e.GetPosition(CropCanvas);
        _dragMode = HitTestCrop(pt);
        if (_dragMode != DragMode.None)
        {
            _dragStartMouse = pt;
            _dragStartCrop = new Rect(_cropX, _cropY, _cropW, _cropH);
            CropCanvas.CaptureMouse();
        }
    }

    private void CropCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_video == null) return;

        Point pt = e.GetPosition(CropCanvas);
        if (_dragMode == DragMode.None)
        {
            var mode = HitTestCrop(pt);
            CropCanvas.Cursor = mode switch
            {
                DragMode.NW or DragMode.SE => Cursors.SizeNWSE,
                DragMode.NE or DragMode.SW => Cursors.SizeNESW,
                DragMode.N or DragMode.S => Cursors.SizeNS,
                DragMode.W or DragMode.E => Cursors.SizeWE,
                DragMode.Move => Cursors.SizeAll,
                _ => Cursors.Arrow
            };
            return;
        }

        double scaleX = _video.Width / _imageRect.Width;
        double scaleY = _video.Height / _imageRect.Height;
        double dx = (pt.X - _dragStartMouse.X) * scaleX;
        double dy = (pt.Y - _dragStartMouse.Y) * scaleY;

        const double minSize = 32;
        double maxW = _video.Width;
        double maxH = _video.Height;

        double l = _dragStartCrop.Left;
        double t = _dragStartCrop.Top;
        double r = _dragStartCrop.Right;
        double b = _dragStartCrop.Bottom;

        if (_dragMode == DragMode.Move)
        {
            double newL = Math.Clamp(l + dx, 0, maxW - _dragStartCrop.Width);
            double newT = Math.Clamp(t + dy, 0, maxH - _dragStartCrop.Height);
            _cropX = Math.Round(newL);
            _cropY = Math.Round(newT);
            _cropW = Math.Round(_dragStartCrop.Width);
            _cropH = Math.Round(_dragStartCrop.Height);
        }
        else if (_lockedAspectRatio is double ratio)
        {
            ApplyAspectLockedDrag(_dragMode, dx, dy, ratio, minSize, maxW, maxH);
        }
        else
        {
            if (_dragMode is DragMode.NW or DragMode.W or DragMode.SW)
                l = Math.Clamp(l + dx, 0, r - minSize);
            if (_dragMode is DragMode.NE or DragMode.E or DragMode.SE)
                r = Math.Clamp(r + dx, l + minSize, maxW);
            if (_dragMode is DragMode.NW or DragMode.N or DragMode.NE)
                t = Math.Clamp(t + dy, 0, b - minSize);
            if (_dragMode is DragMode.SW or DragMode.S or DragMode.SE)
                b = Math.Clamp(b + dy, t + minSize, maxH);

            _cropX = Math.Round(l);
            _cropY = Math.Round(t);
            _cropW = Math.Round(r - l);
            _cropH = Math.Round(b - t);
        }

        RenderCropOverlay();
        SyncCropBoxesFromState();
        UpdateFinalResolutionLabel();
    }

    private void ApplyAspectLockedDrag(DragMode mode, double dx, double dy, double ratio, double minSize, double maxW, double maxH)
    {
        double l = _dragStartCrop.Left;
        double t = _dragStartCrop.Top;
        double r = _dragStartCrop.Right;
        double b = _dragStartCrop.Bottom;

        double newW = _dragStartCrop.Width;
        double newH = _dragStartCrop.Height;

        switch (mode)
        {
            case DragMode.SE:
            case DragMode.E:
                newW = Math.Max(minSize, _dragStartCrop.Width + dx);
                newH = newW / ratio;
                if (l + newW > maxW) { newW = maxW - l; newH = newW / ratio; }
                if (t + newH > maxH) { newH = maxH - t; newW = newH * ratio; }
                _cropX = Math.Round(l); _cropY = Math.Round(t);
                _cropW = Math.Round(newW); _cropH = Math.Round(newH);
                break;

            case DragMode.S:
                newH = Math.Max(minSize, _dragStartCrop.Height + dy);
                newW = newH * ratio;
                if (t + newH > maxH) { newH = maxH - t; newW = newH * ratio; }
                if (l + newW > maxW) { newW = maxW - l; newH = newW / ratio; }
                _cropX = Math.Round(l); _cropY = Math.Round(t);
                _cropW = Math.Round(newW); _cropH = Math.Round(newH);
                break;

            case DragMode.NW:
            case DragMode.W:
                newW = Math.Max(minSize, _dragStartCrop.Width - dx);
                newH = newW / ratio;
                if (r - newW < 0) { newW = r; newH = newW / ratio; }
                if (b - newH < 0) { newH = b; newW = newH * ratio; }
                _cropX = Math.Round(r - newW); _cropY = Math.Round(b - newH);
                _cropW = Math.Round(newW); _cropH = Math.Round(newH);
                break;

            case DragMode.N:
                newH = Math.Max(minSize, _dragStartCrop.Height - dy);
                newW = newH * ratio;
                if (b - newH < 0) { newH = b; newW = newH * ratio; }
                if (l + newW > maxW) { newW = maxW - l; newH = newW / ratio; }
                _cropX = Math.Round(l); _cropY = Math.Round(b - newH);
                _cropW = Math.Round(newW); _cropH = Math.Round(newH);
                break;

            case DragMode.NE:
                newW = Math.Max(minSize, _dragStartCrop.Width + dx);
                newH = newW / ratio;
                if (l + newW > maxW) { newW = maxW - l; newH = newW / ratio; }
                if (b - newH < 0) { newH = b; newW = newH * ratio; }
                _cropX = Math.Round(l); _cropY = Math.Round(b - newH);
                _cropW = Math.Round(newW); _cropH = Math.Round(newH);
                break;

            case DragMode.SW:
                newW = Math.Max(minSize, _dragStartCrop.Width - dx);
                newH = newW / ratio;
                if (r - newW < 0) { newW = r; newH = newW / ratio; }
                if (t + newH > maxH) { newH = maxH - t; newW = newH * ratio; }
                _cropX = Math.Round(r - newW); _cropY = Math.Round(t);
                _cropW = Math.Round(newW); _cropH = Math.Round(newH);
                break;
        }
    }

    private void CropCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            CropCanvas.ReleaseMouseCapture();
        }
    }

    #endregion

    #region Crop & Resize Controls

    private void AspectRatio_Click(object sender, RoutedEventArgs e)
    {
        if (_video == null || sender is not Button btn || btn.Tag is not string tag) return;

        if (tag == "free")
        {
            _lockedAspectRatio = null;
            return;
        }

        double ratio = tag switch
        {
            "orig" => (double)_video.Width / _video.Height,
            "16:9" => 16.0 / 9.0,
            "9:16" => 9.0 / 16.0,
            "4:3" => 4.0 / 3.0,
            "3:4" => 3.0 / 4.0,
            "1:1" => 1.0,
            _ => (double)_video.Width / _video.Height
        };

        _lockedAspectRatio = ratio;

        // Fit centered crop rectangle with this ratio inside source frame
        double cx = _cropX + _cropW / 2.0;
        double cy = _cropY + _cropH / 2.0;

        double newW = _cropW;
        double newH = newW / ratio;
        if (newH > _video.Height)
        {
            newH = _video.Height;
            newW = newH * ratio;
        }
        if (newW > _video.Width)
        {
            newW = _video.Width;
            newH = newW / ratio;
        }

        _cropW = FfmpegService.EnsureEven((int)Math.Round(newW), 32);
        _cropH = FfmpegService.EnsureEven((int)Math.Round(newH), 32);
        _cropX = Math.Round(Math.Clamp(cx - _cropW / 2.0, 0, _video.Width - _cropW));
        _cropY = Math.Round(Math.Clamp(cy - _cropH / 2.0, 0, _video.Height - _cropH));

        RenderCropOverlay();
        SyncCropBoxesFromState();
        UpdateFinalResolutionLabel();
    }

    private void BtnCropCenter_Click(object sender, RoutedEventArgs e)
    {
        if (_video == null) return;
        _cropX = Math.Round((_video.Width - _cropW) / 2.0);
        _cropY = Math.Round((_video.Height - _cropH) / 2.0);
        RenderCropOverlay();
        SyncCropBoxesFromState();
    }

    private void BtnCropReset_Click(object sender, RoutedEventArgs e)
    {
        if (_video == null) return;
        _lockedAspectRatio = null;
        _cropX = 0;
        _cropY = 0;
        _cropW = _video.Width;
        _cropH = _video.Height;
        RenderCropOverlay();
        SyncCropBoxesFromState();
        UpdateFinalResolutionLabel();
    }

    private void SyncCropBoxesFromState()
    {
        _suppressUiEvents = true;
        TxtCropX.Text = ((int)Math.Round(_cropX)).ToString();
        TxtCropY.Text = ((int)Math.Round(_cropY)).ToString();
        TxtCropW.Text = FfmpegService.EnsureEven((int)Math.Round(_cropW)).ToString();
        TxtCropH.Text = FfmpegService.EnsureEven((int)Math.Round(_cropH)).ToString();
        _suppressUiEvents = false;
    }

    private void NumericBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Keyboard.ClearFocus();
            if (sender == TxtCropX || sender == TxtCropY || sender == TxtCropW || sender == TxtCropH)
                CropNumeric_Changed(sender, e);
            else
                ResizeNumeric_Changed(sender, e);
        }
    }

    private void CropNumeric_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _video == null) return;

        int x = int.TryParse(TxtCropX.Text, out int vx) ? vx : (int)_cropX;
        int y = int.TryParse(TxtCropY.Text, out int vy) ? vy : (int)_cropY;
        int w = int.TryParse(TxtCropW.Text, out int vw) ? vw : (int)_cropW;
        int h = int.TryParse(TxtCropH.Text, out int vh) ? vh : (int)_cropH;

        w = Math.Clamp(FfmpegService.EnsureEven(w, 32), 32, _video.Width);
        h = Math.Clamp(FfmpegService.EnsureEven(h, 32), 32, _video.Height);
        x = Math.Clamp(x, 0, Math.Max(0, _video.Width - w));
        y = Math.Clamp(y, 0, Math.Max(0, _video.Height - h));

        _cropX = x; _cropY = y; _cropW = w; _cropH = h;
        RenderCropOverlay();
        SyncCropBoxesFromState();
        UpdateFinalResolutionLabel();
    }

    private ResizeModeOption GetResizeMode()
    {
        if (CmbResizeMode.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<ResizeModeOption>(tag, out var mode))
            return mode;
        return ResizeModeOption.None;
    }

    private void CmbResizeMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressUiEvents) return;
        UpdateResizeInputVisibility();
        UpdateFinalResolutionLabel();
    }

    private void UpdateResizeInputVisibility()
    {
        var mode = GetResizeMode();
        switch (mode)
        {
            case ResizeModeOption.None:
                GridResizeInputs.Visibility = Visibility.Collapsed;
                break;
            case ResizeModeOption.FitHeight:
                GridResizeInputs.Visibility = Visibility.Visible;
                BoxResizeW.Visibility = Visibility.Collapsed;
                BoxResizeH.Visibility = Visibility.Visible;
                Grid.SetColumn(BoxResizeH, 0);
                Grid.SetColumnSpan(BoxResizeH, 3);
                LblResize2.Text = "高度";
                break;
            case ResizeModeOption.FitWidth:
                GridResizeInputs.Visibility = Visibility.Visible;
                BoxResizeW.Visibility = Visibility.Visible;
                BoxResizeH.Visibility = Visibility.Collapsed;
                Grid.SetColumnSpan(BoxResizeW, 3);
                LblResize1.Text = "宽度";
                break;
            case ResizeModeOption.Percentage:
                GridResizeInputs.Visibility = Visibility.Visible;
                BoxResizeW.Visibility = Visibility.Visible;
                BoxResizeH.Visibility = Visibility.Collapsed;
                Grid.SetColumnSpan(BoxResizeW, 3);
                LblResize1.Text = "比例%";
                if (!int.TryParse(TxtResizeW.Text, out int p) || p <= 0 || p > 400)
                    TxtResizeW.Text = "50";
                break;
            case ResizeModeOption.Custom:
                GridResizeInputs.Visibility = Visibility.Visible;
                BoxResizeW.Visibility = Visibility.Visible;
                BoxResizeH.Visibility = Visibility.Visible;
                Grid.SetColumnSpan(BoxResizeW, 1);
                Grid.SetColumn(BoxResizeH, 2);
                Grid.SetColumnSpan(BoxResizeH, 1);
                LblResize1.Text = "宽度";
                LblResize2.Text = "高度";
                break;
        }
    }

    private void ResizePreset_Click(object sender, RoutedEventArgs e)
    {
        if (_video == null || sender is not Button btn || btn.Tag is not string tag) return;

        _suppressUiEvents = true;
        if (tag == "none")
        {
            CmbResizeMode.SelectedIndex = 0;
        }
        else if (tag.StartsWith("h:"))
        {
            CmbResizeMode.SelectedIndex = 1; // FitHeight
            TxtResizeH.Text = tag[2..];
        }
        else if (tag.StartsWith("p:"))
        {
            CmbResizeMode.SelectedIndex = 3; // Percentage
            TxtResizeW.Text = tag[2..];
        }
        _suppressUiEvents = false;

        UpdateResizeInputVisibility();
        UpdateFinalResolutionLabel();
    }

    private void ResizeNumeric_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents || _video == null) return;
        UpdateFinalResolutionLabel();
    }

    private (int outW, int outH) CalculateOutputResolution()
    {
        int cw = FfmpegService.EnsureEven((int)Math.Round(_cropW), 2);
        int ch = FfmpegService.EnsureEven((int)Math.Round(_cropH), 2);
        if (cw <= 0 || ch <= 0) return (0, 0);

        var mode = GetResizeMode();
        switch (mode)
        {
            case ResizeModeOption.None:
                return (cw, ch);

            case ResizeModeOption.FitHeight:
                if (int.TryParse(TxtResizeH.Text, out int th) && th >= 32)
                {
                    int eh = FfmpegService.EnsureEven(th, 32);
                    int ew = FfmpegService.EnsureEven((int)Math.Round((double)cw * eh / ch), 32);
                    return (ew, eh);
                }
                return (cw, ch);

            case ResizeModeOption.FitWidth:
                if (int.TryParse(TxtResizeW.Text, out int tw) && tw >= 32)
                {
                    int ew = FfmpegService.EnsureEven(tw, 32);
                    int eh = FfmpegService.EnsureEven((int)Math.Round((double)ch * ew / cw), 32);
                    return (ew, eh);
                }
                return (cw, ch);

            case ResizeModeOption.Percentage:
                if (double.TryParse(TxtResizeW.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) && pct >= 5 && pct <= 400)
                {
                    int ew = FfmpegService.EnsureEven((int)Math.Round(cw * pct / 100.0), 32);
                    int eh = FfmpegService.EnsureEven((int)Math.Round(ch * pct / 100.0), 32);
                    return (ew, eh);
                }
                return (cw, ch);

            case ResizeModeOption.Custom:
                int customW = int.TryParse(TxtResizeW.Text, out int cwIn) && cwIn >= 32 ? FfmpegService.EnsureEven(cwIn, 32) : cw;
                int customH = int.TryParse(TxtResizeH.Text, out int chIn) && chIn >= 32 ? FfmpegService.EnsureEven(chIn, 32) : ch;
                return (customW, customH);

            default:
                return (cw, ch);
        }
    }

    private void UpdateFinalResolutionLabel()
    {
        if (_video == null)
        {
            TxtFinalResolution.Text = "输出: —";
            return;
        }
        var (w, h) = CalculateOutputResolution();
        TxtFinalResolution.Text = $"输出: {w} × {h}";
    }

    #endregion

    #region Encoding & Output Controls

    private void CmbEncoder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressUiEvents) return;
        var enc = GetEncoder();
        // Set smart default CRF when switching between H.264 and H.265
        if (enc is EncoderOption.Libx265 or EncoderOption.HevcQsv)
            SliderCrf.Value = 24;
        else
            SliderCrf.Value = 20;
    }

    private void SliderCrf_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxtCrfValue == null) return;
        int v = (int)Math.Round(e.NewValue);
        string hint = v switch
        {
            <= 17 => "极高画质",
            <= 21 => "高画质·推荐",
            <= 25 => "均衡体积",
            <= 29 => "较小体积",
            _ => "极限压缩"
        };
        TxtCrfValue.Text = $"{v} ({hint})";
    }

    private EncoderOption GetEncoder()
    {
        if (CmbEncoder.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<EncoderOption>(tag, out var enc))
            return enc;
        return EncoderOption.Libx264;
    }

    private AudioModeOption GetAudioMode()
    {
        if (CmbAudio.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<AudioModeOption>(tag, out var am))
            return am;
        return AudioModeOption.Copy;
    }

    private string GetPreset()
    {
        if (CmbPreset.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            return tag;
        return "medium";
    }

    private void BtnBrowseOutputDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择导出文件夹",
            InitialDirectory = Directory.Exists(TxtOutputDir.Text) ? TxtOutputDir.Text : string.Empty
        };
        if (dlg.ShowDialog() == true)
        {
            TxtOutputDir.Text = dlg.FolderName;
        }
    }

    private ExportSettings BuildCurrentExportSettings()
    {
        if (_video == null) throw new InvalidOperationException("未加载视频");

        var (outW, outH) = CalculateOutputResolution();
        string outDir = TxtOutputDir.Text.Trim();
        string outName = TxtOutputFileName.Text.Trim();
        if (string.IsNullOrWhiteSpace(outName))
            outName = $"{System.IO.Path.GetFileNameWithoutExtension(_video.FilePath)}_cropped.mp4";
        if (!System.IO.Path.HasExtension(outName))
            outName += ".mp4";

        return new ExportSettings
        {
            InputPath = _video.FilePath,
            OutputPath = System.IO.Path.Combine(outDir, outName),
            SourceWidth = _video.Width,
            SourceHeight = _video.Height,
            CropX = (int)Math.Round(_cropX),
            CropY = (int)Math.Round(_cropY),
            CropW = FfmpegService.EnsureEven((int)Math.Round(_cropW), 32),
            CropH = FfmpegService.EnsureEven((int)Math.Round(_cropH), 32),
            OutputWidth = outW,
            OutputHeight = outH,
            Encoder = GetEncoder(),
            Crf = (int)Math.Round(SliderCrf.Value),
            Preset = GetPreset(),
            AudioMode = GetAudioMode(),
            HasAudio = _video.HasAudio
        };
    }

    private void BtnCopyCmd_Click(object sender, RoutedEventArgs e)
    {
        if (_video == null) return;
        var settings = BuildCurrentExportSettings();
        string cmd = _ffmpeg.FormatCommandForDisplay(settings);
        Clipboard.SetText(cmd);

        string old = BtnCopyCmd.Content.ToString() ?? "复制 FFmpeg 命令";
        BtnCopyCmd.Content = "已复制!";
        Task.Delay(1500).ContinueWith(_ => Dispatcher.Invoke(() => BtnCopyCmd.Content = old));
    }

    private async void BtnExport_Click(object sender, RoutedEventArgs e)
    {
        if (_video == null) return;

        if (_isExporting)
        {
            _exportCts?.Cancel();
            return;
        }

        var settings = BuildCurrentExportSettings();

        if (!Directory.Exists(System.IO.Path.GetDirectoryName(settings.OutputPath)))
        {
            MessageBox.Show("输出文件夹不存在，请先选择有效的文件夹。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (string.Equals(System.IO.Path.GetFullPath(settings.InputPath), System.IO.Path.GetFullPath(settings.OutputPath), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("输出文件不能与原始视频同名覆盖，请修改输出文件名。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (File.Exists(settings.OutputPath))
        {
            var res = MessageBox.Show($"目标文件已存在：\n{settings.OutputPath}\n\n是否覆盖？", "确认覆盖",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;
        }

        SetExportingUiState(true);
        _exportCts = new CancellationTokenSource();
        var sw = Stopwatch.StartNew();

        var progress = new Progress<ExportProgress>(p =>
        {
            ExportProgressBar.Value = p.Percent;
            TxtProgressPercent.Text = $"{p.Percent:0.0}%";
            string speedStr = p.Speed > 0 ? $" · {p.Speed:0.1}x" : "";
            string etaStr = p.Eta.HasValue ? $" · 剩余 {FormatTime(p.Eta.Value.TotalSeconds)}" : "";
            TxtProgressStatus.Text = $"正在编码{speedStr}{etaStr}";
        });

        try
        {
            await _ffmpeg.ExportAsync(settings, _video.DurationSeconds, progress, _exportCts.Token);
            sw.Stop();

            _lastExportedFile = settings.OutputPath;
            ExportProgressBar.Value = 100;
            TxtProgressPercent.Text = "100%";
            double outMb = File.Exists(settings.OutputPath) ? new FileInfo(settings.OutputPath).Length / (1024.0 * 1024.0) : 0;
            TxtProgressStatus.Text = $"导出完成！耗时 {sw.Elapsed.TotalSeconds:0.1}s · 大小 {outMb:0.1} MB";
            PanelCompleted.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            TxtProgressStatus.Text = "已取消导出并清理临时文件";
            TxtProgressPercent.Text = "";
        }
        catch (Exception ex)
        {
            TxtProgressStatus.Text = "导出失败";
            MessageBox.Show(ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _exportCts?.Dispose();
            _exportCts = null;
            SetExportingUiState(false);
        }
    }

    private void SetExportingUiState(bool exporting)
    {
        _isExporting = exporting;
        PanelControls.IsEnabled = !exporting;
        BtnOpenVideo.IsEnabled = !exporting;

        if (exporting)
        {
            PanelProgress.Visibility = Visibility.Visible;
            PanelCompleted.Visibility = Visibility.Collapsed;
            ExportProgressBar.Value = 0;
            TxtProgressPercent.Text = "0%";
            TxtProgressStatus.Text = "正在启动 FFmpeg...";
            BtnExport.Content = "取消导出";
            BtnExport.Style = (Style)FindResource("DangerButton");
        }
        else
        {
            BtnExport.Content = "开始裁剪并导出";
            BtnExport.Style = (Style)FindResource("PrimaryButton");
        }
    }

    private void BtnOpenOutputFile_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastExportedFile) && File.Exists(_lastExportedFile))
        {
            Process.Start(new ProcessStartInfo(_lastExportedFile) { UseShellExecute = true });
        }
    }

    private void BtnOpenOutputFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastExportedFile) && File.Exists(_lastExportedFile))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExportedFile}\"") { UseShellExecute = true });
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isExporting)
        {
            var res = MessageBox.Show("正在导出视频，关闭窗口将中止当前编码并删除未完成的文件。确认关闭？",
                "确认关闭", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _exportCts?.Cancel();
        }
        _previewCts?.Cancel();
    }

    #endregion

    private static string FormatTime(double totalSeconds)
    {
        if (double.IsNaN(totalSeconds) || totalSeconds < 0) totalSeconds = 0;
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
    }
}
