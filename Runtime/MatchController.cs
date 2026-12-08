using SirenTriad.Core;

namespace SirenTriad.Runtime;

// Only Tick/Play/Reset (the framework/UI thread) touch game state. HTTP tasks return data only.
public sealed class MatchController(GameReader reader, Configuration config) : IDisposable
{
    private readonly SolverClient solver = new();
    private readonly PlacementLatch latch = new();
    private CancellationTokenSource? cancellation;
    private Task<MoveResponse>? pending;
    private Snapshot? requested;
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
            if (waitingForPlacement)
            {
                if (s.Session != sentSession || s.Placed > sentCount)
                    waitingForPlacement = false;
                else if (DateTime.UtcNow - sentAt > TimeSpan.FromSeconds(5))
                {
                    AutoPlay = false; needsAcknowledgment = true; StoppedByError = true; waitingForPlacement = false;
                    Status = "5 秒内未确认落子，自动出牌已停止；检查棋盘后点击重新分析";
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
                try
                {
                    var response = finished.GetAwaiter().GetResult();
                    LastResponse = System.Text.Json.JsonSerializer.Serialize(response);
                    if (requested?.Key == s.Key) Move = MoveValidation.Validate(s, response);
                    Status = Move?.Description ?? "已丢弃过期建议";
                }
                catch (Exception e) { AutoPlay = false; StoppedByError = true; Status = "求解失败，已停自动出牌：" + e.Message; }
                finally { cancellation?.Dispose(); cancellation = null; requested = null; }
            }
            if (Move != null)
            {
                if (AutoPlay && DateTime.UtcNow - stableSince >= TimeSpan.FromMilliseconds(600)) Play();
                return;
            }
            if (pending != null) { Status = "正在求解…"; return; }
            if (attemptedKey == s.Key || DateTime.UtcNow - stableSince < TimeSpan.FromMilliseconds(400)) return;
            var request = MoveRequest.From(s, config.LegacyWireSides, config.ThinkSeconds);
            LastRequest = System.Text.Json.JsonSerializer.Serialize(request, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            requested = s; attemptedKey = s.Key;
            cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(request.MaxTime + 8));
            pending = solver.Solve(config.ServiceUrl, request, cancellation.Token);
            Status = "正在求解…";
        }
        catch (Exception e)
        {
            Cancel(); Move = null; AutoPlay = false; StoppedByError = true;
            Status = "读取失败，已暂停：" + e.Message;
        }
    }

    public void Play()
    {
        if (Current is not { } s || Move is not { } move || latch.Blocked(s) || needsAcknowledgment
            || (s.IsPlayerMatch ? !config.PlayerEnabled : !config.NpcEnabled)) return;
        if (!MoveValidation.CanPlay(s, move)) { Move = null; return; }
        // Latch before callback: even a false callback return is not permission to double-send.
        latch.Mark(s);
        waitingForPlacement = true; sentAt = DateTime.UtcNow; sentCount = s.Placed; sentSession = s.Session;
        try { Status = reader.Play(s, move, config.OwnerOverride) ? "已提交落子，等待棋盘确认" : "回调未确认，等待棋盘更新"; }
        catch (Exception e) { AutoPlay = false; StoppedByError = true; Status = "出牌失败：" + e.Message; }
        Move = null;
    }

    public void Reset()
    {
        Cancel(); Move = null; attemptedKey = stableKey = "";
        needsAcknowledgment = false; StoppedByError = false; waitingForPlacement = false; AutoPlay = false;
        latch.Reset(); Status = "准备重新分析";
    }

    private void Cancel()
    {
        cancellation?.Cancel(); cancellation?.Dispose(); cancellation = null;
        if (pending != null)
            _ = pending.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        pending = null; requested = null;
    }
    public void Dispose() { Cancel(); solver.Dispose(); }
}
