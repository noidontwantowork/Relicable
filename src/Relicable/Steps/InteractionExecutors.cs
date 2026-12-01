using System;
using Relicable.Diagnostics;
using Relicable.Model;
using Relicable.Steps.Interaction;

namespace Relicable.Steps;

// Executors that drive an NPC conversation. All share NpcInteractor for the
// approach-target-interact phases; they differ only in what (if anything) they
// pick from a list menu and how completion is confirmed.
//
// Each executor is a singleton reused across steps, but only one step runs at a
// time, so the single NpcInteractor instance is reset in Start and is safe.

// Plain talk: walk to the NPC, interact, let TextAdvance carry the dialogue,
// complete when the conversation ends.
//
// With StepData.UnequipRelicFirst it also takes the relic weapon off before talking and puts it back
// afterwards if the conversation did not consume it -- see the field's docs for why the hand-over
// needs that, and RelicStageMemo for how progress tracking survives the window.
public sealed class InteractNpcExecutor : ITaskExecutor
{
    public StepType Handles => StepType.InteractNpc;

    // The quest sequence needs a server round-trip after the conversation closes, so a turn-in
    // judged on the same tick would read as failed every single time, including every success.
    private const long QuestAdvanceGraceMs = 3000;

    private readonly NpcInteractor _npc = new();

    // The equipped weapon slots this step unequipped (0 = main hand, 1 = off hand), so Stop can put
    // back exactly what it took. Empty when the step did not unequip anything. Reset every Start:
    // the executor is a reused singleton, so a stale entry would re-equip on an unrelated turn-in.
    private readonly System.Collections.Generic.List<uint> _unequipped = new();

    // An addon stays visible for a frame or more after a click, so firing every tick double-clicks
    // into whatever replaces it. Same throttle discipline as InteractObjectExecutor's Yes/No.
    private const long DialogCooldownMs = 400;

    // How often to re-scan the armoury for the turn-in weapon and move it into a bag. The CN
    // client's hand-over list reads the BAGS only, so a weapon that landed in the armoury (a
    // main-hand swap, or a class weapon that was bought straight into the armoury) must be moved
    // before Hand Over can enable.
    private const long TurnInBagThrottleMs = 1000;

    // How often to retry taking the relic off while UnequipRelicFirst is set. The unequip is
    // blocked during mount / cutscene / combat, so it is retried here rather than once at Start.
    private const long UnequipRetryMs = 2000;

    // When the conversation ended (0 = it has not), so the grace above can be measured.
    private long _dialogueEndedAt;
    // Throttle + evidence for the hand-over window.
    private long _lastHandOver;
    private bool _handedOver;
    // Throttle for clicking a plain Talk subtitle (used when TextAdvance is off/slow).
    private long _lastTalkClick;
    // Throttles for placing the turn-in weapon into a bag and for retrying the unequip (see
    // EnsureTurnInItemReady / UnequipRelicWeapons).
    private long _lastBagMove;
    private long _lastUnequip;
    // Bags-held count of the turn-in item when this step started (after the buy step, before the
    // hand-over). The completion prompt can only be trusted once the count has dropped; requiring
    // "bags empty" is wrong because the player may carry a spare bottle.
    private int _turnInItemAtStart;
    // Last set of open dialogue addons seen, logged once per change. A turn-in that does not take
    // is almost always one whose delivery window nobody drove, and the window is gone by the time
    // we can tell -- so the chain is captured while it is up.
    private string _lastMenuSig = string.Empty;

    public void Start(StepData step, ExecutionContext ctx)
    {
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();
        _npc.Reset();
        _unequipped.Clear();
        _dialogueEndedAt = 0;
        _lastMenuSig = string.Empty;
        _lastHandOver = 0;
        _handedOver = false;
        _lastBagMove = 0;
        _lastUnequip = 0;
        _turnInItemAtStart = step.AdvancesQuestFromSequence == 19
            ? GameState.InventoryCount(Data.NovusData.RadzOilItemId)
            : 0;

        // The unequip and the move of the turn-in weapon into a bag are driven from Update now, so
        // they keep retrying while the character is still mounted / between areas / in a cutscene.
    }

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        var phase = _npc.Tick(step.NpcDataId, step.Position, ctx);

        // Capture the delivery window while it is open (see _lastMenuSig).
        var sig = DialogueMenu.OpenSignature();
        if (sig != _lastMenuSig)
        {
            _lastMenuSig = sig;
            if (!string.IsNullOrEmpty(sig))
                DebugLog.Verbose($"Turn-in (NPC {step.NpcDataId}): menus open -> {sig}");
        }

        // Drive the hand-over window. Only for a step that declares itself a turn-in, so a plain
        // conversation can never press a delivery button; and the click itself is a no-op unless the
        // game has enabled it, which it does only once the requested items are in the slots.
        if (step.AdvancesQuestFromSequence > 0)
        {
            EnsureTurnInItemReady(step);
            DriveHandOver(step);
        }

        // Advance a plain subtitle ourselves. TextAdvance normally does this, but it is a user
        // setting (and can be off), and then a Talk simply parks the step with no error. No-op
        // whenever a list/confirm owns the screen.
        if (Environment.TickCount64 - _lastTalkClick >= DialogCooldownMs
            && DialogueMenu.ClickTalkIfIdle())
            _lastTalkClick = Environment.TickCount64;

        // A plain conversation is done when it ends. A TURN-IN is not: see below.
        if (phase != InteractionPhase.Done || step.AdvancesQuestFromSequence <= 0)
            return ToStatus(phase);

