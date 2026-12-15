using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight;

internal static unsafe partial class FrozenStateDetector
{
    internal static bool IsFrozen(Mat src)
    {
        if (src == null || src.IsDisposed || src.Empty() || src.Depth() != MatType.CV_8U)
            return false;

        int channels = src.Channels(), width = src.Cols, height = src.Rows;
        if (channels < 3 || width <= 0 || height <= 0 || src.Data == IntPtr.Zero) return false;
        try
        {
            var data = (byte*)src.Data;
            long step = src.Step();
            // 按逻辑像素中心采样，胶囊的横向范围是图标范围的子集。
            long* offsets = stackalloc long[53];
            for (int i = 0; i < 53; i++)
                offsets[i] = ((1388L + i) * 2 + 1) * width / 3840 * channels;

            int red = 0, light = 0;
            for (int y = 514; y <= 565; y++)
            {
                byte* row = data + ((2L * y + 1) * height / 2160) * step;
                for (int i = 0; i < 53; i++)
                {
                    byte* p = row + offsets[i];
                    // 两个色域的绿色分量不重叠。裂隙达标后只需继续统计红色。
                    int g = p[1];
                    if (g >= 180)
                    {
                        if (light < 40 && p[0] >= 180 && p[2] >= 180) light++;
                        continue;
                    }
                    if ((uint)(g - 55) > 60) continue;
                    int b = p[0], r = p[2];
                    if ((uint)(b - 45) <= 60 && r >= 210 && r - g >= 110 && r - b >= 110)
                        red++;
                }
            }
            if (red < 400 || red > 1150 || light < 40) return false;

            int white = 0, dark = 0;
            for (int y = 580; y <= 605; y++)
            {
                if (white >= 250 && dark >= 20) return true;
                byte* row = data + ((2L * y + 1) * height / 2160) * step;
                for (int i = 8; i <= 44; i++)
                {
                    byte* p = row + offsets[i];
                    if (p[0] >= 225 && p[1] >= 225 && p[2] >= 225) white++;
                    else if (p[0] <= 110 && p[1] <= 110 && p[2] <= 110) dark++;
                }
            }
            return white >= 250 && dark >= 20;
        }
        finally
        {
            GC.KeepAlive(src);
        }
    }
}

// C# 12 的 await 需要位于安全上下文。
internal static partial class FrozenStateDetector
{
    private static bool CaptureFrozen()
    {
        using var frame = CaptureToRectArea();
        return IsFrozen(frame.SrcMat);
    }

    private static readonly object BackgroundLock = new();
    private static CancellationTokenSource? _bgCts;
    private static Task? _bgCancellation;
    private static long _lastBackgroundCheck;
    private static int _bgEscaping;
    private static int _combatWorkerCount;
    private static int _combatEscaping;

    internal static async Task RunAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _combatWorkerCount);
        try
        {
            CancelBackgroundEscape();
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
            while (await poll.WaitForNextTickAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                // 取消回调可能仍在松键。等后台彻底退出，并避免重叠战斗重复按键。
                if (Volatile.Read(ref _bgEscaping) != 0 ||
                    Interlocked.CompareExchange(ref _combatEscaping, 1, 0) != 0) continue;
                try
                {
                    if (CaptureFrozen()) await EscapeAsync(ct);
                }
                finally
                {
                    Volatile.Write(ref _combatEscaping, 0);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _combatWorkerCount);
        }
    }

    internal static void TryScheduleBackgroundCheck(Mat rawFrame, bool canSendInput, bool isSuspended)
    {
        if (!canSendInput || isSuspended)
        {
            CancelBackgroundEscape();
            return;
        }

        if (Volatile.Read(ref _combatWorkerCount) > 0 || Volatile.Read(ref _bgEscaping) != 0) return;
        lock (BackgroundLock)
        {
            // 与战斗入口的取消互斥，避免在取消之后才发布 CTS。
            if (Volatile.Read(ref _combatWorkerCount) > 0 || _bgEscaping != 0) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastBackgroundCheck != 0 &&
                Stopwatch.GetElapsedTime(_lastBackgroundCheck, now).TotalMilliseconds < 500) return;

            _lastBackgroundCheck = now;
            if (IsFrozen(rawFrame) && Interlocked.CompareExchange(ref _bgEscaping, 1, 0) == 0)
            {
                var cts = _bgCts = new CancellationTokenSource();
                _ = Task.Run(() => RunBackgroundEscapeAsync(cts));
            }
        }
    }

    internal static void CancelBackgroundEscape()
    {
        lock (BackgroundLock)
        {
            // 只发出取消信号，回调由后台任务在释放 CTS 之前等待。
            _bgCancellation ??= _bgCts?.CancelAsync();
        }
    }

    private static async Task RunBackgroundEscapeAsync(CancellationTokenSource cts)
    {
        try
        {
            await EscapeAsync(cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or NormalEndException) { }
        catch (Exception e)
        {
            Logger.LogError(e, "非战斗自动解冻异常");
        }
        finally
        {
            Task? cancellation;
            lock (BackgroundLock)
            {
                _bgCts = null;
                cancellation = _bgCancellation;
                _bgCancellation = null;
            }
            try
            {
                if (cancellation != null) await cancellation;
            }
            catch (Exception e)
            {
                Logger.LogError(e, "取消非战斗自动解冻异常");
            }
            finally
            {
                cts.Dispose();
                lock (BackgroundLock)
                {
                    _lastBackgroundCheck = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _bgEscaping, 0);
                }
            }
        }
    }

    private static async Task EscapeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Logger.LogInformation("检测到冻结或水泡禁锢，开始自动挣脱");
        var timer = Stopwatch.StartNew();
        int presses = 0;
        bool frozen = true;
        using (var inputScope = InputHub.BeginOperation(ct))
        {
            while (frozen && timer.ElapsedMilliseconds + 32 <= 1200)
            {
                ct.ThrowIfCancellationRequested();
                InputHub.Foreground.SimulateAction(GIActions.Jump, KeyType.KeyDown);
                try
                {
                    presses++;
                    await Task.Delay(16, ct);
                }
                finally
                {
                    InputHub.Foreground.SimulateAction(GIActions.Jump, KeyType.KeyUp);
                }
                await Task.Delay(16, ct);
                if (presses % 2 == 0) frozen = CaptureFrozen();
            }
        }
        Logger.LogInformation("自动挣脱{Result}，耗时 {Elapsed} ms，跳跃 {Count} 次",
            frozen ? "达到时限" : "成功", timer.ElapsedMilliseconds, presses);
        await Task.Delay(120, ct);
    }
}
