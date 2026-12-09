namespace NoCodeVision.Hardware;

/// <summary>
/// 没有找到真实相机时提供的默认海康模拟相机。
/// 图像生成继承 SimulatedCamera；连接参数按海康接口暴露（IP/端口/账号/密码/通道/RTSP）。
/// </summary>
public sealed class HikvisionSimulatedCamera : SimulatedCamera, IHikvisionCamera
{
    public const string DisplayName = "海康模拟相机";

    public HikvisionSimulatedCamera() : base(DisplayName) { }

    public string Ip
    {
        get => _ip;
        set { _ip = value; EmitLog($"[海康模拟] IP={value}"); }
    }
    private string _ip = "192.168.1.64";

    public int Port
    {
        get => _port;
        set { _port = value; EmitLog($"[海康模拟] 端口={value}"); }
    }
    private int _port = 8000;

    public string User
    {
        get => _user;
        set { _user = value; EmitLog($"[海康模拟] 用户名={value}"); }
    }
    private string _user = "admin";

    public string Password
    {
        get => _password;
        set { _password = value; EmitLog("[海康模拟] 密码已更新"); }
    }
    private string _password = "12345";

    public int Channel
    {
        get => _channel;
        set { _channel = Math.Clamp(value, 1, 64); EmitLog($"[海康模拟] 通道={_channel}"); }
    }
    private int _channel = 1;

    public string RtspUrl
        => $"rtsp://{User}:{Password}@{Ip}:554/Streaming/Channels/{Channel:00}";
}
