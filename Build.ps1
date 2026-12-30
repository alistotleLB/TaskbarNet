# Builds everything from one command:
#   TaskbarNet.exe                  the app (in this folder, or in -OutDir)
#   dist\TaskbarNet-Setup.exe       the installer (needs NSIS; see Find-Makensis below)
#   dist\TaskbarNet-Portable.zip    the portable copy
#
#   -OutDir <folder>   put the app and dist\ somewhere else. Use it while the meter is running from this
#                      folder: Windows will not let a running program be replaced.
#   -NoPackage         build only the app (quick, while working on the code).
#   -TestId            a test build with its own identity ("TaskbarNetTest"), for trying a real install, update and
#                      uninstall beside the real app without touching it. Never publish a test build.
param([string]$OutDir = $PSScriptRoot, [switch]$NoPackage, [switch]$TestId, [switch]$AllowOldNsis)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$framework = Split-Path $compiler
$metadata = Join-Path $env:WINDIR 'System32/WinMetadata'
$source = Join-Path $PSScriptRoot 'TaskbarNet.cs'
$icon = Join-Path $PSScriptRoot 'TaskbarNet.ico'
$null = New-Item -ItemType Directory -Force $OutDir
$OutDir = (Resolve-Path -LiteralPath $OutDir).Path
$exe = Join-Path $OutDir 'TaskbarNet.exe'

# Every message is the app's own dialog (AppDialog), never a Windows message box. Stop the build if one comes back.
if (Select-String -LiteralPath $source -Pattern 'MessageBox\.Show' -Quiet) { throw 'TaskbarNet.cs uses a Windows message box. Use AppDialog.Show instead.' }
# The app never changes the permissions or the owner of any folder or file: it once protected whatever folder it
# was started from, which could lock a stranger's Downloads or Desktop. The installed copy lives in Program Files,
# which Windows protects by itself. Stop the build if such a call comes back.
# One exception, since 1.5.1: class PrivateFile limits the settings and data files that the app itself saved in the
# install folder to their own person and administrators. It works on files only, so folder calls are refused there too.
$code = [IO.File]::ReadAllText($source).Replace("`r`n", "`n")
$private = [regex]::Match($code, '(?ms)^public static class PrivateFile \{.*?^\}')
$anyCall = 'SetAccessControl|SetAccessRuleProtection|FileSystemAccessRule|DirectorySecurity|FileSecurity|icacls|takeown'
if ($code.Replace($(if ($private.Success) { $private.Value } else { "`0" }), '') -match $anyCall -or $private.Value -match 'Directory\.SetAccessControl|DirectorySecurity|icacls|takeown|SetOwner') { throw 'TaskbarNet.cs changes file or folder permissions outside class PrivateFile. The app must never do that (see docs\DEVELOPING.md, "Installed and portable").' }

# A running program cannot be replaced. Say so plainly instead of failing with a compiler error.
if (Test-Path -LiteralPath $exe) {
    try { $probe = [IO.File]::Open($exe, 'Open', 'ReadWrite', 'None'); $probe.Dispose() }
    catch { throw "TaskbarNet.exe in $OutDir is in use (the meter is running from there). Close it first, or build somewhere else: Build.ps1 -OutDir <folder>" }
}

