using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MvCamCtrl.NET;
using OpenCvSharp;

namespace NoCodeVision.Hardware;

/// <summary>用新版 MVS SDK（MvCameraControl.Net.dll）枚举出来的一台相机。</summary>
public sealed class MvsDeviceInfo
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public string Serial { get; init; } = "";
    public string Port { get; init; } = "";
    public bool IsGige { get; init; }

    /// <summary>创建设备句柄要用的是 SDK 的结构体副本，不能只存索引。</summary>
    public MyCamera.MV_CC_DEVICE_INFO Info;

    public override string ToString() => $"{Index}: {Name}";
}

/// <summary>
/// 新版迈德威视 MVS 相机（MvCameraControl.Net.dll），按厂商 C# 示例的
/// 枚举 → CreateDevice → OpenDevice → StartGrabbing → GetImageBuffer → FreeImageBuffer
/// 流程实现。没装 MVS 运行库时只返回空列表 + 一句原因，不抛异常。
/// </summary>
public sealed class MvsCamera : ICamera
{
    private MyCamera? _dev;
    private MyCamera.MV_CC_DEVICE_INFO _info;
    private Thread? _thread;
    private volatile bool _running;
    private IntPtr _convertBuf;
    private int _convertSize;
    private byte[] _copy = Array.Empty<byte>();
    private MyCamera.cbExceptiondelegate? _exceptionCb;
    private static bool _nativeRuntimeChecked;

    public MvsCamera(MvsDeviceInfo device) => Device = device;

    public MvsDeviceInfo Device { get; }
    public string DeviceName => Device.Name;
    public bool IsOpened => _dev != null && _opened;
    public bool IsGrabbing => _running;
    public bool IsConnected => IsOpened && _running;
    private bool _opened;

    /// <summary>曝光时间（微秒），0 = 不动相机的自动曝光。</summary>
    public double ExposureUs { get; set; }
    /// <summary>模拟增益，0 = 不动相机的自动增益。</summary>
    public double Gain { get; set; }
    /// <summary>帧率上限（fps），0 = 不动。</summary>
    public double FrameRate { get; set; }
    /// <summary>软触发。打开后由 SoftTriggerOnce() 出手。</summary>
    public bool SoftTrigger { get; set; }

    /// <summary>当前生效的相机页参数。</summary>
    public CameraSettings Settings => _settings;
    private CameraSettings _settings = new();

    public event Action<BitmapSource>? FrameReady;
    public event Action<string>? Log;

    /// <summary>页面参数改动时调用；已打开则立刻写进相机节点。</summary>
    public void ApplySettings(CameraSettings s)
    {
        _settings = s;
        ExposureUs = s.ExposureUs;
        Gain = s.Gain;
        FrameRate = s.FrameRate;
        SoftTrigger = !s.Continuous;

        if (_dev != null && _opened) ApplyNodeSettings();
    }

    // ---------------------------------------------------------------- 枚举

    /// <summary>枚举网口 + USB 相机；失败返回空表，原因写在 error 里。</summary>
    public static List<MvsDeviceInfo> Enumerate(out string error)
    {
        error = "";
        var list = new List<MvsDeviceInfo>();
        EnsureNativeRuntime();
        try
        {
            var devList = new MyCamera.MV_CC_DEVICE_INFO_LIST();
            int ret = MyCamera.MV_CC_EnumDevices_NET(MyCamera.MV_GIGE_DEVICE | MyCamera.MV_USB_DEVICE, ref devList);
            if (ret != MyCamera.MV_OK)
            {
                error = DescribeRet("MVS 枚举", ret);
                return list;
            }

            for (int i = 0; i < devList.nDeviceNum; i++)
            {
                var info = (MyCamera.MV_CC_DEVICE_INFO)Marshal.PtrToStructure(
                    devList.pDeviceInfo[i], typeof(MyCamera.MV_CC_DEVICE_INFO))!;
                bool gige = info.nTLayerType == MyCamera.MV_GIGE_DEVICE;

                string model = "", serial = "", name = "";
                if (gige)
                {
                    var g = (MyCamera.MV_GIGE_DEVICE_INFO)MyCamera.ByteToStruct(
                        info.SpecialInfo.stGigEInfo, typeof(MyCamera.MV_GIGE_DEVICE_INFO));
                    model = S(g.chModelName);
                    serial = S(g.chSerialNumber);
                    name = S(g.chUserDefinedName);
                }
                else
                {
                    var u = (MyCamera.MV_USB3_DEVICE_INFO)MyCamera.ByteToStruct(
                        info.SpecialInfo.stUsb3VInfo, typeof(MyCamera.MV_USB3_DEVICE_INFO));
                    model = S(u.chModelName);
                    serial = S(u.chSerialNumber);
                    name = S(u.chUserDefinedName);
                }

                list.Add(new MvsDeviceInfo
                {
                    Index = i,
                    Name = string.IsNullOrWhiteSpace(name) ? (string.IsNullOrWhiteSpace(model) ? $"MVS 相机 {i}" : model) : name,
                    Model = model,
                    Serial = serial,
                    Port = gige ? "GigE" : "USB3",
                    IsGige = gige,
                    Info = info,
                });
            }
        }
        catch (Exception ex)
        {
            error = FriendlyError("MVS 枚举异常：", ex);
        }
        return list;
    }

