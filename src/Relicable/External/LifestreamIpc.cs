using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Relicable.External.Ipc;

namespace Relicable.External;

// Hardened wrapper over Lifestream. The world teleport and aethernet calls are both routed
// through Lifestream so Relicable never calls Telepo directly while another teleport is active:
//   Lifestream.Teleport(uint aetheryteId, byte subIndex) -> bool
//   Lifestream.AethernetTeleportById(uint shardId) -> bool
//   Lifestream.IsBusy() -> bool
//   Lifestream.Abort()
//
// IsBusy is polled while a travel step runs; it is cached (50 ms). Teleport is HasFunction-guarded
// so an absent Lifestream is a safe failure (the caller retries) rather than a native call.
public sealed class LifestreamIpc
{
    private readonly ICallGateSubscriber<uint, bool>? _aethernetTeleportById;
    private readonly ICallGateSubscriber<uint, byte, bool>? _teleport;
    private readonly ICallGateSubscriber<string, bool>? _canVisitSameDc;
    private readonly ICallGateSubscriber<uint, bool>? _changeWorldById;
    private readonly ICallGateSubscriber<string, bool>? _changeWorld;
    private readonly ICallGateSubscriber<string, object>? _executeCommand;
    private readonly ICallGateSubscriber<object>? _abort;
    private readonly ICallGateSubscriber<bool>? _isBusy;
    private readonly Cached<bool> _busyCache;

    public LifestreamIpc(IDalamudPluginInterface pi)
    {
        _aethernetTeleportById = TrySub(() => pi.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportById"));
        _teleport = TrySub(() => pi.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport"));
        _canVisitSameDc = TrySub(() => pi.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC"));
        _changeWorldById = TrySub(() => pi.GetIpcSubscriber<uint, bool>("Lifestream.ChangeWorldById"));
        _changeWorld = TrySub(() => pi.GetIpcSubscriber<string, bool>("Lifestream.ChangeWorld"));
        _executeCommand = TrySub(() => pi.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand"));
        _abort = TrySub(() => pi.GetIpcSubscriber<object>("Lifestream.Abort"));
        _isBusy = TrySub(() => pi.GetIpcSubscriber<bool>("Lifestream.IsBusy"));
        _busyCache = new Cached<bool>(ReadBusy, 50);
    }

    public bool Available => (_teleport?.HasFunction ?? false) || (_aethernetTeleportById?.HasFunction ?? false);

    // True when Lifestream exposes a way to travel between worlds (any of the three gates).
    public bool CanWorldHop
        => (_changeWorldById?.HasFunction ?? false)
           || (_changeWorld?.HasFunction ?? false)
           || (_executeCommand?.HasAction ?? false);

    // Whether the target world is visitable from the current one (same-DC travel route). Missing gate
    // means "unknown" and is treated as visitable, mirroring Lifestream's own default.
    public bool CanVisitSameDC(string worldName)
    {
        if (string.IsNullOrWhiteSpace(worldName))
            return false;
        if (_canVisitSameDc is not { HasFunction: true })
            return true;
        try { return _canVisitSameDc.InvokeFunc(worldName); }
        catch { return false; }
    }

    // World hop via Lifestream: prefer the id-based gate, then the name-based one, then the slash-command
    // fallback. Returns false when every gate is unavailable or refused.
    public bool ChangeWorld(uint worldId, string worldName)
    {
        if (IsBusy())
            return false;
        if (_changeWorldById is { HasFunction: true } && worldId != 0)
        {
            try
            {
                var ok = _changeWorldById.InvokeFunc(worldId);
                _busyCache.Invalidate();
                if (ok)
                    return true;
            }
            catch { }
        }
        if (_changeWorld is { HasFunction: true } && !string.IsNullOrWhiteSpace(worldName))
        {
            try
            {
                var ok = _changeWorld.InvokeFunc(worldName);
                _busyCache.Invalidate();
                if (ok)
                    return true;
            }
            catch { }
        }
        if (_executeCommand is { HasAction: true } && !string.IsNullOrWhiteSpace(worldName))
        {
            try
            {
                _executeCommand.InvokeAction(worldName);
                _busyCache.Invalidate();
                return true;
            }
            catch { return false; }
        }
        return false;
    }

    public bool AethernetTeleport(uint shardId)
    {
        if (_aethernetTeleportById is not { HasFunction: true })
            return false;
        try
        {
            var ok = _aethernetTeleportById.InvokeFunc(shardId);
            _busyCache.Invalidate();
            return ok;
        }
        catch { return false; }
    }

    // World aetheryte teleport via Lifestream. Lifestream owns the cast, zoning, and its own
    // "another teleport is in progress" handling, so Relicable must not call Telepo directly.
    public bool Teleport(uint aetheryteId, byte subIndex = 0)
    {
        if (_teleport is not { HasFunction: true })
            return false;
        try
        {
            var ok = _teleport.InvokeFunc(aetheryteId, subIndex);
            _busyCache.Invalidate();
            return ok;
        }
        catch { return false; }
    }

    public void Abort()
    {
        try { if (_abort is { HasAction: true }) _abort.InvokeAction(); }
        catch { }
    }

    public bool IsBusy() => _busyCache.Value;

    private bool ReadBusy()
    {
        if (_isBusy is not { HasFunction: true })
            return false;
        try { return _isBusy.InvokeFunc(); }
        catch { return false; }
    }

    private static ICallGateSubscriber<TR>? TrySub<TR>(Func<ICallGateSubscriber<TR>> f)
    {
        try { return f(); } catch { return null; }
    }

    private static ICallGateSubscriber<T1, TR>? TrySub<T1, TR>(Func<ICallGateSubscriber<T1, TR>> f)
    {
        try { return f(); } catch { return null; }
    }

    private static ICallGateSubscriber<T1, T2, TR>? TrySub<T1, T2, TR>(Func<ICallGateSubscriber<T1, T2, TR>> f)
    {
        try { return f(); } catch { return null; }
    }
}
