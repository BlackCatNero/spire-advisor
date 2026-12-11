using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Driver.Combat;

namespace SpireAdvisor.Decisions;

public enum ScanState
{
    /// <summary>No run, game over, main menu.</summary>
    NoRun,

    /// <summary>Kept for older call sites. Multiplayer runs are scanned as the local player and no longer use this state.</summary>
    Multiplayer,

    /// <summary>The game is busy (animation, enemy turn, room change, an action executing): no decision point.</summary>
    Busy,

    /// <summary>A decision point the host would advance without asking the policy (one action, or a gold reward).</summary>
    Auto,

    /// <summary>A decision point the policy is asked at.</summary>
    Ask,
}

public sealed class ScanResult
{
    public ScanState State;
    public string Note = "";
    public Decision Decision = null!;

    /// <summary>Auto: the index of the action the host applies.</summary>
    public int AutoIndex = -1;

    public CardSelectBuilder? Selection;

    /// <summary>Auto: a click the real UI needs and the host does not have (it is not counted as a host auto step).</summary>
    public bool UiOnly;

    /// <summary>Map peek: player pressed M to view the map while an uncompleted room/reward UI sits underneath.</summary>
    public bool MapPeek;
}

/// <summary>
/// Finds the decision point the real client is at and builds the host's Decision for it (single seat), in the host's
/// priority order (DRIVER-API.md 5.2): an open selection prompt first, then the map, the reward screen, the combat,
/// the room. The central rules of RunDriver.Ask are applied (frame extensions, abandon filter, canonical sort, auto
/// gold, auto single). Main thread only.
/// </summary>
public sealed class Scanner
{
    private readonly Decision _d = new Decision();
    private readonly MapContext _map = new MapContext();
    private readonly CombatContext _combat = new CombatContext();
    private readonly RewardContext _reward = new RewardContext();
    private readonly CardRewardContext _cardReward = new CardRewardContext();
    private readonly List<CardRewardAlternative> _exposed = new List<CardRewardAlternative>(4);
    private readonly ShopContext _shop = new ShopContext();
    private readonly RestContext _rest = new RestContext();
    private readonly TreasureContext _treasure = new TreasureContext();
    private readonly EventContext _event = new EventContext();
    private readonly CrystalContext _crystal = new CrystalContext();
    private readonly BundleContext _bundle = new BundleContext();
    private readonly ConfirmContext _confirm = new ConfirmContext();
    private readonly ScanResult _result = new ScanResult();
    private readonly SpireAdvisor.Advisor.FrameSource _frames;

    private CardSelectBuilder? _selection;
    private RunState? _run;
    private ulong _missingSelSerial;
    private ulong _missingSelSinceMs;

    public Player? LocalPlayer { get; private set; }

    public RunContext? Context { get; private set; }

    public readonly EpisodeCounters Counters = new EpisodeCounters();

    /// <summary>Changes whenever a new run is attached (the frame header's episode id).</summary>
    public int Episode { get; private set; }

    public Scanner(SpireAdvisor.Advisor.FrameSource frames)
    {
        _frames = frames;
        _result.Decision = _d;
    }

    /// <summary>The seat this client is playing. Single player is Players[0]. Multiplayer uses LocalContext, then the synchronizers' local player.</summary>
    public static Player? GetLocalPlayer(RunState? run)
    {
        if (run == null || run.Players.Count == 0)
        {
            return null;
        }
        if (run.Players.Count == 1)
        {
            return run.Players[0];
        }
        try
        {
            Player? me = LocalContext.GetMe(run.Players);
            if (me != null)
            {
                return me;
            }
        }
        catch
        {
        }
        ulong? netId = LocalContext.NetId;
        if (netId.HasValue)
        {
            for (int i = 0; i < run.Players.Count; i++)
            {
                if (run.Players[i].NetId == netId.Value)
                {
                    return run.Players[i];
                }
            }
        }
        try
        {
            RunManager? rm = RunManager.Instance;
            Player? fromSync = rm?.EventSynchronizer?.LocalPlayer
                ?? rm?.RestSiteSynchronizer?.LocalPlayer
                ?? rm?.RewardsSetSynchronizer?.LocalPlayer
                ?? rm?.TreasureRoomRelicSynchronizer?.LocalPlayer;
            if (fromSync != null)
            {
                return fromSync;
            }
        }
        catch
        {
        }
        return run.Players[0];
    }

