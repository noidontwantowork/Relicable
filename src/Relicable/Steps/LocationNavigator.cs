using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Lumina.Excel.Sheets;
using Relicable.Data;
using Relicable.Steps.Combat;

namespace Relicable.Steps;

// The planner's "click a location" flow: set the map flag, teleport to the zone, then once you
// have arrived and the zone has settled, fly to the flag via vnavmesh's "/vnav flyflag". The fly
// is queued and driven from the plugin update (not the window draw), so it still happens if the
// planner window is closed while the teleport cast / loading screen is in progress.
public static class LocationNavigator
{
    private const long TimeoutMs = 60_000; // give up if the teleport never lands
    private const long SettleMs = 1_500;   // let the zone settle after the loading screen
    private const long MountWaitMs = 8_000; // bound the mount-before-fly wait (no-mount areas)
    private const long NavmeshIdleTimeoutMs = 5_000; // fail fast if vnavmesh is neither ready nor building

    // Set once by the plugin constructor so the flight gate can honour AllowFlight.
    public static Configuration? Config { get; set; }

    private static uint _pendingTerritory;
    private static Vector3? _pendingWorld;
    private static long _startTicks;
    private static long _arrivedTicks;
    private static long _mountWaitStart;
    private static long _navmeshNotReadySince;

    // True while a click-to-travel is still waiting for the teleport/flag flight. The debug Stop
    // button uses this to stay enabled while the character is moving.
    public static bool IsActive => _pendingTerritory != 0;

    // Cancel a pending click-to-travel and stop vnavmesh. Safe to call when nothing is pending.
    public static void Stop()
    {
        _pendingTerritory = 0;
        _pendingWorld = null;
        _startTicks = 0;
        _arrivedTicks = 0;
        _mountWaitStart = 0;
        _navmeshNotReadySince = 0;
        Plugin.Context.Navmesh.Stop();
    }

    // Set the flag, teleport to the zone, and queue a fly-to-flag for once you arrive.
    public static void Go(uint territory, float mapX, float mapY)
    {
        if (territory == 0)
            return;
        GameActions.OpenMapFlag(territory, mapX, mapY);
        GameActions.TeleportToZone(territory, MapCoords.MapToWorld(territory, mapX, mapY));
        _pendingTerritory = territory;
        _pendingWorld = null;
        _startTicks = Environment.TickCount64;
        _arrivedTicks = 0;
        _mountWaitStart = 0;
        _navmeshNotReadySince = 0;
    }

    // Same as Go, but from an exact 3D WORLD position: flags + opens the map, teleports to the
    // zone's aetheryte, then navigates straight to the 3D world point (preserving Y height so
    // multi-level cities like Limsa Lominsa never snap onto an upper deck or awning).
    public static void GoWorld(uint territory, Vector3 world)
    {
        if (territory == 0)
            return;
        var mapId = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.Map.RowId ?? 0u;
        MapFlag.SetAndOpen(territory, mapId, world);
        GameActions.TeleportToZone(territory, world);
        _pendingTerritory = territory;
        _pendingWorld = world;
        _startTicks = Environment.TickCount64;
        _arrivedTicks = 0;
        _mountWaitStart = 0;
        _navmeshNotReadySince = 0;
    }

    private static bool TerritoryAllowsMount(uint territory)
    {
        try
        {
            return Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.Mount ?? true;
        }
        catch
        {
            return true;
        }
    }

