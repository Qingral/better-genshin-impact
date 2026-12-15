using OpenCvSharp;
using Vanara.PInvoke;

namespace Fischless.GameCapture;

public sealed class GameCaptureFrame : IDisposable
{
    public GameCaptureFrame(Mat frame, RECT? captureRect = null)
    {
        Frame = frame;
        CaptureRect = captureRect;
    }

    public Mat Frame { get; }

    public RECT? CaptureRect { get; }

    /// <summary>
    /// 帧标识。用于上层判断"这一帧和上一帧是不是同一帧"，避免重复处理。
    /// 由 GraphicsCaptureV2 写入 frame.SystemRelativeTime.Ticks（即 WGC 提供的
    /// 系统相对时间戳，单位 100ns）；其它采集模式不赋值时保持 0。
    /// </summary>
    public long FrameIdentity { get; init; }

    public void Dispose()
    {
        Frame.Dispose();
        GC.SuppressFinalize(this);
    }
}
