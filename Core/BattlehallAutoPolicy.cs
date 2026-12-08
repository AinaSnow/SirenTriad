namespace SirenTriad.Core;

public enum BattlehallActionKind
{
    None,
    AcceptMatchConfirm,
    ConfirmRuleSetting,
    AcceptMatchRequest,
    SelectDeck,
    UnregisterMatchQueue,
    CloseMatchResult,
}

public readonly record struct BattlehallObservation(
    DateTime NowUtc,
    uint TerritoryId,
    bool InTripleTriadMatch,
    bool MatchNeedsAck,
    bool MatchStoppedByError,
    string MatchStatus,
    bool LovmStatusVisible,
    bool LovmConfirmVisible,
    int LovmConfirmMode,
    bool LovmReadyVisible,
    bool RuleSettingVisible,
    bool RuleAnnounceVisible,
    bool RequestVisible,
    bool SelDeckVisible,
    bool ResultVisible);

public readonly record struct BattlehallDecision(
    BattlehallActionKind Action,
    int DeckSlot,
    string Status);

public readonly record struct BattlehallDeckRouting(
    bool Enabled,
    int DefaultSlot,
    int ReverseSlot,
    int ComboSlot,
    int AscensionSlot,
    int OrderChaosSlot);

public static class BattlehallDeckSelector
{
    public static (int Slot, string Reason) SelectSlot(BattlehallDeckRouting routing, IReadOnlyList<string> detectedRules)
    {
        var def = Math.Clamp(routing.DefaultSlot, 0, 4);
        if (!routing.Enabled || detectedRules.Count == 0)
            return (def, "");

        if (detectedRules.Contains("逆转") && routing.ReverseSlot is >= 0 and <= 4)
            return (routing.ReverseSlot, "逆转");

        var hasSame = detectedRules.Contains("同数");
        var hasPlus = detectedRules.Contains("加算");
        if ((hasSame || hasPlus) && routing.ComboSlot is >= 0 and <= 4)
            return (routing.ComboSlot, hasSame && hasPlus ? "同数/加算" : hasSame ? "同数" : "加算");

        if (detectedRules.Contains("同类强化") && routing.AscensionSlot is >= 0 and <= 4)
            return (routing.AscensionSlot, "同类强化");

        var hasOrder = detectedRules.Contains("秩序");
        var hasChaos = detectedRules.Contains("混乱");
        if ((hasOrder || hasChaos) && routing.OrderChaosSlot is >= 0 and <= 4)
            return (routing.OrderChaosSlot, hasOrder && hasChaos ? "秩序/混乱" : hasOrder ? "秩序" : "混乱");

        return (def, "");
    }
}

public sealed class BattlehallAutoPolicy
{
    public const uint BattlehallTerritoryId = 579;
    public const int TripleTriadConfirmMode = 2;

    private static readonly TimeSpan StandardSettle = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ResultSettle = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan UnregisterCloseDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromMilliseconds(1500);

    private PopupGate confirmGate;
    private PopupGate ruleSettingGate;
    private PopupGate requestGate;
    private PopupGate selDeckGate;
    private PopupGate resultCloseGate;

    private DateTime? resultFirstSeen;
    private bool resultCounted;
    private bool resultUnregisterSent;
    private DateTime? resultUnregisterSentAt;
    private bool stoppingAfterResultClose;

