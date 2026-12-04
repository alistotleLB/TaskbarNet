# Builds into a work folder (never into the source folder, where a meter may be running) and runs the self-test,
# watching the foreground window about every 5 ms.
param([int]$Runs = 1, [string]$Project = (Split-Path $PSScriptRoot), [string]$Out = (Join-Path $env:TEMP 'TaskbarNet-tests\out'), [switch]$NoPackage, [switch]$NoBuild, [switch]$AllowOldNsis)
. (Join-Path $PSScriptRoot 'Foreground.ps1')
# Low priority, inherited by the build and the test copies: the person working on this PC always comes first.
[Diagnostics.Process]::GetCurrentProcess().PriorityClass = 'BelowNormal'
if (-not $NoBuild) {
    $build = @{ OutDir = $Out }
    if ($NoPackage) { $build.NoPackage = $true }
    if ($AllowOldNsis) { $build.AllowOldNsis = $true }   # local tests only, until NSIS 3.09+ is installed
    try { & (Join-Path $Project 'Build.ps1') @build } catch { "BUILD FAILED: $($_.Exception.Message)"; exit 1 }
}
$exe = Join-Path $Out 'TaskbarNet.exe'
"exe: $((Get-Item $exe).Length) bytes, version $((Get-Item $exe).VersionInfo.ProductVersion)"
Get-ChildItem (Join-Path $Out 'dist') -ErrorAction SilentlyContinue | ForEach-Object { "dist: $($_.Name) $($_.Length) bytes" }
Start-Fg
$codes = @()
for ($i = 0; $i -lt $Runs; $i++) {
    $p = Start-Process $exe -ArgumentList '--self-test', ('"' + (Join-Path $Out 'preview.png') + '"') -PassThru -WindowStyle Hidden
    $null = $p.Handle
    if (-not $p.WaitForExit(120000)) { $p.Kill(); $codes += 'TIMEOUT' } else { $codes += $p.ExitCode }
}
Stop-Fg @($Out)
"self-test exit codes: $($codes -join ', ')"
if ($global:FgBad -gt 0) { "FAILED: a test window came to the front"; exit 1 }