    private static readonly Dictionary<Type, bool> s_modifiesGoldCache = new Dictionary<Type, bool>();

    private static bool RelicModifiesGoldGained(RelicModel relic)
    {
        Type t = relic.GetType();
        if (s_modifiesGoldCache.TryGetValue(t, out bool cached))
        {
            return cached;
        }
        System.Reflection.MethodInfo? m1 = t.GetMethod(nameof(AbstractModel.ModifyGoldGained));
        System.Reflection.MethodInfo? m2 = t.GetMethod(nameof(AbstractModel.AfterGoldGained));
        bool modifies = (m1 != null && m1.DeclaringType != typeof(AbstractModel) && m1.DeclaringType != typeof(RelicModel))
            || (m2 != null && m2.DeclaringType != typeof(AbstractModel) && m2.DeclaringType != typeof(RelicModel));
        s_modifiesGoldCache[t] = modifies;
        return modifies;
    }

    private bool DeferAutoGoldFor(Decision d)
    {
        if (!_frames.Encoder.Options.UseBowlerHatOrderFix || d.Kind != DecisionKind.Reward)
        {
            return false;
        }
        List<LegalAction> actions = d.Actions;
        for (int i = 0; i < actions.Count; i++)
        {
            GameRef src = actions[i].Source;
            if (src.Kind == RefKind.Reward && src.Reward is RelicReward rr && rr.Relic != null && RelicModifiesGoldGained(rr.Relic))
            {
                return true;
            }
        }
        return false;
    }

    public RunContext? EnsureRunContext(bool fromHook = false)
    {
        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        if (run == null)
        {
            return null;
        }
        if (!ReferenceEquals(run, _run))
        {
            _run = run;
            Context = new RunContext(run, Counters);
            Episode++;
            _selection = null;
            SelectionCapture.PruneForRun(run);
            AsyncActivityTracker.Clear();
            if (!fromHook)
            {
                DrawKnowledgeTracker.ResetTransientState();
            }
        }
        return Context;
    }

