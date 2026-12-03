# Installs the TaskbarNet build from this (development) folder into its permanent, protected folder,
# then restarts the meter. Asks Windows for administrator permission once.
# The development folder is the only place the source lives; the install folder holds just the app.
param([string]$Destination = 'C:\Portable Program Files\TaskbarNet')
$ErrorActionPreference = 'Stop'
$source = $PSScriptRoot
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Destination', "`"$Destination`"")
    exit
}
Start-Transcript (Join-Path $source 'install.log') -Force | Out-Null
try {
    if ((Resolve-Path $source).Path.TrimEnd('\') -eq [IO.Path]::GetFullPath($Destination).TrimEnd('\')) { throw 'Run Install from the development folder, not the install folder.' }
    New-Item -ItemType Directory -Force $Destination | Out-Null
    $exe = Join-Path $Destination 'TaskbarNet.exe'

    Write-Host "Step 1: closing the running meter"
    # 1. Close the running meter: its own exit message, then the startup task, then by force.
    if (Test-Path $exe) { Start-Process $exe -ArgumentList '--exit' -Wait }
    & schtasks.exe /End /TN TaskbarNet 2>$null | Out-Null
    Get-Process TaskbarNet -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
    Start-Sleep -Seconds 1

    Write-Host "Step 2: tidying old development files"
    # 2. Old development files left in the install folder move to a dated subfolder (nothing is deleted).
    $devFiles = 'TaskbarNet.cs', 'Build.ps1', 'Build-and-Test.bat', 'Build-and-Test-quiet.bat', 'app.manifest', 'preview.png', 'lag.log', 'build-test.log', 'PROJECT.md', 'Install.ps1', 'Install.bat'
    $old = Join-Path $Destination ('old-dev-files_' + (Get-Date -Format 'yyyy-MM-dd'))
    foreach ($name in $devFiles) {
        $path = Join-Path $Destination $name
        if (Test-Path $path) { New-Item -ItemType Directory -Force $old | Out-Null; Move-Item $path $old -Force }
    }

    Write-Host "Step 3: copying the app"
    # 3. Copy the app.
    Copy-Item (Join-Path $source 'TaskbarNet.exe'), (Join-Path $source 'README.md') $Destination -Force

    Write-Host "Step 4: protecting the folder"
    # 4. Protect the folder: Administrators and SYSTEM may change it, users may read and run it.
    #    OWNER RIGHTS (S-1-3-4) stops the folder's owner from quietly rewriting these permissions.
    & icacls.exe $Destination /setowner '*S-1-5-32-544' /T /C /Q | Out-Null
    & icacls.exe $Destination /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' '*S-1-3-4:(OI)(CI)RX' /C /Q | Out-Null
    & icacls.exe (Join-Path $Destination '*') /reset /T /C /Q | Out-Null

    Write-Host "Step 5: restarting the meter"
    # 5. Restart: through the administrator startup task when it exists, otherwise as a normal (non-administrator) program.
    & schtasks.exe /Query /TN TaskbarNet 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) { & schtasks.exe /Run /TN TaskbarNet | Out-Null } else { Start-Process explorer.exe "`"$exe`"" }
    Start-Sleep -Seconds 3
    $version = (Get-Item $exe).VersionInfo.ProductVersion
    $running = @(Get-Process TaskbarNet -ErrorAction SilentlyContinue).Count
    Write-Host "Installed TaskbarNet $version to $Destination. Meters running: $running"
} catch {
    Write-Host "INSTALL FAILED: $($_.Exception.Message)"
} finally {
    Stop-Transcript | Out-Null
}
