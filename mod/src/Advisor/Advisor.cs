using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireAdvisor.Net;
using SpireAdvisor.Ui;
using SpireHost.Driver;

namespace SpireAdvisor.Advisor;

/// <summary>
/// Per-frame loop (SceneTree.process_frame): scan the game for a decision point, encode the public observation frame,
/// query the local inference server asynchronously, update the HUD + Top-K UI highlights, and optionally drive
/// watchable auto-play (F10). Runs on the main thread and never blocks on network I/O.
/// </summary>
public sealed class AdvisorLoop : IDisposable
{
    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly FrameSource _frames;
    private readonly Scanner _scanner;
    private readonly AdvisorClient _client;
    private readonly ManagedServer? _server;
    private readonly CaptureOverlay _overlay;
    private readonly Hud _hud;
    private readonly TopBarWinRate _topBarWinRate;
    private readonly WinRatePopup _winPopup;
    private readonly FeedbackPanel _feedback;
    private readonly MapFocus _mapFocus = new MapFocus();
    private readonly SettingsPanel _settings;
    private readonly Highlighter _marks;
    private readonly ExternalBridge _bridge;
    private double _popupLastMs;
    private string _wuppyRestNote = "";
    private readonly AutoPlay _autoPlay;
    private Key _highlightKey, _toggleKey, _detailKey, _assistKey, _autoplayKey, _settingsKey;
    private Key _combatOnlyKey, _nonCombatKey, _customKey, _feedbackKey, _mapRouteKey;
    private bool _highlightDown, _toggleDown, _detailDown, _assistDown, _autoplayDown, _settingsDown;
    private bool _combatOnlyDown, _nonCombatDown, _customDown, _feedbackDown, _mapRouteDown;
    private int _seenConnectGen = -1;
    private string _liveModelName = "";
    private string _liveModelFile = "";
    private int _liveModelVersion;
    private string _liveModelCharacter = "";
    private bool? _liveModelIsDread;
    private string _liveFrameCharacter = "";
    private string _liveSelectionMode = "auto";
    private string _liveSelectedModel = "auto";
    private string _autoSwitchError = "";
    private string _modelSwitchError = "";
    private readonly List<ModelOption> _availableModels = new List<ModelOption>();
    private long _controlSerial;
    private long _pendingSelectSerial;
    private bool _modelSwitching;
    private bool _autoPlayMismatchPaused;
    private int _rfMismatchStreak;
    private int _lastMismatchRf;
    private double _lastFrameMs;
    private CardSelectKind _shownSelKind;
    private readonly List<CardModel> _shownPicked = new List<CardModel>();
    private CardSelectBuilder? _shownSelection;
    private int _shownAutoIndex = -1;
    private readonly string _session = Guid.NewGuid().ToString("N").Substring(0, 8);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _nextScan;

    // ---- the decision point on screen ----
    private ulong _lastHash;
    private int _lastEpisode = -1;
    private int _step;
    private int _autoSteps;
    private bool _skipNextStepIncrement;
    private long _serial;
    private long _shownSerial = -1;
    private readonly List<LegalAction> _shownActions = new List<LegalAction>();
    private readonly List<string> _shownLabels = new List<string>();
    private DecisionKind _shownKind;
    private ScanState _shownState;
    private string _contextLine = "";
    private JsonObject? _reply;
    private double? _runPwin;
    private double _encodeMs;

    // ---- the previous ASKED decision, until the action taken there is known ----
    private readonly List<LegalAction> _asked = new List<LegalAction>();
    private readonly List<string> _askedLabels = new List<string>();
    private DecisionKind _askedKind;
    private CardSelectBuilder? _askedSelection;
    private int[] _askedPicked = Array.Empty<int>();
    private bool _askedOpen;
    private ulong _askedHash;
    private int _askedStep = -1;
    private int _prevAction = -1;
    private int _prevStepId = -1;
    private bool _shownMapPeek;
    private JsonObject? _askedReply;

    private string _lastError = "";
    private string _serverError = "";
    private string _autoPlayWarning = "";

    /// <summary>The current ASK decision with its reply, for assist / auto-play (null otherwise).</summary>
    public Decision? AskDecision { get; private set; }

    public JsonObject? AskReply => _shownState == ScanState.Ask && _shownSerial == _serial ? _reply : null;

    public ScanResult? LastScan { get; private set; }

    /// <summary>Incremented on every scanner Step() so AutoPlay never double-fires on a stale LastScan.</summary>
    public long ScanGeneration { get; private set; }

    /// <summary>Active run context for read-only Harmony trackers (e.g. DrawKnowledgeTracker).</summary>
    public RunContext? CurrentRunContext => _scanner.EnsureRunContext();

    /// <summary>Active run context queried inside Harmony draw-knowledge hooks (never wipes in-flight _op.Value).</summary>
    public RunContext? CurrentRunContextFromHook => _scanner.EnsureRunContext(fromHook: true);

    /// <summary>Content hash of the most recently encoded decision frame (changes on every distinct game state).</summary>
    public ulong DecisionHash => _lastHash;

    public void RequestImmediateScan() => _nextScan = 0;

    public AdvisorLoop(Config cfg, string configPath, FrameSource frames, Node root, ManagedServer? server = null)
    {
        _cfg = cfg;
        _configPath = configPath;
        _frames = frames;
        _server = server;
        _scanner = new Scanner(frames);
        _autoPlay = new AutoPlay(cfg);
        RefreshBackgroundGuard();
        _client = new AdvisorClient(cfg.ServerHost, cfg.ServerPort);
        ReloadKeys();
        _overlay = new CaptureOverlay(root);
        _overlay.Enabled = cfg.SeparateCaptureWindow;
        Node ui = _overlay.UiParent;
        _hud = new Hud(ui, cfg.HudScale, new Vector2(cfg.HudX, cfg.HudY), cfg.StartVisible, cfg.StartDetailed);
        _hud.SetKeysHint(cfg.DetailKey, cfg.ToggleKey, cfg.SettingsKey);
        _hud.SetMode(cfg.HudMode);
        _hud.SetZoom(cfg.HudZoom);
        _topBarWinRate = new TopBarWinRate(cfg.ShowTopbarWinrate);
        _winPopup = new WinRatePopup(ui, cfg.HudScale);
        _feedback = new FeedbackPanel(ui, cfg.HudScale);
        _feedback.MaxHistoryProvider = () => _cfg.FeedbackHistoryMax;
        _topBarWinRate.Clicked = () => _feedback.Toggle();
        _marks = new Highlighter(ui, cfg.HudScale) { Enabled = cfg.HighlightEnabled };
        _settings = new SettingsPanel(
            ui,
            cfg,
            configPath,
            cfg.HudScale,
            scope => _autoPlay.Enabled && _autoPlay.Scope == scope,
            (scope, en) =>
            {
                bool cur = _autoPlay.Enabled && _autoPlay.Scope == scope;
                if (cur == en)
                {
                    return;
                }
                _autoPlay.Enabled = en;
                if (en)
                {
                    _autoPlay.Scope = scope;
                }
                _autoPlay.ResetPending();
                _autoPlayWarning = "";
                _autoPlayMismatchPaused = en && IsSevereCharacterMismatch();
                RefreshBackgroundGuard();
                Log.Info("settings auto-play -> " + (en ? "ON [" + scope + "]" : "OFF") + (_autoPlayMismatchPaused ? " (paused: mismatch)" : ""));
                UpdateHeaderModel();
                UpdateMismatchWarning();
                ConnectionStatus(null);
                Render();
            },
            server);
        _bridge = new ExternalBridge();
        _bridge.Start(cfg.GuiPort);
        _autoPlay.OnAutoPaused = msg =>
        {
            _autoPlayWarning = msg;
            RefreshBackgroundGuard();
            _settings.RefreshFromConfig();
            ConnectionStatus(null);
            Render();
        };
        _settings.Changed = () =>
        {
            _autoPlay.ApplyConfig(_cfg);
            _marks.Enabled = _cfg.HighlightEnabled;
            _marks.Strength = _cfg.OpacityHighlight / 100f;
            _marks.MapStrength = _cfg.OpacityMapHighlight / 100f;
            _topBarWinRate.Enabled = _cfg.ShowTopbarWinrate;
            _topBarWinRate.Sync(IsInSoloRun());
            ApplyCaptureMode();
            _frames.CountWuppyHpLoss = _cfg.ProtectWuppyHp;
            _lastMarked = -1;
            RefreshBackgroundGuard();
            Render();
        };
        _settings.Closed = () =>
        {
            _lastMarked = -1;
            _nextScan = 0;
        };
        _settings.SelectModelRequested = RequestSelectModel;
        _settings.RefreshModelsRequested = () => RequestListModels(refresh: true);
        _settings.KeysChanged = () =>
        {
            ReloadKeys();
            _hud.SetKeysHint(_cfg.DetailKey, _cfg.ToggleKey, _cfg.SettingsKey);
            Render();
        };
        SyncSettingsModelState();
        _hud.OpenSettings = () => _settings.Toggle();
        _hud.FeedbackRequested = () => _feedback.Toggle();
        _hud.Zoomed = z =>
        {
            _cfg.HudZoom = z;
            _cfg.Save(_configPath);
        };
        _hud.ModeRequested = mode =>
        {
            _hud.SetMode(mode);
            _cfg.HudMode = _hud.Mode;
            _cfg.Save(_configPath);
            Render();
        };
        _hud.DetailRequested = () =>
        {
            _hud.ToggleDetail();
            _cfg.HudMode = _hud.Mode;
            _cfg.Save(_configPath);
            Render();
        };
        _hud.HideRequested = () =>
        {
            _hud.Toggle();
            Render();
        };
        _hud.Moved = p =>
        {
            _cfg.HudX = p.X;
            _cfg.HudY = p.Y;
            _cfg.Save(_configPath);
        };
        ApplyCaptureMode();
    }

    private void ApplyCaptureMode()
    {
        _overlay.Enabled = _cfg.SeparateCaptureWindow;
        _topBarWinRate.SetSeparate(_overlay.Enabled, _overlay.UiParent);
    }

    private void PresentOverlay()
    {
        if (!_overlay.Enabled)
        {
            if (_cfg.SeparateCaptureWindow)
            {
                _topBarWinRate.SetSeparate(false, _overlay.UiParent);
            }
            return;
        }
        _overlay.Interactive.Clear();
        _overlay.Visual.Clear();
        _hud.CopyInteractiveRects(_overlay.Interactive);
        _settings.CopyInteractiveRects(_overlay.Interactive);
        _feedback.CopyInteractiveRects(_overlay.Interactive);
        _topBarWinRate.CopyInteractiveRects(_overlay.Interactive);
        _marks.CopyVisualRects(_overlay.Visual);
        _winPopup.CopyVisualRects(_overlay.Visual);
        _overlay.ApplyShape();
        if (_cfg.SeparateCaptureWindow && !_overlay.Enabled)
        {
            _topBarWinRate.SetSeparate(false, _overlay.UiParent);
        }
    }

