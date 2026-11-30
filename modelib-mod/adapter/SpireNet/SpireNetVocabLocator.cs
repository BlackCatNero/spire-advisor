using System.Text.Json;
using MegaCrit.Sts2.Core.Modding;
using Modelib.Adapters;
using SpireHost.Obs.Vocab;

namespace Modelib.Adapters.SpireNet;

internal sealed class SpireNetVocabAssets
{
    public required string Directory { get; init; }
    public required VocabSet Vocab { get; init; }
    public required int CatalogHash { get; init; }
    public required Templates Templates { get; init; }

    public uint VocabHashU => unchecked((uint)Vocab.Hash);
    public uint CatalogHashU => unchecked((uint)CatalogHash);
}

/// <summary>
/// Resolves and caches SpireNet's <c>vocab.json</c> plus <c>CatalogHash</c> (hashed directly from <c>catalog.json</c>
/// when present, or read from <c>catalog_hash.json</c>). Safe under <c>AssemblyLoadContext.LoadFromStream</c>
/// (where <c>Assembly.Location</c> is empty) by scanning <see cref="ModManager.Mods"/> for <c>Modelib.SpireNet</c>
/// and <c>SpireAdvisor</c>, plus <c>Modelib.dll</c>'s directory and optional env/config overrides.
/// </summary>
internal static class SpireNetVocabLocator
{
    public const string EnvVar = "MODELIB_SPIRENET_VOCAB_DIR";
    public const string LegacyEnvVar = "SPIRENET_VOCAB_DIR";
    public const string ConfigKey = "spirenet_vocab_dir";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, SpireNetVocabAssets> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string? TryFindDefaultDir()
    {
        foreach (string candidate in CandidateDirs(explicitDir: null))
        {
            if (HasVocabFiles(candidate))
                return Path.GetFullPath(candidate);
        }
        return null;
    }

    public static SpireNetVocabAssets Load(string? explicitDir)
    {
        string? resolved = null;
        var checkedDirs = new List<string>();
        foreach (string candidate in CandidateDirs(explicitDir))
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full;
            try { full = Path.GetFullPath(candidate); }
            catch { continue; }
            if (!checkedDirs.Contains(full)) checkedDirs.Add(full);
            if (HasVocabFiles(full))
            {
                resolved = full;
                break;
            }
        }

        if (resolved == null)
        {
            string cfgPath = ModelibConfigPath();
            string hint = explicitDir != null
                ? $"指定的 adapter.vocab_dir 缺少 vocab.json 或 catalog.json/catalog_hash.json：{explicitDir}"
                : $"未找到 SpireNet 词表目录（需包含 vocab.json 与 catalog.json 或 catalog_hash.json；默认随 Modelib.SpireNet 附带在 vocab/，也可用 {EnvVar} / {cfgPath} 的 {ConfigKey} 或 adapter.vocab_dir 指定）。已检查：{string.Join(" ; ", checkedDirs)}";
            throw new NotSupportedException(hint);
        }

