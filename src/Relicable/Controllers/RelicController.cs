using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Fates;
using Lumina.Excel.Sheets;
using Relicable.BaseRelic;
using Relicable.Braves;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps;

namespace Relicable.Controllers;

// The execution engine. A flat, non-blocking state machine driven on the
// framework update tick (see DESIGN.md section 5). It selects the lowest
// incomplete stage and objective, runs the active step's executor until it
// completes, then advances. Companion plugins are released on stop.
public sealed class RelicController
{
    public enum State { Idle, SelectStage, SelectObjective, RunStep, Stopped }

    private readonly ExecutionContext _ctx;
    private IReadOnlyList<RelicObjective> _objectives;
    private readonly Dictionary<StepType, ITaskExecutor> _executors;
    private readonly External.DependencyRegistry _dependencies;

    private State _state = State.Idle;
    private RelicObjective? _objective;
    private int _stepIndex;
    private ITaskExecutor? _activeExecutor;

    // Failure backoff: stop re-selecting an objective that keeps failing rather than
    // looping forever. This is what kept Novus melding "stalling" -- the meld step
    // failed (auto-meld off or the meld UI not open), the controller re-selected the
    // same objective, and it failed again, indefinitely.
    private string _lastFailedObjectiveId = string.Empty;
    private int _consecutiveFailures;
    private const int MaxConsecutiveFailures = 3;

    // Only redirect to a co-located book FATE when it has more than the configured remaining time
    // (Configuration.PreferCoLocatedFateMinMinutes, default 2 minutes), so there is time to reach
    // and clear it. 0 means no limit.
    private long CoLocatedFateMinRemainingSeconds()
        => (long)Math.Clamp(_ctx.Config.PreferCoLocatedFateMinMinutes, 0, 15) * 60L;

    // AllStepsDone objectives have no game-memory completion flag, so once their
    // steps run we record them here (seeded from and written back to config so they
    // survive a reload) to avoid re-selecting them.
    private readonly HashSet<string> _proceduralDone;

    // Quest-path (sequence-driven) base-relic objectives: in-memory "already ran this
    // sequence" markers so the engine waits for the game's quest sequence to advance
    // rather than re-running the step. Cleared whenever the live sequence changes, and
    // NOT persisted, so a repeated relic re-runs the path. _lastPathSeq is the last
    // observed live sequence (-1 = none yet).
    private readonly HashSet<string> _pathDone = new();
    private int _lastPathSeq = -1;

    // Watchdog for the start-of-line accept (live sequence 0). The generated seq-0 accept step
    // (InteractNpc Gerolt) completes on the dialogue closing, NOT on a quest being accepted, so if a
    // prerequisite we did not pre-detect (e.g. the class's level-50 job quest) blocks the accept, the
    // sequence never leaves 0 and the run would idle at Gerolt forever. This stamps when the accept
    // first finished (entered _pathDone) with the sequence still 0; if it is still stuck after
    // AcceptStallMs, the controller stops with guidance. 0 = not waiting; reset on any sequence change.
    private long _acceptStalledSince;
    private const long AcceptStallMs = 20_000;

    // Repeat-relic Animus restart guard. When a fresh Atma weapon carries a previous relic's stale,
    // complete last-book note, the engine auto-buys book 1 to start THIS weapon's book run. This holds
    // the equipped Atma weapon id it did that for, so the wrap fires ONCE per weapon: after the engine
    // drives books 1..9 back to a complete note 9 on the SAME weapon, it runs the Animus enhancement
    // instead of re-buying book 1 forever.
    //
    // PERSISTED (Configuration.AnimusBooksDrivenWeaponId), not a field. It used to be in-memory, and
    // the gap that opened was the obvious one: finish book 9, reload the plugin (or restart the game),
    // press Start -- the witness is gone, the note still reads complete, and the run buys book 1 and
    // grinds all nine again. Written through a property so every existing assignment site persists.
    private uint AnimusWrapWeaponId
    {
        get => _ctx.Config.AnimusBooksDrivenWeaponId;
        set
        {
            if (_ctx.Config.AnimusBooksDrivenWeaponId == value)
                return;
            _ctx.Config.AnimusBooksDrivenWeaponId = value;
            // Saved immediately rather than on Dispose: the whole failure this fixes is a session
            // that ended without a clean shutdown between the last book and the next Start.
            Plugin.PluginInterface.SavePluginConfig(_ctx.Config);
        }
    }

    // The Atma weapon the enhancement flow was last pointed at, and the one the game DECLINED to
    // enhance. A refusal is the only authority that separates "this weapon's books are done" from
    // "this note belongs to a previous relic", so it is earned by trying, not guessed up front.
    //
    // In-memory ON PURPOSE, unlike the books-driven marker. A wrong "refused" would send a finished
    // weapon back to G'Jusana for nine more books, so it must not outlive the session that observed
    // it; the cost of re-deriving it after a reload is one wasted trip to Jalzahn.
    private uint _animusUpgradeTriedWeaponId;
    private uint _animusUpgradeRefusedWeaponId;
    private int _animusUpgradeFailures;

    // Failures of the enhancement flow before we accept "declined" as the explanation. One is not
    // enough: Jalzahn's turn-in submenu is a SEAM (see AnimusUpgradeExecutor), so a single menu
    // hiccup must not be read as proof the books belong to someone else and buy a book over it.
    private const int AnimusUpgradeFailuresBeforeBookRun = 2;

    // Calibration aid (/relic bravesseq): the last (material-quest id, sequence) written to the debug
    // log, so each Braves material-quest sequence change is logged exactly once. In-memory only.
    private (uint quest, int seq) _lastBravesSeqLogged = (0, -1);

    // Base-relic (Relic-stage) generated objectives (beastmen, trials): "already ran this
    // run" markers. IN-MEMORY ONLY, never persisted. For these the quest sequence is the
    // authority -- a queued trial that did not credit (relic not equipped, wrong sequence)
    // must stay retryable, so persisting "done" would wrongly halt the next launch with the
    // part marked complete. Cleared on Start so each run re-evaluates the parts.
    private readonly HashSet<string> _relicRan = new();

    // Round-robin bookkeeping for spawn-gated book FATEs. When a FATE objective
    // rotates off (its FATE has not spawned within the window; the executor returns
    // ExecutorStatus.Rotate), we stamp the tick it was last tried here, and objective
    // selection prefers the least-recently-tried FATE. This cycles through a book's
    // incomplete FATEs IN CONSECUTIVE SLOT ORDER (1 -> 2 -> 3 -> 1 ...; equal ticks
    // tiebreak by slot) instead of re-picking the same dead one. Its presence also marks
    // "already tried this run", which drives the first-pass-quick / later-pass-wait timing
    // (see BeginStep). IN-MEMORY ONLY, and cleared on Start; a FATE not in the map (never
    // rotated) sorts first.
    private readonly Dictionary<string, long> _fateCheckedTick = new();

    // First pass through a book's FATEs: only GLANCE for this many seconds (skip an unspawned FATE
    // fast and move to the next in order) rather than waiting the full Config.FateRotateSeconds. On
    // later passes each FATE gets the full configured wait. Kept a touch above the zone/FATE-table
    // load time so a FATE that IS up is not skipped while the table is still populating.
    private const int FirstPassFateCheckSeconds = 15;

    // ---- World hop for book FATEs (Configuration.AutoWorldHopForBookFates) ----
    // When the active book has ONLY FATE slots left, none is up on this world, and every remaining
    // FATE has been checked once here, Lifestream is asked to move to another public world of the
    // same data center. A shuffle-bag queue cycles through the DC's worlds without repeats; on
    // arrival the controller re-selects and travels to the FATE spots to check again.
    private const long WorldHopTimeoutMs = 180_000;
    private const long WorldHopRetryMs = 6_000;
    private const long WorldHopSettleMs = 1_500;
    private const long WorldHopGroundTimeoutMs = 10_000;

    private uint _checkedWorldId;
    private readonly HashSet<string> _fatesCheckedOnWorld = new(StringComparer.Ordinal);
    private readonly HashSet<uint> _worldHopVisitedInCycle = new();
    private readonly Queue<(uint Id, string Name)> _worldHopQueue = new();
    private int _worldHopTotalWorlds;
    private uint _worldHopTargetId;
    private string _worldHopTargetName = string.Empty;
    private long _worldHopStartedAt;
    private long _worldHopLastIssueAt;
    private long _worldHopArrivedAt;
    private long _worldHopGroundStartedAt;
    private bool _worldHopIssued;
    private bool _worldHopSawBusy;
    private int _worldHopIssueRetries;
    private ulong _worldHopDefendId;
    private bool _worldHopScanActive;
    private long _lastWorldHopScanCheckAt;
    private string _activeWorldHopStatus = string.Empty;

    // Status line for the main window: the active hop text, or a countdown while waiting in-zone
    // during an active world-hop scan.
    public string WorldHopStatus
    {
        get
        {
            if (_worldHopTargetId != 0 && _activeWorldHopStatus.Length > 0)
                return _activeWorldHopStatus;
            if (_state == State.RunStep && _worldHopScanActive && _ctx.Config.AutoWorldHopForBookFates
                && _ctx.FateWaitElapsedMs > 0 && _ctx.FateWaitSeconds > 0)
            {
                var left = Math.Max(0, _ctx.FateWaitSeconds - _ctx.FateWaitElapsedMs / 1000);
                var leftText = left >= 60 ? $"{left / 60}分{left % 60:00}秒" : $"{left}秒";
                var visited = Math.Max(1, _worldHopVisitedInCycle.Count);
                var cycle = _worldHopTotalWorlds > 1 ? $"（本轮已查 {visited}/{_worldHopTotalWorlds} 服）" : string.Empty;
                var world = CurrentWorldName();
                var worldText = world.Length > 0 ? $"「{world}」" : "本服";
                return $"跨服巡查：{worldText}暂未刷新，{leftText} 后自动跨服{cycle}";
            }
            return string.Empty;
        }
    }

    private readonly Steps.Combat.DeathRecovery _death = new();

    // Global aggro backstop: fights back when something is engaged with us and the running step is
    // not engaging it. Ticked for every step (see Tick), which is the whole point -- the loops that
    // never defended themselves are the ones that never called DefendSelf.
    private readonly Steps.Combat.AggroWatchdog _aggro = new();

    // TickCount64 of the previous Tick, so a defended tick can be given back to the step's deadline.
    private long _lastTick;

    // Non-empty while the aggro watchdog has intervened (or has spotted a fight that is going
    // nowhere); surfaced in the main window so it is never a silent takeover.
    public string AggroWatchdogStatus => _aggro.Status;

    // Atma-stage delegation to CBT's Fate Tool Kit (Configuration.AtmaBackend). Ticked every
    // running frame; while it owns the Atma stage the normal objective engine is parked.
    private readonly AtmaCbtDriver _atmaCbt = new();

    public State Current => _state;
    public RelicObjective? ActiveObjective => _objective;
    public int ActiveStepIndex => _stepIndex;

    // The step the controller last started (kept after Stop, which only stops the executor and
    // does not clear the objective), plus its registered executor. Used by the debug "rerun the
    // real step" button so the test drives the SAME executor with the SAME StepData as a run.
    public StepData? ActiveStep
        => _objective is { } o && _stepIndex >= 0 && _stepIndex < o.Steps.Count ? o.Steps[_stepIndex] : null;

    public ITaskExecutor? ExecutorFor(StepType type)
        => _executors.TryGetValue(type, out var exec) ? exec : null;

    // The full loaded objective list, for debug tooling that binds an NPC row to the REAL step the
    // automation would run (no synthetic steps).
    public IReadOnlyList<RelicObjective> Objectives => _objectives;

    // Non-empty while CBT is handling (or awaiting the enhancement for) the Atma stage; shown in
    // the main window so the delegation is visible.
    public string AtmaDelegationStatus => _atmaCbt.Status;

    // Non-empty while the BUILT-IN Atma farm is working a zone: how many of THIS zone's atma are
    // held against the per-zone target (Config.AtmaPerZone). Shown in the main window so the point
    // at which it moves to the next zone is visible.
    public string AtmaZoneProgress
    {
        get
        {
            if (_state is State.Idle or State.Stopped)
                return string.Empty;
            if (_objective is not { Stage: RelicStage.Atma } o
                || o.Completion.Kind != CompletionKind.ItemCount)
                return string.Empty;
            var target = AtmaTarget(o);
            return $"本区域魂晶：已持有 {GameState.InventoryCount(o.Completion.ItemId)}/{target}，" +
                   "之后前往下一区域。";
        }
    }

    // True while Relicable has stepped aside because CBT's Fate Tool Kit is running alongside it
    // (an uncoordinated co-run, NOT the Atma-backend delegation). Surfaced in the main window so the
    // user knows why Relicable is idle and how to reclaim control (turn off CBT's Fate Tool Kit).
    private bool _cbtConflict;
    public bool CbtFateToolKitConflict => _cbtConflict;

    public RelicController(
        ExecutionContext ctx,
        IReadOnlyList<RelicObjective> objectives,
        IEnumerable<ITaskExecutor> executors,
        External.DependencyRegistry dependencies)
    {
        _ctx = ctx;
        _objectives = objectives;
        _executors = executors.ToDictionary(e => e.Handles);
        _dependencies = dependencies;
        _proceduralDone = new HashSet<string>(ctx.Config.CompletedProceduralObjectives);
    }

    // "/relic booksdone": record that the EQUIPPED Atma weapon's nine Trials of the Braves books are
    // finished, so the run goes to Jalzahn for the Atma -> Animus enhancement instead of reading the
    // complete note as a previous relic's leftover and buying book 1.
    //
    // This exists because the ambiguity is real and not ours to solve: the game keeps the last bought
    // note active forever, so on a repeat relic "note 9, complete" genuinely does not say which relic
    // finished it. Relicable records the answer as it drives the books, but a player who did them by
    // hand -- or who reloaded the plugin before the record was written -- has no such record, and the
    // wrong guess costs 500 poetics and a nine-book regrind. Returns the message to show.
    public string MarkAnimusBooksDone()
    {
        var equipped = GameState.EquippedRelicItemId();
        if (equipped == 0)
            return "未装备古武。请装备你已完成书页的魂灵武器，然后再次执行此命令。";

        var stage = GameState.EquippedRelicStage();
        if ((int)stage >= (int)RelicStage.Animus)
            return $"已装备的武器已经是 {stage}，其魂灵强化已完成——无需记录。";
        if (stage != RelicStage.Atma)
            return $"已装备的武器是 {stage}，不是魂灵武器。黄道文书需要在魂灵武器上完成，" +
                   "请先装备它。";

        AnimusWrapWeaponId = equipped;
        // Also overrides a "加尔赞 declined this weapon" conclusion from earlier in the session:
        // the user is telling us directly, and they outrank an inference drawn from a failed menu.
        _animusUpgradeRefusedWeaponId = 0;
        _animusUpgradeFailures = 0;
        var note = GameState.ActiveRelicNoteId();
        var incomplete = GameState.IncompleteActiveBookSlots();
        if (incomplete.Count > 0)
            return $"已记录，但 Note {note} 仍显示未完成的槽位：{string.Join(", ", incomplete)}。" +
                   "在书真正完成之前，加尔赞 不会提供强化。";
        return $"已记录：这把魂灵武器的书已完成（Note {note}）。/relic start 现在会前往 " +
               "加尔赞（秋瓜浮村, 黑衣森林北部林区）进行魂灵 → 新星强化。";
    }

    // Replace the objective set (used by /relic reload). Re-plans if mid-run.
    public void ReloadObjectives(IReadOnlyList<RelicObjective> objectives)
    {
        _objectives = objectives;
        if (_state == State.RunStep)
        {
            _activeExecutor?.Stop(_ctx);
            _activeExecutor = null;
            _state = State.SelectObjective;
        }
        DebugLog.Info($"Reloaded {objectives.Count} objectives");
    }

    // ---- Skip Step (Questionable-style), offered for the two Braves quest steps and nothing else ----
    //
    // Both of them decide they are finished by reading the QUEST out of game memory -- the accept
    // completes when the quest is in hand, the report when its sequence changes -- and both drive an
    // NPC that may simply have nothing to say. When that read disagrees with what you can see in your
    // own journal, the run has no way out from the inside: the objective is selected again, the run
    // travels back to the same NPC, and the conversation ends with nothing advanced (the reported
    // Papana loop). This is the manual override for that.
    //
    // Deliberately these two only: every other step either completes on a game-state flag that cannot
    // lie (an item held, a duty cleared, a gauge filled) or fails into the 3-strike backoff, so a
    // general "skip anything" button would mostly be a way to desync the engine from the game.
    private static bool IsSkippableStep(StepType type)
        => type is StepType.AcceptBravesQuest or StepType.BravesReport;

    public bool CanSkipCurrentStep
        => _state == State.RunStep
           && _objective is { } o
           && _stepIndex < o.Steps.Count
           && IsSkippableStep(o.Steps[_stepIndex].Type)
           && QuestForStep(o.Steps[_stepIndex]).Length > 0;

    // The Braves quest a step is for: carried on the step (an accept sweep has one per stop), with
    // the objective's headline quest as the fallback for single-quest objectives.
    private string QuestForStep(StepData step)
        => string.IsNullOrEmpty(step.BravesQuest) ? _objective?.BravesQuest ?? string.Empty : step.BravesQuest;

    // Objectives the player skipped by hand this SESSION (id -> the name to show), never selected
    // again while the entry lasts. Unlike _bravesAcceptFailed, Start does NOT clear this: a failure is
    // our inference and the player may have fixed what caused it, but a skip is the player's own
    // answer, and they outrank a memory read that says otherwise. Not persisted, so a plugin reload
    // (or a game restart) re-asks the question with a clean slate.
    //
    // Keyed by objective id, which is what makes a skip land at the right grain: an accept is
    // "braves-accept-<quest>" (one per quest), a report is "braves-report-<quest>-<sequence>" (one per
    // quest STEP), so waving off a report you cannot satisfy right now does not silence the next one.
    private readonly Dictionary<string, string> _skippedObjectives = new(StringComparer.OrdinalIgnoreCase);

    // Skip the running Braves step: stop the trip to the NPC, never select this objective again this
    // session, and re-plan onto whatever else the stage has. Returns what happened, for the caller to
    // show. A skip is NOT a failure, so it leaves the backoff counter alone.
    public string SkipCurrentStep()
    {
        if (!CanSkipCurrentStep)
            return string.Empty;

        var step = _objective!.Steps[_stepIndex];
        var quest = QuestForStep(step);
        var id = Data.BravesData.MaterialQuestId(quest);

        // Skipped at the grain the step actually is. An accept is one STOP of a sweep, so it is the
        // QUEST that is skipped and the trip carries on to the next giver; a report is its own
        // objective, so the objective is what stops being selected.
        var accept = step.Type == StepType.AcceptBravesQuest;
        var skipId = accept ? BravesAcceptObjectiveId(quest) : _objective.Id;
        var label = accept ? $"接取 '{quest}'" : _objective.DisplayName;

        // Log what the engine actually read, not just the skip: this is the only place the
        // disagreement between "I already have this quest / I already did this" and what game memory
        // says is visible, and it is what any report about a wrong loop needs to carry.
        DebugLog.Info($"Skip Step: '{label}' will not be selected again this session " +
                      $"(quest '{quest}' id {id}, live sequence {GameState.QuestSequence(id)}, " +
                      $"completed {GameState.IsQuestComplete(id)}, " +
                      $"reward banked {Data.BravesData.QuestDelivered(quest)}).");

        _skippedObjectives[skipId] = label;
        _activeExecutor?.Stop(_ctx);
        _activeExecutor = null;
        _ctx.Navmesh.Stop();
        if (_lastFailedObjectiveId == _objective.Id)
        {
            _lastFailedObjectiveId = string.Empty;
            _consecutiveFailures = 0;
        }

        // Carry on with the rest of THIS objective when it has more stops (the accept sweep), so
        // skipping one quest does not throw away the trip the others are on.
        _stepIndex++;
        if (_stepIndex < _objective.Steps.Count)
            BeginStep();
        else
            _state = State.SelectObjective;

        return $"已跳过：{label}。本次会话中 Relicable 不会再选择它" +
               "（重载插件可取消跳过）。";
    }

    // The skipped steps, for a stop message: a stage that has gone quiet because YOU waved its
    // remaining work off must say so rather than look broken. Empty when nothing is skipped.
    private string SkippedStepGuidance()
    {
        if (_skippedObjectives.Count == 0)
            return string.Empty;
        var sb = new System.Text.StringBuilder();
        foreach (var name in _skippedObjectives.Values)
            sb.Append($"\n已被你跳过（跳过步骤）：{name}。重载插件可取消跳过。");
        return sb.ToString();
    }