function Compile {
    $arguments = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Xml.dll', '/r:System.Core.dll', '/r:System.Management.dll',
        ('/r:' + (Join-Path $framework 'WPF/PresentationFramework.dll')), ('/r:' + (Join-Path $framework 'WPF/PresentationCore.dll')),
        ('/r:' + (Join-Path $framework 'WPF/WindowsBase.dll')),
        # Windows' own record of data used per app (Windows.Networking) and the names of Store apps (Windows.Management).
        ('/r:' + (Join-Path $framework 'System.Runtime.dll')), ('/r:' + (Join-Path $framework 'System.Runtime.InteropServices.WindowsRuntime.dll')),
        ('/r:' + (Join-Path $metadata 'Windows.Foundation.winmd')), ('/r:' + (Join-Path $metadata 'Windows.Networking.winmd')), ('/r:' + (Join-Path $metadata 'Windows.ApplicationModel.winmd')), ('/r:' + (Join-Path $metadata 'Windows.Management.winmd')),
        ('/win32manifest:' + (Join-Path $PSScriptRoot 'app.manifest')),
        # What's new is read from CHANGELOG.md, the one source, carried inside the app.
        ('/resource:' + (Join-Path $PSScriptRoot 'CHANGELOG.md') + ',CHANGELOG.md'))
    if ($TestId) { $arguments += '/define:TESTID' }
    if (Test-Path -LiteralPath $icon) { $arguments += '/win32icon:' + $icon }
    $arguments += '/out:' + $exe
    $arguments += $source
    & $compiler $arguments
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed. (If the error names TaskbarNet.ico, delete that file and build again: the build redraws it.)' }
}

# Runs the fresh build with a switch that only writes files (no window opens) and waits for it.
function Invoke-App([string[]]$Arguments, [string]$What) {
    $run = Start-Process -FilePath $exe -ArgumentList $Arguments -PassThru -WindowStyle Hidden
    $null = $run.Handle   # keeps the exit code readable after the process ends
    if (-not $run.WaitForExit(30000)) { try { $run.Kill() } catch { }; throw "The build could not $What (it did not finish in 30 seconds)." }
    if ($run.ExitCode -ne 0) { throw "The build could not $What." }
}

Compile

# The icon is drawn by the app's own code (AppIcon in TaskbarNet.cs). Ask the fresh build for it (no window opens);
# if the drawing changed, or the icon file is missing, save the new file and build once more so the app carries it.
$fresh = Join-Path ([IO.Path]::GetTempPath()) ('TaskbarNet-icon-' + $PID + '.ico')
try {
    Invoke-App @('--make-icon', ('"' + $fresh + '"')) 'draw its icon'
    if (-not (Test-Path -LiteralPath $fresh)) { throw 'The build could not draw its icon (--make-icon wrote nothing).' }
    if (-not (Test-Path -LiteralPath $icon) -or (Get-FileHash -LiteralPath $fresh).Hash -ne (Get-FileHash -LiteralPath $icon).Hash) {
        Copy-Item -LiteralPath $fresh -Destination $icon -Force
        Compile
        Write-Host 'Icon redrawn: TaskbarNet.ico updated and built in.'
    }
} finally {
    if (Test-Path -LiteralPath $fresh) { Remove-Item -LiteralPath $fresh -Force }
}
Write-Host "Built $exe"
if ($NoPackage) { return }

# ---- The two downloads: the installer and the portable copy -------------------------------------------------
# Their file names carry no version number, so the README can always link to releases/latest/download/<name>,
# and the app can work out where a version's installer is from its tag alone.
$version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
$dist = Join-Path $OutDir 'dist'
$null = New-Item -ItemType Directory -Force $dist

