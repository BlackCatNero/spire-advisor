using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireHost.Driver;

namespace SpireAdvisor.Game;

/// <summary>
/// Watchable, human-paced auto-play driver (toggled live via F10, disabled by default).
/// Executes the advisor's Top-1 recommendation strictly through the game's normal UI entry points
/// with configurable pacing delays and optional auto-restart (disabled by default).
/// Never modifies saves, profiles, or RNG seeds.
/// </summary>
public sealed class AutoPlay
{
    public bool Enabled { get; set; }
    public bool AutoRestart { get; set; }
    public string Character { get; set; } = "AUTO";
    public int Ascension { get; set; } = -1;

    public int CombatCardMs { get; set; } = 650;
    public int CombatEndTurnMs { get; set; } = 800;
    public int MapMs { get; set; } = 1500;
    public int MacroMs { get; set; } = 1500;
    public int CardSelectMs { get; set; } = 900;
    public int ShopOpenMs { get; set; } = 800;
    public int AutoProceedMs { get; set; } = 500;
    public int GameOverMs { get; set; } = 4000;
    public int MenuStartMs { get; set; } = 2500;
    public int HoverClearMs { get; set; } = 1000;
    public int DoubleClickGuardMs { get; set; } = 3500;

    private ulong _pendingSig;
    private double _executeAtMs;
    private string _plannedLabel = "";

    private ulong _lastExecSig;
    private double _lastExecMs;

    private double _gameOverSeenMs = -1;
    private double _menuSeenMs = -1;
    private bool _restarting;
    private RunState? _handledGameOverRun;
    private NMerchantInventory? _openedShopInventory;
    private string _lastRunCharacter = "";
    private int _lastRunAscension = -1;

    // Hover-tooltip hygiene during auto-play (never hijacks OS mouse cursor)
    private bool _hasMousePos;
    private Vector2 _lastMousePos;
    private double _lastHumanMouseMoveMs = -10000;
    private Control? _lastClearedHoverControl;

    public bool IsRestarting => _restarting;

    public AutoPlay(Config cfg)
    {
        Enabled = cfg.AutoplayEnabled;
        ApplyConfig(cfg);
    }

    /// <summary>Applies live configuration changes (e.g. from the in-game settings panel) immediately.</summary>
    public void ApplyConfig(Config cfg)
    {
        AutoRestart = cfg.AutoplayAutoRestart;
        Character = string.IsNullOrWhiteSpace(cfg.AutoplayCharacter) ? "AUTO" : cfg.AutoplayCharacter.Trim().ToUpperInvariant();
        Ascension = Math.Clamp(cfg.AutoplayAscension, -1, 10);
        CombatCardMs = Math.Clamp(cfg.AutoplayDelayCombatCardMs, 50, 15000);
        CombatEndTurnMs = Math.Clamp(cfg.AutoplayDelayCombatEndTurnMs, 50, 15000);
        MapMs = Math.Clamp(cfg.AutoplayDelayMapMs, 50, 30000);
        MacroMs = Math.Clamp(cfg.AutoplayDelayMacroMs, 50, 30000);
        CardSelectMs = Math.Clamp(cfg.AutoplayDelayCardSelectMs, 50, 15000);
        ShopOpenMs = Math.Clamp(cfg.AutoplayDelayShopOpenMs, 100, 15000);
        AutoProceedMs = Math.Clamp(cfg.AutoplayDelayAutoProceedMs, 50, 15000);
        GameOverMs = Math.Clamp(cfg.AutoplayDelayGameOverMs, 500, 30000);
        MenuStartMs = Math.Clamp(cfg.AutoplayDelayMenuStartMs, 500, 30000);
        HoverClearMs = Math.Clamp(cfg.AutoplayHoverClearMs, 0, 10000);
        DoubleClickGuardMs = Math.Clamp(cfg.AutoplayDoubleClickGuardMs, 500, 15000);
    }

    public void ResetPending()
    {
        _pendingSig = 0;
        _plannedLabel = "";
        _gameOverSeenMs = -1;
        _menuSeenMs = -1;
        _handledGameOverRun = null;
    }

