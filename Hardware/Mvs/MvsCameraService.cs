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

    /// <summary>抓一帧 BGR 图；失败时 message 里带原因。</summary>
    public Mat? Grab(int index, double exposureUs, double gain, double fps, bool softTrigger,
                     int timeoutMs, out string message)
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
            var key = $"{dev.Index}|{exposureUs:F0}|{gain:F0}|{fps:F0}|{softTrigger}";

            if (_cam == null || _key != key)
            {
                CloseCore();
                var cam = new MvsCamera(dev)
                {
                    ExposureUs = exposureUs,
                    Gain = gain,
                    FrameRate = fps,
                    SoftTrigger = softTrigger,
                };
                cam.Log += s => LastError = s;
                if (!cam.Open())
                {
                    message = string.IsNullOrWhiteSpace(LastError) ? "打开 MVS 相机失败" : LastError;
                    cam.Dispose();
                    return null;
                }
                _cam = cam;
                _key = key;
            }

            if (softTrigger && !_cam.SoftTriggerOnce())
            {
                message = "软触发失败（检查 TriggerSource 设置）";
                return null;
            }

            var mat = _cam.GrabMat(Math.Max(100, timeoutMs));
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

    public void Close() => CloseCore();

    private void CloseCore()
    {
        try { _cam?.Dispose(); } catch { }
        _cam = null;
        _key = "";
    }
}