        // The conversation ended. That is not evidence the hand-over happened -- the dialogue
        // closes either way -- so the witness is the quest itself: it must have moved past the
        // sequence this step exists to clear. Anything else and the run would mark the ONLY step
        // that can advance the quest as done, exclude it from selection, and then stop asking the
        // player to go report to Gerolt by hand.
        var job = BaseRelic.BaseRelicState.ActiveRelicJob();
        var liveSeq = BaseRelic.BaseRelicState.RelicQuestSequenceFor(job);
        // 255 (0xFF) is the game's final/turn-in sequence: the quest parks there for the whole last
        // hand-over until it actually lands, so "255 > N" is NOT proof the delivery went through.
        // Treat it as done only once the quest itself is complete; otherwise fall through and keep
        // retrying instead of marking the only step that can advance the quest as done.
        var advanced = liveSeq == 255
            ? GameState.IsQuestComplete(BaseRelic.BaseRelicState.RelicQuestIdFor(job))
            : liveSeq == 0 || liveSeq > step.AdvancesQuestFromSequence;
        if (advanced)
            return ExecutorStatus.Complete; // advanced (or the quest finished outright)

        var now = Environment.TickCount64;
        if (_dialogueEndedAt == 0)
            _dialogueEndedAt = now;
        if (now - _dialogueEndedAt < QuestAdvanceGraceMs)
            return ExecutorStatus.InProgress; // the sequence update is still in flight

