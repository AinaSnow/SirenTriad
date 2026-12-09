using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using SirenTriad.Core;

namespace SirenTriad.Runtime;

public enum PlayOutcome
{
    RejectedBeforeSend,
    Submitted,
    SubmittedUnconfirmed,
}

public sealed record ReadDiagnostics(
    string LocalName,
    string BlueName,
    string RedName,
    string AtkBlueName,
    string AtkRedName,
    int BlueUnlockedCount,
    int RedUnlockedCount,
    int LatchedSessionOwner,
    int FirstPlayer,
    int? BlueTimerSeconds,
    int? RedTimerSeconds,
    bool TurnBannerBlocking,
    byte TurnState);

public sealed unsafe class GameReader(IGameGui gui, IObjectTable objects, GameCatalog catalog)
{
    // Verified from AddonTripleTriad::SetupPlayerSide (language x badge-type matrix):
    // Blue: sil=0 -> 138(JA)/139(CHS)/140(KO)/141(EN), sil=1 (standard PvP/Battlehall) -> 144(JA/CHS/KO)/145(EN)
    // Red:  sil=0 -> 180(JA)/181(CHS)/182(KO)/183(EN), sil=1 (standard PvP/Battlehall) -> 186(JA/CHS/KO)/187(EN)
    private static readonly uint[] BlueNameNodeIds = [139u, 144u, 138u, 140u, 141u, 145u];
    private static readonly uint[] RedNameNodeIds = [181u, 186u, 180u, 182u, 183u, 187u];
    private static readonly TimeSpan BannerMaxBlock = TimeSpan.FromMilliseconds(2500);

    private nint lastAddress;
    private long session;
    private int lastCount;
    private string lastNames = "";
    private int sessionOwner;
    private int sessionFirstPlayer;
    private bool sessionHasClock;
    private DateTime? bannerBlockedSince;
    private DateTime? pvpClockWaitSince;
    private int pvpClockWaitPlaced = -1;

    public GameCatalog Catalog => catalog;
    public string Status { get; private set; } = "等待幻卡对局";
    public int? ActiveTurnSecondsLeft { get; private set; }
    public ReadDiagnostics? LastDiagnostics { get; private set; }