    public void Tick(AdvisorLoop loop, double nowMs, bool suppressHoverClear = false)
    {
        // Always remember the player's actual character & ascension even before F10 Auto-Play is turned on,
        // so Auto-Restart ("AUTO" / -1) seamlessly continues the same character & ascension after game over.
        RunState? observedRun = RunManager.Instance.DebugOnlyGetState();
        if (observedRun != null && observedRun.Players.Count > 0)
        {
            string? entry = observedRun.Players[0].Character?.Id.Entry;
            if (!string.IsNullOrWhiteSpace(entry))
            {
                _lastRunCharacter = entry.ToUpperInvariant();
            }
            _lastRunAscension = Math.Clamp(observedRun.AscensionLevel, 0, 10);
        }

        if (!Enabled)
        {
            ResetPending();
            _hasMousePos = false;
            _lastClearedHoverControl = null;
            return;
        }
        if (!suppressHoverClear && HoverClearMs > 0)
        {
            UpdateHoverHygiene(nowMs);
        }
        if (_restarting)
        {
            return;
        }

        RunState? run = RunManager.Instance.DebugOnlyGetState();
        // Guard against transient HP==0 frames during Fairy in a Bottle / Lizard Tail revivals:
        // RunState.IsGameOver only checks Players.All(p => p.Creature.IsDead), whereas RunManager.HasRunEnded
        // is set only after the run genuinely ends.
        bool isRealGameOver = run != null && (RunManager.Instance.HasRunEnded || (run.IsGameOver && NOverlayStack.Instance?.Peek() is NGameOverScreen));
        if (run != null && !isRealGameOver)
        {
            _handledGameOverRun = null;
        }

        if (run != null && isRealGameOver)
        {
            _pendingSig = 0;
            _menuSeenMs = -1;
            if (!AutoRestart || ReferenceEquals(_handledGameOverRun, run))
            {
                return;
            }
            if (_gameOverSeenMs < 0)
            {
                _gameOverSeenMs = nowMs;
                Log.Info("autoplay: game over detected, will restart after summary");
            }
            int initialWait = Math.Clamp(Math.Min(GameOverMs, 2200), 600, 3000);
            if (nowMs - _gameOverSeenMs >= initialWait)
            {
                _restarting = true;
                _handledGameOverRun = run;
                _gameOverSeenMs = -1;
                _ = HandleGameOverAndRestartAsync();
            }
            return;
        }
        _gameOverSeenMs = -1;

        if (run == null)
        {
            _openedShopInventory = null;
            _pendingSig = 0;
            if (AutoRestart && (NGame.Instance?.MainMenu?.IsVisibleInTree() ?? false))
            {
                if (_menuSeenMs < 0)
                {
                    _menuSeenMs = nowMs;
                }
                if (nowMs - _menuSeenMs >= MenuStartMs)
                {
                    _restarting = true;
                    _menuSeenMs = -1;
                    _ = StartFromMainMenuAsync();
                }
            }
            else
            {
                _menuSeenMs = -1;
            }
            return;
        }
        _menuSeenMs = -1;

        if (_openedShopInventory != null && (!TryGetActiveShop(out NMerchantInventory? activeShopInv, out _) || !ReferenceEquals(activeShopInv, _openedShopInventory)))
        {
            _openedShopInventory = null;
        }

        if (Assist.Running)
        {
            return;
        }

        ScanResult? scan = loop.LastScan;
        if (scan == null || scan.State is ScanState.NoRun or ScanState.Multiplayer or ScanState.Busy)
        {
            _pendingSig = 0;
            return;
        }

        Decision d = scan.Decision;
        int targetRow;
        bool isAuto = scan.State == ScanState.Auto;
        if (isAuto)
        {
            targetRow = scan.AutoIndex;
        }
        else
        {
            JsonObject? reply = loop.AskReply;
            if (reply == null || loop.AskDecision == null || !ReferenceEquals(loop.AskDecision, d))
            {
                _pendingSig = 0;
                return;
            }
            if (reply["actions"] is not JsonArray arr || arr.Count == 0)
            {
                return;
            }
            targetRow = (int)arr[0]!["row"]!;
        }

        if (targetRow < 0 || targetRow >= d.Actions.Count)
        {
            return;
        }

        // Include frame content hash & CardSelect pick progress so consecutive clicks on the same duplicate card class
        // (e.g. picking 2 Defends in a multi-card Transform screen) never stall on the anti-double-click guard,
        // while an unchanged frame still blocks accidental double-clicks.
        ulong pickedSalt = d.Context is CardSelectContext csc ? ((ulong)(uint)csc.Picked.Count * 0x9E3779B97F4A7C15UL) : 0UL;
        ulong sig = d.ShapeHash()
            ^ (loop.DecisionHash * 0xBF58476D1CE4E5B9UL)
            ^ pickedSalt
            ^ ((ulong)(uint)targetRow << 32)
            ^ (isAuto ? 0x8000000000000000UL : 0UL);
        if (sig == 0)
        {
            sig = 1;
        }

        // Anti-double-click guard: never re-fire the exact same decision signature within DoubleClickGuardMs.
        if (sig == _lastExecSig && nowMs - _lastExecMs < DoubleClickGuardMs)
        {
            _pendingSig = 0;
            return;
        }

        if (sig != _pendingSig)
        {
            int delay = d.Kind == DecisionKind.Shop && NeedsShopInventoryOpen(d.Actions[targetRow].Verb)
                ? Math.Clamp(MacroMs / 3, 250, 550)
                : ComputeDelayMs(d, targetRow, scan);
            _pendingSig = sig;
            _executeAtMs = nowMs + delay;
            _plannedLabel = Labels.Of(d, targetRow);
            return;
        }

        if (nowMs < _executeAtMs)
        {
            return;
        }

        // Shop / Fake Merchant UX: always open the inventory first (even when leaving without buying)
        // so items & highlight box are visible and purchases never happen from outside the UI.
        if (d.Kind == DecisionKind.Shop && TryOpenShopInventoryFor(d.Actions[targetRow].Verb))
        {
            int afterOpenDelay = d.Actions[targetRow].Verb == Verb.Proceed
                ? Math.Clamp(Math.Max(ShopOpenMs + 700, Math.Min(MacroMs, 1800)), 900, 15000)
                : Math.Clamp(ShopOpenMs, 100, 15000);
            _executeAtMs = nowMs + afterOpenDelay;
            return;
        }

        _lastExecSig = sig;
        _lastExecMs = nowMs;
        _pendingSig = 0;
        _lastHumanMouseMoveMs = -10000;
        _lastClearedHoverControl = null;
        Log.Info($"autoplay click: {d.Kind}{(isAuto ? "/auto" : "")} -> {_plannedLabel}");
        Assist.Apply(d, targetRow);
    }