    public void Dispose()
    {
        try { _topBarWinRate.Dispose(); } catch { }
        try { _overlay.Dispose(); } catch { }
        try { _bridge.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
    }

    private bool IsInSoloRun()
    {
        RunManager? rm = RunManager.Instance;
        if (rm == null || !rm.IsInProgress)
        {
            return false;
        }
        RunState? state = rm.DebugOnlyGetState();
        return state != null && state.Players.Count == 1;
    }

    private void RefreshBackgroundGuard()
    {
        BackgroundGuard.SetActive(_cfg.BackgroundKeepAlive && _autoPlay.Enabled);
    }

    private static Key ParseKeyOrDefault(string? name, Key fallback) => SpireAdvisor.InputKeys.Parse(name, fallback);

    private void ReloadKeys()
    {
        _highlightKey = ParseKeyOrDefault(_cfg.HighlightKey, Key.F6);
        _detailKey = ParseKeyOrDefault(_cfg.DetailKey, Key.F7);
        _toggleKey = ParseKeyOrDefault(_cfg.ToggleKey, Key.F8);
        _assistKey = ParseKeyOrDefault(_cfg.AssistKey, Key.F9);
        _autoplayKey = ParseKeyOrDefault(_cfg.AutoplayKey, Key.F10);
        _settingsKey = ParseKeyOrDefault(_cfg.SettingsKey, Key.F11);
        _combatOnlyKey = ParseKeyOrDefault(_cfg.AutoplayCombatOnlyKey, Key.None);
        _nonCombatKey = ParseKeyOrDefault(_cfg.AutoplayNonCombatKey, Key.None);
        _customKey = ParseKeyOrDefault(_cfg.AutoplayCustomKey, Key.None);
        _feedbackKey = ParseKeyOrDefault(_cfg.FeedbackKey, Key.Tab);
        _mapRouteKey = ParseKeyOrDefault(_cfg.MapRouteKey, Key.N);
    }

    private static bool KeyDown(Key key) => key != Key.None && SpireAdvisor.InputKeys.IsDown(key);

    private void ToggleAutoPlayScope(AutoPlayScope scope)
    {
        if (_autoPlay.Enabled && _autoPlay.Scope == scope)
        {
            SetAutoplayEnabled(false);
        }
        else
        {
            _autoPlay.Scope = scope;
            if (!_autoPlay.Enabled)
            {
                SetAutoplayEnabled(true);
            }
            else
            {
                _autoPlay.ResetPending();
                _settings.RefreshFromConfig();
                UpdateHeaderModel();
                ConnectionStatus(null);
            }
        }
        Render();
    }

    /// <summary>Applies one recommended action through the game's UI entry points.</summary>
    public Action<Decision, int>? Assist;

    private bool _firstFrame = true;

    public void OnFrame()
    {
        bool didStep = false;
        try
        {
            if (_firstFrame)
            {
                _firstFrame = false;
                Log.Info("first frame");
            }
            _overlay.SyncToGame();
            double now = _clock.Elapsed.TotalMilliseconds;
            _frames.CountWuppyHpLoss = _cfg.ProtectWuppyHp;
            PollGuiCommands();
            Keys();
            CheckReconnect();
            PollControlReplies();
            PollReply();
            if (!_client.Connected && _runPwin.HasValue)
            {
                _runPwin = null;
                _topBarWinRate.SetWinRate(null);
            }
            _topBarWinRate.Sync(IsInSoloRun());
            if (now >= _nextScan)
            {
                _nextScan = now + _cfg.ScanIntervalMs;
                Step(now);
                didStep = true;
            }
            if (_settings.Visible)
            {
                if (_lastMarked >= 0)
                {
                    _marks.Clear();
                    _lastMarked = -1;
                }
            }
            else
            {
                RefreshMarks(now);
                UpdateMapFocus(now);
                _marks.Update((now - _lastFrameMs) / 1000.0);
            }
            _lastFrameMs = now;
            _settings.Tick(now);
            double popupDt = (now - _popupLastMs) / 1000.0;
            _popupLastMs = now;
            _marks.Strength = _cfg.OpacityHighlight / 100f;
            _marks.MapStrength = _cfg.OpacityMapHighlight / 100f;
            _hud.SetOpacity(_cfg.OpacityHud / 100f);
            _feedback.SetOpacity(_cfg.OpacityFeedback / 100f);
            _winPopup.Update(popupDt);
            _topBarWinRate.UpdateFlash(popupDt);
            bool mismatchPaused = _autoPlay.Enabled && IsSevereCharacterMismatch();
            if (mismatchPaused != _autoPlayMismatchPaused)
            {
                _autoPlayMismatchPaused = mismatchPaused;
                if (mismatchPaused)
                {
                    Log.Warn($"autoplay paused due to character/model mismatch (run={CurrentRunCharacterId()}, model={_liveModelCharacter}, file={_liveModelFile})");
                }
                else if (_autoPlay.Enabled)
                {
                    Log.Info($"autoplay resumed after character/model match (run={CurrentRunCharacterId()}, model={_liveModelCharacter}, file={_liveModelFile})");
                }
                UpdateHeaderModel();
                UpdateMismatchWarning();
                ConnectionStatus(null);
            }
            _autoPlay.Tick(this, now, paused: _settings.Visible || mismatchPaused || _modelSwitching);
            if (didStep)
            {
                _lastError = "";
            }
        }
        catch (Exception e)
        {
            string msg = e.GetType().Name + ": " + e.Message;
            if (msg != _lastError)
            {
                _lastError = msg;
                Log.Error("advisor loop: " + e);
            }
            _hud.SetStatus((Labels.Chinese ? "内部错误（已记录日志）: " : "internal error (logged): ") + msg);
        }
        finally
        {
            try { PublishGui(); } catch { }
            try { PresentOverlay(); } catch { }
        }
    }

    private void SetAutoplayEnabled(bool en)
    {
        if (_autoPlay.Enabled == en)
        {
            return;
        }
        _autoPlay.Enabled = en;
        _autoPlay.ResetPending();
        _autoPlayWarning = "";
        _autoPlayMismatchPaused = en && IsSevereCharacterMismatch();
        RefreshBackgroundGuard();
        Log.Info("auto-play -> " + (en ? "ON" : "OFF") + (_autoPlayMismatchPaused ? " (paused: mismatch)" : ""));
        _settings.RefreshFromConfig();
        UpdateHeaderModel();
        UpdateMismatchWarning();
        ConnectionStatus(null);
    }

    private bool ApplyResetFlags(int flags)
    {
        if (!_frames.SetResetFlags(flags))
        {
            return false;
        }
        _lastHash = 0;
        _reply = null;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _nextScan = 0;
        Log.Info($"encoder reset_flags -> {flags} (known_draw={_frames.Encoder.Options.KnownDrawPositions}, structured_refs={_frames.Encoder.Options.StructuredRefs}, public_inputs_v2={_frames.Encoder.Options.PublicInputsV2}, calc3_bits=0x{((flags >> 14) & 0x3FF):X3}, calc4={_frames.Encoder.Options.Calc4Truth}, calc5={_frames.Encoder.Options.Calc5Truth}, calc6={_frames.Encoder.Options.Calc6Truth}, calc6r5={_frames.Encoder.Options.UseCalc6r5}, calc6r6={_frames.Encoder.Options.Calc6r6Truth})");
        return true;
    }

    private void CheckReconnect()
    {
        if (!_client.Connected)
        {
            return;
        }
        int cgen = _client.ConnectGeneration;
        if (cgen == _seenConnectGen)
        {
            return;
        }
        _seenConnectGen = cgen;
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _modelSwitching = false;
        _modelSwitchError = "";
        _liveModelName = "";
        _liveModelFile = "";
        _liveModelVersion = 0;
        _liveModelCharacter = "";
        _liveModelIsDread = null;
        _liveFrameCharacter = "";
        _autoSwitchError = "";
        if (_client.Hello != null)
        {
            ApplyModelMetaFromReply(_client.Hello, isFullHello: true);
        }
        if (_client.Hello?["model"]?["tokenizer"]?["reset_flags"] is JsonValue hrf && hrf.TryGetValue(out int helloRf))
        {
            ApplyResetFlags(helloRf);
        }
        // Force immediate re-query of the current decision point after a fresh connection or server restart
        // without double-incrementing _step for the same decision.
        bool hadAskDecision = _shownState == ScanState.Ask && (_lastHash != 0 || _step > 0);
        if (hadAskDecision)
        {
            _skipNextStepIncrement = true;
        }
        _lastHash = 0;
        _reply = null;
        _serverError = "";
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _nextScan = 0;

        // Re-apply persisted manual model selection automatically on fresh server connection.
        string wanted = (_cfg.SelectedModel ?? "auto").Trim();
        if (!string.IsNullOrEmpty(wanted)
            && !string.Equals(wanted, "auto", StringComparison.OrdinalIgnoreCase)
            && (!string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(_liveModelFile, wanted, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(_liveSelectedModel, wanted, StringComparison.OrdinalIgnoreCase))))
        {
            RequestSelectModel(wanted);
        }
        else
        {
            SyncSettingsModelState();
            UpdateHeaderModel();
            UpdateMismatchWarning();
        }
    }

    private string CurrentRunCharacterId()
    {
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            return "";
        }
        try
        {
            RunState? run = RunManager.Instance?.DebugOnlyGetState();
            Player? me = Scanner.GetLocalPlayer(run);
            if (me?.Character?.Id != null)
            {
                return Labels.NormalizeCharacterId(me.Character.Id.Entry);
            }
        }
        catch { }
        return _liveFrameCharacter;
    }

