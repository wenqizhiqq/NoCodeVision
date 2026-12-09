using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace NoCodeVision.Hardware;

/// <summary>
/// 跑流程和界面共用一台 MVS 相机，避免每抓一帧都重新枚举 / 打开 / 关闭。
/// 没装 MVS 运行库或被占用时只会返回 null + 一句原因，不抛异常打断流程。
/// </summary>
public sealed class MvsCameraService
{
    public static MvsCameraService Instance { get; } = new();

    private readonly object _gate = new();
    private MvsCamera? _cam;
    private string _key = "";

    public IReadOnlyList<MvsDeviceInfo> Devices { get; private set; } = Array.Empty<MvsDeviceInfo>();
    public string Status { get; private set; } = "未检测";
    public string LastError { get; private set; } = "";

    /// <summary>重新枚举相机（界面「刷新」按钮）。</summary>
    public void Refresh()
    {
        Devices = MvsCamera.Enumerate(out var error);
        LastError = error;
        Status = error.Length > 0 ? error
               : Devices.Count == 0 ? "没找到 MVS 相机（查 USB/网口和 MVS 运行库）"
               : $"找到 {Devices.Count} 台 MVS 相机";
    }

    /// <summary>兼容流程页旧参数：只带曝光/增益/帧率/软触发时，用默认参数补齐。</summary>
    public Mat? Grab(int index, double exposureUs, double gain, double fps, bool softTrigger,
                     int timeoutMs, out string message)
    {
        var settings = new CameraSettings
        {
            ExposureUs = exposureUs,
            Gain = gain,
            FrameRate = fps,
            TriggerMode = softTrigger ? "软触发" : "连续采集",
            TimeoutMs = timeoutMs,
        };
        return Grab(index, settings, out message);
    }

    /// <summary>按整页参数抓一帧 BGR 图；相机页改参数后流程也会共用同一份设置。</summary>
    public Mat? Grab(int index, CameraSettings settings, out string message)
    {
        lock (_gate)
        {
            message = "";
            if (Devices.Count == 0) Refresh();
            if (Devices.Count == 0)
            {
                message = string.IsNullOrWhiteSpace(LastError) ? "没有找到 MVS 相机" : LastError;
                return null;
            }

            var dev = Devices.FirstOrDefault(d => d.Index == index) ?? Devices[0];
            var key = $"{dev.Index}|{settings.ExposureUs:F0}|{settings.Gain:F0}|{settings.FrameRate:F0}|{settings.TriggerMode}|{settings.TriggerSource}|{settings.TriggerEdge}|{settings.AcquisitionMode}|{settings.Width}|{settings.Height}|{settings.PixelFormat}|{settings.Binning}|{settings.FlipH}|{settings.FlipV}|{settings.RoiX}|{settings.RoiY}|{settings.RoiW}|{settings.RoiH}|{settings.PacketSize}|{settings.InterPacketDelay}";

            // 相机页可能已经打开了同一台相机：直接复用，不能再 Open 第二份，否则 SDK 报 0x80000203
            bool reusable = _cam != null && _cam.Device.Index == dev.Index;
            if (!reusable)
            {
                CloseCore();
                var cam = new MvsCamera(dev);
                cam.ApplySettings(settings);
                cam.Log += s => LastError = s;
                cam.Start();
                if (!cam.IsConnected)
                {
                    message = string.IsNullOrWhiteSpace(LastError) ? "打开 MVS 相机失败" : LastError;
                    cam.Dispose();
                    return null;
                }
                _cam = cam;
                _key = key;
            }
            else
            {
                _cam!.ApplySettings(settings);
                _key = key;
                if (!_cam.IsConnected)
                {
                    _cam.Start();
                    if (!_cam.IsConnected)
                    {
                        message = string.IsNullOrWhiteSpace(LastError) ? "MVS 相机已断开，重连失败" : LastError;
                        return null;
                    }
                }
            }

            if (!settings.Continuous && !_cam.SoftTriggerOnce())
            {
                message = "软触发失败（检查 TriggerSource 设置）";
                return null;
            }

            var mat = _cam.GrabMat(Math.Max(100, settings.TimeoutMs));
            if (mat == null)
            {
                message = "MVS 抓图超时：相机没出图（检查触发、曝光、网线）";
                LastError = message;
                return null;
            }

            message = $"{_cam.DeviceName} {mat.Width}×{mat.Height}";
            return mat;
        }
    }

    /// <summary>相机页打开相机后登记进来，流程抓图直接复用这一台。</summary>
    public void Attach(MvsCamera cam)
    {
        lock (_gate)
        {
            CloseCore();
            _cam = cam;
            _key = "";
            cam.Log += s => LastError = s;
        }
    }

    /// <summary>相机页切到别的来源时，只解除登记，不重复 Dispose（由 HardwareManager 负责）。</summary>
    public void Detach()
    {
        lock (_gate)
        {
            _cam = null;
            _key = "";
        }
    }

    public void Close() => CloseCore();

    private void CloseCore()
    {
        try { _cam?.Dispose(); } catch { }
        _cam = null;
        _key = "";
    }
}
