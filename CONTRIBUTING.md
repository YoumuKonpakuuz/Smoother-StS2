# Contributing to Smoother StS2 (`Sts2PerfCompatFix`)

Thank you for your interest in contributing! Please follow the guidelines below so builds stay portable, safe, and easy to verify.

## Code & Packaging Rules

1. **Keep `src/` strictly C# 5 compatible**
   - Both `Sts2PerfCompatFix.csproj` and `tests/VerifyLogic.csproj` compile with `<LangVersion>5</LangVersion>`. Avoid C# 6+ syntax in `src/` and tests.
2. **No copyrighted binaries or third-party assets**
   - Never commit `sts2.dll`, `GodotSharp.dll`, `0Harmony.dll`, `BaseLib.dll`, game `.pck`/assets, or third-party Workshop mod DLLs.
   - All game and mod dependencies are referenced via `<Private>false</Private>` at build time.
3. **Preserve conservative safety guards**
   - Every Harmony transpiler/prefix adapter must verify target IL morphology before patching, skip cleanly when external Harmony patches conflict, and preserve user config backups before migration.
4. **Keep `.gdextension` LF line endings**
   - `.gitattributes` enforces `eol=lf` on `spine_poc/Sts2SpinePtrcallPoc.gdextension` so byte hashes stay reproducible across Windows clones.

## Local Build & Verification

Set the required local game and BaseLib paths via environment variables (or pass `-ManagedDir` / `-BaseLibDir` to `build.ps1`):

```powershell
$env:STS2_MANAGED_DIR = "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
$env:STS2_BASELIB_DIR = "C:\Program Files (x86)\Steam\steamapps\workshop\content\2868840\3737335127\BaseLib"
powershell -NoProfile -ExecutionPolicy Bypass -File ".\build.ps1"
```

- **With optional Workshop mods (strict coverage check)**: set `$env:STS2_WORKSHOP_DIR` to your Workshop `2868840` directory and `$env:STS2_REQUIRE_WORKSHOP_TESTS = "1"` before running `build.ps1`.
- **Without optional Workshop mods (standalone contributor check)**: point `$env:STS2_WORKSHOP_DIR` to an empty directory and set `$env:STS2_DISABLE_DEFAULT_WORKSHOP_FALLBACK = "1"`.
