using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using SirenTriad.Core;

namespace SirenTriad.Runtime;

public sealed unsafe class BattlehallController(
    IGameGui gui,
    IClientState clientState,
    MatchController matchController,
    Configuration config,
    IPluginLog log)
{
    private readonly BattlehallAutoPolicy policy = new();

    public bool Enabled => policy.Enabled;
    public int MatchesCompleted => policy.MatchesCompleted;
    public string Status => policy.Status;

    public void SetEnabled(bool enabled)
    {
        policy.SetEnabled(enabled);
        if (enabled && !matchController.NeedsAck)
            matchController.SetAutoPlay(true);
    }

    public void Tick()
    {
        if (!policy.Enabled) return;

        var lovmConfirm = GetReadyAddon("LovmConfirm");
        var obs = new BattlehallObservation(
            NowUtc: DateTime.UtcNow,
            TerritoryId: clientState.TerritoryType,
            InTripleTriadMatch: matchController.Current != null || IsVisible("TripleTriad"),
            MatchNeedsAck: matchController.NeedsAck,
            MatchStoppedByError: matchController.StoppedByError,
            MatchStatus: matchController.Status,
            LovmStatusVisible: IsVisible("LovmStatus"),
            LovmConfirmVisible: lovmConfirm != null,
            LovmConfirmMode: ReadConfirmMode(lovmConfirm),
            LovmReadyVisible: IsVisible("LovmReady"),
            RuleSettingVisible: GetReadyAddon("TripleTriadRuleSetting") != null,
            RuleAnnounceVisible: IsVisible("TripleTriadRuleAnnounce"),
            RequestVisible: GetReadyAddon("TripleTriadRequest") != null,
            SelDeckVisible: GetReadyAddon("TripleTriadSelDeck") != null,
            ResultVisible: GetReadyAddon("TripleTriadResult") != null);

        var decision = policy.Evaluate(obs, config.BattlehallDeckSlot, config.BattlehallMaxMatches);
        if (!policy.Enabled)
        {
            matchController.SetAutoPlay(false);
            return;
        }

        if (decision.Action == BattlehallActionKind.None) return;

        try
        {
            Execute(decision);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Battlehall automation action failed: {Action}", decision.Action);
            policy.Fail("对局室自动操作失败，已暂停：" + ex.Message);
            matchController.SetAutoPlay(false);
        }
    }

    private void Execute(BattlehallDecision decision)
    {
        switch (decision.Action)
        {
            case BattlehallActionKind.AcceptMatchConfirm:
            {
                var addon = GetReadyAddon("LovmConfirm");
                if (addon != null && ReadConfirmMode(addon) == BattlehallAutoPolicy.TripleTriadConfirmMode)
                    addon->FireCallbackInt(0);
                break;
            }
            case BattlehallActionKind.ConfirmRuleSetting:
            {
                var addon = GetReadyAddon("TripleTriadRuleSetting");
                if (addon != null) addon->FireCallbackInt(1);
                break;
            }
            case BattlehallActionKind.AcceptMatchRequest:
            {
                var addon = GetReadyAddon("TripleTriadRequest");
                if (addon != null) addon->FireCallbackInt(0);
                break;
            }
            case BattlehallActionKind.SelectDeck:
            {
                var addon = GetReadyAddon("TripleTriadSelDeck");
                if (addon == null) break;
                var val = stackalloc AtkValue[1];
                val[0] = new AtkValue { Type = AtkValueType.Int, Int = decision.DeckSlot };
                if (!addon->FireCallback(1, val, true))
                    addon->FireCallbackInt(decision.DeckSlot);
                break;
            }
            case BattlehallActionKind.UnregisterMatchQueue:
            {
                var addon = GetReadyAddon("TripleTriadResult");
                if (addon == null) break;
                var vals = stackalloc AtkValue[2];
                vals[0] = new AtkValue { Type = AtkValueType.Int, Int = 10 };
                vals[1] = new AtkValue { Type = AtkValueType.Bool, Byte = 1 };
                addon->FireCallback(2, vals, false);
                break;
            }
            case BattlehallActionKind.CloseMatchResult:
            {
                var addon = GetReadyAddon("TripleTriadResult");
                if (addon != null) addon->FireCallbackInt(1);
                break;
            }
        }
    }

    private AtkUnitBase* GetReadyAddon(string name)
    {
        var addon = (AtkUnitBase*)gui.GetAddonByName(name).Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private bool IsVisible(string name)
    {
        var addon = (AtkUnitBase*)gui.GetAddonByName(name).Address;
        return addon != null && addon->IsVisible;
    }

    private static int ReadConfirmMode(AtkUnitBase* addon)
    {
        if (addon == null || addon->AtkValues == null || addon->AtkValuesCount == 0) return -1;
        var v = addon->AtkValues[0];
        return v.Type switch
        {
            AtkValueType.Int => v.Int,
            AtkValueType.UInt => (int)v.UInt,
            _ => -1,
        };
    }
}