    public Snapshot? Read(int ownerOverride)
    {
        var addon = (AddonTripleTriad*)gui.GetAddonByName("TripleTriad").Address;
        if (addon == null || !addon->IsVisible || !addon->IsReady || addon->RootNode == null)
        {
            lastAddress = 0;
            lastCount = 0;
            lastNames = "";
            sessionOwner = 0;
            sessionFirstPlayer = 0;
            sessionHasClock = false;
            bannerBlockedSince = null;
            pvpClockWaitSince = null;
            pvpClockWaitPlaced = -1;
            ActiveTurnSecondsLeft = null;
            Status = "等待幻卡对局";
            return null;
        }
        var root = Children(addon->RootNode);
        if (root.Length != 12) { Status = $"界面结构变化：根节点 {root.Length}/12，已暂停"; return null; }
        var ruleNodes = Children((AtkResNode*)root[4]);
        if (ruleNodes.Length != 5) { Status = "规则区域结构变化，已暂停"; return null; }
        var rules = catalog.NormalizeRules(ruleNodes.Skip(1).Select(p => Text((AtkResNode*)p)));

        var isLocalTurnPhase = addon->TurnState is TurnState.NormalMove or TurnState.MaskedMove;
        var blueUnlocked = 0; var redUnlocked = 0;
        var blueUnlockFlags = new bool[5]; var redUnlockFlags = new bool[5];
        if (isLocalTurnPhase)
        {
            for (var i = 0; i < 5; i++)
            {
                blueUnlockFlags[i] = IsHandCardUnlocked(addon->BlueDeck[i]);
                redUnlockFlags[i] = IsHandCardUnlocked(addon->RedDeck[i]);
                if (blueUnlockFlags[i]) blueUnlocked++;
                if (redUnlockFlags[i]) redUnlocked++;
            }
        }
        var unlockedHandOwner = (blueUnlocked > 0) != (redUnlocked > 0) ? (blueUnlocked > 0 ? 1 : 2) : 0;

        var blue = new Card[5]; var red = new Card[5]; var board = new Card[9];
        for (var i = 0; i < 5; i++)
        {
            // When FFXIV has natively unlocked one hand for NormalMove/MaskedMove, use DragDropFlag.Locked
            // directly for that side's usability so Red-side/fade-in frames never stall as unusable.
            blue[i] = ReadCard(addon->BlueDeck[i], true, unlockedHandOwner == 1 ? blueUnlockFlags[i] : null);
            red[i] = ReadCard(addon->RedDeck[i], true, unlockedHandOwner == 2 ? redUnlockFlags[i] : null);
        }
        for (var i = 0; i < 9; i++) board[i] = ReadCard(addon->Board[i], false, null);

        var atkBlueName = ReadAtkString(addon, 1);
        var atkRedName = ReadAtkString(addon, 4);
        var blueName = atkBlueName.Length > 0 ? atkBlueName : FirstTextNode(addon, BlueNameNodeIds);
        var redName = atkRedName.Length > 0 ? atkRedName : FirstTextNode(addon, RedNameNodeIds);
        var npcIds = catalog.FindNpc(redName);
        if (npcIds.Length == 0)
        {
            // NPC labels can use a separate nested text node rather than the PvP name fields.
            foreach (var label in DescendantText((AtkResNode*)root[6], 0))
                if (catalog.FindNpc(label) is { Length: > 0 } found) { redName = label.Trim(); npcIds = found; break; }
        }

        var count = board.Count(c => c.Present);
        var names = blueName + "|" + redName;
        if ((nint)addon != lastAddress || count < lastCount || names != lastNames)
        {
            session++;
            sessionOwner = 0;
            sessionFirstPlayer = 0;
            sessionHasClock = false;
            bannerBlockedSince = null;
            pvpClockWaitSince = null;
            pvpClockWaitPlaced = -1;
        }
        lastAddress = (nint)addon; lastCount = count; lastNames = names;

        if (unlockedHandOwner is 1 or 2) sessionOwner = unlockedHandOwner;

        var blueInHand = blue.Count(c => c.Present);
        var redInHand = red.Count(c => c.Present);
        if (blueInHand + redInHand + count == 10 && blueInHand != redInHand && sessionFirstPlayer == 0)
            sessionFirstPlayer = blueInHand < redInHand ? 1 : 2;

        var playerMatch = npcIds.Length == 0;
        var local = objects.LocalPlayer?.Name.ToString() ?? "";
        var owner = OwnerResolver.Resolve(ownerOverride, unlockedHandOwner, sessionOwner,
            local, blueName, redName, playerMatch, blue, red);

        var blueTimerSec = ReadTimerSeconds(addon->GetTextNodeById(128));
        var redTimerSec = ReadTimerSeconds(addon->GetTextNodeById(170));
        var blueTimer = blueTimerSec is > 0;
        var redTimer = redTimerSec is > 0;
        var current = OwnerResolver.ResolveCurrentTurn(
            blueTimer, redTimer, (byte)addon->TurnState, unlockedHandOwner, owner,
            count, blueInHand, redInHand, sessionFirstPlayer);
        ActiveTurnSecondsLeft = owner == 1 ? blueTimerSec : owner == 2 ? redTimerSec : null;
        if (blueTimer || redTimer) sessionHasClock = true;

        var hasBannerText = DescendantText(addon->RootNode, 0).Any(t =>
            !string.Equals(t.Trim(), blueName, StringComparison.Ordinal)
            && !string.Equals(t.Trim(), redName, StringComparison.Ordinal)
            && IsTurnBanner(t));
        var bannerBlocking = false;
        if (hasBannerText)
        {
            bannerBlockedSince ??= DateTime.UtcNow;
            // Never let a lingering or false-positive banner text deadlock a timed PvP turn forever.
            bannerBlocking = DateTime.UtcNow - bannerBlockedSince.Value < BannerMaxBlock;
        }
        else
        {
            bannerBlockedSince = null;
        }

        var waitingForTurnClock = false;
        var timedMatch = sessionHasClock || playerMatch;
        if (timedMatch && count > 0 && owner is 1 or 2 && current == owner && ActiveTurnSecondsLeft is not > 0)
        {
            if (pvpClockWaitPlaced != count)
            {
                pvpClockWaitPlaced = count;
                pvpClockWaitSince = DateTime.UtcNow;
            }
            var waitElapsed = pvpClockWaitSince is { } since ? DateTime.UtcNow - since : TimeSpan.Zero;
            waitingForTurnClock = OwnerResolver.ShouldWaitForTurnClock(
                timedMatch, count, owner, current, ActiveTurnSecondsLeft, waitElapsed);
        }
        else if (current != owner || ActiveTurnSecondsLeft is > 0)
        {
            pvpClockWaitSince = null;
            pvpClockWaitPlaced = -1;
        }

        LastDiagnostics = new ReadDiagnostics(local, blueName, redName, atkBlueName, atkRedName,
            blueUnlocked, redUnlocked, sessionOwner, sessionFirstPlayer, blueTimerSec, redTimerSec, bannerBlocking, (byte)addon->TurnState);

        var problem = "";
        if (owner == 0) problem = "无法确认我方颜色；可在设置中指定蓝方或红方";
        else if (blueInHand + redInHand + count != 10) problem = "等待发牌／翻牌动画稳定";
        else if (board.Any(c => c.Present && (!c.Known || c.Owner is not (1 or 2)))) problem = "棋盘数据尚未完整";
        else if ((owner == 2 ? red : blue).Any(c => c.Present && !c.Known)) problem = "我方存在未识别手牌";
        else if (bannerBlocking) problem = "等待回合提示动画结束";
        else if (waitingForTurnClock) problem = "等待对手翻牌动画与我方计时就绪";

        var opponentName = owner == 2 && blueName.Length > 0 ? blueName : redName;
        var snapshot = new Snapshot(session, owner, current, (byte)addon->TurnState, playerMatch, rules,
            blue, red, board, npcIds, opponentName, problem);
        Status = problem.Length > 0 ? problem : snapshot.CanSolve ? "我方回合" : "等待对手／动画";
        return snapshot;
    }

