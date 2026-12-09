using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenCvSharp;
using CvPoint = OpenCvSharp.Point;

namespace NoCodeVision.Hardware;

/// <summary>
/// 模拟相机：实时生成带运动目标的测试图样。
/// 没有硬件时也能把相机页上的每个参数「看」出来——改曝光、增益、亮度、对比度、
/// 白平衡、分辨率、镜像、ROI、像素格式、触发方式，预览都会跟着变。
/// </summary>
public class SimulatedCamera : ICamera
{
    private Thread? _thread;
    private volatile bool _run;
    private volatile bool _triggerRequested;
    private bool _saveNext;
    private int _w = 1920, _h = 1080;
    private double _phase;
    private readonly string _cameraId;
    private CameraSettings _settings = new();

    // 每个通道不同的视觉特征（颜色 / 标签偏移）
    private readonly Scalar _primaryColor;
    private readonly double _phaseOffset;

    public bool IsGrabbing => _run;
    public bool IsConnected => _run;

    public event Action<BitmapSource>? FrameReady;
    public event Action<string>? Log;

    protected void EmitLog(string message) => Log?.Invoke(message);

    /// <summary>创建模拟相机。cameraId 用于多通道区分（不同颜色/相位）。</summary>
    public SimulatedCamera(string cameraId = "default")
    {
        _cameraId = cameraId;
        var hash = Math.Abs(cameraId.GetHashCode());
        var hues = new[] {
            new Scalar(52, 199, 89),   // Apple 绿
            new Scalar(0, 122, 255),   // Apple 蓝
            new Scalar(255, 149, 0),   // Apple 橙
            new Scalar(255, 59, 48),   // Apple 红
            new Scalar(175, 82, 222),  // Apple 紫
            new Scalar(90, 200, 250),  // Apple 青
        };
        _primaryColor = hues[hash % hues.Length];
        _phaseOffset = (hash % 100) * 0.0628;
    }

    public void ApplySettings(CameraSettings s)
    {
        _settings = s;
        _w = Math.Clamp(s.Width, 160, 3840);
        _h = Math.Clamp(s.Height, 120, 2160);
        Log?.Invoke($"[相机] 参数已应用 · {_w}×{_h} · {s.PixelFormat} · {s.TriggerMode}");
    }

    /// <summary>软触发：发一帧。硬触发同样用这个入口模拟。</summary>
    public bool SoftTrigger()
    {
        _saveNext = _settings.SaveImage;
        _triggerRequested = true;
        return true;
    }

    public void Start(string? serial = null)
    {
        if (_run) return;
        _run = true;
        _phase = 0;
        Log?.Invoke($"[相机] 模拟相机已启动{(serial != null ? $"（{serial}）" : "")}，{_w}×{_h}");
        _thread = new Thread(Loop) { IsBackground = true, Name = "SimCamera" };
        _thread.Start();
    }

    public void Stop()
    {
        if (!_run) return;
        _run = false;
        Log?.Invoke("[相机] 模拟相机已停止");
    }

    public BitmapSource? GrabOne()
    {
        // 软/硬触发模式：没发触发就不出图，等「拍一张」按钮
        if (!_settings.Continuous)
        {
            int waited = 0;
            int timeout = Math.Clamp(_settings.TimeoutMs, 50, 10000);
            while (!_triggerRequested && waited < timeout) { Thread.Sleep(10); waited += 10; }
            if (!_triggerRequested) return null;
            _triggerRequested = false;
        }

        using var mat = Render();
        bool save = _settings.SaveImage && (_settings.Continuous || _saveNext);
        if (save) SaveFrame(mat);
        _saveNext = false;
        return ToBitmap(mat);
    }

    private void Loop()
    {
        while (_run)
        {
            try
            {
                var bmp = GrabOne();
                if (bmp != null) FrameReady?.Invoke(bmp);
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[相机出错] {ex.Message}");
            }
            int fps = (int)Math.Clamp(_settings.FrameRate <= 0 ? 30 : _settings.FrameRate, 1, 120);
            Thread.Sleep(1000 / fps);
        }
    }