    private void UpdateHoverHygiene(double nowMs)
    {
        try
        {
            Viewport? vp = NGame.Instance?.GetViewport();
            if (vp == null)
            {
                return;
            }
            bool focused = DisplayServer.WindowIsFocused();
            Vector2 pos = vp.GetMousePosition();
            if (!_hasMousePos)
            {
                _hasMousePos = true;
                _lastMousePos = pos;
            }
            else if (focused && pos.DistanceSquaredTo(_lastMousePos) > 4f)
            {
                _lastMousePos = pos;
                _lastHumanMouseMoveMs = nowMs;
                _lastClearedHoverControl = null;
                return;
            }
            if (!focused || (nowMs - _lastHumanMouseMoveMs) >= HoverClearMs)
            {
                _lastClearedHoverControl = Assist.DismissStuckHoverTips(
                    releaseFocus: true,
                    unhoverParkedControl: true,
                    previouslyCleared: _lastClearedHoverControl);
            }
        }
        catch
        {
            // Non-fatal UI hygiene; never interrupt auto-play loop.
        }
    }

    private int ComputeDelayMs(Decision d, int row, ScanResult scan)
    {
        LegalAction a = d.Actions[row];
        if (d.Kind == DecisionKind.Map && a.Verb == Verb.Travel)
        {
            return MapMs;
        }
        if (scan.State == ScanState.Auto)
        {
            return scan.UiOnly ? Math.Max(220, AutoProceedMs * 2 / 3) : AutoProceedMs;
        }
        if (d.Kind == DecisionKind.Combat)
        {
            return a.Verb == Verb.EndTurn ? CombatEndTurnMs : CombatCardMs;
        }
        if (d.Kind == DecisionKind.CardSelect)
        {
            return CardSelectMs;
        }
        return MacroMs;
    }

    private static bool TryGetActiveShop(out NMerchantInventory? inv, out NMerchantButton? button)
    {
        NMerchantRoom? room = NRun.Instance?.MerchantRoom;
        if (room != null && GodotObject.IsInstanceValid(room))
        {
            inv = room.Inventory;
            button = room.MerchantButton;
            return inv != null && GodotObject.IsInstanceValid(inv);
        }
        NFakeMerchant? fake = NRun.Instance?.EventRoom?.CustomEventNode as NFakeMerchant;
        if (fake != null && GodotObject.IsInstanceValid(fake))
        {
            inv = fake.Inventory;
            button = fake.MerchantButton;
            return inv != null && GodotObject.IsInstanceValid(inv);
        }
        inv = null;
        button = null;
        return false;
    }

