using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SirenTriad.Core;
using SirenTriad.Runtime;

namespace SirenTriad;

public sealed class Plugin : IDalamudPlugin
{
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly Configuration config;
    private readonly GameCatalog catalog;
    private readonly MatchController controller;
    private readonly BattlehallController battlehall;
    private readonly DeckService deckService;
    private readonly IpcProvider ipc;
    private readonly IPluginLog log;
    private bool visible = true;
    private DateTime nextTick;
    private string exportStatus = "";

    // Deck recommender UI state
    private int deckMode; // 0 = Battlehall/PvP, 1 = Specific NPC
    private string npcFilter = "";
    private uint selectedNpcRowId;
    private readonly HashSet<string> selectedRules = new(StringComparer.Ordinal);
    private int targetDeckSlot;
    private bool overwriteDeckName;
    private string customDeckName = "Siren推荐";
    private string deckWriteStatus = "";
    private string presetNote = "";

    private static readonly string OptionalDeckSlotItems = "跟随默认\0卡组 1\0卡组 2\0卡组 3\0卡组 4\0卡组 5\0";

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework,
        IGameGui gui, IClientState clientState, IDataManager data, IObjectTable objects, IPluginLog log)
    {
        this.pi = pi; this.commands = commands; this.framework = framework; this.log = log;
        config = pi.GetPluginConfig() as Configuration ?? new Configuration();
        config.ThinkSeconds = Math.Clamp(config.ThinkSeconds, 0.5f, 10);
        config.BattlehallDeckSlot = Math.Clamp(config.BattlehallDeckSlot, 0, 4);
        config.BattlehallMaxMatches = Math.Clamp(config.BattlehallMaxMatches, 0, 99);
        config.BattlehallReverseDeckSlot = Math.Clamp(config.BattlehallReverseDeckSlot, -1, 4);
        config.BattlehallComboDeckSlot = Math.Clamp(config.BattlehallComboDeckSlot, -1, 4);
        config.BattlehallAscensionDeckSlot = Math.Clamp(config.BattlehallAscensionDeckSlot, -1, 4);
        config.BattlehallOrderChaosDeckSlot = Math.Clamp(config.BattlehallOrderChaosDeckSlot, -1, 4);
        targetDeckSlot = config.BattlehallDeckSlot;

        catalog = new(data);
        controller = new(new GameReader(gui, objects, catalog), config, log);
        battlehall = new(gui, clientState, catalog, controller, config, log);
        deckService = new(gui, clientState, objects, catalog, log);
        ipc = new(pi, controller, config);

        commands.AddHandler("/siren", new CommandInfo(OnCommand)
        {
            HelpMessage = "幻卡助手：打开窗口；/siren battlehall 切换对局室自动循环；/siren stop 停止自动。",
        });
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.OpenConfigUi += Show;
        pi.UiBuilder.OpenMainUi += Show;
        framework.Update += Update;
    }

    private void Show() => visible = true;

    private void OnCommand(string command, string args)
    {
        var arg = args.Trim();
        if (arg.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            battlehall.SetEnabled(false);
            controller.SetAutoPlay(false);
        }
        else if (arg.Equals("battlehall", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("bh", StringComparison.OrdinalIgnoreCase))
        {
            battlehall.SetEnabled(!battlehall.Enabled);
        }
        else visible = !visible;
    }

    private void Update(IFramework _)
    {
        if (DateTime.UtcNow < nextTick) return;
        nextTick = DateTime.UtcNow.AddMilliseconds(100);
        controller.Tick();
        battlehall.Tick();
        deckService.Poll();
    }

    private void Draw()
    {
        if (!visible) return;
        ImGui.SetNextWindowSize(new Vector2(620, 620), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Siren Triad · 幻卡助手###SirenTriad", ref visible)) { ImGui.End(); return; }
        try
        {
            if (ImGui.BeginTabBar("SirenTriadTabs"))
            {
                if (ImGui.BeginTabItem("对局与自动"))
                {
                    DrawMatchTab();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("推荐牌组"))
                {
                    DrawDeckTab();
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("设置与诊断"))
                {
                    DrawSettingsTab();
                    ImGui.EndTabItem();
                }
                ImGui.EndTabBar();
            }
        }
        finally { ImGui.End(); }
    }

    private void DrawMatchTab()
    {
        ImGui.TextWrapped(controller.Status);
        var automatic = controller.AutoPlay;
        if (ImGui.Checkbox("自动出牌（本次加载）", ref automatic)) controller.SetAutoPlay(automatic);
        ImGui.SameLine();
        if (ImGui.Button("停止"))
        {
            battlehall.SetEnabled(false);
            controller.SetAutoPlay(false);
        }
        ImGui.BeginDisabled(controller.Move == null);
        if (ImGui.Button("打出推荐牌")) controller.Play();
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button("重新分析")) controller.Reset();
        ImGui.TextWrapped("请关闭其他幻卡插件的自动出牌，避免重复操作。");

        ImGui.Separator();
        var bhEnabled = battlehall.Enabled;
        if (ImGui.Checkbox("对局室房间内匹配自动循环（本次加载）", ref bhEnabled))
            battlehall.SetEnabled(bhEnabled);
        ImGui.SetNextItemWidth(110);
        var bhChanged = ImGui.Combo("默认卡组", ref config.BattlehallDeckSlot, "卡组 1\0卡组 2\0卡组 3\0卡组 4\0卡组 5\0");
        if (bhChanged) targetDeckSlot = config.BattlehallDeckSlot;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(100);
        if (ImGui.InputInt("目标局数", ref config.BattlehallMaxMatches))
        {
            config.BattlehallMaxMatches = Math.Clamp(config.BattlehallMaxMatches, 0, 99);
            bhChanged = true;
        }
        ImGui.SameLine();
        ImGui.TextDisabled("(0=无限)");
        bhChanged |= ImGui.Checkbox("按本局规则自动切换卡组槽（通常对战／固定规则大赛）", ref config.BattlehallAutoDeckByRule);
        if (config.BattlehallAutoDeckByRule)
        {
            bhChanged |= DrawOptionalDeckCombo("逆转槽", ref config.BattlehallReverseDeckSlot);
            ImGui.SameLine();
            bhChanged |= DrawOptionalDeckCombo("同数/加算槽", ref config.BattlehallComboDeckSlot);
            bhChanged |= DrawOptionalDeckCombo("同类强化槽", ref config.BattlehallAscensionDeckSlot);
            ImGui.SameLine();
            bhChanged |= DrawOptionalDeckCombo("秩序/混乱槽", ref config.BattlehallOrderChaosDeckSlot);
            ImGui.TextWrapped("注：通常对战和固定规则大赛可在选卡前读到规则自动换槽；罗薇娜杯双天选需进棋盘才揭晓，会使用默认卡组。");
        }
        if (bhChanged) pi.SavePluginConfig(config);
        ImGui.TextWrapped("对局室自动：" + battlehall.Status);
        if (battlehall.DetectedMatchRulesText.Length > 0)
            ImGui.TextWrapped("本局已识别规则：" + battlehall.DetectedMatchRulesText);
        if (battlehall.Enabled && !config.PlayerEnabled)
            ImGui.TextColored(new Vector4(1, 0.78f, 0.25f, 1), "提示：请在「设置与诊断」中开启「玩家／未知对手对局」，否则玩家对局不会自动出牌。");
        ImGui.TextWrapped("在幻卡对局室内点一次「参加登录」开始排队；排到后将自动接战、确认规则、选卡组、出牌并继续排队，达到目标局数后自动取消参加登录并停止。");

        if (controller.Current is { } s)
        {
            ImGui.Separator();
            ImGui.Text($"{(s.IsPlayerMatch ? "玩家／未知对手" : "NPC")}  |  我方：{Owner(s.MyOwner)}  |  回合：{Owner(s.CurrentPlayer)}");
            ImGui.TextWrapped($"对手：{s.Opponent}  |  规则：{(s.Rules.Length == 0 ? "无" : s.Rules)}");
            ImGui.Text($"NPC 牌库：{s.NpcIds.Length} 张  |  已落子：{s.Placed}/9");
            for (var row = 0; row < 3; row++)
            {
                for (var col = 0; col < 3; col++)
                {
                    var index = row * 3 + col; var c = s.Board[index];
                    if (col > 0) ImGui.SameLine();
                    var label = c.Present ? $"{Owner(c.Owner)}\n{c.U}/{c.R}/{c.D}/{c.L}" : $"{row + 1},{col + 1}\n空格";
                    if (controller.Move?.BoardSlot == index) label = "推荐\n" + label;
                    ImGui.Button(label + "###cell" + index, new Vector2(145, 64));
                }
            }
            ImGui.TextWrapped("手牌（上／右／下／左）：" + string.Join("  ", s.MyHand.Select((c, i) =>
                !c.Present ? $"{i + 1}:空" : $"{i + 1}:{c.U}/{c.R}/{c.D}/{c.L}{(c.Usable ? "" : "[锁]")}")));
        }
    }

    private void DrawDeckTab()
    {
        ImGui.Text("推荐模式：");
        ImGui.SameLine();
        if (ImGui.RadioButton("对局室 / 玩家对战", deckMode == 0)) deckMode = 0;
        ImGui.SameLine();
        if (ImGui.RadioButton("指定 NPC 对战", deckMode == 1)) deckMode = 1;

        CatalogNpc? selectedNpc = null;
        if (deckMode == 1)
        {
            ImGui.SetNextItemWidth(180);
            ImGui.InputText("筛选 NPC", ref npcFilter, 64);
            ImGui.SameLine();
            if (ImGui.Button("填入当前对局 NPC") && controller.Current is { IsPlayerMatch: false } match)
            {
                if (catalog.FindCatalogNpcByName(match.Opponent) is { } matchedNpc)
                    SelectNpc(matchedNpc);
            }

            var filteredNpcs = string.IsNullOrWhiteSpace(npcFilter)
                ? catalog.AllNpcs
                : catalog.AllNpcs.Where(n => n.Name.Contains(npcFilter.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();

            selectedNpc = filteredNpcs.FirstOrDefault(n => n.TriadRowId == selectedNpcRowId) ?? filteredNpcs.FirstOrDefault();
            if (selectedNpc != null && selectedNpc.TriadRowId != selectedNpcRowId)
                selectedNpcRowId = selectedNpc.TriadRowId;

            var preview = selectedNpc == null
                ? "无匹配 NPC"
                : FormatNpcOption(selectedNpc);
            ImGui.SetNextItemWidth(420);
            if (ImGui.BeginCombo("目标 NPC", preview))
            {
                foreach (var npc in filteredNpcs)
                {
                    var isSel = selectedNpc?.TriadRowId == npc.TriadRowId;
                    var itemLabel = $"{FormatNpcOption(npc)}###npc_{npc.TriadRowId}";
                    if (ImGui.Selectable(itemLabel, isSel))
                        SelectNpc(npc);
                    if (isSel) ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
        }

        if (deckMode == 0)
        {
            ImGui.Text("双周幻卡大赛快捷预设：");
            for (var i = 0; i < DeckRecommender.BiweeklyTournaments.Length; i++)
            {
                var preset = DeckRecommender.BiweeklyTournaments[i];
                if (i > 0) ImGui.SameLine();
                if (ImGui.Button(preset.ShortLabel + "###preset_" + preset.Id))
                {
                    selectedRules.Clear();
                    foreach (var r in preset.Rules) selectedRules.Add(r);
                    presetNote = $"{preset.Name}：{preset.Note}";
                    deckWriteStatus = "";
                }
            }
            if (presetNote.Length > 0)
                ImGui.TextWrapped(presetNote);
        }

        ImGui.Separator();
        ImGui.Text("战术规则（可多选，不选则按无规则）：");
        for (var i = 0; i < DeckRecommender.TacticalRules.Length; i++)
        {
            if (i % 4 != 0) ImGui.SameLine();
            var rule = DeckRecommender.TacticalRules[i];
            var active = selectedRules.Contains(rule);
            if (ImGui.Checkbox(rule + "###rule_" + i, ref active))
            {
                if (active) selectedRules.Add(rule);
                else selectedRules.Remove(rule);
            }
        }

        if (ImGui.Button("读取当前对局/规则界面"))
        {
            var live = deckService.ReadLiveTacticalRules(controller.Current);
            selectedRules.Clear();
            foreach (var r in live) selectedRules.Add(r);
            deckWriteStatus = live.Length > 0
                ? "已读取当前规则：" + string.Join("、", live)
                : "未检测到当前对局或对战确认窗口中的战术规则（已清空为无规则）。";
        }
        ImGui.SameLine();
        if (ImGui.Button("清空规则"))
        {
            selectedRules.Clear();
            deckWriteStatus = "";
        }

        ImGui.Separator();
        ImGui.SetNextItemWidth(110);
        ImGui.Combo("写入目标槽位", ref targetDeckSlot, "卡组 1\0卡组 2\0卡组 3\0卡组 4\0卡组 5\0");
        ImGui.SameLine();
        ImGui.Checkbox("同时改名", ref overwriteDeckName);
        if (overwriteDeckName)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(130);
            ImGui.InputText("###deckNameInput", ref customDeckName, 40);
        }

        if (deckService.ReadDeckSlot(targetDeckSlot) is { } currentSlot)
        {
            var slotSummary = string.Join("、", currentSlot.CardIds.Select(id =>
                id == 0 ? "空" : catalog.CardsById.TryGetValue(id, out var c) ? $"{c.Name}(★{c.Rarity})" : $"#{id}"));
            var title = string.IsNullOrEmpty(currentSlot.Name) ? $"卡组 {targetDeckSlot + 1}" : $"卡组 {targetDeckSlot + 1}「{currentSlot.Name}」";
            ImGui.TextWrapped($"当前 {title}：{slotSummary}");
        }

        ImGui.BeginDisabled(deckService.IsBusy || (deckMode == 1 && selectedNpc == null));
        if (ImGui.Button("生成推荐牌组"))
        {
            deckWriteStatus = "";
            deckService.StartRecommend(
                config.ServiceUrl,
                deckMode == 1 ? selectedNpc : null,
                selectedRules.ToArray(),
                topN: 3);
        }
        ImGui.EndDisabled();
        if (deckService.IsBusy)
        {
            ImGui.SameLine();
            if (ImGui.Button("取消")) deckService.Cancel();
        }
        ImGui.TextWrapped(deckService.Status);
        if (deckWriteStatus.Length > 0)
            ImGui.TextWrapped(deckWriteStatus);

        if (deckService.LastReport is { Decks.Length: > 0 } report)
        {
            ImGui.Separator();
            var inMatch = controller.Current != null;
            for (var i = 0; i < report.Decks.Length; i++)
            {
                var deck = report.Decks[i];
                ImGui.PushID(i);
                ImGui.Text($"推荐 #{i + 1}  |  评分 {deck.Score:F1}  |  {deck.Source}");
                ImGui.SameLine();
                ImGui.BeginDisabled(inMatch);
                if (ImGui.Button($"写入卡组 {targetDeckSlot + 1}"))
                {
                    deckService.TryWriteDeckSlot(
                        targetDeckSlot,
                        deck.CardIds,
                        overwriteDeckName ? customDeckName : null,
                        inMatch,
                        out deckWriteStatus);
                }
                ImGui.EndDisabled();

                for (var cIdx = 0; cIdx < deck.CardIds.Length; cIdx++)
                {
                    var cid = deck.CardIds[cIdx];
                    if (catalog.CardsById.TryGetValue(cid, out var card))
                    {
                        var typeSuffix = card.TypeName.Length > 0 ? $"  [{card.TypeName}]" : "";
                        ImGui.BulletText($"{card.Name}  (★{card.Rarity})  {card.FormatSides()}{typeSuffix}");
                    }
                    else
                    {
                        ImGui.BulletText($"卡牌 #{cid}");
                    }
                }
                if (deck.Reasons.Length > 0)
                    ImGui.TextWrapped("理由：" + string.Join("；", deck.Reasons));
                if (i + 1 < report.Decks.Length) ImGui.Separator();
                ImGui.PopID();
            }
        }
    }

    private void DrawSettingsTab()
    {
        var changed = ImGui.InputText("本地服务", ref config.ServiceUrl, 256);
        changed |= ImGui.Checkbox("旧版 Siren 左右字段兼容", ref config.LegacyWireSides);
        changed |= ImGui.SliderFloat("思考秒数", ref config.ThinkSeconds, 0.5f, 10, "%.1f");
        changed |= ImGui.Checkbox("NPC 对局", ref config.NpcEnabled);
        changed |= ImGui.Checkbox("玩家／未知对手对局", ref config.PlayerEnabled);
        changed |= ImGui.Checkbox("玩家暗牌局启用真人顶配对手卡池建模", ref config.PvpMetaOpponentPool);
        changed |= ImGui.Combo("我方颜色", ref config.OwnerOverride, "自动识别\0蓝方\0红方\0");
        ImGui.TextWrapped("你的 Downloads/engine 版本需勾选左右字段兼容。玩家对战会自动按剩余倒计时限制思考秒数（至少预留 4 秒落子余量）；我方颜色默认自动识别（原生手牌锁状态 + 跨服名称 + 手牌可见度）。");
        if (changed) { controller.Reset(); pi.SavePluginConfig(config); }

        ImGui.Separator();
        if (ImGui.Button("导出当前局面与请求")) Export();
        if (exportStatus.Length > 0) ImGui.TextWrapped(exportStatus);
        if (controller.LastDiagnostics is { } d)
        {
            var bt = d.BlueTimerSeconds is { } bs ? $"{bs}s" : "-";
            var rt = d.RedTimerSeconds is { } rs ? $"{rs}s" : "-";
            ImGui.TextWrapped(
                $"读取诊断：本机=\"{d.LocalName}\" | 蓝=\"{d.BlueName}\" (Atk=\"{d.AtkBlueName}\") | 红=\"{d.RedName}\" (Atk=\"{d.AtkRedName}\") | " +
                $"解锁=蓝{d.BlueUnlockedCount}/红{d.RedUnlockedCount} 锁定方={Owner(d.LatchedSessionOwner)} 先手={Owner(d.FirstPlayer)} | 计时=蓝{bt}/红{rt} | 横幅阻塞={(d.TurnBannerBlocking ? 1 : 0)} | TurnState={d.TurnState}");
        }
        if (controller.LastRequest.Length > 0)
        {
            ImGui.Separator();
            ImGui.TextWrapped(controller.LastRequest);
        }
        if (controller.LastResponse.Length > 0)
        {
            ImGui.Separator();
            ImGui.TextWrapped(controller.LastResponse);
        }
    }

    private void SelectNpc(CatalogNpc npc)
    {
        selectedNpcRowId = npc.TriadRowId;
        selectedRules.Clear();
        foreach (var r in DeckRecommender.NormalizeTacticalRules(npc.FixedRules))
            selectedRules.Add(r);
    }

    private static bool DrawOptionalDeckCombo(string label, ref int storedSlot)
    {
        var uiIndex = Math.Clamp(storedSlot, -1, 4) + 1;
        ImGui.SetNextItemWidth(105);
        if (!ImGui.Combo(label, ref uiIndex, OptionalDeckSlotItems)) return false;
        storedSlot = uiIndex - 1;
        return true;
    }

    private static string FormatNpcOption(CatalogNpc npc)
    {
        var tag = npc.Tag.Length > 0 ? $" [{npc.Tag}]" : "";
        var rulesSuffix = npc.FixedRules.Length > 0 ? " | " + string.Join("、", npc.FixedRules) : "";
        return $"{npc.Name}{tag}（{npc.CardIds.Length}张{rulesSuffix}）";
    }

    private static string Owner(int owner) => owner == 1 ? "蓝" : owner == 2 ? "红" : "未知";

    private void Export()
    {
        try
        {
            var folder = Path.Combine(pi.GetPluginConfigDirectory(), "diagnostics");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"match-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            var value = new
            {
                PluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString(),
                ClientSideLayout = "0x85=left,0x86=right",
                config.LegacyWireSides,
                Battlehall = new
                {
                    battlehall.Enabled,
                    battlehall.MatchesCompleted,
                    battlehall.Status,
                    config.BattlehallDeckSlot,
                    config.BattlehallMaxMatches,
                },
                ReadDiagnostics = controller.LastDiagnostics,
                controller.Current,
                controller.Status,
                controller.LastRequest,
                controller.LastResponse,
            };
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(value, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            exportStatus = path;
        }
        catch (Exception e) { exportStatus = e.Message; log.Error(e, "Export failed"); }
    }

    public void Dispose()
    {
        framework.Update -= Update;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenConfigUi -= Show;
        pi.UiBuilder.OpenMainUi -= Show;
        commands.RemoveHandler("/siren");
        ipc.Dispose();
        deckService.Dispose();
        controller.Dispose();
    }
}
