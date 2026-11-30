# Modelib.SpireNet — SpireNet Adapter & 6-Role Model Mod for Modelib

**`Modelib.SpireNet`** 是一个独立的轻量 Modelib Mod（**不含 `.pt` 权重**）：
- **自带独立编码器插件**（`"modelib_adapter": {"assembly": "adapter/SpireNetAdapter.dll"}`）：直接复用本仓库 `mod/HostSrc/` 最新 **v0.114.0 Calc4** 公平观测编码器（`DrawPileKnowledge` 按 `RunState` 共享，钩子装不全 fail-closed 回滚并屏蔽已知牌位）。
- **自带全 6 角色自动热切模型包**（`"modelib_model"`：`play` + `advise`）：无需 `.modelpack`，直接读取从 [SpireNet GitHub Releases](https://github.com/YuuLuo/spirenet/releases) 下载的裸 `.pt` 权重！

> **发布前置依赖说明**：跨 Mod `"modelib_adapter"` 插件发现功能位于上游 Modelib PR（`feat/mod-adapter-plugins`），**尚未包含在已发布的 Modelib `0.9.1` 中**。在未合并插件发现的 Modelib 上运行时，Runner 收到未知适配器错误会直接报错退出而不空转重试。待上游合并并升级版本号后，请先将 `Modelib.SpireNet.json` 中的 `dependencies[Modelib].min_version` 同步升至对应发布版本再对外发布本 Mod。

## 安装与使用（玩家）

1. 在游戏 `mods/` 中启用支持 `modelib_adapter` 插件发现的 **`Modelib`**、**`Modelib.Autoplay`** 和 **`Modelib.SpireNet`**。
2. 从 [SpireNet Releases](https://github.com/YuuLuo/spirenet/releases) 下载任意角色的裸 `.pt` 权重，放到以下任一目录（多目录自动合并扫描，支持 6 角色同放并自动热切换；代打模式下若缺少当前角色权重会自动暂停释放控制，绝不拿错角色模型硬打）：
   - `%APPDATA%\Modelib\spirenet_models\`（Windows，推荐；创意工坊更新不会清空）
   - `mods\Modelib.SpireNet\models\`
   - `%LOCALAPPDATA%\SpireAdvisor\models\`（**若已安装 SpireAdvisor，直接共享权重与 Python/PyTorch 环境，零重复下载！**）
3. 进游戏按 **F9** 选择 **`SpireNet (6-Role Auto)`**，按 **F8** 接管/收回控制。

## 本地编译、打包与真机验证（开发者）

```powershell
# 1. 编译并打包（需先编译带 modelib_adapter 支持的 Modelib.dll；默认自动查找 ../modelib/...，也可用 -ModelibDll 指定）
powershell -ExecutionPolicy Bypass -File scripts\build_modelib_mod.ps1 -PackageZip

# 2. 运行 Python 单元测试（不依赖游戏目录）
pytest -v modelib-mod/tests/test_modelib_mod.py

# 3. 运行 C# 真机引擎回归与逐字节帧对齐验证（需本地已编译 SpireHost + 游戏目录）
# 详见 modelib-mod/tests/ParityVerifier/ParityVerifier.csproj
```

产物输出至 `dist\Modelib.SpireNet\` 及 `dist\Modelib.SpireNet-v1.6.2-STS2-v0.114.0.zip`（不包含 `tests/` 目录与任何游戏 DLL / `.pt` 权重）。