        lock (Gate)
        {
            if (Cache.TryGetValue(resolved, out SpireNetVocabAssets? cached))
                return cached;

            string vp = Path.Combine(resolved, "vocab.json");
            string cp = Path.Combine(resolved, "catalog.json");
            string hp = Path.Combine(resolved, "catalog_hash.json");

            VocabSet vocab = VocabSet.FromJson(CanonicalJson.ParseFile(vp));
            int catalogHash;
            if (File.Exists(cp))
            {
                object? catalog = CanonicalJson.ParseFile(cp);
                catalogHash = CanonicalJson.Hash(catalog);
                if (catalog is not JObj root
                    || !root.TryGetValue("vocab_hash", out object? vh)
                    || vh == null
                    || unchecked((int)Convert.ToInt64(vh)) != vocab.Hash)
                {
                    throw new InvalidOperationException($"catalog.json ({cp}) 与 vocab.json ({vp}, hash=0x{unchecked((uint)vocab.Hash):X8}) 不匹配。");
                }
            }
            else if (File.Exists(hp))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(hp));
                JsonElement root = doc.RootElement;
                if (!root.TryGetProperty("vocab_hash", out JsonElement vhEl) || !vhEl.TryGetInt64(out long vhRaw)
                    || unchecked((int)vhRaw) != vocab.Hash)
                {
                    throw new InvalidOperationException($"catalog_hash.json ({hp}) 与 vocab.json ({vp}, hash=0x{unchecked((uint)vocab.Hash):X8}) 不匹配。");
                }
                if (!root.TryGetProperty("catalog_hash", out JsonElement chEl) || !chEl.TryGetInt64(out long chRaw))
                {
                    throw new InvalidOperationException($"catalog_hash.json ({hp}) 缺少整数 catalog_hash。");
                }
                catalogHash = unchecked((int)chRaw);
            }
            else
            {
                throw new NotSupportedException($"目录 {resolved} 缺少 catalog.json 或 catalog_hash.json。");
            }

            var loaded = new SpireNetVocabAssets
            {
                Directory = resolved,
                Vocab = vocab,
                CatalogHash = catalogHash,
                Templates = new Templates(),
            };
            Cache[resolved] = loaded;
            return loaded;
        }
    }

    private static bool HasVocabFiles(string dir) =>
        Directory.Exists(dir)
        && File.Exists(Path.Combine(dir, "vocab.json"))
        && (File.Exists(Path.Combine(dir, "catalog.json")) || File.Exists(Path.Combine(dir, "catalog_hash.json")));

    private static string ModelibConfigPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(string.IsNullOrEmpty(appData) ? "." : appData, "Modelib", "config.json");
    }

    private static string? TryReadModelibConfigString(string key)
    {
        try
        {
            string path = ModelibConfigPath();
            if (!File.Exists(path)) return null;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(key, out JsonElement el)
                && el.ValueKind == JsonValueKind.String)
            {
                string? val = el.GetString();
                if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
            }
        }
        catch
        {
            // fail-open
        }
        return null;
    }

    private static IEnumerable<string> TryGetLoadedModVocabDirs()
    {
        var dirs = new List<string>();
        try
        {
            var mods = ModManager.Mods;
            if (mods == null) return dirs;

            // Prioritize Modelib.SpireNet, then SpireAdvisor, then any other loaded mod shipping vocab/ or spirenet_vocab/.
            foreach (string preferredId in new[] { "Modelib.SpireNet", "SpireAdvisor" })
            {
                foreach (var mod in mods)
                {
                    if (mod.state != ModLoadState.Loaded || string.IsNullOrEmpty(mod.path)) continue;
                    if (!string.Equals(mod.manifest?.id, preferredId, StringComparison.OrdinalIgnoreCase)) continue;
                    string modDir = Directory.Exists(mod.path) ? mod.path : Path.GetDirectoryName(mod.path) ?? mod.path;
                    dirs.Add(Path.Combine(modDir, "vocab"));
                    dirs.Add(Path.Combine(modDir, "spirenet_vocab"));
                }
            }
            foreach (var mod in mods)
            {
                if (mod.state != ModLoadState.Loaded || string.IsNullOrEmpty(mod.path)) continue;
                string modDir = Directory.Exists(mod.path) ? mod.path : Path.GetDirectoryName(mod.path) ?? mod.path;
                dirs.Add(Path.Combine(modDir, "spirenet_vocab"));
                dirs.Add(Path.Combine(modDir, "vocab"));
            }
        }
        catch
        {
            // ModManager may be unavailable in pure unit-test hosts.
        }
        return dirs;
    }

    private static IEnumerable<string> CandidateDirs(string? explicitDir)
    {
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            yield return explicitDir;
            yield break;
        }

        string? envDir = Environment.GetEnvironmentVariable(EnvVar);
        if (!string.IsNullOrWhiteSpace(envDir))
            yield return envDir.Trim();

        string? cfgDir = TryReadModelibConfigString(ConfigKey);
        if (!string.IsNullOrWhiteSpace(cfgDir))
            yield return cfgDir;

        string? legacyEnv = Environment.GetEnvironmentVariable(LegacyEnvVar);
        if (!string.IsNullOrWhiteSpace(legacyEnv))
            yield return legacyEnv.Trim();

        foreach (string modVocab in TryGetLoadedModVocabDirs())
            yield return modVocab;

        // Note: Assembly.Location is empty when loaded via AdapterPluginLoader's LoadFromStream; check both
        // our assembly (if disk-loaded) and Modelib.dll's directory (always disk-loaded by ModManager).
        string? selfLoc = typeof(SpireNetVocabLocator).Assembly.Location;
        if (!string.IsNullOrEmpty(selfLoc))
        {
            string? selfDir = Path.GetDirectoryName(selfLoc);
            if (!string.IsNullOrEmpty(selfDir))
            {
                yield return Path.Combine(selfDir, "vocab");
                yield return Path.Combine(selfDir, "..", "vocab");
                yield return Path.Combine(selfDir, "spirenet_vocab");
            }
        }

        string? modelibLoc = typeof(IObservationAdapter).Assembly.Location;
        if (!string.IsNullOrEmpty(modelibLoc))
        {
            string? modelibDir = Path.GetDirectoryName(modelibLoc);
            if (!string.IsNullOrEmpty(modelibDir))
            {
                yield return Path.Combine(modelibDir, "spirenet_vocab");
                yield return Path.Combine(modelibDir, "..", "Modelib.SpireNet", "vocab");
                yield return Path.Combine(modelibDir, "..", "SpireAdvisor", "vocab");
            }
        }

        if (!string.IsNullOrEmpty(AppContext.BaseDirectory))
            yield return Path.Combine(AppContext.BaseDirectory, "spirenet_vocab");
    }
}