        var diagQid = BaseRelic.BaseRelicState.RelicQuestIdFor(job);
        DebugLog.Warn($"Turn-in at NPC {step.NpcDataId}: the conversation ended but the relic quest is " +
                      $"still at sequence {liveSeq} -- the hand-over did not take. Usual causes: the item " +
                      "is not in your bags, or TextAdvance is not carrying the delivery window. Failing so " +
                      "the run retries rather than marking the step done and stalling." +
                      $" [diag] job={job} qid={diagQid} complete={GameState.IsQuestComplete(diagQid)} " +
                      $"oil={GameState.InventoryCount(Data.NovusData.RadzOilItemId)} seq={liveSeq}" +
                      (string.IsNullOrEmpty(_lastMenuSig) ? string.Empty : $" Last menus seen: {_lastMenuSig}."));
        return ExecutorStatus.Failed;
    }

    public void Stop(ExecutionContext ctx)
    {
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Disable();
        RestoreRelicWeapons();
    }

    // Press "Hand Over" on the quest delivery window, then confirm the prompt it raises.
    //
    // The confirmation is gated on having actually clicked Hand Over first (_handedOver), the same
    // guard InteractObjectExecutor puts on its coffer prompt: without it, any unrelated Yes/No that
    // happened to be up during the walk in would get a blind Yes. Only ever a confirmation of our
    // own click.
    private void DriveHandOver(StepData step)
    {
        var now = Environment.TickCount64;
        if (now - _lastHandOver < DialogCooldownMs)
            return;

        // CN client: the quest-completion prompt (JournalResult, 完成 / 取消) is the last gate. Its
        // presence is the game's own signal that the turn-in was processed, so press Complete
        // unconditionally -- the item-state check below is diagnostic only. Blocking on "the bags
        // still hold a stack" was wrong (a spare bottle is normal) and left the prompt sitting
        // unclicked forever, which is exactly the reported stuck state.
        if (DialogueMenu.IsOpen("JournalResult"))
        {
            _lastHandOver = now;
            if (!TurnInItemsConsumed(step))
                DebugLog.Warn($"[rel diag] JournalResult is up while the turn-in stack is still held " +
                              $"(oil={GameState.InventoryCount(Data.NovusData.RadzOilItemId)}); " +
                              "pressing Complete anyway -- the window itself is authoritative.");
            DialogueMenu.ConfirmJournalResult();
            DebugLog.Info("Turn-in: confirming the quest completion (JournalResult).");
            return;
        }

        // The CN Request window only auto-fills Key Items; a normal deliverable (the quenching oil,
        // the unfinished relic, a material) has to be sitting in the game's hand-over container
        // before Hand Over actually takes it. The window's HandIn container comes up EMPTY (verified
        // live: size=6, all slots id=0), so the item id cannot be read back from it -- it has to come
        // from the step. Push one matching stack in from the bags first.
        if (DialogueMenu.IsOpen("Request"))
        {
            var demand = TurnInItemIdFor(step);
            if (demand != 0 && GameState.FillHandInFromBags(demand))
                DebugLog.Info($"Turn-in: moved item {demand} into the hand-over window.");
        }

        if (DialogueMenu.HandOverRequest())
        {
            _lastHandOver = now;
            _handedOver = true;
            DebugLog.Info("Turn-in: handing over the requested items.");
            return;
        }
        // CN client: the actual hand-over confirmation is a two-entry SelectString ("是, 否"), not the
        // SelectYesno this used to gate on. Answering it is what makes the server consume the items;
        // without this the prompt timed out and the window "flashed past" with everything still in the
        // bags. Answered independently of _handedOver because the Request click is often what raised it.
        if (DialogueMenu.ConfirmSelectStringYes())
        {
            _lastHandOver = now;
            _handedOver = true;
            DebugLog.Info("Turn-in: confirming the hand-over (SelectString).");
            return;
        }
        if (_handedOver && DialogueMenu.IsOpen("SelectYesno"))
        {
            _lastHandOver = now;
            DialogueMenu.ConfirmYes();
            DebugLog.Info("Turn-in: confirming the hand-over.");
        }
    }

    // The JournalResult prompt is only safe to press once the turn-in items have actually left the
    // bags. The oil hand-over (sequence 19) is the one we can witness directly from the bag count;
    // the other turn-ins are weapons, whose removal is reported by the quest sequence instead, so
    // they are left to the post-dialogue sequence check (Update) rather than gated here.
    private bool TurnInItemsConsumed(StepData step)
    {
        if (step.AdvancesQuestFromSequence == 19)
        {
            // The oil stack is the one turn-in we can watch from the bags. A spare bottle in the
            // bags is normal, so "bags empty" is the wrong test -- the delivery happened once the
            // held count dropped AND the stack is no longer sitting in the hand-over container.
            // (The count drop alone fires the moment FillHandInFromBags moves it into HandIn, which
            // GetInventoryItemCount does not include; requiring HandIn to be empty again is what
            // separates "moved in" from "the server took it".)
            return GameState.InventoryCount(Data.NovusData.RadzOilItemId) < _turnInItemAtStart
                && !GameState.HandInContains(Data.NovusData.RadzOilItemId);
        }
        return true;
    }

    // What the CN Request window is waiting for. Its HandIn container comes up EMPTY, so the id has
    // to be derived from the step: 19 is the quenching oil, 3 the melded class weapon, 11/14 the
    // unfinished relic that was just taken off. Anything else falls back to whatever the window
    // itself names.
    private static uint TurnInItemIdFor(StepData step)
    {
        if (step.AdvancesQuestFromSequence == 19)
            return Data.NovusData.RadzOilItemId;
        if (step.AdvancesQuestFromSequence == Data.ClassWeaponSteps.DeliverSequence)
            return Data.ClassWeaponSteps.For(BaseRelic.BaseRelicState.ActiveRelicJob())?.WeaponItemId ?? 0;
        if (step.AdvancesQuestFromSequence is 11 or 14)
        {
            var job = BaseRelic.BaseRelicState.ActiveRelicJob();
            if (GameState.TryFindHeldRelic(
                    id => Data.RelicWeaponStages.IsUnfinishedForm(id)
                          && (job == RelicJob.None || Data.RelicWeaponStages.JobOf(id) == job),
                    includeEquipped: false, out _, out _, out var itemId))
                return itemId;
        }
        GameState.TryGetHandInDemand(out var demand);
        return demand;
    }

    // Move the turn-in weapon out of the armoury and into a bag before driving the delivery window.
    //
    // The CN client's quest hand-over list reads the BAGS only (GameState.MoveRelicsToBags documents
    // this: a relic left in the armoury makes the confirmation accept and then silently do nothing).
    // The base-relic weapon turn-ins put the weapon in the armoury -- the melded class weapon lands
    // there when bought (sequence 3), and a main-hand swap displaces the unfinished relic there
    // (sequences 11/14) -- so without this move the Request window opens with nothing to hand over,
    // Hand Over stays disabled, and the step fails and replays. Reported live on "复苏的上古武器"
    // sequences 3 and 14.
    private void EnsureTurnInItemReady(StepData step)
    {
        if (step.UnequipRelicFirst)
            UnequipRelicWeapons();

        // MoveRelicsToBags is self-terminating (once moved, the item is no longer in the armoury),
        // so the throttle only avoids rescanning the containers every frame.
        var now = Environment.TickCount64;
        if (now - _lastBagMove < TurnInBagThrottleMs)
            return;
        _lastBagMove = now;

        var job = BaseRelic.BaseRelicState.ActiveRelicJob();
        var moved = 0;
        if (step.AdvancesQuestFromSequence == Data.ClassWeaponSteps.DeliverSequence)
        {
            // Sequence 3 delivers the melded CLASS weapon, which is not a relic (IsRelicWeaponId is
            // false), so it has to be matched by its own item id rather than the relic scan.
            var weaponId = Data.ClassWeaponSteps.For(job)?.WeaponItemId ?? 0;
            if (weaponId != 0)
                moved = GameState.MoveRelicsToBags(id => id == weaponId);
        }
        else if (step.UnequipRelicFirst)
        {
            // Sequences 11/14 deliver the unfinished relic, which UnequipRelicWeapons has just taken
            // off. Filter by job so another job's parked relic is not dragged into the bags.
            moved = GameState.MoveRelicsToBags(id => GameState.IsRelicWeaponId(id)
                && (job == RelicJob.None || Data.RelicWeaponStages.JobOf(id) == job));
        }

        if (moved > 0)
            DebugLog.Info($"Turn-in: moved {moved} weapon(s) from the armoury to the bags so the " +
                          "hand-over list can offer them.");
    }

    // Take the relic out of both weapon slots so the turn-in UI can list it, recording the stage
    // first so planning does not read "no relic at all" while it is off. Both slots are checked
    // because the Paladin's relic is a pair (Curtana + Holy Shield) and the quest wants both.
    private void UnequipRelicWeapons()
    {
        // Throttled and re-entrant: this now runs from Update every UnequipRetryMs, so a first
        // attempt that was blocked (mount / cutscene / combat) is retried once the character
        // settles, and a successful unequip simply finds no relic equipped on the next pass.
        var now = Environment.TickCount64;
        if (now - _lastUnequip < UnequipRetryMs)
            return;
        _lastUnequip = now;

        var stage = GameState.EquippedRelicStage();
        if (stage == RelicStage.None)
            return; // nothing relic-ish equipped; the turn-in item is already loose in the bags
        RelicStageMemo.Note(stage);

        // Off hand first: unequipping the main hand can shuffle an off-hand that depends on it, so
        // taking the dependent slot off first keeps both moves predictable.
        for (var slot = 1; slot >= 0; slot--)
        {
            var id = GameState.EquippedWeaponItemId((ushort)slot);
            if (id == 0 || !GameState.IsRelicWeaponId(id))
                continue;
            var result = GameState.TryUnequipWeapon((ushort)slot, out var why);
            if (result is GameState.UnequipResult.Applied or GameState.UnequipResult.Requested)
            {
                if (!_unequipped.Contains(id))
                    _unequipped.Add(id);
                DebugLog.Info($"Turn-in: unequipped '{GameState.ItemName(id)}' so it can be handed over.");
            }
            else if (result != GameState.UnequipResult.Blocked)
            {
                // Blocked is silent here (TryUnequipWeapon already logged the reason). NoCandidate /
                // NothingToDo mean the hand-over can never list the weapon, so say so.
                DebugLog.Warn($"Turn-in: could not unequip '{GameState.ItemName(id)}' ({result} {why}). " +
                              "The hand-over will not list it -- free a slot and resume.");
            }
        }
    }

    // Put back anything we took off that is STILL held: the hand-over consumes the weapon on
    // success, so a weapon we can still find means the turn-in did not happen (aborted, failed, or
    // re-planned) and leaving the character bare-handed would strand the run -- the next step's
    // stage read would say "no relic" and the kill steps would have nothing equipped to credit.
    private void RestoreRelicWeapons()
    {
        if (_unequipped.Count == 0)
            return;
        var restored = false;
        foreach (var id in _unequipped)
        {
            if (GameState.TryFindHeldRelic(i => i == id, includeEquipped: false,
                    out var container, out var slot, out _))
            {
                GameState.TryEquipFromBag(container, slot);
                restored = true;
                DebugLog.Info($"Turn-in did not take '{GameState.ItemName(id)}'; re-equipping it.");
            }
        }
        _unequipped.Clear();
        // Either the weapon is back on (the live read is authoritative again) or it was handed over
        // (there is nothing to stand in for). Both mean the memo has done its job.
        if (restored)
            RelicStageMemo.Clear();
    }

    internal static ExecutorStatus ToStatus(InteractionPhase phase) => phase switch
    {
        InteractionPhase.Done => ExecutorStatus.Complete,
        InteractionPhase.Failed => ExecutorStatus.Failed,
        _ => ExecutorStatus.InProgress,
    };
}