    // Re-plan from objective selection. Called by the UI when the stage-selection
    // mode or the manual stage changes, so the new choice takes effect immediately
    // instead of after the current step finishes. No-op when not running.
    public void Replan()
    {
        if (_state is State.Idle or State.Stopped)
            return;
        _activeExecutor?.Stop(_ctx);
        _activeExecutor = null;
        _state = State.SelectObjective;
        DebugLog.Info("Replan requested; re-selecting objective");
    }

    // Required dependencies that are not even loaded (a loaded-but-no-IPC plugin is
    // treated as usable). Empty means good to go.
    public IReadOnlyList<string> MissingRequiredDependencies()
        => _dependencies.MissingRequired();

    // Returns false (and does not start) if a required dependency gate is absent.
    public bool Start()
    {
        if (_state is not (State.Idle or State.Stopped))
            return true;
        if (Plugin.DebugTestRunning)
            return false;
        if (MissingRequiredDependencies().Count > 0)
            return false;
        StopReason = string.Empty;

        // A Zenith that was traded but never equipped (the exchange window stayed open and the game
        // refused the equip) leaves the run bare-handed, and the atma FATE farm only credits with
        // the Zenith weapon in the hands. Put it back on before planning so a plain stop/start does
        // not silently skip the whole Zenith step.
        if (!Data.RelicWeaponStages.IsZenithWeapon(Steps.GameState.EquippedRelicItemId())
            && Steps.GameState.TryFindHeldRelic(Data.RelicWeaponStages.IsZenithWeapon, includeEquipped: false,
                out var zenithContainer, out var zenithSlot, out _))
        {
            Steps.GameState.TryEquipFromBag(zenithContainer, zenithSlot);
            DebugLog.Info("天极：开跑前先把天极武器装备到身上。");
        }

        _state = State.SelectStage;
        // Re-evaluate base-relic parts fresh each run: drop the in-session "ran this" markers
        // so a part that did not credit last time (e.g. the relic was not equipped) is retried
        // rather than skipped.
        _relicRan.Clear();
        _pathDone.Clear();
        _lastPathSeq = -1;
        _fateCheckedTick.Clear();
        _checkedWorldId = CurrentWorldId();
        _fatesCheckedOnWorld.Clear();
        _worldHopVisitedInCycle.Clear();
        _worldHopQueue.Clear();
        _worldHopTotalWorlds = 0;
        if (_checkedWorldId != 0)
            _worldHopVisitedInCycle.Add(_checkedWorldId);
        _worldHopScanActive = false;
        _lastWorldHopScanCheckAt = 0;
        ResetWorldHopState();
        _aggro.Reset();
        // A fresh Start re-earns the "加尔赞 declined this weapon" conclusion rather than inheriting
        // it: the user may have fixed whatever actually blocked the enhancement (a full inventory, a
        // half-open menu), and re-trying costs a trip while being wrong costs nine books.
        _animusUpgradeTriedWeaponId = 0;
        _animusUpgradeRefusedWeaponId = 0;
        _animusUpgradeFailures = 0;
        // A fresh Start re-tries every Braves accept: the player may have just done the sidequest that
        // was gating one, or cleared whatever stopped the giver offering it. _skippedObjectives is
        // deliberately NOT cleared here -- a skip is the player's own answer, not our inference, and
        // clearing it would send the run straight back to the same NPC on the next Start.
        _bravesAcceptFailed.Clear();
        _bravesReportFailed.Clear();
        _bravesFetchTried = false;
        _bravesDoneLogged = false;
        _bravesDeliveredLogged.Clear();
        // Hand this run's dialogue to TextAdvance (subtitle skip + Request fill/hand-in) when the
        // user allows it. The Request fill is the part Relicable cannot do reliably by itself: the
        // game only auto-fills KEY items, so quest hand-overs made of normal items needed a human.
        if (_ctx.Config.EnableTextAdvance)
            _ctx.TextAdvance.AcquireExternalControl();
        DebugLog.Info("Start: entering SelectStage");
        return true;
    }

    // Why the run halted, when it halted because the PLAYER has something to do (accept a quest, equip
    // the right weapon, gather an item the engine does not farm). Empty for a plain stop.
    //
    // This exists because a stopped run with no active objective renders an empty main window: the
    // explanation went to the debug log, which most players never open, so "it just stops and shows
    // nothing" was indistinguishable from a broken plugin. Set by StopWith, cleared by Stop and Start.
    public string StopReason { get; private set; } = string.Empty;

    // Halt with guidance the player must act on: log it AND keep it for the main window. Stop() clears
    // StopReason, so it is assigned after.
    private void StopWith(string guidance)
    {
        DebugLog.Warn(guidance);
        Stop();
        StopReason = guidance;
    }

    public void Stop()
    {
        StopReason = string.Empty;
        _activeExecutor?.Stop(_ctx);
        _activeExecutor = null;
        // Give TextAdvance's dialogue control back; the player's own settings take over again.
        _ctx.TextAdvance.ReleaseExternalControl();
        _ctx.Navmesh.Stop();
        _ctx.Rotation.Disable();
        // A deliberate Stop must also halt a handed-off AutoDuty run: the executor's
        // own Stop only clears the run latch, so without this a mid-farm Stop left
        // AutoDuty looping the configured duty unsupervised. Idempotent when AutoDuty
        // is already stopped, so the normal completion paths are unaffected.
        _ctx.AutoDuty.Stop();
        // A deliberate Stop must also halt a delegated CBT Atma grind (idempotent otherwise).
        _atmaCbt.EnsureStopped(_ctx);
        // Cancel any in-flight cross-world hop and drop its state.
        if (_worldHopTargetId != 0)
            _ctx.Lifestream.Abort();
        _ctx.FateWaitElapsedMs = 0;
        _worldHopScanActive = false;
        ResetWorldHopState();
        _aggro.Reset();
        _cbtConflict = false;
        _state = State.Stopped;
        DebugLog.Info("Stop: halted, companions released");
    }

    // Called every framework tick by the plugin.
    public void Tick()
    {
        // Real time since the previous tick, stamped before anything can return early, so the aggro
        // watchdog can hand a step back exactly the time it spent fighting.
        var tickNow = Environment.TickCount64;
        var tickDelta = _lastTick == 0 ? 0 : tickNow - _lastTick;
        _lastTick = tickNow;

        // Calibration heartbeat (debug only): record Braves material-quest sequence changes so the
        // per-drop RequestedAtSequences can be read off. Independent of the run state.
        if (DebugLog.On)
            LogBravesSequenceChange();

        // Cleared each tick and re-asserted only by the CBT co-run guard below, so the main-window
        // warning never lingers after CBT is turned off or the controller takes another branch.
        _cbtConflict = false;

        // Death handling: while running, recover from death and resume the current
        // objective from its start rather than stopping.
        if (_state == State.RunStep && _ctx.Config.RecoverOnDeath)
        {
            switch (_death.Tick())
            {
                case Steps.Combat.DeathRecovery.Result.Reviving:
                    return; // dead; don't run steps until revived
                case Steps.Combat.DeathRecovery.Result.JustRevived:
                    _activeExecutor?.Stop(_ctx);
                    _activeExecutor = null;
                    _state = State.SelectObjective;
                    return;
            }
        }

        // Atma stage delegated to CBT's Fate Tool Kit: while the driver owns the Atma stage it
        // runs the CBT grind and returns true, so the built-in objective engine stays parked
        // (its Atma objectives never run under the CBT backend). Any active executor is stopped
        // once on hand-off so no stale navmesh/rotation lingers. When the driver returns false
        // (not the Atma stage, or the Zodiac weapon obtained) it also stops CBT if it was running.
        if (_state is State.SelectStage or State.SelectObjective or State.RunStep && _atmaCbt.Tick(_ctx))
        {
            if (_activeExecutor != null)
            {
                _activeExecutor.Stop(_ctx);
                _activeExecutor = null;
                _state = State.SelectObjective;
            }
            return;
        }

        // CBT Fate Tool Kit co-run guard: if the user is running CBT's autonomous FATE grinder at the
        // same time as Relicable (WITHOUT the Atma-backend delegation, which is handled above and
        // returns before here), both would drive the character via vnavmesh and fight over movement.
        // Per the user's choice, Relicable STEPS ASIDE -- it parks its engine (stopping any movement /
        // combat) so CBT drives alone; turning CBT's Fate Tool Kit off resumes Relicable automatically.
        // Only the tweak being ENABLED is observable over CBT's IPC (its run state is not exposed), so
        // that is the signal; the tweak Relicable's own delegation enables is disabled again when that
        // delegation ends, so this never trips on Relicable's own doing.
        if (_state is State.SelectStage or State.SelectObjective or State.RunStep
            && _ctx.Bot?.IsTweakEnabled(AtmaCbtDriver.TweakClassName) == true)
        {
            if (_activeExecutor != null)
            {
                _activeExecutor.Stop(_ctx);
                _activeExecutor = null;
                _state = State.SelectObjective;
            }
            _cbtConflict = true;
            return;
        }

        // Global aggro backstop. Runs for EVERY step, ahead of the step itself, because the loops
        // that never fight back are precisely the ones that never thought to ask -- the teleport
        // executor's in-combat wait stands still for twenty seconds BECAUSE something is hitting it,
        // and the flag walk reads no combat state at all. Owning the tick when it fires gives it the
        // same contract CombatAssist.DefendSelf has inside an executor: the step does not run while
        // we are defending. It only fires on an aggro nothing else has engaged, so every path that
        // already handles its own combat keeps it silent. See Steps/Combat/AggroWatchdog.cs.
        if (_state == State.RunStep && _objective != null && _stepIndex < _objective.Steps.Count)
        {
            var running = _objective.Steps[_stepIndex];
            if (_aggro.Tick(_ctx, running.Type == StepType.ParticipateFate))
            {
                // Credit the fight back to the step's deadline, so a long defense cannot fail the
                // step for the wrong reason.
                //
                // KNOWN LIMIT: this is the only clock the controller owns. Executors keep their own
                // wall-clock deadlines, and those keep running while their Update is not called --
                // their own DefendSelf branches freeze them, but those branches cannot run on a tick
                // they do not get. That is why the loops with real stall clocks (the FATE approach,
                // the leve travel, the flag walk, the treasure-map phases) each call DefendSelf
                // THEMSELVES: doing so pre-empts this watchdog entirely, since the attacker becomes
                // the hard target and an attended aggro never fires it. The watchdog is what catches
                // the loops that have neither -- shops, turn-ins, waits -- where a burnt deadline
                // costs a retry rather than a wrong decision.
                _ctx.StepStartTicks += tickDelta;
                return;
            }
        }

        // Cross-world hop in progress: it owns the tick until arrival/timeout/skip, then returns to
        // objective selection (which re-checks the FATEs on the new world).
        if (_state is State.SelectStage or State.SelectObjective or State.RunStep && _worldHopTargetId != 0)
        {
            TickWorldHop();
            return;
        }

        switch (_state)
        {
            case State.SelectStage:
            case State.SelectObjective:
                SelectNextObjective();
                break;

            case State.RunStep:
                RunStep();
                break;
        }
    }

