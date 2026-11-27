[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Helper,
    [Parameter(Mandatory)][string]$Fixture,
    [Parameter(Mandatory)][string]$Sample,
    [Parameter(Mandatory)][string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputRoot) { throw 'The test output directory must be new.' }
$null = New-Item -ItemType Directory -Path $OutputRoot
$OutputRoot = (Resolve-Path -LiteralPath $OutputRoot).Path
$helperDir = (New-Item -ItemType Directory -Path (Join-Path $OutputRoot 'helper')).FullName
$privateHelper = Join-Path $helperDir 'Sts2CrashCapture.exe'
Copy-Item -LiteralPath $Helper -Destination $privateHelper
# Invalid test files cause a clean initialization failure if chosen by the loader.
# They contain no executable code and are only placed beside the private fixture copy.
foreach ($leaf in 'Sts2CrashCapture.exe.local','dbghelp.dll','bcrypt.dll') {
    [IO.File]::WriteAllText((Join-Path $helperDir $leaf), 'isolated test data')
}

function Start-PrivateProcess([string]$path, [string[]]$arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($path)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($start)
}

function Expect([Diagnostics.Process]$proc, [string]$message, [int]$timeout = 7000) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.ElapsedMilliseconds -lt $timeout) {
        $read = $proc.StandardOutput.ReadLineAsync()
        if (!$read.Wait([Math]::Max(1, $timeout - $watch.ElapsedMilliseconds)) -or $null -eq $read.Result) { break }
        Write-Host $read.Result
        if ($read.Result.StartsWith($message, [StringComparison]::Ordinal)) { return }
    }
    throw "Expected $message"
}

function Stop-PrivateProcess([Diagnostics.Process]$proc) {
    try {
        $proc.StandardInput.Close()
        if (!$proc.WaitForExit(5000)) { $proc.Kill(); throw 'Test process did not exit on EOF.' }
        if ($proc.ExitCode -ne 0) { throw "Test process exited with $($proc.ExitCode)." }
    } finally { $proc.Dispose() }
}

function New-Profile([string]$case, [switch]$withoutSample) {
    $profile = Join-Path $OutputRoot "$case\SlayTheSpire2"
    $reports = Join-Path $profile 'sentry\reports'
    $null = New-Item -ItemType Directory -Path $reports -Force
    if (!$withoutSample) { Copy-Item -LiteralPath $Sample -Destination (Join-Path $reports 'sample.dmp') }
    return $profile
}

function Start-Capture([string]$profile) {
    $arguments = @([string]$game.Id, [string]$game.StartTime.ToFileTimeUtc(), $game.MainModule.FileName, $profile)
    return Start-PrivateProcess $privateHelper $arguments
}

$gamePath = Join-Path $OutputRoot 'SlayTheSpire2.exe'
Copy-Item -LiteralPath $Fixture -Destination $gamePath
$fixtureBase = Join-Path (Split-Path $Fixture) ([IO.Path]::GetFileNameWithoutExtension($Fixture))
foreach ($extension in '.dll','.deps.json','.runtimeconfig.json') {
    Copy-Item -LiteralPath ($fixtureBase + $extension) -Destination $OutputRoot
}