// Accept and run a Trials-of-the-Braves leve, modeled on Battlevest's flow: open
// the levemete, choose the Battlecraft category from its SelectString menu, accept
// offered leves from the GuildLeve board, then run each accepted leve to
// completion. Completion is the book's LeveSlot (RelicNote): when the target leve's
// slot is done the step finishes. If the target was not offered, running the
// accepted (filler) leves and re-opening the board rerolls the list. Gated by leve
// allowances and a cycle cap. See LeveBoard for the addon flow and accept seam.
public sealed class StartLeveExecutor : ITaskExecutor
{
    public StepType Handles => StepType.StartLeve;

    private const long TimeoutMs = 600_000;
    private const int MaxCycles = 40;
    // After AcceptMap fires, the accept needs a server round-trip before it shows in
    // QuestManager; checking on the same tick misread every success as "not accepted".
    private const long AcceptRegisterGraceMs = 2000;
    // Cap on how many ticks we retry closing the levemete board before a queued leve runs. The
    // close matches Battlevest and normally takes hold in a tick or two; the cap only guards
    // against a close we cannot drive so it proceeds instead of looping forever.
    private const int MaxCloseAttempts = 40;

    private readonly NpcInteractor _npc = new();
    private readonly LeveRunner _runner = new();
    private readonly System.Collections.Generic.Queue<uint> _toRun = new();
    private long _startTicks;
    private long _acceptFiredTicks;
    private int _cycles;
    private bool _running;
    private int _closeAttempts;
    private long _lastStateLog; // throttles the diagnostic state heartbeat
    // The leve we are currently accepting: the target, or a filler chosen to cycle the battle-leve
    // rotation when the target is not offered. 0 = accepting the target.
    private uint _pendingAccept;
    // The leve id currently handed to the runner (set at dequeue), so a completed run can tell
    // whether the TARGET or a filler just finished.
    private uint _runningLeveId;
    // When the TARGET leve's run finished (0 = it has not run yet this step). Once set, the target
    // is NOT re-accepted / re-run: a completed battle leve lingers in the accepted list, and the
    // re-queue path trusts that flag, so re-running is what produces the reported open/close spam.
    private long _targetRanAt;
    // Bound on the post-run TURN-IN phase: after the target's objective is cleared we return to the
    // levemete and "Collect Reward." to credit the book slot (the top-of-Update IsLeveComplete check
    // completes the step the instant collection credits it). If it never credits within this window
    // (e.g. a FAILED leve that has no reward to collect), Fail so the controller re-plans instead of
    // waiting forever. Generous: it covers the approach to the levemete plus the collection clicks.
    private const long CollectTimeoutMs = 90_000;
    // Last open-menu signature logged during collection, so the exact "Collect Reward." addon chain is
    // captured once per change (an in-game SEAM) without spamming the log.
    private string _lastCollectSig = string.Empty;
    // Bound on the post-collection menu-close loop: once the slot credits, the levemete's own
    // SelectString (and any reward/confirm window) is STILL open and keeps us in the NPC event, so we
    // close it before completing -- see the completion branch in Update. Kept separate from
    // _closeAttempts (the pre-run board exit) so the two loops do not share a budget.
    private int _exitCloseAttempts;
    // A rotation FILLER that just ran and is being handed in immediately, so two completed leves
    // are never left pending (the game forces the levemete trip anyway).
    private uint _collectLeveId;
    private long _collectStartedAt;

