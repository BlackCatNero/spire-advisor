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
    [JsonPropertyName("language")] public string Language { get; set; } = "auto";
    [JsonPropertyName("scan_interval_ms")] public int ScanIntervalMs { get; set; } = 100;
    [JsonPropertyName("top_n")] public int TopN { get; set; } = 8;

    // ---- Hotkeys (Godot Key enum names) ----
    [JsonPropertyName("highlight_key")] public string HighlightKey { get; set; } = "F6";
    [JsonPropertyName("detail_key")] public string DetailKey { get; set; } = "F7";
    [JsonPropertyName("toggle_key")] public string ToggleKey { get; set; } = "F8";
    [JsonPropertyName("assist_key")] public string AssistKey { get; set; } = "F9";
    [JsonPropertyName("autoplay_key")] public string AutoplayKey { get; set; } = "F10";

    // ---- In-Game Highlight & Single-Step Assist ----
    [JsonPropertyName("highlight_enabled")] public bool HighlightEnabled { get; set; } = true;
    [JsonPropertyName("highlight_top_k")] public int HighlightTopK { get; set; } = 3;
    [JsonPropertyName("assist_click_enabled")] public bool AssistClickEnabled { get; set; } = false;

    // ---- Watchable Auto-Play (ALL OFF by default; press F10 in-game to toggle) ----
    [JsonPropertyName("autoplay_enabled")] public bool AutoplayEnabled { get; set; } = false;
    [JsonPropertyName("autoplay_auto_restart")] public bool AutoplayAutoRestart { get; set; } = false;
    [JsonPropertyName("autoplay_character")] public string AutoplayCharacter { get; set; } = "SILENT";
    [JsonPropertyName("autoplay_ascension")] public int AutoplayAscension { get; set; } = 10;
    [JsonPropertyName("autoplay_delay_combat_card_ms")] public int AutoplayDelayCombatCardMs { get; set; } = 650;
    [JsonPropertyName("autoplay_delay_combat_end_turn_ms")] public int AutoplayDelayCombatEndTurnMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_macro_ms")] public int AutoplayDelayMacroMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_card_select_ms")] public int AutoplayDelayCardSelectMs { get; set; } = 900;
    [JsonPropertyName("autoplay_delay_auto_proceed_ms")] public int AutoplayDelayAutoProceedMs { get; set; } = 500;
    [JsonPropertyName("autoplay_delay_game_over_ms")] public int AutoplayDelayGameOverMs { get; set; } = 4000;

    // Keep full FPS & background audio only while Auto-Play is active (never mutates game save prefs).
    [JsonPropertyName("background_keep_alive")] public bool BackgroundKeepAlive { get; set; } = true;

    // ---- Diagnostics & HUD Appearance ----
    [JsonPropertyName("log_decisions")] public bool LogDecisions { get; set; } = false;
    [JsonPropertyName("dump_frames")] public bool DumpFrames { get; set; } = false;
    [JsonPropertyName("hud_scale")] public float HudScale { get; set; } = 1.0f;
    [JsonPropertyName("hud_x")] public float HudX { get; set; } = -1;
    [JsonPropertyName("hud_y")] public float HudY { get; set; } = 132;
    [JsonPropertyName("start_visible")] public bool StartVisible { get; set; } = true;
    [JsonPropertyName("start_detailed")] public bool StartDetailed { get; set; } = false;

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

    public static Config Load(string path)
    {
        if (!File.Exists(path))
        {
            Config c = new Config();
            c.Save(path);
            return c;
        }
        return JsonSerializer.Deserialize<Config>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty config " + path);
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }
}
