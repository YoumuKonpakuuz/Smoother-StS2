# Smoother StS2 · 1.0.0-beta.8

## 中文更新说明

**安装与升级**

适用于 Windows x64，需要 BaseLib 3.4.8 或更新版本。使用工坊时请在模组管理器中启用本模组和 BaseLib，避免同时启用本地与工坊两个副本。更新后重启游戏。

- **多核预热自动运行。** 回到主菜单并空闲时，模组会提前准备部分战斗和动画代码，减少首次出牌或首次出现特效时的即时编译。每次启动至多执行一轮，根据可用逻辑处理器自动使用 1 至 3 条低优先级后台线程。无需另外开启选项或诊断日志。战斗结算、随机数和存档逻辑仍按原顺序执行。
- **设置更简单。** 新装默认启用减少动画网格回读、提前加载战斗资源和合并重复的内存回收。首页只展开「日常推荐」。升级保留之前的选择。想启用上述三项时可点「一键启用」并重启，它不会重置其他偏好。多核预热独立于这个按钮。
- **战斗和模组兼容。** 减少同一帧的重复文字测量，改进动画网格处理，复用部分战斗监听器和卡牌界面工作。单人开局可识别更多扩展角色注册的资源。修复部分猎手皮肤使用旧动画接口时的选角输入报错，调整愚者及星之符文相关的特效处理。
- **配置迁移。** 清理已退役的立绘选项时单独保留 `.pre-beta7.bak`，原有 `.pre-beta5.bak` 会保留。重试时复用相同备份，有变化则另存编号备份。主配置替换失败时尝试恢复原先的偏好文件。

**兼容范围**

本次实测使用 Steam 测试分支 v0.115.0。清单最低游戏版本为 0.113.1。多核预热表只适用于匹配的游戏构建。游戏本体更新后可能自动跳过该项，其他功能仍按各自条件判断。部分模组缺失或更新时，会跳过对应方法和依赖。具体改善取决于处理器、游戏构建、启用的模组及场景。本轮未实测正式分支或联机。

## English release notes

**Installation and upgrades**

For Windows x64. Requires BaseLib 3.4.8 or later. Enable BaseLib and Smoother StS2 in your mod manager. Keep only one copy of Smoother enabled. Restart the game after updating.

- **Automatic code warmup.** While the main menu is idle, Smoother prepares selected combat and animation methods to reduce compilation stalls on first use. It runs at most once per launch, using one to three low-priority background threads based on the available logical processors. No toggle or diagnostic logging is needed. Combat resolution, random number generation and saves keep their original order.
- **Simpler settings.** Fresh installs enable Spine mesh readback reduction, shared visual preloading and fewer redundant garbage collections by default. Only the recommended section opens initially. Upgrades keep saved choices. The quick action enables those three options without resetting other preferences. Restart after applying it. Automatic code warmup works independently.
- **Combat and mod compatibility.** Reuses same-frame text measurements and reduces repeated work in animation, combat listeners and the card UI. Single-player preloading can recognize more assets registered by custom characters. Fixes a character-select input error in some Silent skins using an older animation API and adjusts effects handling for ClaudeFool and SpirePoker.
- **Configuration migration.** When removing retired portrait settings, the migration keeps a separate `.pre-beta7.bak` and preserves `.pre-beta5.bak`. An identical backup is reused. Different contents get a numbered copy. If replacing the main file fails, the migration attempts to restore the previous preference file.

**Compatibility**

Tested on Steam public-beta v0.115.0. The manifest minimum is 0.113.1. Code warmup requires a matching game build. A game update can disable this optimization until the profile is refreshed. Other features check their own compatibility. Changed or missing mods cause dependent preparation work to be skipped. Results vary with hardware, build, enabled mods and scene. The stable branch and multiplayer were outside this test pass.