    public void Start(StepData step, ExecutionContext ctx)
    {
        ctx.TextAdvance.Enable(); // verify TextAdvance is on (used globally)
        _npc.Reset();
        _toRun.Clear();
        _running = false;
        _startTicks = Environment.TickCount64;
        _acceptFiredTicks = 0;
        _cycles = 0;
        _closeAttempts = 0;
        _pendingAccept = 0;
        _lastStateLog = 0;
        _runningLeveId = 0;
        _targetRanAt = 0;
        _lastCollectSig = string.Empty;
        _exitCloseAttempts = 0;
        _collectLeveId = 0;
        _collectStartedAt = 0;
    }

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        // Keep the global leve-return handler's window warm for the whole step, INCLUDING this
        // completion tick: the "return to the levemete?" prompt pops a beat after the slot credits
        // (below), by which point this step is Complete and torn down. Stamping here (before the
        // short-circuit) leaves the window open GraceMs past now, so Plugin.OnUpdate's LeveReturn.Tick
        // still accepts the prompt even if the run Stops immediately after the final leve. See LeveReturn.
        Interaction.LeveReturn.NoteLeveActivity();

        // Completion: the book's leve slot is done.
        var c = ctx.CurrentObjective?.Completion;
        if (c is { Kind: CompletionKind.LeveSlot } && GameState.IsLeveComplete(c.Slot))
        {
            // The slot credited (the reward was collected). But finalizing the reward window
            // (CollectReward's jr.Complete()) drops the game back to the levemete's own SelectString
            // menu, which keeps us in the NPC event -- and being in the event blocks the next step's
            // movement (the reported "errors trying to exit the leve": the follow-up teleport just
            // retries because the character is still occupied). So drive the close (bounded) until we are
            // fully out of the event, THEN complete.
            //
            // Gate on EventConditions.InEvent, NOT only AnyLeveMenuOpen(): there is a brief window where
            // JournalResult has closed but the levemete SelectString has not re-opened yet, so
            // AnyLeveMenuOpen() momentarily reads FALSE. Gating on the menu alone let the step complete in
            // that gap; the SelectString then re-opened with nothing left to close it and the character
            // sat in the event (this exact race is why the previous menu-close fix was not enough).
            // InEvent stays true across those menu transitions, so it closes the reopened SelectString
            // too. Best-effort: CloseAll cancels the SelectString / reward window / stray Yes-No; the
            // attempt cap lets us complete anyway if a close cannot be driven.
            if ((LeveBoard.AnyLeveMenuOpen() || Interaction.EventConditions.InEvent)
                && _exitCloseAttempts < MaxCloseAttempts)
            {
                _exitCloseAttempts++;
                LeveBoard.CloseAll();
                return ExecutorStatus.InProgress;
            }
            return ExecutorStatus.Complete;
        }

        // Diagnostic heartbeat (every 5s): the full decision context, so a "finishes a leve then stands
        // still" stall shows EXACTLY which branch is holding and why (is the slot credited? is the target
        // accepted? out of allowances? which NpcInteractor phase? is a menu / event still open?).
        if (Environment.TickCount64 - _lastStateLog > 5000)
        {
            _lastStateLog = Environment.TickCount64;
            var slot = c is { Kind: CompletionKind.LeveSlot } ? c.Slot : -1;
            // levequestDone (IsLevequestComplete) vs slotComplete (the RelicNote book bit) is the
            // decisive pair for "completed but never credited": levequestDone=true while
            // slotComplete=false means the leve DID finish but its book slot did not credit (a
            // slot-mapping or credit-timing problem, NOT an incomplete leve) -- and re-running the
            // finished leve, which is what looked like "flying back to redo it", cannot help.
            DebugLog.Info($"Leve step [target {step.LeveId}] state: running={_running} toRun={_toRun.Count} " +
                $"pending={_pendingAccept} slot={slot} slotComplete={(slot >= 0 && GameState.IsLeveComplete(slot))} " +
                $"levequestDone={GameState.IsLevequestComplete(step.LeveId)} " +
                $"targetAccepted={GameState.IsLeveAccepted(step.LeveId)} allowances={GameState.LeveAllowances()} " +
                $"npcPhase={_npc.Phase} menuOpen={LeveBoard.AnyLeveMenuOpen()} inEvent={Interaction.EventConditions.InEvent} " +
                $"cycles={_cycles} closeAttempts={_closeAttempts}");
        }

        if (Environment.TickCount64 - _startTicks > TimeoutMs || _cycles > MaxCycles)
        {
            DebugLog.Warn($"Leve: stopped after {_cycles} cycles");
            return ExecutorStatus.Failed;
        }

