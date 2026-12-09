namespace NoCodeVision.Hardware;

/// <summary>
/// 海康相机接口约定：真机 SDK 和"海康模拟相机"都实现这一组参数，
/// 以后接 HCNetSDK / ISAPI 时，相机页和流程都不用改绑定。
/// </summary>
public interface IHikvisionCamera : ICamera
{
    string Ip { get; set; }
    int Port { get; set; }
    string User { get; set; }
    string Password { get; set; }
    int Channel { get; set; }
    string RtspUrl { get; }
}
