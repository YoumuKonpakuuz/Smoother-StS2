# Smoother StS2

《杀戮尖塔 2》Windows x64 性能与模组兼容补丁。模组 ID 为 `Sts2PerfCompatFix`。
An unofficial performance and compatibility mod for Slay the Spire 2 on Windows x64.

[创意工坊 / Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3840328728) · [更新说明 / Release notes](RELEASE_NOTES.md) · [第三方声明 / Notices](THIRD_PARTY_NOTICES.md)

## 安装

需要 BaseLib 3.4.8 或更新版本。使用工坊时，启用 BaseLib 和本模组并重启即可。手动安装时，把发行压缩包中的整个 `Sts2PerfCompatFix` 文件夹放入游戏 `mods`。保持五个文件在同一目录。已有工坊版时请避免两个副本同时启用。

### 多核优化怎么开

在主菜单空闲时自动进行。补丁会根据可用逻辑处理器数量使用 1 至 3 条低优先级后台线程，提前编译一部分战斗代码。每次启动至多执行一轮，离开主菜单后停止领取新工作。没有单独开关，也无需打开诊断。若启动过快，预热可能未开始或只做完一部分。后台任务不负责出牌、结算、随机数、场景树更新或存档写入。

清单最低游戏版本是 0.113.1。随本版提供的预热表是为测试分支 v0.115.0 的特定构建生成的。若游戏构建变化，预热会跳过。模组未安装、被停用或程序集更新时，会跳过相应的方法和依赖。预热表内存放模块标识与数字索引。游戏和其他模组的 DLL 与资源均需玩家自行安装。

### 设置

在 BaseLib 打开「综合模组优化」。首页提供「减少动画卡顿（Spine）」与「提前加载战斗资源」。新装同时启用预载期间合并重复的内存回收。旧配置中显式保存的选择会保留。出现「一键启用」时，可用它启用这三项，不改变其他偏好。修改后重启。多核预热独立于这三项。如果 Spine 显示「本次未生效」，请检查五件套是否完整以及游戏版本是否匹配。

高级性能、模组兼容和日志排查项目默认折叠。额外立绘缓存、卡顿日志和崩溃捕获默认关闭。开启基础诊断后，可在 `hitch_diag_*.log` 中查找 `CodeWarmup` 记录。日志主要供排查使用，分享之前请去除账号、用户名及完整本机路径。

## Installation

Requires BaseLib 3.4.8 or newer. Enable BaseLib and Smoother StS2, then restart. For a manual installation, place the complete five-file `Sts2PerfCompatFix` folder from the release ZIP under `mods`. Keep one copy enabled, even if both a Workshop and a manual installation are present.

### Automatic warmup

Once per launch, the mod can prepare selected managed methods on one to three low-priority threads while the main menu is idle. No separate toggle or telemetry is needed. Leaving the menu stops new assignments. Starting a run immediately can limit how much work completes. Combat, RNG, scene-tree operations and saving keep their normal execution order.

The manifest minimum is 0.113.1. The included warmup plan targets a specific v0.115.0 public-beta build. A game build mismatch skips warmup. Inactive, missing or updated mod assemblies cause dependent work to be skipped. The plan contains numeric metadata references. Install the game and your chosen mods separately.

### Settings

The first section contains Spine readback reduction and preloading. Both are enabled for new installations, along with a reduction in redundant garbage collection during preloading. Upgrades preserve existing choices. When available, the quick action enables those three settings only. Restart after changing them. Automatic warmup is independent of the preset.

Advanced performance, compatibility and diagnostics sections start collapsed. Additional portrait caching, hitch logging and external crash capture are off by default. Enable basic diagnostics temporarily to inspect `CodeWarmup` in `hitch_diag_*.log`. Remove identifying information and local paths before sharing logs.

## 构建 / Build

使用 Windows x64、.NET 9 SDK、PowerShell 7 和 MinGW-w64 g++。将下列环境变量指向实际游戏、BaseLib 和工坊目录。编译产物的哈希与工具链、游戏文件和依赖版本有关。

Use Windows x64, .NET 9 SDK, PowerShell 7 and a MinGW-w64 g++ toolchain. Set the three directory variables to your own installation. Use the complete package command for the five-file build. Toolchain and input versions can affect the binary hashes.

```powershell
$env:STS2_MANAGED_DIR = '...\Slay the Spire 2\data_sts2_windows_x86_64'
$env:STS2_BASELIB_DIR = '...\3737335127\BaseLib'
$env:STS2_WORKSHOP_DIR = '...\workshop\content\2868840'
$env:STS2_REQUIRE_WORKSHOP_TESTS = '1'
$env:STS2_DISABLE_DEFAULT_WORKSHOP_FALLBACK = '1'
$cc = (Get-Command g++ -CommandType Application | Select-Object -First 1).Source
.\build.ps1 -ReleasePackage -BuildSpinePoc -CrashCaptureCompiler $cc
```

严格工坊测试需要已安装的第三方模组。缺少这些模组时可以在离线测试中跳过相关用例，需单独核验实际兼容性。
Strict Workshop checks require the relevant mods to be installed locally. Passing offline tests with skipped integrations does not establish compatibility with those mods.

## 发行文件 / Release files

1.0.0-beta.8 · Windows x64 · SHA-256

| File | Bytes | SHA-256 |
|---|---:|---|
| Sts2PerfCompatFix.dll | 792576 | 669264173C071138B22059024802B9C6CF89910DF9219794CFDABFE3C0C3E4F0 |
| Sts2CrashCapture.exe | 1013760 | F1E218AA3E7EEC82DCE59F9041927F798B49691DC28D8D972E007CD2CE30B80D |
| Sts2PerfCompatFix.json | 521 | 2E927322E3252E7ADCC94168EA8B0894D7FE92A12E0C3F69C81E5F73C9C342BA |
| Sts2SpinePtrcallPoc.dll | 45568 | 8FA418786401AF4846FF5733BBF2DB3F23E078320DDEA8563B93CFBBA261122B |
| Sts2SpinePtrcallPoc.gdextension | 197 | 303C7D3909E1885D5AD620FD872BD3EA4AAFB74CB14D5D0F2E51D36A3C44635F |

原生组件源码在 [capture](capture) 和 [spine_poc](spine_poc) 目录。两个组件分别用于可选的崩溃诊断和 Spine 动画优化。核对下载时可在解压目录运行以下命令比对 `SHA256SUMS.txt`。

The native sources are in [capture](capture) and [spine_poc](spine_poc). The optional crash helper and the Spine extension have different roles. Run this inside an extracted release and compare with `SHA256SUMS.txt`.

```powershell
Get-ChildItem -LiteralPath .\Sts2PerfCompatFix -File | Get-FileHash -Algorithm SHA256
```

[License](LICENSE) · [Contributing](CONTRIBUTING.md)