    public bool Enabled { get; private set; }
    public int MatchesCompleted { get; private set; }
    public string Status { get; private set; } = "未开启";

    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            Enabled = true;
            MatchesCompleted = 0;
            ResetRuntimeLatches();
            Status = "已开启，等待检测对局室状态…";
            return;
        }

        Enabled = false;
        ResetRuntimeLatches();
        Status = "未开启";
    }

    public void Fail(string reason)
    {
        Enabled = false;
        ResetRuntimeLatches();
        Status = reason;
    }

    public BattlehallDecision Evaluate(BattlehallObservation obs, int deckSlot, int maxMatches, string deckRuleReason = "")
    {
        var clampedDeck = Math.Clamp(deckSlot, 0, 4);
        var clampedMax = Math.Clamp(maxMatches, 0, 99);

        if (!obs.LovmConfirmVisible) confirmGate.Reset();
        if (!obs.RuleSettingVisible) ruleSettingGate.Reset();
        if (!obs.RequestVisible) requestGate.Reset();
        if (!obs.SelDeckVisible) selDeckGate.Reset();
        if (!obs.ResultVisible)
        {
            resultFirstSeen = null;
            resultCounted = false;
            resultUnregisterSent = false;
            resultUnregisterSentAt = null;
            resultCloseGate.Reset();
        }

        if (!Enabled)
            return new(BattlehallActionKind.None, clampedDeck, Status);

        if (stoppingAfterResultClose && !obs.ResultVisible)
        {
            Enabled = false;
            stoppingAfterResultClose = false;
            Status = $"已完成目标 {MatchesCompleted}/{clampedMax} 局，已取消参加登录并停止";
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.MatchNeedsAck || obs.MatchStoppedByError)
        {
            Enabled = false;
            ResetRuntimeLatches();
            Status = "自动出牌异常停止，对局室自动循环已暂停：" + obs.MatchStatus;
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.TerritoryId != BattlehallTerritoryId)
        {
            Status = "当前不在九宫幻卡对局室（已暂停操作）";
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.ResultVisible)
        {
            resultFirstSeen ??= obs.NowUtc;
            if (!resultCounted)
            {
                resultCounted = true;
                MatchesCompleted++;
            }

            var reachedLimit = clampedMax > 0 && MatchesCompleted >= clampedMax;
            if (reachedLimit) stoppingAfterResultClose = true;

            if (obs.NowUtc - resultFirstSeen.Value < ResultSettle)
            {
                Status = reachedLimit
                    ? $"第 {MatchesCompleted}/{clampedMax} 局结算中，准备取消参加登录并停止…"
                    : FormatProgress("结算中，准备关闭并继续排队…", clampedMax);
                return new(BattlehallActionKind.None, clampedDeck, Status);
            }

            if (stoppingAfterResultClose)
            {
                if (!resultUnregisterSent)
                {
                    resultUnregisterSent = true;
                    resultUnregisterSentAt = obs.NowUtc;
                    Status = $"已达目标 {MatchesCompleted}/{clampedMax} 局，正在勾选取消参加登录…";
                    return new(BattlehallActionKind.UnregisterMatchQueue, clampedDeck, Status);
                }

                if (resultUnregisterSentAt is { } sentAt && obs.NowUtc - sentAt < UnregisterCloseDelay)
                {
                    Status = $"已达目标 {MatchesCompleted}/{clampedMax} 局，正在关闭结算界面…";
                    return new(BattlehallActionKind.None, clampedDeck, Status);
                }

                if (resultCloseGate.Ready(obs.NowUtc, TimeSpan.Zero, RetryCooldown))
                {
                    Status = $"已达目标 {MatchesCompleted}/{clampedMax} 局，点击结束并停止…";
                    return new(BattlehallActionKind.CloseMatchResult, clampedDeck, Status);
                }

                return new(BattlehallActionKind.None, clampedDeck, Status);
            }

            if (resultCloseGate.Ready(obs.NowUtc, TimeSpan.Zero, RetryCooldown))
            {
                Status = FormatProgress("关闭结算，保持房间内匹配继续排队…", clampedMax);
                return new(BattlehallActionKind.CloseMatchResult, clampedDeck, Status);
            }

            Status = FormatProgress("等待结算界面关闭…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        // If user lowered MaxMatches to <= MatchesCompleted while waiting between matches, stop cleanly before accepting another match.
        if (clampedMax > 0 && MatchesCompleted >= clampedMax && !obs.InTripleTriadMatch && !obs.LovmReadyVisible)
        {
            Enabled = false;
            ResetRuntimeLatches();
            Status = $"已达目标 {MatchesCompleted}/{clampedMax} 局，已停止自动循环（如需退出排队请手动取消参加登录）";
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.InTripleTriadMatch)
        {
            Status = FormatProgress("对局进行中（由幻卡助手自动出牌）", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.SelDeckVisible)
        {
            var reasonPrefix = string.IsNullOrEmpty(deckRuleReason) ? "" : $"规则命中「{deckRuleReason}」，";
            if (selDeckGate.Ready(obs.NowUtc, StandardSettle, RetryCooldown))
            {
                Status = FormatProgress($"{reasonPrefix}自动选择卡组 {clampedDeck + 1}…", clampedMax);
                return new(BattlehallActionKind.SelectDeck, clampedDeck, Status);
            }
            Status = FormatProgress($"{reasonPrefix}准备选择卡组 {clampedDeck + 1}…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.RequestVisible)
        {
            if (requestGate.Ready(obs.NowUtc, StandardSettle, RetryCooldown))
            {
                Status = FormatProgress("自动确认对战开始…", clampedMax);
                return new(BattlehallActionKind.AcceptMatchRequest, clampedDeck, Status);
            }
            Status = FormatProgress("准备确认对战开始…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.RuleSettingVisible)
        {
            if (ruleSettingGate.Ready(obs.NowUtc, StandardSettle, RetryCooldown))
            {
                Status = FormatProgress("自动确认对战规则（申请）…", clampedMax);
                return new(BattlehallActionKind.ConfirmRuleSetting, clampedDeck, Status);
            }
            Status = FormatProgress("准备确认对战规则…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.LovmConfirmVisible)
        {
            if (obs.LovmConfirmMode != TripleTriadConfirmMode)
            {
                Status = "检测到非幻卡匹配确认窗口，已忽略";
                return new(BattlehallActionKind.None, clampedDeck, Status);
            }

            if (confirmGate.Ready(obs.NowUtc, StandardSettle, RetryCooldown))
            {
                Status = FormatProgress("匹配就绪，自动点击参加…", clampedMax);
                return new(BattlehallActionKind.AcceptMatchConfirm, clampedDeck, Status);
            }
            Status = FormatProgress("匹配就绪，准备自动点击参加…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.RuleAnnounceVisible)
        {
            Status = FormatProgress("大会规则公示中，等待进入对局…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.LovmReadyVisible)
        {
            Status = FormatProgress("已接受匹配，等待对手确认…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        if (obs.LovmStatusVisible)
        {
            Status = FormatProgress("房间内匹配排队中，等待匹配…", clampedMax);
            return new(BattlehallActionKind.None, clampedDeck, Status);
        }

        Status = FormatProgress("等待开始排队（请在游戏内点击「参加登录」）", clampedMax);
        return new(BattlehallActionKind.None, clampedDeck, Status);
    }

    private string FormatProgress(string message, int maxMatches)
    {
        if (MatchesCompleted == 0 && maxMatches == 0) return message;
        var counter = maxMatches > 0 ? $"已完成 {MatchesCompleted}/{maxMatches} 局" : $"已完成 {MatchesCompleted} 局";
        return $"{message}（{counter}）";
    }

    private void ResetRuntimeLatches()
    {
        confirmGate.Reset();
        ruleSettingGate.Reset();
        requestGate.Reset();
        selDeckGate.Reset();
        resultCloseGate.Reset();
        resultFirstSeen = null;
        resultCounted = false;
        resultUnregisterSent = false;
        resultUnregisterSentAt = null;
        stoppingAfterResultClose = false;
    }

    private struct PopupGate
    {
        public DateTime? FirstSeen;
        public DateTime? LastFired;

        public void Reset()
        {
            FirstSeen = null;
            LastFired = null;
        }

        public bool Ready(DateTime now, TimeSpan settle, TimeSpan cooldown)
        {
            FirstSeen ??= now;
            if (now - FirstSeen.Value < settle) return false;
            if (LastFired is { } last && now - last < cooldown) return false;
            LastFired = now;
            return true;
        }
    }
}
