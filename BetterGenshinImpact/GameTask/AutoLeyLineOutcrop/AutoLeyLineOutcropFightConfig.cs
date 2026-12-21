using BetterGenshinImpact.GameTask.AutoFight;
using CommunityToolkit.Mvvm.ComponentModel;
using System;

namespace BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;

[Serializable]
public partial class AutoLeyLineOutcropFightConfig : ObservableObject
{
    [ObservableProperty] private string _strategyName = "";

    /// <summary>
    /// 英文逗号分割，强制指定队伍角色。
    /// </summary>
    [ObservableProperty] private string _teamNames = "";

    /// <summary>
    /// 检测战斗结束。
    /// </summary>
    [ObservableProperty] private bool _fightFinishDetectEnabled = true;

    [ObservableProperty] private bool _autoUnfreezeEnabled = true;

    /// <summary>
    /// 根据技能CD优化出招人员。
    /// </summary>
    [ObservableProperty] private string _actionSchedulerByCd = "";

    [Serializable]
    public partial class FightFinishDetectConfig : ObservableObject
    {
        [ObservableProperty] private bool _asyncFightEndDetectEnabled = true;
        [ObservableProperty] private int _asyncDetectIntervalMs = 60;
        [ObservableProperty] private int _asyncDetectDelayMs = 40;
        [ObservableProperty] private int _waveRecheckMs = 500;
        [ObservableProperty] private bool _asyncFightEndVerboseLog = false;
        [ObservableProperty] private bool _fastCheckEnabled = false;
        [ObservableProperty] private bool _rotateFindEnemyEnabled = false;
        [ObservableProperty] private string _fastCheckParams = "";
        [ObservableProperty] private bool _checkAfterSwitchAvatar = false;
        [ObservableProperty] private string _checkEndDelay = "";
        [ObservableProperty] private string _beforeDetectDelay = "";
        [ObservableProperty] private int _rotaryFactor = 10;
        [ObservableProperty] private bool _isFirstCheck = false;
        [ObservableProperty] private bool _checkBeforeBurst = false;
        [ObservableProperty] private bool _skipFightEndCheckWhenEnemyVisible = false;
        [ObservableProperty] private double _blockCheckBeforeBattleSeconds = 0;
        [ObservableProperty] private double _asyncBlockCheckBeforeBattleSeconds = 0;
        [ObservableProperty] private bool _paimonEndCheckEnabled = false;
        [ObservableProperty] private double _paimonEndCheckDelay = 0.1;
    }

    [ObservableProperty] private FightFinishDetectConfig _finishDetectConfig = new();
    [ObservableProperty] private string _guardianAvatar = string.Empty;
    [ObservableProperty] private bool _guardianCombatSkip = false;
    [ObservableProperty] private bool _guardianAvatarHold = false;
    [ObservableProperty] private bool _burstEnabled = false;
    [ObservableProperty] private bool _swimmingEnabled = false;
    [ObservableProperty] private bool _kazuhaPickupEnabled = true;
    [ObservableProperty] private bool _qinDoublePickUp = false;
    [ObservableProperty] private int _timeout = 120;
    [ObservableProperty] private bool _seekEnemyEnabled = false;
    [ObservableProperty] private int _seekEnemyIntervalSeconds = 3;
    [ObservableProperty] private int _seekEnemyRotaryFactor = 6;