    private void SelectNextObjective()
    {
        // Retire the books-driven witness the moment the weapon it was about reaches Animus: the
        // enhancement it was guarding has happened. Without this it would outlive its weapon, and
        // since a repeat relic on the SAME job carries the SAME Atma item id, the next relic's fresh
        // Atma would inherit "its books are done" and be marched to Jalzahn with nine books still to
        // do. Checked here rather than at the upgrade site so a manual enhancement clears it too.
        if (AnimusWrapWeaponId != 0 && (int)GameState.EquippedRelicStage() >= (int)RelicStage.Animus)
        {
            DebugLog.Info("The 魂晶 -> 魂灵 enhancement is done; clearing the books-driven marker " +
                          "so the next relic on this job grinds its own books.");
            AnimusWrapWeaponId = 0;
        }

        // Manual duty override: if the player hand-queued a relic duty and is standing inside
        // it, run THAT objective now, regardless of the normal stage/sequence order. This lets
        // a book dungeon (or a relic trial) be entered manually and cleared on the spot instead
        // of only running the book's dungeons in their generated order.
        if (TrySelectCurrentDutyObjective())
            return;

        var activeNote = GameState.ActiveRelicNoteId();

        // If a relic note (Trials of the Braves book) is equipped, focus strictly on
        // that book's objectives WHILE it still has incomplete entries. This stops the
        // engine from picking earlier-stage sample objectives (e.g. Atma, whose
        // item-count looks "incomplete" because the Atmas were already consumed).
        //
        // Once that book is finished, the player has completed Animus, so advance to
        // the later stages (Novus and beyond) instead of stopping. The relic note id
        // remains reported as active even after the book is done, so without this the
        // pool would be empty and the run would halt at the start of Novus.
        // Incomplete AND actually due: a base-relic objective gated to a quest sequence is only a
        // candidate once ITS OWN job's quest has reached that sequence (BaseRelicState.IsSequenceEligible).
        // Applied here, before either selection mode, so the gate holds outside the base-relic branch
        // too -- that hole is what let a finished relic wander into another job's line.
        var incomplete = _objectives
            .Where(o => !IsObjectiveComplete(o) && BaseRelicState.IsSequenceEligible(o))
            .ToList();
        List<RelicObjective> pool;

        if (_ctx.Config.StageMode == StageSelectionMode.Manual)
        {
            // Manual: pin work to the user-inserted stage. This is what lets a stage
            // that was already passed be revisited -- for example farming more Atma,
            // Alexandrite (Novus), or Light (Nexus/Zeta) -- instead of the engine
            // always advancing to the lowest incomplete stage. Animus still requires
            // the matching book to be equipped, so keep that guard for that stage.
            var stage = _ctx.Config.ManualStage;
            pool = incomplete.Where(o => o.Stage == stage).ToList();
            if (stage == RelicStage.Animus && activeNote != 0)
            {
                var book = pool
                    .Where(o => RelicNoteBound(o.Completion.Kind) && o.Book == activeNote)
                    .ToList();
                if (book.Count > 0)
                    pool = book;
            }
            DebugLog.Verbose($"Manual stage selection: {stage} ({pool.Count} incomplete objectives)");
        }
        else
        {
            // Auto: the lowest-incomplete behaviour, but bounded below by the equipped
            // relic weapon's upgrade tier. The weapon is the authoritative record of
            // progress, so every stage at or below the tier it proves complete is
            // dropped from selection. Without this, a farmable lower stage whose
            // completion is a re-armable inventory count -- the Novus Alexandrite farm
            // never reads "complete" once its Alexandrite is consumed -- parks the
            // engine there even for a player already holding a Nexus (or later) weapon.
            // That is the "镇魂 seen as 新星" symptom. Manual mode intentionally skips
            // this so a passed stage can still be revisited to farm more.
            // The equipped read, or -- while a step has deliberately taken the weapon OFF for a
            // turn-in it could not otherwise make (the Jalzahn trades, the sequence-14 hand-over) --
            // the tier it noted before doing so. Without that stand-in the live read is None for the
            // length of the trip, which means "no progress at all" here and re-opens finished stages.
            var completedStage = Steps.RelicStageMemo.EffectiveEquippedStage();
            // A relic sitting UNEQUIPPED -- in the armoury or a bag -- reads as None from the
            // equipped-slot scan, and None means "no progress at all" to the filter below, which then
            // mis-routes into work the character has already finished: other jobs' base relics are
            // Stage=Relic and sort ahead of everything.
            //
            // That window is not an edge case, it is what every stage transition looks like. Each
            // upgrade -- and the base relic's own final turn-in -- hands the new weapon back
            // unequipped. Reported live: finishing the Artemis Bow on Bard, and the run immediately
            // showing a Monk objective and going to buy a second quenching oil, because for those few
            // seconds the engine could not see that any relic existed.
            //
            // So the floor comes from the highest relic held ANYWHERE, not just an equipped one (and
            // not just a Zenith, which is all this used to look for -- a bare finished base relic,
            // exactly what the line hands you at the end, was invisible to it). Only consulted when
            // nothing is equipped, so a worn higher-tier weapon is never downgraded by a spare.
            if (completedStage == RelicStage.None)
            {
                var jobForStage = BaseRelicState.ActiveRelicJob();
                completedStage = jobForStage != RelicJob.None
                    ? GameState.HighestHeldRelicStage(jobForStage)
                    : GameState.HighestHeldRelicStage();

                // Before concluding this job has no relic (or restarting Stage 1), check full
                // storage (SaddleBag / Retainers / Glamour Dresser / Armoire) via ItemFinderModule.
                if (completedStage == RelicStage.None
                    && jobForStage != RelicJob.None
                    && !BaseRelicState.IsBaseRelicInProgress(jobForStage)
                    && Data.ZodiacProgressTracker.FindParkedRelicForJob(jobForStage) is { } parked)
                {
                    StopWith($"检测到【{RelicJobs.DisplayName(jobForStage)}】的「{parked.WeaponName}」" +
                             $"（{Data.ZodiacProgressTracker.TierDisplayName(parked.Tier)}）当前存放在：{parked.Locations}，" +
                             "不在背包/兵装库/装备栏中。请先取出后再 /relic start（可在 /relic progress 查看全部道具存放位置）。");
                    return;
                }
            }
            var advanced = completedStage == RelicStage.None
                ? incomplete
                : incomplete.Where(o => (int)o.Stage > (int)completedStage).ToList();

            if (DebugLog.On && completedStage != RelicStage.None)
                DebugLog.Verbose($"Equipped relic proves completion through {completedStage}; " +
                                 $"{advanced.Count} of {incomplete.Count} incomplete objective(s) remain above it");

            pool = advanced;

            // Base-relic gate: the Atma+ stages upgrade an EXISTING relic, so the engine
            // must not advance into them while the equipped job's base-relic quest is
            // still in progress (sequence > 0) or has never been finished. This is keyed
            // on the per-job quest "复苏的上古武器 (<weapon>)", NOT on the equipped weapon
            // -- an unfinished relic equipped for the Part 5 beastmen hunt makes
            // EquippedRelicStage read "Relic", which previously let the engine wrongly
            // jump to Atma. The Relic pool is taken from the full incomplete set (not
            // 'advanced') for the same reason. Relic-stage automation is a later pass, so
            // until those objectives exist this stops with guidance.
            if (BaseRelicState.ShouldWorkBaseRelic())
            {
                var activeJob = BaseRelicState.ActiveRelicJob();
                var liveSeq = BaseRelicState.RelicQuestSequenceFor(activeJob);

                // Every generated Relic objective carries a real Job, and the selection filter is
                // `o.Job == activeJob` -- so an unresolved job does not degrade, it empties the pool
                // outright and the run stops on the generic "no selectable objective / the trial
                // duties did not resolve" dump, which points at the wrong thing entirely. Say what
                // actually happened, and name the raw ClassJob the game reported so the cause is in
                // the log rather than inferred. Reported live: a Summoner sitting at sequence 4 read
                // as "Unknown" and could not select the Chimera.
                if (activeJob == RelicJob.None)
                {
                    var rawJob = BaseRelicState.ActiveClassJobId();
                    var jobName = GameState.ClassJobName(rawJob);
                    StopWith($"初始古武任务正在进行（序列 {liveSeq}），但无法确定职业：" +
                             $"游戏报告的 ClassJob 是 {rawJob}" +
                             (jobName.Length > 0 ? $" ({jobName})" : string.Empty) +
                             "。每个古武目标都属于特定职业，因此无法选择任何目标。" +
                             "如果你正在使用秘术师，请装备召唤师或学者的灵魂水晶；否则" +
                             "请切换到你要制作古武的职业，然后 /relic start。");
                    return;
                }

                // Drop the in-memory "ran this step" markers when the game's quest sequence
                // advances, so the next quest-path step becomes eligible.
                if (liveSeq != _lastPathSeq)
                {
                    _pathDone.Clear();
                    _lastPathSeq = liveSeq;
                    _acceptStalledSince = 0; // sequence progressed; reset the accept watchdog
                }

                // Guards for the start-of-line accept (live sequence 0). A FINISHED relic quest also
                // reads sequence 0 (QuestManager returns 0 for a completed quest), and the line may not
                // be acceptable yet -- neither is distinguishable from an unstarted relic by the sequence
                // alone, and the generated seq-0 accept objective would otherwise be selected and run
                // (teleport to Gerolt + interact) into an idle. Both surfaced by adversarial review.
                if (liveSeq == 0 && activeJob != RelicJob.None)
                {
                    // (a) The ACTIVE job's own base relic is already complete. ShouldWorkBaseRelic can be
                    //     true here purely from ANOTHER job's active quest (its cross-job signal), so
                    //     there is no start work for this job -- do not re-accept a done quest.
                    if (BaseRelicState.IsBaseRelicObtained(activeJob))
                    {
                        StopWith($"{RelicJobs.DisplayName(activeJob)} 的初始古武已经完成；此职业没有" +
                                 "起始阶段的工作。请切换到你想推进古武的职业，然后 /relic start。");
                        return;
                    }
                    // (b) The line is not unlocked ("传说中的武器工匠" 66241). If the ARR MSQ finale
                    //     "超越幻想，究极神兵" (70058) is complete, auto-run quest 66241 (Nedrick -> Gerolt)!
                    if (!BaseRelicState.RelicLineUnlocked())
                    {
                        var msqId = BaseRelicCatalog.QuestId(BaseRelicData.MsqGateQuestName);
                        if (msqId == 0)
                            msqId = 70058u;
                        if (GameState.IsQuestComplete(msqId))
                        {
                            DebugLog.Info("黄道任务线尚未解锁，自动执行前置任务「传说中的武器工匠」（66241）。");
                            pool = new List<RelicObjective>
                            {
                                BuildStageQuestObjective(RelicStage.Relic, 66241u, BaseRelicData.UnlockQuestName),
                            };
                        }
                        else
                        {
                            StopWith("无法开始这把古武：黄道任务线尚未解锁，且主线任务「超越幻想，究极神兵」尚未完成。" +
                                          "请先完成主线终章，再 /relic start 自动接取「传说中的武器工匠」。");
                            return;
                        }
                    }
                }

                if (pool.Count == 1 && pool[0].Completion.Kind == CompletionKind.StageQuestDone)
                {
                    // Stage unlock quest 66241 selected above; skip the seq-0 pathStep lookup.
                }
                else
                {
                // 1) A quest-path (sequence-driven) step mapped for the CURRENT sequence
                //    takes precedence -- the engine follows the game step by step.
                var pathStep = _objectives.FirstOrDefault(o =>
                    o.Stage == RelicStage.Relic && o.ActiveAtSequence == liveSeq
                    && (o.Job == RelicJob.None || o.Job == activeJob));

                if (pathStep != null)
                {
                    if (_pathDone.Contains(pathStep.Id))
                    {
                        // Watchdog for the accept (sequence 0): the accept completes on Gerolt's dialogue
                        // closing, not on a quest being accepted, so if the sequence has not advanced past
                        // 0 a while after we ran it, the accept did not take (a prerequisite unmet in a way
                        // guard (b) did not catch, e.g. the class's level-50 job quest). Stop with guidance
                        // rather than idle at Gerolt forever.
                        if (liveSeq == 0)
                        {
                            if (_acceptStalledSince == 0)
                                _acceptStalledSince = Environment.TickCount64;
                            else if (Environment.TickCount64 - _acceptStalledSince > AcceptStallMs)
                            {
                                StopWith("已与 盖罗尔特 交互，但 '复苏的上古武器' 未被接受（任务" +
                                              "序列没有推进）。请确认任务线已解锁（'The Weaponsmith " +
                                              "of Legend'），且该职业的 50 级职业任务已完成，然后 /relic start。");
                                return;
                            }
                        }
                        return; // ran this step; wait for the quest sequence to advance
                    }
                    DebugLog.Info($"Base relic ({RelicJobs.DisplayName(activeJob)}): sequence {liveSeq} -> '{pathStep.DisplayName}'");
                    pool = new List<RelicObjective> { pathStep };
                }
                else
                {
                    // 2) No path step for this sequence -> the generated hunt/trial
                    //    objectives (beastmen, primal trials), selected by the normal order.
                    //    These are the non-sequence (ActiveAtSequence < 0) objectives; a
                    //    quest path, when present, only supplements them at its mapped
                    //    sequences (accept, walk, turn-ins), so the two coexist.
                    var genPool = incomplete
                        .Where(o => o.Stage == RelicStage.Relic && o.ActiveAtSequence < 0
                                    && (o.Job == RelicJob.None || o.Job == activeJob)
                                    // Lower-bound gate: a trial only runs once the live quest sequence
                                    // has reached its step, so a later trial (e.g. the Hydra at seq 12)
                                    // is never selected while an earlier turn-in (the seq-11 report to
                                    // Gerolt) is still pending. 0 = no lower bound.
                                    && (o.ActiveFromSequence == 0 || liveSeq >= o.ActiveFromSequence))
                        .ToList();
                    if (genPool.Count == 0)
                    {
                        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                        var relicForJob = _objectives
                            .Where(o => o.Stage == RelicStage.Relic
                                        && (o.Job == RelicJob.None || o.Job == activeJob))
                            .ToList();
                        var generated = relicForJob.Where(o => o.ActiveAtSequence < 0).ToList();

                        // Part 2, the class weapon (delivered at sequence 3): the quest wants a
                        // job-specific weapon with two Grade III materia melded onto it. Buying/crafting
                        // it and melding cannot be automated, so name exactly what is needed rather than
                        // falling through to the generic "not active until sequence N" message --
                        // this is the step the Chimera was previously running ahead of.
                        if (Data.ClassWeaponSteps.IsWindow(liveSeq)
                            && Data.ClassWeaponSteps.For(activeJob) is { } classWeapon)
                        {
                            StopWith($"初始古武（序列 {liveSeq}）：任务需要已镶嵌的职业" +
                                          $"武器——{classWeapon.Annotation}。购买或制作它，在魔晶石" +
                                          $"镶嵌师处镶嵌 {classWeapon.MateriaCount} 颗魔晶石，然后交给 " +
                                          "盖罗尔特。打开 /relic 查看该步骤：其中的武器和魔晶石可点击搜索" +
                                          "已打开的市场布告板，还有前往利姆萨·罗敏萨 " +
                                          "布告板的传送按钮，以及用于该武器及其半成品的 Artisan 制作清单。");
                            return;
                        }

                        // A trial that is incomplete but GATED to a later sequence than the live one
                        // means the quest is sitting at a step the engine does not automate -- almost
                        // always a Gerolt turn-in / item delivery between trials (report the beastman
                        // hunt at seq 11, report the Hydra at 13, hand the weapon over at 14, deliver
                        // the primal drops at 18, or the oil at 19). Stop with that guidance rather than
                        // the generic "no objective" dump, and never run the later trial early.
                        var gatedNext = generated
                            .Where(o => !IsObjectiveComplete(o) && o.ActiveFromSequence > liveSeq)
                            .OrderBy(o => o.ActiveFromSequence)
                            .FirstOrDefault();
                        if (gatedNext != null)
                        {
                            StopWith($"初始古武（{RelicJobs.DisplayName(activeJob)}）：当前在序列 {liveSeq}，" +
                                          $"下一个自动化步骤（'{gatedNext.DisplayName}'）要到" +
                                          $"序列 {gatedNext.ActiveFromSequence} 才生效。请先推进任务——到 " +
                                          "林场水车 向 盖罗尔特 报告（或交付所需物品），然后 /relic start。" +
                                          "试炼之间的交接步骤尚未自动化。");
                            return;
                        }

                        // Expected end state: every combat/duty objective is done and only the
                        // un-automated tail remains (the oil purchase + final turn-in). Say that
                        // plainly instead of dumping the diagnostic.
                        if (generated.Count > 0 && generated.All(IsObjectiveComplete))
                        {
                            StopWith($"初始古武（{RelicJobs.DisplayName(activeJob)}）：所有可自动化的" +
                                          $"内容都已完成（序列 {liveSeq}，Relicable {ver}）。请按" +
                                          "任务日志收尾：从 奥里亚娜 " +
                                          "（丧灵钟）购买 拉札罕淬火油" +
                                          "（15 亚拉戈诗学神典石）并交给 " +
                                          "盖罗尔特。油的兑换和最终交付尚未自动化。");
                            return;
                        }

                        // Otherwise something is genuinely missing: dump every Relic objective for
                        // the job so the cause is visible (never generated, vs marked complete, vs
                        // filtered by sequence). The build version rules out a stale DLL; absent
                        // p06-p09 rows mean the trial duties did not resolve.
                        DebugLog.Warn($"On the base-relic quest for {RelicJobs.DisplayName(activeJob)} " +
                                      $"(sequence {liveSeq}); no selectable objective. Relicable {ver}; " +
                                      $"{relicForJob.Count} Relic objective(s) for this job:");
                        foreach (var o in relicForJob)
                            DebugLog.Warn($"  [{(IsObjectiveComplete(o) ? "done" : "open")}] {o.Id} " +
                                          $"activeAt={o.ActiveAtSequence} completeAt={o.CompleteAtSequence} " +
                                          $"oneTimeDuty={o.OneTimeDutyContentId}");
                        StopWith("如果日志中没有列出 p06-p09 的试炼条目，说明试炼副本未能解析" +
                                 "（名称/大小写）；否则它们被判定为已完成。请运行 /relic prereq。");
                        return;
                    }
                    pool = genPool;
                }
                }
            }
            // The book branch only owns selection when the equipped weapon is at least the 魂晶
            // tier: 黄道文书 books are 魂灵-stage work done ON an 魂晶 weapon. The
            // game keeps the LAST bought Relic Note active forever (it only changes on a G'Jusana
            // purchase), so a repeat relic still at the 天极 step carries the previous relic's
            // completed book -- that stale note must not capture the run and stop it ("Relic Note
            // 9 is complete but the weapon is still Relic"); the Atma-stage gate below owns the
            // pre-Atma weapon instead.
            else if (activeNote != 0 && (int)completedStage >= (int)RelicStage.Atma)
            {
                var book = advanced
                    .Where(o => RelicNoteBound(o.Completion.Kind) && o.Book == activeNote)
                    .ToList();
                if (book.Count > 0)
                {
                    pool = book;
                    // Mark that THIS Atma weapon is actively running its books, so when the run later
                    // reaches a complete last-book note, the no-next-book branch recognizes the books
                    // were just driven (stop for the manual Animus enhancement) rather than wrapping.
                    AnimusWrapWeaponId = GameState.EquippedRelicItemId();
                }
                else if ((int)completedStage >= (int)RelicStage.Animus)
                {
                    // The book's entries are all complete AND the equipped weapon proves Animus is
                    // done (an Animus weapon or later), so genuinely advance to the later stages.
                    DebugLog.Info($"Relic note {activeNote} has no incomplete entries; advancing past 魂灵");
                    pool = advanced.Where(o => o.Stage > RelicStage.Animus).ToList();
                }
                else
                {
                    // Fail-safe against a silently-skipped book slot. "No incomplete generated
                    // objective" only proves the book is done if the game's own RelicNote memory
                    // agrees. A slot Relicable could not generate (e.g. a dungeon whose TerritoryType
                    // did not resolve) is invisible to the pool yet still incomplete in memory, so
                    // buying the next book would just fail at G'Jusana ("the Relic Note did not
                    // advance"). Stop with the exact incomplete slots instead of that doomed purchase.
                    var incompleteSlots = GameState.IncompleteActiveBookSlots();
                    if (incompleteSlots.Count > 0)
                    {
                        var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                        StopWith($"黄道文书 {activeNote} 没有引擎可执行的目标，但游戏的" +
                                 $"书记忆仍显示未完成的槽位：{string.Join(", ", incompleteSlots)}。" +
                                 "这本书并未完成，因此还不能购买下一本。常见原因是 " +
                                 "Relicable 无法生成某个书槽位（某个副本的 TerritoryType 未能解析）；" +
                                 $"请更新 Relicable（{ver}），或在黄道文书 " +
                                 "书中手动清除这些槽位，然后 /relic start。");
                        return;
                    }

                    // The book is complete but the weapon is still pre-Animus (Atma), so more Trials
                    // of the Braves books remain for THIS relic. Auto-advance: buy the next book from
                    // G'Jusana in Mor Dhona (it becomes the active Relic Note on purchase), then keep
                    // filling it.
                    var (nextBook, _) = Data.AnimusBookData.NextBook(activeNote);
                    if (nextBook != 0 && Data.AnimusBookData.GJusanaNpcId != 0)
                    {
                        DebugLog.Info($"Relic Note {activeNote} finished; auto-buying the next book ({nextBook}) from G'Jusana.");
                        pool = new List<RelicObjective> { BuildBuyBookObjective(activeNote, nextBook) };
                        // This weapon is advancing through its books (see the fill case) -- so a later
                        // complete last-book note is "books done", not a fresh stale note to wrap.
                        AnimusWrapWeaponId = GameState.EquippedRelicItemId();
                    }
                    else
                    {
                        // No next book row: activeNote is the LAST book (9), complete. Two realities share
                        // this state: (a) a REPEAT relic's fresh Atma weapon inherited the PREVIOUS relic's
                        // stale note (the note never clears on its own) and must buy book 1 to start ITS
                        // own run; (b) this weapon just finished its own 9 books and the Atma -> Animus
                        // enhancement remains.
                        //
                        // ORDER BY THE COST OF BEING WRONG, because nothing in game memory separates them:
                        //
                        //   guess (b), wrong -> Jalzahn does not offer the enhancement, the flow fails,
                        //                       we learn it from the game and buy book 1. Cost: a teleport.
                        //   guess (a), wrong -> 500 poetics and all nine books again. Cost: hours.
                        //
                        // So (b) goes first, always, and the expensive one is only taken once the game
                        // ITSELF has told us the books are not done (_animusUpgradeRefusedWeaponId, set
                        // when the enhancement flow gives up on this weapon -- see RunStep).
                        //
                        // It used to be the other way round, keyed off the Animus stage quest ("you have
                        // finished 魂灵 before, so this note is a leftover"). That is not a
                        // discriminator at all: per AnimusUpgradeExecutor, quest 66972 completes EARLY in
                        // the stage rather than at the enhancement, so it reads true for anyone past
                        // their first book -- first relic included. It sent freshly-finished book runs
                        // back to G'Jusana to start over.
                        var equippedId = GameState.EquippedRelicItemId();
                        // The Animus prep UNEQUIPS the Atma weapon, so by the time we re-plan
                        // equippedId is the stand-in (e.g. 幻境利剑). The weapon that actually
                        // carries the completed books is AnimusWrapWeaponId (persisted when the
                        // book run finished); fall back to a held Atma relic, then equippedId.
                        var noteWeaponId = AnimusWrapWeaponId != 0 && GameState.IsRelicWeaponId(AnimusWrapWeaponId)
                            ? AnimusWrapWeaponId
                            : GameState.TryFindHeldRelic(
                                id => Data.RelicWeaponStages.StageOf(id) == RelicStage.Atma,
                                includeEquipped: true, out _, out _, out var heldAtma)
                                ? heldAtma
                                : equippedId;
                        var (firstBook, _) = Data.AnimusBookData.NextBook(0);
                        var refused = noteWeaponId != 0 && noteWeaponId == _animusUpgradeRefusedWeaponId;

                        if (refused && firstBook != 0 && Data.AnimusBookData.GJusanaNpcId != 0)
                        {
                            // Warn, not Info: this spends 500 poetics and restarts a nine-book grind, so
                            // it must be visible without the debug toggle -- but by now it is a
                            // CONCLUSION rather than a guess, because the enhancement was tried and the
                            // game declined it.
                            DebugLog.Warn($"加尔赞 would not enhance 魂晶 weapon {noteWeaponId}, so the complete note " +
                                          $"{activeNote} it carries belongs to a PREVIOUS relic. Starting this weapon's " +
                                          "own 黄道文书 run (buy book 1) from G'Jusana.");
                            pool = new List<RelicObjective> { BuildBuyBookObjective(activeNote, firstBook) };
                        }
                        else
                        {
                            // The last book is complete on an Atma weapon and the game has not told us
                            // otherwise, so the remaining Animus work is the Atma -> Animus enhancement at
                            // Jalzahn ("Relic Weapon 魂晶 Enhancement"). AnimusUpgradeExecutor unequips the
                            // Atma weapon (it must be unequipped to list in the turn-in menu; the same job is
                            // kept), drives the menu, and re-equips the resulting Animus weapon. Selected
                            // explicitly (not via the normal pool) because a stale complete note leaves the
                            // book-1..8 objectives reading incomplete against it, which would otherwise
                            // capture selection.
                            var upgrade = _objectives.FirstOrDefault(o =>
                                o.Completion.Kind == CompletionKind.AnimusUpgraded && !IsObjectiveComplete(o));
                            if (upgrade != null)
                            {
                                _animusUpgradeTriedWeaponId = noteWeaponId;
                                DebugLog.Info($"Relic Note {activeNote} (the last book) is complete on 魂晶 weapon " +
                                              $"{noteWeaponId}; running the 魂晶 -> 魂灵 enhancement at 加尔赞. " +
                                              (AnimusWrapWeaponId == noteWeaponId && noteWeaponId != 0
                                                  ? "这些书属于当前武器。"
                                                  : "没有记录表明当前武器推进过这些书；如果加尔赞 " +
                                                    "拒绝，它们属于上一把古武，会改为购买第一卷。"));
                                pool = new List<RelicObjective> { upgrade };
                            }
                            else
                            {
                                StopWith($"黄道文书 {activeNote}（最后一本）已完成，但魂灵强化" +
                                              "目标未加载（请运行 /relic reload）。请手动在 加尔赞 " +
                                              "（秋瓜浮村, 黑衣森林北部林区）完成「魂晶强化」，" +
                                              "然后 /relic start。");
                                return;
                            }
                        }
                    }
                }
            }
            else if (completedStage == RelicStage.Atma && activeNote == 0)
            {
                // First weapon ever: one-time intro quest "黄道文书" (66972: Jalzahn -> Rowena -> G'Jusana)
                // must be completed before G'Jusana sells Trials of the Braves books.
                if (!GameState.IsQuestComplete(66972u))
                {
                    DebugLog.Info("首次进入魂灵阶段：自动完成一次性开启任务「黄道文书」（66972）。");
                    pool = new List<RelicObjective>
                    {
                        BuildStageQuestObjective(RelicStage.Animus, 66972u, "黄道文书"),
                    };
                }
                else
                {
                    // Atma weapon equipped and 66972 complete, no book yet -> auto-buy the FIRST book from G'Jusana.
                    var (firstBook, _) = Data.AnimusBookData.NextBook(0);
                    if (firstBook != 0 && Data.AnimusBookData.GJusanaNpcId != 0)
                    {
                        DebugLog.Info("魂晶 weapon equipped, no book yet: auto-buying the first 黄道文书 book from G'Jusana (摩杜纳).");
                        pool = new List<RelicObjective> { BuildBuyBookObjective(0, firstBook) };
                        AnimusWrapWeaponId = GameState.EquippedRelicItemId();
                    }
                    else
                    {
                        StopWith("已装备魂晶武器：请从 摩杜纳 " +
                                      "的古·茱萨娜购买第一本黄道文书并装备，然后 /relic start。" +
                                      "（自动购买无法解析古·茱萨娜或第一本书的行。）");
                        return;
                    }
                }
            }

            // Novus stage first-weapon intro quests: before Alexandrite/Sphere Scroll work can start on
            // the very first relic, complete "天球的光芒" (66998: Jalzahn -> Rowena -> Hubairtin) and
            // advance "新星璀璨" (67000: Hubairtin -> Jalzahn) to seq 255.
            // Note: when completedStage == RelicStage.Animus, `advanced` already excludes Animus books
            // (o.Stage > Animus), so the book branch above only advances to post-Animus work; guarding
            // with !ShouldWorkBaseRelic() ensures this also never overrides an active base-relic quest.
            if (completedStage == RelicStage.Animus && !BaseRelicState.ShouldWorkBaseRelic())
            {
                if (!GameState.IsQuestComplete(66998u))
                {
                    DebugLog.Info("首次进入新星阶段：自动完成一次性开启任务「天球的光芒」（66998）。");
                    pool = new List<RelicObjective>
                    {
                        BuildStageQuestObjective(RelicStage.Novus, 66998u, "天球的光芒"),
                    };
                }
                else if (!GameState.IsQuestComplete(67000u) && GameState.QuestSequence(67000u) < 255)
                {
                    DebugLog.Info("首次进入新星阶段：自动推进任务「新星璀璨」（67000）至天球书卷注入阶段。");
                    pool = new List<RelicObjective>
                    {
                        BuildStageQuestObjective(RelicStage.Novus, 67000u, "新星璀璨", stopAtSequence: 255),
                    };
                }
            }

            // Atma-stage gate: a Relic-tier weapon past its base quest is a Zenith (or a bare
            // relic awaiting the Furnace), and the ONLY valid work is the Atma stage -- the
            // 12-zone atma FATE farm, then the Zenith -> Atma enhancement at Jalzahn. Without
            // this bound the pool would fall through to the re-armable later stages (the Novus
            // Alexandrite farm never reads complete), the mirror of the Braves gate below. The
            // atma-upgrade objective sorts after the farms (KindPriority), and only becomes
            // selectable once every farm objective's atma is held (all 12), so the order is
            // farm -> upgrade without an explicit count check here. Under the CBT backend the
            // per-tick delegation guard still parks the engine while CBT farms; at 12/12 that
            // delegation ends and this gate hands the upgrade objective to the engine.
            if (completedStage == RelicStage.Relic && !BaseRelicState.ShouldWorkBaseRelic())
            {
                // Zenith gate: the equipped weapon is a finished bare base relic, so the ONLY valid
                // work is its Furnace trade -- and that is automated now (buy the Thavnairian Mist
                // at Auriana if it is not already held, then trade at the Furnace beside Gerolt),
                // so select that objective rather than stopping with guidance. It is authored at
                // the Atma stage because Auto filters the pool to stages ABOVE the completed one
                // and a bare base relic already reads RelicStage.Relic; its ZenithTraded priority
                // sorts it ahead of the 12 atma farms, which cannot progress until it is done.
                if (BaseRelicState.EquippedNeedsZenith() || GameState.ActiveJobHasBareBaseRelic())
                {
                    var zenith = pool.FirstOrDefault(o => o.Completion.Kind == CompletionKind.ZenithTraded);
                    if (zenith != null)
                    {
                        pool = new List<RelicObjective> { zenith };
                    }
                    else
                    {
                        StopWith("初始古武已完成，但武器尚未全部升级为天极，" +
                                      "且天极升级目标无法加载（请运行 /relic reload）。请" +
                                      "在 盖罗尔特 旁的冶炼炉（林场水车, 黑衣森林北部林区）用它 + 3 个" +
                                      "萨维奈灵药进行兑换——参见主窗口的天极指引——然后 /relic start。");
                        return;
                    }
                }
                else if (!GameState.IsQuestComplete(66971u))
                {
                    // First weapon ever: one-time Atma intro quest "寻找英雄的武器" (66971: Gerolt -> Jalzahn)
                    // must be completed before Atmas can drop from FATEs or Jalzahn offers Atma enhancement.
                    DebugLog.Info("首次进入魂晶阶段：自动完成一次性开启任务「寻找英雄的武器」（66971）。");
                    pool = new List<RelicObjective>
                    {
                        BuildStageQuestObjective(RelicStage.Atma, 66971u, "寻找英雄的武器"),
                    };
                }
                else
                {
                    // Zenith already done: the normal Atma-stage work (the 12-zone FATE farm, then
                    // the Zenith -> Atma enhancement at Jalzahn). The zenith-upgrade objective is
                    // dropped here so a completed trade cannot re-select it.
                    var atmaPool = pool
                        .Where(o => o.Stage == RelicStage.Atma && o.Completion.Kind != CompletionKind.ZenithTraded)
                        .ToList();
                    if (atmaPool.Count > 0)
                    {
                        pool = atmaPool;
                    }
                    else
                    {
                        StopWith("已装备魂晶，但没有可加载的魂晶阶段目标（atma 刷取/升级" +
                                      "数据文件缺失？）。请运行 /relic reload，或刷取 12 个魂晶并手动在 " +
                                      "加尔赞（林场水车）完成 'Relic Weapon 天极 Enhancement'。");
                        return;
                    }
                }
            }

            // Braves (il125) gate: the Nexus -> Zodiac Braves upgrade ("Wherefore Art Thou,
            // Zodiac" plus its four quests and a second set of Trials of the Braves books)
            // is a manual stage this engine does not yet automate. A player whose equipped
            // weapon proves Nexus complete but not Braves (no il125 weapon) therefore has no
            // automated work -- stop with guidance rather than fall through to the Zeta
            // (Mahatma) farm, which cannot progress without the il125 weapon. The
            // pool.Any(Braves) check makes this self-disable once Braves objectives exist.
            // Braves (il125): run the dungeons the accepted material quest(s) are CURRENTLY requesting
            // (each Braves objective is tagged with its quest and the step[s] that request its drop). The
            // four quests can be active at once and done in any order, so eligibility is per-objective
            // (IsBravesDungeonEligible), not a single active quest. Otherwise stop with guidance. The
            // dungeons run via AutoDuty and complete when their drop (a Key Item) is in the bag.
            if (completedStage == RelicStage.Nexus)
            {
                // First weapon ever: the umbrella quest "踏上黄道的征途" (65892: Jalzahn -> Gerolt -> Jalzahn)
                // MUST BE COMPLETED before the four repeatable material quests are offered.
                if (!BravesStageSatisfied() && !GameState.IsQuestComplete(65892u))
                {
                    DebugLog.Info("黄道阶段：自动完成一次性开启任务「踏上黄道的征途」（65892）。");
                    pool = new List<RelicObjective>
                    {
                        BuildStageQuestObjective(RelicStage.Braves, 65892u, Data.BravesData.QuestZodiac),
                    };
                }
                // All four material quest rewards are banked in bags -> run the stage finisher!
                // First weapon ever: complete Gerolt's one-time quest "大器晚成" (65897).
                // Repeat weapons: use Jalzahn's "再铸“黄道武器”" enhancement.
                else if (!BravesStageSatisfied() && AllBravesQuestsDelivered())
                {
                    if (!GameState.IsQuestComplete(65897u))
                    {
                        DebugLog.Info("黄道：4 项材料任务奖励已齐备，首次黄道武器自动执行「大器晚成」（65897，盖罗尔特）。");
                        pool = new List<RelicObjective>
                        {
                            BuildStageQuestObjective(RelicStage.Braves, 65897u, "大器晚成", unequipStage: RelicStage.Nexus),
                        };
                    }
                    else
                    {
                        DebugLog.Info("黄道：4 项材料任务奖励已齐备，重复武器自动前往加尔赞「再铸“黄道武器”」。");
                        pool = new List<RelicObjective> { BuildBravesUpgradeObjective() };
                    }
                }
                // Take EVERY outstanding stage quest before touching a dungeon.
                else if (TrySelectBravesAccept() is { } accept)
                {
                    DebugLog.Info($"黄道: {accept.DisplayName}.");
                    pool = new List<RelicObjective> { accept };
                }
                else if (TrySelectBravesFetch() is { } fetch)
                {
                    // Pull the quest materials you already own off your retainers before the dungeons,
                    // so the report step is not reached only to stop on items that were parked all along.
                    DebugLog.Info($"黄道: {fetch.DisplayName}.");
                    pool = new List<RelicObjective> { fetch };
                }
                else
                {
                    var bravesPool = pool
                        .Where(o => o.Stage == RelicStage.Braves && IsBravesDungeonEligible(o))
                        .ToList();
                    if (bravesPool.Count > 0)
                    {
                        pool = bravesPool;
                    }
                    else if (TrySelectBravesReport() is { } report)
                    {
                        // No dungeon eligible, but a quest has obtained a batch and is waiting for the
                        // NPC report/turn-in -> do that (teleport, interact, hand over) to advance it.
                        DebugLog.Info($"黄道: no dungeon requested; {report.DisplayName}.");
                        pool = new List<RelicObjective> { report };
                    }
                    else
                    {
                        StopWith(BravesStageSatisfied()
                            ? BravesStageDoneGuidance()
                            : AllBravesQuestsDelivered()
                            ? BravesFinisherGuidance
                            : AnyBravesMaterialQuestAccepted()
                            ? "黄道：你已接受的材料任务目前都没有在请求副本物品" +
                              "——当前步骤的掉落已取得，或下一批尚未请求。" +
                              "请收集商店/制作物品并交付你手上的东西；当" +
                              "任务要求下一批副本物品时，引擎会继续。" + BravesReportGuidance() + BravesAcceptBlockedGuidance()
                                                                        + SkippedStepGuidance()
                            : "黄道已完成，但无法自动接受任何黄道任务。请从 加尔赞（林场水车, 黑衣森林北部林区）接取 " +
                              $"'{Data.BravesData.QuestZodiac}'，然后是四个" +
                              "材料任务（滴水之恩、挑战未知的工匠、激情与梦想、慈母手中物" +
                              "——四个可以同时进行），引擎会执行当前被请求的任何副本。" + BravesAcceptBlockedGuidance() + SkippedStepGuidance());
                        return;
                    }
                }
            }

            // Zeta (il135) stage gate:
            //   1. First weapon ever: complete "力量觉醒" (66096: Jalzahn -> Remon) before Mahatma farming.
            //   2. Once all 12 Mahatma are charged: automatically perform "让“黄道武器”觉醒" at Jalzahn!
            if (completedStage == RelicStage.Braves)
            {
                if (!GameState.IsQuestComplete(66096u))
                {
                    DebugLog.Info("首次进入究极（本我）阶段：自动完成一次性开启任务「力量觉醒」（66096）。");
                    pool = new List<RelicObjective>
                    {
                        BuildStageQuestObjective(RelicStage.Zeta, 66096u, "力量觉醒"),
                    };
                }
                else if (GameState.IsZetaFarmComplete())
                {
                    DebugLog.Info("究极：12 个圣魂均已充满，自动前往加尔赞「让“黄道武器”觉醒」。");
                    pool = new List<RelicObjective> { BuildZetaUpgradeObjective() };
                }
            }
        }

        // Braves (il125) safety net: only run a dungeon whose OWN material quest is accepted AND is
        // currently requesting the drop, regardless of how 'pool' was built above. The Auto/Nexus gate
        // already applies this, but the Manual branch (pinned to Braves) and an Auto path that skipped
        // the gate (no recognized relic equipped) would otherwise leave all 16 dungeons across all four
        // quests eligible -- the "random dungeons not in any quest" symptom. Per-objective, so the four
        // quests can be worked simultaneously.
        //
        // ENTRY IS GATED ON HOLDING THE END ITEM, not on the pool. The old test -- "does the pool
        // contain a quest-tagged 黄道 objective?" -- was documented as a no-op for every other
        // stage, and that was simply false. Pool membership only means INCOMPLETE, and a Braves
        // dungeon objective completes on KeyItemCount: the drop being absent from your key items.
        // That is true for everyone who has not reached the stage, and true again afterwards because
        // the turn-in consumes the drops. So all 16 objectives sat in the pool for an Animus- or
        // Novus-tier weapon, this block ran, and TrySelectBravesAccept sent the run off to accept
        // Braves quests two stages early -- or, on a first relic, burned four cross-zone trips per
        // Start on quests the giver cannot offer. Asking whether the stage's OUTPUT already exists
        // answers both: it is the one signal neither the repeatable quests nor the consumed
        // materials can give.
        if (BravesStageWanted(pool))
        {
            // Outstanding stage quests come first here too (the Auto/Nexus gate above already did this;
            // this covers Manual pinned to Braves and an Auto path that skipped the gate). Without it a
            // dungeon that became eligible from the FIRST accepted quest preempts the rest forever.
            if (TrySelectBravesAccept() is { } pending)
            {
                DebugLog.Info($"黄道: {pending.DisplayName}.");
                pool = new List<RelicObjective> { pending };
            }
            else if (TrySelectBravesFetch() is { } pendingFetch)
            {
                DebugLog.Info($"黄道: {pendingFetch.DisplayName}.");
                pool = new List<RelicObjective> { pendingFetch };
            }
            else
            {
                var bravesFiltered = pool
                    .Where(o => o.Stage != RelicStage.Braves || IsBravesDungeonEligible(o))
                    .ToList();
                if (bravesFiltered.Count == 0)
                {
                    // No dungeon eligible -> a delivery is due; report/turn in (mirrors the Auto/Nexus
                    // gate above so Manual-pinned-to-Braves, and an Auto path that skipped that gate, also
                    // hand over the vendor/crafted/drop batch instead of stopping with the items in hand).
                    if (TrySelectBravesReport() is { } report)
                    {
                        DebugLog.Info($"黄道: no dungeon requested; {report.DisplayName}.");
                        pool = new List<RelicObjective> { report };
                    }
                    else
                    {
                        StopWith(BravesStageSatisfied()
                            ? BravesStageDoneGuidance()
                            : AllBravesQuestsDelivered()
                            ? BravesFinisherGuidance
                            : AnyBravesMaterialQuestAccepted()
                            ? "黄道：你已接受的材料任务目前都没有在请求副本物品" +
                              "（当前步骤的掉落已取得，或下一批尚未请求）。" +
                              "请交付你手上的东西；当任务要求下一批副本物品时，引擎会继续。" +
                              BravesReportGuidance() + BravesAcceptBlockedGuidance() + SkippedStepGuidance()
                            : "黄道：无法自动接受任何阶段任务。请从 加尔赞（林场水车, 黑衣森林北部林区）接取 " +
                              $"'{Data.BravesData.QuestZodiac}'，然后是四个" +
                              "材料任务，引擎会执行当前被请求的任何副本。" +
                              BravesAcceptBlockedGuidance() + SkippedStepGuidance());
                        return;
                    }
                }
                else
                {
                    pool = bravesFiltered;
                }
            }
        }

        // Diagnostic: show what the engine considers incomplete for the active book,
        // so a "why is it doing the FATE" can be traced (e.g. monster slots reading
        // as already complete).
        if (DebugLog.On)
        {
            var counts = string.Join(", ", pool
                .GroupBy(o => o.Completion.Kind)
                .Select(g => $"{g.Key}={g.Count()}"));
            DebugLog.Info($"SelectObjective: activeNote={activeNote}, totalObjectives={_objectives.Count}, incomplete[{counts}]");
        }

        // Manual book work: drop the kinds the user has unticked. Applied to book slots ONLY --
        // every other objective (upgrades, the atma farm, gauge farms, the base relic) is not a
        // "kind" the user is choosing between, and unticking Dungeons must not strand the run by
        // also hiding, say, the Jalzahn enhancement. If the filter would empty the pool the run
        // would just stop with no explanation, so it is reported and skipped instead.
        pool = ApplyBookKindFilter(pool);

        // "Run next": a slot the user clicked in the main window jumps the queue once. Checked
        // before the opportunistic FATE grab, because an explicit click should beat a heuristic.
        if (TakeForcedObjective(pool) is { } forced)
        {
            if (!EquippedRelicOk(forced, activeNote))
                return; // guard stopped the run with guidance
            _objective = forced;
            _ctx.CurrentObjective = forced;
            _stepIndex = 0;
            DebugLog.Info($"Objective selected (Run next, user-picked): {forced.Stage} '{forced.DisplayName}'");
            BeginStep();
            _state = State.RunStep;
            return;
        }

        // Opportunistic co-located FATE: if a book FATE is up right now in the zone we are standing
        // in -- or in a zone where we also have enemy work -- do it NOW rather than deferring it to
        // last. One teleport covers both, and the FATE will not be up later. Overrides the
        // FATE-last ordering below.
        if (FindCoLocatedActiveFate(pool) is { } coFate)
        {
            if (!EquippedRelicOk(coFate, activeNote))
                return; // guard stopped the run with guidance
            _objective = coFate;
            _ctx.CurrentObjective = coFate;
            _stepIndex = 0;
            DebugLog.Info($"Objective selected (co-located FATE, saves a teleport): {coFate.Stage} '{coFate.DisplayName}'");
            BeginStep();
            _state = State.RunStep;
            return;
        }

        // Cross-world book FATE scanning: when ONLY book FATE slots remain and every one of them has
        // already been checked on this world without spawning, hop to another same-DC public world
        // via Lifestream instead of idling here. Returns true when a hop was started, in which case
        // the controller must not select an objective this tick.
        if (TryStartBookFateWorldHop())
            return;

        // Authored Atma/Books run order: enemies, then leves, then dungeons, then FATEs.
        // FATEs are gated on the FATE actually being active, so they go last (both here
        // and across books), then by slot.
        _objective = pool
            // FATE book slots are gated on the FATE actually being active, so they are the
            // lowest priority: do every other kind of book work first (across all books)
            // and only fall to FATEs when nothing else remains. Without this a book's FATE
            // could be selected while its FATE is inactive, stranding the run waiting at
            // the FATE instead of doing an available enemy or leve.
            .OrderBy(o => o.Completion.Kind == CompletionKind.FateSlot ? 1 : 0)
            .ThenBy(o => (int)o.Stage)
            .ThenBy(o => o.Book)
            .ThenBy(o => KindPriority(o.Completion.Kind))
            // Round-robin among a book's FATEs: the least-recently-tried FATE goes first
            // so rotating off a dead FATE picks a different one. Non-FATE objectives are
            // never stamped, so this is a no-op (0) for them and does not disturb their
            // enemy/leve/dungeon order above.
            .ThenBy(o => o.Completion.Kind == CompletionKind.FateSlot
                ? _fateCheckedTick.GetValueOrDefault(o.Id, 0L) : 0L)
            .ThenBy(o => o.Completion.Slot)
            .ThenBy(o => o.Id, StringComparer.Ordinal) // deterministic among equal-rank objectives
            .FirstOrDefault();

        if (_objective == null)
        {
            // Nothing left: the relic line is finished.
            Stop();
            return;
        }

        // Equipped-relic guard: a relic-note objective only progresses with its
        // matching weapon equipped, so refuse to grind uselessly.
        if (!EquippedRelicOk(_objective, activeNote))
            return;

        _ctx.CurrentObjective = _objective;
        _stepIndex = 0;
        DebugLog.Info($"Objective selected: {_objective.Stage} '{_objective.DisplayName}' ({_objective.Steps.Count} steps)");
        BeginStep();
        _state = State.RunStep;
    }

