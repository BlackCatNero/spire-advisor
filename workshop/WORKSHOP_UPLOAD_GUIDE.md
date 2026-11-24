# Slay the Spire 2 (v0.113.1) Steam Workshop Upload Guide — SpireAdvisor

This guide documents the **ground-truth mod loading & Steam Workshop specifications** verified directly by decompiling `sts2.dll` (`v0.113.1`, commit `d09d48e5`) alongside Mega Crit's official **`sts2-mod-uploader`** workflow.

---

## 1. Exact STS2 v0.113.1 Modding & Workshop Architecture (Verified from `sts2.dll`)

### 1.1 No Built-in In-Game Uploader
Decompilation of `MegaCrit.Sts2.Core.Nodes.Screens.ModdingScreen.NModdingScreen` confirms that Slay the Spire 2's Settings → Mods screen exposes only two external links:
- **Get Mods** → `https://steamcommunity.com/app/2868840/workshop/` (Steam App ID **`2868840`**)
- **Make Mods** → `https://github.com/Alchyr/ModTemplate-StS2`

Uploading to Steam Workshop is performed externally using Mega Crit's official CLI tool **`sts2-mod-uploader`** (`ModUploader.exe`, available from Mega Crit's GitHub repository `megacrit/sts2-mod-uploader`) or community GUI wrappers such as `sts2-mod-uploader-ui`.

### 1.2 Exact Manifest Schema (`MegaCrit.Sts2.Core.Modding.ModManifest`)
> **Important:** Older early-access guides mention `mod_manifest.json` and `pck_name`. In **v0.113.1**, `ModManager.ReadModsInDirRecursive` scans all `*.json` files recursively inside both `<GameDir>/mods/` and Steam Workshop folders (`steamapps/workshop/content/2868840/<PublishedFileId>/`) and deserializes any JSON containing an `id` field into `ModManifest`:

```json
{
  "id": "SpireAdvisor",
  "name": "SpireAdvisor — AI Advisor & Auto-Play",
  "author": "YuuLuo",
  "description": "Real-time AI decision advisor & watchable auto-play for Slay the Spire 2 (v0.113.1)...",
  "version": "1.0.0",
  "has_pck": false,
  "has_dll": true,
  "dependencies": [],
  "affects_gameplay": false,
  "min_game_version": "0.113.1"
}
```

| Field | Type | STS2 v0.113.1 Loader Behavior |
|---|---|---|
| `id` | `string` (required) | Unique mod ID. **Never change after publishing.** Dictates exact filenames `<id>.dll` and `<id>.pck`, plus Godot resource namespace `res://<id>/...`. |
| `name` | `string` | Display title shown in Settings → Mods. |
| `author` | `string` | Author label shown in Settings → Mods. |
| `description` | `string` | Description text shown in Settings → Mods (supports Godot BBCode `[gold]...[/gold]`). |
| `version` | `string` | Semantic version (`major.minor.patch`). Used when resolving duplicates between local `mods/` and Steam Workshop (higher semver wins; on equal version, local `mods/` wins). |
| `has_pck` | `bool` | If `true`, loads `<modDir>/<id>.pck` via `ProjectSettings.LoadResourcePack(...)`. **Not required for code-only/HUD mods** — `has_pck: false` loads cleanly with zero Godot `.pck` export needed! |
| `has_dll` | `bool` | If `true`, loads `<modDir>/<id>.dll` via `AssemblyLoadContext.LoadFromAssemblyPath(...)`, then invokes static methods tagged with `[ModInitializer("Init")]`. |
| `dependencies` | `array` | Array of `{"id": "...", "min_version": "..."}` objects (legacy string arrays trigger `MOD_ERROR.MIGRATION_REQUIRED`). Empty `[]` for SpireAdvisor. |
| `affects_gameplay` | `bool` | Defaults to `true` in `ModManifest` if omitted! Setting `false` marks SpireAdvisor as a non-gameplay-altering utility mod. |
| `min_game_version` | `string` | Checked via `SemanticVersion` against `release_info.json`. Prevents loading on older incompatible game builds (`MOD_ERROR.GAME_VERSION_UNSUPPORTED`). |

Non-manifest JSON files inside the mod directory (such as `vocab/vocab.json`, `vocab/catalog.json`, and `SpireAdvisor.config.json`) have no `id`/`name`/`author`/`description`/`version` fields, so `ModManager.ReadModManifest` skips them silently with a benign info log.

### 1.3 `.pck` vs `.dll` & In-Game Mod Icon (`mod_image.png`)
- **Steam Workshop thumbnail** (`image.png` in the `sts2-mod-uploader` workspace root) is completely separate from the in-game Mods menu icon.
- In-game, `NModInfoContainer.Fill` optionally displays `res://<id>/mod_image.png` if a `.pck` provides that imported Godot `Texture2D`. With `"has_pck": false`, STS2 simply skips the in-game texture gracefully without any warning or error.
- If you later want an in-game icon inside Settings → Mods as well, export a Godot 4.5.1 PCK containing imported `res://SpireAdvisor/mod_image.png` as `SpireAdvisor.pck` and flip `"has_pck": true`.

