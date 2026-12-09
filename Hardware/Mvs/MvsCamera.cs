using System;
using System.Collections.Generic;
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

    public MvsCamera(MvsDeviceInfo device) => Device = device;

    public MvsDeviceInfo Device { get; }
    public string DeviceName => Device.Name;
    public bool IsOpened => _dev != null && _opened;
    public bool IsGrabbing => _running;
    private bool _opened;

    /// <summary>曝光时间（微秒），0 = 不动相机的自动曝光。</summary>
    public double ExposureUs { get; set; }
    /// <summary>模拟增益，0 = 不动相机的自动增益。</summary>
    public double Gain { get; set; }
    /// <summary>帧率上限（fps），0 = 不动。</summary>
    public double FrameRate { get; set; }
    /// <summary>软触发。打开后由 SoftTriggerOnce() 出手。</summary>
    public bool SoftTrigger { get; set; }

    public event Action<BitmapSource>? FrameReady;
    public event Action<string>? Log;

    // ---------------------------------------------------------------- 枚举

    /// <summary>枚举网口 + USB 相机；失败返回空表，原因写在 error 里。</summary>
    public static List<MvsDeviceInfo> Enumerate(out string error)
    {
        error = "";
        var list = new List<MvsDeviceInfo>();
        try
        {
            var devList = new MyCamera.MV_CC_DEVICE_INFO_LIST();
            int ret = MyCamera.MV_CC_EnumDevices_NET(MyCamera.MV_GIGE_DEVICE | MyCamera.MV_USB_DEVICE, ref devList);
            if (ret != MyCamera.MV_OK)
            {
                error = $"MVS 枚举失败 0x{ret:X8}（没装 MVS 运行库？）";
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
            error = "MVS 枚举异常：" + ex.Message;
        }
        return list;
    }

    // ---------------------------------------------------------------- 开关

    public bool Open()
    {
        if (IsOpened) return true;
        try
        {
            _dev = new MyCamera();
            _info = Device.Info;
            int ret = _dev.MV_CC_CreateDevice_NET(ref _info);
            if (ret != MyCamera.MV_OK) { Fail($"创建设备失败 0x{ret:X8}"); return false; }

            ret = _dev.MV_CC_OpenDevice_NET();
            if (ret != MyCamera.MV_OK) { Fail($"打开设备失败 0x{ret:X8}"); return false; }

            if (Device.IsGige)
            {
                // 网口相机按厂商示例探测最佳包大小，不设的话大图容易丢包
                int packet = _dev.MV_CC_GetOptimalPacketSize_NET();
                if (packet > 0) _dev.MV_CC_SetIntValue_NET("GevSCPSPacketSize", (uint)packet);
            }

            if (SoftTrigger)
            {
                _dev.MV_CC_SetEnumValue_NET("TriggerMode", 1);
                _dev.MV_CC_SetEnumValueByString_NET("TriggerSource", "Software");
            }
            else _dev.MV_CC_SetEnumValue_NET("TriggerMode", 0);

            if (ExposureUs > 0)
            {
                _dev.MV_CC_SetEnumValue_NET("ExposureAuto", 0);
                _dev.MV_CC_SetFloatValue_NET("ExposureTime", (float)ExposureUs);
            }
            if (Gain > 0)
            {
                _dev.MV_CC_SetEnumValue_NET("GainAuto", 0);
                _dev.MV_CC_SetFloatValue_NET("Gain", (float)Gain);
            }
            if (FrameRate > 0)
            {
                _dev.MV_CC_SetBoolValue_NET("AcquisitionFrameRateEnable", true);
                _dev.MV_CC_SetFloatValue_NET("AcquisitionFrameRate", (float)FrameRate);
            }

            // 断线只在日志里报出来；不在这里回调里 Close/Destroy（SDK 线程里重入会崩）
            _exceptionCb = OnException;
            _dev.MV_CC_RegisterExceptionCallBack_NET(_exceptionCb, IntPtr.Zero);

            ret = _dev.MV_CC_StartGrabbing_NET();
            if (ret != MyCamera.MV_OK) { Fail($"开始采集失败 0x{ret:X8}"); return false; }

            _opened = true;
            Log?.Invoke($"[MVS] 已打开 {Device.Name}（{Device.Port}{(SoftTrigger ? "，软触发" : "，连续采集")}）");
            return true;
        }
        catch (Exception ex)
        {
            Fail("打开异常：" + ex.Message);
            return false;
        }
    }

    private void OnException(uint msgType, IntPtr user)
    {
        if (msgType == MyCamera.MV_EXCEPTION_DEV_DISCONNECT)
            Log?.Invoke("[MVS] 相机断线，请重新连接");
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

    public BitmapSource? GrabOne()
    {
        using var mat = GrabMat(1000);
        return mat == null ? null : ToBitmap(mat);
    }

    /// <summary>抓一帧 BGR Mat；流程里的「拍张照片」直接用它。</summary>
    public Mat? GrabMat(int timeoutMs = 1000)
    {
        if (!IsOpened || _dev == null) return null;

        var frame = new MyCamera.MV_FRAME_OUT();
        int ret = _dev.MV_CC_GetImageBuffer_NET(ref frame, timeoutMs);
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
            return mat;
        }
        finally
        {
            // 拷贝/转换完成后立刻还回去，pBufAddr 在 Free 之后就失效
            _dev.MV_CC_FreeImageBuffer_NET(ref frame);
        }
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
