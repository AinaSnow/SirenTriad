using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SirenTriad.Core;

public sealed record CatalogCard(
    int Id,
    string Name,
    int U,
    int R,
    int D,
    int L,
    int Type,
    string TypeName,
    int Rarity)
{
    public string FormatSides() => $"{Fmt(U)}/{Fmt(R)}/{Fmt(D)}/{Fmt(L)}";
    private static string Fmt(int v) => v == 10 ? "A" : v.ToString();
}

public sealed record CatalogNpc(
    uint TriadRowId,
    string Name,
    int[] CardIds,
    string[] FixedRules,
    string Tag = "",
    bool IsOpenTournamentBot = false);

public sealed record RecommendedDeck(
    ushort[] CardIds,
    double Score,
    string[] Reasons,
    string Source);

public sealed record DeckRecommendReport(
    RecommendedDeck[] Decks,
    string Source,
    string Note);

public sealed record TournamentPreset(string Id, string ShortLabel, string Name, string[] Rules, string Note);

public static class DeckRecommender
{
    public static readonly string[] TacticalRules =
    [
        "同数", "加算", "逆转", "王牌杀手", "同类强化", "同类弱化", "秩序", "混乱",
    ];

    public static readonly TournamentPreset[] BiweeklyTournaments =
    [
        new("manderville", "曼德维尔(加算)", "曼德维尔锦标赛", ["加算"],
            "固定规则：全明牌 + 加算（奖励：雷光）。生成后一键写入默认卡组槽即可整周挂机。"),
        new("spinners", "命运神(通用)", "命运神大奖赛", [],
            "固定规则：三明牌 + 交换（无数值变动规则，推荐通用强卡；奖励：塞西尔）。"),
        new("durai", "奥兰(秩序+同数)", "奥兰纪念赛", ["秩序", "同数"],
            "固定规则：秩序 + 同数（自动按秩序出牌顺序排布；奖励：弗利奥尼尔）。"),
        new("rowena", "罗薇娜(双天选)", "罗薇娜杯（双天选）", [],
            "双天选在选完卡组进入棋盘后才揭晓规则，因此建议默认槽放通用强卡（奖励：提达）。"),
    ];

    public static bool IsLegalPlayerDeck(IReadOnlyList<int> cardIds, IReadOnlyDictionary<int, CatalogCard> catalog)
    {
        if (cardIds.Count != 5) return false;
        var seen = new HashSet<int>();
        var star4Plus = 0;
        var star5 = 0;
        foreach (var id in cardIds)
        {
            if (id <= 0 || !seen.Add(id) || !catalog.TryGetValue(id, out var card)) return false;
            if (card.Rarity >= 4) star4Plus++;
            if (card.Rarity >= 5) star5++;
        }
        return star4Plus <= 2 && star5 <= 1;
    }

    public static int[] BuildPvpOpponentPool(IReadOnlyList<CatalogCard> allCards, IReadOnlyList<string> rules)
    {
        var ruleSet = NormalizeTacticalRules(rules);
        var valid = allCards.Where(c => c.Id > 0 && c.U > 0 && c.R > 0 && c.D > 0 && c.L > 0).ToList();
        if (valid.Count < 5) return [];

        if (ruleSet.Contains("逆转"))
        {
            return valid
                .OrderByDescending(c => ScoreSingleCard(c, ruleSet, []))
                .ThenBy(c => c.U + c.R + c.D + c.L)
                .Take(16)
                .Select(c => c.Id)
                .ToArray();
        }

        // Approximate realistic PvP opponent star mix (<=1 ★5, <=2 ★4+5 per deck)
        // rather than feeding 16 all-5-star cards that players cannot legally field together.
        var star5 = valid.Where(c => c.Rarity >= 5).OrderByDescending(c => ScoreSingleCard(c, ruleSet, [])).Take(2);
        var star4 = valid.Where(c => c.Rarity == 4).OrderByDescending(c => ScoreSingleCard(c, ruleSet, [])).Take(4);
        var starLow = valid.Where(c => c.Rarity <= 3).OrderByDescending(c => ScoreSingleCard(c, ruleSet, [])).Take(10);
        return star5.Concat(star4).Concat(starLow).Select(c => c.Id).Distinct().ToArray();
    }