    public void CopyFromAutoFightConfig(AutoFightConfig source)
    {
        StrategyName = source.StrategyName;
        TeamNames = source.TeamNames;
        FightFinishDetectEnabled = source.FightFinishDetectEnabled;
        AutoUnfreezeEnabled = source.AutoUnfreezeEnabled;
        ActionSchedulerByCd = source.ActionSchedulerByCd;
        GuardianAvatar = source.GuardianAvatar;
        GuardianCombatSkip = source.GuardianCombatSkip;
        GuardianAvatarHold = source.GuardianAvatarHold;
        BurstEnabled = source.BurstEnabled;
        SwimmingEnabled = source.SwimmingEnabled;
        KazuhaPickupEnabled = source.KazuhaPickupEnabled;
        QinDoublePickUp = source.QinDoublePickUp;
        Timeout = source.Timeout;

        FinishDetectConfig.FastCheckEnabled = source.FinishDetectConfig.FastCheckEnabled;
        FinishDetectConfig.RotateFindEnemyEnabled = source.FinishDetectConfig.RotateFindEnemyEnabled;
        FinishDetectConfig.FastCheckParams = source.FinishDetectConfig.FastCheckParams;
        FinishDetectConfig.CheckAfterSwitchAvatar = source.FinishDetectConfig.CheckAfterSwitchAvatar;
        FinishDetectConfig.CheckEndDelay = source.FinishDetectConfig.CheckEndDelay;
        FinishDetectConfig.BeforeDetectDelay = source.FinishDetectConfig.BeforeDetectDelay;
        FinishDetectConfig.RotaryFactor = source.FinishDetectConfig.RotaryFactor;
        FinishDetectConfig.IsFirstCheck = source.FinishDetectConfig.IsFirstCheck;
        FinishDetectConfig.CheckBeforeBurst = source.FinishDetectConfig.CheckBeforeBurst;
        FinishDetectConfig.SkipFightEndCheckWhenEnemyVisible = source.FinishDetectConfig.SkipFightEndCheckWhenEnemyVisible;
        FinishDetectConfig.AsyncFightEndDetectEnabled = source.FinishDetectConfig.AsyncFightEndDetectEnabled;
        FinishDetectConfig.AsyncDetectIntervalMs = source.FinishDetectConfig.AsyncDetectIntervalMs;
        FinishDetectConfig.AsyncDetectDelayMs = source.FinishDetectConfig.AsyncDetectDelayMs;
        FinishDetectConfig.WaveRecheckMs = source.FinishDetectConfig.WaveRecheckMs;
        FinishDetectConfig.AsyncFightEndVerboseLog = source.FinishDetectConfig.AsyncFightEndVerboseLog;
        FinishDetectConfig.BlockCheckBeforeBattleSeconds = source.FinishDetectConfig.BlockCheckBeforeBattleSeconds;
        FinishDetectConfig.AsyncBlockCheckBeforeBattleSeconds = source.FinishDetectConfig.AsyncBlockCheckBeforeBattleSeconds;
        FinishDetectConfig.PaimonEndCheckEnabled = source.FinishDetectConfig.PaimonEndCheckEnabled;
        FinishDetectConfig.PaimonEndCheckDelay = source.FinishDetectConfig.PaimonEndCheckDelay;
    }

    public AutoFightConfig ToAutoFightConfig()
    {
        var config = new AutoFightConfig
        {
            StrategyName = StrategyName,
            TeamNames = TeamNames,
            FightFinishDetectEnabled = FightFinishDetectEnabled,
            AutoUnfreezeEnabled = AutoUnfreezeEnabled,
            ActionSchedulerByCd = ActionSchedulerByCd,
            GuardianAvatar = GuardianAvatar,
            GuardianCombatSkip = GuardianCombatSkip,
            GuardianAvatarHold = GuardianAvatarHold,
            BurstEnabled = BurstEnabled,
            SwimmingEnabled = SwimmingEnabled,
            Timeout = Timeout,

            // 地脉花战斗不启用战斗后拾取逻辑。
            PickDropsAfterFightEnabled = false,
            PickDropsAfterFightSeconds = 0,
            KazuhaPickupEnabled = false,
            QinDoublePickUp = false,
            OnlyPickEliteDropsMode = "DisableAutoPickupForNonElite",
            KazuhaPartyName = string.Empty,
            BattleThresholdForLoot = null
        };

        config.FinishDetectConfig = new AutoFightConfig.FightFinishDetectConfig
        {
            FastCheckEnabled = FinishDetectConfig.FastCheckEnabled,
            RotateFindEnemyEnabled = FinishDetectConfig.RotateFindEnemyEnabled,
            FastCheckParams = FinishDetectConfig.FastCheckParams,
            CheckAfterSwitchAvatar = FinishDetectConfig.CheckAfterSwitchAvatar,
            CheckEndDelay = FinishDetectConfig.CheckEndDelay,
            BeforeDetectDelay = FinishDetectConfig.BeforeDetectDelay,
            RotaryFactor = FinishDetectConfig.RotaryFactor,
            IsFirstCheck = FinishDetectConfig.IsFirstCheck,
            CheckBeforeBurst = FinishDetectConfig.CheckBeforeBurst,
            SkipFightEndCheckWhenEnemyVisible = FinishDetectConfig.SkipFightEndCheckWhenEnemyVisible,
            AsyncFightEndDetectEnabled = FinishDetectConfig.AsyncFightEndDetectEnabled,
            AsyncDetectIntervalMs = FinishDetectConfig.AsyncDetectIntervalMs,
            AsyncDetectDelayMs = FinishDetectConfig.AsyncDetectDelayMs,
            WaveRecheckMs = FinishDetectConfig.WaveRecheckMs,
            AsyncFightEndVerboseLog = FinishDetectConfig.AsyncFightEndVerboseLog,
            BlockCheckBeforeBattleSeconds = FinishDetectConfig.BlockCheckBeforeBattleSeconds,
            AsyncBlockCheckBeforeBattleSeconds = FinishDetectConfig.AsyncBlockCheckBeforeBattleSeconds,
            PaimonEndCheckEnabled = FinishDetectConfig.PaimonEndCheckEnabled,
            PaimonEndCheckDelay = FinishDetectConfig.PaimonEndCheckDelay
        };

        return config;
    }
}
