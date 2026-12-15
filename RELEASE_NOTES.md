# Smoother StS2 1.0.0

## 中文

从公开版 beta.8 升级时保留已有设置。请使用 Windows x64 和 BaseLib 3.4.8 或更新版本。本次实测环境为 Steam 测试分支 `public-beta` v0.115.0、BaseLib 3.4.10。1.0.0 是本模组的正式版号，游戏正式分支和联机表现未在本轮验证。

- **自适应多核预热**结合常用代码与近期战斗用过的方法。游戏启动完成后自动开始，加载繁忙时限制并发，进战暂停分配新任务，战斗外可继续。无需在菜单等待。首次游玩仍可能遇到编译和资源加载卡顿。
- **战斗资源复用**在单人战斗中有限复用纹理，减少重复加载。战斗事件监听器收集也减少了临时分配。
- **模组兼容**改进了外部卡图预热与 RitsuLib 共存时的判定，调整了 SpirePoker 的卡图与特效预热队列，并补充了 GensokyoSpire 融合牌支持。
- **设置**将「一键推荐」放到 BaseLib 设置页顶部，开启全部常规优化，保留两项可选功能和诊断设置。修改后请重启。独占全屏默认关闭，切换窗口或录屏异常时请保持关闭。
- **排查**可在 `godot.log` 中搜索 `CodeWarmup` 查看编译摘要。学习记录只保存在本机，更新后不匹配的方法会被跳过。

手动安装请下载 `Smoother-StS2_v1.0.0_Release.zip`，将 `Sts2PerfCompatFix` 整个目录放入游戏 `mods`。避免与工坊副本同时启用。

## English

Upgrades from beta.8 keep existing settings. Requires Windows x64 and BaseLib 3.4.8 or newer. Tested with BaseLib 3.4.10 on Steam `public-beta` v0.115.0. Version 1.0.0 refers to the mod. The game's stable branch and multiplayer were outside this test pass.

- **Adaptive multicore warmup** combines common methods with methods used in recent battles. It starts automatically after game startup, limits concurrency during loading and pauses new work in combat. It can resume between fights. No menu wait is required. First encounters may still incur compilation or loading costs.
- **Combat resources** use a bounded texture cache in single-player battles. Gathering combat event listeners also requires fewer temporary allocations.
- **Compatibility** improves external portrait warmup alongside RitsuLib, separates SpirePoker portrait and effect scheduling, and adds support for GensokyoSpire fused cards.
- **Settings** put the recommended preset at the top of the BaseLib page. It enables regular optimizations and preserves both optional features and diagnostics. Restart after applying it. Exclusive fullscreen defaults to off. Keep it off if it interferes with app switching or recording.
- **Troubleshooting** now includes a `CodeWarmup` summary in `godot.log`. Method history stays local. Entries that no longer match after updates are skipped.

For manual installation, download `Smoother-StS2_v1.0.0_Release.zip` and copy the entire `Sts2PerfCompatFix` directory into `mods`. Enable only one copy at a time.