    private bool NeedsShopInventoryOpen(Verb verb)
    {
        if (!TryGetActiveShop(out NMerchantInventory? inv, out NMerchantButton? btn) || inv == null)
        {
            return false;
        }
        if (inv.IsOpen)
        {
            _openedShopInventory = inv;
            return false;
        }
        if (verb != Verb.ChooseOption && ReferenceEquals(_openedShopInventory, inv))
        {
            return false;
        }
        return btn != null && GodotObject.IsInstanceValid(btn) && btn.IsEnabled && btn.IsVisibleInTree();
    }

    private bool TryOpenShopInventoryFor(Verb verb)
    {
        if (!TryGetActiveShop(out NMerchantInventory? inv, out NMerchantButton? btn) || inv == null)
        {
            return false;
        }
        if (inv.IsOpen)
        {
            _openedShopInventory = inv;
            return false;
        }
        if (verb != Verb.ChooseOption && ReferenceEquals(_openedShopInventory, inv))
        {
            return false;
        }
        if (btn == null || !GodotObject.IsInstanceValid(btn) || !btn.IsEnabled || !btn.IsVisibleInTree())
        {
            return false;
        }
        btn.ForceClick();
        Assist.DismissStuckHoverTips(releaseFocus: true);
        _openedShopInventory = inv;
        return true;
    }

    private static async Task<bool> WaitUntil(Func<bool> cond, double timeoutSeconds)
    {
        double deadline = Time.GetTicksMsec() / 1000.0 + timeoutSeconds;
        while (!cond())
        {
            if (Time.GetTicksMsec() / 1000.0 > deadline)
            {
                return false;
            }
            await Assist.Frames(2);
        }
        return true;
    }

    private async Task WaitMsResponsive(int totalMs)
    {
        if (totalMs <= 0)
        {
            return;
        }
        double endTick = (double)Time.GetTicksMsec() + totalMs;
        while (Enabled && (double)Time.GetTicksMsec() < endTick)
        {
            await Assist.Frames(3);
        }
    }

    private async Task HandleGameOverAndRestartAsync()
    {
        try
        {
            NGameOverScreen? go = null;
            await WaitUntil(() => (go = NOverlayStack.Instance?.Peek() as NGameOverScreen) != null || !RunManager.Instance.IsInProgress, 20);
            if (!Enabled || !AutoRestart)
            {
                return;
            }
            if (go != null)
            {
                NGameOverContinueButton? cont = Assist.FindAll<NGameOverContinueButton>(go).FirstOrDefault();
                if (cont != null && await WaitUntil(() => GodotObject.IsInstanceValid(cont) && cont.IsEnabled && cont.IsVisibleInTree(), 20))
                {
                    if (!Enabled || !AutoRestart) return;
                    cont.ForceClick();
                }

                NReturnToMainMenuButton? mmBtn = null;
                await WaitUntil(() => !GodotObject.IsInstanceValid(go) || ((mmBtn = Assist.FindAll<NReturnToMainMenuButton>(go).FirstOrDefault()) != null && mmBtn.Visible && mmBtn.IsEnabled), 35);
                if (!Enabled || !AutoRestart)
                {
                    return;
                }
                await WaitMsResponsive(GameOverMs);
                if (!Enabled || !AutoRestart)
                {
                    return;
                }
                if (GodotObject.IsInstanceValid(go) && mmBtn != null && mmBtn.IsEnabled)
                {
                    mmBtn.ForceClick();
                }
            }

            await WaitUntil(() => !RunManager.Instance.IsInProgress, 30);
            await Assist.Frames(25);
            if (!(NGame.Instance?.MainMenu?.IsVisibleInTree() ?? false) && NGame.Instance != null)
            {
                await NGame.Instance.ReturnToMainMenu();
            }
            if (!await WaitUntil(() => NGame.Instance?.MainMenu != null && NGame.Instance.MainMenu.IsVisibleInTree(), 30))
            {
                Log.Warn("autoplay: timed out waiting for main menu after game over");
                return;
            }
            await Assist.Frames(20);
            if (Enabled && AutoRestart)
            {
                await LaunchSoloRunOnMenuAsync();
            }
        }
        catch (Exception e)
        {
            Log.Error("autoplay post-run restart failed: " + e);
        }
        finally
        {
            _restarting = false;
        }
    }

    private async Task StartFromMainMenuAsync()
    {
        try
        {
            if (Enabled && AutoRestart)
            {
                await LaunchSoloRunOnMenuAsync();
            }
        }
        catch (Exception e)
        {
            Log.Error("autoplay menu start failed: " + e);
        }
        finally
        {
            _restarting = false;
        }
    }

