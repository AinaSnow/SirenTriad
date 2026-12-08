using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using SirenTriad.Core;

namespace SirenTriad.Runtime;

public sealed record PlayerDeckSlot(int Index, string Name, ushort[] CardIds);

public sealed unsafe class DeckService(
    IGameGui gui,
    IClientState clientState,
    IObjectTable objects,
    GameCatalog catalog,
    IPluginLog log) : IDisposable
{
    private readonly DeckRecommendClient client = new();
    private CancellationTokenSource? cts;
    private Task<DeckRecommendReport>? pending;

    public bool IsBusy => pending != null && !pending.IsCompleted;
    public DeckRecommendReport? LastReport { get; private set; }
    public string Status { get; private set; } = "选择模式和规则后，点击「生成推荐牌组」";
    public int LastOwnedCount { get; private set; }

    public bool IsPlayerAvailable => clientState.IsLoggedIn && objects.LocalPlayer != null;

    public CatalogCard[] ReadOwnedCards()
    {
        if (!IsPlayerAvailable) { LastOwnedCount = 0; return []; }
        var uiState = UIState.Instance();
        if (uiState == null) { LastOwnedCount = 0; return []; }

        var list = new List<CatalogCard>(catalog.AllCards.Count);
        foreach (var card in catalog.AllCards)
        {
            if (card.Id is > 0 and <= ushort.MaxValue && uiState->IsTripleTriadCardUnlocked((ushort)card.Id))
                list.Add(card);
        }
        LastOwnedCount = list.Count;
        return list.ToArray();
    }

    public PlayerDeckSlot? ReadDeckSlot(int deckIndex)
    {
        if (deckIndex is < 0 or > 4 || !IsPlayerAvailable) return null;
        try
        {
            var uiModule = (UIModule*)gui.GetUIModule().Address;
            var gsModule = uiModule != null ? uiModule->GetGoldSaucerModule() : null;
            var deckPtr = gsModule != null ? gsModule->GetDeck(deckIndex) : null;
            if (deckPtr == null) return null;

            var cards = new ushort[5];
            for (var i = 0; i < 5; i++) cards[i] = deckPtr->Cards[i];

            var nameBytes = new List<byte>(48);
            for (var i = 0; i < 48; i++)
            {
                var b = deckPtr->Name[i];
                if (b == 0) break;
                nameBytes.Add(b);
            }
            var name = nameBytes.Count > 0 ? Encoding.UTF8.GetString(nameBytes.ToArray()).Trim() : "";
            return new PlayerDeckSlot(deckIndex, name, cards);
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "ReadDeckSlot failed for slot {Slot}", deckIndex);
            return null;
        }
    }

    public bool TryWriteDeckSlot(int deckIndex, ushort[] cardIds, string? deckName, bool inMatch, out string message)
    {
        if (inMatch)
        {
            message = "对局进行中，请在对局结束后再写入卡组。";
            return false;
        }
        if (!IsPlayerAvailable)
        {
            message = "未登录角色，无法写入卡组。";
            return false;
        }
        if (deckIndex is < 0 or > 4 || cardIds.Length != 5)
        {
            message = "无效的卡组槽位或卡牌数量。";
            return false;
        }
        var intIds = cardIds.Select(id => (int)id).ToArray();
        if (!DeckRecommender.IsLegalPlayerDeck(intIds, catalog.CardsById))
        {
            message = "卡组不满足官方星级限制（★5 ≤ 1，★4 及以上 ≤ 2，且 5 张不重复）。";
            return false;
        }

        try
        {
            var uiState = UIState.Instance();
            if (uiState == null)
            {
                message = "无法读取角色已解锁幻卡状态。";
                return false;
            }
            foreach (var id in cardIds)
            {
                if (!uiState->IsTripleTriadCardUnlocked(id))
                {
                    var cardName = catalog.CardsById.TryGetValue(id, out var c) ? c.Name : $"#{id}";
                    message = $"角色尚未拥有卡牌「{cardName}」，已取消写入。";
                    return false;
                }
            }

            var uiModule = (UIModule*)gui.GetUIModule().Address;
            var gsModule = uiModule != null ? uiModule->GetGoldSaucerModule() : null;
            if (gsModule == null)
            {
                message = "无法访问金碟游乐场卡组模块。";
                return false;
            }

            for (var i = 0; i < 5; i++)
                gsModule->SetDeckCard(deckIndex, i, cardIds[i]);

            if (!string.IsNullOrWhiteSpace(deckName))
                gsModule->SetDeckName(deckIndex, deckName.Trim());

            gsModule->SaveFile(false);

            var verified = ReadDeckSlot(deckIndex);
            if (verified == null || !verified.CardIds.SequenceEqual(cardIds))
            {
                message = $"已写入卡组 {deckIndex + 1}，但回读校验不一致，请在游戏内卡组界面确认。";
                return false;
            }

            message = $"已写入卡组 {deckIndex + 1} 并保存。";
            return true;
        }
        catch (Exception ex)
        {
            log.Error(ex, "TryWriteDeckSlot failed for slot {Slot}", deckIndex);
            message = "写入卡组失败：" + ex.Message;
            return false;
        }
    }

    public string[] ReadLiveTacticalRules(Snapshot? currentMatch)
    {
        if (currentMatch != null && currentMatch.Rules.Length > 0)
            return DeckRecommender.NormalizeTacticalRules(currentMatch.Rules.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        var req = (AtkUnitBase*)gui.GetAddonByName("TripleTriadRequest").Address;
        if (req != null && req->IsVisible && req->IsReady && req->RootNode != null)
        {
            var texts = new List<string>(16);
            var visited = 0;
            CollectVisibleTextNodes(req->RootNode, texts, 0, ref visited);
            var parsed = catalog.ExtractCanonicalRules(texts);
            if (parsed.Length > 0) return DeckRecommender.NormalizeTacticalRules(parsed);
        }

        return [];
    }

    public void StartRecommend(string serviceUrl, CatalogNpc? targetNpc, string[] rules, int topN = 3)
    {
        Cancel();
        var owned = ReadOwnedCards();
        if (owned.Length < 5)
        {
            Status = IsPlayerAvailable ? $"当前已拥有幻卡仅 {owned.Length} 张，不足 5 张无法组牌。" : "未登录角色，无法读取已拥有幻卡。";
            return;
        }

        var oppIds = targetNpc?.CardIds ?? [];
        var modeLabel = targetNpc != null ? $"NPC「{targetNpc.Name}」" : "对局室／玩家对战";
        var ruleLabel = rules.Length > 0 ? string.Join("、", rules) : "无特殊规则";
        Status = $"正在计算 {modeLabel}（{ruleLabel}，已拥有 {owned.Length} 张卡）推荐牌组…";

        cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        pending = client.RecommendAsync(serviceUrl, owned, catalog.AllCards, oppIds, rules, topN, cts.Token);
    }

    public void Poll()
    {
        if (pending is not { IsCompleted: true }) return;
        var finished = pending;
        pending = null;
        cts?.Dispose();
        cts = null;

        try
        {
            var report = finished.GetAwaiter().GetResult();
            LastReport = report;
            if (report.Decks.Length == 0)
                Status = "未能生成合法 5 张牌组（检查已拥有卡牌星级分布）。";
            else
                Status = string.IsNullOrEmpty(report.Note)
                    ? $"已生成 {report.Decks.Length} 套推荐牌组（{report.Source}）。"
                    : $"已生成 {report.Decks.Length} 套推荐牌组（{report.Note}）。";
        }
        catch (OperationCanceledException)
        {
            Status = "推荐牌组请求已取消。";
        }
        catch (Exception ex)
        {
            log.Error(ex, "Deck recommendation failed");
            Status = "生成推荐牌组失败：" + ex.Message;
        }
    }

    public void Cancel()
    {
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
        if (pending != null)
            _ = pending.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        pending = null;
    }

    private static void CollectVisibleTextNodes(AtkResNode* node, List<string> output, int depth, ref int visited)
    {
        if (node == null || depth > 6 || visited > 256) return;
        for (var cur = node; cur != null && visited <= 256; cur = cur->PrevSiblingNode)
        {
            visited++;
            if (!cur->IsVisible()) continue;
            if (cur->Type == NodeType.Text)
            {
                var ptr = ((AtkTextNode*)cur)->NodeText.StringPtr.Value;
                if (ptr != null)
                {
                    var text = Marshal.PtrToStringUTF8((nint)ptr)?.Trim();
                    if (!string.IsNullOrEmpty(text)) output.Add(text);
                }
            }
            else if ((int)cur->Type >= 1000)
            {
                var comp = ((AtkComponentNode*)cur)->Component;
                if (comp != null && comp->UldManager.RootNode != null)
                    CollectVisibleTextNodes(comp->UldManager.RootNode, output, depth + 1, ref visited);
            }
            if (cur->ChildNode != null)
                CollectVisibleTextNodes(cur->ChildNode, output, depth + 1, ref visited);
        }
    }

    public void Dispose()
    {
        Cancel();
        client.Dispose();
    }
}