    // ---------------------------------------------------------------- 开关

    public bool Open()
    {
        if (IsOpened) return true;
        EnsureNativeRuntime();
        try
        {
            _dev = new MyCamera();
            _info = Device.Info;
            int ret = _dev.MV_CC_CreateDevice_NET(ref _info);
            if (ret != MyCamera.MV_OK) { Fail(DescribeRet("创建设备", ret)); return false; }

            ret = _dev.MV_CC_OpenDevice_NET();
            if (ret != MyCamera.MV_OK) { Fail(DescribeRet("打开设备", ret)); return false; }

            // 把相机页所有能映射的节点一次性写进去；不支持的节点会被安全忽略
            ApplyNodeSettings();

            // 断线只在日志里报出来；不在这里回调里 Close/Destroy（SDK 线程里重入会崩）
            _exceptionCb = OnException;
            _dev.MV_CC_RegisterExceptionCallBack_NET(_exceptionCb, IntPtr.Zero);

            ret = _dev.MV_CC_StartGrabbing_NET();
            if (ret != MyCamera.MV_OK) { Fail(DescribeRet("开始采集", ret)); return false; }

            _opened = true;
            Log?.Invoke($"[MVS] 已打开 {Device.Name}（{Device.Port}{(SoftTrigger ? "，软触发" : "，连续采集")}）");
            return true;
        }
        catch (Exception ex)
        {
            Fail(FriendlyError("打开异常：", ex));
            return false;
        }
    }

    private void OnException(uint msgType, IntPtr user)
    {
        if (msgType == MyCamera.MV_EXCEPTION_DEV_DISCONNECT)
        {
            // SDK 回调线程里不 Close/Destroy，只把状态翻掉；页面定时器会看到断线
            _opened = false;
            _running = false;
            Log?.Invoke("[MVS] 相机断线，请重新连接");
        }
    }

    private void Fail(string msg)
    {
        Log?.Invoke("[MVS] " + msg);
        try
        {
            _dev?.MV_CC_StopGrabbing_NET();
            _dev?.MV_CC_CloseDevice_NET();
            _dev?.MV_CC_DestroyDevice_NET();
        }
        catch { }
        _dev = null;
        _opened = false;
    }