    public ScanResult Scan()
    {
        ScanResult r = _result;
        r.AutoIndex = -1;
        r.Selection = null;
        r.UiOnly = false;
        r.MapPeek = false;
        r.Note = "";
        RunManager rm = RunManager.Instance;
        RunState? run = rm.DebugOnlyGetState();
        if (run == null || NRun.Instance == null)
        {
            if (run == null)
            {
                _run = null;
                Context = null;
                LocalPlayer = null;
                _frames.Encoder.ProjectedPlayer = null;
                _frames.ClassProvider.ProjectedPlayer = null;
                _selection = null;
                SelectionCapture.PruneForRun(null);
                AsyncActivityTracker.Clear();
                DrawKnowledgeTracker.ResetTransientState();
            }
            else
            {
                EnsureRunContext();
                LocalPlayer = GetLocalPlayer(run);
            }
            r.State = ScanState.NoRun;
            return r;
        }
        EnsureRunContext();
        if (rm.HasRunEnded || NOverlayStack.Instance?.Peek() is NGameOverScreen)
        {
            r.State = ScanState.NoRun;
            r.Note = "game over";
            return r;
        }
        if (run.IsGameOver)
        {
            // Guard against transient HP==0 frames during Fairy in a Bottle / Lizard Tail revivals.
            r.State = ScanState.Busy;
            r.Note = "reviving";
            return r;
        }
        Player? me = LocalPlayer = GetLocalPlayer(run);
        if (me == null)
        {
            r.State = ScanState.Busy;
            r.Note = "no local player";
            return r;
        }
        bool isMultiplayer = run.Players.Count > 1;
        _frames.Encoder.ProjectedPlayer = isMultiplayer ? me : null;
        _frames.ClassProvider.ProjectedPlayer = isMultiplayer ? me : null;
        r.State = ScanState.Busy;
        if (isMultiplayer)
        {
            int slot = run.GetPlayerSlotIndex(me);
            var ready = rm.ActChangeSynchronizer._readyPlayers;
            if (slot >= 0 && slot < ready.Count && ready[slot])
            {
                r.Note = "waiting for act change";
                return r;
            }
        }
        if (rm.IsChangingRooms || (NMapScreen.Instance?.IsTraveling ?? false))
        {
            r.Note = "room change";
            return r;
        }
        bool built;
        var openModal = NModalContainer.Instance?.OpenModal;
        if (openModal != null)
        {
            if (openModal is NAbandonRunConfirmPopup abandon
                && GodotObject.IsInstanceValid(abandon)
                && abandon._mainMenuNode == null
                && abandon._verticalPopup != null
                && GodotObject.IsInstanceValid(abandon._verticalPopup)
                && NCapstoneContainer.Instance?.InUse != true
                && !rm.IsPaused)
            {
                WinHistory.Fill(run, Counters);
                EventModel? activeEvent = run.CurrentRoom is EventRoom ? rm.EventSynchronizer.GetEventForPlayer(me) : null;
                _confirm.Key = ConfirmKeys.AbandonRun;
                _confirm.SourceModel = activeEvent;
                _d.Reset(DecisionKind.Confirm, null, actingSeat: 0, context: _confirm);
                _d.Add(Verb.ChooseOption, 0, GameRef.OfConfirm(false));
                _d.Add(Verb.ChooseOption, 0, GameRef.OfConfirm(true), flags: ActionFlags.Abandon);
                built = true;
            }
            else
            {
                r.Note = "popup";
                return r;
            }
        }
        else
        {
            if (NCapstoneContainer.Instance?.InUse == true || rm.IsPaused)
            {
                r.Note = "paused";
                return r;
            }
            WinHistory.Fill(run, Counters);
            built = BuildDecision(rm, run, me, isMultiplayer, r);
        }
        if (!built)
        {
            return r;
        }
        Decision d = _d;
        d.Episode = Context!;
        if (d.Kind is DecisionKind.Map or DecisionKind.Shop or DecisionKind.Rest or DecisionKind.Event or DecisionKind.Reward or DecisionKind.Treasure)
        {
            RoomDecisions.ExtendPotions(run, me, d);
        }
        d.Seal(allowAbandon: false);
        if (d.Actions.Count == 0)
        {
            r.Note = "no legal action";
            return r;
        }
        if (!DeferAutoGoldFor(d))
        {
            for (int i = 0; i < d.Actions.Count; i++)
            {
                if ((d.Actions[i].Flags & ActionFlags.AutoGold) != 0)
                {
                    r.State = ScanState.Auto;
                    r.AutoIndex = i;
                    return r;
                }
            }
        }
        if (d.Actions.Count == 1)
        {
            r.State = ScanState.Auto;
            r.AutoIndex = 0;
            r.UiOnly |= d.Kind == DecisionKind.CardSelect && _selection != null && _selection.UiConfirmOnly;
            r.Selection = d.Kind == DecisionKind.CardSelect ? _selection : null;
            return r;
        }
        r.State = ScanState.Ask;
        r.Selection = d.Kind == DecisionKind.CardSelect ? _selection : null;
        return r;
    }

    private static bool Quiet(RunManager rm, Player me, bool isMultiplayer)
    {
        return !rm.ActionExecutor.IsRunning && rm.ActionExecutor.CurrentlyRunningAction == null
            && CombatReadiness.IsQueueQuietFor(rm.ActionQueueSet, me, isMultiplayer);
    }

