using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoFight.Assets;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPick.Assets;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight;

/// <summary>两个策略入口共用的单场生命周期。退出战斗作用域后才能恢复界面和拾取。</summary>
internal static class FightRunner
{
    internal static CancellationTokenSource? LinkPathing(CombatScenes scenes, CancellationToken ct) =>
        scenes.PathingToken.Value is { CanBeCanceled: true } path && path != ct
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, path) : null;

    internal static async Task<bool> RunAsync(FightExecutionContext fightCtx, CombatScenes scenes,
        AutoFightParam param, AutoFightTask.TaskFightFinishDetectConfig config, Func<Task> strategy,
        Func<Task>? prepare = null)
    {
        var ct = fightCtx.ExternalToken;
        var detector = fightCtx.UseAsyncFinishDetect ? new AsyncFightEndDetector(fightCtx, config) : null;
        // 经验检测跟随整场任务，波次取消和归位期间均不中断。
        ExperienceDetector? experience = null;
        var timeoutMs = param.Timeout * 1000L;
        long experienceStartMs;
        var shouldPickup = false;
        try
        {
            for (var waveIndex = 1; ; waveIndex++)
            {
                try
                {
                    using var ctxScope = fightCtx.UseScope();
                    ct.ThrowIfCancellationRequested();
                    scenes.BeforeTask(fightCtx.FightToken);
                    AutoFightTask.FightStatusFlag = true;
                    AutoFightTask.NoTargetEndRequested = false;
                    if (waveIndex == 1)
                    {
                        if (param.KazuhaPickupEnabled && param.ExpBasedPickupEnabled)
                        {
                            using var frame = CaptureToRectArea();
                            experience = new ExperienceDetector(AutoFightAssets.Get(frame).ExperienceRecognitionObjects, ct);
                            experience.Start();
                        }

                        if (prepare != null)
                        {
                            using var preInput = InputHub.BeginOperation(fightCtx.FightToken);
                            await prepare();
                            ct.ThrowIfCancellationRequested();
                            if (param.FinishDetectConfig.AsyncFightEndVerboseLog)
                                Logger.LogInformation("JSON PreActions 已完成，从现在开始计时并应用开战阻断");
                            else
                                Logger.LogDebug("JSON PreActions 已完成，从现在开始计时并应用开战阻断");
                        }

                        fightCtx.MarkBattleStart();
                        AutoFightTask.FightStartTime = fightCtx.FightStartTime;
                    }
                    await RunWorkersAsync(fightCtx, param, detector, strategy, waveIndex);
                }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    fightCtx.TryRequestEnd(FightEndReason.Faulted);
                    throw;
                }
                finally
                {
                    AutoFightTask.FightStatusFlag = false;
                    scenes.BeforeTask(ct);
                }

                ct.ThrowIfCancellationRequested();
                var timer = fightCtx.FightStopwatch;
                experienceStartMs = timer.ElapsedMilliseconds;
                if (detector == null || fightCtx.EndReason != FightEndReason.Detected) break;

                var firstDetectElapsedMs = fightCtx.CancelIssuedElapsedMs >= 0
                    ? fightCtx.CancelIssuedElapsedMs : timer.ElapsedMilliseconds;
                experienceStartMs = firstDetectElapsedMs;
                await detector.EnsureReturnedToMainUiAsync(ct);
                ct.ThrowIfCancellationRequested();
                var recoveredElapsedMs = timer.ElapsedMilliseconds;
                if (config.WaveRecheckMs == 0 || recoveredElapsedMs >= timeoutMs) break;

                var elapsed = recoveredElapsedMs - firstDetectElapsedMs;
                var waitMs = (int)Math.Max(config.WaveRecheckMs - elapsed, 80);
                if (recoveredElapsedMs + waitMs >= timeoutMs) break;
                if (config.AsyncFightEndVerboseLog)
                    Logger.LogInformation("进入分波复核 wave={Wave} targetWindowMs={Window} alreadyElapsedMs={Elapsed} extraWaitMs={Wait}",
                        waveIndex, config.WaveRecheckMs, elapsed, waitMs);
                else
                    Logger.LogDebug("进入分波复核 wave={Wave} targetWindowMs={Window} alreadyElapsedMs={Elapsed} extraWaitMs={Wait}",
                        waveIndex, config.WaveRecheckMs, elapsed, waitMs);
                await Task.Delay(waitMs, ct);
                if (timer.ElapsedMilliseconds >= timeoutMs) break;
                if (await detector.VerifyStillOutOfCombatAsync(ct))
                {
                    await detector.EnsureReturnedToMainUiAsync(ct, isFinalRecheck: true);
                    break;
                }

                ct.ThrowIfCancellationRequested();
                if (timer.ElapsedMilliseconds >= timeoutMs) break;
                fightCtx.WaveReenterCount++;
                if (config.AsyncFightEndVerboseLog)
                    Logger.LogInformation("分波复核检测到新波次进战，立刻重开第 {Wave} 波战斗", waveIndex + 1);
                else
                    Logger.LogDebug("分波复核检测到新波次进战，立刻重开第 {Wave} 波战斗", waveIndex + 1);
                fightCtx.ResetForNextWave();
            }

            ct.ThrowIfCancellationRequested();
            if (experience == null) return true;
            var deadline = experienceStartMs + 1100;
            while (!experience.HasDetectedExperience)
            {
                var remaining = deadline - fightCtx.FightStopwatch.ElapsedMilliseconds;
                if (remaining <= 0) break;
                await Delay((int)Math.Min(100, remaining), ct);
            }
        }
        finally
        {
            LogSummary(fightCtx, config.AsyncFightEndVerboseLog);
            if (experience != null)
            {
                using (experience)
                {
                    await experience.StopAsync();
                    shouldPickup = experience.HasDetectedExperience;
                }
            }
        }
        ct.ThrowIfCancellationRequested();
        Logger.LogInformation("基于经验值判断：{Result} 战后拾取", shouldPickup ? "执行" : "不执行");
        return shouldPickup;
    }

    private static async Task RunWorkersAsync(FightExecutionContext fightCtx, AutoFightParam param,
        AsyncFightEndDetector? detector, Func<Task> strategy, int waveIndex)
    {
        var token = fightCtx.FightToken;
        var bgToken = fightCtx.BackgroundToken;
        using var unfreezeCts = CancellationTokenSource.CreateLinkedTokenSource(bgToken);
        using var targetingCts = CancellationTokenSource.CreateLinkedTokenSource(bgToken);
        using var timeout = new CancellationTokenSource();
        using var registration = timeout.Token.Register(() => fightCtx.TryRequestEnd(FightEndReason.Timeout));
        // 超出系统定时器范围时仍由循环内的超时判断处理。
        if (detector != null && param.Timeout <= (uint.MaxValue - 1) / 1000)
            timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(0, param.Timeout * 1000L - fightCtx.FightStopwatch.ElapsedMilliseconds)));

        var detection = detector == null ? Task.CompletedTask : Task.Run(() => detector.RunAsync(waveIndex));
        var unfreeze = Task.Run(async () =>
        {
            try { await FrozenStateDetector.RunAsync(unfreezeCts.Token); }
            catch (Exception e) when (unfreezeCts.IsCancellationRequested && e is OperationCanceledException or NormalEndException) { }
            catch (Exception e) { Logger.LogError(e, "自动解冻循环异常"); }
        });
        var targeting = param.EnableCombatTargeting ? Task.Run(async () =>
        {
            try
            {
                await AvatarRecognition.ContinuousTargetingLoopAsync(targetingCts.Token);
            }
            catch (Exception e) when (targetingCts.IsCancellationRequested && e is OperationCanceledException or NormalEndException) { }
            catch (Exception e) { Logger.LogError(e, "持续索敌循环异常"); }
        }) : Task.CompletedTask;
        fightCtx.AttachBackgroundWorkers(Task.WhenAll(unfreeze, targeting, detection));

        try
        {
            await Task.Run(async () =>
            {
                try
                {
                    using var inputScope = InputHub.BeginOperation(fightCtx.FightToken);
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await strategy();
                    }
                    finally
                    {
                        await fightCtx.StopMovementsAsync();
                    }
                    token.ThrowIfCancellationRequested();
                    fightCtx.TryRequestEnd(AutoFightTask.FightEndRequested
                        ? FightEndReason.RecoveryRequested : FightEndReason.Detected, cancelFight: detector != null);
                }
                catch (Exception e) when (e is OperationCanceledException or NormalEndException &&
                    token.IsCancellationRequested && !fightCtx.ExternalToken.IsCancellationRequested)
                {
                    // 内部结束请求已记录原因，输入作用域已释放按键。
                }
                finally
                {
                    fightCtx.StrategyStoppedElapsedMs = fightCtx.FightStopwatch.ElapsedMilliseconds;
                }
            });
        }
        catch
        {
            if (!fightCtx.ExternalToken.IsCancellationRequested)
                fightCtx.TryRequestEnd(FightEndReason.Faulted);
            throw;
        }
        finally
        {
            await Task.WhenAll(unfreezeCts.CancelAsync(), targetingCts.CancelAsync(), unfreeze, targeting, detection);
        }
    }

    // 琴长 E 期间最多保留一次在途识别，结束后再决定是否需要第二次拾取。
    internal static async Task<(ESkillCdTracker.Attempt? Attempt, bool Retry)> ExecuteJeanPickupAsync(
        CombatScript script, CombatScenes scenes, bool retry, CancellationToken ct)
    {
        ESkillCdTracker.Attempt? attempt = null;
        Task<bool>? probe = null;
        try
        {
            foreach (var command in script.CombatCommands)
            {
                ct.ThrowIfCancellationRequested();
                attempt = command.ExecuteWithSkillAttempt(scenes) ?? attempt;
                if (!retry || probe is { IsCompleted: false }) continue;
                if (probe != null && await probe)
                {
                    retry = false;
                    continue;
                }
                probe = Task.Run(async () =>
                {
                    await Task.Delay(60, ct);
                    using var frame = CaptureToRectArea();
                    using var match = frame.Find(AutoPickAssets.Get(frame, TaskContext.Instance().Config.AutoPickConfig.PickKey).PickRo);
                    return match.IsExist();
                }, ct);
            }
        }
        finally
        {
            if (probe != null && await probe) retry = false;
        }
        return (attempt, retry);
    }

    private static void LogSummary(FightExecutionContext ctx, bool verboseLog)
    {
        var stopMs = ctx.CancelIssuedElapsedMs >= 0 && ctx.StrategyStoppedElapsedMs >= ctx.CancelIssuedElapsedMs
            ? ctx.StrategyStoppedElapsedMs - ctx.CancelIssuedElapsedMs : -1;
        if (verboseLog)
        {
            Logger.LogInformation("{StrategyKind} 战斗结束 原因={Reason} totalMs={TotalMs} strategyStopMs={StopMs} recoverMs={RecoverMs} ESC={Esc} 探测轮数={Rounds} PreHidden={Hidden} VanishHit={Vanish} DiamondHit={Diamond} FallbackHit={Fallback} BurstFiltered={Burst} ReviveHandled={Revive} SkippedCheck={Skipped} PreHiddenDiamondHit={PreDiamond} WaveReenter={Reenter}",
                ctx.StrategyKind, ctx.EndReason, ctx.FightStopwatch.ElapsedMilliseconds, stopMs, ctx.RecoverElapsedMs,
                ctx.UsedEscFallback, ctx.ProbeRounds, ctx.PreHiddenCount, ctx.VanishHitCount, ctx.DiamondHitCount,
                ctx.FallbackHitCount, ctx.BurstFilteredCount, ctx.ReviveHandledCount, ctx.SkippedCheckCount,
                ctx.PreHiddenDiamondHitCount, ctx.WaveReenterCount);
        }
        else
        {
            Logger.LogInformation("{StrategyKind} 战斗结束：原因={Reason}，耗时={TotalMs}ms（归位={RecoverMs}ms）",
                ctx.StrategyKind, ctx.EndReason, ctx.FightStopwatch.ElapsedMilliseconds, ctx.RecoverElapsedMs);
            Logger.LogDebug("{StrategyKind} 战斗结束 原因={Reason} totalMs={TotalMs} strategyStopMs={StopMs} recoverMs={RecoverMs} ESC={Esc} 探测轮数={Rounds} PreHidden={Hidden} VanishHit={Vanish} DiamondHit={Diamond} FallbackHit={Fallback} BurstFiltered={Burst} ReviveHandled={Revive} SkippedCheck={Skipped} PreHiddenDiamondHit={PreDiamond} WaveReenter={Reenter}",
                ctx.StrategyKind, ctx.EndReason, ctx.FightStopwatch.ElapsedMilliseconds, stopMs, ctx.RecoverElapsedMs,
                ctx.UsedEscFallback, ctx.ProbeRounds, ctx.PreHiddenCount, ctx.VanishHitCount, ctx.DiamondHitCount,
                ctx.FallbackHitCount, ctx.BurstFilteredCount, ctx.ReviveHandledCount, ctx.SkippedCheckCount,
                ctx.PreHiddenDiamondHitCount, ctx.WaveReenterCount);
        }
    }
}