    public static RecommendedDeck[] RecommendLocal(
        IReadOnlyList<CatalogCard> ownedCards,
        IReadOnlyList<CatalogCard> opponentPool,
        IReadOnlyList<string> rules,
        int topN = 3)
    {
        var ruleSet = NormalizeTacticalRules(rules);
        var distinctOwned = ownedCards
            .Where(c => c.Id > 0 && c.U > 0 && c.R > 0 && c.D > 0 && c.L > 0)
            .GroupBy(c => c.Id)
            .Select(g => g.First())
            .ToList();
        if (distinctOwned.Count < 5) return [];

        var ranked = distinctOwned
            .Select(c => (Card: c, Score: ScoreSingleCard(c, ruleSet, opponentPool)))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Card.Id)
            .ToList();

        var b5 = SelectDiverseCandidates(ranked.Where(x => x.Card.Rarity >= 5).ToList(), ruleSet, topOverall: 2, perCorner: 1, maxTotal: 6);
        var b4 = SelectDiverseCandidates(ranked.Where(x => x.Card.Rarity == 4).ToList(), ruleSet, topOverall: 4, perCorner: 1, maxTotal: 8);
        var bLow = SelectDiverseCandidates(ranked.Where(x => x.Card.Rarity <= 3).ToList(), ruleSet, topOverall: 6, perCorner: 2,
            maxTotal: ruleSet.Contains("逆转") || ruleSet.Contains("混乱") ? 16 : 14);

        // For Ascension (同类强化), ensure top typed cards of the richest owned type are also included in bLow.
        if (ruleSet.Contains("同类强化"))
        {
            var topType = distinctOwned.Where(c => c.Type > 0)
                .GroupBy(c => c.Type)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault()?.Key ?? 0;
            if (topType > 0)
            {
                var typedLow = ranked.Where(x => x.Card.Rarity <= 3 && x.Card.Type == topType)
                    .Take(5).Select(x => x.Card);
                bLow = bLow.Concat(typedLow).GroupBy(c => c.Id).Select(g => g.First()).ToArray();
            }
        }

        (int N5, int N4, int NLow)[] distributions =
        [
            (1, 1, 3),
            (1, 0, 4),
            (0, 2, 3),
            (0, 1, 4),
            (0, 0, 5),
        ];

        var singleScores = ranked.ToDictionary(x => x.Card.Id, x => x.Score);
        var evaluated = new List<(double Score, CatalogCard[] Deck, string[] Reasons)>();
        var buf = new CatalogCard[5];

        foreach (var (n5, n4, nLow) in distributions)
        {
            if (b5.Length < n5 || b4.Length < n4 || bLow.Length < nLow) continue;
            foreach (var c5 in Combinations(b5, n5))
            foreach (var c4 in Combinations(b4, n4))
            foreach (var cLow in Combinations(bLow, nLow))
            {
                var k = 0;
                foreach (var c in c5) buf[k++] = c;
                foreach (var c in c4) buf[k++] = c;
                foreach (var c in cLow) buf[k++] = c;
                var (score, reasons) = ScoreDeck(buf, ruleSet, singleScores);
                evaluated.Add((score, OrderDeckForRules(buf, ruleSet, singleScores), reasons));
            }
        }

        if (evaluated.Count == 0) return [];

