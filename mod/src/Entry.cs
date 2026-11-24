using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;

namespace SpireAdvisor;

/// <summary>
/// Mod entry point (ModManager calls Init once on the main thread during game startup).
/// Installs read-only Harmony prefixes (selection prompt capture, intent tracker, input log, optional background guard),
/// then attaches the HUD overlay, Top-K highlighter, and advisor loop after game startup completes.
/// Never modifies game rules, saves, or RNG; auto-play and single-step assist are disabled by default.
/// </summary>
[ModInitializer("Init")]
public static class Entry
{
    public const string Version = "1.0.0";

    public static string ModDir = "";
    public static Config Config = null!;
    public static AdvisorLoop? Loop;

    public static void Init()
    {
        ModDir = Path.GetDirectoryName(typeof(Entry).Assembly.Location)!;
        // Logs, decision logs, frame dumps, and Workshop-safe configs live outside the game's save directory.
        string? envLogDir = System.Environment.GetEnvironmentVariable("SPIRE_ADVISOR_LOG_DIR");
        string dataDir = string.IsNullOrEmpty(envLogDir)
            ? Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "SpireAdvisor")
            : envLogDir;
        Log.Open(dataDir);

        string configPath = ResolveConfigPath(ModDir, dataDir);
        Config = Config.Load(configPath);
        Log.Info($"SpireAdvisor {Version} init: mod dir {ModDir}, config {configPath}, server {Config.ServerHost}:{Config.ServerPort}");

        Harmony h = new Harmony("yuuluo.spireadvisor");
        SelectionCapture.Install(h);
        IntentTracker.Install(h);
        InputLog.Install(h);
        BackgroundGuard.Install(h);
        Log.Info("read-only patches installed: " + SelectionCapture.PatchCount + " selection captures, intent tracker, input log, " + BackgroundGuard.PatchCount + " background guards");
        Callable.From(() => { _ = Start(configPath); }).CallDeferred();
    }

    private static string ResolveConfigPath(string modDir, string dataDir)
    {
        string localCfg = Path.Combine(modDir, "SpireAdvisor.config.json");
        if (File.Exists(localCfg))
        {
            return localCfg;
        }
        // When subscribed via Steam Workshop (steamapps/workshop/content/2868840/...), store config in the
        // per-user data directory so Workshop updates never overwrite user settings.
        string normalized = modDir.Replace('\\', '/');
        bool isWorkshop = normalized.Contains("/workshop/content/2868840/", StringComparison.OrdinalIgnoreCase);
        if (isWorkshop)
        {
            return Path.Combine(dataDir, "SpireAdvisor.config.json");
        }
        return localCfg;
    }

    private static async Task Start(string configPath)
    {
        try
        {
            NGame game = NGame.Instance ?? throw new InvalidOperationException("NGame missing");
            await game.GameStartupComplete;
            string version = ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? throw new InvalidOperationException("no release_info");
            Labels.Detect(Config.Language);
            FrameSource frames = new FrameSource(Path.Combine(ModDir, "vocab"), version);
            Log.Info($"vocabulary 0x{frames.VocabHash:X8} catalog 0x{unchecked((uint)frames.CatalogHash):X8} for game {version}; language {(Labels.Chinese ? "zh" : "en")}");
            SceneTree tree = (SceneTree)Engine.GetMainLoop();
            string lang = LocManager.Instance?.Language ?? "";
            if (Labels.Chinese || FontManager.NeedsFontSubstitution(lang))
            {
                string set = FontManager.NeedsFontSubstitution(lang) ? lang : "zhs";
                Ui.Hud.BodyFont = set == "zhs" ? ResourceLoader.Load<Font>("res://themes/fonts/zhs/source_han_serif_sc_medium_shared.tres") : FontManager.GetSubstituteFont(set, FontType.Regular);
                Ui.Hud.BoldFont = FontManager.GetSubstituteFont(set, FontType.Bold);
            }
            else
            {
                Label? sample = Game.Assist.FindAll<Label>(game).Find(l => l.GetThemeFont("font")?.ResourcePath is { Length: > 0 });
                Ui.Hud.BodyFont = sample?.GetThemeFont("font");
            }
            Log.Info($"fonts: game language {lang}, hud body {Ui.Hud.BodyFont?.ResourcePath ?? "-"}, bold {Ui.Hud.BoldFont?.ResourcePath ?? "-"}");
            Loop = new AdvisorLoop(Config, configPath, frames, tree.Root);
            Loop.Assist = Assist.Apply;
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(Loop.OnFrame));
            Log.Info("advisor started");
        }
        catch (Exception e)
        {
            Log.Error("start failed: " + e);
        }
    }
}
