using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;

namespace BetterGenshinImpact.GameTask.AutoTrackPath.Gemini;

internal static class PreciseDelayHelper
{
    public static async Task DelayAsync(int ms, CancellationToken ct)
    {
        if (ms <= 0)
        {
            return;
        }

        if (ms >= 15)
        {
            await TaskControl.Delay(ms, ct);
            return;
        }

        var sw = Stopwatch.StartNew();
        var target = TimeSpan.FromMilliseconds(ms);
        while (sw.Elapsed < target)
        {
            ct.ThrowIfCancellationRequested();
            Thread.SpinWait(200);
        }
    }
}
