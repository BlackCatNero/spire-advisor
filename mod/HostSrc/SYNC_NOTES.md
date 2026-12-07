# Shared HostSrc / Calc6r4-Cand Host Sync Notes

本文件记录 `C:\Users\yl\cc\spire-advisor\mod\HostSrc\` 与发布版参考宿主 `C:\Users\yl\cc\sts2\alt\unified-1202-calc6r4-cand\host\` 之间的共享层同步状态。
两棵树的 **35 个共享 `.cs` 文件**保持 **100% 逐字节一致**（见 `SOURCES.sha256`）；同时 `DrawPileKnowledgePatches.cs` 的 `Hook.AfterShuffle` 修复已原样同步。

> **注意**：`unified-1202-calc6r4-cand\host` 是发布版（Calc6r4 / `rc11b-calc6r4`）的参考宿主，不是训练线参考；训练线（`L:\sts2-rust114`）的 3 处上游缺陷另见独立交接说明，未在此处改动。

---

## 2026-12-07 — `spire-advisor` v1.7.5 / `Modelib.SpireNet` v1.6.3

- **对应提交**：`spire-advisor` `5a2826486930a042f842aa438bdcc37ffbb3f359` (`5a28264`)
- **对拍基线**：发布版权重对应的训练 Rust 引擎 `rc11b-calc6r4`（`/workspace/sts2/rust114-rc11b-calc6r4/libfast_native_runtime.so`，`reset_flags = 134216475`）

### 同步修复清单

1. **[M-01] `SpireHost.Obs/Vocab/Templates.cs` — 修复 `ShrinkPower` 跨局进程级缓存污染**
   - 原先 `_byModel` 按 `ModelId` 缓存首次编码实例的 `PowerPrinted` 结果，导致同一进程先遇到甲虫汁施加的计数型缩小（`Amount >= 0`, `StackType = Counter`）后，后续对局中缩小甲虫施加的永久缩小（`Amount = -1`, `StackType = Single`）永久漏发 `VARS` 中的 `Amount = -1` 行。
   - 修复为按 `ModelId` 缓存 `(WithAmount, WithoutAmount)` 双数组，在 `PrintedVars(PowerModel)` 调用时按当前实例的 `pw.StackType` 实时选择；并补充 `ClearCache()`。
2. **[M-02] `SpireHost.Driver/LocText.cs` + `SpireHost.Obs/Encoding/ObsEncoder.{Cards,Combat}.cs` — 英文词表基线与重键防崩溃**
   - `LocText` 新增 `LoadEnglishBaseline(string jsonPath)` 与 `ClearCache()`，优先从 `fair-localization-eng.json` 查询原版键的英文模板（消除俄语原版 `CRYSTAL_SPHERE` / `SELF_HELP_BOOK` 复数占位符漂移及汉化 Mod 改动占位符漂移），仅对缺失的 Mod 键回退实时 `LocManager`。
   - `ObsEncoder.Cards.cs` 与 `ObsEncoder.Combat.cs` 在写 `VARS` 行前补 `if (!_w.HasVar(...))` 保护，避免多个未知占位符同映射为 `<UNK>` (1) 时抛出 `InvalidOperationException("duplicate VARS row")`。
3. **[M-04] `SpireHost.Driver/DrawPileKnowledgePatches.cs`（对应客户端 `DrawKnowledgeTracker.cs` / `SpireNetInstrumentation.cs`）— `Hook.AfterShuffle` 补 `ClearOp`**
   - 为 `Hook.AfterShuffle(ICombatState, PlayerChoiceContext, Player)` 补充 `ClearOpPrefix/ClearOpPostfix`，防止 `StratagemPower` 在 `DrawInternal` 内部洗牌选牌进手牌时误继承 `DrawLoop` 被当成 `OnPopTop` 破坏抽牌堆已知序（已对拍确认与 `rc11b-calc6r4` 一致）。

### 同步验证结果

- **35/35 共享 `.cs` 文件**：原始字节 SHA-256 100% 一致（LF 规范化校验见 `SOURCES.sha256`）。
- **回归对拍（`rc11b-calc6r4` + 更新后 `spire-advisor/server` v1.7.5 + 补丁编译 `SpireHost.exe`）**：
  - P27 (`p27_g18c.txt`, 281 帧)、P29 (`p29_q16.txt`, 239 帧)、P32 (`p32_g4.txt`, 45 帧)、P34 (`n34_g6v.txt`, 93 帧)、P38 (`p38_g7.txt`, 105 帧) 悬浮窗读数 100% 逐位一致。
  - 同一常驻 `SpireHost.exe --serve` 进程先运行甲虫汁局（`00000001405N`）污染缓存后，未修复宿主在 P33 F4（0/12）、P34 F9（0/4）、P38 F2（0/9）全部失配；修复后宿主在 P33（52/52）、P34（93/93）、P38（105/105）及 P27/P29/P32 共 **815/815 帧**与 `rc11b-calc6r4` 逐字节一致，带“缩小”回合的悬浮窗读数全部由不一致变为逐位一致。