    private Mat Render()
    {
        _phase += 0.06;
        var s = _settings;
        var mat = new Mat(_h, _w, MatType.CV_8UC3, Scalar.All(28));

        // 网格背景（间距随分辨率等比缩放，保持视觉密度一致）
        int step = Math.Max(40, _w / 24);
        for (int x = 0; x < _w; x += step) Cv2.Line(mat, new CvPoint(x, 0), new CvPoint(x, _h), new Scalar(45, 45, 52), 1);
        for (int y = 0; y < _h; y += step) Cv2.Line(mat, new CvPoint(0, y), new CvPoint(_w, y), new Scalar(45, 45, 52), 1);

        // 运动目标（圆）
        var cx = (int)(_w / 2 + Math.Cos(_phase + _phaseOffset) * _w * 0.18);
        var cy = (int)(_h / 2 + Math.Sin(_phase * 1.3 + _phaseOffset) * _h * 0.20);
        int r = (int)(_h * 0.05);
        Cv2.Circle(mat, new CvPoint(cx, cy), r, _primaryColor, -1);
        Cv2.Circle(mat, new CvPoint(cx, cy), r, new Scalar(255, 255, 255), 2);

        int cross = (int)(_h * 0.02);
        Cv2.Line(mat, new CvPoint(_w / 2 - cross, _h / 2), new CvPoint(_w / 2 + cross, _h / 2), new Scalar(180, 180, 190), 1);
        Cv2.Line(mat, new CvPoint(_w / 2, _h / 2 - cross), new CvPoint(_w / 2, _h / 2 + cross), new Scalar(180, 180, 190), 1);

        // 曝光：自动时缓慢呼吸；手动时按微秒缩放。增益同理。
        double expo = s.ExposureAuto ? 1.0 + 0.18 * Math.Sin(_phase * 0.7)
                                     : Math.Clamp(s.ExposureUs > 0 ? s.ExposureUs / 1000.0 : 1.0, 0.1, 4.0);
        double gain = s.GainAuto ? 1.0 + 0.12 * Math.Cos(_phase * 0.5)
                                 : Math.Clamp(1.0 + s.Gain / 20.0, 0.1, 4.0);
        double light = expo * gain;
        Cv2.ConvertScaleAbs(mat, mat, 1.0 * light, s.Brightness * 2.55);

        // 对比度 + 伽马：用 LUT 一次过，别在 C# 里逐像素跑
        double contrast = Math.Clamp(1.0 + s.Contrast / 100.0, 0.1, 3.0);
        double gamma = Math.Clamp(s.Gamma <= 0 ? 1.0 : s.Gamma, 0.2, 3.0);
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
            lut[i] = (byte)Math.Clamp(Math.Pow(Math.Clamp((i - 128) * contrast + 128, 0, 255) / 255.0, 1.0 / gamma) * 255, 0, 255);
        Cv2.LUT(mat, lut, mat);

        // 锐度：叠一点拉普拉斯高频
        if (Math.Abs(s.Sharpness) > 0.01)
        {
            using var blur = new Mat();
            Cv2.GaussianBlur(mat, blur, new OpenCvSharp.Size(0, 0), 1.0);
            Cv2.AddWeighted(mat, 1.0 + s.Sharpness / 100.0, blur, -s.Sharpness / 100.0, 0, mat);
        }

        // 白平衡：自动时按各通道均值拉到一致；手动时按 R/G/B 倍率
        if (s.WhiteBalanceAuto)
        {
            var means = Cv2.Mean(mat);
            double target = (means.Val0 + means.Val1 + means.Val2) / 3.0;
            ApplyChannelGains(mat, target / Math.Max(1, means.Val2), target / Math.Max(1, means.Val1), target / Math.Max(1, means.Val0));
        }
        else ApplyChannelGains(mat, s.WhiteBalanceR, s.WhiteBalanceG, s.WhiteBalanceB);

        // 像素合并（Binning）：数字越大图越小（界面写的是「2×2」，取第一个数字）
        int bin = 1;
        if (!string.IsNullOrEmpty(s.Binning))
            foreach (char c in s.Binning)
                if (char.IsDigit(c)) { bin = Math.Max(1, c - '0'); break; }
        bin = Math.Min(8, bin);
        if (bin > 1) Cv2.Resize(mat, mat, new OpenCvSharp.Size(Math.Max(1, mat.Width / bin), Math.Max(1, mat.Height / bin)), 0, 0, InterpolationFlags.Area);

        // ROI 裁剪
        if (s.RoiW > 0 && s.RoiH > 0)
        {
            var roi = new OpenCvSharp.Rect(Math.Max(0, s.RoiX), Math.Max(0, s.RoiY),
                                           Math.Max(1, s.RoiW), Math.Max(1, s.RoiH));
            roi.X = Math.Min(roi.X, mat.Width - 1);
            roi.Y = Math.Min(roi.Y, mat.Height - 1);
            roi.Width = Math.Min(roi.Width, mat.Width - roi.X);
            roi.Height = Math.Min(roi.Height, mat.Height - roi.Y);
            if (roi.Width > 0 && roi.Height > 0) mat = new Mat(mat, roi).Clone();
        }

        // 镜像
        if (s.FlipH || s.FlipV)
        {
            var mode = s.FlipH && s.FlipV ? FlipMode.XY : s.FlipH ? FlipMode.X : FlipMode.Y;
            Cv2.Flip(mat, mat, mode);
        }

        // 黑白格式
        if (s.PixelFormat.StartsWith("Mono", StringComparison.OrdinalIgnoreCase))
        {
            using var gray = new Mat();
            Cv2.CvtColor(mat, gray, ColorConversionCodes.BGR2GRAY);
            return gray.Clone();
        }

        double fontScale = Math.Max(1.0, mat.Width / 960.0);
        Cv2.PutText(mat, $"{_cameraId}  {DateTime.Now:HH:mm:ss.fff}",
            new CvPoint(16, mat.Height - 20), HersheyFonts.HersheyPlain, fontScale, new Scalar(230, 230, 235));
        return mat;
    }