    private bool BuildDecision(RunManager rm, RunState run, Player me, bool isMultiplayer, ScanResult r)
    {
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();

        // P1: a selection prompt the local seat is waiting for. Another seat's prompt is ignored.
        SelectionPrompt? prompt = SelectionCapture.TopFor(me);
        if (prompt != null)
        {
            IReadOnlyCollection<CardModel>? selected = OpenSelection(prompt, top);
            if (selected == null)
            {
                NMapScreen? travelMap = NMapScreen.Instance;
                bool mapTravel = travelMap != null && GodotObject.IsInstanceValid(travelMap) && travelMap.IsOpen && travelMap.IsTravelEnabled;
                if (mapTravel)
                {
                    SpireAdvisor.Log.Warn($"dropping orphaned selection prompt {prompt} while travelable map is open");
                    SelectionCapture.Drop(prompt);
                    _selection = null;
                    _missingSelSerial = 0;
                    _missingSelSinceMs = 0;
                    prompt = null;
                }
                else
                {
                    ulong nowTicks = Time.GetTicksMsec();
                    if (_missingSelSerial != (ulong)prompt.Serial)
                    {
                        _missingSelSerial = (ulong)prompt.Serial;
                        _missingSelSinceMs = nowTicks;
                    }
                    else if (Quiet(rm, me, isMultiplayer) && nowTicks >= _missingSelSinceMs && nowTicks - _missingSelSinceMs >= 5000)
                    {
                        SpireAdvisor.Log.Warn($"dropping orphaned selection prompt {prompt} after 5s without an open selection screen");
                        SelectionCapture.Drop(prompt);
                        _selection = null;
                        _missingSelSerial = 0;
                        _missingSelSinceMs = 0;
                        prompt = null;
                    }
                    if (prompt != null)
                    {
                        r.Note = "selection screen opening";
                        return false;
                    }
                }
            }
            if (prompt != null && selected != null)
            {
                _missingSelSerial = 0;
                _missingSelSinceMs = 0;
                if (prompt.Kind == CardSelectKind.ChooseACard && top is NChooseACardSelectionScreen choose)
                {
                    ulong nowTicks = Time.GetTicksMsec();
                    if (choose._screenComplete || choose._openedTicks == 0 || nowTicks < choose._openedTicks || nowTicks - choose._openedTicks <= 350)
                    {
                        r.Note = "card select";
                        return false;
                    }
                }
                if (_selection == null || !ReferenceEquals(_selection.Prompt, prompt))
                {
                    _selection = new CardSelectBuilder(prompt, Context!, _frames.ClassProvider, 0);
                }
                _selection.Build(_d, selected, 0);
                return true;
            }
        }
        _selection = null;
        _missingSelSerial = 0;
        _missingSelSinceMs = 0;

        NMapScreen? mapFirst = NMapScreen.Instance;
        if (mapFirst != null && GodotObject.IsInstanceValid(mapFirst) && mapFirst.IsOpen)
        {
            if (mapFirst.IsTravelEnabled)
            {
                if (isMultiplayer && rm.MapSelectionSynchronizer.GetVote(me).HasValue)
                {
                    r.Note = "waiting for map votes";
                    return false;
                }
                if (!Quiet(rm, me, isMultiplayer))
                {
                    r.Note = "busy";
                    return false;
                }
                r.MapPeek = top is NRewardsScreen peekReward && !rm.RewardsSetSynchronizer.IsRewardsSetCompleted(peekReward._rewardsSet);
                return RoomDecisions.Map(run, _map, _d);
            }
            r.Note = "map preview";
            return false;
        }

        switch (top)
        {
            case NCardRewardSelectionScreen crs:
                return CardRewardDecision(crs, top, r);
            case NChooseABundleSelectionScreen bs:
                if (bs._completionSource == null || bs._completionSource.Task.IsCompleted || !Quiet(rm, me, isMultiplayer))
                {
                    r.Note = "bundle";
                    return false;
                }
                RoomDecisions.Bundle(me, bs._bundles, bs._canSkip, _bundle, _d);
                return true;
            case NCrystalSphereScreen cs when cs._entity.DivinationCount > 0:
                if (!Quiet(rm, me, isMultiplayer))
                {
                    r.Note = "crystal sphere";
                    return false;
                }
                RoomDecisions.Crystal(cs._entity, _crystal, _d);
                return true;
        }

        if (top is NRewardsScreen rw)
        {
            if (!GodotObject.IsInstanceValid(rw) || rw.IsQueuedForDeletion())
            {
                r.Note = "rewards";
                return false;
            }
            RewardsSet set = rw._rewardsSet;
            if (set == null || !ReferenceEquals(set.Player, me))
            {
                r.Note = "rewards";
                return false;
            }
            if (isMultiplayer)
            {
                if (rw._waitingForOtherPlayersOverlay is Control waiting && GodotObject.IsInstanceValid(waiting) && waiting.Visible)
                {
                    r.Note = "waiting for teammates";
                    return false;
                }
                Control? combatWait = NCombatRoom.Instance?._waitingForOtherPlayersOverlay;
                if (combatWait != null && GodotObject.IsInstanceValid(combatWait) && combatWait.Visible)
                {
                    r.Note = "waiting for teammates";
                    return false;
                }
            }
            bool completed = rm.RewardsSetSynchronizer.IsRewardsSetCompleted(set);
            if ((completed && !rw._isTerminal) || !Quiet(rm, me, isMultiplayer) || AsyncActivityTracker.HasPendingRewardInSet(set))
            {
                r.Note = "rewards";
                return false;
            }
            if (isMultiplayer && completed && rw._isTerminal && !Assist.Clickable(rw._proceedButton))
            {
                r.Note = "waiting for teammates";
                return false;
            }
            _reward.Set = set;
            _reward.Terminal = rw._isTerminal;
            RoomDecisions.Reward(run, set, _reward, _d);
            return true;
        }

        // Unknown overlay screen (or finished Crystal Sphere still animating before Proceed enables):
        // do NOT fall through to P2/P3 behind the overlay.
        if (top is NCrystalSphereScreen csDone)
        {
            if (csDone._proceedButton == null || !GodotObject.IsInstanceValid(csDone._proceedButton) || !csDone._proceedButton.IsEnabled)
            {
                r.Note = "crystal sphere";
                return false;
            }
        }
        else if (top != null)
        {
            r.Note = "overlay";
            return false;
        }

        if (isMultiplayer)
        {
            Control? combatWait = NCombatRoom.Instance?._waitingForOtherPlayersOverlay;
            if (combatWait != null && GodotObject.IsInstanceValid(combatWait) && combatWait.Visible)
            {
                r.Note = "waiting for teammates";
                return false;
            }
        }

        // P2: combat
        CombatManager cm = CombatManager.Instance;
        if (cm.IsInProgress)
        {
            NotReady why = CombatDecision.Enumerate(cm, rm, me, _combat, _d.Reset(DecisionKind.Combat, null, actingSeat: 0, context: _combat));
            if (why != NotReady.Ready)
            {
                r.Note = why.ToString();
                return false;
            }
            NPlayerHand? hand = NPlayerHand.Instance;
            if (hand != null && hand.IsInCardSelection)
            {
                r.Note = "hand selection";
                return false;
            }
            return true;
        }

        // P3: the room
        if (!Quiet(rm, me, isMultiplayer))
        {
            r.Note = "busy";
            return false;
        }
        NRun nrun = NRun.Instance!;
        NEventRoom? ev = nrun.EventRoom;
        if (ev != null && run.CurrentRoom is EventRoom)
        {
            EventModel? model = rm.EventSynchronizer.GetEventForPlayer(me);
            if (model == null)
            {
                r.Note = "event loading";
                return false;
            }
            bool sharedEvent = rm.EventSynchronizer.IsShared;
            if ((!isMultiplayer || sharedEvent) && rm.EventSynchronizer._pendingOptionTasks.Exists(t => !t.IsCompleted))
            {
                r.Note = "event option running";
                return false;
            }
            if (isMultiplayer && sharedEvent && rm.EventSynchronizer.GetPlayerVote(me).HasValue)
            {
                r.Note = "waiting for event votes";
                return false;
            }
            if (model is FakeMerchant fm && !fm.StartedFight)
            {
                if (fm.Inventory == null || fm.Inventory._purchaseInFlight)
                {
                    r.Note = "fake merchant";
                    return false;
                }
                RoomDecisions.FakeMerchantShop(fm, _shop, _d);
                return true;
            }
            if (ev.CustomEventNode == null && ev.Layout != null && !ev.Layout.OptionButtons.Any())
            {
                r.Note = "event loading";
                return false;
            }
            if (isMultiplayer && model.IsFinished && ev.CustomEventNode == null && ev.Layout != null && !ev.Layout.OptionButtons.Any(Assist.Clickable))
            {
                r.Note = "waiting for teammates";
                return false;
            }
            return RoomDecisions.Event(model, me, _event, _d);
        }
        NRestSiteRoom? rest = nrun.RestSiteRoom;
        if (rest != null && run.CurrentRoom is RestSiteRoom)
        {
            if (rest._roomExiting)
            {
                r.Note = "rest";
                return false;
            }
            List<NRestSiteButton> restButtons = Assist.FindAll<NRestSiteButton>(rest);
            if (restButtons.Exists(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && b._executingOption))
            {
                r.Note = "rest";
                return false;
            }
            if (!RoomDecisions.Rest(run, me, _rest, _d))
            {
                r.Note = "rest";
                return false;
            }
            bool anyEnabled = false;
            for (int i = 0; i < _d.Actions.Count; i++)
            {
                LegalAction act = _d.Actions[i];
                if (act.Verb == Verb.Proceed)
                {
                    if (rest.ProceedButton != null && GodotObject.IsInstanceValid(rest.ProceedButton) && rest.ProceedButton.IsEnabled)
                    {
                        anyEnabled = true;
                        break;
                    }
                }
                else if (act.Verb == Verb.ChooseOption)
                {
                    if (restButtons.Exists(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && b.IsEnabled && ReferenceEquals(b.Option, act.Source.RestOption)))
                    {
                        anyEnabled = true;
                        break;
                    }
                }
            }
            if (!anyEnabled)
            {
                r.Note = isMultiplayer ? "waiting for teammates" : "rest";
                return false;
            }
            return true;
        }
        NMerchantRoom? merchant = nrun.MerchantRoom;
        if (merchant != null && run.CurrentRoom is MerchantRoom)
        {
            string? wait = RoomDecisions.Shop(me, run, rm.MerchantSynchronizer.GetInventoryFor(me), _shop, _d);
            if (wait != null)
            {
                r.Note = wait;
                return false;
            }
            return true;
        }
        NTreasureRoom? treasure = nrun.TreasureRoom;
        if (treasure != null && run.CurrentRoom is TreasureRoom troom)
        {
            return TreasureDecision(rm, me, isMultiplayer, treasure, troom, r);
        }
        r.Note = "no decision";
        return false;
    }

