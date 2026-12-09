using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using SirenTriad.Core;

namespace SirenTriad.Runtime;

public sealed class GameCatalog
{
    private readonly Dictionary<(int, int, int, int, int, int), int[]> cards;
    private readonly Dictionary<string, string> rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int[]> npcs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, CatalogCard> cardsById = [];
    private static readonly string[] CanonicalRules = ["", "天选", "全明牌", "三明牌", "同数", "不胜不休", "加算", "随机", "秩序", "混乱", "逆转", "王牌杀手", "同类强化", "同类弱化", "交换", "选拔"];

    public IReadOnlyList<CatalogCard> AllCards { get; }
    public IReadOnlyDictionary<int, CatalogCard> CardsById => cardsById;
    public IReadOnlyList<CatalogNpc> AllNpcs { get; }

    public GameCatalog(IDataManager data)
    {
        var cardNames = data.GetExcelSheet<TripleTriadCard>();
        var cardTypes = data.GetExcelSheet<TripleTriadCardType>();
        var allCards = new List<CatalogCard>();

        foreach (var r in data.GetExcelSheet<TripleTriadCardResident>())
        {
            if (r.Top == 0) continue;
            var id = (int)r.RowId;
            var name = cardNames?.GetRowOrDefault(r.RowId)?.Name.ToString().Trim();
            if (string.IsNullOrEmpty(name)) name = $"#{id}";
            var typeId = (int)r.TripleTriadCardType.RowId;
            var typeName = typeId > 0 ? cardTypes?.GetRowOrDefault(r.TripleTriadCardType.RowId)?.Name.ToString().Trim() ?? "" : "";
            var entry = new CatalogCard(id, name, r.Top, r.Right, r.Bottom, r.Left, typeId, typeName, (int)r.TripleTriadCardRarity.RowId);
            allCards.Add(entry);
            cardsById[id] = entry;
        }
        AllCards = allCards.OrderBy(c => c.Id).ToArray();

        cards = AllCards
            .GroupBy(c => (c.U, c.R, c.D, c.L, c.Type, c.Rarity))
            .ToDictionary(g => g.Key, g => g.Select(c => c.Id).ToArray());

        foreach (var rule in data.GetExcelSheet<TripleTriadRule>())
            if (rule.RowId < CanonicalRules.Length) rules[rule.Name.ToString()] = CanonicalRules[rule.RowId];
        foreach (var rule in CanonicalRules) rules[rule] = rule;
        foreach (var empty in new[] { "无", "None", "なし", "-", "－", "(-)" }) rules[empty] = "";

        var triadRows = data.GetExcelSheet<TripleTriad>().Where(r => r.RowId != 0)
            .ToDictionary(r => r.RowId, r => (
                Fee: r.Fee,
                RewardCount: r.ItemPossibleReward.Count(rw => rw.RowId > 0),
                Cards: r.TripleTriadCardFixed.Concat(r.TripleTriadCardVariable)
                    .Select(c => (int)c.RowId).Where(id => id > 0).Distinct().Order().ToArray(),
                FixedRules: r.TripleTriadRule
                    .Where(rr => rr.RowId > 0 && rr.RowId < CanonicalRules.Length)
                    .Select(rr => CanonicalRules[rr.RowId])
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()));

        var enpcTerritories = new Dictionary<uint, HashSet<uint>>();
        if (data.GetExcelSheet<Level>() is { } levelSheet)
        {
            foreach (var lv in levelSheet)
            {
                if (lv.Type != 8 || lv.Object.RowId == 0 || lv.Territory.RowId == 0) continue;
                if (!enpcTerritories.TryGetValue(lv.Object.RowId, out var set))
                    enpcTerritories[lv.Object.RowId] = set = [];
                set.Add(lv.Territory.RowId);
            }
        }
        var territorySheet = data.GetExcelSheet<TerritoryType>();

        var residents = data.GetExcelSheet<ENpcResident>();
        var npcCatalog = new Dictionary<uint, CatalogNpc>();
        var regularNpcPools = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var fallbackNpcPools = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

        foreach (var npc in data.GetExcelSheet<ENpcBase>())
        foreach (var entry in npc.ENpcData)
        {
            if (!triadRows.TryGetValue(entry.RowId, out var info) || !residents.TryGetRow(npc.RowId, out var resident))
                continue;
            var name = resident.Singular.ToString().Trim();
            if (name.Length == 0) continue;

            var hasWorldLevel = enpcTerritories.TryGetValue(npc.RowId, out var tids) && tids.Count > 0;
            // Open Tournament seat-filler bot copies have Fee=0, no drop rewards, and no world Level placement.
            var isOpenTourneyBot = info.Fee == 0 && info.RewardCount == 0 && !hasWorldLevel;

            var targetPool = isOpenTourneyBot ? fallbackNpcPools : regularNpcPools;
            if (!targetPool.TryGetValue(name, out var pool))
                targetPool[name] = pool = [];
            foreach (var cid in info.Cards) pool.Add(cid);

            if (info.Cards.Length >= 5 && !npcCatalog.ContainsKey(entry.RowId))
            {
                var tag = BuildNpcTag(isOpenTourneyBot, hasWorldLevel ? tids : null, territorySheet);
                npcCatalog[entry.RowId] = new CatalogNpc(entry.RowId, name, info.Cards, info.FixedRules, tag, isOpenTourneyBot);
            }
        }

        // Prefer real overworld/Battlehall NPC pools over Open Tournament bot copies so in-game solving
        // does not mix extra bot-only cards into a real Battlehall/Gold Saucer NPC's deck.
        foreach (var (name, pool) in fallbackNpcPools)
            npcs[name] = pool.Order().ToArray();
        foreach (var (name, pool) in regularNpcPools)
            npcs[name] = pool.Order().ToArray();

        AllNpcs = npcCatalog.Values
            .OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(n => n.IsOpenTournamentBot ? 1 : 0)
            .ThenBy(n => n.TriadRowId)
            .ToArray();
    }