    private async Task LaunchSoloRunOnMenuAsync()
    {
        NMainMenu? mm = NGame.Instance?.MainMenu;
        if (mm == null || !mm.IsVisibleInTree())
        {
            return;
        }
        if (mm.SubmenuStack != null)
        {
            int guard = 0;
            while (mm.SubmenuStack.SubmenusOpen && guard++ < 6)
            {
                mm.SubmenuStack.Pop();
                await Assist.Frames(6);
            }
        }

        // Safe save protection: if an existing saved run is present, resume it instead of abandoning it.
        NButton? contBtn = mm.GetNodeOrNull<NButton>("MainMenuTextButtons/ContinueButton");
        if (contBtn != null && contBtn.Visible && contBtn.IsEnabled)
        {
            Log.Info("autoplay: resuming existing saved run via ContinueButton");
            contBtn.ForceClick();
            await WaitUntil(() => RunManager.Instance.IsInProgress && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom != null && !RunManager.Instance.IsChangingRooms, 45);
            await Assist.Frames(10);
            return;
        }

        NButton? spBtn = mm.GetNodeOrNull<NButton>("MainMenuTextButtons/SingleplayerButton");
        if (spBtn == null || !spBtn.Visible || !spBtn.IsEnabled)
        {
            Log.Warn("autoplay: SingleplayerButton not available on main menu");
            return;
        }
        string? targetChar = string.Equals(Character, "AUTO", StringComparison.OrdinalIgnoreCase)
            ? (!string.IsNullOrEmpty(_lastRunCharacter) ? _lastRunCharacter : null)
            : Character;
        int targetAscCfg = Ascension < 0 ? _lastRunAscension : Ascension;

        Log.Info($"autoplay: starting new solo run (char={targetChar ?? "KEEP_CURRENT"} asc={(targetAscCfg >= 0 ? "A" + targetAscCfg : "KEEP_CURRENT")})");
        spBtn.ForceClick();

        Control? charSel = null;
        NButton? standard = null;
        bool opened = await WaitUntil(() =>
        {
            charSel = mm.GetNodeOrNull<Control>("Submenus/CharacterSelectScreen");
            standard = mm.GetNodeOrNull<Control>("Submenus/SingleplayerSubmenu")?.GetNodeOrNull<NButton>("%StandardButton");
            return (charSel != null && charSel.Visible) || (standard != null && standard.Visible);
        }, 15);
        if (!opened || !Enabled || !AutoRestart)
        {
            return;
        }
        if (!(charSel != null && charSel.Visible) && standard != null)
        {
            standard.ForceClick();
            if (!await WaitUntil(() => mm.GetNodeOrNull<Control>("Submenus/CharacterSelectScreen")?.Visible ?? false, 15))
            {
                return;
            }
        }

        NCharacterSelectScreen? screen = mm.GetNodeOrNull<NCharacterSelectScreen>("Submenus/CharacterSelectScreen");
        if (screen == null)
        {
            return;
        }
        await Assist.Frames(6);
        Node? container = screen.GetNodeOrNull("CharSelectButtons/ButtonContainer");
        if (container != null && !string.IsNullOrEmpty(targetChar))
        {
            NCharacterSelectButton? btn = Assist.FindAll<NCharacterSelectButton>(container)
                .FirstOrDefault(b => b.Character != null && string.Equals(b.Character.Id.Entry, targetChar, StringComparison.OrdinalIgnoreCase));
            btn?.Select();
        }
        await Assist.Frames(8);
        if (screen.Lobby != null && targetAscCfg >= 0)
        {
            int targetAsc = Math.Clamp(targetAscCfg, 0, Math.Max(0, screen.Lobby.MaxAscension));
            if (screen.Lobby.Ascension != targetAsc)
            {
                screen.Lobby.SyncAscensionChange(targetAsc);
            }
        }
        await Assist.Frames(5);
        if (!Enabled || !AutoRestart)
        {
            return;
        }
        NButton? confirm = screen.GetNodeOrNull<NButton>("ConfirmButton");
        if (confirm != null && await WaitUntil(() => confirm.IsEnabled && confirm.IsVisibleInTree(), 10))
        {
            confirm.ForceClick();
            await WaitUntil(() => RunManager.Instance.IsInProgress && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom != null && !RunManager.Instance.IsChangingRooms, 45);
            await Assist.Frames(10);
        }
    }
}
