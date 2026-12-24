# Builds into a work folder (never into the source folder, where a meter may be running) and runs the self-test,
# watching the foreground window about every 5 ms. Ends with 1 if anything is wrong: a self-test that fails or does not end,
# a test window in front, an installer that is missing, a test build or another version, or a graphics card that is not found.
param([ValidateRange(1, 99)][int]$Runs = 1, [string]$Project = (Split-Path $PSScriptRoot), [string]$Out = (Join-Path $env:TEMP 'TaskbarNet-tests\out'), [switch]$NoPackage, [switch]$NoBuild, [switch]$AllowOldNsis)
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
$wrong = @()
if (-not $NoPackage -and -not $NoBuild) {   # only a package built just now says something about this source
    $setup = Get-Item (Join-Path $Out 'dist\TaskbarNet-Setup.exe') -ErrorAction SilentlyContinue
    if (-not $setup) { $wrong += 'the installer was not built (without NSIS, use -NoPackage)' }
    else {
        if ($setup.VersionInfo.ProductVersion.Trim() -ne (Get-Item $exe).VersionInfo.ProductVersion.Trim()) { $wrong += "the installer says version $($setup.VersionInfo.ProductVersion)" }
        if ("$($setup.VersionInfo.Comments)" -match 'Test build') { $wrong += 'the installer is a TEST build: it would not install for anyone' }
    }
    if (-not (Test-Path (Join-Path $Out 'dist\TaskbarNet-Portable.zip'))) { $wrong += 'the portable zip was not built' }
}
Start-Fg
$codes = @()
for ($i = 0; $i -lt $Runs; $i++) {
    $p = Start-Process $exe -ArgumentList '--self-test', ('"' + (Join-Path $Out 'preview.png') + '"') -PassThru -WindowStyle Hidden
    $null = $p.Handle
    if (-not $p.WaitForExit(240000)) { $p.Kill(); $codes += 'TIMEOUT' } else { $codes += $p.ExitCode }
}
# The self-test checks every graphics card the app finds, so finding none would pass. Windows' own device list says whether there is one.
$cards = @(Get-CimInstance Win32_VideoController -ErrorAction SilentlyContinue | Where-Object { $_.PNPDeviceID -like 'PCI\*' -and $_.ConfigManagerErrorCode -eq 0 })
$probe = Join-Path $Out 'vram-probe.txt'
if (Test-Path $probe) { Remove-Item $probe -Force }
$p = Start-Process $exe -ArgumentList '--vram-probe', ('"' + $probe + '"') -PassThru -WindowStyle Hidden
$null = $p.Handle
if (-not $p.WaitForExit(60000)) { $p.Kill() }
$found = if (Test-Path $probe) { @(Get-Content $probe | Where-Object { $_ -match '\| vendor 0x' }).Count } else { 0 }
if (Test-Path $probe) { Remove-Item $probe -Force }   # it names the apps that are running
"graphics cards: Windows lists $($cards.Count), the app finds $found"
if ($cards.Count -gt 0 -and $found -eq 0) { $wrong += 'the app finds no graphics card on a PC that has one' }
Stop-Fg @($Out)
"self-test exit codes: $($codes -join ', ')"
if (@($codes | Where-Object { "$_" -ne '0' }).Count -gt 0) { $wrong += 'the self-test did not pass' }
if ($global:FgBad -gt 0) { $wrong += 'a test window came to the front' }
if ($wrong.Count -gt 0) { $wrong | ForEach-Object { "FAILED: $_" }; exit 1 }
'RESULT: passed'
