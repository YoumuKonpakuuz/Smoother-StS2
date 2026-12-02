# Smoother StS2 (`Sts2PerfCompatFix`)

*Slay the Spire 2* performance optimizations, allocation reductions, crash diagnostics, and multi-mod compatibility fixes — powered by safe IL-verified Harmony adapters and optional in-memory native acceleration.

《杀戮尖塔 2》性能优化、分配降噪、崩溃辅助诊断与多模组兼容修复工具集 —— 基于严格 IL 结构校验的 Harmony 适配层与可选内存期原生加速模块。

- **Steam Workshop / 创意工坊**：[Workshop Item #3840328728](https://steamcommunity.com/sharedfiles/filedetails/?id=3840328728)
- **Current Release / 当前版本**：`1.0.0-beta.7`（已验证游戏版本 `v0.114.0` / Verified on `v0.114.0`；`min_game_version: 0.113.1`）
- **Required Dependency / 前置依赖**：`BaseLib >= 3.4.8`（`affects_gameplay: false`）

---

## 核心特性 / Features

各适配器按需校验目标签名、IL 形态或外部补丁冲突；缺少对应模组或检测到不兼容修改时会自动跳过并保留原版逻辑。设置页已精简为 **13 项开关**（通用 `5` + 特定模组与战斗 `4` + 实验区 `4`；修改后重启游戏生效）。

Each adapter verifies target signatures, IL morphology, or external Harmony patch conflicts as needed; if an adapted mod is missing or an incompatible upstream change is detected, it safely skips and preserves vanilla behavior. The BaseLib settings page is consolidated into **13 toggles** (`5` General + `4` Mod/Combat-Specific + `4` Experimental; restart required after changing).

1. **通用核心与战斗分配优化（默认开启） / General Core & Combat Allocation Optimizations (Default ON)**
   - **中文**：
     - **Harmony 模块解析缓存**：减少高频反射与模块/方法解析开销。
     - **Godot `StringName` ASCII 快路径** & **`RichTextLabel` 正弦标签零分配快路径**：降低纯文本与常见动画标签帧分配。
     - **战斗与输入分配优化**（合并开关）：整合 `CombatState.Hooks` 容器容量复用、`CombatState.Players` 快照、`CardModel.Pile` 快路径、手柄输入缓存，以及 `BaseLib` / `FusedCard` 战斗订阅只读快路径。
     - **Spine 多动画自动选轨兼容**：防止特定自定义 Spine 状态下的空轨道警告/异常。
   - **English**:
     - **Harmony Module Resolution Cache**: Reduces repeated module/token resolution overhead on hot paths.
     - **Godot `StringName` ASCII Fast Path** & **`RichTextLabel` Zero-Allocation Sine Tag Fast Path**: Eliminates avoidable per-frame allocations for common ASCII labels and BBCode tags.
     - **Combat & Input Allocation Optimization** (consolidated toggle): Combines `CombatState.Hooks` listener capacity pre-sizing, `CombatState.Players` snapshot reuse, `CardModel.Pile` fast path, controller inputs cache, and read-only `BaseLib` / `FusedCard` combat subscriber fast paths.
     - **Spine Auto-Player Compatibility Adapter**: Prevents missing-track warnings/errors on custom Spine animations.

2. **特定模组兼容与流畅度优化（默认开启） / Mod-Specific Compatibility & Smoothness (Default ON)**
   - **中文**：
     - **星之符文（SpirePoker）优化**（合并开关）：整合运行时节流、43 项 VFX 预热、字面量缓存、经精确规范化 IL SHA-256 指纹校验的异步日志写入，以及 `SilhouetteMask` 槽位快路径。
     - **RegentCardsAnimeRework / RegentFX**：节点查找缓存、空白字体/高亮/立绘/文本作用域防重入清理、`RegentFX` 按需创建门控。
     - **QuickRestart**：快速重开状态缓存（已按版本演进下线过时的立绘守卫与开关，由新版上游立绘模组原生接管）。
   - **English**:
     - **SpirePoker (Star Runes) Optimization** (consolidated toggle): Bundles runtime throttling, 43-asset VFX warmup, literal caching, exact canonical IL SHA-256-fingerprinted async log writing, and `SilhouetteMask` slot fast paths.
     - **RegentCardsAnimeRework / RegentFX**: Node lookup caching, safe scope guards/cleanup for empty fonts, highlights, portraits, masks, and text overlays, plus on-demand gating for `RegentFX`.
     - **QuickRestart**: Quick-restart state caching (obsolete portrait replacement guard adapters/toggles retired as upstream portrait mods now handle null-safety and cleanup natively).

3. **实验性与排障工具（默认关闭，按需勾选） / Experimental & Diagnostics (Default OFF)**
   - **中文**：提供「整局外部立绘预热」（分帧后台预热角色卡池外置立绘）、「进房预载 GC 节流」、「Spine 渲染去回读优化」（原生 GDExtension）、「共享视觉预载」，以及卡顿追踪日志（`hitch_diag_*.log`）和外部崩溃辅助捕获器。
   - **English**: Optional opt-in toggles for **Run External Portrait Warmup** (frame-budgeted warmup of character-pool external card portraits), **Preload GC Throttle**, **Spine Mesh Readback Bypass** (native GDExtension), **Shared Visual Preload**, plus hitch trace diagnostics (`hitch_diag_*.log`) and the external crash capture helper.

4. **安全配置迁移 / Safe Config Migration**
   - **中文**：自动无损迁移旧版配置并创建非覆盖备份 `.pre-beta5.bak`；支持解析含 UTF-8 BOM 的配置文件；若备份或写盘失败则自动降级为只读内存加载，保护磁盘原配置不被改写。
   - **English**: Automatically migrates legacy config files with non-overwriting `.pre-beta5.bak` backups and full UTF-8 BOM parsing support; fails closed into read-only in-memory fallback if backup creation or disk writes fail so original files stay untouched.

---

## 原生模块透明性与自核验 / Native Binary Transparency & Self-Verification

- **中文**：
  - 发行包内的两个原生二进制完全由本仓库自有 C++ 源码编译生成：
    - `Sts2CrashCapture.exe`：源码位于 [`capture/`](./capture)（独立进程监视游戏异常退出与转储状态，不含任何网络请求、账号读取或代码注入逻辑）。
    - `Sts2SpinePtrcallPoc.dll` + `Sts2SpinePtrcallPoc.gdextension`：源码位于 [`spine_poc/`](./spine_poc)（仅引入 `<windows.h>` 与最小 GDExtension C ABI 定义；仅当玩家主动开启实验开关，且在内存中校验游戏主体、官方 Spine 与扩展自身 SHA-256 全部匹配时才挂载，绝不修改磁盘上的任何游戏文件）。
  - 本模组仅在编译期通过 `<Private>false</Private>` 引用游戏托管库与 `BaseLib`，**不捆绑、不分发任何游戏本体或第三方模组文件**。玩家与审校者可对照本仓源码、[THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md) 以及 Release 附件内的 `SHA256SUMS.txt` 自行验证。
- **English**:
  - Both native binaries included in official release packages are compiled exclusively from original C++ sources in this repository:
    - `Sts2CrashCapture.exe` ([`capture/`](./capture)): Out-of-process crash capture watchdog monitoring game process exit/minidump state, with no networking or memory injection.
    - `Sts2SpinePtrcallPoc.dll` + `Sts2SpinePtrcallPoc.gdextension` ([`spine_poc/`](./spine_poc)): Built solely against `<windows.h>` and minimal GDExtension C ABI definitions. Activated strictly in-memory when the Experimental toggle is enabled by the user AND runtime SHA-256 checks match the expected game/Spine/extension baselines; no game files on disk are ever modified.
  - Game assemblies and `BaseLib.dll` are referenced strictly at compile time (`<Private>false</Private>`); **no game files or third-party mod binaries/assets are bundled or redistributed**. Reviewers and players can audit the source code and verify Release packages against [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md) and `SHA256SUMS.txt`.

---

## 本地构建与测试 / Build & Verification

### 1. 环境准备 / Prerequisites
- **Windows x64** + **.NET 9 SDK**（已验证版本 / Verified version: `9.0.321`）
- 本机正版 *Slay the Spire 2*（提供 `data_sts2_windows_x86_64/sts2.dll`、`GodotSharp.dll`、`0Harmony.dll`）与工坊前置 **BaseLib**（`BaseLib.dll`）
- Local legal copy of *Slay the Spire 2* (`sts2.dll`, `GodotSharp.dll`, `0Harmony.dll`) and Steam Workshop **BaseLib** (`BaseLib.dll`)
- （可选，仅构建完整 `-ReleasePackage -BuildSpinePoc` 五件套需要 / Optional, required only for `-ReleasePackage -BuildSpinePoc` native binaries）Windows x64 MinGW-w64 `g++`（`w64devkit`）

### 2. 编译与离线测试 / Compile & Run Offline Tests

通过环境变量（或脚本参数）指定本机游戏托管库与 BaseLib 目录（构建脚本对游戏目录只读）：
Point `STS2_MANAGED_DIR` and `STS2_BASELIB_DIR` to your local read-only game and BaseLib folders:

```powershell
$env:STS2_MANAGED_DIR = "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
$env:STS2_BASELIB_DIR = "C:\Program Files (x86)\Steam\steamapps\workshop\content\2868840\3737335127\BaseLib"

# Standard C# build + offline verification test suite (69 tests)
powershell -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1"
```

可选第三方工坊依赖（`SpirePoker`、`RegentCardsAnimeRework`、`RegentFX`、`GensokyoSpire`、`MomoLib`、`ClaudeFool`、`STS2-RitsuLib`）测试模式 / Optional Third-Party Workshop Test Modes:

- **环境 A — 带全部第三方工坊依赖的严格验收 / Env A — Full Strict Workshop Coverage**:
  ```powershell
  $env:STS2_WORKSHOP_DIR = "C:\Program Files (x86)\Steam\steamapps\workshop\content\2868840"
  $env:STS2_DISABLE_DEFAULT_WORKSHOP_FALLBACK = "1"
  $env:STS2_REQUIRE_WORKSHOP_TESTS = "1"
  powershell -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1"
  ```
- **环境 B — 无可选第三方工坊依赖的独立构建验收 / Env B — Standalone Without Optional Workshop Mods**:
  ```powershell
  $env:STS2_WORKSHOP_DIR = "$env:TEMP\empty_workshop"
  New-Item -ItemType Directory -Force -Path $env:STS2_WORKSHOP_DIR | Out-Null
  $env:STS2_DISABLE_DEFAULT_WORKSHOP_FALLBACK = "1"
  $env:STS2_REQUIRE_WORKSHOP_TESTS = "0"
  dotnet ".\out\tests\VerifyLogic.dll" $env:STS2_MANAGED_DIR $env:STS2_BASELIB_DIR
  ```

### 3. 五件套发行构建 / 5-File Release Package Build

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1" `
  -ReleasePackage -BuildSpinePoc `
  -CrashCaptureCompiler "C:\path\to\w64devkit\bin\x86_64-w64-mingw32-g++.exe"
```

---

## 复现性说明 / Reproducibility Notes (`v1.0.0-beta.7`)

在固定 `.NET SDK 9.0.321`、MinGW-w64 `g++` 与同版本 `sts2.dll` / `BaseLib.dll` 下，从公开仓干净克隆执行 `-ReleasePackage -BuildSpinePoc` 的五件套实测复现结果如下：

Under fixed `.NET SDK 9.0.321`, MinGW-w64 `g++`, and identical `sts2.dll` / `BaseLib.dll` inputs, clean-clone `-ReleasePackage -BuildSpinePoc` rebuilds produce the following 5-file comparison against the shipped Workshop package:

| 发布文件 / File | 发行基准 SHA-256 / Shipped Release SHA-256 | 干净克隆复编对比 / Clean-Clone Rebuild |
|---|---|---|
| `Sts2PerfCompatFix.dll` (`619,008` B) | `36CC5F47730C134C8945AE8D641199AC26CCE26985157842FFF7C0B725C4D78C` | 同为 `619,008` B，同仓库内独立双编确定性完全一致；跨仓库（私有发布仓与公开单提交导出仓）对比仅在 `.NET SDK` 写入的 `SourceRevisionId`（同时体现在托管 `AssemblyInformationalVersion` 与 Windows 版本资源内）、由此派生的确定性 PE/COFF 时间戳及 MVID 上存在差异；**排除上述元数据字段后，两个 DLL 其余字节（全部 IL 与运行期载荷）完全一致**。 / Same size (`619,008` B) and deterministic (`#1 == #2`) within the same repo; cross-repo comparison differs **only** in the Git `SourceRevisionId` embedded in both `AssemblyInformationalVersion` and the Win32 version resource, the derived deterministic PE/COFF timestamp, and MVID. **Excluding these metadata fields, all remaining bytes are identical.** |
| `Sts2CrashCapture.exe` (`1,013,760` B) | `F1E218AA3E7EEC82DCE59F9041927F798B49691DC28D8D972E007CD2CE30B80D` | 逐字节一致 / Bit-for-bit identical |
| `Sts2PerfCompatFix.json` (`521` B) | `459EF3F66F94ED7786384AA2E6A46E584845C59DF8EA7D88E993EB69BD0FBC00` | 逐字节一致 / Bit-for-bit identical |
| `Sts2SpinePtrcallPoc.dll` (`43,520` B) | `AA73C66217A34351DBAE3FDBD97093633C936F7C540D1AA9B8E2AA05F874ACC8` | 逐字节一致 / Bit-for-bit identical |
| `Sts2SpinePtrcallPoc.gdextension` (`197` B) | `303C7D3909E1885D5AD620FD872BD3EA4AAFB74CB14D5D0F2E51D36A3C44635F` | 逐字节一致（`.gitattributes` 锁定 LF） / Bit-for-bit identical (LF locked via `.gitattributes`) |

> GitHub Release 附件直接打包自上述已通过门禁与实机验收的 `v1.0.0-beta.7` 发行五件套；可使用标准校验命令 `sha256sum -c SHA256SUMS.txt` 逐项核对。 / The GitHub Release archive packages the exact verified `v1.0.0-beta.7` 5-file release directly and can be verified with `sha256sum -c SHA256SUMS.txt`.

---

## 版权与免责声明 / Legal & Disclaimer

- 本项目源代码按 [MIT License](./LICENSE) 开源；静态链接第三方运行时告知及各依赖项目归属请见 [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md)。
- *Slay the Spire 2* 归 **Mega Crit Games** 所有，Spine 归 **Esoteric Software** 所有。本项目为免费、非官方社区性能与兼容模组，遵守 [Mega Crit 内容政策](https://www.megacrit.com/content-policy/)。
- Original source code in this repository is licensed under the [MIT License](./LICENSE); statically linked runtime notices and third-party attributions are provided in [THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md). *Slay the Spire 2* is property of Mega Crit Games and Spine is property of Esoteric Software. This is a free, unofficial community mod under the Mega Crit Content Policy.
