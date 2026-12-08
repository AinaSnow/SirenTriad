using Dalamud.Plugin.Services;
using SirenTriad.Core;

namespace SirenTriad.Runtime;

// Only Tick/Play/Reset (the framework/UI thread) touch game state. HTTP tasks return data only.
public sealed class MatchController(GameReader reader, Configuration config, IPluginLog log) : IDisposable
{
    private readonly SolverClient solver = new();
    private readonly PlacementLatch latch = new();
    private CancellationTokenSource? cancellation;
    private Task<MoveResponse>? pending;
    private Snapshot? requested;
    private DateTime solveStartedAt;
    private long loggedSession = -1;
    private long loggedHandsSession = -1;
    private string pvpPoolCacheKey = "";
    private int[] pvpPoolCache = [];
    private string stableKey = "";
    private string attemptedKey = "";
    private DateTime stableSince;
    private DateTime sentAt;
    private int sentCount;
    private long sentSession;
    private bool waitingForPlacement;
    private bool needsAcknowledgment;
    public bool AutoPlay { get; private set; }
    public bool NeedsAck => needsAcknowledgment;
    public bool StoppedByError { get; private set; }
    public Snapshot? Current { get; private set; }
    public Suggestion? Move { get; private set; }
    public string Status { get; private set; } = "等待对局";
    public string LastRequest { get; private set; } = "";
    public string LastResponse { get; private set; } = "";
    public ReadDiagnostics? LastDiagnostics => reader.LastDiagnostics;

    public void SetAutoPlay(bool value)
    {
        AutoPlay = value && !needsAcknowledgment;
        if (AutoPlay) StoppedByError = false;
    }

    public void Tick()
    {
        try
        {
            Current = reader.Read(config.OwnerOverride);
            var s = Current;
            if (s == null)
            {
                Cancel(); Move = null; stableKey = attemptedKey = "";
                waitingForPlacement = false; needsAcknowledgment = false;
                Status = reader.Status; return;
            }
            if (s.Session != loggedSession && s.MyOwner is 1 or 2)
            {
                loggedSession = s.Session;
                var d = reader.LastDiagnostics;
                log.Information("[Match] New session={Session} pvp={Pvp} owner={Owner} opp={Opp} rules={Rules} blue={Blue} red={Red} unlocked={BU}/{RU}",
                    s.Session, s.IsPlayerMatch, s.MyOwner, s.Opponent, s.Rules, d?.BlueName ?? "", d?.RedName ?? "",
                    d?.BlueUnlockedCount ?? 0, d?.RedUnlockedCount ?? 0);
            }
            if (s.Session != loggedHandsSession && s.MyOwner is 1 or 2 && s.Problem.Length == 0)
            {
                loggedHandsSession = s.Session;
                log.Information("[Match] Hands session={Session} my=[{My}] opp=[{Opp}]",
                    s.Session, FormatCards(s.MyHand), FormatCards(s.OppHand));
            }
            if (waitingForPlacement)
            {
                if (s.Session != sentSession || s.Placed > sentCount)
                {
                    waitingForPlacement = false;
                    log.Information("[Match] Placement confirmed session={Session} placed={Prev}->{Cur}", s.Session, sentCount, s.Placed);
                }
                else if (DateTime.UtcNow - sentAt > TimeSpan.FromSeconds(6))
                {
                    AutoPlay = false; needsAcknowledgment = true; StoppedByError = true; waitingForPlacement = false;
                    Status = "6 秒内未确认落子，自动出牌已停止；检查棋盘后点击重新分析";
                    var d = reader.LastDiagnostics;
                    log.Warning("[Match] Placement confirmation timeout (6s): session={Session} placed={Placed} owner={Owner} cur={Cur} phase={Phase} timer={BT}/{RT} unlocked={BU}/{RU}",
                        s.Session, s.Placed, s.MyOwner, s.CurrentPlayer, s.Phase,
                        d?.BlueTimerSeconds ?? -1, d?.RedTimerSeconds ?? -1,
                        d?.BlueUnlockedCount ?? 0, d?.RedUnlockedCount ?? 0);
                }
            }
            if (needsAcknowledgment) return;
            if (s.Key != stableKey)
            {
                stableKey = s.Key; stableSince = DateTime.UtcNow;
                Cancel(); Move = null; attemptedKey = "";
            }
            if (!s.CanSolve || (s.IsPlayerMatch ? !config.PlayerEnabled : !config.NpcEnabled))
            {
                Cancel(); Move = null;
                Status = !s.CanSolve ? reader.Status : "当前对局类型已关闭";
                return;
            }
            if (waitingForPlacement || latch.Blocked(s)) { Status = "等待落子确认／下一回合"; return; }
            if (pending is { IsCompleted: true })
            {
                var finished = pending; pending = null;
                var elapsedMs = (DateTime.UtcNow - solveStartedAt).TotalMilliseconds;
                try
                {
                    var response = finished.GetAwaiter().GetResult();
                    LastResponse = System.Text.Json.JsonSerializer.Serialize(response);
                    if (requested?.Key == s.Key) Move = MoveValidation.Validate(s, response);
                    Status = Move?.Description ?? "已丢弃过期建议";
                    log.Information("[Match] Solved in {Ms:F0}ms -> {Move} (engine={Engine}, clockLeft={Clock}s, board=[{Board}])",
                        elapsedMs, Status, response.Engine ?? "unknown", reader.ActiveTurnSecondsLeft ?? -1, FormatBoard(s.Board));
                }
                catch (Exception e)
                {
                    AutoPlay = false; StoppedByError = true;
                    Status = "求解失败，已停自动出牌：" + e.Message;
                    log.Warning(e, "[Match] Solve failed after {Ms:F0}ms (clockLeft={Clock}s)", elapsedMs, reader.ActiveTurnSecondsLeft ?? -1);
                }
                finally { cancellation?.Dispose(); cancellation = null; requested = null; }
            }
            if (Move != null)
            {
                if (AutoPlay && DateTime.UtcNow - stableSince >= TimeSpan.FromMilliseconds(550)) Play();
                return;
            }
            if (pending != null) { Status = "正在求解…"; return; }
            if (attemptedKey == s.Key || DateTime.UtcNow - stableSince < TimeSpan.FromMilliseconds(400)) return;
            var effectiveThink = OwnerResolver.ComputeEffectiveThinkSeconds(config.ThinkSeconds, reader.ActiveTurnSecondsLeft, s.IsPlayerMatch);
            var pvpPool = ResolvePvpOpponentPool(s);
            var request = MoveRequest.From(s, config.LegacyWireSides, effectiveThink, pvpPool);
            LastRequest = System.Text.Json.JsonSerializer.Serialize(request, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            requested = s; attemptedKey = s.Key; solveStartedAt = DateTime.UtcNow;
            cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(request.MaxTime + 5));
            pending = solver.Solve(config.ServiceUrl, request, cancellation.Token);
            Status = reader.ActiveTurnSecondsLeft is > 0 && effectiveThink < config.ThinkSeconds - 0.1
                ? $"正在求解（按剩余 {reader.ActiveTurnSecondsLeft}s 限时 {effectiveThink:F1}s）…"
                : "正在求解…";
            log.Information("[Match] Solve started session={Session} placed={Placed} owner={Owner} first={First} maxTime={Max:F1}s (cfg={Cfg:F1}s clock={Clock}s pvpPool={Pool})",
                s.Session, s.Placed, s.MyOwner, reader.LastDiagnostics?.FirstPlayer ?? 0,
                request.MaxTime, config.ThinkSeconds, reader.ActiveTurnSecondsLeft ?? -1, request.NpcIds.Length);
        }
        catch (Exception e)
        {
            Cancel(); Move = null; AutoPlay = false; StoppedByError = true;
            Status = "读取失败，已暂停：" + e.Message;
            log.Error(e, "[Match] Tick failed");
        }
    }