    private static string BuildNpcTag(bool isOpenTourneyBot, HashSet<uint>? territoryIds, Lumina.Excel.ExcelSheet<TerritoryType>? territorySheet)
    {
        if (isOpenTourneyBot) return "公开赛电脑";
        if (territoryIds == null || territoryIds.Count == 0) return "";
        if (territoryIds.Contains(BattlehallAutoPolicy.BattlehallTerritoryId)) return "对局室";
        if (territorySheet == null) return "";
        foreach (var tid in territoryIds)
        {
            var place = territorySheet.GetRowOrDefault(tid)?.PlaceName.ValueNullable?.Name.ToString().Trim();
            if (!string.IsNullOrEmpty(place)) return place;
        }
        return "";
    }

    public int FindCard(Card c) => cards.TryGetValue((c.U, c.R, c.D, c.L, c.Type, c.Rarity), out var ids) && ids.Length == 1 ? ids[0] : 0;
    public int[] FindNpc(string name) => npcs.GetValueOrDefault(name.Trim()) ?? [];
    public CatalogNpc? FindCatalogNpcByName(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length == 0 ? null : AllNpcs.FirstOrDefault(n => string.Equals(n.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public string NormalizeRules(IEnumerable<string> texts)
    {
        var result = new List<string>();
        foreach (var text in texts)
        foreach (var part in text.Split([',', '，', '/', '／', '、', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!rules.TryGetValue(part, out var rule)) throw new InvalidOperationException("无法识别规则：" + part);
            if (rule.Length > 0) result.Add(rule);
        }
        return string.Join(',', result.Distinct().Order());
    }

    public string[] ExtractCanonicalRules(IEnumerable<string> texts)
    {
        var result = new List<string>();
        foreach (var text in texts)
        foreach (var part in text.Split([',', '，', '/', '／', '、', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rules.TryGetValue(part, out var rule) && rule.Length > 0)
                result.Add(rule);
        }
        return result.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
}