    private GameMode CurrentRunGameModeEnum()
    {
        if (_shownState == ScanState.Multiplayer)
        {
            return GameMode.None;
        }
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm == null || !rm.IsInProgress || rm.HasRunEnded)
            {
                return GameMode.None;
            }
            RunState? run = rm.DebugOnlyGetState();
            if (run != null && Scanner.GetLocalPlayer(run) != null)
            {
                return run.GameMode;
            }
        }
        catch { }
        return GameMode.None;
    }

    private string CurrentRunGameMode()
    {
        GameMode gm = CurrentRunGameModeEnum();
        return gm == GameMode.None ? "" : gm.ToString();
    }

    private void RequestListModels(bool refresh)
    {
        if (!_client.Connected)
        {
            PopulateLocalFallbackModels();
            SyncSettingsModelState();
            return;
        }
        Request req = new Request { Serial = ++_controlSerial };
        req.Header["op"] = "list_models";
        req.Header["refresh"] = refresh;
        _client.PostControl(req);
    }

    private void RequestSelectModel(string target)
    {
        string normalized = string.IsNullOrWhiteSpace(target) ? "auto" : target.Trim();
        _cfg.SelectedModel = normalized;
        _modelSwitchError = "";
        if (!_client.Connected)
        {
            SyncSettingsModelState();
            return;
        }
        _modelSwitching = true;
        Request req = new Request { Serial = ++_controlSerial };
        _pendingSelectSerial = req.Serial;
        req.Header["op"] = "select_model";
        req.Header["model"] = normalized;
        if (string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string runChar = CurrentRunCharacterId();
            if (!string.IsNullOrEmpty(runChar))
            {
                req.Header["character"] = runChar;
            }
            string runMode = CurrentRunGameMode();
            if (!string.IsNullOrEmpty(runMode))
            {
                req.Header["game_mode"] = runMode;
            }
        }
        _client.PostControl(req);
        Log.Info($"requesting model switch -> {normalized}");
        SyncSettingsModelState();
        UpdateMismatchWarning();
        ConnectionStatus(null);
        Render();
    }

    private void PopulateLocalFallbackModels()
    {
        if (_server == null)
        {
            return;
        }
        List<string> files = _server.ScanLocalModelFiles();
        _availableModels.Clear();
        for (int i = 0; i < files.Count; i++)
        {
            string f = files[i];
            bool active = !string.IsNullOrEmpty(_liveModelFile) && string.Equals(f, _liveModelFile, StringComparison.OrdinalIgnoreCase);
            _availableModels.Add(new ModelOption(f, GuessCharFromFileName(f), active, false, isDread: GuessIsDreadFromFileName(f)));
        }
    }

    private static bool GuessIsDreadFromFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Contains("恐惧")) return true;
        string stem = Path.GetFileNameWithoutExtension(name);
        return Regex.IsMatch(stem, "(?<![a-z])dread(?![a-z])", RegexOptions.IgnoreCase);
    }

    private static string GuessCharFromFileName(string name)
    {
        string low = (name ?? "").ToLowerInvariant();
        if (low.Contains("defect") || low.Contains("robot") || low.Contains("故障") || low.Contains("机器人")) return "DEFECT";
        if (low.Contains("ironclad") || low.Contains("warrior") || low.Contains("铁甲") || low.Contains("战士")) return "IRONCLAD";
        if (low.Contains("fool") || low.Contains("愚者")) return "FOOL";
        if (low.Contains("regent") || low.Contains("储君")) return "REGENT";
        if (low.Contains("necrobinder") || low.Contains("necro") || low.Contains("亡灵") || low.Contains("契约师")) return "NECROBINDER";
        if (low.Contains("silent") || low.Contains("静默") || low.Contains("猎手")) return "SILENT";
        return "";
    }

    private void ApplyModelMetaFromReply(JsonObject reply, bool isFullHello)
    {
        if (reply["model"] is JsonObject mo)
        {
            string? name = (string?)mo["name"];
            if (!string.IsNullOrEmpty(name)) _liveModelName = name;
            string? file = (string?)mo["file"];
            if (!string.IsNullOrEmpty(file)) _liveModelFile = file;
            string? ch = (string?)mo["character"];
            if (!string.IsNullOrEmpty(ch)) _liveModelCharacter = Labels.NormalizeCharacterId(ch);
            else if (isFullHello) _liveModelCharacter = "";
            if (mo["version"] is JsonValue mv && mv.TryGetValue(out int mvi))
            {
                _liveModelVersion = mvi;
            }
            if (mo["is_dread"] is JsonValue mid && mid.TryGetValue(out bool midVal))
            {
                _liveModelIsDread = midVal;
            }
            else if (isFullHello)
            {
                _liveModelIsDread = null;
            }
        }
        else if (reply["model"] is JsonValue rmn && rmn.TryGetValue(out string? rmName) && !string.IsNullOrEmpty(rmName))
        {
            _liveModelName = rmName;
        }
        if (reply["version"] is JsonValue rmv && rmv.TryGetValue(out int rmVer))
        {
            _liveModelVersion = rmVer;
        }
        if (reply["model_file"] is JsonValue mf && mf.TryGetValue(out string? mfStr) && !string.IsNullOrEmpty(mfStr))
        {
            _liveModelFile = mfStr;
        }
        if (reply.ContainsKey("model_character"))
        {
            string? mc = reply["model_character"] is JsonValue mcv && mcv.TryGetValue(out string? mcs) ? mcs : null;
            _liveModelCharacter = string.IsNullOrEmpty(mc) ? "" : Labels.NormalizeCharacterId(mc);
        }
        if (reply.ContainsKey("model_is_dread"))
        {
            _liveModelIsDread = reply["model_is_dread"] is JsonValue mdv && mdv.TryGetValue(out bool mdVal) ? mdVal : null;
        }
        if (reply.ContainsKey("frame_character"))
        {
            string? fc = reply["frame_character"] is JsonValue fcv && fcv.TryGetValue(out string? fcs) ? fcs : null;
            if (!string.IsNullOrEmpty(fc))
            {
                _liveFrameCharacter = Labels.NormalizeCharacterId(fc);
            }
        }
        if (reply["selection_mode"] is JsonValue smv && smv.TryGetValue(out string? smStr) && !string.IsNullOrEmpty(smStr))
        {
            _liveSelectionMode = smStr;
        }
        if (reply["selected_model"] is JsonValue selV && selV.TryGetValue(out string? selStr) && !string.IsNullOrEmpty(selStr))
        {
            _liveSelectedModel = selStr;
        }
        if (reply.ContainsKey("auto_switch_error"))
        {
            string? err = reply["auto_switch_error"] is JsonValue ev && ev.TryGetValue(out string? es) ? es : null;
            _autoSwitchError = err ?? "";
        }
        if (reply["available_models"] is JsonArray arr)
        {
            _availableModels.Clear();
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject item) continue;
                string file = (string?)item["file"] ?? "";
                if (string.IsNullOrEmpty(file)) continue;
                string id = (string?)item["id"] ?? file;
                string ch = item["character"] is JsonValue cv && cv.TryGetValue(out string? cs) && !string.IsNullOrEmpty(cs)
                    ? Labels.NormalizeCharacterId(cs)
                    : "";
                bool active = item["active"]?.GetValue<bool>() == true;
                bool failed = item["failed"]?.GetValue<bool>() == true;
                bool isDread = item["is_dread"] is JsonValue idv && idv.TryGetValue(out bool idb) && idb;
                _availableModels.Add(new ModelOption(file, ch, active, failed, id, isDread));
            }
        }
        else if (!string.IsNullOrEmpty(_liveModelFile) && _availableModels.Count > 0)
        {
            // Keep Active indicator synced after infer auto-switches even before list_models runs.
            for (int i = 0; i < _availableModels.Count; i++)
            {
                ModelOption cur = _availableModels[i];
                bool act = string.Equals(cur.File, _liveModelFile, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cur.Id, _liveSelectedModel, StringComparison.OrdinalIgnoreCase);
                if (cur.Active != act)
                {
                    _availableModels[i] = new ModelOption(cur.File, cur.Character, act, cur.Failed, cur.Id, cur.IsDread);
                }
            }
        }
    }

    private void PollControlReplies()
    {
        while (true)
        {
            JsonObject? reply = _client.TakeControlReply(out long cserial);
            if (reply == null)
            {
                return;
            }
            if (reply["ok"]?.GetValue<bool>() != true)
            {
                string err = (string?)reply["error"] ?? "unknown error";
                Log.Warn($"control request #{cserial} failed: {err}");
                if (cserial == _pendingSelectSerial)
                {
                    _modelSwitching = false;
                    _modelSwitchError = err;
                }
                else if (_availableModels.Count == 0)
                {
                    PopulateLocalFallbackModels();
                }
                SyncSettingsModelState();
                UpdateMismatchWarning();
                ConnectionStatus(null);
                continue;
            }
            string op = (string?)reply["op"] ?? "";
            ApplyModelMetaFromReply(reply, isFullHello: op == "select_model");
            if (op == "select_model" || cserial == _pendingSelectSerial)
            {
                _modelSwitching = false;
                _modelSwitchError = "";
                _serverError = "";
                _rfMismatchStreak = 0;
                _lastMismatchRf = 0;
                if (reply["reset_flags"] is JsonValue rfv && rfv.TryGetValue(out int rf))
                {
                    ApplyResetFlags(rf);
                }
                else if (reply["model"]?["tokenizer"]?["reset_flags"] is JsonValue mrf && mrf.TryGetValue(out int mrfVal))
                {
                    ApplyResetFlags(mrfVal);
                }
                if (_shownState == ScanState.Ask && (_lastHash != 0 || _step > 0))
                {
                    _skipNextStepIncrement = true;
                }
                _lastHash = 0;
                _reply = null;
                _runPwin = null;
                _topBarWinRate.SetWinRate(null);
                _askedOpen = false;
                _askedHash = 0;
                _askedStep = -1;
                _prevAction = -1;
                _prevStepId = -1;
                _shownMapPeek = false;
                _nextScan = 0;
                Log.Info($"model switched -> file={_liveModelFile} char={_liveModelCharacter} mode={_liveSelectionMode} rf={_frames.CurrentResetFlags}");
            }
            SyncSettingsModelState();
            UpdateHeaderModel();
            UpdateMismatchWarning();
            ConnectionStatus(null);
            Render();
        }
    }

    private bool IsSevereCharacterMismatch()
    {
        if (!string.IsNullOrEmpty(_modelSwitchError))
        {
            return true;
        }
        if (!_client.Connected)
        {
            return false;
        }
        string runChar = CurrentRunCharacterId();
        string modelChar = _liveModelCharacter;
        return !string.IsNullOrEmpty(runChar)
            && !string.IsNullOrEmpty(modelChar)
            && !string.Equals(runChar, modelChar, StringComparison.OrdinalIgnoreCase);
    }

    private string? BuildMismatchWarning(out bool severe)
    {
        severe = false;
        bool zh = Labels.Chinese;
        string pausedNote = _autoPlay.Enabled
            ? (zh ? "（自动爬塔已暂停）" : " (Auto-Play paused)")
            : "";
        if (!string.IsNullOrEmpty(_modelSwitchError))
        {
            severe = true;
            return (zh ? $"⚠ 切换模型失败：{_modelSwitchError}" : $"⚠ Model switch failed: {_modelSwitchError}") + pausedNote;
        }
        if (!_client.Connected)
        {
            return null;
        }
        string runChar = CurrentRunCharacterId();
        string modelChar = _liveModelCharacter;
        if (!string.IsNullOrEmpty(runChar) && !string.IsNullOrEmpty(modelChar)
            && !string.Equals(runChar, modelChar, StringComparison.OrdinalIgnoreCase))
        {
            severe = true;
            string runName = Labels.CharacterName(runChar);
            string modelName = Labels.CharacterName(modelChar);
            string fileNote = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile;
            if (string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return (zh
                    ? $"⚠ 角色与模型不匹配：当前【{runName}】，已手动固定【{modelName}】模型（{fileNote}）— 请按 {_cfg.SettingsKey} 切回自动或更换模型"
                    : $"⚠ Character/model mismatch: playing [{runName}] with pinned [{modelName}] model ({fileNote}) — press {_cfg.SettingsKey} to switch or restore Auto") + pausedNote;
            }
            if (!string.IsNullOrEmpty(_autoSwitchError))
            {
                return (zh
                    ? $"⚠ 自动切换【{runName}】模型失败：{_autoSwitchError}（当前仍使用【{modelName}】模型）"
                    : $"⚠ Auto-switch for [{runName}] failed: {_autoSwitchError} (still using [{modelName}] model)") + pausedNote;
            }
            return (zh
                ? $"⚠ 角色与模型不匹配：当前【{runName}】，模型目录未找到对应权重，当前使用【{modelName}】模型 — 请放入对应 .pt 或按 {_cfg.SettingsKey} 手动切换"
                : $"⚠ Character/model mismatch: playing [{runName}], no matching .pt in models/ (using [{modelName}] model) — add {runName} .pt or press {_cfg.SettingsKey}") + pausedNote;
        }
        if (!string.IsNullOrEmpty(_autoSwitchError) && !string.IsNullOrEmpty(runChar))
        {
            severe = false;
            return zh
                ? $"⚠ 自动切换模型异常：{_autoSwitchError}"
                : $"⚠ Auto-switch warning: {_autoSwitchError}";
        }
        if (_liveModelIsDread.HasValue
            && string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase))
        {
            GameMode runMode = CurrentRunGameModeEnum();
            string fileNote = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile;
            if (runMode == GameMode.Standard && _liveModelIsDread.Value)
            {
                severe = false;
                return zh
                    ? $"ℹ 当前为标准模式，已手动固定【恐惧】模型（{fileNote}）— 可按 {_cfg.SettingsKey} 切回自动匹配"
                    : $"ℹ Standard run with pinned [Dread] model ({fileNote}) — press {_cfg.SettingsKey} to restore Auto";
            }
            if (runMode == GameMode.Dread && !_liveModelIsDread.Value)
            {
                severe = false;
                return zh
                    ? $"ℹ 当前为恐惧模式，已手动固定【标准】模型（{fileNote}）— 可按 {_cfg.SettingsKey} 切回自动匹配"
                    : $"ℹ Dread run with pinned [Standard] model ({fileNote}) — press {_cfg.SettingsKey} to restore Auto";
            }
        }
        return null;
    }

    private void UpdateMismatchWarning()
    {
        string? warn = BuildMismatchWarning(out bool severe);
        _hud.SetWarning(warn, severe);
        SyncSettingsModelState(warn, severe);
    }

    private void SyncSettingsModelState()
    {
        string? warn = BuildMismatchWarning(out bool severe);
        SyncSettingsModelState(warn, severe);
    }

    private void SyncSettingsModelState(string? warn, bool severe)
    {
        if (!_client.Connected && _availableModels.Count == 0)
        {
            PopulateLocalFallbackModels();
        }
        string mode = _client.Connected
            ? _liveSelectionMode
            : (string.Equals(_cfg.SelectedModel, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "manual");
        string selected = _client.Connected ? _liveSelectedModel : (_cfg.SelectedModel ?? "auto");
        _settings.SetModelState(
            _availableModels,
            mode,
            selected,
            _client.Connected ? (string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile) : "",
            _liveModelCharacter,
            CurrentRunCharacterId(),
            _modelSwitching,
            warn,
            severe);
    }

    private void Keys()
    {
        bool h = KeyDown(_highlightKey);
        bool d = KeyDown(_detailKey);
        bool t = KeyDown(_toggleKey);
        bool a = KeyDown(_assistKey);
        bool ap = KeyDown(_autoplayKey);
        bool st = KeyDown(_settingsKey);
        bool co = KeyDown(_combatOnlyKey);
        bool nc = KeyDown(_nonCombatKey);
        bool cu = KeyDown(_customKey);
        bool fb = KeyDown(_feedbackKey);
        bool mr = KeyDown(_mapRouteKey);

        if (!_settings.SuppressHotkeys)
        {
            if (h && !_highlightDown)
            {
                _marks.Enabled = !_marks.Enabled;
                _cfg.HighlightEnabled = _marks.Enabled;
                _cfg.Save(_configPath);
                _lastMarked = -1;
                _settings.RefreshFromConfig();
                Render();
            }
            if (t && !_toggleDown)
            {
                _hud.Toggle();
                Render();
            }
            if (d && !_detailDown)
            {
                _hud.ToggleDetail();
                _cfg.HudMode = _hud.Mode;
                _cfg.Save(_configPath);
                Render();
            }
            if (a && !_assistDown && _cfg.AssistClickEnabled)
            {
                AssistTop();
            }
            if (ap && !_autoplayDown)
            {
                ToggleAutoPlayScope(AutoPlayScope.All);
            }
            if (co && !_combatOnlyDown)
            {
                ToggleAutoPlayScope(AutoPlayScope.CombatOnly);
            }
            if (nc && !_nonCombatDown)
            {
                ToggleAutoPlayScope(AutoPlayScope.NonCombatOnly);
            }
            if (cu && !_customDown)
            {
                ToggleAutoPlayScope(AutoPlayScope.Custom);
            }
            if (fb && !_feedbackDown)
            {
                _feedback.Toggle();
            }
            if (mr && !_mapRouteDown)
            {
                _cfg.MapRouteEnabled = !_cfg.MapRouteEnabled;
                _cfg.Save(_configPath);
                _settings.RefreshFromConfig();
            }
            if (st && !_settingsDown)
            {
                _settings.Toggle();
            }
        }

        _highlightDown = h;
        _detailDown = d;
        _toggleDown = t;
        _assistDown = a;
        _autoplayDown = ap;
        _settingsDown = st;
        _combatOnlyDown = co;
        _nonCombatDown = nc;
        _customDown = cu;
        _feedbackDown = fb;
        _mapRouteDown = mr;
    }

    /// <summary>Applies the recommended action of the current decision (only when assist_click_enabled is true).</summary>
    public bool AssistTop()
    {
        JsonObject? reply = AskReply;
        Decision? d = AskDecision;
        if (reply == null || d == null || Assist == null)
        {
            return false;
        }
        if (reply["actions"] is not JsonArray acts || acts.Count == 0 || acts[0]?["row"] is not JsonValue rv || !rv.TryGetValue(out int row))
        {
            return false;
        }
        if (row < 0 || row >= d.Actions.Count)
        {
            return false;
        }
        Assist(d, row);
        return true;
    }

    private void ResetRunState()
    {
        AskDecision = null;
        _lastHash = 0;
        _shownSerial = -1;
        _reply = null;
        _runPwin = null;
        _topBarWinRate.SetWinRate(null);
        _shownActions.Clear();
        _shownLabels.Clear();
        _shownPicked.Clear();
        _shownSelection = null;
        _shownAutoIndex = -1;
        _ranked.Clear();
        _lastMarked = -1;
        _asked.Clear();
        _askedLabels.Clear();
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _askedSelection = null;
        _askedReply = null;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _step = 0;
        _autoSteps = 0;
        _skipNextStepIncrement = false;
        _serverError = "";
        _liveFrameCharacter = "";
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        InputLog.Events.Clear();
    }

    private void Step(double nowMs)
    {
        ScanGeneration++;
        ScanResult r = _scanner.Scan();
        LastScan = r;
        if (r.State is ScanState.NoRun or ScanState.Multiplayer)
        {
            ResetRunState();
            _shownState = r.State;
            if (r.State == ScanState.Multiplayer)
            {
                _hud.SetStatus(Labels.Chinese ? "多人对局：暂不支持" : "multiplayer run: not supported");
                _hud.SetQuickActions(null);
            }
            else if (!_client.Connected)
            {
                ConnectionStatus(null);
            }
            else
            {
                UpdateHeaderModel();
                string readyText = Labels.Chinese ? "本地 AI 已就绪 · 等待对局开始" : "AI server ready · waiting for a run";
                _hud.SetStatus(!string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning : readyText);
                _hud.SetQuickActions(null);
            }
            _hud.SetContext("");
            _hud.ClearRows();
            _hud.SetMetrics(null, null, null, null, null);
            _marks.Clear();
            UpdateMismatchWarning();
            return;
        }
        if (r.State == ScanState.Busy)
        {
            AskDecision = null;
            _marks.Clear();
            _lastMarked = -1;
            ConnectionStatus(Labels.Chinese ? "等待中 · " + BusyText(r.Note) : "waiting · " + r.Note);
            UpdateMismatchWarning();
            return;
        }
        Decision d = r.Decision;
        int episode = _scanner.Episode;
        if (episode != _lastEpisode)
        {
            _lastEpisode = episode;
            ResetRunState();
            _autoPlayWarning = "";
        }
        bool isMapPeek = r.State == ScanState.Ask
            && d.Kind == DecisionKind.Map
            && (r.MapPeek || (_askedOpen && _askedKind != DecisionKind.Map && InputLog.Events.Count == 0));
        long t0 = Stopwatch.GetTimestamp();
        int encodedStep = (_skipNextStepIncrement && r.State == ScanState.Ask && !isMapPeek && _step > 0) ? _step : _step + 1;
        byte[] frame = _frames.Encode(d, episode, encodedStep, _autoSteps);
        _encodeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        ulong hash = FrameSource.ContentHash(frame);
        AskDecision = r.State == ScanState.Ask ? d : null;
        if (hash == _lastHash)
        {
            if (_askedOpen && _shownState == ScanState.Ask && !_shownMapPeek && InputLog.Events.Count > 0)
            {
                InputLog.PruneUnmatched(_asked);
            }
            ConnectionStatus(null);
            UpdateMismatchWarning();
            if (!_settings.Visible && _lastMarked < 0 && ((_shownSerial == _serial && _reply != null) || _shownState == ScanState.Auto))
            {
                Render();
            }
            return;
        }
        bool uiConfirmHold = r.State == ScanState.Auto && r.UiOnly;
        bool returnToAsked = r.State == ScanState.Ask && !isMapPeek && _askedOpen && hash == _askedHash && InputLog.Events.Count == 0;
        bool holdAsked = uiConfirmHold || isMapPeek || returnToAsked;
        if (returnToAsked && _askedStep > 0 && encodedStep != _askedStep)
        {
            frame = _frames.Encode(d, episode, _askedStep, _autoSteps);
        }
        _lastHash = hash;
        _serverError = "";
        if (!holdAsked)
        {
            ResolvePrevious(r);
        }
        _shownState = r.State;
        _shownKind = d.Kind;
        _shownMapPeek = isMapPeek;
        _shownActions.Clear();
        _shownActions.AddRange(d.Actions);
        _shownAutoIndex = r.AutoIndex;
        _shownSelection = d.Kind == DecisionKind.CardSelect ? r.Selection : null;
        _shownSelKind = d.Context is CardSelectContext scx ? scx.Kind : CardSelectKind.Unknown;
        _shownPicked.Clear();
        if (d.Context is CardSelectContext scx2)
        {
            _shownPicked.AddRange(scx2.Picked);
        }
        _lastMarked = -1;
        _shownLabels.Clear();
        for (int i = 0; i < d.Actions.Count; i++)
        {
            _shownLabels.Add(Labels.Of(d, i));
        }
        _contextLine = ContextLine(d, r);
        _reply = null;
        Request req = new Request { Serial = ++_serial, Frame = frame };
        req.Header["op"] = "infer";
        req.Header["id"] = _serial;
        req.Header["game"] = _session + "-" + episode;
        req.Header["reset_flags"] = _frames.CurrentResetFlags;
        string runGameMode = CurrentRunGameMode();
        if (!string.IsNullOrEmpty(runGameMode))
        {
            req.Header["game_mode"] = runGameMode;
        }
        bool advanceAsk = r.State == ScanState.Ask && !isMapPeek && !returnToAsked;
        int loggedPrev = advanceAsk ? _prevAction : -1;
        if (advanceAsk)
        {
            if (_skipNextStepIncrement && _step > 0)
            {
                _skipNextStepIncrement = false;
            }
            else
            {
                _step++;
                _skipNextStepIncrement = false;
            }
            req.Header["prev_action"] = _prevAction;
            if (_prevStepId >= 0)
            {
                req.Header["prev_step_id"] = _prevStepId;
            }
            req.Header["peek"] = false;
            _autoSteps = 0;
            _asked.Clear();
            _asked.AddRange(d.Actions);
            _askedLabels.Clear();
            _askedLabels.AddRange(_shownLabels);
            _askedKind = d.Kind;
            _askedSelection = r.Selection;
            _askedPicked = r.Selection != null ? (int[])r.Selection.Context.OptionPicked.Clone() : Array.Empty<int>();
            _askedHash = hash;
            _askedStep = _step;
            _askedOpen = true;
            _askedReply = null;
            _prevAction = -1;
            _prevStepId = -1;
        }
        else
        {
            if (r.State == ScanState.Auto && !r.UiOnly)
            {
                _autoSteps++;
            }
            req.Header["prev_action"] = -1;
            req.Header["peek"] = true;
        }
        if (_cfg.DumpFrames)
        {
            string dir = Path.Combine(Log.Dir, "frames", _session + "-" + episode);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"{_serial:D5}-{d.Kind}{(r.State == ScanState.Auto ? "-auto" : "")}.bin"), frame);
        }
        _client.Post(req);
        Log.Info($"decision #{_serial} {r.State} {d.Kind} actions={d.Actions.Count} prev={loggedPrev} peek={!advanceAsk} encode={_encodeMs:0.00}ms bytes={frame.Length}");
        ConnectionStatus(null);
        Render();
        _ = nowMs;
    }

    private void ResolvePrevious(ScanResult now)
    {
        if (!_askedOpen)
        {
            InputLog.Events.Clear();
            return;
        }
        int resolvedStep = _askedStep;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        int action = _askedKind == DecisionKind.CardSelect && _askedSelection != null
            ? SelectionStep(now)
            : InputLog.Match(_asked, InputLog.Events);
        InputLog.Events.Clear();
        _prevAction = action;
        _prevStepId = action >= 0 ? resolvedStep : -1;
        RecordFeedback(action);
        if (_cfg.LogDecisions)
        {
            DecisionLog(action);
        }
    }

    private bool _swingPending;
    private bool _swingDiffered;
    private DecisionKind _swingKind;

    private void RecordFeedback(int action)
    {
        if (_autoPlay.Enabled && !_autoPlay.WaitingForPlayer)
        {
            return;
        }
        if (action < 0 || action >= _askedLabels.Count || _askedReply?["actions"] is not JsonArray acts || acts.Count == 0)
        {
            return;
        }
        bool wanted = _askedKind switch
        {
            DecisionKind.Combat => _cfg.FeedbackCombat,
            DecisionKind.Map => _cfg.FeedbackMap,
            DecisionKind.CardReward or DecisionKind.CardSelect or DecisionKind.Bundle => _cfg.FeedbackCard,
            DecisionKind.Reward or DecisionKind.Treasure => _cfg.FeedbackRelic,
            _ => _cfg.FeedbackOther,
        };
        _swingPending = true;
        _swingKind = _askedKind;
        int topRow = acts[0]?["row"] is JsonValue top && top.TryGetValue(out int topIndex) ? topIndex : -1;
        _swingDiffered = topRow >= 0 && topRow != action;
        if (!wanted)
        {
            return;
        }
        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        FeedbackEntry entry = new FeedbackEntry
        {
            Kind = Labels.Kind(_askedKind),
            Act = run == null ? 0 : run.CurrentActIndex + 1,
            Floor = run?.TotalFloor ?? 0,
            ByAi = false,
            PwinBefore = Num(_askedReply["pwin"]),
        };
        bool first = true;
        bool sawChosen = false;
        foreach (JsonNode? n in acts)
        {
            if (n?["row"] is not JsonValue rowValue || !rowValue.TryGetValue(out int row) || row < 0 || row >= _askedLabels.Count)
            {
                continue;
            }
            entry.Options.Add(new FeedbackOption
            {
                Label = NumberedLabel(_asked, row, _askedLabels[row]),
                Prob = Num(n["prob"]),
                Image = OptionImage(_asked, row),
                Chosen = row == action,
                AiTop = first,
            });
            sawChosen |= row == action;
            first = false;
        }
        if (!sawChosen)
        {
            entry.Options.Add(new FeedbackOption { Label = NumberedLabel(_asked, action, _askedLabels[action]), Image = OptionImage(_asked, action), Chosen = true });
        }
        _feedback.Add(entry);
    }

    private int SelectionStep(ScanResult now)
    {
        CardSelectBuilder sel = _askedSelection!;
        if (now.Selection != null && ReferenceEquals(now.Selection.Prompt, sel.Prompt))
        {
            int[] picked = now.Selection.Context.OptionPicked;
            int changed = -1;
            for (int i = 0; i < picked.Length; i++)
            {
                int diff = picked[i] - _askedPicked[i];
                if (diff == 0)
                {
                    continue;
                }
                if (diff != 1 || changed >= 0)
                {
                    return -1;
                }
                changed = i;
            }
            return changed < 0 ? -1 : FindAsked(Verb.SelectCard, changed);
        }
        if (sel.Prompt.Task == null || !sel.Prompt.Task.IsCompletedSuccessfully)
        {
            return -1;
        }
        int before = 0;
        foreach (int c in _askedPicked)
        {
            before += c;
        }
        object? result = sel.Prompt.Task.GetType().GetProperty("Result")!.GetValue(sel.Prompt.Task);
        List<CardModel> final = result switch
        {
            CardModel one => new List<CardModel> { one },
            IEnumerable<CardModel> many => new List<CardModel>(many),
            _ => new List<CardModel>(),
        };
        if (final.Count == 0)
        {
            int skip = FindAsked(Verb.Skip, -1);
            return skip >= 0 ? skip : FindAsked(Verb.Cancel, -1);
        }
        if (final.Count == before)
        {
            return FindAsked(Verb.ConfirmSelection, -1);
        }
        if (final.Count == before + 1)
        {
            foreach (CardModel c in final)
            {
                int o = sel.OrdinalOf(c);
                if (o >= 0 && _askedPicked[o] < CountIn(final, sel, o))
                {
                    return FindAsked(Verb.SelectCard, o);
                }
            }
        }
        return -1;
    }

    private static int CountIn(List<CardModel> cards, CardSelectBuilder sel, int ordinal)
    {
        int n = 0;
        foreach (CardModel c in cards)
        {
            if (sel.OrdinalOf(c) == ordinal)
            {
                n++;
            }
        }
        return n;
    }

    private int FindAsked(Verb verb, int sourceIndex)
    {
        for (int i = 0; i < _asked.Count; i++)
        {
            if (_asked[i].Verb == verb && (sourceIndex < 0 || _asked[i].Source.Index == sourceIndex))
            {
                return i;
            }
        }
        return -1;
    }

    private void DecisionLog(int action)
    {
        JsonObject? reply = _askedReply;
        JsonArray top = new JsonArray();
        if (reply?["actions"] is JsonArray acts)
        {
            for (int i = 0; i < Math.Min(3, acts.Count); i++)
            {
                int row = (int)acts[i]!["row"]!;
                top.Add(new JsonObject { ["row"] = row, ["label"] = row < _askedLabels.Count ? _askedLabels[row] : "?", ["prob"] = (double)acts[i]!["prob"]! });
            }
        }
        JsonObject line = new JsonObject
        {
            ["t"] = DateTime.Now.ToString("o"),
            ["game"] = _session + "-" + _lastEpisode,
            ["step"] = _step,
            ["kind"] = _askedKind.ToString(),
            ["pwin"] = reply?["pwin"]?.DeepClone(),
            ["ux_guard_event"] = reply?["ux_guard_event"]?.DeepClone(),
            ["top3"] = top,
            ["chosen"] = action,
            ["chosen_label"] = action >= 0 && action < _askedLabels.Count ? _askedLabels[action] : null,
            ["agrees"] = top.Count > 0 && action >= 0 && (int)top[0]!["row"]! == action,
        };
        File.AppendAllText(Path.Combine(Log.Dir, "decisions-" + DateTime.Now.ToString("yyyyMMdd") + ".jsonl"), line.ToJsonString() + "\n");
    }

    private void PollReply()
    {
        JsonObject? reply = _client.TakeReply(out long serial);
        if (reply == null)
        {
            return;
        }
        // Always sync model metadata and reset_flags even if a newer scan superseded this serial,
        // so a slow auto-switch / reset_flags_mismatch negotiation is never dropped.
        ApplyModelMetaFromReply(reply, isFullHello: false);
        if (reply["reset_flags"] is JsonValue rfv && rfv.TryGetValue(out int rf))
        {
            bool changed = ApplyResetFlags(rf);
            if (reply["ok"]?.GetValue<bool>() != true && string.Equals((string?)reply["error"], "reset_flags_mismatch", StringComparison.Ordinal))
            {
                if (changed)
                {
                    _rfMismatchStreak = 0;
                    _lastMismatchRf = rf;
                }
                else
                {
                    if (_lastMismatchRf == rf)
                    {
                        _rfMismatchStreak++;
                    }
                    else
                    {
                        _lastMismatchRf = rf;
                        _rfMismatchStreak = 1;
                    }
                    if (_rfMismatchStreak >= 2)
                    {
                        _shownSerial = serial;
                        _reply = null;
                        _serverError = Labels.Chinese
                            ? $"观测协议不匹配 (reset_flags={rf})：请确认 SpireAdvisor Mod 与本地推理服务已同步更新到同一版本"
                            : $"Frame schema mismatch (reset_flags={rf}): ensure SpireAdvisor mod and inference server are updated to the same version";
                        UpdateHeaderModel();
                        UpdateMismatchWarning();
                        ConnectionStatus(null);
                        Render();
                        return;
                    }
                    _lastHash = 0;
                    _reply = null;
                    _askedOpen = false;
                    _askedHash = 0;
                    _askedStep = -1;
                    _prevAction = -1;
                    _prevStepId = -1;
                    _shownMapPeek = false;
                }
                _serverError = "";
                if (_shownState == ScanState.Ask && _step > 0)
                {
                    _skipNextStepIncrement = true;
                }
                _nextScan = 0;
                UpdateHeaderModel();
                UpdateMismatchWarning();
                return;
            }
        }
        if (serial != _serial)
        {
            return;
        }
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            _shownSerial = serial;
            _reply = null;
            _serverError = (Labels.Chinese ? "推理服务报错: " : "server error: ") + (string?)reply["error"];
            UpdateHeaderModel();
            UpdateMismatchWarning();
            ConnectionStatus(null);
            Render();
            return;
        }
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _serverError = "";
        _shownSerial = serial;
        _reply = reply;
        ApplyWuppyRestPreference(reply);
        if (_shownState == ScanState.Ask && !_shownMapPeek)
        {
            _askedReply = reply;
        }
        ConnectionStatus(null);
        Render();
    }

    private void ConnectionStatus(string? busy)
    {
        if (_client.Connected)
        {
            _hud.SetQuickActions(null);
            string? status = busy;
            if (string.IsNullOrEmpty(status))
            {
                bool waitingInfer = _shownState is ScanState.Ask or ScanState.Auto && (_shownSerial != _serial || _reply == null);
                status = !string.IsNullOrEmpty(_serverError) ? _serverError
                    : _modelSwitching ? (Labels.Chinese ? "⏳ 正在切换并加载模型…" : "⏳ Switching & loading model…")
                    : waitingInfer ? (Labels.Chinese ? "⏳ 正在推理 / 切换模型…" : "⏳ Thinking / switching model…")
                    : _autoPlayMismatchPaused ? (Labels.Chinese ? "⏸ 自动爬塔已暂停：角色与模型不匹配（切换匹配模型后自动恢复）" : "⏸ Auto-Play paused: character/model mismatch (resumes once matched)")
                    : !string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning
                    : null;
            }
            _hud.SetStatus(status);
            return;
        }

        bool zh = Labels.Chinese;
        ManagedServer? srv = _server;
        if (srv == null)
        {
            _hud.SetQuickActions(null);
            _hud.SetStatus((zh ? "未连接推理服务（自动重连中）" : "inference server not connected (retrying) ") + _cfg.ServerHost + ":" + _cfg.ServerPort);
            return;
        }

        switch (srv.State)
        {
            case ManagedServerState.WaitingForModels:
                _hud.SetStatus(zh
                    ? "未找到模型权重 (.pt)：请从 GitHub 下载角色权重放入 models 目录（放好后几秒内自动启动，无需重启游戏）"
                    : "No .pt model weights found: download weights from GitHub into the models folder (auto-starts in seconds, no restart needed)");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📂 打开模型目录" : "📂 Open Models Folder", srv.OpenModelsFolder),
                    (zh ? "🌐 下载模型" : "🌐 Download Models", srv.OpenDownloadPage),
                });
                break;

            case ManagedServerState.InstallingPython:
                _hud.SetStatus(zh
                    ? "首次启动：未检测到本机 Python，正在自动下载绿色便携版 Python 3.11（仅约 11 MB，免安装不改系统）…"
                    : "First-time setup: downloading portable Python 3.11 (~11 MB, isolated, no system install)…");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.CreatingVenv:
                _hud.SetStatus(zh
                    ? "首次启动：正在自动创建独立 Python 虚拟环境，请稍候…"
                    : "First-time setup: creating isolated Python environment…");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.InstallingDeps:
                {
                    string prog = srv.Detail;
                    _hud.SetStatus(string.IsNullOrEmpty(prog)
                        ? (zh
                            ? "首次启动：正在安装 PyTorch / NumPy（自动测速选源，仅首次需 1~3 分钟）…"
                            : "First-time setup: installing PyTorch / NumPy (auto-selecting fastest mirror)…")
                        : (zh
                            ? $"首次启动：{prog}"
                            : $"First-time setup: {prog}"));
                    _hud.SetQuickActions(new (string, Action)[]
                    {
                        (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                    });
                    break;
                }

            case ManagedServerState.Starting:
            case ManagedServerState.Idle:
                _hud.SetStatus(zh
                    ? "正在自动启动本地 AI 推理服务并加载模型…"
                    : "Starting local AI inference server & loading model…");
                _hud.SetQuickActions(null);
                break;

            case ManagedServerState.Running:
                _client.WakeReconnect();
                _hud.SetStatus(zh
                    ? "本地 AI 推理服务已就绪，正在连接…"
                    : "Local AI inference server ready, connecting…");
                _hud.SetQuickActions(null);
                break;

            case ManagedServerState.NoPython:
                _hud.SetStatus(zh
                    ? "未检测到 Python 3.10+：请安装 Python 3.11/3.12（务必勾选 Add python.exe to PATH）后点击重试"
                    : "Python 3.10+ not found: install Python 3.11/3.12 (check 'Add to PATH') then click Retry");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "🌐 下载 Python" : "🌐 Get Python", srv.OpenPythonDownloadPage),
                    (zh ? "🔄 重试" : "🔄 Retry", srv.RequestRestart),
                    (zh ? "📄 日志" : "📄 Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.InstallFailed:
            case ManagedServerState.Failed:
                string err = string.IsNullOrEmpty(srv.Detail) ? "" : $" ({srv.Detail})";
                _hud.SetStatus((zh ? "本地推理服务启动失败" : "Local inference server failed") + err);
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "🔄 重试" : "🔄 Retry", srv.RequestRestart),
                    (zh ? "📂 模型目录" : "📂 Models", srv.OpenModelsFolder),
                    (zh ? "📄 查看日志" : "📄 View Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.NoServerFiles:
                _hud.SetStatus(zh
                    ? "未找到内置推理服务文件 (server/)，请手动启动推理服务或重新订阅最新工坊版本"
                    : "Bundled server/ files not found; start inference server manually or re-subscribe Workshop");
                _hud.SetQuickActions(null);
                break;

            default:
                _hud.SetQuickActions(null);
                _hud.SetStatus((zh ? "未连接推理服务（自动重连中）" : "inference server not connected (retrying) ") + _cfg.ServerHost + ":" + _cfg.ServerPort);
                break;
        }
    }

    private static readonly Dictionary<string, Texture2D?> IconCache = new Dictionary<string, Texture2D?>(StringComparer.Ordinal);

    private static Texture2D? LoadIcon(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        if (IconCache.TryGetValue(path, out Texture2D? cached) && cached != null && GodotObject.IsInstanceValid(cached) && HudArt.Usable(cached))
        {
            return cached;
        }
        Texture2D? tex = null;
        try
        {
            // Exists() is false for some atlas sprites that Load() can still open, so try the load either way.
            tex = ResourceLoader.Load<Texture2D>(path);
        }
        catch
        {
            tex = null;
        }
        if (HudArt.Usable(tex))
        {
            IconCache[path] = tex;
            return tex;
        }
        IconCache.Remove(path);
        return null;
    }

    private static Texture2D? MapPointIcon(MapPoint mp)
    {
        NMapScreen? map = NMapScreen.Instance;
        if (map == null || !GodotObject.IsInstanceValid(map))
        {
            return null;
        }
        foreach (NMapPoint n in Assist.FindAll<NMapPoint>(map))
        {
            if (!GodotObject.IsInstanceValid(n) || n.Point != mp)
            {
                continue;
            }
            TextureRect? rect = n switch
            {
                NNormalMapPoint nn => nn._icon,
                NAncientMapPoint an => an._icon,
                NBossMapPoint bn => bn._placeholderImage,
                _ => null,
            };
            return rect != null && GodotObject.IsInstanceValid(rect) ? rect.Texture : null;
        }
        return null;
    }

    private static readonly Dictionary<ulong, Texture2D> ArtCopies = new Dictionary<ulong, Texture2D>();

    private static Texture2D? OptionImage(List<LegalAction>? d, int row)
    {
        try
        {
            if (d == null || row < 0 || row >= d.Count)
            {
                return null;
            }
            GameRef src = d[row].Source;
            Texture2D? tex = src.Kind switch
            {
                RefKind.Card => CardArt(src.Card),
                RefKind.TreasureRelic => src.Relic.Icon,
                RefKind.Bundle => src.Object is IReadOnlyList<CardModel> cards && cards.Count > 0 ? CardArt(cards[0]) : null,
                RefKind.Reward => RewardArt(src),
                RefKind.RestOption => src.RestOption.Icon,
                RefKind.EventOption => src.EventOption.Relic?.Icon,
                RefKind.ShopEntry => src.Object switch
                {
                    MegaCrit.Sts2.Core.Entities.Merchant.MerchantCardEntry ce when ce.CreationResult != null => CardArt(ce.CreationResult.Card),
                    MegaCrit.Sts2.Core.Entities.Merchant.MerchantRelicEntry re when re.Model != null => re.Model.Icon,
                    MegaCrit.Sts2.Core.Entities.Merchant.MerchantPotionEntry pe when pe.Model != null => pe.Model.Image,
                    _ => null,
                },
                RefKind.MapPoint => MapPointIcon(src.MapPoint),
                RefKind.PotionSlot => PotionArt(src),
                _ => null,
            };
            return Stabilize(tex);
        }
        catch
        {
        }
        return null;
    }

    private static Texture2D? RewardArt(GameRef src)
    {
        if (src.Object is MegaCrit.Sts2.Core.Rewards.PotionReward pr && pr.Potion != null)
        {
            return pr.Potion.Image;
        }
        if (src.Object is MegaCrit.Sts2.Core.Rewards.RelicReward rr && rr.Relic != null)
        {
            return rr.Relic.Icon;
        }
        return src.Object is MegaCrit.Sts2.Core.Rewards.Reward rw ? LoadIcon(rw.IconPath) : null;
    }

    private static Texture2D? PotionArt(GameRef src)
    {
        IReadOnlyList<PotionModel?> slots = src.PotionOwner.PotionSlots;
        return src.Index >= 0 && src.Index < slots.Count ? slots[src.Index]?.Image : null;
    }

    /// <summary>Portrait from the model, then its path, then the portrait already drawn on the card.</summary>
    private static Texture2D? CardArt(CardModel? card)
    {
        if (card == null)
        {
            return null;
        }
        Texture2D? tex = null;
        try
        {
            tex = card.Portrait;
        }
        catch
        {
            tex = null;
        }
        if (HudArt.Usable(tex))
        {
            return tex;
        }
        tex = LoadIcon(ModelPath(card));
        if (HudArt.Usable(tex))
        {
            return tex;
        }
        return LiveCardArt(card);
    }

    private static string? ModelPath(object model)
    {
        try
        {
            foreach (string name in new[] { "PortraitPath", "portraitPath", "ImagePath" })
            {
                object? value = model.GetType().GetProperty(name)?.GetValue(model);
                if (value is string path && path.Length > 0)
                {
                    return path;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static Texture2D? LiveCardArt(CardModel card)
    {
        NCard? node = LiveCard(card);
        if (node == null || !GodotObject.IsInstanceValid(node))
        {
            return null;
        }
        Texture2D? named = null;
        Texture2D? largest = null;
        int best = 0;
        WalkArt(node, 0, ref named, ref largest, ref best);
        return HudArt.Usable(named) ? named : HudArt.Usable(largest) ? largest : null;
    }

    private static void WalkArt(Node node, int depth, ref Texture2D? named, ref Texture2D? largest, ref int best)
    {
        if (depth > 8 || node == null || !GodotObject.IsInstanceValid(node))
        {
            return;
        }
        if (node is TextureRect rect && rect.Texture != null && HudArt.Usable(rect.Texture))
        {
            string name = node.Name.ToString();
            if (named == null && name.Contains("portrait", StringComparison.OrdinalIgnoreCase))
            {
                named = rect.Texture;
            }
            bool frame = name.Contains("frame", StringComparison.OrdinalIgnoreCase)
                || name.Contains("border", StringComparison.OrdinalIgnoreCase)
                || name.Contains("banner", StringComparison.OrdinalIgnoreCase);
            int area = Math.Max(1, rect.Texture.GetWidth()) * Math.Max(1, rect.Texture.GetHeight());
            if (!frame && area > best)
            {
                best = area;
                largest = rect.Texture;
            }
        }
        foreach (Node child in node.GetChildren())
        {
            WalkArt(child, depth + 1, ref named, ref largest, ref best);
        }
    }

    private static NCard? LiveCard(CardModel card)
    {
        try
        {
            NPlayerHand? hand = NPlayerHand.Instance;
            if (hand != null && GodotObject.IsInstanceValid(hand))
            {
                foreach (NHandCardHolder holder in hand.ActiveHolders)
                {
                    if (GodotObject.IsInstanceValid(holder) && holder.CardNode != null && holder.CardNode.Model == card)
                    {
                        return holder.CardNode;
                    }
                }
            }
        }
        catch
        {
        }
        try
        {
            if (Engine.GetMainLoop() is SceneTree tree && tree.Root != null)
            {
                foreach (NCard node in Assist.FindAll<NCard>(tree.Root))
                {
                    if (GodotObject.IsInstanceValid(node) && node.Model == card && node.IsVisibleInTree())
                    {
                        return node;
                    }
                }
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>Keep a private copy so the HUD still has the art after the game frees the original texture.</summary>
    private static Texture2D? Stabilize(Texture2D? src)
    {
        if (!HudArt.Usable(src))
        {
            return null;
        }
        try
        {
            ulong id = src!.GetInstanceId();
            if (ArtCopies.TryGetValue(id, out Texture2D? copy) && GodotObject.IsInstanceValid(copy) && HudArt.Usable(copy))
            {
                return copy;
            }
            // Atlas portraits are drawn from the atlas region. Copying the image can lose that crop, so keep the atlas.
            if (src is AtlasTexture)
            {
                return src;
            }
            Image? img = src.GetImage();
            if (img != null && img.GetWidth() > 0 && img.GetHeight() > 0)
            {
                ImageTexture made = ImageTexture.CreateFromImage(img);
                if (ArtCopies.Count > 64)
                {
                    ArtCopies.Clear();
                }
                ArtCopies[id] = made;
                return made;
            }
        }
        catch
        {
        }
        return src;
    }

    private static int CardNumber(List<LegalAction>? actions, int row)
    {
        if (actions == null || row < 0 || row >= actions.Count)
        {
            return 0;
        }
        LegalAction action = actions[row];
        if (action.Source.Kind != RefKind.Card || action.Source.Index < 0)
        {
            return 0;
        }
        if (action.Verb is not (Verb.PlayCard or Verb.SelectCard or Verb.PickOfferCard))
        {
            return 0;
        }
        if (action.Verb == Verb.PlayCard && action.Source.Card is CardModel card)
        {
            int visual = VisualHandNumber(card);
            if (visual > 0)
            {
                return visual;
            }
        }
        return action.Source.Index + 1;
    }

    private static int VisualHandNumber(CardModel card)
    {
        try
        {
            NPlayerHand? hand = NPlayerHand.Instance;
            if (hand == null || !GodotObject.IsInstanceValid(hand))
            {
                return 0;
            }
            int n = 0;
            foreach (NHandCardHolder holder in hand.ActiveHolders)
            {
                if (!GodotObject.IsInstanceValid(holder) || holder.CardNode == null)
                {
                    continue;
                }
                n++;
                if (holder.CardNode.Model == card)
                {
                    return n;
                }
            }
        }
        catch
        {
        }
        return 0;
    }

    private static string NumberedLabel(List<LegalAction>? actions, int row, string label)
    {
        int n = CardNumber(actions, row);
        return n > 0 ? n + "  " + label : label;
    }

    private string AutoBadgeText()
    {
        bool zh = Labels.Chinese;
        switch (_autoPlay.Scope)
        {
            case AutoPlayScope.CombatOnly:
                return _autoPlay.WaitingForPlayer
                    ? (zh ? "仅战斗自动(等待玩家)" : Labels.Ko("AUTO: COMBAT ONLY (your turn)", "자동: 전투만 (내 차례)"))
                    : (zh ? "仅战斗自动" : Labels.Ko("AUTO: COMBAT ONLY", "자동: 전투만"));
            case AutoPlayScope.NonCombatOnly:
                return _autoPlay.WaitingForPlayer
                    ? (zh ? "战斗手动(等待玩家)" : Labels.Ko("AUTO: NO COMBAT (your fight)", "자동: 전투 제외 (직접 전투)"))
                    : (zh ? "战斗手动" : Labels.Ko("AUTO: NO COMBAT", "자동: 전투 제외"));
            case AutoPlayScope.Custom:
                return _autoPlay.WaitingForPlayer
                    ? (zh ? "自定义自动(等待玩家)" : Labels.Ko("AUTO: CUSTOM (your turn)", "자동: 커스텀 (내 차례)"))
                    : (zh ? "自定义自动" : Labels.Ko("AUTO: CUSTOM", "자동: 커스텀"));
            default:
                return zh ? "自动运行" : Labels.Ko("AUTO", "자동 플레이");
        }
    }

    private void UpdateMapFocus(double now)
    {
        try
        {
            if (!_cfg.MapOnlyRecommended && !_cfg.MapRouteEnabled)
            {
                _mapFocus.Set(null);
                _mapFocus.Update(now);
                return;
            }
            Decision? d = AskDecision;
            if (d != null && d.Kind == DecisionKind.Map && d.Context is MapContext mc && _shownSerial == _serial
                && _reply?["actions"] is JsonArray acts && acts.Count > 0 && acts[0]?["row"] is JsonValue rv
                && rv.TryGetValue(out int row) && row >= 0 && row < d.Actions.Count)
            {
                MapPoint top = d.Actions[row].Source.MapPoint;
                HashSet<MapPoint> dim = new HashSet<MapPoint>();
                for (int i = 0; i < mc.Travelable.Count; i++)
                {
                    if (!ReferenceEquals(mc.Travelable[i], top))
                    {
                        dim.Add(mc.Travelable[i]);
                    }
                }
                _mapFocus.Set(dim);
            }
            else
            {
                _mapFocus.Set(null);
            }
            _mapFocus.Update(now);
        }
        catch
        {
            _mapFocus.Set(null);
        }
    }

    private void UpdateHeaderModel()
    {
        JsonObject? hello = _client.Hello;
        string modelLabel = _liveModelName;
        int modelVer = _liveModelVersion;
        if (string.IsNullOrEmpty(modelLabel) && hello?["model"] is JsonObject m)
        {
            modelLabel = (string?)m["name"] ?? "";
            if (m["version"] is JsonValue hv && hv.TryGetValue(out int hvi))
            {
                modelVer = hvi;
            }
        }
        string modePrefix = string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase)
            ? (Labels.Chinese ? "[手动] " : "[Pin] ")
            : "";
        string autoBadge = !_autoPlay.Enabled
            ? ""
            : _autoPlayMismatchPaused
                ? (Labels.Chinese ? " · 自动暂停(不匹配)" : " · " + Labels.Ko("AUTO PAUSED", "자동 일시정지"))
                : " · " + AutoBadgeText();
        if (!string.IsNullOrEmpty(modelLabel))
        {
            _hud.SetModel(modePrefix + modelLabel + (modelVer > 0 ? " · v" + modelVer : "") + autoBadge);
        }
        else if (_autoPlay.Enabled)
        {
            _hud.SetModel(_autoPlayMismatchPaused
                ? (Labels.Chinese ? "自动暂停(不匹配)" : Labels.Ko("AUTO PAUSED", "자동 일시정지"))
                : AutoBadgeText());
        }
        else
        {
            _hud.SetModel("");
        }
    }

    private void Render()
    {
        UpdateHeaderModel();
        UpdateMismatchWarning();
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            return;
        }
        string kind = Labels.Kind(_shownKind);
        JsonObject? reply = _shownSerial == _serial ? _reply : null;
        string? uxEv = reply?["ux_guard_event"]?.GetValue<string>();
        string uxNote = uxEv switch
        {
            "poison_lethal" => Labels.Chinese ? " · [UXGuard 毒杀收尾]" : " · [UXGuard poison lethal]",
            "reward_reopen" => Labels.Chinese ? " · [UXGuard 防重开]" : " · [UXGuard no-reopen]",
            "pointless_potion_discard" => Labels.Chinese ? " · [UXGuard 防弃药]" : " · [UXGuard keep potion]",
            "trial_double_down" => Labels.Chinese ? " · [UXGuard 拦截审判弃局]" : " · [UXGuard blocked Trial abandon]",
            "reward_relic_order" or "relic_before_card" => Labels.Chinese ? " · [UXGuard 先领遗物再选牌]" : " · [UXGuard claim relic first]",
            _ => "",
        };
        _hud.SetContext((_shownState == ScanState.Auto
            ? kind + (Labels.Chinese ? " · 自动推进（训练时不询问模型）" : " · auto-advanced (not asked in training)")
            : kind + _contextLine) + uxNote);
        if (reply == null)
        {
            List<HudRow> pending = new List<HudRow>();
            for (int i = 0; i < Math.Min(_shownLabels.Count, _cfg.TopN); i++)
            {
                pending.Add(new HudRow { Text = _shownLabels[i], Prob = 0, DeltaLogit = 0, Pending = true, HandNumber = CardNumber(_shownActions, i), Image = OptionImage(_shownActions, i) });
            }
            string waitFooter = _modelSwitching
                ? (Labels.Chinese ? "切换模型中…" : "switching model…")
                : (Labels.Chinese ? "推理中…" : "thinking…");
            _hud.SetRows(pending, Array.Empty<HudRow>(), "", waitFooter);
            if (_shownState == ScanState.Auto && !_settings.Visible && _shownAutoIndex >= 0 && _shownAutoIndex < _shownActions.Count)
            {
                MarkOnGameUi(Array.Empty<(HudRow, int, int, int)>());
            }
            return;
        }
        bool inCombat = reply["hp_pred"] != null && reply["hp_pred"]!.GetValueKind() != System.Text.Json.JsonValueKind.Null;
        double? pwin = Num(reply["pwin"]);
        if (pwin.HasValue)
        {
            if (_swingPending && _runPwin.HasValue && _cfg.WinratePopupEnabled)
            {
                bool popupHere = _swingKind switch
                {
                    DecisionKind.Combat => _cfg.WinratePopupCombat,
                    DecisionKind.Map => _cfg.WinratePopupMap,
                    DecisionKind.CardReward or DecisionKind.CardSelect or DecisionKind.Bundle => _cfg.WinratePopupCard,
                    DecisionKind.Reward or DecisionKind.Treasure => _cfg.WinratePopupRelic,
                    _ => _cfg.WinratePopupOther,
                };
                if (popupHere && (!_cfg.WinratePopupOnlyWhenDiffer || _swingDiffered))
                {
                    double deltaPp = (pwin.Value - _runPwin.Value) * 100.0;
                    if (Math.Abs(deltaPp) >= Math.Max(0.1, _cfg.WinratePopupMinPp))
                    {
                        _winPopup.Show(deltaPp, _topBarWinRate.PopupAnchor, "");
                        _topBarWinRate.Flash(deltaPp < 0);
                    }
                }
            }
            _swingPending = false;
            _feedback.OnPwin(pwin.Value);
            _runPwin = pwin;
            _topBarWinRate.SetWinRate(_runPwin);
        }
        _hud.SetMetrics(pwin, Num(reply["value"]), inCombat ? Num(reply["hp_pred"]) : null, Num(reply["floors_pred"]),
            Num(reply["infer_ms"]) + _encodeMs);
        JsonArray acts = (JsonArray)reply["actions"]!;
        // Collapse identical actions (e.g. duplicate cards in hand) while STRICTLY preserving the server's
        // single-action policy order (firstOrder) so HUD Top-1, gold highlight, F9 AssistTop, and F10 AutoPlay
        // ALWAYS agree on the exact same action.
        List<(HudRow row, int count, int first, int firstOrder)> merged = new List<(HudRow, int, int, int)>();
        for (int i = 0; i < acts.Count; i++)
        {
            JsonObject a = (JsonObject)acts[i]!;
            int row = (int)a["row"]!;
            string text = row < _shownLabels.Count ? _shownLabels[row] : "#" + row;
            double prob = (double)a["prob"]!, delta = (double)a["delta_logit"]!;
            bool banned = a["banned"]?.GetValue<bool>() == true;
            int handNo = CardNumber(_shownActions, row);
            // Numbered cards stay separate so each hand slot keeps its own number.
            int k = handNo > 0 ? -1 : merged.FindIndex(m => m.row.Text == text && m.row.Banned == banned && Math.Abs(m.row.DeltaLogit - delta) < 1e-5);
            if (k >= 0)
            {
                HudRow r0 = merged[k].row;
                r0.Prob += prob;
                merged[k] = (r0, merged[k].count + 1, merged[k].first, merged[k].firstOrder);
                continue;
            }
            merged.Add((new HudRow { Text = text, Prob = prob, DeltaLogit = delta, Banned = banned, HandNumber = handNo, Image = OptionImage(_shownActions, row) }, 1, row, i));
        }
        merged.Sort((x, y) =>
            x.row.Banned != y.row.Banned ? x.row.Banned.CompareTo(y.row.Banned) :
            x.firstOrder.CompareTo(y.firstOrder));
        List<HudRow> rows = new List<HudRow>();
        List<HudRow> extra = new List<HudRow>();
        for (int i = 0; i < merged.Count; i++)
        {
            HudRow h = merged[i].row;
            if (merged[i].count > 1)
            {
                h.Text += Labels.Chinese ? $"（同牌{merged[i].count}张）" : $" ({merged[i].count} copies)";
            }
            h.Best = i == 0 && _shownState == ScanState.Ask;
            int first = merged[i].first;
            if (rows.Count < _cfg.TopN)
            {
                rows.Add(h);
            }
            else if (_shownKind == DecisionKind.Combat && first < _shownActions.Count
                     && _shownActions[first].Verb is Verb.EndTurn or Verb.UsePotion)
            {
                extra.Add(h);
            }
        }
        string footer = Labels.Chinese
            ? $"熵 {Num(reply["entropy"]):0.00} (归一 {Num(reply["entropy_norm"]):0.00}) · 合法动作 {acts.Count} · 步 {_step} · 编码 {_encodeMs:0.0} ms"
            : $"entropy {Num(reply["entropy"]):0.00} (norm {Num(reply["entropy_norm"]):0.00}) · {acts.Count} legal · step {_step} · encode {_encodeMs:0.0} ms";
        _hud.SetRows(rows, extra, "", footer);
        MarkOnGameUi(merged);
    }

    private long _lastMarked = -1;
    private readonly List<(int row, double prob)> _ranked = new List<(int, double)>();
    private double _nextResolve;

    private void RefreshMarks(double now)
    {
        if (now < _nextResolve || _lastMarked < 0 || _lastMarked != _serial || _ranked.Count == 0)
        {
            return;
        }
        _nextResolve = now + 400;
        _marks.Set(_shownKind, _shownActions, _shownSelKind, _shownPicked, _shownSelection, _ranked, _shownState == ScanState.Auto);
    }

    private void MarkOnGameUi(IReadOnlyList<(HudRow row, int count, int first, int firstOrder)> merged)
    {
        if (_settings.Visible || _lastMarked == _serial)
        {
            return;
        }
        _lastMarked = _serial;
        List<(int row, double prob)> ranked = _ranked;
        ranked.Clear();
        if (_shownState == ScanState.Auto)
        {
            if (_shownAutoIndex >= 0 && _shownAutoIndex < _shownActions.Count)
            {
                ranked.Add((_shownAutoIndex, 1.0));
            }
        }
        else
        {
            int maxMarks = _cfg.HighlightTopK;
            for (int i = 0; i < merged.Count && ranked.Count < maxMarks; i++)
            {
                if (!merged[i].row.Banned)
                {
                    ranked.Add((merged[i].first, merged[i].row.Prob));
                }
            }
        }
        _marks.Set(_shownKind, _shownActions, _shownSelKind, _shownPicked, _shownSelection, ranked, _shownState == ScanState.Auto);
    }

    private void ApplyWuppyRestPreference(JsonObject reply)
    {
        _wuppyRestNote = "";
        if (!_cfg.PreferWuppyRestoreAtRest || _shownState != ScanState.Ask || _shownKind != DecisionKind.Rest || reply["actions"] is not JsonArray actions || actions.Count < 2)
        {
            return;
        }
        int best = -1;
        int bestRow = -1;
        int restore = -1;
        for (int i = 0; i < actions.Count; i++)
        {
            if (actions[i] is not JsonObject item)
            {
                continue;
            }
            if (item["banned"]?.GetValue<bool>() == true)
            {
                continue;
            }
            if (item["row"] is not JsonValue rowValue || !rowValue.TryGetValue(out int row) || row < 0 || row >= _shownActions.Count)
            {
                continue;
            }
            if (best < 0)
            {
                best = i;
                bestRow = row;
            }
            LegalAction action = _shownActions[row];
            if (restore < 0 && action.Verb == Verb.ChooseOption && action.Source.Kind == RefKind.RestOption && string.Equals(action.Source.RestOption.OptionId, "RESTORE", StringComparison.Ordinal))
            {
                restore = i;
            }
        }
        if (best < 0 || restore < 0 || restore <= best)
        {
            return;
        }
        LegalAction top = _shownActions[bestRow];
        if (top.Verb != Verb.ChooseOption || top.Source.Kind != RefKind.RestOption || !string.Equals(top.Source.RestOption.OptionId, "HEAL", StringComparison.Ordinal))
        {
            return;
        }
        Player? me = _scanner.LocalPlayer ?? Scanner.GetLocalPlayer(RunManager.Instance?.DebugOnlyGetState());
        if (me == null)
        {
            return;
        }
        int missing = 0;
        for (int i = 0; i < me.Relics.Count; i++)
        {
            if (me.Relics[i] is Wuppy wuppy)
            {
                missing += Math.Max(0, wuppy.MaxHp - wuppy.CurrentHp);
            }
        }
        if (missing <= 0)
        {
            return;
        }
        int rawHeal;
        try
        {
            rawHeal = Math.Max(0, (int)HealRestSiteOption.GetHealAmount(me));
        }
        catch (Exception ex)
        {
            Log.Warn("wuppy rest heal calc failed: " + ex.Message);
            return;
        }
        int playerMissing = Math.Max(0, me.Creature.MaxHp - me.Creature.CurrentHp);
        int playerHeal = Math.Min(rawHeal, playerMissing);
        if (playerHeal >= missing)
        {
            return;
        }
        JsonNode? restoreNode = actions[restore];
        if (restoreNode == null)
        {
            return;
        }
        actions.RemoveAt(restore);
        actions.Insert(best, restoreNode);
        reply["ux_guard_event"] = "wuppy_restore";
        _wuppyRestNote = $" +{missing} > +{playerHeal}";
        Log.Info($"wuppy rest override: promoting RESTORE (+{missing} Wuppy HP) over HEAL (+{playerHeal} player HP, raw {rawHeal})");
    }

    private void RefreshCoopBanner()
    {
        string banner = _autoPlay.CoopWaitBanner;
        if (string.IsNullOrEmpty(banner) && _cfg.CoopWaitForAllySynergy && !_autoPlay.Enabled)
        {
            banner = ManualCoopBanner();
        }
        _hud.SetCoopBanner(banner);
    }

    private string ManualCoopBanner()
    {
        Decision? decision = AskDecision;
        JsonObject? reply = AskReply;
        if (decision == null || reply == null || decision.Kind != DecisionKind.Combat || reply["actions"] is not JsonArray actions || actions.Count == 0)
        {
            return "";
        }
        if (actions[0] is not JsonObject first || first["row"] is not JsonValue rowValue || !rowValue.TryGetValue(out int row) || row < 0 || row >= decision.Actions.Count)
        {
            return "";
        }
        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        CoopWaitInfo? info = CoopSynergy.CheckWait(run, _scanner.LocalPlayer ?? Scanner.GetLocalPlayer(run), decision, decision.Actions[row]);
        return info.HasValue ? CoopSynergy.FormatWaitMessage(info.Value, autoPlayHolding: false) : "";
    }

    private void PollGuiCommands()
    {
        while (_bridge.TryDequeue(out string line))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            try
            {
                ApplyGuiCommand(line);
            }
            catch (Exception e)
            {
                Log.Warn("gui command failed: " + e.Message);
            }
        }
    }

    private void ApplyGuiCommand(string line)
    {
        if (JsonNode.Parse(line) is not JsonObject obj)
        {
            return;
        }
        string op = (string?)obj["op"] ?? "";
        switch (op)
        {
            case "assist":
                AssistTop();
                break;
            case "set_autoplay":
                if (BoolOf(obj["value"], false))
                {
                    _autoPlay.Scope = AutoPlayScope.All;
                }
                SetAutoplayEnabled(BoolOf(obj["value"], false));
                _cfg.AutoplayEnabled = _autoPlay.Enabled;
                _cfg.Save(_configPath);
                break;
            case "toggle_detail":
                _hud.ToggleDetail();
                _cfg.HudMode = _hud.Mode;
                _cfg.Save(_configPath);
                Render();
                break;
            case "set_hud_mode":
                _hud.SetMode(IntOf(obj["value"], _hud.Mode));
                _cfg.HudMode = _hud.Mode;
                _cfg.Save(_configPath);
                Render();
                break;
            case "toggle_settings":
                _settings.Toggle();
                break;
            case "select_model":
                RequestSelectModel((string?)obj["value"] ?? "auto");
                break;
            case "refresh_models":
                RequestListModels(refresh: true);
                break;
            case "restart_server":
                _server?.RequestRestart();
                break;
            case "open_models":
                _server?.OpenModelsFolder();
                break;
            case "set":
                ApplyGuiSetting((string?)obj["key"] ?? "", obj["value"]);
                break;
        }
    }

    private void ApplyGuiSetting(string key, JsonNode? value)
    {
        switch (key)
        {
            case "highlight_enabled":
                _cfg.HighlightEnabled = BoolOf(value, _cfg.HighlightEnabled);
                _marks.Enabled = _cfg.HighlightEnabled;
                break;
            case "assist_click_enabled":
                _cfg.AssistClickEnabled = BoolOf(value, _cfg.AssistClickEnabled);
                break;
            case "coop_wait_for_ally_synergy":
                _cfg.CoopWaitForAllySynergy = BoolOf(value, _cfg.CoopWaitForAllySynergy);
                break;
            case "coop_ally_wait_timeout_ms":
                _cfg.CoopAllyWaitTimeoutMs = IntOf(value, _cfg.CoopAllyWaitTimeoutMs);
                break;
            case "protect_wuppy_hp":
                _cfg.ProtectWuppyHp = BoolOf(value, _cfg.ProtectWuppyHp);
                _frames.CountWuppyHpLoss = _cfg.ProtectWuppyHp;
                break;
            case "prefer_wuppy_restore_at_rest":
                _cfg.PreferWuppyRestoreAtRest = BoolOf(value, _cfg.PreferWuppyRestoreAtRest);
                break;
            case "autoplay_auto_restart":
                _cfg.AutoplayAutoRestart = BoolOf(value, _cfg.AutoplayAutoRestart);
                break;
            case "background_keep_alive":
                _cfg.BackgroundKeepAlive = BoolOf(value, _cfg.BackgroundKeepAlive);
                break;
            case "show_topbar_winrate":
                _cfg.ShowTopbarWinrate = BoolOf(value, _cfg.ShowTopbarWinrate);
                _topBarWinRate.Enabled = _cfg.ShowTopbarWinrate;
                break;
            case "top_n":
                _cfg.TopN = IntOf(value, _cfg.TopN);
                break;
            case "scan_interval_ms":
                _cfg.ScanIntervalMs = IntOf(value, _cfg.ScanIntervalMs);
                break;
            case "autoplay_enabled":
                SetAutoplayEnabled(BoolOf(value, _autoPlay.Enabled));
                _cfg.AutoplayEnabled = _autoPlay.Enabled;
                break;
            default:
                return;
        }
        _cfg.ClampTimings();
        _cfg.Save(_configPath);
        _autoPlay.ApplyConfig(_cfg);
        _settings.Changed?.Invoke();
    }

    private static bool BoolOf(JsonNode? node, bool fallback)
    {
        if (node is JsonValue value && value.TryGetValue(out bool flag))
        {
            return flag;
        }
        return fallback;
    }

    private static int IntOf(JsonNode? node, int fallback)
    {
        if (node is JsonValue value && value.TryGetValue(out int number))
        {
            return number;
        }
        return fallback;
    }

    private void PublishGui()
    {
        RefreshCoopBanner();
        JsonArray rows = new JsonArray();
        foreach (HudRow row in _hud.Rows)
        {
            rows.Add(RowJson(row));
        }
        JsonArray extra = new JsonArray();
        foreach (HudRow row in _hud.ExtraRows)
        {
            extra.Add(RowJson(row));
        }
        JsonArray models = new JsonArray();
        foreach (ModelOption model in _settings.Models)
        {
            models.Add(new JsonObject
            {
                ["id"] = model.Id,
                ["file"] = model.File,
                ["character"] = model.Character,
                ["active"] = model.Active,
                ["failed"] = model.Failed,
                ["dread"] = model.IsDread,
            });
        }
        string mode = !string.IsNullOrEmpty(_hud.CoopBanner) && _autoPlay.Enabled ? "hold" : _autoPlay.Enabled ? "auto" : "recommend";
        JsonObject root = new JsonObject
        {
            ["type"] = "state",
            ["mode"] = mode,
            ["status"] = _hud.Status,
            ["context"] = _hud.ContextText,
            ["warning"] = _hud.WarningText,
            ["warningSevere"] = _hud.WarningSevere,
            ["model"] = _hud.ModelText,
            ["coopBanner"] = _hud.CoopBanner,
            ["wuppyNote"] = _wuppyRestNote,
            ["detailed"] = _hud.Detailed,
            ["hudMode"] = _hud.Mode,
            ["visible"] = _hud.Visible,
            ["settingsOpen"] = _settings.Visible,
            ["autoplay"] = _autoPlay.Enabled,
            ["highlight"] = _marks.Enabled,
            ["connected"] = _client.Connected,
            ["pwin"] = NumNode(_hud.Pwin),
            ["value"] = NumNode(_hud.Value),
            ["hp"] = NumNode(_hud.Hp),
            ["floors"] = NumNode(_hud.Floors),
            ["latencyMs"] = NumNode(_hud.LatencyMs),
            ["footer"] = _hud.Footer,
            ["extraTitle"] = _hud.ExtraTitle,
            ["rows"] = rows,
            ["extra"] = extra,
            ["models"] = models,
            ["selectionMode"] = _settings.SelectionMode,
            ["selectedModel"] = _settings.SelectedModel,
            ["activeModel"] = _settings.ActiveModelFile,
            ["modelWarning"] = _settings.ModelWarning ?? "",
            ["config"] = new JsonObject
            {
                ["assist_click_enabled"] = _cfg.AssistClickEnabled,
                ["coop_wait_for_ally_synergy"] = _cfg.CoopWaitForAllySynergy,
                ["coop_ally_wait_timeout_ms"] = _cfg.CoopAllyWaitTimeoutMs,
                ["protect_wuppy_hp"] = _cfg.ProtectWuppyHp,
                ["prefer_wuppy_restore_at_rest"] = _cfg.PreferWuppyRestoreAtRest,
                ["autoplay_auto_restart"] = _cfg.AutoplayAutoRestart,
                ["background_keep_alive"] = _cfg.BackgroundKeepAlive,
                ["show_topbar_winrate"] = _cfg.ShowTopbarWinrate,
                ["top_n"] = _cfg.TopN,
                ["scan_interval_ms"] = _cfg.ScanIntervalMs,
                ["highlight_enabled"] = _cfg.HighlightEnabled,
            },
        };
        _bridge.Publish(root.ToJsonString());
    }

    private static JsonObject RowJson(HudRow row) => new JsonObject
    {
        ["text"] = row.Text ?? "",
        ["prob"] = row.Prob,
        ["delta"] = row.DeltaLogit,
        ["banned"] = row.Banned,
        ["best"] = row.Best,
        ["pending"] = row.Pending,
    };

    private static JsonNode NumNode(double? value) => value.HasValue ? JsonValue.Create(value.Value)! : null!;

    private static double? Num(JsonNode? n) => n == null || n.GetValueKind() == System.Text.Json.JsonValueKind.Null ? null : (double)n;

    private static string ContextLine(Decision d, ScanResult r)
    {
        bool zh = Labels.Chinese;
        RunState? run = d.Episode?.Run;
        string floor = run == null ? "" : (zh ? $" · 第{run.CurrentActIndex + 1}幕 {run.TotalFloor}层" : $" · act {run.CurrentActIndex + 1} floor {run.TotalFloor}");
        if (d.Context is CombatContext cc && cc.State != null)
        {
            var pcs = Scanner.GetLocalPlayer(run)?.PlayerCombatState;
            return floor + (zh ? $" · 回合 {cc.State.RoundNumber}" : $" · turn {cc.State.RoundNumber}") + (pcs != null ? (zh ? $" · 能量 {pcs.Energy}" : $" · energy {pcs.Energy}") : "");
        }
        if (d.Context is CardSelectContext sc)
        {
            return floor + (zh ? $" · 已选 {sc.Picked.Count}/{sc.MaxSelect}" : $" · picked {sc.Picked.Count}/{sc.MaxSelect}");
        }
        return floor;
    }

    private static string BusyText(string note) => note switch
    {
        "EnemySide" => "敌方回合",
        "ExecutorRunning" or "QueueNotEmpty" or "busy" => "动作执行中",
        "EndingPlayerTurn" => "回合结束中",
        "room change" => "切换房间",
        "popup" => "弹窗",
        "paused" => "已暂停",
        "overlay" => "界面打开中",
        "event loading" => "事件加载中",
        "rest" => "火堆动画中",
        "card select" => "选牌准备中",
        "card reward" => "卡牌奖励准备中",
        "crystal sphere" => "水晶球动画中",
        "selection screen opening" => "选择界面打开中",
        "reviving" => "复活中",
        "game over" => "对局结束",
        _ => note,
    };
}
