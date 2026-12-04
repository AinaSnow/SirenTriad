namespace SirenTriad.Core;

public static class ClientCardDecoder
{
    // Observed client layout (API 15): byte 0x85 is physical LEFT, 0x86 is RIGHT.
    // FFXIVClientStructs names these NumSideR / NumSideL respectively. Normalize here,
    // before catalog lookup, so all remaining plugin logic uses physical U/R/D/L.
    // This is separate from the legacy /ai_move wire-side compensation.
    public static Card Decode(int numSideU, int numSideD, int numSideR, int numSideL,
        int owner, bool present, bool usable, int type, int rarity)
    {
        if (!present) return Card.Empty;
        var known = numSideU != 0;
        return new(0, known ? numSideU : 0, known ? numSideL : 0,
            known ? numSideD : 0, known ? numSideR : 0, owner, true, usable, type, rarity);
    }
}