    public void Play()
    {
        if (Current is not { } s || Move is not { } move || latch.Blocked(s) || needsAcknowledgment
            || (s.IsPlayerMatch ? !config.PlayerEnabled : !config.NpcEnabled)) return;
        if (!MoveValidation.CanPlay(s, move)) { Move = null; return; }

        try
        {
            var outcome = reader.Play(s, move, config.OwnerOverride);
            if (outcome == PlayOutcome.RejectedBeforeSend)
            {
                // Callback was NOT sent (state changed or hand slot still locked); re-evaluate next tick without latching!
                Move = null;
                attemptedKey = "";
                Status = "落子前局面变动或手牌未就绪，重新确认…";
                log.Information("[Match] Play rejected before FireCallback (session={Session} placed={Placed} hand={Hand} board={Board}); will retry",
                    s.Session, s.Placed, move.HandSlot, move.BoardSlot);
                return;
            }

            latch.Mark(s);
            waitingForPlacement = true; sentAt = DateTime.UtcNow; sentCount = s.Placed; sentSession = s.Session;
            Status = "已提交落子，等待棋盘确认";
            log.Information("[Match] Play outcome={Outcome} session={Session} placed={Placed} hand={Hand} board={Board}",
                outcome, s.Session, s.Placed, move.HandSlot, move.BoardSlot);
        }
        catch (Exception e)
        {
            AutoPlay = false; StoppedByError = true;
            Status = "出牌失败：" + e.Message;
            log.Error(e, "[Match] Play threw exception");
        }
        Move = null;
    }

    public void Reset()
    {
        Cancel(); Move = null; attemptedKey = stableKey = "";
        needsAcknowledgment = false; StoppedByError = false; waitingForPlacement = false; AutoPlay = false;
        latch.Reset(); Status = "准备重新分析";
    }

    private int[]? ResolvePvpOpponentPool(Snapshot s)
    {
        if (!s.IsPlayerMatch || !config.PvpMetaOpponentPool || !s.OppHand.Any(c => c.Present && !c.Known))
            return null;
        var tacticalRules = DeckRecommender.NormalizeTacticalRules(
            s.Rules.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var key = string.Join(',', tacticalRules);
        if (key == pvpPoolCacheKey && pvpPoolCache.Length >= 5)
            return pvpPoolCache;
        pvpPoolCacheKey = key;
        pvpPoolCache = DeckRecommender.BuildPvpOpponentPool(reader.Catalog.AllCards, tacticalRules);
        return pvpPoolCache;
    }

    private static string FormatCards(Card[] cards) =>
        string.Join(' ', cards.Select((c, i) =>
            !c.Present ? $"{i + 1}:-"
            : !c.Known ? $"{i + 1}:?"
            : $"{i + 1}:#{c.Id}({c.U}/{c.R}/{c.D}/{c.L},t{c.Type},s{c.Rarity})"));

    private static string FormatBoard(Card[] board) =>
        string.Join(' ', board.Select((c, i) =>
            !c.Present ? "" : $"{i}:{(c.Owner == 1 ? 'B' : 'R')}#{c.Id}").Where(x => x.Length > 0));

    private void Cancel()
    {
        cancellation?.Cancel(); cancellation?.Dispose(); cancellation = null;
        if (pending != null)
            _ = pending.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        pending = null; requested = null;
    }
    public void Dispose() { Cancel(); solver.Dispose(); }
}