        // Run accepted leves before accepting more.
        if (_running)
        {
            if (_runner.Tick(ctx))
            {
                _running = false;
                // Record when the TARGET's run finished, so it is not re-accepted below. A filler
                // finishing leaves _targetRanAt at 0 and the rotation continues re-approaching the
                // board for the target as before.
                if (_runningLeveId == step.LeveId)
                {
                    _targetRanAt = Environment.TickCount64;
                }
                else
                {
                    // Filler: hand it in NOW, before accepting the target. Consistency: at most one
                    // completed leve is ever pending, so the collect never sweeps a second one.
                    _collectLeveId = _runningLeveId;
                    _collectStartedAt = Environment.TickCount64;
                    DebugLog.Info($"Leve {_runningLeveId}: filler finished; collecting it before the target {step.LeveId}.");
                }
                // The shared levemete NpcInteractor (_npc) and this executor's own timeout
                // (_startTicks) were both PAUSED -- not ticked -- for the whole multi-minute leve
                // run (LeveRunner can take up to 300s). Both clocks are wall-clock, so without a
                // refresh here the post-run board re-approach is charged the entire run duration and
                // times out on its FIRST tick: _npc's 60s OverallTimeout fires InteractionPhase.Failed,
                // and the 600s executor timeout can trip too. That is the reported "after the leve it
                // teleports back and then nothing happens": the re-open instantly Fails, RelicController
                // re-plans + re-teleports, and 3 such fails hit MaxConsecutiveFailures -> Stop(). A
                // completed leve -- the TARGET or a rotation FILLER (when the target is not offered) --
                // is real progress, so hand both clocks a fresh budget. This is what lets multiple
                // fillers cycle within one run to rotate the target onto the board, instead of one
                // filler per Failed. Bounded by MaxCycles so the rotation cannot loop forever; harmless
                // on the target path (the top-of-Update IsLeveComplete check completes the step the
                // instant the target credits, so this refresh only ever benefits the filler-cycling path).
                _npc.Reset();
                _startTicks = Environment.TickCount64;
            }
            return ExecutorStatus.InProgress;
        }

        // Collecting: the TARGET (the top-of-Update IsLeveComplete short-circuit then completes the
        // step) or a rotation FILLER (turn it in immediately, so at most one completed leve is ever
        // pending and the generic "Collect Reward." entry cannot sweep a second one).
        var collectId = _targetRanAt != 0 ? step.LeveId : _collectLeveId;
        if (collectId != 0)
        {
            var collectSince = _targetRanAt != 0 ? _targetRanAt : _collectStartedAt;
            if (Environment.TickCount64 - collectSince > CollectTimeoutMs)
            {
                LeveBoard.CloseAll();
                if (_targetRanAt != 0)
                {
                    DebugLog.Warn($"Leve {step.LeveId}: reward not collected / slot not credited within " +
                                  $"{CollectTimeoutMs / 1000}s (leve still accepted={GameState.IsLeveAccepted(step.LeveId)}). " +
                                  "Failing so the run re-plans. If the leve completed its objective but never credits, the " +
                                  "'Leve N collect: menus open ->' lines above show the actual 'Collect Reward.' addon chain.");
                    return ExecutorStatus.Failed;
                }

                DebugLog.Warn($"Leve {collectId}: filler reward not collected within {CollectTimeoutMs / 1000}s; " +
                              $"continuing to the target {step.LeveId} (it stays pending, but does not block).");
                _collectLeveId = 0;
                _collectStartedAt = 0;
                return ExecutorStatus.InProgress;
            }

            // Log the open collection menus once per change so the exact (offline-untestable) addon chain
            // after "Collect Reward." is captured if it stalls.
            var sig = Interaction.DialogueMenu.OpenSignature();
            if (sig != _lastCollectSig)
            {
                _lastCollectSig = sig;
                if (!string.IsNullOrEmpty(sig))
                    DebugLog.Info($"Leve {collectId} collect: menus open -> {sig}");
            }

            // Drive an open collection menu (finalize the reward / pick "Collect Reward." / pick the
            // completed leve). If none is open and we are not already in the levemete event, approach and
            // interact the levemete to open it.
            if (LeveBoard.CollectReward(Data.Sheets.LeveName(collectId)))
                return ExecutorStatus.InProgress;
            if (!LeveBoard.AnyLeveMenuOpen() && !Interaction.EventConditions.InEvent)
            {
                if (_npc.Tick(step.LevemeteDataId, step.Position, ctx) == InteractionPhase.Failed)
                    _npc.Reset(); // could not reach/interact the levemete; retry until CollectTimeoutMs
            }

            // Filler collected (left the accepted list): go back to accepting the target.
            if (_targetRanAt == 0 && !GameState.IsLeveAccepted(collectId))
            {
                DebugLog.Info($"Leve {collectId}: filler collected; continuing to the target {step.LeveId}.");
                _collectLeveId = 0;
                _collectStartedAt = 0;
                _npc.Reset();
                LeveBoard.CloseAll();
            }
            return ExecutorStatus.InProgress;
        }

        // Before running a queued leve, make sure the levemete menus actually closed. Any of the
        // GuildLeve board, the JournalDetail popup, or the levemete SelectString keeps us in the
        // NPC event, which blocks character movement, so one left open by a mistimed close stalls
        // the LeveRunner's travel ("doesn't exit the leve after accepting, gets stuck"). Retry the
        // close until none remain, then run; the attempt cap lets it proceed rather than loop if a
        // close cannot be driven. The open menus are logged once so an unexpected addon is visible.
        if (_toRun.Count > 0 && (LeveBoard.AnyLeveMenuOpen() || Interaction.EventConditions.InEvent)
            && _closeAttempts < MaxCloseAttempts)
        {
            if (_closeAttempts == 0)
                Interaction.DialogueMenu.LogOpenMenus("Leve exit (post-accept)");
            _closeAttempts++;
            LeveBoard.CloseAll();
            return ExecutorStatus.InProgress;
        }
        if (_toRun.Count > 0)
        {
            _closeAttempts = 0;
            _runningLeveId = _toRun.Dequeue();
            _runner.Reset(_runningLeveId);
            _running = true;
            return ExecutorStatus.InProgress;
        }

