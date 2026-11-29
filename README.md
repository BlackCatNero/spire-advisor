# SpireAdvisor — Slay the Spire 2 AI Advisor & Auto-Play Mod

> **中文简介**：《杀戮尖塔2》（v0.114.0）游戏内实时 AI 决策顾问与可观赏自动爬塔 Mod。通过轻量本地 Python 推理服务加载训练好的 [SpireNet](https://github.com/YuuLuo/spirenet) 强化学习模型，实时展示动作概率、胜率 P(Win)、局面估值 V、游戏画面 Top-K 高亮框，并支持一键辅助点击（F9）与可观赏自动爬塔（F10）。默认只读、不改游戏规则与存档。
>
> **English Summary**: Real-time AI tactical advisor overlay, on-screen Top-K highlights, single-step assist (F9), and watchable auto-play (F10) for **Slay the Spire 2 (v0.114.0)** backed by a lightweight local Python [SpireNet](https://github.com/YuuLuo/spirenet) inference server. Strictly fair-play (public screen state only), read-only by default, cross-platform Windows & macOS.

---

## Features / 核心功能

- **Real-Time AI HUD (`F8` / `F7`)**: Ranked Top-8 legal actions (plus End Turn / Potions), run win probability `P(Win)`, value `V`, combat post-fight HP prediction, remaining floors estimate, and millisecond inference latency. Left-drag to move (position saved automatically).
- **In-Game Settings Menu (`F11` or HUD `⚙` button)**: Adjust all 12 timing/delay settings (combat card, end turn, card select, map travel, macro choices, shop open wait, auto-proceed, game-over pause, menu auto-start, scan interval, hover-tooltip auto-clear, anti-double-click guard) with sliders + `-`/`+` step buttons, 4 speed presets, quick toggles, live real-time application, automatic persistence, and one-click Reset Defaults.
- **On-Screen Top-K UI Highlights (`F6`)**: Pulsing gold frame + percentage badge on the #1 recommended card, map node, potion, shop slot, event option, rest option, reward, or card selection (with red target marker on the targeted enemy), plus #2/#3 blue badges. Purely mouse-transparent.
- **Single-Step Assist (`F9`, OFF by default)**: Enable via the in-game Settings menu (`F11`) or `"assist_click_enabled": true` in config to execute the #1 recommended action one click at a time.
- **Watchable Auto-Play (`F10`, OFF by default)**: Human-paced automatic play through the game's normal UI entry points, with configurable delays, hover-tooltip anti-blocking hygiene (never hijacks OS cursor), automatic shop inventory opening before purchases, `CardSelect` anti-stall handling, Fairy-in-a-Bottle / Lizard Tail revival guard, duplicate-card argmax parity, optional `auto_restart` (OFF by default), and optional `background_keep_alive` while auto-play is active.
- **UXGuard v5 (ON by default, `--no-ux-guard` to disable)**: Zero-win-rate-loss polish that ends turn immediately on guaranteed safe poison lethal, prevents re-opening skipped card rewards on the same floor, and blocks pointless potion discards across Combat, Map, Rest, Reward, Shop (including protecting potions bought during the current shop visit), and Event (including post-victory `THE_ARCHITECT` and Sozu checks).
- **Multi-Character Auto Model Switching**: Place multiple character checkpoints (e.g. Silent & Defect) in `models/` and the server automatically switches to the matching model when you start a run (or pin one via `--model` / `--ckpt`).
- **Fair-Play & Safe**: Uses the exact public observation encoder (`mod/HostSrc/`) — never reads draw order, RNG seeds, or unrevealed rooms; never mutates game rules or save files.

---

## Repository Layout / 目录结构

```text
spire-advisor/
├── mod/                     # C# (.NET 9) STS2 Mod source + SpireAdvisor.json manifest
│   ├── src/                 # Entry, Config, AdvisorLoop, AutoPlay, Assist, Hud, Highlighter, Scanner
│   ├── HostSrc/             # Unmodified fair-play ObsEncoder & Driver types
│   ├── Shim/                # Compile-time access shims
│   └── refs/                # Compile-time game reference DLLs (gitignored; see mod/refs/README.md)
├── server/                  # Lightweight local Python TCP inference server (no web/broadcast bloat)
│   ├── advisor_server.py    # TCP server CLI (default 127.0.0.1:47800)
│   ├── infer.py             # Checkpoint loader, CycleBan + PublicHistory, SpireNet forward, UXGuard
│   ├── protocol.py          # Length-prefixed TCP wire protocol
│   ├── ux_guard.py          # UXGuard v5 zero-loss inference polish
│   ├── spire/               # Pure-Python SpireNet, Tokenizer, HL-Gauss & Mech modules
│   ├── tests/               # Self-contained automated server & UXGuard v5 tests
│   ├── requirements.txt     # torch>=2.2, numpy>=1.26
│   ├── start_server.ps1     # Windows launcher
│   └── start_server.sh      # macOS / Linux launcher
├── vocab/                   # STS2 v0.114.0 vocab.json, catalog.json, removal-ratings.json, fair-localization-eng.json (+ v01131/)
├── models/                  # Place downloaded .pt checkpoints here (*.pt is gitignored)
├── scripts/                 # build_mod.ps1, package_workshop.ps1, install_mac.sh, uninstall_mac.sh
└── workshop/                # Steam Workshop upload guide, BBCode descriptions, cover & banner images
```

---

## Quickstart / 快速开始

### 1. Subscribe & Drop Model Weights / 订阅 Mod 并放入模型权重（推荐方式）
As of **v1.4.0**, the Steam Workshop package bundles the local Python inference server (`server/`) and vocabulary tables directly inside the mod:
1. Subscribe to **SpireAdvisor** on Steam Workshop and enable it in **Settings → Mods**.
2. Download one or more `.pt` checkpoints from **https://github.com/YuuLuo/spirenet/releases/tag/v2.0** (game v0.114.0): `silent-19m-ema.pt`, `defect-19m-ema.pt`, `ironclad-4m-ema.pt`, `fool-19m-ema.pt` (one file per character; multiple characters auto-switch).
3. Launch the game and click **📂 Open Models Folder** on the HUD (or in `F11` Settings) to open `%LOCALAPPDATA%\SpireAdvisor\models\` and drop the `.pt` file(s) in.
   - **Zero-install auto-start & auto-stop**: The mod automatically starts the local Python inference server on game launch (reusing system Python 3.10+ if available, or auto-downloading an isolated ~11 MB portable Python 3.11 into `~/.spireadvisor/py311` on Windows / `~/.spireadvisor/python` on macOS & Linux, then installing `torch` + `numpy` on first run) and automatically terminates it when the game exits (guarded by a `--parent-pid` watchdog so it never leaves orphan processes).
   - **External server friendly**: If you already run an external server on `127.0.0.1:47800`, the mod passively connects to it without starting a duplicate or stopping your external server.

模型权重（`.pt`）不在 git 仓库或创意工坊包体中分发；从 [SpireNet v2.0](https://github.com/YuuLuo/spirenet/releases/tag/v2.0) 按需下载对应角色的 `.pt` 放入 `%LOCALAPPDATA%\SpireAdvisor\models\` 即可（游戏内点击「📂 打开模型目录」一键定位，放好后几秒内自动拉起，无需重启游戏）。SpireNet v2.0 暂不含储君（Regent）与亡灵契约师（Necrobinder）权重。

### 2. Optional: Manual Local Python Inference Server / 可选：手动启动本地推理服务

**Windows (PowerShell):**
```powershell
powershell -ExecutionPolicy Bypass -File server\start_server.ps1
```

**macOS / Linux:**
```sh
sh server/start_server.sh
```

On first launch, the launcher creates `~/.spireadvisor/venv` and installs `torch` + `numpy`. Wait until you see:
```text
listening on tcp://127.0.0.1:47800
```

Useful CLI options:
```powershell
server\start_server.ps1 -Model silent               # pin Silent model in models\
server\start_server.ps1 -Model defect               # pin Defect model in models\
server\start_server.ps1 -Ckpt models\other.pt -Device cpu -Port 47800
server\start_server.ps1 -NoUxGuard                 # disable UXGuard v5
server\start_server.ps1 -NoAutoSwitch              # disable automatic Silent/Defect switching
server\start_server.ps1 -Weights online            # use online weights instead of EMA
```

### 3. Install the Mod / 安装 Mod
- **Via Steam Workshop (recommended)**: Subscribe to SpireAdvisor on the Slay the Spire 2 Steam Workshop, then enable it in **Settings → Mods** (restart once on first-time mod activation).
- **Build from source (Windows)**:
  ```powershell
  # Build & package only -> dist\SpireAdvisor\ (never touches your game install)
  powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1

  # Explicitly install into your Steam STS2 install (or pass -GameDir "<path>")
  powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Install

  # Uninstall (<GameDir>\mods\SpireAdvisor only)
  powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Uninstall
  ```
- **Stage Steam Workshop upload folder (`workshop/upload/`)**:
  ```powershell
  powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1
  ```
  See [workshop/WORKSHOP_UPLOAD_GUIDE.md](workshop/WORKSHOP_UPLOAD_GUIDE.md) for the full Steam Workshop specification and upload walkthrough.

---

## Hotkeys / 快捷键

| Key | Action (EN) | 作用（中文） |
|---|---|---|
| **F6** | Toggle on-screen Top-K highlights (default ON) | 开 / 关游戏画面 Top-K 高亮框（默认开） |
| **F7** | Toggle details (Δlogit, entropy, legal count, step, encode ms) | 展开 / 收起详情 |
| **F8** | Show / hide HUD overlay | 显示 / 隐藏 HUD 面板 |
| **F9** | Single-step assist click (requires `assist_click_enabled: true`) | 单步辅助点击（需设置或配置开启） |
| **F10** | Toggle watchable auto-play ON / OFF (default OFF) | 开 / 关自动爬塔（默认关） |
| **F11** | Open / close in-game Settings menu (also via HUD `⚙` button; `Esc` closes) | 打开 / 关闭游戏内设置菜单（也可点 HUD 右上角 `⚙ 设置`） |
| **Left-drag HUD** | Move HUD panel (saved automatically) | 拖动 HUD 面板（自动保存位置） |

---

## Configuration (`SpireAdvisor.config.json`) / 配置说明

Most timing & behavior settings can be adjusted live in-game via **`F11`** (or the HUD **`⚙ 设置`** button) and are saved automatically. Config file location:
- **Steam Workshop install**: `%LOCALAPPDATA%\SpireAdvisor\SpireAdvisor.config.json` (macOS: `~/Library/Application Support/SpireAdvisor/SpireAdvisor.config.json`) — survives Steam Workshop updates!
- **Local `mods/SpireAdvisor/` install**: `<GameDir>\mods\SpireAdvisor\SpireAdvisor.config.json`

| Field | Default | Description |
|---|---|---|
| `server_host` / `server_port` | `127.0.0.1` / `47800` | Inference server address |
| `auto_manage_server` | `true` | Auto-start bundled Python server on game launch and auto-stop on game exit (passive if an external server is already listening) |
| `models_dir` | `""` (auto) | Custom directory for `.pt` checkpoints (empty = `%LOCALAPPDATA%\SpireAdvisor\models`) |
| `server_device` / `server_python` | `"auto"` / `""` | Device (`auto`/`cuda`/`mps`/`cpu`) & optional explicit `python.exe` override for managed server |
| `language` | `"auto"` | `"auto"` (follow game language), `"zh"`, or `"en"` |
| `scan_interval_ms` | `100` | Decision-point scan interval in ms |
| `top_n` | `8` | Max ranked actions shown in HUD |
| `highlight_key` / `detail_key` / `toggle_key` / `assist_key` / `autoplay_key` / `settings_key` | `F6` / `F7` / `F8` / `F9` / `F10` / `F11` | Hotkeys (Godot `Key` names) |
| `highlight_enabled` / `highlight_top_k` | `true` / `3` | On-screen UI highlight toggle & count |
| `assist_click_enabled` | `false` | Opt-in gate for `F9` single-step assist click |
| `autoplay_enabled` | `false` | Start with auto-play enabled (`F10` toggles live) |
| `autoplay_auto_restart` | `false` | Automatically start next solo run after Game Over (resumes saved runs safely) |
| `autoplay_character` / `autoplay_ascension` | `"SILENT"` / `10` | Character & ascension used if `autoplay_auto_restart` is enabled |
| `autoplay_delay_combat_card_ms` | `650` | Delay before playing a combat card or potion (ms) |
| `autoplay_delay_combat_end_turn_ms` | `800` | Delay before ending turn (ms) |
| `autoplay_delay_map_ms` | `1500` | Delay before clicking a map node (ms) |
| `autoplay_delay_macro_ms` | `1500` | Delay for shop / event / rest / reward choices (ms) |
| `autoplay_delay_card_select_ms` | `900` | Delay per pick in card selection screens (ms) |
| `autoplay_delay_shop_open_ms` | `800` | Wait after opening the merchant inventory before buying (ms) |
| `autoplay_delay_auto_proceed_ms` | `500` | Delay for single-action / auto-gold steps (ms) |
| `autoplay_delay_game_over_ms` | `4000` | Pause on Game Over summary before auto-restart (ms) |
| `autoplay_delay_menu_start_ms` | `2500` | Wait on main menu before auto-starting next run (ms) |
| `autoplay_hover_clear_ms` | `1000` | Idle delay before auto-clearing lingering hover tooltips during Auto-Play (`0` = off) |
| `autoplay_double_click_guard_ms` | `3500` | Anti-double-click cooldown for identical decision signature (ms) |
| `background_keep_alive` | `true` | Keep full FPS & audio while unfocused **only while Auto-Play is active** |
| `log_decisions` / `dump_frames` | `false` / `false` | Optional JSONL review logs / raw OBS frame dumps in `%LOCALAPPDATA%\SpireAdvisor\` |
| `hud_scale` / `hud_x` / `hud_y` / `start_visible` / `start_detailed` | `1.0` / `-1` / `132` / `true` / `false` | HUD scale, position, and initial state |

---

## Architecture / 架构

```text
Game Main Thread (Godot / C#)                        Background Thread            Local Python Server
─────────────────────────────                        ─────────────────            ───────────────────
process_frame ─► Scanner (Combat/Rewards/Map/Shop/
                 Rest/Event/Treasure/CardSelect)
              ─► ObsEncoder (public state only) ─► OBS Frame ─► TCP (47800) ──► Tokenizer + PublicHistory
                                                                                 + CycleBan + SpireNet
              ◄─ HUD + Settings + Top-K + AutoPlay ◄─────────── JSON reply ◄──── + UXGuard v5
```

- The game's main thread **never waits** for TCP I/O.
- If the inference server starts late or restarts mid-run, `AdvisorClient` auto-reconnects and immediately re-queries the active decision via `ConnectGeneration`.

---

## Running Automated Tests / 运行自动化测试

```powershell
python -B server\tests\test_server.py
```

Tests bind an ephemeral localhost port (`0`), run self-contained synthetic `SpireNet` TCP protocol checks (`hello`, `infer`, caching, `CycleBan`, error recovery, `reset`), and validate all UXGuard v5 rules against the real v0.114.0 `vocab/vocab.json`.

---

## FAQ / 常见问题

- **HUD shows "not connected" / 未连接推理服务**: Ensure `start_server.ps1` (or `start_server.sh`) is running and listening on the same host/port configured in `SpireAdvisor.config.json`.
- **HUD does not appear in-game**: Verify SpireAdvisor is enabled in **Settings → Mods**; on first-ever mod enablement STS2 prompts you to approve mods and restart once. Check `%LOCALAPPDATA%\SpireAdvisor\advisor.log`.
- **Game updated past v0.114.0**: The vocabulary and observation encoder are pinned to STS2 `v0.114.0`. Update the mod & vocab when a new game patch releases.

## License

[MIT](LICENSE)