    // Ticked each frame from the plugin update. Navigates once after arrival and navmesh ready.
    public static void Tick()
    {
        if (_pendingTerritory == 0)
            return;

        if (Environment.TickCount64 - _startTicks > TimeoutMs)
        {
            var reason = Plugin.ClientState.TerritoryType != _pendingTerritory
                ? $"未能在 {TimeoutMs / 1000}s 内传送到目标区域 {_pendingTerritory}"
                : !Plugin.Context.Navmesh.IsReady()
                    ? $"已到达区域 {_pendingTerritory}，但 vnavmesh 长时间未就绪"
                    : $"区域 {_pendingTerritory} 导航超时";
            Diagnostics.DebugLog.Warn($"LocationNavigator: {reason}，已中止自动前往。");
            _pendingTerritory = 0;
            _pendingWorld = null;
            _navmeshNotReadySince = 0;
            return;
        }

        // Wait until we are actually in the target zone and out of the loading transition.
        if (Plugin.ClientState.TerritoryType != _pendingTerritory
            || Plugin.ObjectTable.LocalPlayer == null
            || Plugin.Condition[ConditionFlag.BetweenAreas]
            || Plugin.Condition[ConditionFlag.BetweenAreas51])
        {
            _arrivedTicks = 0;
            _navmeshNotReadySince = 0;
            return;
        }

        // Let the zone settle and wait for vnavmesh to finish loading the zone mesh.
        if (_arrivedTicks == 0)
            _arrivedTicks = Environment.TickCount64;
        if (Environment.TickCount64 - _arrivedTicks < SettleMs)
            return;

        if (!Plugin.Context.Navmesh.Available)
        {
            Diagnostics.DebugLog.Warn($"LocationNavigator: vnavmesh 未加载或不可用，无法自动导航到区域 {_pendingTerritory} 目标位置。");
            _pendingTerritory = 0;
            _pendingWorld = null;
            _navmeshNotReadySince = 0;
            return;
        }

        if (!Plugin.Context.Navmesh.IsReady())
        {
            var progress = Plugin.Context.Navmesh.BuildProgress();
            if (progress >= 0f)
            {
                // Mesh is actively building; keep waiting within TimeoutMs.
                _navmeshNotReadySince = 0;
                return;
            }
            if (_navmeshNotReadySince == 0)
                _navmeshNotReadySince = Environment.TickCount64;
            if (Environment.TickCount64 - _navmeshNotReadySince >= NavmeshIdleTimeoutMs)
            {
                Diagnostics.DebugLog.Warn($"LocationNavigator: vnavmesh 在区域 {_pendingTerritory} 未就绪且未在构建网格，已中止自动前往。");
                _pendingTerritory = 0;
                _pendingWorld = null;
                _navmeshNotReadySince = 0;
            }
            return;
        }
        _navmeshNotReadySince = 0;

        // Only wait to mount in zones where mounts are allowed (skip the 8s stall in cities such
        // as Limsa Lominsa Lower Decks).
        var canMountHere = TerritoryAllowsMount(_pendingTerritory);
        if (canMountHere
            && !Plugin.Condition[ConditionFlag.Mounted]
            && !Plugin.Condition[ConditionFlag.InFlight])
        {
            if (_mountWaitStart == 0)
                _mountWaitStart = Environment.TickCount64;
            if (Environment.TickCount64 - _mountWaitStart < MountWaitMs)
            {
                Combat.Mount.EnsureMountedForTravel(Config?.UseMount != false);
                return;
            }
            Diagnostics.DebugLog.Warn(
                $"Arrived in territory {_pendingTerritory} but could not mount within " +
                $"{MountWaitMs / 1000}s; moving on foot.");
        }
        _mountWaitStart = 0;

        var fly = canMountHere && Config?.AllowFlight != false && Flight.CanFlyHere();
        if (_pendingWorld is { } world && world.Y != 0f)
        {
            // Direct 3D navmesh path: preserves exact elevation (e.g. Limsa Market Board Y=18.0)
            // instead of /vnav moveflag's 2D raycast which snaps onto awnings/upper decks.
            Plugin.Context.Navmesh.MoveCloseTo(world, fly, 1.2f);
            Diagnostics.DebugLog.Info($"Arrived in territory {_pendingTerritory}; moving directly to {world:0.0} (fly={fly}).");
        }
        else
        {
            var cmd = fly ? "/vnav flyflag" : "/vnav moveflag";
            Plugin.Commands.ProcessCommand(cmd);
            Diagnostics.DebugLog.Info($"Arrived in territory {_pendingTerritory}; heading to the flag ({cmd}).");
        }
        _pendingTerritory = 0;
        _pendingWorld = null;
    }
}
