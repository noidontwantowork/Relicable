using System.Numerics;

namespace Relicable.Data;

// Resolves the Zeta-stage NPC navigation data once.
//
// Remon: ENpcResident 1011791, Swiftperch (Western La Noscea, TerritoryType 138).
//
// The authored map coordinate (34.3, 31.7) converts to about (629, 20, 506) -- the TOP OF THE
// STONE WALL above him. With that as the approach anchor the character flew onto the wall and
// waited there while Remon stood on the grass below (reported live 2026-10-23). The exact world
// position below was read off the live NPC by NpcInteractor during a run (it is the point the
// interactor itself moves to once Remon streams in), so the trip now goes straight to him.
public static class ZetaData
{
    public const uint RemonNpcId = 1011791;
    public const uint RemonTerritory = 138;

    // Live NPC world position (vnav/interactor-verified), Y included.
    private static readonly Vector3 RemonExactWorld = new(641.7f, 9.4f, 511.2f);

    private static bool _resolved;
    private static uint _remonAetheryte;
    private static Vector3? _remonPos;

    // Teleportable aetheryte row id next to Remon (Swiftperch), or 0 if unresolved.
    public static uint RemonAetheryte { get { Ensure(); return _remonAetheryte; } }

    // Remon's world position for navigation, or null if unresolved.
    public static Vector3? RemonPosition { get { Ensure(); return _remonPos; } }

    private static void Ensure()
    {
        if (_resolved)
            return;
        _resolved = true;

        _remonPos = RemonExactWorld;
        _remonAetheryte = Locations.AetheryteForTerritory(RemonTerritory, _remonPos);

        if (_remonAetheryte == 0)
            Plugin.Log.Warning("Relicable: could not resolve the 雨燕塔殖民地 aetheryte for the Zeta Mahatma attach; the attach step will rely on navigation only.");
    }
}
