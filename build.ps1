param(
    [string]$ManagedDir = "",
    [string]$BaseLibDir = "",
    [switch]$SkipTests,
    [switch]$ReleasePackage,
    [switch]$BuildSpinePoc,
    [string]$CrashCaptureCompiler = $env:STS2_CRASH_CAPTURE_COMPILER,
    [string]$PackageOutputDir = ""
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$outDir = Join-Path $root "out"
if (-not (Test-Path $outDir)) {
    New-Item -ItemType Directory -Path $outDir | Out-Null
}

function Resolve-Sts2Dir {
    param([string]$Explicit, [string]$EnvVarName, [string[]]$Candidates, [string]$RequiredFile)
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) { return $Explicit }
    $envVal = [Environment]::GetEnvironmentVariable($EnvVarName)
    if (-not [string]::IsNullOrWhiteSpace($envVal) -and (Test-Path (Join-Path $envVal $RequiredFile))) {
        return $envVal
    }
    foreach ($cand in $Candidates) {
        if (Test-Path (Join-Path $cand $RequiredFile)) {
            return $cand
        }
    }
    return $Candidates[$Candidates.Length - 1]
}

$ManagedDir = Resolve-Sts2Dir -Explicit $ManagedDir -EnvVarName "STS2_MANAGED_DIR" -RequiredFile "sts2.dll" -Candidates @(
    "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64",
    "E:\SteamLibrary\steamapps\common\Slay the Spire 2\data_sts2_windows_x86_64"
)
$BaseLibDir = Resolve-Sts2Dir -Explicit $BaseLibDir -EnvVarName "STS2_BASELIB_DIR" -RequiredFile "BaseLib.dll" -Candidates @(
    "C:\Program Files (x86)\Steam\steamapps\workshop\content\2868840\3737335127\BaseLib",
    "E:\SteamLibrary\steamapps\workshop\content\2868840\3737335127\BaseLib"
)

if ($ReleasePackage -and $SkipTests) {
    throw "ReleasePackage mode forbids -SkipTests."
}

$project = [xml](Get-Content -LiteralPath (Join-Path $root "Sts2PerfCompatFix.csproj") -Raw -Encoding UTF8)
$expectedVersion = [string]$project.SelectSingleNode("/Project/PropertyGroup/Version").InnerText
if ([string]::IsNullOrWhiteSpace($expectedVersion)) { throw "Missing project version." }
Write-Host "=== Sts2PerfCompatFix $expectedVersion Build & Verification ==="
Write-Host "Project Root : $root"
Write-Host "Game Managed : $ManagedDir (read-only)"
Write-Host "BaseLib Dir  : $BaseLibDir (read-only)"
if ($ReleasePackage) {
    Write-Host "Mode         : RELEASE PACKAGE (strict determinism, full tests & dual-encoding hygiene gate)"
}

if (-not (Test-Path (Join-Path $ManagedDir "sts2.dll"))) {
    throw "sts2.dll not found under $ManagedDir"
}
if (-not (Test-Path (Join-Path $BaseLibDir "BaseLib.dll"))) {
    throw "BaseLib.dll not found under $BaseLibDir"
}

$sdks = @()
try {
    $sdks = (& dotnet --list-sdks 2>$null)
} catch {}

$hasNet9Sdk = $false
foreach ($line in $sdks) {
    if ($line -match '^9\.' -or $line -match '^10\.') {
        $hasNet9Sdk = $true
        break
    }
}

if ($ReleasePackage -and (-not $hasNet9Sdk)) {
    throw "ReleasePackage mode requires .NET 9+ SDK; unverified fallback compiler is disallowed."
}