    private Card ReadCard(AddonTripleTriad.TripleTriadCard native, bool hand, bool? nativeUnlockedOverride)
    {
        if (!native.HasCard) return Card.Empty;
        var known = native.NumSideU != 0;
        var usable = !hand;
        if (hand && known)
        {
            if (nativeUnlockedOverride.HasValue)
            {
                usable = nativeUnlockedOverride.Value;
            }
            else
            {
                var a = ComponentChild(native.CardDropControl, 1, 3);
                var b = a != null && (int)a->Type >= 1000 ? ComponentChild(((AtkComponentNode*)a)->Component, 0, 2) : null;
                // Missing mask data must never be interpreted as an unlocked hand.
                usable = b != null && b->MultiplyRed >= 100;
            }
        }
        var card = ClientCardDecoder.Decode(native.NumSideU, native.NumSideD, native.NumSideR,
            native.NumSideL, (int)native.CardOwner, true, usable, (int)native.CardType, native.CardRarity);
        return card with { Id = known ? catalog.FindCard(card) : 0 };
    }

    private static bool IsHandCardUnlocked(AddonTripleTriad.TripleTriadCard native) =>
        native.HasCard && native.CardDropControl != null
        && (((AtkComponentDragDrop*)native.CardDropControl)->Flags & DragDropFlag.Locked) == 0;

