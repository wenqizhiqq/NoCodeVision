namespace NoCodeVision.Hardware;

/// <summary>
/// 相机页所有可调参数。页面改动后一次性推给当前相机：
/// 模拟相机立刻在预览上体现出来，真实相机尽量写进 SDK 节点。
/// </summary>
public sealed class CameraSettings
{
    // 曝光与增益
    public double ExposureUs { get; set; }
    public bool ExposureAuto { get; set; }
    public double Gain { get; set; }
    public bool GainAuto { get; set; }

    // 图像调整
    public double Gamma { get; set; } = 1.0;
    public double Brightness { get; set; }
    public double Contrast { get; set; }
    public double Sharpness { get; set; }
    public bool WhiteBalanceAuto { get; set; } = true;
    public double WhiteBalanceR { get; set; } = 1.0;
    public double WhiteBalanceG { get; set; } = 1.0;
    public double WhiteBalanceB { get; set; } = 1.0;

    // 触发
    public string TriggerMode { get; set; } = "连续采集";
    public string TriggerSource { get; set; } = "内部";
    public string TriggerEdge { get; set; } = "上升沿";
    public string AcquisitionMode { get; set; } = "连续采集";
    public int BufferCount { get; set; } = 1;
    public double FrameRate { get; set; } = 30;
    public int TimeoutMs { get; set; } = 1000;

    // 画面
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public string PixelFormat { get; set; } = "RGB8";
    public string Binning { get; set; } = "1x1";
    public bool FlipH { get; set; }
    public bool FlipV { get; set; }

    // 只看哪块 / 网络
    public int RoiX { get; set; }
    public int RoiY { get; set; }
    public int RoiW { get; set; }
    public int RoiH { get; set; }
    public int PacketSize { get; set; }
    public int InterPacketDelay { get; set; }

    // 存图
    public bool SaveImage { get; set; }
    public string ImageFormat { get; set; } = "PNG";
    public string SaveImagePath { get; set; } = "";

    public bool Continuous => TriggerMode is "连续采集" or "连续";
}
