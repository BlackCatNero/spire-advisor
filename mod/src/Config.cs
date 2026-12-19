using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpireAdvisor;

/// <summary>
/// User configuration (SpireAdvisor.config.json), auto-generated with safe defaults on first launch.
/// Stored next to SpireAdvisor.dll for local installs, or in %LOCALAPPDATA%\SpireAdvisor (~/Library/Application Support/SpireAdvisor
/// on macOS) when loaded from Steam Workshop so Workshop updates never overwrite user settings.
/// </summary>
public sealed class Config
{
    [JsonPropertyName("server_host")] public string ServerHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("server_port")] public int ServerPort { get; set; } = 47800;
    [JsonPropertyName("auto_manage_server")] public bool AutoManageServer { get; set; } = true;
    [JsonPropertyName("models_dir")] public string ModelsDir { get; set; } = "";
    [JsonPropertyName("selected_model")] public string SelectedModel { get; set; } = "auto";
    [JsonPropertyName("server_device")] public string ServerDevice { get; set; } = "auto";
    [JsonPropertyName("server_python")] public string ServerPython { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "auto";
    [JsonPropertyName("scan_interval_ms")] public int ScanIntervalMs { get; set; } = 100;
    [JsonPropertyName("top_n")] public int TopN { get; set; } = 8;

    // ---- Hotkeys (Godot Key enum names) ----
    [JsonPropertyName("highlight_key")] public string HighlightKey { get; set; } = "F6";
    [JsonPropertyName("detail_key")] public string DetailKey { get; set; } = "F7";
    [JsonPropertyName("toggle_key")] public string ToggleKey { get; set; } = "F8";
    [JsonPropertyName("assist_key")] public string AssistKey { get; set; } = "F9";
    [JsonPropertyName("autoplay_key")] public string AutoplayKey { get; set; } = "F10";
    [JsonPropertyName("autoplay_combat_only_key")] public string AutoplayCombatOnlyKey { get; set; } = "Q";
    [JsonPropertyName("autoplay_non_combat_key")] public string AutoplayNonCombatKey { get; set; } = "";
    [JsonPropertyName("autoplay_custom_key")] public string AutoplayCustomKey { get; set; } = "";
    [JsonPropertyName("autoplay_off_key")] public string AutoplayOffKey { get; set; } = "";
    [JsonPropertyName("feedback_key")] public string FeedbackKey { get; set; } = "Tab";
    [JsonPropertyName("swing_toggle_key")] public string SwingToggleKey { get; set; } = "";
    [JsonPropertyName("swing_differ_key")] public string SwingDifferKey { get; set; } = "";
    [JsonPropertyName("choice_log_key")] public string ChoiceLogKey { get; set; } = "";
    [JsonPropertyName("feedback_prev_key")] public string FeedbackPrevKey { get; set; } = "";
    [JsonPropertyName("feedback_next_key")] public string FeedbackNextKey { get; set; } = "";
    [JsonPropertyName("map_route_key")] public string MapRouteKey { get; set; } = "N";
    [JsonPropertyName("settings_key")] public string SettingsKey { get; set; } = "F11";
    [JsonPropertyName("auto_scope_combat_normal")] public bool AutoCombatNormal { get; set; } = true;
    [JsonPropertyName("auto_scope_combat_elite")] public bool AutoCombatElite { get; set; } = false;
    [JsonPropertyName("auto_scope_combat_boss")] public bool AutoCombatBoss { get; set; } = false;
    [JsonPropertyName("auto_scope_map")] public bool AutoMap { get; set; } = true;
    [JsonPropertyName("auto_scope_card_reward")] public bool AutoCardReward { get; set; } = true;
    [JsonPropertyName("auto_scope_rewards")] public bool AutoRewards { get; set; } = true;
    [JsonPropertyName("auto_scope_shop")] public bool AutoShop { get; set; } = true;
    [JsonPropertyName("auto_scope_event")] public bool AutoEvent { get; set; } = true;
    [JsonPropertyName("auto_scope_rest")] public bool AutoRest { get; set; } = true;
    [JsonPropertyName("winrate_popup_enabled")] public bool WinratePopupEnabled { get; set; } = true;
    [JsonPropertyName("winrate_popup_threshold_pp")] public double WinratePopupMinPp { get; set; } = 0.5;
    [JsonPropertyName("winrate_popup_in_combat")] public bool WinratePopupCombat { get; set; } = true;
    [JsonPropertyName("winrate_popup_in_card_select")] public bool WinratePopupCard { get; set; } = true;
    [JsonPropertyName("winrate_popup_in_map")] public bool WinratePopupMap { get; set; } = true;
    [JsonPropertyName("winrate_popup_for_relic")] public bool WinratePopupRelic { get; set; } = false;
    [JsonPropertyName("winrate_popup_for_ancient")] public bool WinratePopupAncient { get; set; } = true;
    [JsonPropertyName("winrate_popup_in_other")] public bool WinratePopupOther { get; set; } = false;
    [JsonPropertyName("winrate_popup_only_if_differ")] public bool WinratePopupOnlyWhenDiffer { get; set; } = true;
    [JsonPropertyName("feedback_in_combat")] public bool FeedbackCombat { get; set; } = true;
    [JsonPropertyName("feedback_in_card_select")] public bool FeedbackCard { get; set; } = true;
    [JsonPropertyName("feedback_in_map")] public bool FeedbackMap { get; set; } = true;
    [JsonPropertyName("feedback_in_relic")] public bool FeedbackRelic { get; set; } = false;
    [JsonPropertyName("feedback_in_ancient")] public bool FeedbackAncient { get; set; } = true;
    [JsonPropertyName("feedback_in_other")] public bool FeedbackOther { get; set; } = false;
    [JsonPropertyName("feedback_history_max")] public int FeedbackHistoryMax { get; set; } = 20;
    [JsonPropertyName("choice_log_enabled")] public bool ChoiceLogEnabled { get; set; } = true;
    [JsonPropertyName("opacity_highlight")] public int OpacityHighlight { get; set; } = 100;
    [JsonPropertyName("opacity_map_highlight")] public int OpacityMapHighlight { get; set; } = 100;
    [JsonPropertyName("opacity_hud")] public int OpacityHud { get; set; } = 100;
    [JsonPropertyName("opacity_feedback")] public int OpacityFeedback { get; set; } = 100;
    [JsonPropertyName("map_only_recommended")] public bool MapOnlyRecommended { get; set; } = false;
    [JsonPropertyName("map_route_enabled")] public bool MapRouteEnabled { get; set; } = false;
    [JsonPropertyName("autoplay_lethal_guard")] public bool AutoplayLethalGuard { get; set; } = true;

    // ---- In-Game Highlight & Single-Step Assist ----
    [JsonPropertyName("highlight_enabled")] public bool HighlightEnabled { get; set; } = true;
    [JsonPropertyName("highlight_top_k")] public int HighlightTopK { get; set; } = 3;
    [JsonPropertyName("assist_click_enabled")] public bool AssistClickEnabled { get; set; } = false;

    // ---- Watchable Auto-Play (ALL OFF by default; press F10 in-game to toggle) ----
    [JsonPropertyName("autoplay_enabled")] public bool AutoplayEnabled { get; set; } = false;
    [JsonPropertyName("autoplay_auto_restart")] public bool AutoplayAutoRestart { get; set; } = false;
    [JsonPropertyName("autoplay_game_mode")] public string AutoplayGameMode { get; set; } = "AUTO";
    [JsonPropertyName("autoplay_character")] public string AutoplayCharacter { get; set; } = "AUTO";
    [JsonPropertyName("autoplay_ascension")] public int AutoplayAscension { get; set; } = -1;
    [JsonPropertyName("autoplay_delay_combat_card_ms")] public int AutoplayDelayCombatCardMs { get; set; } = 650;
    [JsonPropertyName("autoplay_delay_combat_end_turn_ms")] public int AutoplayDelayCombatEndTurnMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_map_ms")] public int AutoplayDelayMapMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_macro_ms")] public int AutoplayDelayMacroMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_card_select_ms")] public int AutoplayDelayCardSelectMs { get; set; } = 900;
    [JsonPropertyName("autoplay_delay_shop_open_ms")] public int AutoplayDelayShopOpenMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_auto_proceed_ms")] public int AutoplayDelayAutoProceedMs { get; set; } = 500;
    [JsonPropertyName("autoplay_delay_game_over_ms")] public int AutoplayDelayGameOverMs { get; set; } = 4000;
    [JsonPropertyName("autoplay_delay_menu_start_ms")] public int AutoplayDelayMenuStartMs { get; set; } = 2500;
    [JsonPropertyName("autoplay_hover_clear_ms")] public int AutoplayHoverClearMs { get; set; } = 1000;
    [JsonPropertyName("autoplay_double_click_guard_ms")] public int AutoplayDoubleClickGuardMs { get; set; } = 3500;

    // Keep full FPS & background audio only while Auto-Play is active (never mutates game save prefs).
    [JsonPropertyName("background_keep_alive")] public bool BackgroundKeepAlive { get; set; } = true;

    // Multiplayer ally setup cards (vulnerable, flank, buffs). Auto-play waits; the external window shows the warning.
    [JsonPropertyName("coop_wait_for_ally_synergy")] public bool CoopWaitForAllySynergy { get; set; } = true;
    [JsonPropertyName("coop_ally_wait_timeout_ms")] public int CoopAllyWaitTimeoutMs { get; set; } = 12000;

    // Wuppy is a persistent companion. Count damage it would soak, and prefer restoring it at rest when that heals more.
    [JsonPropertyName("protect_wuppy_hp")] public bool ProtectWuppyHp { get; set; } = true;
    [JsonPropertyName("prefer_wuppy_restore_at_rest")] public bool PreferWuppyRestoreAtRest { get; set; } = true;

    // Optional mirror of the in-game HUD. The game draws the advisor panel itself.
    [JsonPropertyName("gui_port")] public int GuiPort { get; set; } = 47821;
    [JsonPropertyName("launch_external_gui")] public bool LaunchExternalGui { get; set; } = false;
    [JsonPropertyName("gui_exe")] public string GuiExe { get; set; } = "";

    // ---- Diagnostics & HUD Appearance ----
    [JsonPropertyName("log_decisions")] public bool LogDecisions { get; set; } = false;
    [JsonPropertyName("dump_frames")] public bool DumpFrames { get; set; } = false;
    [JsonPropertyName("hud_zoom")] public float HudZoom { get; set; } = 1.0f;
    [JsonPropertyName("hud_mode")] public int HudMode { get; set; } = 0;
    [JsonPropertyName("hud_scale")] public float HudScale { get; set; } = 1.0f;
    [JsonPropertyName("hud_x")] public float HudX { get; set; } = -1;
    [JsonPropertyName("hud_y")] public float HudY { get; set; } = 132;
    [JsonPropertyName("start_visible")] public bool StartVisible { get; set; } = true;
    [JsonPropertyName("start_detailed")] public bool StartDetailed { get; set; } = false;
    [JsonPropertyName("show_topbar_winrate")] public bool ShowTopbarWinrate { get; set; } = true;

    // Draw the advisor on its own always-on-top window so a window capture of the game does not include it,
    // and capture software can select the "SpireAdvisor" window on its own.
    [JsonPropertyName("separate_capture_window")] public bool SeparateCaptureWindow { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

    public static string NormalizeAutoplayGameMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return "AUTO";
        }
        return mode.Trim().ToUpperInvariant() switch
        {
            "AUTO" => "AUTO",
            "STANDARD" => "STANDARD",
            "DREAD" => "DREAD",
            _ => "AUTO",
        };
    }

    public void ClampTimings()
    {
        ServerHost = string.IsNullOrWhiteSpace(ServerHost) ? "127.0.0.1" : ServerHost.Trim();
        ServerPort = ServerPort is >= 1 and <= 65535 ? ServerPort : 47800;
        SelectedModel = string.IsNullOrWhiteSpace(SelectedModel) ? "auto" : SelectedModel.Trim();
        HudScale = float.IsFinite(HudScale) ? Math.Clamp(HudScale, 0.65f, 1.8f) : 1.0f;
        TopN = Math.Clamp(TopN, 1, 16);
        HighlightTopK = Math.Clamp(HighlightTopK, 0, 16);
        OpacityHighlight = Math.Clamp(OpacityHighlight, 10, 100);
        OpacityMapHighlight = Math.Clamp(OpacityMapHighlight, 10, 100);
        OpacityHud = Math.Clamp(OpacityHud, 10, 100);
        OpacityFeedback = Math.Clamp(OpacityFeedback, 10, 100);
        HudMode = Math.Clamp(HudMode, 0, 2);
        HudZoom = float.IsFinite(HudZoom) ? Math.Clamp(HudZoom, 0.6f, 2.2f) : 1.0f;
        WinratePopupMinPp = double.IsFinite(WinratePopupMinPp) ? Math.Clamp(WinratePopupMinPp, 0.1, 20.0) : 0.5;
        FeedbackHistoryMax = Math.Clamp(FeedbackHistoryMax, 1, 200);
        AutoplayGameMode = NormalizeAutoplayGameMode(AutoplayGameMode);
        AutoplayCharacter = string.IsNullOrWhiteSpace(AutoplayCharacter) ? "AUTO" : AutoplayCharacter.Trim().ToUpperInvariant();
        AutoplayAscension = Math.Clamp(AutoplayAscension, -1, 10);
        ScanIntervalMs = Math.Clamp(ScanIntervalMs, 30, 2000);
        AutoplayDelayCombatCardMs = Math.Clamp(AutoplayDelayCombatCardMs, 50, 15000);
        AutoplayDelayCombatEndTurnMs = Math.Clamp(AutoplayDelayCombatEndTurnMs, 50, 15000);
        AutoplayDelayMapMs = Math.Clamp(AutoplayDelayMapMs, 50, 30000);
        AutoplayDelayMacroMs = Math.Clamp(AutoplayDelayMacroMs, 50, 30000);
        AutoplayDelayCardSelectMs = Math.Clamp(AutoplayDelayCardSelectMs, 50, 15000);
        AutoplayDelayShopOpenMs = Math.Clamp(AutoplayDelayShopOpenMs, 100, 15000);
        AutoplayDelayAutoProceedMs = Math.Clamp(AutoplayDelayAutoProceedMs, 50, 15000);
        AutoplayDelayGameOverMs = Math.Clamp(AutoplayDelayGameOverMs, 500, 30000);
        AutoplayDelayMenuStartMs = Math.Clamp(AutoplayDelayMenuStartMs, 500, 30000);
        AutoplayHoverClearMs = Math.Clamp(AutoplayHoverClearMs, 0, 10000);
        AutoplayDoubleClickGuardMs = Math.Clamp(AutoplayDoubleClickGuardMs, 500, 15000);
        CoopAllyWaitTimeoutMs = Math.Clamp(CoopAllyWaitTimeoutMs, 0, 120000);
        int guiPort = GuiPort;
        GuiPort = guiPort >= 1 && guiPort <= 65535 ? GuiPort : 47821;
    }

    public void ResetSettingsToDefaults()
    {
        Config d = new Config();
        SelectedModel = d.SelectedModel;
        ScanIntervalMs = d.ScanIntervalMs;
        HighlightEnabled = d.HighlightEnabled;
        AssistClickEnabled = d.AssistClickEnabled;
        ShowTopbarWinrate = d.ShowTopbarWinrate;
        SeparateCaptureWindow = d.SeparateCaptureWindow;
        AutoplayAutoRestart = d.AutoplayAutoRestart;
        AutoplayGameMode = d.AutoplayGameMode;
        AutoplayCharacter = d.AutoplayCharacter;
        AutoplayAscension = d.AutoplayAscension;
        BackgroundKeepAlive = d.BackgroundKeepAlive;
        AutoplayDelayCombatCardMs = d.AutoplayDelayCombatCardMs;
        AutoplayDelayCombatEndTurnMs = d.AutoplayDelayCombatEndTurnMs;
        AutoplayDelayMapMs = d.AutoplayDelayMapMs;
        AutoplayDelayMacroMs = d.AutoplayDelayMacroMs;
        AutoplayDelayCardSelectMs = d.AutoplayDelayCardSelectMs;
        AutoplayDelayShopOpenMs = d.AutoplayDelayShopOpenMs;
        AutoplayDelayAutoProceedMs = d.AutoplayDelayAutoProceedMs;
        AutoplayDelayGameOverMs = d.AutoplayDelayGameOverMs;
        AutoplayDelayMenuStartMs = d.AutoplayDelayMenuStartMs;
        AutoplayHoverClearMs = d.AutoplayHoverClearMs;
        AutoplayDoubleClickGuardMs = d.AutoplayDoubleClickGuardMs;
        CoopWaitForAllySynergy = d.CoopWaitForAllySynergy;
        CoopAllyWaitTimeoutMs = d.CoopAllyWaitTimeoutMs;
        ProtectWuppyHp = d.ProtectWuppyHp;
        PreferWuppyRestoreAtRest = d.PreferWuppyRestoreAtRest;
        OpacityHighlight = d.OpacityHighlight;
        OpacityMapHighlight = d.OpacityMapHighlight;
        OpacityHud = d.OpacityHud;
        OpacityFeedback = d.OpacityFeedback;
        WinratePopupEnabled = d.WinratePopupEnabled;
        WinratePopupMinPp = d.WinratePopupMinPp;
        WinratePopupOnlyWhenDiffer = d.WinratePopupOnlyWhenDiffer;
        MapOnlyRecommended = d.MapOnlyRecommended;
        MapRouteEnabled = d.MapRouteEnabled;
        AutoplayLethalGuard = d.AutoplayLethalGuard;
        AutoCombatNormal = d.AutoCombatNormal;
        AutoCombatElite = d.AutoCombatElite;
        AutoCombatBoss = d.AutoCombatBoss;
        AutoMap = d.AutoMap;
        AutoCardReward = d.AutoCardReward;
        AutoRewards = d.AutoRewards;
        AutoShop = d.AutoShop;
        AutoEvent = d.AutoEvent;
        AutoRest = d.AutoRest;
    }

    public static Config Load(string path)
    {
        if (!File.Exists(path))
        {
            Config c = new Config();
            c.Save(path);
            return c;
        }
        Config loaded = JsonSerializer.Deserialize<Config>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty config " + path);
        loaded.ClampTimings();
        return loaded;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
