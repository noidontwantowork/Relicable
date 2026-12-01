using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Relicable.Diagnostics;
using Relicable.External.Ipc;

namespace Relicable.External;

// Wrapper over TextAdvance. Relicable asks for TextAdvance's EXTERNAL CONTROL for the duration of
// a run: subtitle skip plus the Request window's fill and hand-in. That is the part Relicable cannot
// do reliably on its own -- the game only auto-fills KEY items, so a quest hand-over made of normal
// items left the 递交 button disabled until a human picked them.
// VERIFIED IPC (TextAdvance/Services/IPCProvider.cs):
//   TextAdvance.IsEnabled() -> bool
//   TextAdvance.IsBusy() -> bool
//   TextAdvance.EnableExternalControl(string requester, ExternalTerritoryConfig) -> bool
//   TextAdvance.DisableExternalControl(string requester) -> bool
//
// Enable/Disable stay for the executors' uniform calls; they only report/refresh state, because the
// scope is owned by the controller's Start/Stop.
public sealed class TextAdvanceIpc
{
    private readonly ICallGateSubscriber<bool>? _isEnabled;
    private readonly ICallGateSubscriber<bool>? _isBusy;
    private readonly ICallGateSubscriber<string, ExternalTerritoryConfig, bool>? _enableExternal;
    private readonly ICallGateSubscriber<string, bool>? _disableExternal;
    private readonly Cached<bool> _enabledCache;
    private readonly Cached<bool> _busyCache;
    private bool _ownExternal;

    public TextAdvanceIpc(IDalamudPluginInterface pi)
    {
        _isEnabled = TrySub(() => pi.GetIpcSubscriber<bool>("TextAdvance.IsEnabled"));
        _isBusy = TrySub(() => pi.GetIpcSubscriber<bool>("TextAdvance.IsBusy"));
        try
        {
            _enableExternal = pi.GetIpcSubscriber<string, ExternalTerritoryConfig, bool>(
                "TextAdvance.EnableExternalControl");
        }
        catch { _enableExternal = null; }
        try
        {
            _disableExternal = pi.GetIpcSubscriber<string, bool>("TextAdvance.DisableExternalControl");
        }
        catch { _disableExternal = null; }
        _enabledCache = new Cached<bool>(() => Read(_isEnabled), 100);
        _busyCache = new Cached<bool>(() => Read(_isBusy), 100);
    }

    // Mirrors TextAdvance's own ExternalTerritoryConfig (public nullable bool FIELDS): Dalamud's IPC
    // serialises it structurally, so another plugin can hand over its own copy of the type.
    public sealed class ExternalTerritoryConfig
    {
        public bool? EnableQuestAccept;
        public bool? EnableQuestComplete;
        public bool? EnableRewardPick;
        public bool? EnableRequestHandin;
        public bool? EnableCutsceneEsc;
        public bool? EnableCutsceneSkipConfirm;
        public bool? EnableTalkSkip;
        public bool? EnableRequestFill;
        public bool? EnableAutoInteract;
    }

    // Ask TextAdvance to carry THIS run's dialogue: subtitle skip, and the Request window's
    // fill + hand-in. The Request fill is what automates quest hand-overs whose items are normal
    // items (the game only auto-fills Key Items), which Relicable cannot pick reliably itself.
    // Deliberately leaves quest accept/complete, reward pick and auto-interact to Relicable, so the
    // two do not fight over the same NPC. Returns false when TextAdvance is absent or another plugin
    // already holds external control (then our own clickers still run).
    public bool AcquireExternalControl()
    {
        if (_enableExternal is not { HasFunction: true })
        {
            DebugLog.Info("TextAdvance: EnableExternalControl IPC is not registered; using the built-in clickers.");
            return false;
        }
        try
        {
            _ownExternal = _enableExternal.InvokeFunc("Relicable", new ExternalTerritoryConfig
            {
                // The two the plugin cannot do reliably itself.
                EnableTalkSkip = true,
                EnableRequestFill = true,
                EnableRequestHandin = true,
                // Inherit TextAdvance's own settings for the rest (null = merge with its main config),
                // except these: auto-interact would fight Relicable's navigation/interaction, and
                // quest-complete is what made the CN hand-over fake itself out -- TextAdvance pressed
                // the completion button before the items were actually handed over, so the journal
                // said "completed" while the quest sequence never moved and the items stayed in the
                // bags. Relicable now confirms the hand-over itself before letting the step finish.
                EnableQuestAccept = null,
                EnableQuestComplete = false,
                EnableRewardPick = null,
                EnableCutsceneEsc = null,
                EnableCutsceneSkipConfirm = null,
                EnableAutoInteract = false,
            });
            DebugLog.Info(_ownExternal
                ? "TextAdvance: external control acquired (talk skip + request fill/hand-in)."
                : "TextAdvance: external control refused (another plugin holds it); using the built-in clickers.");
            return _ownExternal;
        }
        catch (Exception ex)
        {
            DebugLog.Warn($"TextAdvance: EnableExternalControl failed ({ex.Message}); using the built-in clickers.");
            return false;
        }
    }

    public void ReleaseExternalControl()
    {
        if (!_ownExternal)
            return;
        _ownExternal = false;
        try { _disableExternal?.InvokeFunc("Relicable"); }
        catch { /* best effort */ }
    }

    public bool Available => _isEnabled?.HasFunction ?? false;

    public bool IsEnabled() => _enabledCache.Value;
    public bool IsBusy() => _busyCache.Value;

    // Confirm TextAdvance is on (global). Returns false if it is off so the caller
    // can warn; interaction steps depend on it.
    public bool Enable() => IsEnabled();

    // No-op: we use TextAdvance globally and never take scoped control.
    public void Disable() { }

    private static bool Read(ICallGateSubscriber<bool>? gate)
    {
        if (gate is not { HasFunction: true })
            return false;
        try { return gate.InvokeFunc(); }
        catch { return false; }
    }

    private static ICallGateSubscriber<TR>? TrySub<TR>(Func<ICallGateSubscriber<TR>> f)
    {
        try { return f(); } catch { return null; }
    }
}