    // Manual duty override. When the player is standing inside a duty instance, check whether
    // that exact zone is the target of an incomplete relic objective's EnterDuty step (a book
    // dungeon, a base-relic trial, or a Braves dungeon -- everything that hands a specific
    // TerritoryType to AutoDuty). If so, select and run it now, out of the normal order, so a
    // manually-queued relic dungeon is verified and cleared "like usual". The gauge farms carry
    // TerritoryType 0 on their step (the farm zone comes from config), so they never match here.
    //
    // Returns true when it handled selection (either started the objective, or the equipped-relic
    // guard stopped the run with guidance) -- the caller then returns without normal selection.
    // Returns false only when the current zone is not a relic duty we know, so the normal
    // stage/sequence selection runs as before (including when not in a duty at all).
    private bool TrySelectCurrentDutyObjective()
    {
        if (!InInstance())
            return false;

        var territory = (uint)Plugin.ClientState.TerritoryType;
        if (territory == 0)
            return false;

        var candidates = _objectives
            .Where(o => !IsObjectiveComplete(o)
                        && o.Steps.Any(s => s.Type == StepType.EnterDuty && s.TerritoryType == territory))
            .ToList();
        if (candidates.Count == 0)
        {
            // We ARE inside a duty, but no incomplete relic objective targets this exact zone.
            // Log the live territory against every known duty objective's territory so a
            // mismatch (the generator normalised to a different instance id, or the slot already
            // reads complete) is visible, then fall through to normal selection.
            if (DebugLog.On)
            {
                var known = string.Join(", ", _objectives
                    .SelectMany(o => o.Steps
                        .Where(s => s.Type == StepType.EnterDuty && s.TerritoryType != 0)
                        .Select(s => $"{o.DisplayName}->T{s.TerritoryType}{(IsObjectiveComplete(o) ? "(done)" : "")}")));
                DebugLog.Info($"Manual duty override: inside duty TerritoryType {territory}, but no incomplete " +
                              $"relic-duty objective targets it. Known duty objectives: [{known}]");
            }
            return false; // not a relic duty we have an objective for -> fall through to normal selection
        }

        // A dungeon can appear in more than one book's slots; prefer the objective for the
        // currently-equipped book so the credit lands, else take the first match.
        var activeNote = GameState.ActiveRelicNoteId();
        var match = candidates.FirstOrDefault(o => activeNote != 0 && o.Book == activeNote)
                    ?? candidates[0];

        // The book-dungeon / trial credit still needs the matching relic equipped; keep the guard
        // (it stops with actionable guidance when the wrong or no relic is equipped).
        if (!EquippedRelicOk(match, activeNote))
            return true; // guard already stopped the run; do not fall through to normal selection

        _objective = match;
        _ctx.CurrentObjective = match;
        _stepIndex = 0;
        DebugLog.Info($"Manual duty override: inside TerritoryType {territory}; running relic duty '{match.DisplayName}' out of order.");
        BeginStep();
        _state = State.RunStep;
        return true;
    }

    // In an instanced duty (any of the three bound-by-duty flags AutoDuty/EnterDuty also check).
    private static bool InInstance()
        => Plugin.Condition[ConditionFlag.BoundByDuty]
           || Plugin.Condition[ConditionFlag.BoundByDuty56]
           || Plugin.Condition[ConditionFlag.BoundByDuty95];

    private static bool RelicNoteBound(CompletionKind kind)
        => kind is CompletionKind.MonsterSlot or CompletionKind.DungeonSlot
            or CompletionKind.FateSlot or CompletionKind.LeveSlot;