    public PlayOutcome Play(Snapshot expected, Suggestion move, int ownerOverride)
    {
        var current = Read(ownerOverride);
        if (current == null || !MoveValidation.CanPlay(current, move) || current.Key != expected.Key)
            return PlayOutcome.RejectedBeforeSend;
        var addon = (AddonTripleTriad*)gui.GetAddonByName("TripleTriad").Address;
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return PlayOutcome.RejectedBeforeSend;

        var handSlotCard = current.MyOwner == 2 ? addon->RedDeck[move.HandSlot] : addon->BlueDeck[move.HandSlot];
        if (!IsHandCardUnlocked(handSlotCard))
            return PlayOutcome.RejectedBeforeSend;

        var values = stackalloc AtkValue[2];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 14 };
        values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = (uint)(move.BoardSlot | (move.HandSlot << 16)) };
        return addon->FireCallback(2, values, false) ? PlayOutcome.Submitted : PlayOutcome.SubmittedUnconfirmed;
    }

    private static string ReadAtkString(AddonTripleTriad* addon, int index)
    {
        if (addon == null || addon->AtkValues == null || index < 0 || index >= addon->AtkValuesCount) return "";
        var v = addon->AtkValues[index];
        if (v.Type is not (AtkValueType.String or AtkValueType.ConstString or AtkValueType.ManagedString) || v.String.Value == null)
            return "";
        return Marshal.PtrToStringUTF8((nint)v.String.Value)?.Trim() ?? "";
    }

    private static string FirstTextNode(AddonTripleTriad* addon, uint[] nodeIds)
    {
        foreach (var id in nodeIds)
        {
            var node = addon->GetTextNodeById(id);
            if (node == null || !VisibleInHierarchy((AtkResNode*)node)) continue;
            var text = Text((AtkResNode*)node).Trim();
            if (text.Length > 0) return text;
        }
        foreach (var id in nodeIds)
        {
            var text = Text((AtkResNode*)addon->GetTextNodeById(id)).Trim();
            if (text.Length > 0) return text;
        }
        return "";
    }

    private static AtkResNode* ComponentChild(AtkComponentBase* c, int index, int count) =>
        c != null && c->UldManager.NodeList != null && c->UldManager.NodeListCount == count ? c->UldManager.NodeList[index] : null;
    private static nint[] Children(AtkResNode* parent)
    {
        var list = new List<nint>();
        var child = parent == null ? null : parent->ChildNode;
        for (var i = 0; child != null && i < 128; i++, child = child->PrevSiblingNode) list.Add((nint)child);
        return list.ToArray();
    }
    private static string Text(AtkResNode* node) => node != null && node->Type == NodeType.Text
        ? Marshal.PtrToStringUTF8((nint)((AtkTextNode*)node)->NodeText.StringPtr.Value) ?? "" : "";
    private static int? ReadTimerSeconds(AtkTextNode* node)
    {
        if (node == null || !VisibleInHierarchy((AtkResNode*)node)) return null;
        return OwnerResolver.ParseTimerSeconds(Text((AtkResNode*)node));
    }
    private static bool VisibleInHierarchy(AtkResNode* node)
    {
        for (var depth = 0; node != null && depth < 32; depth++, node = node->ParentNode)
            if (!node->IsVisible()) return false;
        return node == null;
    }
    private static List<string> DescendantText(AtkResNode* node, int depth)
    {
        var result = new List<string>();
        if (node == null || depth > 20 || !node->IsVisible()) return result;
        var text = Text(node);
        if (text.Length > 0) result.Add(text);
        foreach (var child in Children(node)) result.AddRange(DescendantText((AtkResNode*)child, depth + 1));
        return result;
    }
    private static bool IsTurnBanner(string text) => text.Length < 96 && new[] { " TURN", "のターン", "回合", " AM ZUG", " TOUR DE ", "턴" }
        .Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