# Portable copy: the same TaskbarNet.exe in a zip, with the licence and a note. Where the app runs from decides how
# it behaves (see class Install): outside the installer's folder it is "portable" and does not update itself.
$stage = Join-Path ([IO.Path]::GetTempPath()) ('TaskbarNet-portable-' + $PID)
$zip = Join-Path $dist 'TaskbarNet-Portable.zip'
try {
    $null = New-Item -ItemType Directory -Force $stage
    Copy-Item -LiteralPath $exe -Destination $stage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination (Join-Path $stage 'LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'installer\Portable - read me.txt') -Destination $stage
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
Write-Host "Built $zip"

# Installer: NSIS (makensis). An installed NSIS is used first; otherwise the copy that electron-builder keeps for
# Ali's Electron apps. Without NSIS the app and the portable copy are still built, and the build says what is missing.
function Find-Makensis {
    $onPath = Get-Command makensis.exe -ErrorAction SilentlyContinue
    $places = @()
    if ($onPath) { $places += $onPath.Source }
    $places += (Join-Path ${env:ProgramFiles(x86)} 'NSIS\Bin\makensis.exe'), (Join-Path $env:ProgramFiles 'NSIS\Bin\makensis.exe')
    $cache = Join-Path $env:LOCALAPPDATA 'electron-builder\Cache'
    if (Test-Path -LiteralPath $cache) { $places += @(Get-ChildItem -Path (Join-Path $cache 'nsis-*\*\Bin\makensis.exe') -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | ForEach-Object FullName) }
    # The newest NSIS found wins: older ones have known holes when the installer runs as administrator.
    $found = foreach ($place in $places) { if ($place -and (Test-Path -LiteralPath $place)) { [pscustomobject]@{ Path = $place; Version = (Get-NsisVersion $place) } } }
    $best = $found | Sort-Object Version -Descending | Select-Object -First 1
    if ($best) { return $best.Path }
    return $null
}
function Get-NsisVersion([string]$Path) {
    $text = (& $Path /VERSION 2>$null | Select-Object -First 1)
    if ("$text" -match '(\d+)\.(\d+)') { return [version]"$($Matches[1]).$($Matches[2])" }
    return [version]'0.0'
}
$makensis = Find-Makensis
$setup = Join-Path $dist 'TaskbarNet-Setup.exe'
if (-not $makensis) {
    if (Test-Path -LiteralPath $setup) { Remove-Item -LiteralPath $setup -Force }   # never leave an old installer beside a new app
    Write-Warning 'The installer was NOT built: NSIS (makensis.exe) was not found. Install it (winget install NSIS.NSIS) and build again.'
    return
}
# NSIS before 3.09 leaves the uninstaller's temporary folder open to other programs while it runs as administrator
# (CVE-2023-37378). Never build an installer for people with it. -AllowOldNsis is for local tests only: never publish such a build.
$nsisVersion = Get-NsisVersion $makensis
if ($nsisVersion -lt [version]'3.9') {
    if (-not $AllowOldNsis -and -not $TestId) {   # a test build is never published
        if (Test-Path -LiteralPath $setup) { Remove-Item -LiteralPath $setup -Force }
        throw "NSIS $nsisVersion is too old to build the installer safely (3.09 or newer is needed). Install the current NSIS: winget install NSIS.NSIS"
    }
    Write-Warning "Built with NSIS $nsisVersion, which is too old for a release. This installer is for local tests only."
}
# The installer's pictures are drawn by the app's own code, like the icon, so they always match it.
$art = Join-Path ([IO.Path]::GetTempPath()) ('TaskbarNet-art-' + $PID)
try {
    $null = New-Item -ItemType Directory -Force $art
    Invoke-App @('--make-installer-art', ('"' + $art + '"')) 'draw the installer pictures'
    $nsisHome = Split-Path (Split-Path $makensis)
    if (Test-Path -LiteralPath (Join-Path $nsisHome 'Include\MUI2.nsh')) { $env:NSISDIR = $nsisHome }
    $defines = @('/V2', '/INPUTCHARSET', 'UTF8', "/DVERSION=$version", "/DEXE=$exe", "/DROOT=$PSScriptRoot", "/DART=$art", "/DOUTFILE=$setup")
    if ($TestId) { $defines += '/DTESTID' }
    $log = & $makensis @defines (Join-Path $PSScriptRoot 'installer\TaskbarNet.nsi')
    if ($LASTEXITCODE -ne 0) { $log | ForEach-Object { Write-Host $_ }; throw 'The installer could not be built (makensis failed; its messages are above).' }
    $log | Where-Object { $_ -match 'warning' } | ForEach-Object { Write-Warning "makensis: $_" }
} finally {
    if (Test-Path -LiteralPath $art) { Remove-Item -LiteralPath $art -Recurse -Force }
}
Write-Host "Built $setup  (version $version, with $makensis)"
if ($TestId) { Write-Warning 'This is a TEST build (identity TaskbarNetTest). Never publish it.' }
