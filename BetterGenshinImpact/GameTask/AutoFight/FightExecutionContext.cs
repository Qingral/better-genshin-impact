using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Threading;

namespace BetterGenshinImpact.GameTask.AutoFight;

public enum FightEndReason
{
    None, Detected, NoTarget, Timeout, RotationLimit, RecoveryRequested, ExternalCancelled, Faulted
}

/// <summary>由单场战斗持有，策略和检测任务均退出后再释放。</summary>
public sealed class FightExecutionContext : IDisposable
{
    public static AsyncLocal<FightExecutionContext?> Current { get; } = new();

    public string StrategyKind { get; }
    public bool UseAsyncFinishDetect { get; }
    public CancellationToken ExternalToken { get; }
    private readonly CancellationToken _pathingToken;
    public CancellationTokenSource FightCts { get; private set; }
    public CancellationToken FightToken => FightCts.Token;
    public DateTime FightStartTime { get; private set; } = DateTime.Now;
    public Stopwatch FightStopwatch { get; } = Stopwatch.StartNew();

    private int _endReason;
    private long _lastBurstTicks = -1;
    public FightEndReason EndReason => (FightEndReason)Volatile.Read(ref _endReason);

    // 检测器单写，收尾时在等待策略和检测任务完成后汇总。-1 表示尚未记录。
    public int WaveReenterCount, PreHiddenDiamondHitCount;
    public int ProbeRounds, PreHiddenCount, VanishHitCount, DiamondHitCount, FallbackHitCount;
    public int BurstFilteredCount, ReviveHandledCount, SkippedCheckCount;
    public double TotalSampleCostMs;
    public long CancelIssuedElapsedMs = -1;
    public long StrategyStoppedElapsedMs = -1;
    public long RecoverElapsedMs = -1;
    public bool UsedEscFallback;

    public FightExecutionContext(string strategyKind, bool useAsyncFinishDetect, CancellationToken externalToken,
        CancellationToken pathingToken = default)
    {
        StrategyKind = strategyKind;
        UseAsyncFinishDetect = useAsyncFinishDetect;
        ExternalToken = externalToken;
        _pathingToken = pathingToken;
        FightCts = CreateFightCts();
    }

    private CancellationTokenSource CreateFightCts()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ExternalToken, _pathingToken);
        source.Token.Register(() =>
        {
            if (TryRequestEnd(FightEndReason.ExternalCancelled, cancelFight: false))
                CancelIssuedElapsedMs = FightStopwatch.ElapsedMilliseconds;
        });
        return source;
    }

    // 仅在上一波策略、移动与检测任务全部退出后调用。
    public void ResetForNextWave()
    {
        _movementCts?.Dispose();
        _movementCts = null;
        _movements.Clear();
        FightCts.Dispose();
        _endReason = (int)FightEndReason.None;
        CancelIssuedElapsedMs = StrategyStoppedElapsedMs = RecoverElapsedMs = -1;
        FightCts = CreateFightCts();
    }

    // 旧寻敌允许边移动边出招。仅策略线程登记任务，退出输入作用域前统一停止。
    private readonly List<Task> _movements = [];
    private CancellationTokenSource? _movementCts;

    internal void StartMovement(Func<CancellationToken, Task> move)
    {
        _movementCts ??= CancellationTokenSource.CreateLinkedTokenSource(FightToken);
        var token = _movementCts.Token;
        _movements.RemoveAll(t => t.IsCompletedSuccessfully);
        _movements.Add(Task.Run(() => move(token), token));
    }

    internal async Task StopMovementsAsync()
    {
        if (_movementCts == null) return;
        _movementCts.Cancel();
        try { await Task.WhenAll(_movements); }
        catch (OperationCanceledException) when (_movementCts.IsCancellationRequested) { }
    }

    internal void MarkBattleStart()
    {
        FightStartTime = DateTime.Now;
        FightStopwatch.Restart();
    }

    public IDisposable UseScope()
    {
        var scope = new Scope(Current.Value);
        Current.Value = this;
        return scope;
    }

    private sealed class Scope(FightExecutionContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            Current.Value = previous;
            _disposed = true;
        }
    }

    public bool TryRequestEnd(FightEndReason reason, bool cancelFight = true)
    {
        if (reason == FightEndReason.None || !Enum.IsDefined(reason) ||
            Interlocked.CompareExchange(ref _endReason, (int)reason, 0) != 0)
            return false;

        if (cancelFight)
        {
            CancelIssuedElapsedMs = FightStopwatch.ElapsedMilliseconds;
            FightCts.Cancel();
        }
        return true;
    }

    public void NotifyBurstSent() => Interlocked.Exchange(ref _lastBurstTicks, Environment.TickCount64);

    public long GetMsSinceLastBurst()
    {
        var ticks = Interlocked.Read(ref _lastBurstTicks);
        return ticks == -1 ? long.MaxValue : Environment.TickCount64 - ticks;
    }

    public bool IsInBurstSuppressWindow(int windowMs = 2200) => GetMsSinceLastBurst() < windowMs;

    public void Dispose()
    {
        FightStopwatch.Stop();
        _movementCts?.Dispose();
        FightCts.Dispose();
    }
}