    /// <summary>把相机页参数映射到 MVS 节点；不同相机支持的节点不一样，不支持的直接跳过。</summary>
    private void ApplyNodeSettings()
    {
        if (_dev == null) return;
        var s = _settings;

        if (Device.IsGige)
        {
            int packet = s.PacketSize > 0 ? s.PacketSize : _dev.MV_CC_GetOptimalPacketSize_NET();
            if (packet > 0) TryInt("GevSCPSPacketSize", packet);
            if (s.InterPacketDelay > 0)
            {
                TryInt("GevSCPSDelay", s.InterPacketDelay);
                TryInt("GevSCPSDelayMax", s.InterPacketDelay);
            }
        }

        TryEnumText("AcquisitionMode", AcquisitionText(s.AcquisitionMode));
        TryEnumText("PixelFormat", PixelFormatText(s.PixelFormat));

        int bin = FirstDigit(s.Binning);
        TryInt("BinningHorizontal", bin);
        TryInt("BinningVertical", bin);

        TryInt("Width", s.Width);
        TryInt("Height", s.Height);
        TryInt("OffsetX", s.RoiX);
        TryInt("OffsetY", s.RoiY);
        TryInt("MaxNumBuffer", s.BufferCount);

        TryEnum("ExposureAuto", s.ExposureAuto ? 2u : 0u);
        if (!s.ExposureAuto && s.ExposureUs > 0) TryFloat("ExposureTime", s.ExposureUs);
        TryEnum("GainAuto", s.GainAuto ? 2u : 0u);
        if (!s.GainAuto && s.Gain > 0) TryFloat("Gain", s.Gain);

        TryBool("GammaEnable", Math.Abs(s.Gamma - 1.0) > 0.001);
        if (Math.Abs(s.Gamma - 1.0) > 0.001) TryFloat("Gamma", s.Gamma);
        if (Math.Abs(s.Brightness) > 0.001)
        {
            TryBool("BrightnessEnable", true);
            TryFloat("Brightness", s.Brightness);
            TryInt("Brightness", (int)s.Brightness);
        }
        if (Math.Abs(s.Contrast) > 0.001)
        {
            TryBool("ContrastEnable", true);
            TryFloat("Contrast", s.Contrast);
            TryInt("Contrast", (int)s.Contrast);
        }
        if (Math.Abs(s.Sharpness) > 0.001)
        {
            TryBool("SharpnessEnable", true);
            TryFloat("Sharpness", s.Sharpness);
            TryInt("Sharpness", (int)s.Sharpness);
        }

        TryEnum("BalanceWhiteAuto", s.WhiteBalanceAuto ? 2u : 0u);
        if (!s.WhiteBalanceAuto)
        {
            TryFloat("BalanceWhiteR", s.WhiteBalanceR);
            TryFloat("BalanceWhiteG", s.WhiteBalanceG);
            TryFloat("BalanceWhiteB", s.WhiteBalanceB);
        }

        if (s.FrameRate > 0)
        {
            TryBool("AcquisitionFrameRateEnable", true);
            TryFloat("AcquisitionFrameRate", s.FrameRate);
        }

        TryBool("ReverseX", s.FlipH);
        TryBool("ReverseY", s.FlipV);

        TryEnum("TriggerMode", s.Continuous ? 0u : 1u);
        if (!s.Continuous)
        {
            TryEnumText("TriggerSource", TriggerSourceText(s.TriggerSource));
            TryEnumText("TriggerActivation", TriggerEdgeText(s.TriggerEdge));
        }
    }

    private void TryInt(string name, int value)
    {
        if (_dev == null) return;
        try { _dev.MV_CC_SetIntValue_NET(name, (uint)Math.Max(0, value)); } catch { }
    }

    private void TryFloat(string name, double value)
    {
        if (_dev == null) return;
        try { _dev.MV_CC_SetFloatValue_NET(name, (float)value); } catch { }
    }

    private void TryBool(string name, bool value)
    {
        if (_dev == null) return;
        try { _dev.MV_CC_SetBoolValue_NET(name, value); } catch { }
    }

    private void TryEnum(string name, uint value)
    {
        if (_dev == null) return;
        try { _dev.MV_CC_SetEnumValue_NET(name, value); } catch { }
    }

    private void TryEnumText(string name, string value)
    {
        if (_dev == null) return;
        try { _dev.MV_CC_SetEnumValueByString_NET(name, value); } catch { }
    }

    private static int FirstDigit(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 1;
        foreach (char c in text) if (char.IsDigit(c)) return Math.Max(1, c - '0');
        return 1;
    }

    private static string AcquisitionText(string mode) => mode switch
    {
        "单帧" => "SingleFrame",
        "多帧" => "MultiFrame",
        _ => "Continuous",
    };

    private static string TriggerSourceText(string source) => source switch
    {
        "外部Line0" => "Line0",
        "外部Line1" => "Line1",
        "外部Line2" => "Line2",
        "外部Line3" => "Line3",
        _ => "Software",
    };

    private static string TriggerEdgeText(string edge) => edge switch
    {
        "下降沿" => "FallingEdge",
        "任意沿" => "AnyEdge",
        _ => "RisingEdge",
    };

    private static string PixelFormatText(string format) => format switch
    {
        "Mono8" => "Mono8",
        "Mono12" => "Mono12",
        "BGR8" => "BGR8Packed",
        _ => "RGB8Packed",
    };

