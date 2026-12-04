using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using SirenTriad.Core;

namespace SirenTriad.Runtime;

public sealed class GameCatalog
{
    private readonly Dictionary<(int, int, int, int, int, int), int[]> cards;
    private readonly Dictionary<string, string> rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int[]> npcs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] CanonicalRules = ["", "天选", "全明牌", "三明牌", "同数", "不胜不休", "加算", "随机", "秩序", "混乱", "逆转", "王牌杀手", "同类强化", "同类弱化", "交换", "选拔"];

    public GameCatalog(IDataManager data)
    {
        cards = data.GetExcelSheet<TripleTriadCardResident>().Where(r => r.Top > 0)
            .GroupBy(r => ((int)r.Top, (int)r.Right, (int)r.Bottom, (int)r.Left,
                (int)r.TripleTriadCardType.RowId, (int)r.TripleTriadCardRarity.RowId))
            .ToDictionary(g => g.Key, g => g.Select(r => (int)r.RowId).ToArray());
        foreach (var rule in data.GetExcelSheet<TripleTriadRule>())
            if (rule.RowId < CanonicalRules.Length) rules[rule.Name.ToString()] = CanonicalRules[rule.RowId];
        foreach (var rule in CanonicalRules) rules[rule] = rule;
        foreach (var empty in new[] { "无", "None", "なし", "-", "－", "(-)" }) rules[empty] = "";
        var decks = data.GetExcelSheet<TripleTriad>().Where(r => r.RowId != 0)
            .ToDictionary(r => r.RowId, r => r.TripleTriadCardFixed.Concat(r.TripleTriadCardVariable)
                .Select(c => (int)c.RowId).Where(id => id > 0).Distinct().Order().ToArray());
        var residents = data.GetExcelSheet<ENpcResident>();
        foreach (var npc in data.GetExcelSheet<ENpcBase>())
        foreach (var entry in npc.ENpcData)
            if (decks.TryGetValue(entry.RowId, out var deck) && residents.TryGetRow(npc.RowId, out var resident))
            {
                var name = resident.Singular.ToString().Trim();
                if (name.Length > 0) npcs[name] = npcs.TryGetValue(name, out var prior) ? prior.Union(deck).Order().ToArray() : deck;
            }
    }

    public int FindCard(Card c) => cards.TryGetValue((c.U, c.R, c.D, c.L, c.Type, c.Rarity), out var ids) && ids.Length == 1 ? ids[0] : 0;
    public int[] FindNpc(string name) => npcs.GetValueOrDefault(name.Trim()) ?? [];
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
}