    private static void ApplyChannelGains(Mat bgr, double r, double g, double b)
    {
        if (bgr.Channels() != 3) return;
        var ch = Cv2.Split(bgr);
        try
        {
            Cv2.ConvertScaleAbs(ch[0], ch[0], Math.Clamp(b, 0.1, 4.0));
            Cv2.ConvertScaleAbs(ch[1], ch[1], Math.Clamp(g, 0.1, 4.0));
            Cv2.ConvertScaleAbs(ch[2], ch[2], Math.Clamp(r, 0.1, 4.0));
            Cv2.Merge(ch, bgr);
        }
        finally { foreach (var m in ch) m.Dispose(); }
    }

    private void SaveFrame(Mat mat)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(_settings.SaveImagePath)
                ? NoCodeVision.Helpers.AppPaths.CapturedImagesDirectory
                : _settings.SaveImagePath;
            Directory.CreateDirectory(dir);
            var ext = "." + _settings.ImageFormat.ToLowerInvariant();
            var path = Path.Combine(dir, $"cam_{DateTime.Now:yyyyMMddHHmmssfff}{ext}");
            Cv2.ImWrite(path, mat);
            Log?.Invoke($"[相机] 已存图 {path}");
        }
        catch (Exception ex) { Log?.Invoke("[相机] 存图失败：" + ex.Message); }
    }

    private static BitmapSource ToBitmap(Mat mat)
    {
        bool mono = mat.Channels() == 1;
        int stride = mat.Width * mat.Channels();
        var bytes = new byte[stride * mat.Height];
        Marshal.Copy(mat.Data, bytes, 0, bytes.Length);
        var wb = new WriteableBitmap(mat.Width, mat.Height, 96, 96, mono ? PixelFormats.Gray8 : PixelFormats.Bgr24, null);
        wb.WritePixels(new Int32Rect(0, 0, mat.Width, mat.Height), bytes, stride, 0);
        wb.Freeze();
        return wb;
    }

    public void Dispose() => Stop();
}