    public void Start(string? serial = null)
    {
        if (_running) return;
        if (!Open()) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "MvsCamera" };
        _thread.Start();
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        try { _thread?.Join(300); } catch { }
        _thread = null;
        try { _dev?.MV_CC_StopGrabbing_NET(); } catch { }
        Log?.Invoke("[MVS] 已停止采集");
    }

    private void Loop()
    {
        while (_running)
        {
            try
            {
                var bmp = GrabOne();
                if (bmp != null) FrameReady?.Invoke(bmp);
                else Thread.Sleep(20);
            }
            catch (Exception ex)
            {
                Log?.Invoke("[MVS] 取图异常：" + ex.Message);
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>软触发出一次。</summary>
    public bool SoftTriggerOnce()
    {
        if (!IsOpened) return false;
        try { return _dev!.MV_CC_SetCommandValue_NET("TriggerSoftware") == MyCamera.MV_OK; }
        catch { return false; }
    }

    bool ICamera.SoftTrigger() => SoftTriggerOnce();

    public BitmapSource? GrabOne()
    {
        using var mat = GrabMat(_settings.TimeoutMs > 0 ? _settings.TimeoutMs : 1000);
        return mat == null ? null : ToBitmap(mat);
    }

    /// <summary>抓一帧 BGR Mat；流程里的「拍张照片」直接用它。</summary>
    public Mat? GrabMat(int timeoutMs = 1000)
    {
        if (!IsOpened || _dev == null) return null;

        int wait = timeoutMs > 0 ? timeoutMs : (_settings.TimeoutMs > 0 ? _settings.TimeoutMs : 1000);
        var frame = new MyCamera.MV_FRAME_OUT();
        int ret = _dev.MV_CC_GetImageBuffer_NET(ref frame, wait);
        if (ret != MyCamera.MV_OK) return null;

        try
        {
            int w = frame.stFrameInfo.nWidth, h = frame.stFrameInfo.nHeight;
            if (w <= 0 || h <= 0) return null;

            var srcType = frame.stFrameInfo.enPixelType;
            bool mono = IsMono(srcType);
            bool ready = srcType == MyCamera.MvGvspPixelType.PixelType_Gvsp_Mono8
                      || srcType == MyCamera.MvGvspPixelType.PixelType_Gvsp_RGB8_Packed
                      || srcType == MyCamera.MvGvspPixelType.PixelType_Gvsp_BGR8_Packed;

            IntPtr data = frame.pBufAddr;
            int used = w * h * (mono ? 1 : 3);

            if (!ready)
            {
                if (_convertBuf == IntPtr.Zero || _convertSize < used)
                {
                    if (_convertBuf != IntPtr.Zero) Marshal.FreeHGlobal(_convertBuf);
                    _convertBuf = Marshal.AllocHGlobal(used);
                    _convertSize = used;
                }
                var cp = new MyCamera.MV_PIXEL_CONVERT_PARAM
                {
                    nWidth = (ushort)w,
                    nHeight = (ushort)h,
                    pSrcData = frame.pBufAddr,
                    nSrcDataLen = frame.stFrameInfo.nFrameLen,
                    enSrcPixelType = srcType,
                    enDstPixelType = mono
                        ? MyCamera.MvGvspPixelType.PixelType_Gvsp_Mono8
                        : MyCamera.MvGvspPixelType.PixelType_Gvsp_RGB8_Packed,
                    pDstBuffer = _convertBuf,
                    nDstBufferSize = (uint)used,
                };
                if (_dev.MV_CC_ConvertPixelType_NET(ref cp) != MyCamera.MV_OK) return null;
                data = cp.pDstBuffer;
                used = (int)cp.nDstLen;
            }

            if (_copy.Length < used) _copy = new byte[used];
            Marshal.Copy(data, _copy, 0, used);

            var mat = new Mat(h, w, mono ? MatType.CV_8UC1 : MatType.CV_8UC3);
            Marshal.Copy(_copy, 0, mat.Data, used);
            if (!mono && srcType != MyCamera.MvGvspPixelType.PixelType_Gvsp_BGR8_Packed)
                Cv2.CvtColor(mat, mat, ColorConversionCodes.RGB2BGR);
            if (_settings.SaveImage) SaveFrame(mat);
            return mat;
        }
        finally
        {
            // 拷贝/转换完成后立刻还回去，pBufAddr 在 Free 之后就失效
            _dev.MV_CC_FreeImageBuffer_NET(ref frame);
        }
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
            var path = Path.Combine(dir, $"mvs_{DateTime.Now:yyyyMMddHHmmssfff}{ext}");
            Cv2.ImWrite(path, mat);
            Log?.Invoke($"[MVS] 已存图 {path}");
        }
        catch (Exception ex) { Log?.Invoke("[MVS] 存图失败：" + ex.Message); }
    }

    public void Close()
    {
        Stop();
        try
        {
            if (_dev != null)
            {
                _dev.MV_CC_StopGrabbing_NET();
                _dev.MV_CC_CloseDevice_NET();
                _dev.MV_CC_DestroyDevice_NET();
            }
        }
        catch { }
        _dev = null;
        _opened = false;
        _exceptionCb = null;
        if (_convertBuf != IntPtr.Zero) { Marshal.FreeHGlobal(_convertBuf); _convertBuf = IntPtr.Zero; _convertSize = 0; }
    }

    public void Dispose() => Close();

    // ---------------------------------------------------------------- 工具

    private static bool IsMono(MyCamera.MvGvspPixelType t) => t switch
    {
        MyCamera.MvGvspPixelType.PixelType_Gvsp_Mono8 or
        MyCamera.MvGvspPixelType.PixelType_Gvsp_Mono10 or
        MyCamera.MvGvspPixelType.PixelType_Gvsp_Mono10_Packed or
        MyCamera.MvGvspPixelType.PixelType_Gvsp_Mono12 or
        MyCamera.MvGvspPixelType.PixelType_Gvsp_Mono12_Packed => true,
        _ => false,
    };

    private static BitmapSource ToBitmap(Mat mat)
    {
        int ch = mat.Channels();
        var pf = ch == 1 ? PixelFormats.Gray8 : PixelFormats.Bgr24;
        int stride = mat.Width * ch;
        var bytes = new byte[stride * mat.Height];
        Marshal.Copy(mat.Data, bytes, 0, bytes.Length);
        var wb = new WriteableBitmap(mat.Width, mat.Height, 96, 96, pf, null);
        wb.WritePixels(new System.Windows.Int32Rect(0, 0, mat.Width, mat.Height), bytes, stride, 0);
        wb.Freeze();
        return wb;
    }

    /// <summary>
    /// MVS 原生 DLL 通常装在 Common Files 里，不在程序目录也不一定在 PATH 中。
    /// 这里自动把 Win64_x64 下的原生 DLL 拷到 exe 同目录，装了运行库就不用手工搬。
    /// </summary>
    private static void EnsureNativeRuntime()
    {
        if (_nativeRuntimeChecked) return;
        _nativeRuntimeChecked = true;
        try
        {
            string appDir = AppDomain.CurrentDomain.BaseDirectory;
            if (File.Exists(Path.Combine(appDir, "MvCameraControl.dll"))) return;

            string runtime = Environment.GetEnvironmentVariable("MVS_RUNTIME")
                             ?? @"C:\Program Files (x86)\Common Files\MVS\Runtime\Win64_x64";
            if (!Directory.Exists(runtime)) return;

            foreach (var dll in Directory.GetFiles(runtime, "*.dll"))
            {
                string dst = Path.Combine(appDir, Path.GetFileName(dll));
                if (!File.Exists(dst)) File.Copy(dll, dst, false);
            }
        }
        catch { }
    }

    private static string DescribeRet(string action, int ret)
    {
        string code = $"0x{unchecked((uint)ret):X8}";
        string hint = unchecked((uint)ret) switch
        {
            0x80000004 => "参数不对，检查曝光/触发/像素格式设置",
            0x8000000B => "缺原生运行库 MvCameraControl.dll，先安装 MVS Runtime",
            0x80000203 => "相机被占用或无访问权限：关掉 MVS 客户端/其它程序对这台相机的占用，流程和相机页会用同一台共享相机",
            0x80000204 => "设备忙或网络断开：稍后再试并检查网线",
            0x80000206 => "网络错误：检查 IP、网线和防火墙",
            0x80000211 => "设备已断开：重新插拔或重启相机",
            _ => "",
        };
        return string.IsNullOrEmpty(hint) ? $"{action}失败 {code}" : $"{action}失败 {code}：{hint}";
    }

    private static string FriendlyError(string prefix, Exception ex)
    {
        string m = ex.Message;
        if (m.Contains("MvCameraControl.dll", StringComparison.OrdinalIgnoreCase)
            || m.Contains("0x8007007E", StringComparison.OrdinalIgnoreCase))
        {
            return "缺 MVS 原生运行库（MvCameraControl.dll）。请安装迈德威视 MVS Runtime（64 位）；" +
                   "装好后软件会自动从 C:\\Program Files (x86)\\Common Files\\MVS\\Runtime\\Win64_x64 复制原生 DLL，" +
                   "也可以手工把该目录的 DLL 放到 NoCodeVision.exe 同目录后重启。";
        }
        return prefix + m;
    }

    private static string S(object? v)
    {
        if (v == null) return "";
        if (v is byte[] b)
        {
            int n = Array.IndexOf(b, (byte)0);
            if (n < 0) n = b.Length;
            return Encoding.ASCII.GetString(b, 0, n).Trim();
        }
        return v.ToString()?.Trim('\0', ' ', '\r', '\n') ?? "";
    }
}
