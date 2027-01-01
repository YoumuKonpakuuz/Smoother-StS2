# Smoother StS2 v1.1.0

## 简体中文

**升级后保留现有设置，无需重新配置。** 游戏启动后，Smoother 会根据实际启用的模组和近期战斗记录准备常用资源。首次遇到新内容时仍可能出现卡顿。

- 自适应多核预热会参考当前已注册的战斗补丁。单人模式下，「提前加载战斗资源」可以学习近期用到的部分贴图和字体字形，并减少重复加载。
- 改进外部卡图预热与古明地恋、观者等模组混用时的兼容性。遇到额外的选图逻辑时，只预热当前牌组中来源明确的少量图片。外部卡图预热仍默认关闭。
- 适配万象辉星 0.6.0 按玩家管理特效控制器的方式，保留对 0.5.4 的支持。其他模组接管开局加载时，后续房间仍可在条件允许时使用后台垃圾回收。
- 模组作者可以使用 [可选资源提示](docs/ResourceHints.md) 和 [离线工具](docs/author-kit/README.md)。不接入也能使用自动优化。玩家无需安装作者工具。

Windows x64，需要 BaseLib 3.4.8 或更新版本。测试环境为 Steam 测试分支 `public-beta` v0.115.0 和 BaseLib 3.4.10。未验证游戏正式分支及联机表现。实际效果取决于硬件、角色和模组组合。

工坊用户等 Steam 更新完成后重启游戏。手动安装请下载 `Smoother-StS2_v1.1.0_Release.zip`，将其中的整个 `Sts2PerfCompatFix` 文件夹放进游戏的 `mods` 目录。同一时间只启用一个副本。

## English

**Upgrading preserves your settings.** Smoother uses your active mods and recent battles to prepare commonly used resources. New content may still cause a hitch the first time it appears.

- Adaptive multicore warmup now considers registered combat patches. In solo play, **Preload combat assets** can learn which textures and font glyphs you have used and reduce repeat loading.
- Improved compatibility with portrait mods, including Koishi and the Watcher. When another mod controls artwork selection, warmup can be limited to a few verified images from the current deck. External portrait warmup remains off by default.
- Updated support for the per-player effect controllers in RegentFX 0.6.0 while retaining support for 0.5.4. When another mod handles run startup, later rooms can still request background garbage collection where appropriate.
- Mod authors can optionally use [resource hints](docs/ResourceHints.md) and the [offline toolkit](docs/author-kit/README.md). Automatic optimizations also work without integration. Players do not need the toolkit.

Requires Windows x64 and BaseLib 3.4.8 or later. Tested with BaseLib 3.4.10 on Steam `public-beta` v0.115.0. The stable game branch and multiplayer were not tested in this release. Results vary with hardware, characters and mods.

Workshop users can restart the game after Steam finishes updating. For manual installation, download `Smoother-StS2_v1.1.0_Release.zip` and put the entire `Sts2PerfCompatFix` folder under the game's `mods` directory. Enable only one copy at a time.
