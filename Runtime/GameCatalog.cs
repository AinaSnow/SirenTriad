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
                Cards: r.TripleTriadCardFixed.Concat(r.TripleTriadCardVariable)
                    .Select(c => (int)c.RowId).Where(id => id > 0).Distinct().Order().ToArray(),
                FixedRules: r.TripleTriadRule
                    .Where(rr => rr.RowId > 0 && rr.RowId < CanonicalRules.Length)
                    .Select(rr => CanonicalRules[rr.RowId])
                    .Where(s => s.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()));

        var residents = data.GetExcelSheet<ENpcResident>();
        var npcCatalog = new Dictionary<uint, CatalogNpc>();
        foreach (var npc in data.GetExcelSheet<ENpcBase>())
        foreach (var entry in npc.ENpcData)
        {
            if (triadRows.TryGetValue(entry.RowId, out var info) && residents.TryGetRow(npc.RowId, out var resident))
            {
                var name = resident.Singular.ToString().Trim();
                if (name.Length == 0) continue;
                npcs[name] = npcs.TryGetValue(name, out var prior) ? prior.Union(info.Cards).Order().ToArray() : info.Cards;
                if (info.Cards.Length >= 5 && !npcCatalog.ContainsKey(entry.RowId))
                    npcCatalog[entry.RowId] = new CatalogNpc(entry.RowId, name, info.Cards, info.FixedRules);
            }
        }
        AllNpcs = npcCatalog.Values.OrderBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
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