        // A leve we fired an accept for (the target, or a pending filler) has registered ->
        // queue it to run, then leave the board. Checked before the allowance gate: the
        // allowance was already spent on the accept, so it must still be queued.
        var pendingOrTarget = _pendingAccept != 0 ? _pendingAccept : step.LeveId;
        if (GameState.IsLeveAccepted(pendingOrTarget))
        {
            if (!_toRun.Contains(pendingOrTarget))
                _toRun.Enqueue(pendingOrTarget);
            DebugLog.Verbose($"Leve: {pendingOrTarget} accepted; queued to run");
            _pendingAccept = 0;
            _acceptFiredTicks = 0;
            _closeAttempts = 0;
            LeveBoard.CloseAll();
            _npc.Reset();
            return ExecutorStatus.InProgress;
        }

        if (GameState.LeveAllowances() <= 0)
        {
            DebugLog.Warn("Leve: out of allowances; cannot continue");
            return ExecutorStatus.Failed;
        }

        // An accept was fired: give the server a moment to register it (the check above completes
        // the hand-off the instant it does) instead of re-driving the board every tick.
        if (_acceptFiredTicks != 0 && Environment.TickCount64 - _acceptFiredTicks < AcceptRegisterGraceMs)
            return ExecutorStatus.InProgress;

        // Approach the levemete and walk the accept flow (ported from Battlevest): SelectString
        // category -> GuildLeve board -> select + AcceptMap the current accept id (the target, or a
        // filler when the target is not currently offered).
        var phase = _npc.Tick(step.LevemeteDataId, step.Position, ctx);
        if (phase == InteractionPhase.Failed)
            return ExecutorStatus.Failed;

        if (LeveBoard.CategoryOpen())
        {
            // Open the target leve's own category (the book leves are Grand Company leves, a
            // different tab than the regional battlecraft board).
            LeveBoard.SelectCategory(Data.Locations.LeveCategoryName(step.LeveId));
            return ExecutorStatus.InProgress;
        }

        if (LeveBoard.BoardOpen())
        {
            var acceptId = _pendingAccept != 0 ? _pendingAccept : step.LeveId;
            switch (LeveBoard.AcceptTarget(acceptId))
            {
                case LeveBoard.AcceptResult.Fired:
                    _acceptFiredTicks = Environment.TickCount64;
                    _cycles++;
                    _pendingAccept = acceptId; // wait for IsLeveAccepted(acceptId) above
                    break;

                case LeveBoard.AcceptResult.NotOffered:
                    _cycles++;
                    if (_pendingAccept == 0)
                    {
                        // The TARGET is not offered. Battle leves are not all shown at once and
                        // rotate as you complete them, so accept a DIFFERENT offered leve in this
                        // category, complete it, and re-check -- repeat until the target shows.
                        var filler = ResolveFiller(step);
                        if (filler != 0)
                        {
                            _pendingAccept = filler;
                            DebugLog.Info($"Leve target {step.LeveId} not offered; cycling the rotation via filler {filler}");
                            // next tick AcceptTarget(filler) accepts it
                        }
                        else
                        {
                            DebugLog.Warn($"Leve target {step.LeveId} not offered and no filler leve is available to " +
                                          "cycle the rotation (board empty, or every offered leve is already accepted/queued).");
                            LeveBoard.Close();
                            _npc.Reset();
                        }
                    }
                    else
                    {
                        // The chosen filler is no longer on the board (the list changed): drop it and
                        // re-pick from the fresh board next time.
                        _pendingAccept = 0;
                        LeveBoard.Close();
                        _npc.Reset();
                    }
                    break;

                // NotReady / Selecting: let the addons settle and try next tick.
            }
        }

