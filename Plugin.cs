using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using SirenTriad.Runtime;

namespace SirenTriad;

public sealed class Plugin : IDalamudPlugin
{
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly Configuration config;
    private readonly MatchController controller;
    private readonly BattlehallController battlehall;
    private readonly IpcProvider ipc;
    private readonly IPluginLog log;
    private bool visible = true;
    private DateTime nextTick;
    private string exportStatus = "";

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework,
        IGameGui gui, IClientState clientState, IDataManager data, IObjectTable objects, IPluginLog log)
    {
        this.pi = pi; this.commands = commands; this.framework = framework; this.log = log;
        config = pi.GetPluginConfig() as Configuration ?? new Configuration();
        config.ThinkSeconds = Math.Clamp(config.ThinkSeconds, 0.5f, 10);
        config.BattlehallDeckSlot = Math.Clamp(config.BattlehallDeckSlot, 0, 4);
        config.BattlehallMaxMatches = Math.Clamp(config.BattlehallMaxMatches, 0, 99);
        controller = new(new GameReader(gui, objects, new GameCatalog(data)), config);
        battlehall = new(gui, clientState, controller, config, log);
        ipc = new(pi, controller, config);
        commands.AddHandler("/siren", new CommandInfo(OnCommand) { HelpMessage = "幻卡助手：打开窗口；/siren battlehall 切换对局室自动循环；/siren stop 停止自动。" });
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
    }

    private void Draw()
    {
        if (!visible) return;
        ImGui.SetNextWindowSize(new Vector2(580, 560), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Siren Triad · 幻卡助手###SirenTriad", ref visible)) { ImGui.End(); return; }
        try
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
            ImGui.SameLine();
            ImGui.SetNextItemWidth(100);
            if (ImGui.InputInt("目标局数", ref config.BattlehallMaxMatches))
            {
                config.BattlehallMaxMatches = Math.Clamp(config.BattlehallMaxMatches, 0, 99);
                bhChanged = true;
            }
            ImGui.SameLine();
            ImGui.TextDisabled("(0=无限)");
            if (bhChanged) pi.SavePluginConfig(config);
            ImGui.TextWrapped("对局室自动：" + battlehall.Status);
            if (battlehall.Enabled && !config.PlayerEnabled)
                ImGui.TextColored(new Vector4(1, 0.78f, 0.25f, 1), "提示：请在下方「连接与设置」开启「玩家／未知对手对局」，否则玩家对局不会自动出牌。");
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
            if (ImGui.CollapsingHeader("连接与设置"))
            {
                var changed = ImGui.InputText("本地服务", ref config.ServiceUrl, 256);
                changed |= ImGui.Checkbox("旧版 Siren 左右字段兼容", ref config.LegacyWireSides);
                changed |= ImGui.SliderFloat("思考秒数", ref config.ThinkSeconds, 0.5f, 10, "%.1f");
                changed |= ImGui.Checkbox("NPC 对局", ref config.NpcEnabled);
                changed |= ImGui.Checkbox("玩家／未知对手对局", ref config.PlayerEnabled);
                changed |= ImGui.Combo("我方颜色", ref config.OwnerOverride, "自动识别\0蓝方\0红方\0");
                ImGui.TextWrapped("你的 Downloads/engine 版本需勾选左右字段兼容。颜色覆盖只在无法自动识别时使用。");
                if (changed) { controller.Reset(); pi.SavePluginConfig(config); }
            }
            if (ImGui.CollapsingHeader("诊断"))
            {
                if (ImGui.Button("导出当前局面与请求")) Export();
                ImGui.TextWrapped(exportStatus);
                ImGui.TextWrapped(controller.LastRequest);
                ImGui.TextWrapped(controller.LastResponse);
            }
        }
        finally { ImGui.End(); }
    }

    private static string Owner(int owner) => owner == 1 ? "蓝" : owner == 2 ? "红" : "未知";
    private void Export()
    {
        try
        {
            var folder = Path.Combine(pi.GetPluginConfigDirectory(), "diagnostics");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"match-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            var value = new { PluginVersion = typeof(Plugin).Assembly.GetName().Version?.ToString(),
                ClientSideLayout = "0x85=left,0x86=right", config.LegacyWireSides,
                Battlehall = new { battlehall.Enabled, battlehall.MatchesCompleted, battlehall.Status,
                    config.BattlehallDeckSlot, config.BattlehallMaxMatches },
                controller.Current, controller.Status, controller.LastRequest, controller.LastResponse };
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
        controller.Dispose();
    }
}
