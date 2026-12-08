using Dalamud.Configuration;

namespace SirenTriad;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public string ServiceUrl = "http://127.0.0.1:5000";
    // ec613694 parses numL as right, numR as left, despite its API documentation.
    public bool LegacyWireSides = true;
    public float ThinkSeconds = 3;
    public bool NpcEnabled = true;
    public bool PlayerEnabled = true;
    public bool PvpMetaOpponentPool = true;
    public int OwnerOverride;
    public int BattlehallDeckSlot;
    public int BattlehallMaxMatches;
    public bool BattlehallAutoDeckByRule;
    public int BattlehallReverseDeckSlot = -1;
    public int BattlehallComboDeckSlot = -1;
    public int BattlehallAscensionDeckSlot = -1;
    public int BattlehallOrderChaosDeckSlot = -1;
}