        var maxRaw = evaluated.Max(e => e.Score);
        var results = new List<RecommendedDeck>();
        foreach (var item in evaluated.OrderByDescending(e => e.Score))
        {
            var ids = item.Deck.Select(c => (ushort)c.Id).ToArray();
            // Avoid returning multiple permutations of the exact same 5 cards.
            var keySet = ids.ToHashSet();
            if (results.Any(r => r.CardIds.All(keySet.Contains))) continue;
            // Normalize into a readable 0..100 score scale.
            var displayScore = maxRaw > 0 ? Math.Clamp(item.Score / Math.Max(maxRaw, 80.0) * 85.0 + 10.0, 1.0, 99.9) : 50.0;
            results.Add(new RecommendedDeck(ids, Math.Round(displayScore, 1), item.Reasons, "本地规则启发推荐"));
            if (results.Count >= Math.Max(1, topN)) break;
        }
        return results.ToArray();
    }

    public static string[] NormalizeTacticalRules(IEnumerable<string> rules) =>
        rules.Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Where(r => TacticalRules.Contains(r, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static int[] EffectiveSides(CatalogCard c, IReadOnlyList<string> rules)
    {
        var reverse = rules.Contains("逆转");
        return reverse
            ? [11 - c.U, 11 - c.R, 11 - c.D, 11 - c.L]
            : [c.U, c.R, c.D, c.L];
    }

    private static double ScoreSingleCard(CatalogCard c, IReadOnlyList<string> rules, IReadOnlyList<CatalogCard> opponents)
    {
        var reverse = rules.Contains("逆转");
        var chaos = rules.Contains("混乱");
        var raw = new[] { c.U, c.R, c.D, c.L };
        var eff = EffectiveSides(c, rules);

        var aceEdges = eff.Count(v => v >= 10);
        var nineEdges = eff.Count(v => v == 9);
        var eightEdges = eff.Count(v => v == 8);
        var lowEdges = eff.Count(v => v <= 3);
        var adjacentHigh = false;
        var adjacentNinePlus = false;
        for (var i = 0; i < 4; i++)
        {
            var a = eff[i];
            var b = eff[(i + 1) % 4];
            if (a >= 8 && b >= 8)
            {
                adjacentHigh = true;
                if (a >= 9 || b >= 9) adjacentNinePlus = true;
            }
        }

        var starBonus = reverse ? 0.0 : c.Rarity * 2.5;
        // Differentiate A(10) > 9 > 8: in real matches 8 only ties 8, while 9/A actually capture 8/9 edges.
        var highEdgeScore = aceEdges * 11.5 + nineEdges * 9.5 + eightEdges * 5.8;
        var score = eff.Sum() * 2.2 + highEdgeScore - lowEdges * 3.0 + starBonus
            + (adjacentHigh ? 5.5 : 0.0) + (adjacentNinePlus ? 4.0 : 0.0);

        if (chaos)
        {
            var sorted = eff.Order().ToArray();
            score += sorted[1] * 2.5 + sorted[0] * 1.0;
            if (eff.Count(v => v >= 7) >= 3) score += 8.0;
            if (eff.Count(v => v <= 2) >= 2) score -= 8.0;
        }
        if (rules.Contains("同数"))
        {
            var repeats = 4 - raw.Distinct().Count();
            score += repeats * 8.0;
        }
        if (rules.Contains("加算"))
        {
            var hits = 0;
            for (var i = 0; i < 4; i++)
            for (var j = i + 1; j < 4; j++)
                if (raw[i] + raw[j] is >= 8 and <= 13) hits++;
            score += Math.Min(hits * 2.5, 14.0);
        }
        if (reverse)
        {
            var avg = raw.Average();
            var lowCount = raw.Count(v => v <= 3);
            score += lowCount * 4.5 + (avg <= 4.25 ? 14.0 : avg <= 5.0 ? 6.0 : avg >= 7.0 ? -12.0 : 0.0);
        }
        if (rules.Contains("王牌杀手"))
        {
            if (reverse)
            {
                score += raw.Count(v => v == 2) * 4.0 + Math.Min(raw.Count(v => v == 10), 2) * 3.0;
            }
            else
            {
                score += raw.Count(v => v == 9) * 4.0 + Math.Min(raw.Count(v => v == 1), 2) * 3.0;
            }
        }
        if (rules.Contains("同类强化") && c.Type > 0) score += 4.5;
        if (rules.Contains("同类弱化") && c.Type == 0) score += 4.5;

        if (opponents.Count > 0)
        {
            var fallenAce = rules.Contains("王牌杀手");
            var matchup = 0.0;
            foreach (var opp in opponents)
            {
                matchup += CompareEdge(c.U, opp.D, reverse, fallenAce);
                matchup += CompareEdge(c.R, opp.L, reverse, fallenAce);
                matchup += CompareEdge(c.D, opp.U, reverse, fallenAce);
                matchup += CompareEdge(c.L, opp.R, reverse, fallenAce);
            }
            score += matchup / opponents.Count;
        }

        return score;
    }

    private static double CompareEdge(int myVal, int oppVal, bool reverse, bool fallenAce)
    {
        int cmp;
        if (fallenAce && ((myVal == 1 && oppVal == 10) || (myVal == 10 && oppVal == 1)))
            cmp = reverse ? (myVal == 10 ? 1 : -1) : (myVal == 1 ? 1 : -1);
        else if (myVal == oppVal)
            cmp = 0;
        else
            cmp = (reverse ? myVal < oppVal : myVal > oppVal) ? 1 : -1;

        return cmp > 0 ? 2.2 : cmp == 0 ? 0.4 : -1.4;
    }

    private static (double Score, string[] Reasons) ScoreDeck(
        CatalogCard[] deck,
        IReadOnlyList<string> rules,
        IReadOnlyDictionary<int, double> singleScores)
    {
        var score = deck.Average(c => singleScores[c.Id]);
        var reasons = new List<string>();
        var effs = deck.Select(c => EffectiveSides(c, rules)).ToArray();

        var strongSides = 0;
        for (var side = 0; side < 4; side++)
            if (effs.Max(e => e[side]) >= 8) strongSides++;
        score += strongSides * 4.0;

        // Corner diversity & 9/A capture power: avoid stacking 3-4 cards on the exact same corner (e.g. D8/L8)
        // and avoid decks whose max edge is only 8 (unable to capture enemy 8-edges without combos).
        var cornerCounts = new int[4]; // 0=UR, 1=RD, 2=DL, 3=LU
        var primaryCornerCounts = new int[4];
        foreach (var e in effs)
        {
            var bestCorner = -1;
            var bestCornerSum = -1;
            for (var corner = 0; corner < 4; corner++)
            {
                var a = e[corner];
                var b = e[(corner + 1) % 4];
                if (a >= 8 && b >= 8) cornerCounts[corner]++;
                var pairSum = a + b;
                if (pairSum > bestCornerSum) { bestCornerSum = pairSum; bestCorner = corner; }
            }
            if (bestCorner >= 0 && bestCornerSum >= 15) primaryCornerCounts[bestCorner]++;
        }
        var distinctCorners = cornerCounts.Count(c => c > 0);
        score += distinctCorners * 5.0;
        var maxPrimaryStack = primaryCornerCounts.Max();
        if (maxPrimaryStack >= 3) score -= (maxPrimaryStack - 2) * 8.5;

        var ninePlusEdges = effs.Sum(e => e.Count(v => v >= 9));
        if (!rules.Contains("逆转"))
        {
            score += Math.Min(ninePlusEdges, 6) * 2.2;
            if (ninePlusEdges == 0) score -= 12.0;
        }

        if (distinctCorners >= 3) reasons.Add($"覆盖 {distinctCorners} 个角位方向");
        else if (strongSides == 4) reasons.Add("四向均有强边覆盖");
        if (!rules.Contains("逆转") && ninePlusEdges >= 3) reasons.Add($"含 {ninePlusEdges} 条 9/A 压制 8 边");

        // General / Double Roulette resilience when no fixed tactical rules are selected.
        if (rules.Count == 0)
        {
            var dupTyped = deck.Where(c => c.Type > 0).GroupBy(c => c.Type).Sum(g => Math.Max(0, g.Count() - 1));
            score -= dupTyped * 2.5;
            var onesCount = deck.Sum(c => new[] { c.U, c.R, c.D, c.L }.Count(v => v == 1));
            if (onesCount >= 4) score -= (onesCount - 3) * 1.5;
        }

        if (rules.Contains("逆转")) reasons.Add("低边值适配逆转");
        if (rules.Contains("王牌杀手"))
        {
            var targetEdge = rules.Contains("逆转") ? 2 : 9;
            if (deck.Sum(c => new[] { c.U, c.R, c.D, c.L }.Count(v => v == targetEdge)) >= 4)
                reasons.Add(rules.Contains("逆转") ? "多2边适配逆转王牌杀手" : "高9边防王牌杀手反杀");
        }
        if (rules.Contains("同数") && deck.Any(c => 4 - new[] { c.U, c.R, c.D, c.L }.Distinct().Count() >= 2))
            reasons.Add("重复边值易触发同数");
        if (rules.Contains("加算"))
            reasons.Add("包含高频加算边和");
        if (rules.Contains("混乱"))
        {
            var minStrong = Enumerable.Range(0, 4).Min(side => effs.Count(e => e[side] >= 7));
            var weakPenalty = Enumerable.Range(0, 4).Sum(side => Math.Max(0, effs.Count(e => e[side] <= 3) - 2) * 4.0);
            score += minStrong * 5.0 - weakPenalty;
            if (minStrong >= 2) reasons.Add("混乱四向强边分布均衡");
        }
        if (rules.Contains("同类强化"))
        {
            var bestCluster = deck.Where(c => c.Type > 0).GroupBy(c => c.Type).Select(g => g.Count()).DefaultIfEmpty(0).Max();
            if (bestCluster >= 3)
            {
                score += bestCluster * 5.5;
                reasons.Add($"同类强化协同（同类型 {bestCluster} 张）");
            }
        }
        if (rules.Contains("同类弱化"))
        {
            var dupTyped = deck.Where(c => c.Type > 0).GroupBy(c => c.Type).Sum(g => Math.Max(0, g.Count() - 1));
            score -= dupTyped * 6.0;
            if (dupTyped == 0) reasons.Add("规避同类弱化叠层");
        }
        if (rules.Contains("秩序")) reasons.Add("已按秩序出牌顺序排布");
        if (reasons.Count == 0) reasons.Add("满足星级上限的综合高强卡组");

        return (score, reasons.Take(4).ToArray());
    }

    private static CatalogCard[] OrderDeckForRules(
        CatalogCard[] deck,
        IReadOnlyList<string> rules,
        IReadOnlyDictionary<int, double> singleScores)
    {
        var byStrength = deck.OrderByDescending(c => singleScores[c.Id]).ThenBy(c => c.Id).ToArray();
        if (!rules.Contains("秩序")) return byStrength;
        // Under Order, place a solid mid-high opener first, keep highest-star finisher for mid/late swing.
        return [byStrength[1], byStrength[3], byStrength[0], byStrength[2], byStrength[4]];
    }

    private static CatalogCard[] SelectDiverseCandidates(
        List<(CatalogCard Card, double Score)> bucket,
        IReadOnlyList<string> ruleSet,
        int topOverall,
        int perCorner,
        int maxTotal)
    {
        if (bucket.Count <= maxTotal) return bucket.Select(x => x.Card).ToArray();
        var chosen = new List<CatalogCard>(maxTotal);
        var seen = new HashSet<int>();

        void AddCard(CatalogCard c)
        {
            if (chosen.Count < maxTotal && seen.Add(c.Id)) chosen.Add(c);
        }

        foreach (var item in bucket.Take(topOverall)) AddCard(item.Card);

        for (var corner = 0; corner < 4; corner++)
        {
            var cIdx = corner;
            var bestForCorner = bucket
                .Select(x => (x.Card, x.Score, Eff: EffectiveSides(x.Card, ruleSet)))
                .OrderByDescending(x => x.Eff[cIdx] >= 8 && x.Eff[(cIdx + 1) % 4] >= 8 ? 1 : 0)
                .ThenByDescending(x => x.Eff[cIdx] + x.Eff[(cIdx + 1) % 4])
                .ThenByDescending(x => x.Score)
                .Take(perCorner);
            foreach (var item in bestForCorner) AddCard(item.Card);
        }

        foreach (var item in bucket)
        {
            if (chosen.Count >= maxTotal) break;
            AddCard(item.Card);
        }
        return chosen.ToArray();
    }

    private static IEnumerable<CatalogCard[]> Combinations(CatalogCard[] items, int count)
    {
        if (count == 0) { yield return []; yield break; }
        if (count > items.Length) yield break;
        var idx = new int[count];
        for (var i = 0; i < count; i++) idx[i] = i;
        while (true)
        {
            var res = new CatalogCard[count];
            for (var i = 0; i < count; i++) res[i] = items[idx[i]];
            yield return res;

            var pos = count - 1;
            while (pos >= 0 && idx[pos] == items.Length - count + pos) pos--;
            if (pos < 0) yield break;
            idx[pos]++;
            for (var j = pos + 1; j < count; j++) idx[j] = idx[j - 1] + 1;
        }
    }
}

public sealed class DeckRecommendClient : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public async Task<DeckRecommendReport> RecommendAsync(
        string serviceBaseUrl,
        IReadOnlyList<CatalogCard> ownedCards,
        IReadOnlyList<CatalogCard> allCards,
        int[] opponentPoolIds,
        string[] rules,
        int topN,
        CancellationToken ct)
    {
        var catalogById = allCards.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var ownedSet = ownedCards.Select(c => c.Id).ToHashSet();
        var tacticalRules = DeckRecommender.NormalizeTacticalRules(rules);
        var effectiveOppIds = opponentPoolIds.Length >= 5
            ? opponentPoolIds
            : DeckRecommender.BuildPvpOpponentPool(allCards, tacticalRules);

        var oppCards = effectiveOppIds
            .Where(catalogById.ContainsKey)
            .Select(id => catalogById[id])
            .ToArray();

        string? backendError = null;
        if (!string.IsNullOrWhiteSpace(serviceBaseUrl) && effectiveOppIds.Length >= 5)
        {
            try
            {
                var url = serviceBaseUrl.TrimEnd('/') + "/api/recommend";
                var payload = new
                {
                    ownedIds = ownedCards.Select(c => c.Id).Distinct().ToArray(),
                    npcIds = effectiveOppIds,
                    rules = tacticalRules,
                    topN = Math.Clamp(topN, 1, 5),
                };

                using var response = await http.PostAsJsonAsync(url, payload, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var parsed = JsonSerializer.Deserialize<RecommendResponseDto>(body);
                    var rawList = new List<DeckResultDto>();
                    if (parsed?.Results is { Count: > 0 }) rawList.AddRange(parsed.Results);
                    else if (parsed?.Best != null) rawList.Add(parsed.Best);

                    var validDecks = new List<RecommendedDeck>();
                    foreach (var item in rawList)
                    {
                        if (item.Deck is not { Count: 5 }) continue;
                        var ids = item.Deck.Select(c => c.Id).ToArray();
                        if (!ids.All(ownedSet.Contains)) continue;
                        if (!DeckRecommender.IsLegalPlayerDeck(ids, catalogById)) continue;
                        validDecks.Add(new RecommendedDeck(
                            ids.Select(id => (ushort)id).ToArray(),
                            Math.Round(item.FinalScore, 1),
                            item.Reasons?.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray() ?? [],
                            "TTC Siren 模拟推荐"));
                        if (validDecks.Count >= Math.Clamp(topN, 1, 5)) break;
                    }

                    if (validDecks.Count > 0)
                    {
                        var limit = Math.Clamp(topN, 1, 5);
                        var localBalanced = DeckRecommender.RecommendLocal(ownedCards, oppCards, tacticalRules, 1);
                        if (localBalanced.Length > 0)
                        {
                            var localSet = localBalanced[0].CardIds.ToHashSet();
                            if (!validDecks.Any(d => d.CardIds.All(localSet.Contains)))
                            {
                                var taggedLocal = localBalanced[0] with { Source = "本地四角9/A均衡推荐" };
                                var topHasNinePlus = validDecks[0].CardIds.Any(id =>
                                    catalogById.TryGetValue(id, out var card) && (card.U >= 9 || card.R >= 9 || card.D >= 9 || card.L >= 9));
                                var promoteLocal = tacticalRules.Length == 0 || (!tacticalRules.Contains("逆转") && !topHasNinePlus);
                                if (promoteLocal)
                                {
                                    validDecks.Insert(0, taggedLocal);
                                    if (validDecks.Count > limit) validDecks.RemoveAt(validDecks.Count - 1);
                                }
                                else if (validDecks.Count >= limit)
                                {
                                    validDecks[^1] = taggedLocal;
                                }
                                else
                                {
                                    validDecks.Add(taggedLocal);
                                }
                            }
                        }
                        return new DeckRecommendReport(validDecks.ToArray(), "TTC Siren 模拟 + 本地四角均衡", "");
                    }
                    backendError = "服务端未返回合法卡组";
                }
                else
                {
                    backendError = $"HTTP {(int)response.StatusCode}";
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                backendError = ex.Message;
            }
        }

        var local = DeckRecommender.RecommendLocal(ownedCards, oppCards, tacticalRules, Math.Clamp(topN, 1, 5));
        var note = backendError == null
            ? "已使用本地规则启发推荐"
            : $"本地服务 /api/recommend 未返回（{backendError}），已回退本地规则启发推荐";
        return new DeckRecommendReport(local, "本地规则启发推荐", note);
    }

    public void Dispose() => http.Dispose();

    private sealed class RecommendResponseDto
    {
        [JsonPropertyName("best")] public DeckResultDto? Best { get; set; }
        [JsonPropertyName("results")] public List<DeckResultDto>? Results { get; set; }
    }

    private sealed class DeckResultDto
    {
        [JsonPropertyName("deck")] public List<CardDto>? Deck { get; set; }
        [JsonPropertyName("final_score")] public double FinalScore { get; set; }
        [JsonPropertyName("reasons")] public List<string>? Reasons { get; set; }
    }

    private sealed class CardDto
    {
        [JsonPropertyName("id")] public int Id { get; set; }
    }
}