    // A Braves dungeon objective is eligible when its OWN material quest is accepted AND that quest is
    // currently requesting this drop. The four material quests can be active SIMULTANEOUSLY and done in
    // ANY ORDER (per the FFXIV wiki), so eligibility is keyed per-objective on its BravesQuest -- not on
    // a single "the active quest" -- letting the engine run whichever dungeons are requested across every
    // accepted quest. The material quests batch their dungeon items across turn-in steps, so a drop only
    // drops while its quest sits at its step; ActiveAtQuestSequences holds those step(s). Empty until
    // calibrated (/relic bravesseq): then "accepted" alone gates it (the pre-calibration behaviour). A
    // non-Braves / untagged objective is unaffected (returns true).
    private static bool IsBravesDungeonEligible(RelicObjective o)
    {
        if (o.Stage != RelicStage.Braves || string.IsNullOrEmpty(o.BravesQuest))
            return true;
        // Accepting a quest is not dungeon work -- it runs precisely BECAUSE the quest is not accepted
        // yet, so the accepted-and-requesting test below would filter out the one objective that fixes
        // that. (This filter is a safety net against running dungeons no quest asked for; an accept
        // trip is neither a dungeon nor unrequested.)
        if (o.Completion.Kind == CompletionKind.BravesQuestAccepted)
            return true;
        // The quest is already delivered for this weapon (reward item banked): none of its dungeons
        // are wanted, even if the quest sits accepted again at a matching sequence. Without this a
        // re-accepted 'Method in His Malice' (whose first drop is requested at sequence 1, i.e.
        // straight from the accept) would send the run back through The Wanderer's Palace for a
        // quest that has nothing left to gain from it.
        if (Data.BravesData.QuestDelivered(o.BravesQuest))
            return false;
        var seq = GameState.QuestSequence(Data.BravesData.MaterialQuestId(o.BravesQuest));
        if (seq <= 0)
            return false; // this drop's material quest is not accepted
        return o.ActiveAtQuestSequences.Count == 0 || o.ActiveAtQuestSequences.Contains(seq);
    }

    // Should the Braves stage be offered work at all?
    //
    // Two questions, in this order:
    //   1. Is there Braves work in the pool to gate? (cheap; keeps this a no-op for other stages)
    //   2. Do we already HOLD the stage's end item, RelicTargetCount times over?
    //
    // (2) is the one that stops the run re-accepting a quest it just finished. It is deliberately a
    // question about the weapon and not about the quests, because the four material quests are
    // repeatable -- a finished one reports sequence 0, indistinguishable from never having taken it
    // -- and the materials are consumed at turn-in, so neither can testify that the stage is done.
    // A Braves (or Zeta) weapon in hand can, and it survives a plugin reload, a relog, and a job
    // change, which an in-memory latch would not.
    //
    // RepeatCompletedStages turns the count off for players deliberately building another, and is
    // also the way out if the count cannot see a finished weapon (parked in a retainer or the
    // glamour dresser rather than the bags/armoury).
    private bool BravesStageWanted(IReadOnlyList<RelicObjective> pool)
        => pool.Any(o => o.Stage == RelicStage.Braves && !string.IsNullOrEmpty(o.BravesQuest))
           && BravesStageReached()
           && !BravesStageSatisfied();

    // Has the weapon actually got AS FAR AS the Braves upgrade?
    //
    // Neither of the other two gates asks this, and between them they leave a hole that swallows
    // four whole stages. Pool membership only means INCOMPLETE, and a Braves dungeon objective is
    // incomplete whenever its drop is absent from your key items -- true for everyone below the
    // stage. BravesStageSatisfied then asks whether the stage's END ITEM exists, but that is a
    // count across every weapon you OWN, which is the wrong question for someone building a
    // SECOND relic: with one finished Zodiac Braves (or Zeta) weapon and "Relics to build" at 2,
    // held(1) < target(2), so it answers "not satisfied" at every stage of the new weapon.
    //
    // Both being true at Atma, this block took the pool over and ran Braves dungeons -- and
    // because it REPLACES the pool rather than adding to it, Atma, Animus, Novus and Nexus were
    // skipped outright. Reported live: a Summoner on Atma sent repeatedly through the Tam-Tara
    // Deepcroft (a drop for 'A Treasured Mother', a quest four stages ahead of the weapon).
    //
    // The EQUIPPED weapon is the authority here, deliberately, and not the held count the
    // end-item test uses: the Nexus -> Braves upgrade operates on the weapon in your hands, while
    // a held count sees the finished relic parked in the armoury and concludes the wrong thing.
    private bool BravesStageReached()
    {
        // Manual mode is an explicit instruction to work a stage -- revisiting one is the entire
        // point of it -- so it is honoured rather than second-guessed.
        if (_ctx.Config.StageMode == StageSelectionMode.Manual)
            return _ctx.Config.ManualStage == RelicStage.Braves;

        var equipped = Steps.RelicStageMemo.EffectiveEquippedStage();
        // Nothing recognizable in hand is the case this whole block exists to cover, so it stays
        // permissive there rather than stranding a player whose relic is briefly off (a Jalzahn
        // trade already keeps its tier alive through RelicStageMemo, so this really does mean
        // "no relic at all").
        return equipped == RelicStage.None || equipped >= RelicStage.Nexus;
    }

    // The end-item test on its own. Every path that could start Braves work asks this -- the entry
    // gate above AND TrySelectBravesAccept/TrySelectBravesFetch/TrySelectBravesReport -- because the
    // Nexus branch reaches those directly, and a guard on one route only is how the re-accept
    // survived in the first place (and, later, how a finished stage kept reporting its leftovers).
    private bool BravesStageSatisfied()
    {
        if (_ctx.Config.RepeatCompletedStages)
            return false;

        // The weapon IN YOUR HANDS still needs this stage -> it is not satisfied, whatever the held
        // count says.
        //
        // These are two different questions and the count only answers one of them. "Do I hold N
        // finished relics?" answers "should I START another relic?", which is exactly what
        // RelicTargetCount is for. It cannot answer "is the one I am building finished?" -- and
        // conflating them shut the whole stage down MID-BUILD for a player whose first relic was
        // already parked in the armoury: equipped Nexus weapon, one finished relic held, target 1, so
        // every Braves path declined work and the run stopped to ask for a setting change. An
        // automation that needs a setting changed to carry on is an automation that stopped.
        //
        // This is the same authority the stage's entry gate already uses (see BravesStageReached):
        // the equipped weapon says where THIS weapon is, while a held count sees a finished relic in
        // the armoury and concludes the wrong thing about the one being built. Nothing equipped falls
        // through to the count, which is the right answer there -- there is no weapon to speak for.
        var equipped = Steps.RelicStageMemo.EffectiveEquippedStage();
        if (equipped != RelicStage.None && equipped < RelicStage.Braves)
            return false;

        var target = Math.Max(1, _ctx.Config.RelicTargetCount);
        var held = GameState.HeldRelicCountAtOrAbove(RelicStage.Braves);
        if (held < target)
            return false;

        // Edge-triggered: this is reached on every selection pass once the stage is done, and an
        // unconditional line here would fill the log with the same sentence forever.
        if (!_bravesDoneLogged)
        {
            _bravesDoneLogged = true;
            DebugLog.Info($"黄道: {held} finished relic weapon(s) held, the target is {target}, and no " +
                          "equipped weapon still needs the stage; its quests are done and will not be taken " +
                          "again. Equip a relic below 黄道 to keep building it, or raise 'Relics to build' " +
                          "/ tick 'Repeat completed stages' to run it again.");
        }
        return true;
    }

    private bool _bravesDoneLogged;

    // The stage is finished by the held-count rule, so every Braves path declines work. Say exactly
    // that, with the setting that re-opens it. The alternatives ("no dungeon item is being requested",
    // "turn in what you have") describe a stage that is still running and send you hunting for
    // materials you do not need -- and a leftover quest sitting in the journal is named here, because
    // the journal showing 'A Ponze of Flesh' at step 1 while the engine refuses to touch it is exactly
    // what makes a finished stage look broken.
    private string BravesStageDoneGuidance()
    {
        var target = Math.Max(1, _ctx.Config.RelicTargetCount);
        var held = GameState.HeldRelicCountAtOrAbove(RelicStage.Braves);
        var sb = new System.Text.StringBuilder(
            $"黄道：你持有 {held} 把已完成的古武武器，「要制作的古武数量」为 {target}，而你" +
            "装备的武器都不再需要此阶段——所以其任务已完成，Relicable 不会再执行" +
            "它们，包括交付仍留在任务日志中的副本。请装备你想" +
            "推进到黄道的武器（任何低于 il125 武器的古武都会自动重新开放此阶段），或在设置中提高 " +
            "「要制作的古武数量」/ 勾选「重复已完成阶段」，然后 /relic start。");
        foreach (var name in Data.BravesData.MaterialQuests)
        {
            var seq = GameState.QuestSequence(Data.BravesData.MaterialQuestId(name));
            if (seq > 0)
                sb.Append($"\n'{name}' 仍处于已接受状态（步骤 {seq}），作为已完成武器的遗留" +
                          "任务被忽略——其奖励已被「大器晚成」消耗，因此" +
                          "无法交付任何东西。如果不想保留，可在任务日志中放弃它。");
        }
        return sb.ToString();
    }

    // True when at least one Braves material quest is currently accepted (drives the guidance wording:
    // "accept a quest" vs "turn in what you have and the next dungeon step will open").
    private static bool AnyBravesMaterialQuestAccepted()
    {
        foreach (var name in Data.BravesData.MaterialQuests)
            if (GameState.QuestSequence(Data.BravesData.MaterialQuestId(name)) > 0)
                return true;
        return false;
    }

    // All four rewards banked -> the only stage work left is the finisher, which is not automated;
    // the stop must say exactly that instead of "gather materials" for quests that are finished.
    private static bool AllBravesQuestsDelivered()
    {
        foreach (var name in Data.BravesData.MaterialQuests)
            if (!Data.BravesData.QuestDelivered(name))
                return false;
        return true;
    }

    // The stop guidance for a stage whose four material quests are all delivered. Gerolt's spot is
    // the authored '大器晚成' bookend (ENpc 1003075, Hyrstmill -- see
    // tools/generated/questpaths_stages/361_大器晚成.json).
    private const string BravesFinisherGuidance =
        "黄道：这把武器的四个材料任务都已交付——«星天文书»、" +
        "黄道物质、黄道书卷和无瑕的星光变石已在你的背包中。请在 盖罗尔特（林场水车, 黑衣森林北部林区）完成「大器晚成」" +
        "以获得黄道武器（重复制作的武器改用加尔赞的「再铸“黄道武器”」），然后 /relic start。";

    // "Who / where to report to" for each accepted material quest, appended to the "no dungeon
    // requested" guidance so the player knows exactly which NPC advances/turns in each quest (its
    // batch is done or the next batch needs its non-dungeon items first). Empty when none accepted.
    private string BravesReportGuidance()
    {
        var parts = new List<string>();
        foreach (var name in Data.BravesData.MaterialQuests)
        {
            var seq = GameState.QuestSequence(Data.BravesData.MaterialQuestId(name));
            if (seq <= 0)
                continue; // only quests currently accepted
            if (Data.BravesData.QuestDelivered(name))
                continue; // delivered for this weapon; only a stray accepted copy remains
            // Sequence-aware: who advances a quest depends on where it is (A Treasured Mother reports
            // to Ealdwine at Swiftperch between batches, Brangwine only for the final turn-in).
            var (npc, _, _, _, where) = Data.BravesData.TurnInNpc(name, seq);
            if (string.IsNullOrEmpty(npc))
                continue;
            // A report we actually DROVE and that did not advance the quest is not a suggestion any
            // more, it is a diagnosis: name the items it is short of, right here. Otherwise the stop
            // says "turn in what you have" for a turn-in that has just been proven impossible, and
            // the answer lives in another window.
            parts.Add(_bravesReportFailed.Contains(BravesReportObjectiveId(name, seq))
                ? $"{name} -> {npc}（{where}）[已尝试：{npc} 无法接受{BravesShortfall(name)}]"
                : $"{name} -> {npc}（{where}）");
        }
        return parts.Count == 0
            ? string.Empty
            : " 报告/交付给：" + string.Join("; ", parts) + "。";
    }

    // What a material quest is still short of, read off the live plan, so a turn-in that could not be
    // made names the items instead of sending the player to another window to work it out. Dungeon
    // drops are excluded (the engine farms those itself, and a step that wanted one would not have
    // reached a report) and so are the desynthesis source items (they exist only for the craft path,
    // and buying the HQ craft outright is just as valid). Empty when the planner is unavailable or
    // nothing is short.
    private string BravesShortfall(string quest)
    {
        var plan = _ctx.BravesPlanner?.ComputePlan();
        if (plan == null)
            return string.Empty;

        var parts = new List<string>();
        foreach (var line in plan.Lines)
        {
            if (line.Need <= 0)
                continue;
            if (line.Material.Source is Data.BravesSource.DungeonDrop or Data.BravesSource.DesynthSource)
                continue;
            // This quest's own rows, plus the stage-wide ones (Bombard Core / Sacred Spring Water,
            // whose Quest is a description rather than one of the four quest names).
            var owner = line.Material.Quest;
            if (Data.BravesData.MaterialQuests.Contains(owner, StringComparer.OrdinalIgnoreCase)
                && !string.Equals(owner, quest, StringComparison.OrdinalIgnoreCase))
                continue;
            parts.Add(line.Need > 1 ? $"{line.Material.ItemName} x{line.Need}" : line.Material.ItemName);
        }
        return parts.Count == 0 ? string.Empty : "；仍缺少：" + string.Join(", ", parts);
    }

    // A Braves material quest that is accepted AND holds an obtained dungeon drop not yet handed over is
    // ready for its NPC report/turn-in (which advances it to the next batch). Returns a synthetic report
    // objective for the first such quest, or null. Only reached when no dungeon is eligible.
    // Braves stage quests this run tried to accept and could not (the giver did not offer it). Skipped
    // on later passes so the stage keeps running its other work; cleared by Start.
    private readonly HashSet<string> _bravesAcceptFailed = new(StringComparer.OrdinalIgnoreCase);

    // Braves report objectives (quest + sequence) whose trip this run made and which did not advance
    // the quest. Not retried this run, for the same reason as the accepts above: a second identical
    // round trip cannot succeed where the first failed, and three of them halt the whole run. Cleared
    // by Start, when the player may have bought/crafted the missing items.
    private readonly HashSet<string> _bravesReportFailed = new(StringComparer.OrdinalIgnoreCase);

    // Whether the Braves retainer fetch has already had its one trip this run. Cleared by Start.
    private bool _bravesFetchTried;