        return ExecutorStatus.InProgress;
    }

    // Pick a filler leve to cycle the rotation: the highest-priority leve offered on the board that
    // is not the target, not already accepted, and not already queued. Resolved to a leve row id via
    // the Leve sheet (scoped to this levemete) so AcceptTarget can select it by name. See
    // docs/黄道文书-理符任务优化.md for the ordered tiers; ties keep the board's own order.
    private uint ResolveFiller(StepData step)
    {
        var targetName = Data.Sheets.LeveName(step.LeveId);
        var bestId = 0u;
        var bestRank = int.MaxValue;
        var bestName = string.Empty;
        foreach (var name in LeveBoard.OfferedLeveNames())
        {
            if (string.Equals(name, targetName, StringComparison.Ordinal))
                continue;
            var rank = FillerPriority(name);
            if (rank < 0)
                continue; // empty name only; 647 still runs as the target
            var id = Data.Locations.LeveIdByNameAtLevemete(name, step.LevemeteDataId);
            if (id == 0 || GameState.IsLeveAccepted(id) || _toRun.Contains(id))
                continue;
            if (rank < bestRank)
            {
                bestRank = rank;
                bestId = id;
                bestName = name;
            }
        }
        if (bestId != 0)
            DebugLog.Info($"Leve target {step.LeveId} not offered; filler priority pick {bestId} " +
                          $"'{bestName}' (tier {bestRank})");
        return bestId;
    }

    // filler 的优先级分层（数字越小越先选），与 docs/黄道文书-理符任务优化.md 保持一致。
    // -1 = 空名字。只按 LeveRunner 真能执行的机制排序；没有专用数据的条目（未收录的诱饵、
    // 巡逻或防卫）和怀柔同列最后一层，避免提前接取后超时。
    private static int FillerPriority(string name)
    {
        if (string.IsNullOrEmpty(name))
            return -1;

        // 1. 普通战斗：讨伐 / 迎击 / 歼敌 / 索敌（全杀），以及具名目标。
        if (name.Contains("讨伐任务", StringComparison.Ordinal)
            || name.Contains("迎击指令", StringComparison.Ordinal)
            || name.Contains("歼敌指令", StringComparison.Ordinal)
            || name.Contains("索敌指令", StringComparison.Ordinal)
            || Data.LeveNamedTargets.ForLeveName(name) != null)
            return 1;

        // 2. 巡逻：只有带路点数据的条目能跑。
        if (Data.LeveDestinations.ForLeveName(name) != null)
            return 2;

        // 3. 焚书：羊皮纸对象名对所有焚书任务一致。
        if (name.Contains("焚书任务", StringComparison.Ordinal))
            return 3;

        // 4. 防卫：需要护符名字数据。
        if (Data.LeveProtection.ForLeveName(name) != null)
            return 4;

        // 5. 诱饵：只有 645/650/658 有诱饵链数据。
        if (Data.LeveItemLures.ForLeveName(name) != null)
            return 5;

        // 6. 怀柔（高等级下目标易被提前打死）及无法归类的条目。
        if (name.Contains("怀柔任务", StringComparison.Ordinal))
            return 6;

        // 7. 引导：最后兜底，尽量降低可达性；只有 647/654 有路点数据。
        if (name.Contains("引导任务", StringComparison.Ordinal))
            return 7;

        return 6;
    }

    public void Stop(ExecutionContext ctx)
    {
        // Clear any leftover leve navigation so a stale destination (the leve anchor) cannot survive
        // into the next objective. The top-of-Update IsLeveComplete short-circuit can complete this
        // step without the LeveRunner ever reaching its own Finish (which stops the mesh), so after
        // the "return to a nearby aetheryte" teleport vnavmesh would otherwise route the character
        // back to the just-finished leve site. Stopping here (Stop runs on every step completion)
        // guarantees the mesh is halted on the way out regardless of which completion path fired.
        ctx.Navmesh.Stop();
        ctx.Rotation.Disable();
        // Belt-and-suspenders: close any levemete menu still open on the way out, so a teardown that
        // bypasses the completion-branch close loop (an external stop / re-plan while the collection
        // SelectString is up) cannot strand the character in the NPC event. Idempotent no-op when
        // nothing leve-related is open.
        if (LeveBoard.AnyLeveMenuOpen())
            LeveBoard.CloseAll();
    }
}

// Turn in a completed leve at the levemete. Interact and let TextAdvance carry
// the hand-in; complete when the conversation ends.
public sealed class TurnInLeveExecutor : ITaskExecutor
{
    public StepType Handles => StepType.TurnInLeve;

    private readonly NpcInteractor _npc = new();

    public void Start(StepData step, ExecutionContext ctx)
    {
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();
        _npc.Reset();
    }

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
        => InteractNpcExecutor.ToStatus(_npc.Tick(step.LevemeteDataId, step.Position, ctx));

    public void Stop(ExecutionContext ctx)
    {
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Disable();
    }
}

// Upgrade the relic at the appropriate NPC (Jalzahn / Gerolt). Interact, pick the
// upgrade option from any SelectString list, and confirm success by the equipped
// relic item id changing to the expected value. If the conversation ends without
// the upgrade taking, the step fails so the controller re-plans.
public sealed class UpgradeRelicExecutor : ITaskExecutor
{
    // A list addon stays visible for a frame or more after FireCallback, so firing
    // every tick can double-select into the same or the next menu. Same throttle
    // discipline as TreasureMap (400ms) / NpcInteractor (600ms) / LeveRunner (700ms).
    private const long MenuCooldownMs = 600;

    public StepType Handles => StepType.UpgradeRelic;

    private readonly NpcInteractor _npc = new();
    private long _lastMenuTicks;

    public void Start(StepData step, ExecutionContext ctx)
    {
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Enable();
        _npc.Reset();
        _lastMenuTicks = 0;
    }

    public ExecutorStatus Update(StepData step, ExecutionContext ctx)
    {
        // Authoritative success: the relic became the expected item.
        if (GameState.EquippedRelicItemId() == step.ExpectedRelicItemId)
            return ExecutorStatus.Complete;

        var phase = _npc.Tick(step.NpcDataId, step.Position, ctx);

        // Pick the upgrade option from the SelectString list by its configured
        // text (step.MenuOption, e.g. the stage name); fall back to the first entry.
        if (phase == InteractionPhase.InDialogue && DialogueMenu.IsOpen("SelectString")
            && Environment.TickCount64 - _lastMenuTicks >= MenuCooldownMs)
        {
            _lastMenuTicks = Environment.TickCount64;
            if (string.IsNullOrEmpty(step.MenuOption) || !DialogueMenu.SelectByText("SelectString", step.MenuOption))
                DialogueMenu.Select("SelectString", 0);
        }

        if (phase == InteractionPhase.Failed)
            return ExecutorStatus.Failed;

        // Conversation ended but the relic did not change: the upgrade did not
        // happen (wrong option, missing materials). Fail so the controller retries.
        if (phase == InteractionPhase.Done)
        {
            DebugLog.Warn($"UpgradeRelic: dialogue ended but relic is not {step.ExpectedRelicItemId}");
            return ExecutorStatus.Failed;
        }

        return ExecutorStatus.InProgress;
    }

    public void Stop(ExecutionContext ctx)
    {
        if (ctx.Config.EnableTextAdvance)
            ctx.TextAdvance.Disable();
    }
}

