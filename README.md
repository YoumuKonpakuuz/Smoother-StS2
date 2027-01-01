# Smoother StS2

《杀戮尖塔 2》Windows x64 性能与模组兼容补丁。模组 ID 为 `Sts2PerfCompatFix`。
An unofficial performance and compatibility mod for Slay the Spire 2 on Windows x64.

[创意工坊 / Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3840328728) · [更新说明 / Release notes](RELEASE_NOTES.md) · [第三方声明 / Notices](THIRD_PARTY_NOTICES.md)

## 安装

适用于 Windows x64，当前测试环境为 Steam 测试分支 `public-beta` v0.115.0。需要 BaseLib 3.4.8 或更新版本。清单最低版本 0.113.1 仅用于加载检查。

- 创意工坊用户启用 BaseLib 和本模组后重启游戏即可。
- 手动安装请下载 [Release 压缩包](https://github.com/YoumuKonpakuuz/Smoother-StS2/releases/latest)，将整个 `Sts2PerfCompatFix` 文件夹放进游戏 `mods`，五个文件放在一起。同一时间只启用一个副本。

### 自动多核预热

游戏启动完成后自动使用 1～3 条低优先级后台线程，结合常用方法和本机近期战斗记录提前编译代码。无需额外开关，也无需在主菜单等待。快速进战时可能只完成一部分，战斗期间暂停分配新任务，离开战斗后可继续。

1.1.0 会参考当前实际注册的战斗补丁。单人模式的「提前加载战斗资源」也会学习部分贴图和字体字形。首次遇到新内容仍可能卡顿。游戏或模组更新后，无法匹配的记录会跳过。

学习记录保存在本机，优先使用当前账号的游戏模组数据目录。方法记录文件为 `smoother-jit-v1.cache`，资源记录文件为 `resource-usage-v1.json`。不需要手动复制缓存或重置设置。

大多数模组无需接入。需要补充资源信息的作者可查看[接入说明](docs/ResourceHints.md)与[离线工具](docs/author-kit/README.md)。

### 设置

新安装默认开启常规优化。升级保留已有选择。BaseLib 设置页顶部的「一键推荐」会开启两组高级设置中的全部常规优化，保留独占全屏、外部卡图预热和诊断开关的原有状态。调整后请重启游戏。

独占全屏和外部卡图预热默认关闭。切换窗口短暂黑屏或录屏异常时，请关闭独占全屏。可在 `godot.log` 搜索 `CodeWarmup` 查看预热摘要。诊断功能建议仅在排查问题时开启，分享日志前请移除个人信息和本机路径。

## Installation

Windows x64. Tested on the Steam `public-beta` branch, v0.115.0. Requires BaseLib 3.4.8 or later. The manifest minimum of 0.113.1 is a loader check.

- On Steam Workshop, enable BaseLib and this mod, then restart the game.
- For a manual install, download the [Release archive](https://github.com/YoumuKonpakuuz/Smoother-StS2/releases/latest) and put the entire `Sts2PerfCompatFix` folder under `mods`. Keep all five files together. Enable only one copy at a time.

### Automatic multicore warmup

After startup, one to three low-priority background threads prepare common methods and methods used in your recent battles. You can start playing immediately. Entering combat early may leave some work unfinished. Scheduling pauses during combat and can resume between fights.

Version 1.1.0 also considers registered combat patches. In solo play, **Preload combat assets** can learn recurring textures and font glyphs. New content may still hitch on first use. Records that no longer match after updates are skipped.

Learning data stays on your computer. Smoother prefers the current account’s mod data directory for `smoother-jit-v1.cache` and `resource-usage-v1.json`. No manual migration or reset is needed.

Most mods need no integration. Authors can optionally provide [resource hints](docs/ResourceHints.md) or use the [offline toolkit](docs/author-kit/README.md).

### Settings

New installs enable the regular optimizations. Upgrades preserve your choices. The recommended preset at the top of the BaseLib settings page enables all regular optimizations in both advanced groups. It leaves exclusive fullscreen, external portrait warmup and diagnostics unchanged. Restart after applying it.

Exclusive fullscreen and external portrait warmup are off by default. Disable exclusive fullscreen if switching apps causes black screens or capture problems. Search `godot.log` for `CodeWarmup` to check the warmup summary. Use diagnostics only while troubleshooting. Remove personal information and local paths before sharing logs.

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

1.1.0 · Windows x64 · SHA-256

| File | Bytes | SHA-256 |
|---|---:|---|
| Sts2PerfCompatFix.dll | 904192 | 3D63B41D4BF1A91F400B930127164EB78C5056EA081E14E76F6B29DB44C829A1 |
| Sts2CrashCapture.exe | 1013760 | F1E218AA3E7EEC82DCE59F9041927F798B49691DC28D8D972E007CD2CE30B80D |
| Sts2PerfCompatFix.json | 514 | FEC715BBA292AC359FBE207BA6139540D320FA5622011DA2235E9C22BD13539F |
| Sts2SpinePtrcallPoc.dll | 45568 | 8FA418786401AF4846FF5733BBF2DB3F23E078320DDEA8563B93CFBBA261122B |
| Sts2SpinePtrcallPoc.gdextension | 197 | 303C7D3909E1885D5AD620FD872BD3EA4AAFB74CB14D5D0F2E51D36A3C44635F |

原生组件源码在 [capture](capture) 和 [spine_poc](spine_poc) 目录。两个组件分别用于可选的崩溃诊断和 Spine 动画优化。核对下载时可在解压目录运行以下命令比对 `SHA256SUMS.txt`。

The native sources are in [capture](capture) and [spine_poc](spine_poc). The optional crash helper and the Spine extension have different roles. Run this inside an extracted release and compare with `SHA256SUMS.txt`.

```powershell
Get-ChildItem -LiteralPath .\Sts2PerfCompatFix -File | Get-FileHash -Algorithm SHA256
```

[License](LICENSE) · [Contributing](CONTRIBUTING.md)