    // Names any stage quest that is NOT in hand and cannot be, so a stop that looks like "the engine
    // ignored a quest" says what is actually blocking it. Empty when nothing is blocked.
    private string BravesAcceptBlockedGuidance()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var quest in Data.BravesData.AcceptOrder)
        {
            if (Steps.BravesAcceptExecutor.IsInHand(quest))
                continue;
            var prereq = Data.BravesData.Prerequisite(quest);
            if (prereq.QuestId != 0 && !GameState.IsQuestComplete(prereq.QuestId))
                sb.Append($"\n'{quest}' 尚未被提供：它被支线任务 " +
                          $"'{prereq.Name}'（{prereq.Npc}，{prereq.Where}）锁定。完成该支线后，" +
                          "Relicable 会在下次 Start 时接取此任务。");
            else if (_skippedObjectives.ContainsKey(BravesAcceptObjectiveId(quest)))
                sb.Append($"\n'{quest}' 已被跳过（你按下了「跳过步骤」），因此 Relicable 不会" +
                          "接取它。重载插件可取消跳过。");
            else if (_bravesAcceptFailed.Contains(quest))
                sb.Append($"\n'{quest}' 无法被接取（发布者没有提供）；请自行接取，" +
                          "然后 /relic start。");
        }
        return sb.ToString();
    }

    // A retainer trip for the Braves quest materials, when any is short in the bags AND the last bell
    // scan saw it on a retainer -- or null when there is nothing to pull. The vendor/crafted pieces
    // (Bombard Core, Sacred Spring Water, the "Perfect ..." crafts) are bought or crafted rather than
    // farmed, so they habitually sit on a retainer; without this the run reached the report step and
    // stopped with "gather the vendor/crafted items" for items the player already owned.
    //
    // Requires AutoWithdrawFromRetainers: with it off the fetch engine only REPORTS what to drag out,
    // which an unattended run cannot act on, so Wanted() returns nothing and this never selects.
    private RelicObjective? TrySelectBravesFetch()
    {
        // No point pulling Braves materials off the retainers for a stage that is finished -- that
        // was a wasted summoning-bell trip every run.
        if (BravesStageSatisfied())
            return null;

        // ONE trip per run. The objective's completion re-reads the live plan, so a material the bell
        // scan sees but the retrieve cannot land (full bags, a stale snapshot) would otherwise leave it
        // incomplete forever and the run would fly to the bell on a loop.
        if (_bravesFetchTried)
            return null;
        var want = Steps.FetchBravesMaterialsExecutor.Wanted(_ctx);
        if (want.Count == 0)
            return null;
        _bravesFetchTried = true;
        return new RelicObjective
        {
            Stage = RelicStage.Braves,
            Id = "braves-fetch-materials",
            DisplayName = $"从雇员处取出 {want.Count} 份黄道材料",
            Steps = new List<StepData> { new() { Type = StepType.FetchBravesMaterials } },
            Completion = new CompletionCondition { Kind = CompletionKind.BravesMaterialsFetched },
        };
    }

    // Every Braves stage quest that is not in hand, as ONE travel-and-accept sweep -- or null when
    // there is nothing to take. All four material quests may be active at once and each one accepted
    // immediately makes its dungeons eligible, so taking them together is strictly better than one
    // per objective: three of the four givers (Papana, Guiding Star, Brangwine) stand within a few
    // yalms of each other in Revenant's Toll, and one objective per quest meant a full re-plan and a
    // fresh approach between neighbours -- with the fixed AcceptOrder sending the run out to Adkin in
    // Central Thanalan and back again for the third of them.
    //
    // Ordering (see BravesAcceptStops): the umbrella first when it is not in hand -- nothing else is
    // OFFERED until it is taken, so proximity can never outrank it -- then the zone you are standing
    // in, then the remaining zones one at a time, nearest stop first within each.
    private RelicObjective? TrySelectBravesAccept()
    {
        // Already holding the end item -> the stage is done and its quests are never taken again.
        // Here as well as at the entry gate because the Nexus branch calls this directly.
        if (BravesStageSatisfied())
            return null;

        var stops = BravesAcceptStops();
        if (stops.Count == 0)
            return null;

        var first = stops[0];
        var steps = stops
            .Select(s => new StepData
            {
                Type = StepType.AcceptBravesQuest,
                BravesQuest = s.Quest,
                // The giver's spot is carried on the step purely so the main window's objective name is
                // click-to-travel (FirstAuthoredSpot); the executor resolves the NPC by data id itself.
                Position = s.Giver.Pos,
            })
            .ToList();

        return new RelicObjective
        {
            Stage = RelicStage.Braves,
            Id = BravesAcceptObjectiveId(first.Quest),
            DisplayName = stops.Count == 1
                ? $"接取 '{first.Quest}'（{first.Giver.Npc}，{first.Giver.Where}）-- 点击前往"
                : $"接取 {stops.Count} 个黄道任务，起点为 {first.Giver.Npc}（{first.Giver.Where}） " +
                  $"-- {string.Join(", ", stops.Select(s => s.Quest))}",
            BravesQuest = first.Quest,
            Territory = first.Giver.Territory,
            Steps = steps,
            Completion = new CompletionCondition { Kind = CompletionKind.BravesQuestAccepted },
        };
    }

    private readonly record struct BravesAcceptStop(
        string Quest, (string Npc, uint DataId, uint Territory, Vector3 Pos, string Where) Giver);

    // The accept sweep's stops, in the order they should be visited. Empty when nothing is takeable.
    private List<BravesAcceptStop> BravesAcceptStops()
    {
        var takeable = new List<BravesAcceptStop>();
        foreach (var quest in Data.BravesData.AcceptOrder)
        {
            if (Steps.BravesAcceptExecutor.IsInHand(quest))
            {
                // Self-heal a skip: once the quest reads as in hand there is nothing left to override,
                // so drop the marker rather than let it shape the stop guidance for the rest of the run.
                _skippedObjectives.Remove(BravesAcceptObjectiveId(quest));
                continue;
            }
            // Skipped by hand from the main window ("Skip Step"): the player says they already hold it.
            // Session-long, and checked before every other reason so it also silences the accept for a
            // quest the engine would otherwise keep flying to the giver for.
            if (_skippedObjectives.ContainsKey(BravesAcceptObjectiveId(quest)))
                continue;
            // Already DELIVERED for the weapon in progress (its reward item is banked -- see
            // BravesData.QuestDelivered): never re-accept it. IsInHand cannot catch this, because
            // the four material quests are repeatable: the moment one completes it reads sequence 0,
            // exactly like "never accepted", and the engine marched straight back to the giver
            // (reported live: 'A Ponze of Flesh' finished and immediately picked up again).
            if (Data.BravesData.QuestDelivered(quest))
                continue;
            // Gated behind another quest (only A Treasured Mother is, behind "One Man's Trash"): the
            // giver would have nothing to offer, so skip it and keep working the others. The stop
            // guidance names it rather than letting it look like the engine forgot the quest.
            var prereq = Data.BravesData.Prerequisite(quest);
            if (prereq.QuestId != 0 && !GameState.IsQuestComplete(prereq.QuestId))
                continue;
            // Already tried this run and the giver did not offer it. Skipping stops one un-offerable
            // quest from burning the failure backoff and halting a stage that still has real work.
            if (_bravesAcceptFailed.Contains(quest))
                continue;
            var giver = Data.BravesData.QuestGiver(quest);
            if (giver.DataId == 0)
                continue; // giver did not resolve; try the next quest rather than stall on this one
            takeable.Add(new BravesAcceptStop(quest, giver));
        }
        if (takeable.Count == 0)
            return takeable;

        // The umbrella is a hard FIRST, not a preference: until "Wherefore Art Thou, Zodiac" is in
        // hand the four material quests are not offered at all, so a trip to their givers before it
        // comes back empty-handed however close they are.
        var ordered = new List<BravesAcceptStop>();
        var umbrella = takeable.FindIndex(s =>
            string.Equals(s.Quest, Data.BravesData.QuestZodiac, StringComparison.OrdinalIgnoreCase));
        if (umbrella >= 0)
        {
            ordered.Add(takeable[umbrella]);
            takeable.RemoveAt(umbrella);
        }

        // Then zone by zone, the one we are standing in first (no teleport at all), so each zone is
        // visited once instead of the AcceptOrder zig-zag. Zones otherwise keep AcceptOrder's order of
        // first appearance, which is deterministic and keeps the Revenant's Toll cluster ahead of the
        // lone Central Thanalan stop.
        var here = (uint)Plugin.ClientState.TerritoryType;
        var zones = new List<uint>();
        foreach (var stop in takeable)
            if (!zones.Contains(stop.Giver.Territory))
                zones.Add(stop.Giver.Territory);
        // OrderBy, not List.Sort: Sort is unstable, so a comparator that only knows "is this the
        // current zone" would be free to shuffle every other zone out of AcceptOrder.
        zones = zones.OrderBy(z => z == here ? 0 : 1).ToList();

        // Nearest-first inside a zone: a greedy chain from where we will arrive (our own position in
        // the zone we are already in, else that zone's first stop). Three neighbours is not a
        // travelling-salesman problem, but walking Papana -> Guiding Star -> Brangwine beats bouncing
        // across Revenant's Toll in whatever order the table happens to list them.
        foreach (var zone in zones)
        {
            var inZone = takeable.Where(s => s.Giver.Territory == zone).ToList();
            var from = zone == here && Plugin.ObjectTable.LocalPlayer is { } me
                ? me.Position
                : inZone[0].Giver.Pos;
            while (inZone.Count > 0)
            {
                var nextIdx = 0;
                for (var i = 1; i < inZone.Count; i++)
                    if (Vector3.DistanceSquared(from, inZone[i].Giver.Pos)
                        < Vector3.DistanceSquared(from, inZone[nextIdx].Giver.Pos))
                        nextIdx = i;
                from = inZone[nextIdx].Giver.Pos;
                ordered.Add(inZone[nextIdx]);
                inZone.RemoveAt(nextIdx);
            }
        }
        return ordered;
    }

    // Still-accepted quests we are ignoring (delivered for this weapon, or left over from a finished
    // stage) already named in the log this run, so the "ignoring it" notice appears once rather than
    // on every selection pass. Cleared by Start.
    private readonly HashSet<string> _bravesDeliveredLogged = new(StringComparer.OrdinalIgnoreCase);

    private RelicObjective? TrySelectBravesReport()
    {
        // The stage is already satisfied (you hold the finished weapon(s) the target asks for), so a
        // material quest still sitting ACCEPTED is a leftover copy with nothing to hand over -- and
        // QuestDelivered cannot see that, because 'His Dark Materia' consumed its reward item when the
        // weapon was made. Reporting it can only end in "the dialogue ended but the quest did not
        // advance", which is exactly the reported Papana loop: A Ponze of Flesh completed, re-accepted
        // at sequence 1, weapon finished.
        //
        // Every other path that starts Braves work already asks this (the entry gate,
        // TrySelectBravesAccept, TrySelectBravesFetch). This one did not, and a guard on some routes
        // only is precisely how the re-accept survived the first time.
        if (BravesStageSatisfied())
        {
            foreach (var name in Data.BravesData.MaterialQuests)
            {
                if (GameState.QuestSequence(Data.BravesData.MaterialQuestId(name)) <= 0)
                    continue;
                if (_bravesDeliveredLogged.Add(name))
                    DebugLog.Info($"黄道: '{name}' is still accepted, but the stage is finished; " +
                                  "ignoring the leftover copy. Abandon it in your journal if you want it " +
                                  "gone, or raise 'Relics to build' to work the stage again.");
            }
            return null;
        }

        foreach (var name in Data.BravesData.MaterialQuests)
        {
            var seq = GameState.QuestSequence(Data.BravesData.MaterialQuestId(name));
            if (seq <= 0)
                continue; // not accepted
            // Delivered for this weapon (reward item banked), yet ACCEPTED again -- a pre-fix
            // re-accept, or taken by hand. There is nothing left to hand over on it, so a report
            // trip could only end in "the dialogue ended but the quest did not advance" (the
            // reported Papana loop). Ignore it; the accepted copy simply waits for the next weapon.
            if (Data.BravesData.QuestDelivered(name))
            {
                if (_bravesDeliveredLogged.Add(name))
                    DebugLog.Info($"黄道: '{name}' is already delivered for this weapon " +
                                  $"({Data.BravesData.RewardItemName(name)} in hand); ignoring the accepted copy. " +
                                  "It will serve the next weapon, or abandon it in the journal.");
                continue;
            }
            if (Data.BravesData.TurnInNpc(name, seq).DataId == 0)
                continue; // NPC did not resolve
            // Skipped by hand from the main window ("Skip Step"). Keyed on quest+sequence, so it silences
            // exactly the report you waved off: once the quest moves on, its NEXT report is a different
            // objective and runs normally. Retire any skip taken at an earlier sequence here, so a stale
            // one cannot linger in the stop guidance.
            if (_skippedObjectives.Count > 0)
            {
                var reportId = BravesReportObjectiveId(name, seq);
                foreach (var stale in _skippedObjectives.Keys
                             .Where(k => k.StartsWith(BravesReportIdPrefix(name), StringComparison.OrdinalIgnoreCase)
                                         && !k.Equals(reportId, StringComparison.OrdinalIgnoreCase))
                             .ToList())
                    _skippedObjectives.Remove(stale);
                if (_skippedObjectives.ContainsKey(reportId))
                    continue;
            }
            // Tried this exact report already this run and the quest did not advance -> do not drive
            // there again (see _bravesReportFailed).
            if (_bravesReportFailed.Contains(BravesReportObjectiveId(name, seq)))
                continue;
            // Report whenever the quest has no dungeon drop left to FARM at its current sequence -- i.e.
            // it is sitting at a DELIVERY step. That covers handing over an obtained dungeon batch AND the
            // VENDOR / CRAFTED / seals delivery steps (step 1 and the final step), which hold no dungeon
            // drop. The previous "only when a drop is held" test skipped those, so a player who had
            // gathered everything stalled with "no dungeon requested" instead of turning in (the reported
            // bug). The report executor hands over exactly what the game's Request window enables and
            // fails with guidance if items are genuinely missing, so firing it here when a delivery is due
            // is safe.
            if (!QuestNeedsDungeonNow(name, seq))
                return BuildBravesReportObjective(name, seq);
        }
        return null;
    }

    // True when the quest, at its current sequence, still has a dungeon drop to OBTAIN (requested at this
    // sequence and not yet held) -- i.e. there is farming to do before the next report. Mirrors
    // IsBravesDungeonEligible's calibration test (RequestedAtSequences); an uncalibrated drop counts as
    // requested whenever the quest is accepted (the pre-calibration behaviour).
    private static bool QuestNeedsDungeonNow(string quest, int seq)
    {
        foreach (var m in Data.BravesData.Materials)
        {
            if (m.Source != Data.BravesSource.DungeonDrop || m.Quest != quest)
                continue;
            if (m.RequestedAtSequences.Count > 0 && !m.RequestedAtSequences.Contains(seq))
                continue; // this drop is not requested at the current sequence
            var keyId = Data.BravesData.KeyItemId(m.ItemName);
            if (keyId != 0 && GameState.KeyItemCount(keyId) == 0)
                return true; // a requested drop is not yet held -> farm it before reporting
        }
        return false;
    }

    // Objective ids for the two synthetic Braves objectives, in one place because Skip Step keys on
    // them: an accept is one per quest, a report is one per quest STEP (the live sequence is part of
    // the id), which is exactly the grain at which each should be skippable.
    private static string BravesAcceptObjectiveId(string quest) => $"braves-accept-{quest}";
    private static string BravesReportObjectiveId(string quest, int seq) => $"braves-report-{quest}-{seq}";
    private static string BravesReportIdPrefix(string quest) => $"braves-report-{quest}-";

    // Synthetic per-quest report objective (one BravesReport step). The Id carries the live sequence so
    // the AllStepsDone marker records only THIS report; once it advances the quest (a new sequence) a
    // fresh objective is built. The executor itself drives completion (the quest sequence changing).
    private static RelicObjective BuildBravesReportObjective(string quest, int seq)
        => new()
        {
            Stage = RelicStage.Braves,
            BravesQuest = quest,
            Id = BravesReportObjectiveId(quest, seq),
            DisplayName = $"黄道（{quest}）：向 {Data.BravesData.TurnInNpc(quest, seq).Npc} 报告以推进任务",
            Steps = new List<StepData> { new() { Type = StepType.BravesReport } },
            Completion = new CompletionCondition { Kind = CompletionKind.AllStepsDone },
        };

    // When debug logging is on, log each time the ACTIVE Braves material quest changes sequence, so
    // the per-drop RequestedAtSequences numbers can be read off simply by playing the quest.
    // Edge-triggered (a given quest+sequence logs once). Runs regardless of whether automation ran.
    private void LogBravesSequenceChange()
    {
        foreach (var name in Data.BravesData.MaterialQuests)
        {
            var qid = Data.BravesData.MaterialQuestId(name);
            if (qid == 0)
                continue;
            var seq = GameState.QuestSequence(qid);
            if (seq <= 0)
                continue;
            if (_lastBravesSeqLogged.quest == qid && _lastBravesSeqLogged.seq == seq)
                return; // already logged this quest+sequence
            _lastBravesSeqLogged = (qid, seq);
            DebugLog.Info($"黄道 calibration: quest '{name}' now at sequence {seq}. If the journal is " +
                          $"asking for a dungeon item, that drop's RequestedAtSequences = {seq}. " +
                          "Run /relic bravesseq for the full held-drop readout.");
            return;
        }
    }

    // A book FATE from the pool that is worth doing NOW instead of last: it is currently active
    // (Running), has more than FateMinRemainingSeconds left, and is in the same overworld zone as
    // an incomplete enemy (monster) objective we would teleport to anyway. Returns null when the
    // feature is off, there is no such FATE, or there is no same-zone enemy work to piggyback on.
    private RelicObjective? FindCoLocatedActiveFate(IReadOnlyList<RelicObjective> pool)
    {
        if (!_ctx.Config.PreferCoLocatedFates)
            return null;

        // 1) A book FATE live in the zone we are STANDING IN. This outranks everything, including
        //    the enemy-work pairing below, because it is the only case that costs no travel at all:
        //    we are already there. It is also the fix for "a FATE was up in my zone and it
        //    teleported away anyway" -- the ordering further down is purely by kind and book, so
        //    without this the engine would happily fly to another zone's enemy slot while a FATE
        //    that will NOT be up later burned down behind it.
        var here = Plugin.ClientState.TerritoryType;
        if (here != 0 && FindActiveFateInZone(pool, here) is { } inZone)
        {
            DebugLog.Info($"FATE '{inZone.DisplayName}' is up in the zone we are already in; " +
                          "taking it before travelling elsewhere.");
            return inZone;
        }

        // 2) Zones where we still have enemy (monster) work in this pool: one teleport covers both.
        var enemyZones = new HashSet<uint>();
        foreach (var o in pool)
            if (o.Completion.Kind == CompletionKind.MonsterSlot && o.Territory != 0)
                enemyZones.Add(o.Territory);
        if (enemyZones.Count == 0)
            return null;

        foreach (var zone in enemyZones)
            if (FindActiveFateInZone(pool, zone) is { } coFate)
            {
                DebugLog.Info($"Co-located FATE '{coFate.DisplayName}' is up in a zone with enemy work; " +
                              "grabbing it to save a teleport.");
                return coFate;
            }
        return null;
    }

    // The first objective in `pool` that is a book FATE slot in `territory` whose FATE is actually
    // running with enough time left to reach and clear it. Shared by both arms above so "is this
    // FATE worth diverting to" is decided in exactly one place.
    private RelicObjective? FindActiveFateInZone(IReadOnlyList<RelicObjective> pool, uint territory)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var minRemaining = CoLocatedFateMinRemainingSeconds();
        foreach (var o in pool)
        {
            if (o.Completion.Kind != CompletionKind.FateSlot || o.Territory != territory)
                continue;
            var fateId = FateIdOf(o);
            if (fateId == 0)
                continue;
            // Read the live FATE: only redirect if it is actually up with enough time left.
            if (Steps.Fates.ById((ushort)fateId) is not { State: FateState.Running } fate)
                continue;
            // A FATE at 100% is OVER -- it just has not flipped out of Running yet. There is no credit
            // left to earn there, so diverting to it is always wasted, and because this arm bypasses the
            // _fateCheckedTick round-robin it would re-pick the very FATE the executor just rotated off
            // (the observed pair of back-to-back "already finished on arrival" rotations).
            if (fate.Progress >= 100)
                continue;
            // Remaining-time threshold: 0 = take any running FATE; otherwise require strictly more
            // than the configured minutes left (invalid/missing timestamps are treated as eligible).
            if (minRemaining > 0 && fate.StartTimeEpoch > 0 && fate.Duration > 0
                && fate.StartTimeEpoch + fate.Duration - now <= minRemaining)
                continue;
            return o;
        }
        return null;
    }

    // ---- Cross-world book FATE scanning (Lifestream) ----

    private void ResetWorldHopState()
    {
        _worldHopTargetId = 0;
        _worldHopTargetName = string.Empty;
        _worldHopStartedAt = 0;
        _worldHopLastIssueAt = 0;
        _worldHopArrivedAt = 0;
        _worldHopGroundStartedAt = 0;
        _worldHopIssued = false;
        _worldHopSawBusy = false;
        _worldHopIssueRetries = 0;
        _worldHopDefendId = 0;
        _activeWorldHopStatus = string.Empty;
    }

    private static uint CurrentWorldId()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        return player == null ? 0u : player.CurrentWorld.RowId;
    }

    private static string CurrentWorldName()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null || player.CurrentWorld.ValueNullable is not { } world)
            return string.Empty;
        return world.Name.ExtractText();
    }

    private static bool IsPublicWorld(World w)
    {
        if (w.IsPublic)
            return true;
        if (w.RowId is > 1000 and < 2000 && w.UserType == 101)
            return true;
        if (w.RowId > 2000 && w.UserType == 201)
            return true;
        return false;
    }

    // Every public world in the CURRENT data center (the player's current world's DC).
    private List<(uint Id, string Name)> GetSameDcPublicWorlds(out uint dcId)
    {
        dcId = 0;
        var result = new List<(uint, string)>();
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null || player.CurrentWorld.ValueNullable is not { } current)
            return result;
        dcId = current.DataCenter.RowId;
        if (dcId == 0)
            return result;
        try
        {
            foreach (var w in Plugin.DataManager.GetExcelSheet<World>())
            {
                if (w.RowId == 0 || w.DataCenter.RowId != dcId || !IsPublicWorld(w))
                    continue;
                var name = w.Name.ExtractText().Trim();
                if (name.Length != 0)
                    result.Add((w.RowId, name));
            }
        }
        catch (Exception ex)
        {
            DebugLog.Warn($"跨服巡查 FATE：读取服务器列表失败：{ex.Message}");
        }
        return result;
    }

    private int BookFateWaitSeconds(RelicObjective obj, bool worldHopScan)
    {
        if (worldHopScan)
        {
            var minutes = Math.Clamp(_ctx.Config.WorldHopWaitMinutes, 0, 15);
            return minutes > 0 ? minutes * 60 : FirstPassFateCheckSeconds;
        }
        if (_fateCheckedTick.ContainsKey(obj.Id))
            return _ctx.Config.FateRotateSeconds;
        return FirstPassFateCheckSeconds;
    }

    private bool RefreshWorldHopScanActive(bool force)
    {
        var tick = Environment.TickCount64;
        if (!force && tick - _lastWorldHopScanCheckAt < 500)
            return _worldHopScanActive;
        _lastWorldHopScanCheckAt = tick;
        _worldHopScanActive = _ctx.Config.AutoWorldHopForBookFates
                              && _ctx.Config.EnableLifestream
                              && _ctx.Lifestream.CanWorldHop
                              && GetOnlyRemainingBookFates().Count > 0;
        if (_worldHopScanActive)
        {
            var world = CurrentWorldId();
            if (world != 0)
                _worldHopVisitedInCycle.Add(world);
            if (_worldHopTotalWorlds == 0)
                _worldHopTotalWorlds = GetSameDcPublicWorlds(out _).Count;
        }
        return _worldHopScanActive;
    }

    // Mark same-zone book FATEs that are absent from the FATE table (and have no prerequisite spawner)
    // as checked on this world, so the world hop does not wait a full window at each one.
    private void MarkSameZoneUnspawnedFatesChecked(uint territory)
    {
        if (territory == 0)
            return;
        var activeNote = GameState.ActiveRelicNoteId();
        if (activeNote == 0)
            return;
        foreach (var o in _objectives)
        {
            if (o.Completion.Kind != CompletionKind.FateSlot || o.Book != activeNote
                || o.Territory != territory || IsObjectiveComplete(o))
                continue;
            var fateId = FateIdOf(o);
            if (fateId == 0 || Steps.Fates.ById((ushort)fateId) != null)
                continue;
            var prereq = Data.BraveBookPositions.PrerequisiteFate(fateId);
            if (prereq == 0
                || (Steps.Fates.ById((ushort)prereq) == null
                    && Data.BraveBookPositions.SpawnerNpcForFate(prereq) == null))
            {
                _fatesCheckedOnWorld.Add(o.Id);
            }
        }
    }

    private bool TryStartBookFateWorldHop()
    {
        if (!_ctx.Config.AutoWorldHopForBookFates || !_ctx.Config.EnableLifestream || !_ctx.Lifestream.CanWorldHop)
            return false;
        if (InInstance())
            return false;
        var remaining = GetOnlyRemainingBookFates();
        if (remaining.Count == 0)
            return false;
        var world = CurrentWorldId();
        if (world == 0)
            return false;
        if (_checkedWorldId != world)
        {
            _checkedWorldId = world;
            _fatesCheckedOnWorld.Clear();
            return false;
        }
        foreach (var o in remaining)
            if (!_fatesCheckedOnWorld.Contains(o.Id))
                return false;
        var tick = Environment.TickCount64;
        _worldHopVisitedInCycle.Add(world);
        if (!TryPickNextWorldToHop(world, out var targetId, out var targetName))
        {
            DebugLog.Warn("跨服巡查 FATE：当前大区没有其他可跨服前往的服务器，将在本服继续轮换等待。");
            _fatesCheckedOnWorld.Clear();
            return false;
        }
        _activeExecutor?.Stop(_ctx);
        _activeExecutor = null;
        _ctx.FateWaitElapsedMs = 0;
        _ctx.Navmesh.Stop();
        _ctx.Rotation.Disable();
        _worldHopTargetId = targetId;
        _worldHopTargetName = targetName;
        _worldHopStartedAt = tick;
        _worldHopLastIssueAt = 0;
        _worldHopArrivedAt = 0;
        _worldHopGroundStartedAt = 0;
        _worldHopIssued = false;
        _worldHopSawBusy = false;
        _worldHopIssueRetries = 0;
        _worldHopDefendId = 0;
        var cycle = _worldHopTotalWorlds > 1 ? $"（本轮已查 {_worldHopVisitedInCycle.Count}/{_worldHopTotalWorlds} 服）" : string.Empty;
        _activeWorldHopStatus = "跨服巡查 FATE：准备通过 Lifestream 前往 " + targetName + cycle + "…";
        DebugLog.Info($"黄道文书仅剩 {remaining.Count} 个 FATE 且当前服「{CurrentWorldName()}」均未刷新，" +
                      $"调用 Lifestream 跨服前往「{targetName}」（id={targetId}）{cycle}。");
        return true;
    }

    private bool TryPickNextWorldToHop(uint currentWorldId, out uint targetId, out string targetName)
    {
        targetId = 0;
        targetName = string.Empty;
        var sameDc = GetSameDcPublicWorlds(out _);
        if (sameDc.Count <= 1)
            return false;
        _worldHopTotalWorlds = sameDc.Count;
        var candidates = new List<(uint Id, string Name)>();
        var visitable = new List<(uint Id, string Name)>();
        foreach (var w in sameDc)
        {
            if (w.Id == currentWorldId)
                continue;
            candidates.Add(w);
            if (_ctx.Lifestream.CanVisitSameDC(w.Name))
                visitable.Add(w);
        }
        var pool = visitable.Count > 0 ? visitable : candidates;
        if (pool.Count == 0)
            return false;
        var allowed = new HashSet<uint>(pool.Select(w => w.Id));
        _worldHopVisitedInCycle.Add(currentWorldId);
        while (_worldHopQueue.Count > 0)
        {
            var next = _worldHopQueue.Dequeue();
            if (next.Id != currentWorldId && allowed.Contains(next.Id) && !_worldHopVisitedInCycle.Contains(next.Id))
            {
                targetId = next.Id;
                targetName = next.Name;
                return true;
            }
        }
        var fresh = pool.Where(w => !_worldHopVisitedInCycle.Contains(w.Id)).ToList();
        if (fresh.Count == 0)
        {
            _worldHopVisitedInCycle.Clear();
            _worldHopVisitedInCycle.Add(currentWorldId);
            fresh = new List<(uint Id, string Name)>(pool);
            DebugLog.Info($"跨服巡查 FATE：已完成本大区全部 {sameDc.Count} 个服务器的一轮巡查，开始新一轮不重复巡查。");
        }
        // Shuffle (Fisher-Yates) so each cycle visits the same-DC worlds in a fresh order.
        for (var i = fresh.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (fresh[i], fresh[j]) = (fresh[j], fresh[i]);
        }
        for (var i = 1; i < fresh.Count; i++)
            _worldHopQueue.Enqueue(fresh[i]);
        targetId = fresh[0].Id;
        targetName = fresh[0].Name;
        return true;
    }

    private void TickWorldHop()
    {
        var tick = Environment.TickCount64;
        if (!_ctx.Config.AutoWorldHopForBookFates)
        {
            _ctx.Lifestream.Abort();
            DebugLog.Info("跨服巡查 FATE：开关已关闭，取消跨服并返回本服轮换。");
            ResetWorldHopState();
            _fatesCheckedOnWorld.Clear();
            _state = State.SelectObjective;
            return;
        }
        var busy = _ctx.Lifestream.IsBusy();
        if (busy)
            _worldHopSawBusy = true;
        var zoning = Plugin.Condition[ConditionFlag.BetweenAreas]
                     || Plugin.Condition[ConditionFlag.BetweenAreas51]
                     || Plugin.ObjectTable.LocalPlayer == null;
        if (!zoning && !busy && CurrentWorldId() == _worldHopTargetId)
        {
            if (_worldHopArrivedAt == 0)
                _worldHopArrivedAt = tick;
            _activeWorldHopStatus = "跨服巡查 FATE：已抵达 " + _worldHopTargetName + "，准备传送到目标地图检查 FATE…";
            if (tick - _worldHopArrivedAt >= WorldHopSettleMs)
            {
                _worldHopVisitedInCycle.Add(_worldHopTargetId);
                DebugLog.Info($"跨服巡查 FATE：已抵达「{_worldHopTargetName}」（本轮 {_worldHopVisitedInCycle.Count}/{_worldHopTotalWorlds}），" +
                              "开始传送至目标地图检查剩余秘典 FATE。");
                _checkedWorldId = _worldHopTargetId;
                _fatesCheckedOnWorld.Clear();
                _fateCheckedTick.Clear();
                ResetWorldHopState();
                _state = State.SelectObjective;
            }
            return;
        }
        _worldHopArrivedAt = 0;
        if (tick - _worldHopStartedAt >= WorldHopTimeoutMs)
        {
            DebugLog.Warn($"跨服巡查 FATE：前往「{_worldHopTargetName}」超时（{WorldHopTimeoutMs / 1000}s），中止并跳过该服务器。");
            _ctx.Lifestream.Abort();
            _worldHopVisitedInCycle.Add(_worldHopTargetId);
            _fatesCheckedOnWorld.Clear();
            ResetWorldHopState();
            _state = State.SelectObjective;
            return;
        }
        if (!_worldHopIssued)
        {
            if (zoning || busy)
                return;
            if (GetOnlyRemainingBookFates().Count == 0)
            {
                ResetWorldHopState();
                _state = State.SelectObjective;
                return;
            }
            if (Plugin.Condition[ConditionFlag.InCombat])
            {
                _activeWorldHopStatus = "跨服巡查 FATE：等待脱战后前往 " + _worldHopTargetName + "…";
                Steps.Combat.CombatAssist.DefendSelf(_ctx, ref _worldHopDefendId);
                return;
            }
            _worldHopDefendId = 0;
            if (Plugin.Condition[ConditionFlag.InFlight]
                || (Plugin.Condition[ConditionFlag.Mounted] && !Steps.Combat.Mount.IsGrounded()))
            {
                if (_worldHopGroundStartedAt == 0)
                {
                    _worldHopGroundStartedAt = tick;
                    _ctx.Landing.Reset();
                }
                if (tick - _worldHopGroundStartedAt < WorldHopGroundTimeoutMs)
                {
                    _activeWorldHopStatus = "跨服巡查 FATE：正在落地，准备前往 " + _worldHopTargetName + "…";
                    var near = Plugin.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero;
                    Steps.Combat.Mount.EnsureGrounded(_ctx, near, out _);
                    return;
                }
                Steps.Combat.Mount.EnsureDismounted();
            }
            _ctx.Navmesh.Stop();
            _ctx.Rotation.Disable();
            var ok = _ctx.Lifestream.ChangeWorld(_worldHopTargetId, _worldHopTargetName);
            _worldHopIssued = true;
            _worldHopLastIssueAt = tick;
            var cycle = _worldHopTotalWorlds > 1 ? $"（本轮已查 {_worldHopVisitedInCycle.Count}/{_worldHopTotalWorlds} 服）" : string.Empty;
            _activeWorldHopStatus = "跨服巡查 FATE：正在通过 Lifestream 前往 " + _worldHopTargetName + cycle + "…";
            DebugLog.Info($"跨服巡查 FATE：Lifestream.ChangeWorld('{_worldHopTargetName}', {_worldHopTargetId}) -> {ok}");
        }
        else if (!zoning && !busy && !_worldHopSawBusy && tick - _worldHopLastIssueAt >= WorldHopRetryMs)
        {
            if (_worldHopIssueRetries < 2)
            {
                _worldHopIssueRetries++;
                _worldHopIssued = false;
                DebugLog.Verbose($"跨服巡查 FATE：Lifestream 未响应，重试前往「{_worldHopTargetName}」（{_worldHopIssueRetries}/2）。");
            }
            else
            {
                DebugLog.Warn("跨服巡查 FATE：Lifestream 无法前往「" + _worldHopTargetName + "」，跳过该服务器。");
                _worldHopVisitedInCycle.Add(_worldHopTargetId);
                _fatesCheckedOnWorld.Clear();
                ResetWorldHopState();
                _state = State.SelectObjective;
            }
        }
    }

    // Book FATE objectives that are all that remains unfinished in the active book. Requires the
    // active book's remaining slots to be ONLY FATE slots, the stage/book-work settings to permit
    // FATE book work, and the game's own book memory to agree every remaining slot is a FATE.
    private IReadOnlyList<RelicObjective> GetOnlyRemainingBookFates()
    {
        var activeNote = GameState.ActiveRelicNoteId();
        if (activeNote == 0)
            return Array.Empty<RelicObjective>();
        if (_ctx.Config.StageMode == StageSelectionMode.Manual && _ctx.Config.ManualStage != RelicStage.Animus)
            return Array.Empty<RelicObjective>();
        if (_ctx.Config.BookWorkMode == BookWorkSelectionMode.Manual
            && (_ctx.Config.BookWorkKinds & BookWorkKinds.Fates) == 0)
            return Array.Empty<RelicObjective>();
        var remaining = BuildIncompleteBookSlots();
        if (remaining.Count == 0 || remaining.Any(o => o.Completion.Kind != CompletionKind.FateSlot))
            return Array.Empty<RelicObjective>();
        if (GameState.IncompleteActiveBookSlots().Any(s => !s.StartsWith("临危受命", StringComparison.Ordinal)))
            return Array.Empty<RelicObjective>();
        return remaining;
    }

    // ---- Manual book work (main window > Book work) ----

    // The ACTIVE book's incomplete slots, for the main window's pick-a-slot list. Filtered to the
    // live RelicNote so the list matches the book actually in hand, and ordered by kind then slot
    // so it reads like the book page rather than in engine-internal order.
    //
    // Deliberately NOT kind-filtered: the list is how a user reaches a slot whose kind is
    // currently unticked, which is the whole point of being able to force one.
    //
    // Cached briefly because this is called from the ImGui draw loop, i.e. every frame the main
    // window is open, and it evaluates IsObjectiveComplete (a live game-state read) for every
    // loaded objective. A book slot cannot change faster than the player can clear one, so a
    // quarter-second of staleness is invisible and the per-frame cost stops mattering.
    private IReadOnlyList<RelicObjective> _bookSlotCache = System.Array.Empty<RelicObjective>();
    private long _bookSlotCacheTick;
    private const long BookSlotCacheMs = 250;

    public IReadOnlyList<RelicObjective> IncompleteBookSlots()
    {
        if (Environment.TickCount64 - _bookSlotCacheTick < BookSlotCacheMs)
            return _bookSlotCache;
        _bookSlotCacheTick = Environment.TickCount64;
        _bookSlotCache = BuildIncompleteBookSlots();
        return _bookSlotCache;
    }

    private IReadOnlyList<RelicObjective> BuildIncompleteBookSlots()
    {
        var activeNote = GameState.ActiveRelicNoteId();
        if (activeNote == 0)
            return System.Array.Empty<RelicObjective>();
        return _objectives
            .Where(o => BookKindOf(o.Completion.Kind) != null
                        && o.Book == activeNote
                        && !IsObjectiveComplete(o))
            .OrderBy(o => KindPriority(o.Completion.Kind))
            .ThenBy(o => o.Completion.Slot)
            .ToList();
    }

    // The slot the user asked to run next, consumed on the next selection. Not persisted: it is a
    // one-shot "do this one now", not a setting.
    private string? _forcedObjectiveId;

    // Queue a specific objective to be selected next, ahead of the normal order. Ignored silently
    // if the id is no longer in the pool by the time selection runs (it completed, the book
    // advanced, or the stage filter moved) -- a stale click must never wedge the engine.
    public void RunObjectiveNow(string objectiveId)
    {
        _forcedObjectiveId = objectiveId;
        DebugLog.Info($"Run next: queued objective '{objectiveId}'.");
        Replan();
    }

    public bool HasForcedObjective => _forcedObjectiveId != null;

    public void ClearForcedObjective() => _forcedObjectiveId = null;

    private RelicObjective? TakeForcedObjective(IReadOnlyList<RelicObjective> pool)
    {
        if (_forcedObjectiveId == null)
            return null;
        var match = pool.FirstOrDefault(o => o.Id == _forcedObjectiveId);
        // Consumed either way: a request that no longer applies is dropped rather than retried
        // forever against a pool it will never match.
        if (match == null)
            DebugLog.Info($"Run next: '{_forcedObjectiveId}' is no longer available; falling back to normal order.");
        _forcedObjectiveId = null;
        return match;
    }

    // The user-selectable kind of a book slot, or null for everything else in the pool.
    private static BookWorkKinds? BookKindOf(CompletionKind kind) => kind switch
    {
        CompletionKind.MonsterSlot => BookWorkKinds.Enemies,
        CompletionKind.LeveSlot => BookWorkKinds.Leves,
        CompletionKind.DungeonSlot => BookWorkKinds.Dungeons,
        CompletionKind.FateSlot => BookWorkKinds.Fates,
        _ => null,
    };

    // Manual mode: keep only the book-slot kinds the user ticked. Non-book objectives always pass.
    private List<RelicObjective> ApplyBookKindFilter(List<RelicObjective> pool)
    {
        if (_ctx.Config.BookWorkMode != BookWorkSelectionMode.Manual)
            return pool;

        var allowed = _ctx.Config.BookWorkKinds;
        var filtered = pool
            .Where(o => BookKindOf(o.Completion.Kind) is not { } k || (allowed & k) != 0)
            .ToList();

        // Everything left was a book slot of an unticked kind. Filtering to empty would stop the
        // run with "the relic line is finished", which is both wrong and baffling, so say what
        // actually happened and let the unfiltered pool through.
        if (filtered.Count == 0 && pool.Count > 0)
        {
            DebugLog.Warn("Book work is set to Manual but every remaining objective is a kind you have " +
                          "unticked, so the filter was ignored for this pick. Tick more kinds in the main " +
                          "window (Book work), or switch back to Auto.");
            return pool;
        }

        if (DebugLog.On && filtered.Count != pool.Count)
            DebugLog.Verbose($"Book work Manual ({allowed}): {pool.Count - filtered.Count} objective(s) filtered out.");
        return filtered;
    }

    // The FATE row id an Animus FATE objective participates in (from its ParticipateFate step).
    private static uint FateIdOf(RelicObjective o)
    {
        foreach (var s in o.Steps)
            if (s.Type == StepType.ParticipateFate && s.FateId != 0)
                return s.FateId;
        return 0;
    }

    // A synthetic Animus objective that buys `targetBook` from G'Jusana once `completedBook` is
    // finished. One BuyRelicBook step; completes when the active RelicNote is no longer the
    // finished book (RelicNoteAdvanced), which is game-state driven so it is never persisted (a
    // later relic re-buys its own books). The target is passed separately because a repeat
    // relic WRAPS from the last book back to book 1 rather than always buying completedBook+1.
    private static RelicObjective BuildBuyBookObjective(byte completedBook, uint targetBook)
        => new()
        {
            Stage = RelicStage.Animus,
            Book = completedBook,
            Id = $"animus-buybook-{targetBook}",
            DisplayName = $"购买黄道文书 第 {targetBook} 本书（G'Jusana, 摩杜纳）",
            Steps = new List<StepData> { new() { Type = StepType.BuyRelicBook } },
            Completion = new CompletionCondition { Kind = CompletionKind.RelicNoteAdvanced, Book = completedBook },
        };

    private static RelicObjective BuildStageQuestObjective(
        RelicStage stage,
        uint questId,
        string questName,
        int stopAtSequence = 0,
        RelicStage unequipStage = RelicStage.None)
        => new()
        {
            Stage = stage,
            Id = $"stage-quest-{questId}",
            DisplayName = $"阶段任务：{questName}",
            Steps = new List<StepData>
            {
                new()
                {
                    Type = StepType.StageQuest,
                    QuestId = questId,
                    QuestName = questName,
                    StopAtSequence = stopAtSequence,
                    UnequipStage = unequipStage,
                },
            },
            Completion = new CompletionCondition
            {
                Kind = CompletionKind.StageQuestDone,
                QuestId = questId,
                StopAtSequence = stopAtSequence,
            },
        };

    private static RelicObjective BuildBravesUpgradeObjective()
        => new()
        {
            Stage = RelicStage.Braves,
            Id = "braves-upgrade-jalzahn",
            DisplayName = "黄道武器再铸（加尔赞，林场水车）",
            Steps = new List<StepData> { new() { Type = StepType.BravesUpgrade } },
            Completion = new CompletionCondition { Kind = CompletionKind.BravesUpgraded },
        };

    private static RelicObjective BuildZetaUpgradeObjective()
        => new()
        {
            Stage = RelicStage.Zeta,
            Id = "zeta-upgrade-jalzahn",
            DisplayName = "黄道武器觉醒为本我（加尔赞，林场水车）",
            Steps = new List<StepData> { new() { Type = StepType.ZetaUpgrade } },
            Completion = new CompletionCondition { Kind = CompletionKind.ZetaUpgraded },
        };

    // Selection priority within a book: enemies, then leves, then dungeons, with FATEs
    // last (spawn-gated). This is the authored Atma/Books order. The Jalzahn Atma upgrade
    // sorts after everything else in its stage so the 12-zone atma farms always run first
    // (the farm ids do not all alphabetize before "atma-upgrade", so the Id tiebreak alone
    // cannot guarantee that -- e.g. "atma-western-thanalan" sorts after it).
    private static int KindPriority(CompletionKind kind) => kind switch
    {
        CompletionKind.MonsterSlot => 0, // enemies
        CompletionKind.LeveSlot => 1,
        CompletionKind.DungeonSlot => 2,
        CompletionKind.FateSlot => 3,
        CompletionKind.StageQuestDone => 2,
        // The Zenith trade gates the whole Atma stage (the atma FATE farm needs the Zenith weapon
        // equipped), so it sorts ahead of the 12 atma farms (ItemCount = 4) it shares a stage with.
        CompletionKind.ZenithTraded => 3,
        CompletionKind.AtmaUpgraded => 5, // after the atma farms (ItemCount = 4)
        // After all book slots (0..3): the Atma -> Animus enhancement runs once the books are done.
        CompletionKind.AnimusUpgraded => 5,
        CompletionKind.NexusSoulglazed => 3,
        // After the Alexandrite farm (AlexandriteCount = 4) and the melding route (SphereScrollFull =
        // 4): the Animus -> Novus enhancement is the last thing in the Novus stage, so the scroll is
        // always full before the trip to Jalzahn is even considered.
        CompletionKind.NovusUpgraded => 5,
        CompletionKind.BravesUpgraded => 5,
        CompletionKind.ZetaUpgraded => 5,
        _ => 4,
    };

    // Verifies the correct relic weapon is equipped for an objective. Stops the
    // run with an actionable warning rather than silently making no progress.
    private bool EquippedRelicOk(RelicObjective o, byte activeNote)
    {
        if (RelicNoteBound(o.Completion.Kind))
        {
            if (activeNote == 0)
            {
                StopWith("没有激活的 Relic Note。请装备此步骤所需的古武，然后 /relic start。");
                return false;
            }
            if (o.Book != 0 && activeNote != o.Book)
            {
                StopWith($"装备的古武不匹配：当前激活的书是 {activeNote}，此步骤需要书 {o.Book}。请装备对应的古武。");
                return false;
            }
        }

        if (o.RequiredWeaponItemId != 0 && GameState.EquippedRelicItemId() != o.RequiredWeaponItemId)
        {
            StopWith($"装备的武器不匹配：需要物品 {o.RequiredWeaponItemId}，当前为 {GameState.EquippedRelicItemId()}。");
            return false;
        }

        // The Zeta (Mahatma) farm charges the equipped il125 Zodiac Braves weapon. If a
        // Zeta objective is selected without that weapon equipped, there is no gauge to
        // fill, so the farm could only loop a duty that fills nothing. Stop with guidance.
        // The not-yet-Braves case (still on a Nexus weapon) is handled earlier by the
        // Braves gate in SelectNextObjective; this catches an unequipped or wrong-job
        // il125 weapon once the player has actually reached the Braves stage.
        if (o.Completion.Kind == CompletionKind.MahatmaGauge && !GameState.HasBravesRelicEquipped())
        {
            StopWith("究极（圣魂）刷取需要装备 il125 的黄道武器。" +
                          "请装备它（或先完成黄道阶段获得它），然后 /relic start。");
            return false;
        }

        return true;
    }

    private void RunStep()
    {
        if (_objective == null || _activeExecutor == null)
        {
            _state = State.SelectObjective;
            return;
        }

        // Atma FATE farm: the objective completes on the held item count, not on "a FATE ended".
        // The player can receive the atma mid-FATE (or already hold it when the step starts), and
        // the FATE executor would otherwise keep participating in further FATEs until its own
        // count fires. Re-check the authoritative item count before every executor tick so the
        // zone ends as soon as the target is met.
        if (_objective.Stage == RelicStage.Atma
            && _objective.Completion.Kind == CompletionKind.ItemCount
            && IsObjectiveComplete(_objective))
        {
            DebugLog.Info($"Atma zone target reached ({GameState.InventoryCount(_objective.Completion.ItemId)}/" +
                          $"{AtmaTarget(_objective)}); leaving the FATE step and moving to the next objective.");
            _activeExecutor.Stop(_ctx);
            _stepIndex = _objective.Steps.Count;
            _state = State.SelectObjective;
            return;
        }

        var step = _objective.Steps[_stepIndex];
        if (step.Type == StepType.ParticipateFate && step.FateId != 0)
        {
            // While the world-hop scan is active, wait the configured WorldHopWaitMinutes at each
            // FATE (or the short confirm window when it is 0) instead of the normal rotate window.
            var worldHopScan = RefreshWorldHopScanActive(force: false);
            _ctx.FateWaitSeconds = BookFateWaitSeconds(_objective, worldHopScan);
        }
        var status = _activeExecutor.Update(step, _ctx);

        switch (status)
        {
            case ExecutorStatus.InProgress:
                return;

            case ExecutorStatus.Rotate:
                // The objective is not doable right now (a book FATE that has not
                // spawned), but this is NOT a failure: move on to a different objective
                // and leave the failure backoff untouched. Stamp the FATE so selection
                // round-robins to the next incomplete book FATE instead of re-picking
                // this one; it becomes eligible again once every other FATE is tried.
                _activeExecutor.Stop(_ctx);
                _fateCheckedTick[_objective.Id] = Environment.TickCount64;
                if (_objective.Completion.Kind == CompletionKind.FateSlot)
                {
                    var world = CurrentWorldId();
                    if (world != 0 && world != _checkedWorldId)
                    {
                        _checkedWorldId = world;
                        _fatesCheckedOnWorld.Clear();
                    }
                    _fatesCheckedOnWorld.Add(_objective.Id);
                    MarkSameZoneUnspawnedFatesChecked((uint)Plugin.ClientState.TerritoryType);
                }
                DebugLog.Verbose($"Rotating off '{_objective.DisplayName}'; re-selecting");
                _state = State.SelectObjective;
                return;

            case ExecutorStatus.ManualStop:
                var manualReason = (_activeExecutor as IManualStop)?.ManualStopReason;
                StopWith(string.IsNullOrWhiteSpace(manualReason)
                    ? "当前步骤需要手动处理后再次 /relic start。"
                    : manualReason);
                return;

            case ExecutorStatus.Complete:
                DebugLog.Verbose($"Step {_stepIndex + 1}/{_objective.Steps.Count} ({step.Type}) complete");
                _activeExecutor.Stop(_ctx);
                if (_objective.Completion.Kind == CompletionKind.FateSlot)
                    _fatesCheckedOnWorld.Remove(_objective.Id);
                _consecutiveFailures = 0; // real progress; clear the backoff counter
                _lastFailedObjectiveId = string.Empty;
                _stepIndex++;
                if (_stepIndex >= _objective.Steps.Count)
                {
                    // Steps exhausted. For procedural objectives (no game-memory
                    // flag) record completion so they are not re-selected.
                    if (_objective.Completion.Kind == CompletionKind.AllStepsDone)
                    {
                        if (_objective.ActiveAtSequence >= 0)
                        {
                            // Sequence-driven (quest path): mark done in-memory only, so the
                            // engine waits for the game's quest sequence to advance instead
                            // of re-running this step. Not persisted, so a repeated relic
                            // re-runs the path.
                            _pathDone.Add(_objective.Id);
                        }
                        else if (_objective.Stage == RelicStage.Relic)
                        {
                            // Base-relic generated objective (beastmen / trial): in-memory
                            // only. Running a step (e.g. queuing a trial) is NOT proof the
                            // quest credited it, so persisting completion would mark the part
                            // done forever and halt the next launch. The in-session flag only
                            // stops it being re-selected within this run; the quest sequence
                            // is the real completion authority (IsAllStepsComplete).
                            _relicRan.Add(_objective.Id);
                        }
                        else
                        {
                            _proceduralDone.Add(_objective.Id);
                            if (!_ctx.Config.CompletedProceduralObjectives.Contains(_objective.Id))
                                _ctx.Config.CompletedProceduralObjectives.Add(_objective.Id);
                        }
                    }
                    _state = State.SelectObjective;
                }
                else
                {
                    BeginStep();
                }
                return;

            case ExecutorStatus.Failed:
                _activeExecutor.Stop(_ctx);

                // A failed accept means the giver did not offer that quest. Remember it so the next
                // pass moves on to the stage's other work instead of re-flying to the same NPC until
                // the 3-strike backoff halts a run that still had dungeons to do.
                // Per STEP, not per objective: the accept objective is a sweep of every takeable quest,
                // so the one that failed is the one this step was for. Blaming the objective's headline
                // quest would blacklist the wrong quest and re-try the failed one forever.
                if (step.Type == StepType.AcceptBravesQuest && QuestForStep(step) is { Length: > 0 } failed)
                    _bravesAcceptFailed.Add(failed);

                // Same for a failed report: the NPC would not (or could not) advance the quest, which
                // in practice means this step also wants the vendor/crafted/seals items the engine does
                // not farm. Nothing about that changes by driving there again, so remember the attempt
                // and let the stage's other work continue instead of spending all three strikes on the
                // same round trip and halting a run that still had dungeons to do. Keyed on the
                // objective id, which carries the quest AND its sequence, so the quest's NEXT step is a
                // different objective and gets its own attempt. Cleared by Start.
                if (step.Type == StepType.BravesReport)
                    _bravesReportFailed.Add(_objective.Id);

                // A failed Atma -> Animus enhancement is EVIDENCE, not just a failure. We send the run
                // to Jalzahn first precisely because he is the only one who can say whether the
                // complete note on this weapon is its own or a previous relic's leftover -- so when he
                // will not do it, that is the answer, and the next selection buys book 1 instead of
                // re-trying forever and stopping on the 3-strike backoff with nothing learned.
                // Tolerated twice first, because his turn-in submenu is a SEAM and one menu hiccup
                // must not cost 500 poetics and nine books.
                if (_objective.Completion.Kind == CompletionKind.AnimusUpgraded
                    && _animusUpgradeTriedWeaponId != 0)
                {
                    // 前置条件失败（战斗/坐骑/坠落导致无法换装、或没有合法落点）不是加尔赞的
                    // 回答，绝不能据此去买第 1 本书。停下来让玩家处理后继续。
                    if (_activeExecutor is IPreconditionFailure { PreconditionFailed: true })
                    {
                        StopWith("无法更换装备或无法落地：角色可能仍在战斗、坐骑或下落状态。" +
                                 "请脱离战斗/下坐骑后 /relic start；不要购买黄道文书。");
                        return;
                    }

                    _animusUpgradeFailures++;
                    if (_animusUpgradeFailures >= AnimusUpgradeFailuresBeforeBookRun)
                    {
                        // 只有"记录明确指向另一把武器"时才允许走买书 1 的昂贵兜底。若这些书就是
                        // 当前武器的（AnimusWrapWeaponId 与尝试的武器一致），连续失败更可能是
                        // 菜单/确认问题，绝不能花 500 诗学 + 9 本书重来，直接停下让玩家处理。
                        if (AnimusWrapWeaponId != 0 && AnimusWrapWeaponId == _animusUpgradeTriedWeaponId)
                        {
                            StopWith($"魂灵强化连续失败 {_animusUpgradeFailures} 次，但记录显示黄道文书属于" +
                                     $"当前武器 {_animusUpgradeTriedWeaponId}。为避免误买第 1 本书，已停止。" +
                                     "请手动在加尔赞处完成魂晶强化后 /relic start。");
                            return;
                        }

                        _animusUpgradeRefusedWeaponId = _animusUpgradeTriedWeaponId;
                        DebugLog.Warn($"The 魂晶 -> 魂灵 enhancement failed {_animusUpgradeFailures} times for weapon " +
                                      $"{_animusUpgradeTriedWeaponId}; taking that as 加尔赞 declining it, so the " +
                                      "complete Relic Note belongs to a previous relic. Buying book 1 to start this " +
                                      "weapon's own 黄道文书 run. If that is wrong -- the books really are " +
                                      "done and something else broke -- stop the run and check the menu lines logged above.");
                    }
                }

                // Count consecutive failures of the same objective; stop after a few
                // instead of re-selecting it forever (the Novus "stall").
                if (_objective.Id == _lastFailedObjectiveId)
                    _consecutiveFailures++;
                else
                {
                    _lastFailedObjectiveId = _objective.Id;
                    _consecutiveFailures = 1;
                }

                if (_consecutiveFailures >= MaxConsecutiveFailures)
                {
                    StopWith($"'{_objective.DisplayName}' 连续失败 {_consecutiveFailures} 次；为避免死循环已停止。" +
                             "新星镶嵌请从 /relic novus 窗口进行（未开启自动镶嵌时控制器不会执行镶嵌）。");
                    return;
                }

                DebugLog.Warn($"Step {_stepIndex + 1}/{_objective.Steps.Count} ({step.Type}) failed; re-planning ({_consecutiveFailures}/{MaxConsecutiveFailures})");
                _state = State.SelectObjective;
                return;
        }
    }

    // The aetheryte the built-in Atma farm teleports to for a given atma item id, read off that
    // zone's own objective (its AetheryteTeleport step), so the tracker's click-to-teleport and the
    // farm always agree on where a zone starts. 0 when the atma is unknown or its data file is not
    // loaded. Cheap: twelve objectives with two steps each, called only while the tracker is drawn.
    public uint AetheryteForAtma(uint atmaItemId)
    {
        if (atmaItemId == 0)
            return 0;
        foreach (var o in _objectives)
        {
            if (o.Stage != RelicStage.Atma
                || o.Completion.Kind != CompletionKind.ItemCount
                || o.Completion.ItemId != atmaItemId)
                continue;
            foreach (var s in o.Steps)
                if (s.Type == StepType.AetheryteTeleport && s.AetheryteId != 0)
                    return s.AetheryteId;
        }
        return 0;
    }

    // How many of this atma-farm objective's atma must be held before the zone is done and the run
    // moves to the next one. The authored JSON threshold is 1 (one atma per zone is all the Zenith ->
    // Atma enhancement consumes); Config.AtmaPerZone raises it for a player banking spare sets for
    // repeat relics, since every extra atma of a zone can only be farmed IN that zone. Never below the
    // authored threshold, so a data file that asks for more still gets it.
    private int AtmaTarget(RelicObjective o)
        => Math.Max(o.Completion.Threshold, Math.Max(1, _ctx.Config.AtmaPerZone));

    private void BeginStep()
    {
        var step = _objective!.Steps[_stepIndex];
        if (!_executors.TryGetValue(step.Type, out var exec))
            throw new InvalidOperationException($"No executor registered for {step.Type}");

        _activeExecutor = exec;
        _ctx.StepStartTicks = Environment.TickCount64;
        _ctx.Landing.Reset();

        // Book-FATE wait window for this attempt: on the FIRST pass through a book's FATEs (this one
        // has not rotated off yet this run, so it is not in _fateCheckedTick) only glance briefly and
        // move to the next in order; on later passes wait the full configured window (default 120s)
        // for it to spawn. While the cross-world scan is active the window comes from
        // WorldHopWaitMinutes instead. Left at 0 for non-FATE steps and the Atma "any FATE" mode
        // (which ignores it and never rotates), so the executor falls back to Config.FateRotateSeconds.
        var worldHopScan = RefreshWorldHopScanActive(force: true);
        _ctx.FateWaitSeconds = step.Type == StepType.ParticipateFate && step.FateId != 0
            ? BookFateWaitSeconds(_objective, worldHopScan)
            : 0;
        _ctx.FateWaitElapsedMs = 0;

        DebugLog.Verbose($"Begin step {_stepIndex + 1}/{_objective.Steps.Count}: {step.Type}");
        exec.Start(step, _ctx);
    }

    // 骑士是两件套：某个阶段"完成"要两件都持有（手上/兵装库/背包），而不是只看装备的那把。
    // 必须与各 *UpgradeExecutor.IsUpgraded 的 Paladin 分支一致，否则会出现执行器完成、控制器
    // 重选目标、每帧循环的卡死。
    private static bool PaladinPairDone(RelicStage stage)
        => BaseRelicState.ActiveRelicJob() == RelicJob.Paladin
           && GameState.HeldRelicPieceCount(stage) >= 2;

    // Authoritative completion check, never a proxy event (DESIGN.md 5.4).
    // Slot kinds read RelicNote directly; verified against current CS.
    private bool IsObjectiveComplete(RelicObjective o)
    {
        var c = o.Completion;
        return c.Kind switch
        {
            CompletionKind.MonsterSlot => GameState.MonsterProgress(c.Slot) >= c.Threshold,
            CompletionKind.DungeonSlot => GameState.IsDungeonComplete(c.Slot),
            CompletionKind.FateSlot => GameState.IsFateComplete(c.Slot),
            CompletionKind.LeveSlot => GameState.IsLeveComplete(c.Slot),
            // Atma farms are the ItemCount objectives with a user-facing target: the zone is done (and
            // the run moves to the next zone) once Config.AtmaPerZone of THAT zone's atma are held.
            // Every other ItemCount objective keeps its authored threshold.
            CompletionKind.ItemCount => GameState.InventoryCount(c.ItemId)
                >= (o.Stage == RelicStage.Atma ? AtmaTarget(o) : c.Threshold),
            // Braves dungeon drops are Key Items (KeyItems container), read via KeyItemCount --
            // GetInventoryItemCount (used by ItemCount) never scans that container.
            CompletionKind.KeyItemCount => GameState.KeyItemCount(c.ItemId) >= c.Threshold,
            // Dynamic, user-set target so the Alexandrite farm re-arms whenever the
            // held count drops below the configured goal (lets you go back and farm
            // more). Target of 0 or less means "never auto-complete" (endless).
            CompletionKind.AlexandriteCount =>
                (_ctx.Config.AlexandriteTarget > 0 &&
                 GameState.InventoryCount(Data.NovusData.AlexandriteItemId) >= _ctx.Config.AlexandriteTarget)
                // The farm exists only to feed the melds, and melding SPENDS the stock (one Alexandrite
                // per meld), so a finished scroll leaves the count at ~0 -- which reads as "re-arm" and
                // would send the run back to treasure maps forever, with the Novus enhancement waiting
                // behind it. Once the scroll is at its cap (or the weapon is already Novus) there is
                // nothing left to spend it on, so the farm is done regardless of the count.
                || Novus.NovusScrollState.IsScrollFull(_ctx.Config)
                || GameState.EquippedRelicStage() >= RelicStage.Novus,
            CompletionKind.RelicItem => GameState.EquippedRelicItemId() == c.ExpectedRelicItemId,
            // Full gauge, OR the weapon has already been upgraded to Nexus (the Light was consumed into
            // the upgrade, so a Nexus weapon has no gauge to fill). The second clause stops a manual
            // re-visit pinned to the Nexus stage from re-farming Light on a Nexus weapon after the
            // upgrade -- Auto is already covered by the equipped-tier filter, but Manual mode skips it.
            CompletionKind.LightGauge =>
                GameState.IsLightGaugeFull() || GameState.AllHeldNovusLightFull()
                || GameState.EquippedRelicStage() >= RelicStage.Nexus,
            // The Zenith -> Atma enhancement is done once the equipped weapon proves the Atma tier
            // (job-agnostic; the 12 atmas are consumed by the trade, so never read the item count).
            // 骑士两件套：两件都到手才算完成；其它职业仍看装备的武器。下同。
            CompletionKind.AtmaUpgraded => PaladinPairDone(RelicStage.Atma) || GameState.EquippedRelicStage() >= RelicStage.Atma,
            // The Atma -> Animus enhancement is done once the equipped weapon proves the Animus tier
            // (job-agnostic; the 9 books are consumed by the trade, so never read the item count).
            // 骑士是两件套（剑 + 盾），两件都变成魂灵才算完成；其它职业仍是"装备的武器到魂灵"。
            // 必须与 AnimusUpgradeExecutor.IsUpgraded 一致，否则执行器完成、控制器又重选，死循环。
            CompletionKind.AnimusUpgraded => PaladinPairDone(RelicStage.Animus) || GameState.EquippedRelicStage() >= RelicStage.Animus,
            // The Sphere Scroll is at its cap, from the game's own infused counter (recorded whenever
            // the scroll's window is open, so hand-melding counts). Also true once the weapon is
            // already Novus: the trade consumes the scroll, so there is nothing left to read and the
            // melding work must not re-arm behind a finished stage.
            CompletionKind.SphereScrollFull =>
                Novus.NovusScrollState.IsScrollFull(_ctx.Config) || GameState.EquippedRelicStage() >= RelicStage.Novus,
            // The Animus -> Novus enhancement is done once the equipped weapon proves the Novus tier
            // (job-agnostic; the Sphere Scroll is consumed by the trade, so never read an item count).
            CompletionKind.NovusUpgraded => PaladinPairDone(RelicStage.Novus) || GameState.EquippedRelicStage() >= RelicStage.Novus,
            // A Braves stage quest is in hand. Not IsQuestComplete: the four material quests are
            // repeatable and a completed one must be re-accepted for the next weapon.
            CompletionKind.BravesQuestAccepted => Steps.BravesAcceptExecutor.IsInHand(o.BravesQuest),
            // Nothing outstanding is on a retainer (or auto-withdraw is off, which makes this a no-op
            // rather than a stall). Live-read, so it re-arms if more materials are entrusted later.
            CompletionKind.BravesMaterialsFetched => Steps.FetchBravesMaterialsExecutor.Wanted(_ctx).Count == 0,
            CompletionKind.NexusSoulglazed => Steps.NexusSoulglazeGate.IsComplete(),
            // The Novus -> Nexus upgrade is done once a Nexus-tier weapon is HELD: Jalzahn enhances
            // the weapon UNEQUIPPED and hands the Nexus back into the bags, so an equipped-only
            // read would keep re-selecting the finished objective (the executor completes on held,
            // and this must agree with it or the two loop each other). Paladin: sword + shield.
            CompletionKind.NexusUpgraded =>
                BaseRelicState.ActiveRelicJob() == RelicJob.Paladin
                    ? GameState.HeldRelicPieceCount(RelicStage.Nexus) >= 2
                    : GameState.HeldRelicPieceCount(RelicStage.Nexus) >= 1
                      || GameState.EquippedRelicStage() >= RelicStage.Nexus,
            // The Furnace trade is done once no bare base relic remains for the active job and a
            // Zenith weapon is equipped/held (handles Paladin sword + shield pair).
            CompletionKind.ZenithTraded =>
                !GameState.ActiveJobHasBareBaseRelic()
                && (Data.RelicWeaponStages.IsZenithWeapon(GameState.EquippedRelicItemId())
                    || GameState.EquippedRelicStage() >= RelicStage.Atma),
            CompletionKind.StageQuestDone =>
                c.QuestId != 0
                && (GameState.IsQuestComplete(c.QuestId)
                    || (c.StopAtSequence > 0 && GameState.QuestSequence(c.QuestId) >= c.StopAtSequence)),
            CompletionKind.BravesUpgraded =>
                BaseRelicState.ActiveRelicJob() == RelicJob.Paladin
                    ? GameState.HeldRelicPieceCount(RelicStage.Braves) >= 2
                    : GameState.HeldRelicPieceCount(RelicStage.Braves) >= 1
                      || GameState.EquippedRelicStage() >= RelicStage.Braves,
            CompletionKind.ZetaUpgraded =>
                BaseRelicState.ActiveRelicJob() == RelicJob.Paladin
                    ? GameState.HeldRelicPieceCount(RelicStage.Zeta) >= 2
                    : GameState.HeldRelicPieceCount(RelicStage.Zeta) >= 1
                      || GameState.EquippedRelicStage() >= RelicStage.Zeta,
            CompletionKind.MahatmaGauge => GameState.IsZetaFarmComplete(),
            // Animus book auto-advance: done once the active book is no longer the finished one. Uses
            // "different", not "greater", because a repeat-relic restart wraps from the last book (9)
            // back to book 1 -- a DECREASE a strict greater-than would never see complete. The != 0
            // guard ignores a transient no-note read.
            CompletionKind.RelicNoteAdvanced => GameState.ActiveRelicNoteId() != c.Book && GameState.ActiveRelicNoteId() != 0,
            // Procedural (the engine ran the steps) OR quest-aware: a base-relic part the
            // player finished manually, or that the relic quest has already advanced past,
            // is complete even if the engine never ran it -- so it is not re-farmed.
            CompletionKind.AllStepsDone => IsAllStepsComplete(o),
            _ => false,
        };
    }

    // Completion for an AllStepsDone (procedural) objective. Base-relic (Relic-stage) parts
    // are quest-authoritative: complete when the relic quest has passed the part, OR a
    // one-time quest duty (the Hydra) is already cleared, OR the engine ran the part THIS
    // run. They deliberately never read the PERSISTED procedural flag -- a queued trial that
    // did not credit must stay retryable, otherwise the run halts on the next launch with the
    // part wrongly marked done (the "no objective remains at sequence N" stall). Other stages
    // keep the persisted flag, since their steps are real work only the engine performs.
    private bool IsAllStepsComplete(RelicObjective o)
    {
        if (o.Stage == RelicStage.Relic)
            return BaseRelicState.IsPartCompleteByQuest(o)
                   || (o.OneTimeDutyContentId != 0 && GameState.IsDutyCompleted(o.OneTimeDutyContentId))
                   || _relicRan.Contains(o.Id);
        return _proceduralDone.Contains(o.Id);
    }
}