    private static CardReward? FindCardRewardInList(IEnumerable<Reward>? rewards, NCardRewardSelectionScreen screen)
    {
        if (rewards == null)
        {
            return null;
        }
        foreach (Reward reward in rewards)
        {
            if (reward is CardReward card && ReferenceEquals(card._currentlyShownScreen, screen))
            {
                return card;
            }
            if (reward is LinkedRewardSet linked)
            {
                CardReward? nested = FindCardRewardInList(linked.Rewards, screen);
                if (nested != null)
                {
                    return nested;
                }
            }
        }
        return null;
    }

    private bool CardRewardDecision(NCardRewardSelectionScreen screen, IOverlayScreen top, ScanResult r)
    {
        if (!GodotObject.IsInstanceValid(screen) || screen.IsQueuedForDeletion())
        {
            r.Note = "card reward";
            return false;
        }
        if (screen._completionSource == null || screen._completionSource.Task.IsCompleted)
        {
            r.Note = "card reward";
            return false;
        }
        CardReward? reward = null;
        if (NOverlayStack.Instance?._overlays is { } overlays)
        {
            foreach (IOverlayScreen o in overlays)
            {
                if (o is NRewardsScreen rs && GodotObject.IsInstanceValid(rs) && rs._rewardsSet != null)
                {
                    reward = FindCardRewardInList(rs._rewardsSet.Rewards, screen);
                    if (reward != null)
                    {
                        break;
                    }
                }
            }
        }
        if (reward == null && _run != null && LocalPlayer != null)
        {
            int slot = _run.GetPlayerSlotIndex(LocalPlayer);
            var states = RunManager.Instance.RewardsSetSynchronizer._rewardStates;
            if (slot >= 0 && slot < states.Count)
            {
                var stack = states[slot].rewardsStack;
                for (int i = stack.Count - 1; i >= 0 && reward == null; i--)
                {
                    reward = FindCardRewardInList(stack[i].set?.Rewards, screen);
                }
            }
        }
        if (reward == null)
        {
            r.Note = "card reward without its reward";
            return false;
        }
        RoomDecisions.CardReward(reward, screen._options, screen._extraOptions, _cardReward, _exposed, _d);
        return true;
    }