$game = Start-PrivateProcess $gamePath @('fixture','22000')
try {
    Expect $game 'ready '
    $profile = New-Profile 'normal'
    $archive = Join-Path $profile 'crash-diagnostics'
    $capture = Start-Capture $profile
    try {
        Expect $capture 'archived'
        Expect $capture 'game-monitor-ready'
        Expect $capture 'game-window-responsive'
        $game.StandardInput.WriteLine('block')
        Expect $game 'blocked'
        Expect $capture 'hang-dump' 16000
        $game.StandardInput.WriteLine('resume')
        $summary = Get-ChildItem -LiteralPath $archive -Filter '*.txt' | Get-Content -Raw
        if ($summary -notmatch 'exception=0xc0000005' -or $summary -notmatch 'module=SlayTheSpire2.exe' -or $summary -notmatch 'rva=0x130c0f1') {
            throw 'Summary did not preserve exception, module and RVA.'
        }
        $hang = Get-ChildItem -LiteralPath $archive -Filter 'hang-*.dmp'
        $dump = [IO.File]::ReadAllBytes($hang.FullName)
        $streams = for ($i = 0; $i -lt [BitConverter]::ToUInt32($dump,8); $i++) {
            [BitConverter]::ToUInt32($dump, [BitConverter]::ToUInt32($dump,12) + 12 * $i)
        }
        if ([BitConverter]::ToUInt32($dump,0) -ne 0x504d444d -or 3 -notin $streams -or 17 -notin $streams) {
            throw 'Hang dump is missing thread and thread-info streams.'
        }
    } finally { Stop-PrivateProcess $capture }
    $capture = Start-Capture $profile
    try { Expect $capture 'game-monitor-ready' }
    finally { Stop-PrivateProcess $capture }
    if (@(Get-ChildItem -LiteralPath $archive -Filter '*.dmp').Count -ne 2) { throw 'Archive is not idempotent.' }

    $profile = New-Profile 'already-hung' -withoutSample
    $archive = Join-Path $profile 'crash-diagnostics'
    $game.StandardInput.WriteLine('block')
    Expect $game 'blocked'
    $capture = Start-Capture $profile
    try {
        Expect $capture 'game-monitor-ready'
        Expect $capture 'hang-dump' 16000
        if (@(Get-ChildItem -LiteralPath $archive -Filter 'hang-*.dmp').Count -ne 1) {
            throw 'Expected one snapshot of the window that was already hung at startup.'
        }
        $game.StandardInput.WriteLine('resume')
        Expect $capture 'game-window-responsive'
    } finally { Stop-PrivateProcess $capture }

    $profile = New-Profile 'output-junction'
    $outside = Join-Path $OutputRoot 'untouched'
    $null = New-Item -ItemType Directory -Path $outside
    $null = New-Item -ItemType Junction -Path (Join-Path $profile 'crash-diagnostics') -Target $outside
    $capture = Start-Capture $profile
    try { Expect $capture 'storage-unavailable'; Expect $capture 'game-monitor-ready' }
    finally { Stop-PrivateProcess $capture }
    if (@(Get-ChildItem -LiteralPath $outside -Force).Count) { throw 'Archive writes escaped their profile.' }

    $profile = New-Profile 'quota'
    $archive = (New-Item -ItemType Directory -Path (Join-Path $profile 'crash-diagnostics')).FullName
    $partial = Join-Path $archive 'existing.partial'
    $used = [IO.File]::Open($partial, [IO.FileMode]::CreateNew)
    try { $used.SetLength(128MB - 1024) } finally { $used.Dispose() }
    $capture = Start-Capture $profile
    try {
        Expect $capture 'storage-unavailable'
        Expect $capture 'game-monitor-ready'
        Expect $capture 'game-window-responsive'
        $game.StandardInput.WriteLine('block')
        Expect $game 'blocked'
        Expect $capture 'storage-unavailable' 16000
        $game.StandardInput.WriteLine('resume')
    } finally { Stop-PrivateProcess $capture }
    if (@(Get-ChildItem -LiteralPath $archive -Filter '*.dmp').Count -or
        @(Get-ChildItem -LiteralPath $archive -Filter '*.partial').Count -ne 1 -or
        (Get-Item -LiteralPath $partial).Length -ne (128MB - 1024)) {
        throw 'Storage limit failed or existing files changed.'
    }
    Write-Host 'PASS: system DLL loading, crash copy, bounded hang dump, deduplication, output junction, quota and stop'
} finally {
    if (!$game.HasExited) { $game.StandardInput.WriteLine('quit') }
    Stop-PrivateProcess $game
}