$helperFile = Join-Path $outDir "Sts2CrashCapture.exe"
$identityFile = Join-Path $outDir "CrashCaptureIdentity.g.cs"
$helperHash = $null
$helperSize = 0L
$identityArgs = @()
if (-not [string]::IsNullOrWhiteSpace($CrashCaptureCompiler)) {
    if (-not $hasNet9Sdk) { throw "Building a pinned crash helper requires the .NET 9+ SDK." }
    $compiler = (Get-Command $CrashCaptureCompiler -CommandType Application -ErrorAction Stop).Source
    $compilerDir = Split-Path -Parent $compiler
    $resourceCompiler = Join-Path $compilerDir 'windres.exe'
    $cppPreprocessor = Join-Path $compilerDir 'cpp.exe'
    Push-Location $root
    try {
        & $resourceCompiler -I 'capture' --preprocessor $cppPreprocessor -i 'capture\Sts2CrashCapture.rc' -O coff -o 'out\Sts2CrashCapture.res.o'
        if ($LASTEXITCODE -ne 0) { throw "Capture helper manifest compilation failed." }
        & $compiler '-std=c++17' -O2 -Wall -Wextra -Werror -s -municode -static -static-libgcc -static-libstdc++ -DNOMINMAX -D_WIN32_WINNT=0x0A00 '-Wl,--no-insert-timestamp' 'capture\Sts2CrashCapture.cpp' 'out\Sts2CrashCapture.res.o' -o 'out\Sts2CrashCapture.exe' -luser32
        if ($LASTEXITCODE -ne 0) { throw "Capture helper compilation failed." }
    } finally {
        Pop-Location
    }

    $helperHash = (Get-FileHash -LiteralPath $helperFile -Algorithm SHA256).Hash
    $helperSize = (Get-Item -LiteralPath $helperFile).Length
    [IO.File]::WriteAllText($identityFile, @"
namespace Sts2PerfCompatFix {
    internal static class CrashCaptureIdentity {
        internal const string Sha256 = "$helperHash";
        internal const long Bytes = $($helperSize)L;
    }
}
"@, [Text.UTF8Encoding]::new($false))
    $identityArgs = @("-p:CrashCaptureIdentityFile=$identityFile")
    Write-Host "CrashHelper  : $helperFile ($helperSize bytes, SHA256=$helperHash)"
} elseif ($ReleasePackage) {
    throw "ReleasePackage requires -CrashCaptureCompiler with a Windows x64 MinGW g++ compiler."
}

$pocDllFile = Join-Path $outDir "Sts2SpinePtrcallPoc.dll"
$pocGdextFile = Join-Path $outDir "Sts2SpinePtrcallPoc.gdextension"
$pocDllHash = $null
$pocDllSize = 0L
$pocGdextHash = $null
$pocGdextSize = 0L
if ($BuildSpinePoc) {
    if (-not $hasNet9Sdk) { throw "Building pinned Spine PoC requires the .NET 9+ SDK." }
    if ([string]::IsNullOrWhiteSpace($CrashCaptureCompiler)) {
        throw "BuildSpinePoc requires -CrashCaptureCompiler with a Windows x64 MinGW g++ compiler."
    }
    $compiler = (Get-Command $CrashCaptureCompiler -CommandType Application -ErrorAction Stop).Source
    $compilerDir = Split-Path -Parent $compiler
    $objdumpTool = Join-Path $compilerDir 'objdump.exe'
    $pocReproDir = Join-Path $outDir "_poc_repro"
    if (Test-Path $pocReproDir) { Remove-Item $pocReproDir -Recurse -Force }
    New-Item -ItemType Directory -Path $pocReproDir -Force | Out-Null

    Push-Location $root
    try {
        & $compiler '-std=c++17' -O2 -Wall -Wextra -Werror -s -shared -static-libgcc -static-libstdc++ -DNOMINMAX -D_WIN32_WINNT=0x0A00 '-Wl,--no-insert-timestamp' '-Wl,--disable-auto-image-base' '-Wl,--image-base,0x180000000' 'spine_poc\Sts2SpinePtrcallPoc.cpp' -o 'out\Sts2SpinePtrcallPoc.dll'
        if ($LASTEXITCODE -ne 0) { throw "Spine PoC native DLL compilation #1 failed." }
        & $compiler '-std=c++17' -O2 -Wall -Wextra -Werror -s -shared -static-libgcc -static-libstdc++ -DNOMINMAX -D_WIN32_WINNT=0x0A00 '-Wl,--no-insert-timestamp' '-Wl,--disable-auto-image-base' '-Wl,--image-base,0x180000000' 'spine_poc\Sts2SpinePtrcallPoc.cpp' -o 'out\_poc_repro\Sts2SpinePtrcallPoc.dll'
        if ($LASTEXITCODE -ne 0) { throw "Spine PoC native DLL compilation #2 failed." }
        # Exercise the real dispatcher with a local mock. This executable stays in the build scratch folder.
        & $compiler '-std=c++17' -O2 -Wall -Wextra -Werror -s -static -DNOMINMAX -D_WIN32_WINNT=0x0A00 'tests\SpineAttributeTests.cpp' -o 'out\_poc_repro\SpineAttributeTests.exe'
        if ($LASTEXITCODE -ne 0) { throw "Spine attribute test compilation failed." }
        & '.\out\_poc_repro\SpineAttributeTests.exe'
        if ($LASTEXITCODE -ne 0) { throw "Spine attribute tests failed." }
    } finally {
        Pop-Location
    }

    $pocH1 = (Get-FileHash -LiteralPath $pocDllFile -Algorithm SHA256).Hash
    $pocH2 = (Get-FileHash -LiteralPath (Join-Path $pocReproDir "Sts2SpinePtrcallPoc.dll") -Algorithm SHA256).Hash
    Remove-Item $pocReproDir -Recurse -Force
    if ($pocH1 -ne $pocH2) {
        throw "Spine PoC native DLL build is non-deterministic ($pocH1 != $pocH2)."
    }

    if (Test-Path $objdumpTool) {
        $dllImports = & $objdumpTool -p $pocDllFile | Select-String 'DLL Name:' | ForEach-Object { ($_.ToString() -replace '^.*DLL Name:\s*', '').Trim() }
        $allowedSysDlls = @("KERNEL32.dll", "msvcrt.dll")
        foreach ($imp in $dllImports) {
            if ($allowedSysDlls -notcontains $imp) {
                throw "Spine PoC native DLL imported disallowed runtime dependency: $imp"
            }
        }
        Write-Host "SpinePocDep  : Imports OK ($($dllImports -join ', '))"
    }

    Copy-Item -LiteralPath (Join-Path $root "spine_poc\Sts2SpinePtrcallPoc.gdextension") -Destination $pocGdextFile -Force
    $pocDllHash = $pocH1
    $pocDllSize = (Get-Item -LiteralPath $pocDllFile).Length
    $pocGdextHash = (Get-FileHash -LiteralPath $pocGdextFile -Algorithm SHA256).Hash
    $pocGdextSize = (Get-Item -LiteralPath $pocGdextFile).Length

    $pocIdentityFile = Join-Path $outDir "SpinePtrcallPocIdentity.g.cs"
    [IO.File]::WriteAllText($pocIdentityFile, @"
namespace Sts2PerfCompatFix {
    internal static class SpinePtrcallPocIdentity {
        internal const string DllSha256 = "$pocDllHash";
        internal const long DllBytes = $($pocDllSize)L;
        internal const string GdextSha256 = "$pocGdextHash";
        internal const long GdextBytes = $($pocGdextSize)L;
    }
}
"@, [Text.UTF8Encoding]::new($false))
    $identityArgs += "-p:SpinePtrcallPocIdentityFile=$pocIdentityFile"
    Write-Host "SpinePocDll  : $pocDllFile ($pocDllSize bytes, SHA256=$pocDllHash, deterministic=True)"
    Write-Host "SpinePocGdext: $pocGdextFile ($pocGdextSize bytes, SHA256=$pocGdextHash)"
}

$outDll = Join-Path $outDir "Sts2PerfCompatFix.dll"
$srcFiles = Get-ChildItem (Join-Path $root "src") -Recurse -Filter "*.cs" | Sort-Object FullName

$bclRefs = @(
    "System.Private.CoreLib.dll",
    "System.Runtime.dll",
    "System.Runtime.Extensions.dll",
    "System.IO.FileSystem.dll",
    "System.Collections.dll",
    "System.Collections.Concurrent.dll",
    "System.Linq.dll",
    "System.Linq.Expressions.dll",
    "System.Threading.dll",
    "System.Diagnostics.Process.dll",
    "System.Diagnostics.Debug.dll",
    "System.ComponentModel.Primitives.dll"
)
$gameRefs = @("sts2.dll", "GodotSharp.dll", "0Harmony.dll")

$sdkBuildVerified = $false
$fallbackBuildVerified = $false
$reproducibleByteDeterministic = $false
$compilerUsed = ""
$allProdRefHashes = [ordered]@{}

if ($hasNet9Sdk) {
    Write-Host "Toolchain    : dotnet SDK ($($sdks -join '; '))"
    $reproDir = Join-Path $outDir "_repro_check"
    if (Test-Path $reproDir) { Remove-Item $reproDir -Recurse -Force }

    # Independent clean build #1 -> $outDir
    & dotnet build (Join-Path $root "Sts2PerfCompatFix.csproj") -c Release --no-incremental -o $outDir "-p:Sts2ManagedDir=$ManagedDir" "-p:Sts2BaseLibDir=$BaseLibDir" @identityArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    # Independent clean build #2 -> $reproDir (verify actual byte-for-byte determinism)
    & dotnet build (Join-Path $root "Sts2PerfCompatFix.csproj") -c Release --no-incremental -o $reproDir "-p:Sts2ManagedDir=$ManagedDir" "-p:Sts2BaseLibDir=$BaseLibDir" @identityArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $h1 = (Get-FileHash $outDll -Algorithm SHA256).Hash
    $h2 = (Get-FileHash (Join-Path $reproDir "Sts2PerfCompatFix.dll") -Algorithm SHA256).Hash
    Remove-Item $reproDir -Recurse -Force

    $dotnetVer = (& dotnet --version 2>$null).Trim()
    $compilerUsed = "dotnet-sdk $dotnetVer ($($sdks -join '; '))"
    $sdkBuildVerified = $true
    $reproducibleByteDeterministic = ($h1 -eq $h2)
    Write-Host "Determinism  : Independent rebuild #1 == #2 -> $reproducibleByteDeterministic ($h1)"
    if ($ReleasePackage -and (-not $reproducibleByteDeterministic)) {
        throw "ReleasePackage gate failed: non-deterministic DLL build ($h1 != $h2)."
    }

    foreach ($r in ($bclRefs + $gameRefs)) {
        $p = Join-Path $ManagedDir $r
        if (Test-Path $p) {
            $item = Get-Item $p
            $allProdRefHashes[$r] = [ordered]@{
                length = $item.Length
                fileVersion = $item.VersionInfo.FileVersion
                sha256 = (Get-FileHash $p -Algorithm SHA256).Hash
            }
        }
    }
} else {
    $csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (-not (Test-Path $csc)) {
        throw "No .NET 9 SDK and fallback csc.exe missing at $csc"
    }
    Write-Host "Toolchain    : Fallback Framework csc.exe (net9 SDK not present -> sdkBuildVerified=false; csc lacks /deterministic -> non-byte-deterministic)"
    $refs = $bclRefs + $gameRefs
    $refArgs = @()
    foreach ($r in $refs) {
        $full = Join-Path $ManagedDir $r
        if (-not (Test-Path $full)) { throw "Missing required reference: $full" }
        $refArgs += "/r:$full"
        $item = Get-Item $full
        $allProdRefHashes[$r] = [ordered]@{
            length = $item.Length
            fileVersion = $item.VersionInfo.FileVersion
            sha256 = (Get-FileHash $full -Algorithm SHA256).Hash
        }
    }
    $srcPaths = $srcFiles | ForEach-Object { $_.FullName }
    & $csc /nologo /target:library /optimize+ /nostdlib /noconfig "/out:$outDll" @refArgs @srcPaths
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $cscItem = Get-Item $csc
    $compilerUsed = "$csc (FileVersion=$($cscItem.VersionInfo.FileVersion))"
    $fallbackBuildVerified = $true
}

Copy-Item -LiteralPath (Join-Path $root "Sts2PerfCompatFix.json") -Destination (Join-Path $outDir "Sts2PerfCompatFix.json") -Force

$dllHash = (Get-FileHash $outDll -Algorithm SHA256).Hash
$dllSize = (Get-Item $outDll).Length

$sourceHashes = [ordered]@{}
foreach ($f in $srcFiles) {
    $rel = $f.FullName.Substring($root.Length + 1).Replace('\', '/')
    $sourceHashes[$rel] = (Get-FileHash $f.FullName -Algorithm SHA256).Hash
}

$projectInputHashes = [ordered]@{}
foreach ($rel in @("Sts2PerfCompatFix.csproj", "Sts2PerfCompatFix.json", "build.ps1", "capture/Sts2CrashCapture.cpp", "capture/Sts2CrashCapture.manifest", "capture/Sts2CrashCapture.rc", "spine_poc/Sts2SpinePtrcallPoc.cpp", "spine_poc/SpineAttributeHistory.h", "tests/SpineAttributeTests.cpp", "spine_poc/Sts2SpinePtrcallPoc.gdextension", "tests/VerifyLogic.csproj", "tests/VerifyLogic.cs", "tests/RegentV112RegressionTests.cs", "tests/Beta3AllocOptimizationTests.cs", "tests/Beta4LongHitchOptimizationTests.cs")) {
    $fp = Join-Path $root $rel
    if (Test-Path $fp) {
        $projectInputHashes[$rel] = (Get-FileHash $fp -Algorithm SHA256).Hash
    }
}

$manifestObj = [ordered]@{
    builtAt = (Get-Date).ToString("o")
    compiler = $compilerUsed
    sdkBuildVerified = $sdkBuildVerified
    fallbackBuildVerified = $fallbackBuildVerified
    reproducibleByteDeterministic = $reproducibleByteDeterministic
    outputDll = "out/Sts2PerfCompatFix.dll"
    outputBytes = $dllSize
    outputSha256 = $dllHash
    crashCaptureSha256 = $helperHash
    spinePocDllSha256 = $pocDllHash
    spinePocGdextSha256 = $pocGdextHash
    productionReferences = $allProdRefHashes
    projectInputs = $projectInputHashes
    sources = $sourceHashes
}
$manifestJson = $manifestObj | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText((Join-Path $outDir "build_manifest.json"), $manifestJson, [System.Text.UTF8Encoding]::new($false))

Write-Host "Build OK     : $outDll ($dllSize bytes, SHA256=$dllHash)"

if ($SkipTests) {
    Write-Host "Tests        : SKIPPED (-SkipTests)"
    exit 0
}

$testDir = Join-Path $outDir "tests"
if (Test-Path $testDir) { Remove-Item $testDir -Recurse -Force }
New-Item -ItemType Directory -Path $testDir | Out-Null

if ($hasNet9Sdk) {
    Write-Host "Building net9.0 verification test suite via dotnet SDK..."
    & dotnet build (Join-Path $root "tests\VerifyLogic.csproj") -c Release --no-incremental -o $testDir "-p:Sts2ManagedDir=$ManagedDir" "-p:Sts2BaseLibDir=$BaseLibDir" | Out-Host
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $testDll = Join-Path $testDir "VerifyLogic.dll"
    Write-Host "Running isolated + real-0Harmony/GodotSharp/BaseLib-metadata verification tests..."
    $prevPocReq = $env:STS2_VERIFY_REQUIRE_SPINE_POC_NATIVE
    try {
        if ($BuildSpinePoc) {
            $env:STS2_VERIFY_REQUIRE_SPINE_POC_NATIVE = "1"
        } else {
            $env:STS2_VERIFY_REQUIRE_SPINE_POC_NATIVE = ""
        }
        & dotnet $testDll $ManagedDir $BaseLibDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        $env:STS2_VERIFY_REQUIRE_SPINE_POC_NATIVE = $prevPocReq
    }
} else {
    Write-Host "Tests        : SKIPPED (net9 SDK required for net9.0 VerifyLogic.csproj)"
    exit 0
}

if ($BuildSpinePoc -and -not $ReleasePackage) {
    $pocStageDir = Join-Path $outDir "spine_poc_stage\Sts2PerfCompatFix"
    if (Test-Path $pocStageDir) { Remove-Item $pocStageDir -Recurse -Force }
    New-Item -ItemType Directory -Path $pocStageDir -Force | Out-Null
    Copy-Item -LiteralPath $outDll -Destination (Join-Path $pocStageDir "Sts2PerfCompatFix.dll") -Force
    Copy-Item -LiteralPath $helperFile -Destination (Join-Path $pocStageDir "Sts2CrashCapture.exe") -Force
    Copy-Item -LiteralPath (Join-Path $root "Sts2PerfCompatFix.json") -Destination (Join-Path $pocStageDir "Sts2PerfCompatFix.json") -Force
    Copy-Item -LiteralPath $pocDllFile -Destination (Join-Path $pocStageDir "Sts2SpinePtrcallPoc.dll") -Force
    Copy-Item -LiteralPath $pocGdextFile -Destination (Join-Path $pocStageDir "Sts2SpinePtrcallPoc.gdextension") -Force
    Write-Host "SpinePocStage: $pocStageDir"
    foreach ($fName in @("Sts2PerfCompatFix.dll", "Sts2CrashCapture.exe", "Sts2PerfCompatFix.json", "Sts2SpinePtrcallPoc.dll", "Sts2SpinePtrcallPoc.gdextension")) {
        $fp = Join-Path $pocStageDir $fName
        $fh = (Get-FileHash -LiteralPath $fp -Algorithm SHA256).Hash
        $fl = (Get-Item -LiteralPath $fp).Length
        Write-Host "  $fName : $fl bytes | SHA256=$fh"
    }
}

if ($ReleasePackage) {
    $stageRoot = Join-Path $outDir "_workshop_stage"
    $stagePkgDir = Join-Path $stageRoot "Sts2PerfCompatFix"
    if ([string]::IsNullOrWhiteSpace($PackageOutputDir)) {
        $finalParent = Join-Path $outDir "workshop_package"
        $pkgManifestPath = Join-Path $outDir "workshop_package_manifest.json"
        $pkgManifestLabel = "out/workshop_package/Sts2PerfCompatFix"
    } else {
        $finalParent = [System.IO.Path]::GetFullPath($PackageOutputDir)
        $pkgManifestPath = ($finalParent.TrimEnd('\', '/')) + "_manifest.json"
        $pkgManifestLabel = ($finalParent -replace '\\', '/') + "/Sts2PerfCompatFix"
    }
    $finalPkgDir = Join-Path $finalParent "Sts2PerfCompatFix"

    if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force }
    try {
        New-Item -ItemType Directory -Path $stagePkgDir -Force | Out-Null
        $stageDll = Join-Path $stagePkgDir "Sts2PerfCompatFix.dll"
        $stageJson = Join-Path $stagePkgDir "Sts2PerfCompatFix.json"
        $stageHelper = Join-Path $stagePkgDir "Sts2CrashCapture.exe"

        Copy-Item -LiteralPath $outDll -Destination $stageDll -Force
        Copy-Item -LiteralPath (Join-Path $root "Sts2PerfCompatFix.json") -Destination $stageJson -Force
        Copy-Item -LiteralPath $helperFile -Destination $stageHelper -Force
        if ($BuildSpinePoc) {
            Copy-Item -LiteralPath $pocDllFile -Destination (Join-Path $stagePkgDir "Sts2SpinePtrcallPoc.dll") -Force
            Copy-Item -LiteralPath $pocGdextFile -Destination (Join-Path $stagePkgDir "Sts2SpinePtrcallPoc.gdextension") -Force
        }

        # 1. Exact 3-file or 5-file layout (zero subdirs, zero reparse points, zero pdb/deps/cfg/logs)
        $entries = @(Get-ChildItem -Force $stagePkgDir)
        $expectedEntries = if ($BuildSpinePoc) {
            @("Sts2CrashCapture.exe", "Sts2PerfCompatFix.dll", "Sts2PerfCompatFix.json", "Sts2SpinePtrcallPoc.dll", "Sts2SpinePtrcallPoc.gdextension")
        } else {
            @("Sts2CrashCapture.exe", "Sts2PerfCompatFix.dll", "Sts2PerfCompatFix.json")
        }
        if ($entries.Count -ne $expectedEntries.Count -or @($entries | Where-Object { $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) }).Count -ne 0) {
            throw "ReleasePackage gate failed: expected exactly $($expectedEntries.Count) regular files in package, found $($entries.Count)."
        }
        $names = @($entries | ForEach-Object { $_.Name } | Sort-Object)
        for ($idx = 0; $idx -lt $expectedEntries.Count; $idx++) {
            if ($names[$idx] -ne $expectedEntries[$idx]) {
                throw "ReleasePackage gate failed: unexpected package entries: $($names -join ', ')"
            }
        }

        # 2. Manifest UTF-8 without BOM & schema check
        $jsonBytes = [System.IO.File]::ReadAllBytes($stageJson)
        if ($jsonBytes.Length -ge 3 -and $jsonBytes[0] -eq 0xEF -and $jsonBytes[1] -eq 0xBB -and $jsonBytes[2] -eq 0xBF) {
            throw "ReleasePackage gate failed: Sts2PerfCompatFix.json contains a UTF-8 BOM."
        }
        $manifestParsed = ([System.Text.Encoding]::UTF8.GetString($jsonBytes)) | ConvertFrom-Json
        if ($manifestParsed.id -ne "Sts2PerfCompatFix" -or
            $manifestParsed.name -ne "综合模组优化" -or
            $manifestParsed.author -ne "Marisa666" -or
            $manifestParsed.version -cne $expectedVersion -or
            [System.Diagnostics.FileVersionInfo]::GetVersionInfo($stageDll).ProductVersion -cne $expectedVersion -or
            $manifestParsed.min_game_version -cne "0.113.1" -or
            $manifestParsed.affects_gameplay -ne $false -or
            $manifestParsed.has_pck -ne $false -or
            $manifestParsed.has_dll -ne $true -or
            $manifestParsed.dependencies.Count -ne 1 -or
            $manifestParsed.dependencies[0].id -ne "BaseLib" -or
            $manifestParsed.dependencies[0].min_version -ne "3.4.8") {
            throw "ReleasePackage gate failed: Sts2PerfCompatFix.json metadata mismatch."
        }

        # 3. Run .NET 9 VerifyLogic package gate (PE Debug Directory == 0, SemVer parse, UTF-8 no-BOM, dual-encoding full drive/UNC/PDB hygiene, pinned helper/PoC)
        if ($BuildSpinePoc) {
            & dotnet $testDll $ManagedDir $BaseLibDir "--verify-package" $stagePkgDir $dllHash $helperHash $pocDllHash $pocGdextHash
        } else {
            & dotnet $testDll $ManagedDir $BaseLibDir "--verify-package" $stagePkgDir $dllHash $helperHash
        }
        if ($LASTEXITCODE -ne 0) {
            throw "ReleasePackage gate failed: VerifyLogic --verify-package returned exit code $LASTEXITCODE."
        }

        # 5. Atomic promote only after all gates pass
        if (-not (Test-Path $finalParent)) {
            New-Item -ItemType Directory -Path $finalParent -Force | Out-Null
        }
        if (Test-Path $finalPkgDir) {
            Remove-Item $finalPkgDir -Recurse -Force
        }
        Move-Item -Path $stagePkgDir -Destination $finalPkgDir

        $stageDllHash = (Get-FileHash (Join-Path $finalPkgDir "Sts2PerfCompatFix.dll") -Algorithm SHA256).Hash
        $jsonHash = (Get-FileHash (Join-Path $finalPkgDir "Sts2PerfCompatFix.json") -Algorithm SHA256).Hash
        $pkgMeta = [ordered]@{
            builtAt = (Get-Date).ToString("o")
            packageDir = $pkgManifestLabel
            version = $expectedVersion
            dllSha256 = $stageDllHash
            dllBytes = (Get-Item (Join-Path $finalPkgDir "Sts2PerfCompatFix.dll")).Length
            helperSha256 = $helperHash
            helperBytes = $helperSize
            jsonSha256 = $jsonHash
            jsonBytes = (Get-Item (Join-Path $finalPkgDir "Sts2PerfCompatFix.json")).Length
            spinePocBundled = [bool]$BuildSpinePoc
            spinePocDllSha256 = $pocDllHash
            spinePocDllBytes = $pocDllSize
            spinePocGdextSha256 = $pocGdextHash
            spinePocGdextBytes = $pocGdextSize
            peDebugDirectoryRule = "OnlyZeroByteReproducibleAllowed"
            utf8BomPresent = $false
            hygieneScanPassed = $true
        }
        [System.IO.File]::WriteAllText($pkgManifestPath, ($pkgMeta | ConvertTo-Json -Depth 4), [System.Text.UTF8Encoding]::new($false))

        Write-Host "ReleasePkg OK: $finalPkgDir"
        Write-Host "  DLL     : SHA256=$stageDllHash ($($pkgMeta.dllBytes) bytes)"
        Write-Host "  EXE     : SHA256=$helperHash ($helperSize bytes)"
        Write-Host "  JSON    : SHA256=$jsonHash ($($pkgMeta.jsonBytes) bytes)"
        if ($BuildSpinePoc) {
            Write-Host "  POC_DLL : SHA256=$pocDllHash ($pocDllSize bytes)"
            Write-Host "  GDEXT   : SHA256=$pocGdextHash ($pocGdextSize bytes)"
        }
    } finally {
        if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force }
    }
}