    private bool TreasureDecision(RunManager rm, Player me, bool isMultiplayer, NTreasureRoom node, TreasureRoom room, ScanResult r)
    {
        var relicsSync = rm.TreasureRoomRelicSynchronizer;
        IReadOnlyList<RelicModel>? relics = relicsSync.CurrentRelics;
        if (node._isRelicCollectionOpen)
        {
            if (isMultiplayer)
            {
                int slot = _run != null ? _run.GetPlayerSlotIndex(me) : -1;
                bool voted = relicsSync._predictedVote != null && relicsSync._predictedVote.voteReceived;
                if (!voted && slot >= 0 && slot < relicsSync._votes.Count)
                {
                    voted = relicsSync.GetPlayerVote(me).voteReceived;
                }
                if (voted)
                {
                    r.Note = "waiting for treasure votes";
                    return false;
                }
            }
            if (relics == null || relics.Count == 0)
            {
                r.Note = "relic picking";
                return false;
            }
            RoomDecisions.Treasure(room, TreasurePhase.Relic, relics, false, _treasure, _d);
            return true;
        }
        if (node._proceedButtonState == NTreasureRoom.ProceedButtonState.Proceed)
        {
            if (isMultiplayer && !Assist.Clickable(node.ProceedButton))
            {
                r.Note = "waiting for teammates";
                return false;
            }
            if (AsyncActivityTracker.HasPendingRelicObtain())
            {
                r.Note = "relic obtain";
                return false;
            }
            RoomDecisions.Treasure(room, TreasurePhase.Relic, Array.Empty<RelicModel>(), true, _treasure, _d);
            return true;
        }
        if (node._chestButton.IsEnabled)
        {
            RoomDecisions.Treasure(room, TreasurePhase.Chest, Array.Empty<RelicModel>(), false, _treasure, _d);
            return true;
        }
        r.Note = "chest opening";
        return false;
    }

    /// <summary>
    /// The current selection of the screen that shows this prompt, or null while that screen is not open yet
    /// (hand prompts: NPlayerHand in selection mode; the others: their overlay on top of the stack).
    /// </summary>
    private static IReadOnlyCollection<CardModel>? OpenSelection(SelectionPrompt p, IOverlayScreen? top)
    {
        switch (p.Kind)
        {
            case CardSelectKind.Hand:
            case CardSelectKind.HandDiscard:
            case CardSelectKind.HandUpgrade:
            {
                NPlayerHand? hand = NPlayerHand.Instance;
                return hand != null && hand.IsInCardSelection ? hand._selectedCards : null;
            }
            case CardSelectKind.ChooseACard:
                return top is NChooseACardSelectionScreen ? Array.Empty<CardModel>() : null;
            default:
                return top switch
                {
                    NSimpleCardSelectScreen s => s._selectedCards,
                    NCombatPileCardSelectScreen s => s._selectedCards,
                    NDeckUpgradeSelectScreen s => s._selectedCards,
                    NDeckTransformSelectScreen s => s._selectedCards,
                    NDeckEnchantSelectScreen s => s._selectedCards,
                    NDeckCardSelectScreen s => s._selectedCards,
                    _ => null,
                };
        }
    }
}
