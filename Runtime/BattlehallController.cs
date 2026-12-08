using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Component.GUI;
using SirenTriad.Core;

namespace SirenTriad.Runtime;

public sealed unsafe class BattlehallController(
    IGameGui gui,
    IClientState clientState,
    GameCatalog catalog,
    MatchController matchController,
    Configuration config,
    IPluginLog log)
{
    private readonly BattlehallAutoPolicy policy = new();
    private string[] detectedMatchRules = [];

    public bool Enabled => policy.Enabled;
    public int MatchesCompleted => policy.MatchesCompleted;
    public string Status => policy.Status;
    public string DetectedMatchRulesText => detectedMatchRules.Length == 0 ? "" : string.Join("、", detectedMatchRules);

    public void SetEnabled(bool enabled)
    {
        policy.SetEnabled(enabled);
        detectedMatchRules = [];
        log.Information("[Battlehall] SetEnabled({Enabled}) deck={Deck} max={Max} autoDeckByRule={ByRule}",
            enabled, config.BattlehallDeckSlot + 1, config.BattlehallMaxMatches, config.BattlehallAutoDeckByRule);
        if (enabled && !matchController.NeedsAck)
            matchController.SetAutoPlay(true);
    }

    public void Tick()
    {
        if (!policy.Enabled) return;

        var lovmConfirm = GetReadyAddon("LovmConfirm");
        var ruleAnnounce = GetVisibleAddon("TripleTriadRuleAnnounce");
        var requestAddon = GetReadyAddon("TripleTriadRequest");
        var resultAddon = GetReadyAddon("TripleTriadResult");

        // Clear cached rolled rules only when a new match confirm pops or after a match finishes,
        // so rules captured on TripleTriadRequest survive the brief gap before TripleTriadSelDeck opens.
        if (lovmConfirm != null || resultAddon != null)
            detectedMatchRules = [];

        // Capture live match rules before TripleTriadSelDeck opens (works for Standard Room Matching & Fixed-Rule Tournaments).
        if (requestAddon != null)
        {
            var rules = ReadCanonicalRulesFromAddon(requestAddon);
            if (rules.Length > 0) detectedMatchRules = rules;
        }
        else if (ruleAnnounce != null)
        {
            var rules = ReadCanonicalRulesFromAddon(ruleAnnounce);
            if (rules.Length > 0) detectedMatchRules = rules;
        }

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
            RuleAnnounceVisible: ruleAnnounce != null,
            RequestVisible: requestAddon != null,
            SelDeckVisible: GetReadyAddon("TripleTriadSelDeck") != null,
            ResultVisible: resultAddon != null);

        var routing = new BattlehallDeckRouting(
            config.BattlehallAutoDeckByRule,
            config.BattlehallDeckSlot,
            config.BattlehallReverseDeckSlot,
            config.BattlehallComboDeckSlot,
            config.BattlehallAscensionDeckSlot,
            config.BattlehallOrderChaosDeckSlot);
        var (chosenSlot, ruleReason) = BattlehallDeckSelector.SelectSlot(routing, detectedMatchRules);

        var decision = policy.Evaluate(obs, chosenSlot, config.BattlehallMaxMatches, ruleReason);
        if (!policy.Enabled)
        {
            matchController.SetAutoPlay(false);
            log.Information("[Battlehall] Stopped: {Status}", policy.Status);
            return;
        }

        if (decision.Action == BattlehallActionKind.None) return;

        try
        {
            log.Information("[Battlehall] Execute {Action} deck={Deck} rules=[{Rules}] completed={Completed}",
                decision.Action, decision.DeckSlot + 1, DetectedMatchRulesText, policy.MatchesCompleted);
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

    private string[] ReadCanonicalRulesFromAddon(AtkUnitBase* addon)
    {
        if (addon == null || addon->RootNode == null) return [];
        var texts = new List<string>(16);
        var visited = 0;
        CollectVisibleTextNodes(addon->RootNode, texts, 0, ref visited);
        return catalog.ExtractCanonicalRules(texts);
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

    private AtkUnitBase* GetReadyAddon(string name)
    {
        var addon = (AtkUnitBase*)gui.GetAddonByName(name).Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private AtkUnitBase* GetVisibleAddon(string name)
    {
        var addon = (AtkUnitBase*)gui.GetAddonByName(name).Address;
        return addon != null && addon->IsVisible ? addon : null;
    }

    private bool IsVisible(string name) => GetVisibleAddon(name) != null;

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
