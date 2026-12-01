using System.Numerics;

namespace Relicable.Data;

// Nexus stage: once the Novus relic's Light reaches 2000, the Novus -> Nexus upgrade is performed at
// Jalzahn (Hyrstmill, North Shroud), reached from the Fallgourd Float aetheryte. Jalzahn is the Doman
// who runs every Zodiac Atma/Animus/Novus/Nexus enhancement; he stands at the Hyrstmill anvil beside
// Gerolt, so his navigation anchor is that same in-game-verified spot (NpcInteractor homes on his live
// object by data id regardless -- the anchor only needs to stream him in). The teleport target is
// resolved from Lumina (Fallgourd Float is North Shroud's only aetheryte), so no raw aetheryte id is
// hand-authored here.
public static class NexusData
{
    // Jalzahn, ENpcResident (verified against ENpcResident.csv: 1008948 "加尔赞").
    public const uint JalzahnNpcId = 1008948;
    public const uint JalzahnTerritory = 154; // North Shroud (Hyrstmill)

    // Jalzahn's LANDING approach point, captured from the player standing in front of him
    // (2026-10-23 10:32): (408.898, -5.337, -90.271). He himself stands at (405.11, -4.5, -89.16)
    // ~4y away; this is the spot the character is standing on when the interaction succeeds.
    public static readonly Vector3 JalzahnPosition = new(408.898f, -5.337f, -90.271f);

    // Stage 1 of the two-stage approach (2026-10-23 10:40): the ramp/stairs base east of Jalzahn.
    // Approach this first, then let NpcInteractor climb to the live NPC; going straight at his
    // platform landed the character on the lower ground.
    public static readonly Vector3 JalzahnWaypoint = new(416.424f, -5.890f, -81.423f);

    // Teleportable aetheryte for the trip to Jalzahn (Fallgourd Float). 0 if unresolved, in which case
    // the executor falls back to plain navigation from wherever the player is.
    public static uint FallgourdAetheryte => Locations.AetheryteForTerritory(JalzahnTerritory, JalzahnPosition);
}

