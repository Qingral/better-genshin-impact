using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Helpers;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal static class FastInputHelper
{
    public const int DefaultClickHoldMs = 20;
    public const int DefaultPreDownMs = 5;

    public static void MoveToCapture(int captureWidth, int captureHeight, double clickX, double clickY)
    {
        var rect = SystemControl.GetCaptureRect(TaskContext.Instance().GameHandle);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            rect = TaskContext.Instance().SystemInfo.CaptureAreaRect;
        }

        var scaleX = rect.Width / Math.Max(1.0, captureWidth);
        var scaleY = rect.Height / Math.Max(1.0, captureHeight);
        var screenX = rect.X + clickX * scaleX;
        var screenY = rect.Y + clickY * scaleY;
        var workingArea = PrimaryScreen.WorkingArea;
        var absX = screenX * 65535.0 / Math.Max(1, workingArea.Width);
        var absY = screenY * 65535.0 / Math.Max(1, workingArea.Height);
        InputHub.Foreground.Mouse.MoveMouseTo(absX, absY);
    }

    public static void MoveTo1080P(double x1080, double y1080)
    {
        MoveToCapture(1920, 1080, x1080, y1080);
    }

    public static async Task<long> FastClickCaptureAsync(
        int captureWidth,
        int captureHeight,
        double clickX,
        double clickY,
        int preDownMs = DefaultPreDownMs,
        int holdMs = DefaultClickHoldMs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        MoveToCapture(captureWidth, captureHeight, clickX, clickY);
        if (preDownMs > 0)
        {
            await PreciseDelayHelper.DelayAsync(preDownMs, ct);
        }

        var clickDownTick = Stopwatch.GetTimestamp();
        InputHub.Foreground.Mouse.LeftButtonDown();
        try
        {
            if (holdMs > 0)
            {
                await PreciseDelayHelper.DelayAsync(holdMs, ct);
            }
        }
        finally
        {
            InputHub.Foreground.Mouse.LeftButtonUp();
        }

        return clickDownTick;
    }

    public static Task<long> FastClick1080PAsync(
        double x1080,
        double y1080,
        int preDownMs = DefaultPreDownMs,
        int holdMs = DefaultClickHoldMs,
        CancellationToken ct = default)
    {
        return FastClickCaptureAsync(1920, 1080, x1080, y1080, preDownMs, holdMs, ct);
    }

    public static async Task<long> FastClickRegionAsync(
        Region region,
        int preDownMs = DefaultPreDownMs,
        int holdMs = DefaultClickHoldMs,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        region.Move();
        if (preDownMs > 0)
        {
            await PreciseDelayHelper.DelayAsync(preDownMs, ct);
        }

        var clickDownTick = Stopwatch.GetTimestamp();
        InputHub.Foreground.Mouse.LeftButtonDown();
        try
        {
            if (holdMs > 0)
            {
                await PreciseDelayHelper.DelayAsync(holdMs, ct);
            }
        }
        finally
        {
            InputHub.Foreground.Mouse.LeftButtonUp();
        }

        return clickDownTick;
    }
}