### 1.4 Steam Branch Support & Local Workshop Testing
- `ModManager.CheckSteamBranchSupport()` queries `SteamUGC.GetSupportedGameVersionData` against STS2's Steam branches: `"public"`, `"public-beta"`, `"private-*"`, `"dev-test"`. If no branch restriction is set on the Workshop item, all branches are accepted.
- STS2 also supports local Workshop simulation: copying `workshop/upload/content/` into `<GameDir>/mods_STEAMTEST/SpireAdvisor/` loads it with `ModSource.SteamWorkshop`.

---

## 2. Steam Workshop Workspace Layout & Constraints

Mega Crit's `sts2-mod-uploader` (`ModUploader.exe`) expects this exact workspace layout (generated automatically at `workshop/upload/` by `scripts/package_workshop.ps1`):

```text
workshop/upload/
├── workshop.json          # Steam Workshop title, BBCode description, visibility, tags, changeNote
├── image.png              # Steam Workshop cover image (STRICTLY < 1 MB! 512x512 PNG provided)
├── mod_id.txt             # Auto-created by ModUploader.exe after first upload (tracks PublishedFileId)
└── content/               # Exact payload downloaded to steamapps/workshop/content/2868840/<id>/
    ├── SpireAdvisor.dll   # ~330 KB managed .NET 9 assembly (Windows + macOS)
    ├── SpireAdvisor.json  # ModManifest (id = "SpireAdvisor", has_dll = true, has_pck = false)
    └── vocab/
        ├── vocab.json     # ~102 KB v0.113.1 vocabulary (hash 0xB824481A)
        └── catalog.json   # ~1.5 MB v0.113.1 card/relic/enemy catalog (hash 0x6D9889A2)
```

### Image Specifications
- **Workshop Cover (`image.png`)**: `workshop/images/workshop_cover.png` → **512 × 512 px**, PNG, **strictly < 1 MB** (Steam's hard backend limit for `SetItemPreview`).
- **Workshop Gallery Screenshot #1**: `workshop/images/workshop_banner_16x9.png` → **1280 × 720 px** (16:9), PNG, **< 1 MB**. Upload this via the Steam Workshop web page ("Add/edit images & videos") after the initial CLI upload!

### Recommended Workshop Tags
- `Quality of Life`
- `UI`

---

## 3. Caveats for Mods with a Companion Local Python Inference Server

1. **Never bundle `.pt` weights or Python runtimes in Steam Workshop**: Keeping `content/` at ~2 MB ensures fast downloads across Windows & macOS and avoids Steam file-type/size issues.
2. **Clear user onboarding**: Both `workshop/description_zh.txt` and `workshop/description_en.txt` prominently explain that users need to run the companion local Python server (`server/start_server.ps1` or `server/start_server.sh`) with weights downloaded from `https://github.com/YuuLuo/spirenet`.
3. **Config survival across Workshop updates**: When `SpireAdvisor.dll` is loaded from `.../steamapps/workshop/content/2868840/<id>/`, `Entry.cs` automatically stores `SpireAdvisor.config.json` in `%LOCALAPPDATA%\SpireAdvisor\` (Windows) or `~/Library/Application Support/SpireAdvisor/` (macOS) instead of inside the Workshop content directory, so Steam Workshop updates **never wipe user hotkeys, delays, or HUD coordinates**.
4. **First-time modded save safety**: STS2 itself automatically copies unmodded saves to a separate `modded/` directory on first modded launch (`ModManager.CopyUnmoddedSaveFilesIfNeeded`). SpireAdvisor never touches save files.

---

## 4. Step-by-Step Upload Checklist

1. **Build & stage the Workshop workspace**:
   ```powershell
   # English Workshop description (starts as visibility="private" for safe verification)
   powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1 -DescriptionLang en -Visibility private

   # Or Chinese Workshop description
   powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1 -DescriptionLang zh -Visibility private
   ```
2. **Verify `workshop\upload\` contents**:
   - Confirm `content\SpireAdvisor.dll`, `content\SpireAdvisor.json`, `content\vocab\vocab.json`, `content\vocab\catalog.json` are present.
   - Confirm `image.png` is `< 1,048,576` bytes.
   - Review `workshop.json` (`title`, `description`, `tags`, `visibility`, `changeNote`).
3. **Download Mega Crit's `sts2-mod-uploader`** (ensure your Steam desktop client is running and logged into the publisher account, and you have accepted the Steam Workshop Legal Agreement).
4. **Upload as Private first**:
   ```powershell
   ModUploader.exe upload -w "C:\Users\yl\cc\spire-advisor\workshop\upload"
   ```
   - On first upload, `ModUploader.exe` writes the new Workshop item ID into `workshop\upload\mod_id.txt`. **Back up `mod_id.txt`** so future updates target the same Workshop page!
5. **Polish the Workshop page on Steam Web**:
   - Open your new Workshop item page (`https://steamcommunity.com/sharedfiles/filedetails/?id=<mod_id>`).
   - Upload `workshop/images/workshop_banner_16x9.png` as Gallery Screenshot #1 (and add in-game HUD / highlight screenshots).
   - Optionally add localized Chinese & English descriptions using Steam Workshop's per-language description editor (`workshop/description_zh.txt` and `workshop/description_en.txt`).
   - Subscribe to your own private item, verify STS2 loads it cleanly from Workshop, and verify HUD + F6–F10 work with the local Python server.
6. **Publish**:
   - Change visibility to **Public** on the Steam Workshop page (or re-run `package_workshop.ps1 -Visibility public` and `ModUploader.exe upload -w ...`).
