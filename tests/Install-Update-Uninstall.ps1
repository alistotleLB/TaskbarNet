# A real install, update and uninstall of a TEST build (identity TaskbarNetTest), in a work folder, with nothing on
# screen and the foreground window watched about every 5 ms. Never touches a real TaskbarNet on this PC: its running
# copy, its startup task, its Run entry, its registry record or its folders. -AlsoUntouched names more folders to check.
param([string]$Project = (Split-Path $PSScriptRoot), [string]$Work = (Join-Path $env:TEMP 'TaskbarNet-tests\live'), [string[]]$AlsoUntouched = @(), [switch]$NoBuild)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Foreground.ps1')
. (Join-Path $PSScriptRoot 'Work-Folder.ps1')
Assert-TestFolder $Work
Enter-TestTurn
$S = $Work
$pf = Join-Path $S 'pf'                       # stands in for Program Files
$home1 = Join-Path $pf 'TaskbarNetTest'       # where the test copy is installed
$exe = Join-Path $home1 'TaskbarNet.exe'
$log = Join-Path $S 'log.txt'
$testKey = 'HKCU:\Software\TaskbarNetTest'
$uninstKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarNetTest'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$roaming = Join-Path $env:APPDATA 'TaskbarNetTest'
$local = Join-Path $env:LOCALAPPDATA 'TaskbarNetTest'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'TaskbarNet (test build).lnk'
$port = 47811
$results = New-Object System.Collections.Generic.List[string]
$script:failed = 0
function Check([string]$What, [bool]$Ok, [string]$Detail = '') { if (-not $Ok) { $script:failed++ }; $results.Add(('{0}  {1}{2}' -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $What, $(if ($Detail) { "  [$Detail]" } else { '' }))) }
function Wait-Until([scriptblock]$Test, [int]$Seconds) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $Seconds) { if (& $Test) { return $true }; Start-Sleep -Milliseconds 200 }; return [bool](& $Test) }
function LogText { if (Test-Path $log) { Get-Content $log -Raw -Encoding UTF8 } else { '' } }
function TestMeters { @(Get-Process TaskbarNet -ErrorAction SilentlyContinue | Where-Object { $path = $_.Path; $path -and $path.StartsWith($S, [StringComparison]::OrdinalIgnoreCase) }) }
function Run-Hidden([string]$File, [string]$Arguments, [int]$Seconds = 60) {
    $p = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru -WindowStyle Hidden; $null = $p.Handle
    if (-not $p.WaitForExit($Seconds * 1000)) { try { $p.Kill() } catch { }; return 'TIMEOUT' }
    return $p.ExitCode
}
# What belongs to the real TaskbarNet, to prove afterwards that none of it changed.
function Real-State {
    # Every real sign-in task: "TaskbarNet" from before 1.3.1 and "TaskbarNet (name)" since. Asked through cmd, so a
    # "not found" answer is not turned into an error by PowerShell.
    $names = @(cmd /c 'schtasks.exe /Query /FO CSV /NH 2>nul' | ForEach-Object { ($_ -split '","')[0].Trim('"').TrimStart([char]92) } | Where-Object { $_ -eq 'TaskbarNet' -or $_ -like 'TaskbarNet (*)' } | Sort-Object -Unique)
    $task = ($names | ForEach-Object { "$_`n" + ((cmd /c "schtasks.exe /Query /TN `"$_`" /XML 2>nul") -join "`n") }) -join "`n"
    # A running meter saves its own settings and daily record there every few minutes: those files count by name only.
    $folder = (@('C:\Program Files\TaskbarNet') + $AlsoUntouched | ForEach-Object { Get-ChildItem $_ -Recurse -Force -ErrorAction SilentlyContinue } | ForEach-Object { if ($_.Name -match '^(settings|data-use).*\.xml$') { $_.FullName } elseif ($_.Name -notmatch '^(settings|data-use).*\.tmp$') { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" } }) -join "`n"
    # Every meter except test copies: this script's own, and those of the other test scripts when they run side by side.
    $tests = Join-Path $env:TEMP 'TaskbarNet-tests'
    $meters = @(Get-Process TaskbarNet -ErrorAction SilentlyContinue | Where-Object { $path = $_.Path; -not ($path -and ($path.StartsWith($S, [StringComparison]::OrdinalIgnoreCase) -or $path.StartsWith($tests, [StringComparison]::OrdinalIgnoreCase))) })   # the path is read once: a test copy may end in between
    # A program that is just ending shows no path either, so a test copy could pass for a real meter: look again a moment later.
    if ($meters | Where-Object { -not $_.Path }) { Start-Sleep -Seconds 2; $meters = @($meters | Where-Object { Get-Process -Id $_.Id -ErrorAction SilentlyContinue }) }
    $meters = ($meters | ForEach-Object { "$($_.Id)|$($_.StartTime.Ticks)" }) -join ','
    $run = (Get-ItemProperty $runKey -ErrorAction SilentlyContinue).TaskbarNet
    $hklm = Test-Path 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\TaskbarNet'
    $settings = (Get-ChildItem (Join-Path $env:APPDATA 'TaskbarNet') -Force -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Name)|$($_.Length)" }) -join ','
    [ordered]@{ task = $task; folder = $folder; meters = $meters; run = "$run"; hklm = "$hklm"; roamingFiles = $settings; realProgramFiles = "$(Test-Path 'C:\Program Files\TaskbarNet')" }
}

$before = Real-State
$feed = $null
try {
    # ---- 0. Two test builds: an older one (1.1.9) and the current source -------------------------------------
    if (-not $NoBuild) {
        Use-TestFolder $S -Clear
        $null = New-Item -ItemType Directory -Force (Join-Path $S 'src-old\installer')
        foreach ($f in 'TaskbarNet.cs', 'app.manifest', 'TaskbarNet.ico', 'CHANGELOG.md', 'LICENSE', 'Build.ps1') { Copy-Item (Join-Path $Project $f) (Join-Path $S 'src-old') }
        Copy-Item (Join-Path $Project 'installer\*') (Join-Path $S 'src-old\installer')
        $utf8 = New-Object Text.UTF8Encoding($false)
        $cs = [IO.File]::ReadAllText((Join-Path $S 'src-old\TaskbarNet.cs'), $utf8)
        $current = [regex]::Match($cs, 'public const string Version = "([0-9.]+)"').Groups[1].Value
        # The older copy's --exit finds no meter, as 1.3.2 when Windows had lifted the meter into the Start menu's layer.
        $blind = 'List<IntPtr> meters = Native.Meters();'
        if (-not $cs.Contains($blind)) { throw 'the older test copy could not be given the old --exit' }
        [IO.File]::WriteAllText((Join-Path $S 'src-old\TaskbarNet.cs'), $cs.Replace('public const string Version = "' + $current + '"', 'public const string Version = "1.1.9"').Replace($blind, 'List<IntPtr> meters = new List<IntPtr>();'), $utf8)
        $mf = [IO.File]::ReadAllText((Join-Path $S 'src-old\app.manifest'), $utf8)
        [IO.File]::WriteAllText((Join-Path $S 'src-old\app.manifest'), $mf.Replace($current + '.0', '1.1.9.0'), $utf8)
        & (Join-Path $S 'src-old\Build.ps1') -OutDir (Join-Path $S 'old') -TestId 3>$null | Out-Null
        & (Join-Path $Project 'Build.ps1') -OutDir (Join-Path $S 'new') -TestId 3>$null | Out-Null
    }
    $oldSetup = Join-Path $S 'old\dist\TaskbarNet-Setup.exe'; $newSetup = Join-Path $S 'new\dist\TaskbarNet-Setup.exe'
    # A real installer would ask Windows for permission and work on the real app: never run one here (-NoBuild takes what is there).
    foreach ($setup in $oldSetup, $newSetup) { if ((Get-Item -LiteralPath $setup).VersionInfo.Comments -notlike 'Test build*') { throw "Not a test installer: $setup" } }
    $newVersion = (Get-Item (Join-Path $S 'new\TaskbarNet.exe')).VersionInfo.ProductVersion
    Check 'two test builds exist (old 1.1.9, new from the source)' ((Get-Item $oldSetup).VersionInfo.ProductVersion -eq '1.1.9' -and (Get-Item $newSetup).VersionInfo.ProductVersion -eq $newVersion -and $newVersion -ne '1.1.9') "old $((Get-Item $oldSetup).VersionInfo.ProductVersion), new $newVersion"
    foreach ($leftover in $home1, $roaming, $local, $log) { if (Test-Path $leftover) { Remove-Item $leftover -Recurse -Force } }

    # ---- Test switches (read only by a test build) and a local stand-in for GitHub -----------------------------
    $null = New-Item $testKey -Force
    Set-ItemProperty $testKey Root $pf; Set-ItemProperty $testKey Log $log
    Set-ItemProperty $testKey Feed "http://127.0.0.1:$port/"; Set-ItemProperty $testKey AutoUpdate '1'
    # What's new must list every version after the old copy's, newest first: read here from CHANGELOG.md in another way than the app does.
    $sections = [regex]::Split([IO.File]::ReadAllText((Join-Path $Project 'CHANGELOG.md')), '(?m)^## ') | Select-Object -Skip 1
    $expected = @($sections | ForEach-Object { [pscustomobject]@{ version = ($_ -split '\s')[0]; own = @([regex]::Matches($_, '(?m)^- (?!General performance)')).Count } } | Where-Object { [version]$_.version -gt [version]'1.1.9' -and [version]$_.version -le [version]$newVersion } | Sort-Object { [version]$_.version } -Descending)
    $state = [hashtable]::Synchronized(@{ tag = "v$newVersion"; changes = (Join-Path $Project 'CHANGELOG.md'); setup = $newSetup; stop = $false; hits = 0 })
    $feed = [PowerShell]::Create()
    $null = $feed.AddScript({
        param($port, $state)
        $listener = New-Object Net.HttpListener; $listener.Prefixes.Add("http://127.0.0.1:$port/"); $listener.Start()
        while (-not $state.stop) {
            $pending = $listener.BeginGetContext($null, $null)
            while (-not $pending.AsyncWaitHandle.WaitOne(200)) { if ($state.stop) { $listener.Stop(); return } }
            $context = $listener.EndGetContext($pending); $state.hits++
            try {
                if ($context.Request.Url.AbsolutePath -eq '/latest.json') {
                    $bytes = [Text.Encoding]::UTF8.GetBytes('{ "tag_name": "' + $state.tag + '", "body": "- Test: the update arrived by itself.\n- Second: another line." }')
                    $context.Response.ContentLength64 = $bytes.Length; $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
                } elseif ($context.Request.Url.AbsolutePath -eq '/CHANGELOG.md') {
                    $bytes = [IO.File]::ReadAllBytes($state.changes); $context.Response.ContentLength64 = $bytes.Length; $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
                } elseif ($context.Request.Url.AbsolutePath -eq '/TaskbarNet-Setup.exe') {
                    $bytes = [IO.File]::ReadAllBytes($state.setup); $context.Response.ContentLength64 = $bytes.Length
                    for ($at = 0; $at -lt $bytes.Length; $at += 8192) {   # slowly, so the percentage can be seen counting up
                        $context.Response.OutputStream.Write($bytes, $at, [Math]::Min(8192, $bytes.Length - $at)); $context.Response.OutputStream.Flush(); Start-Sleep -Milliseconds 40
                    }
                } else { $context.Response.StatusCode = 404 }
            } catch { } finally { try { $context.Response.Close() } catch { } }
        }
        $listener.Stop()
    }).AddArgument($port).AddArgument($state)
    $feedRun = $feed.BeginInvoke()

    Start-Fg

    # ---- 1. Install (old version), with a startup entry and settings left by a copy "somewhere else" -------------
    $elsewhere = Join-Path $S 'elsewhere'; $null = New-Item -ItemType Directory -Force $elsewhere
    [IO.File]::WriteAllText((Join-Path $elsewhere 'settings.xml'), '<?xml version="1.0"?><Settings><Interval>2000</Interval></Settings>')
    Set-ItemProperty $runKey TaskbarNetTest ('"' + (Join-Path $elsewhere 'TaskbarNet.exe') + '"')
    $code = Run-Hidden $oldSetup "/S /D=$home1"
    Check 'install: the installer ran without windows and ended with 0' ($code -eq 0) "exit $code"
    Check 'install: app, licence and uninstaller are in their own folder' ((Test-Path $exe) -and (Test-Path (Join-Path $home1 'LICENSE.txt')) -and (Test-Path (Join-Path $home1 'Uninstall.exe')) -and (Get-Item $exe).VersionInfo.ProductVersion -eq '1.1.9')
    $record = Get-ItemProperty $uninstKey -ErrorAction SilentlyContinue
    Check 'install: Windows has the record (name, version, place, uninstaller)' ($record -and $record.InstallLocation -eq $home1 -and $record.DisplayVersion -eq '1.1.9' -and $record.DisplayName -like 'TaskbarNet*' -and $record.UninstallString -like '*Uninstall.exe*' -and $record.Publisher -eq 'Ali Chehade Farhat')
    Check 'install: Start menu shortcut' (Test-Path $shortcut)
    Check 'install: did not start the app by itself (silent, not an update)' ((TestMeters).Count -eq 0)
    Check 'install: Start with Windows of the copy elsewhere now starts the installed copy' ((Get-ItemProperty $runKey).TaskbarNetTest -eq ('"' + $exe + '"')) "$((Get-ItemProperty $runKey).TaskbarNetTest)"
    # Since 1.3.1 into this person's own file in the install folder (settings-<account id>.xml), written afresh, not copied.
    $moved = @(Get-ChildItem $home1 -Filter 'settings-S-1-*.xml' -ErrorAction SilentlyContinue)
    Check 'install: that copy''s settings came along (into the install folder, not the user folder)' ($moved.Count -eq 1 -and (Get-Content $moved[0].FullName -Raw) -match '<Interval>2000</Interval>' -and (Get-Content $moved[0].FullName -Raw) -match '<Version>2</Version>' -and -not (Test-Path (Join-Path $home1 'settings.xml')) -and -not (Test-Path (Join-Path $roaming 'settings.xml')))

    # ---- 2. Start it; it finds the newer version, downloads it, and restarts into it -----------------------------
    Start-Process $exe
    Check 'run: the installed 1.1.9 starts' (Wait-Until { (LogText) -match '1\.1\.9 start: installed=True' } 15)
    Check 'run: it knows it is installed, updates itself, and keeps settings in the user folder' ((LogText) -match ('1\.1\.9 start: installed=True admin=False selfUpdating=True settings=' + [regex]::Escape((Join-Path $roaming 'settings.xml')) + ' existed=True interval=2000'))
    Check 'run: What''s new shown once for settings that came from an older copy' (Wait-Until { (LogText) -match '1\.1\.9 dialog: What''s new in TaskbarNet 1\.1\.9' } 10)
    Check 'update: download starts by itself (about 20 s after start)' (Wait-Until { (LogText) -match 'update: Downloading' } 40)
    Check 'update: ready, and "Restart to update" pressed (by the test switch)' (Wait-Until { (LogText) -match 'restart to update: installer started' } 30)
    $percents = @([regex]::Matches((LogText), 'update: Downloading (\d+)%') | ForEach-Object { [int]$_.Groups[1].Value })
    Check 'update: the percentage counted up in steps' ($percents.Count -ge 5 -and ($percents | Sort-Object) -join ',' -eq ($percents -join ',')) "$($percents.Count) steps: $($percents -join ' ')"
    Check 'update: the status line said so in words' ((LogText) -match ('Downloading version ' + [regex]::Escape($newVersion) + '. \d+%') -and (LogText) -match ('Version ' + [regex]::Escape($newVersion) + ' is ready to install\.'))
    Check 'update: What''s new before updating has every version since 1.1.9, from the new version''s CHANGELOG.md' ($expected.Count -ge 5 -and (LogText) -match ('1\.1\.9 update: Ready .* news: ' + [regex]::Escape($expected.version -join ' ') + '\r?\n')) "$($expected.version -join ' ')"
    $restarted = Wait-Until { (LogText) -match ([regex]::Escape($newVersion) + ' start: installed=True') } 40
    Check 'update: the new version started again by itself' $restarted
    if (-not $restarted) { $results.Add('  processes at that moment: ' + ((Get-CimInstance Win32_Process | Where-Object { $_.Name -like 'TaskbarNet*' -or $_.Name -like 'Un_*' -or $_.Name -eq 'schtasks.exe' } | ForEach-Object { "[$($_.ProcessId) parent $($_.ParentProcessId) $($_.CreationDate.ToString('HH:mm:ss')) $($_.CommandLine)]" }) -join ' ')) }
    Check 'update: the installed file is the new version' ((Get-Item $exe).VersionInfo.ProductVersion -eq $newVersion) "$((Get-Item $exe).VersionInfo.ProductVersion)"
    Check 'update: exactly one test meter runs, from the install folder' (((TestMeters).Count -eq 1) -and (TestMeters)[0].Path -eq $exe) "$((TestMeters | ForEach-Object Path) -join ', ')"
    Check 'update: What''s new shown once after updating' (Wait-Until { (LogText) -match ([regex]::Escape($newVersion) + ' dialog: What''s new in TaskbarNet ' + [regex]::Escape($newVersion)) } 10)
    Check 'update: that What''s new lists every version since 1.1.9' ((LogText) -match ('dialog: What''s new in TaskbarNet ' + [regex]::Escape($newVersion + ' | ' + (($expected | Where-Object own | ForEach-Object { "TaskbarNet $($_.version)" }) -join ', ')) + '\r?\n'))
    Check 'update: the version it came from is remembered, for About' ((Get-Content (Join-Path $roaming 'settings.xml') -Raw) -match '<NewsFrom>1\.1\.9</NewsFrom>')
    Check 'update: the record says the new version' ((Get-ItemProperty $uninstKey).DisplayVersion -eq $newVersion)
    Check 'update: the new version checks again and is up to date' (Wait-Until { (LogText) -match ([regex]::Escape($newVersion) + ' update: Current') } 40)
    Check 'tour: not shown for settings that came from an older copy, nor after the update' (-not ((LogText) -match 'tour: start'))
    Check 'no unexpected error was recorded in the install folder (errors.log)' (-not (Test-Path (Join-Path $home1 'errors.log')))
    Check 'update: the downloaded installer was tidied away' (Wait-Until { @(Get-ChildItem (Join-Path $local 'update') -ErrorAction SilentlyContinue).Count -eq 0 } 5) "$((Get-ChildItem (Join-Path $local 'update') -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', ')"

    # ---- 3. A portable copy (from the zip): says so, and does not update itself ----------------------------------
    $null = Run-Hidden $exe '--exit' 20
    Check 'exit: --exit closes the installed test meter' (Wait-Until { (TestMeters).Count -eq 0 } 10)
    $portable = Join-Path $S 'portable'; if (Test-Path $portable) { Remove-Item $portable -Recurse -Force }
    Expand-Archive (Join-Path $S 'new\dist\TaskbarNet-Portable.zip') $portable
    Check 'portable: the zip holds the app, the licence and the note' ((@(Get-ChildItem $portable).Count -eq 3) -and (Test-Path (Join-Path $portable 'TaskbarNet.exe')) -and (Test-Path (Join-Path $portable 'Portable - read me.txt')) -and (Get-FileHash (Join-Path $portable 'TaskbarNet.exe')).Hash -eq (Get-FileHash (Join-Path $S 'new\TaskbarNet.exe')).Hash)
    $state.tag = 'v9.9.9'
    # A PC that never had TaskbarNet: no settings anywhere (the installed copy's are in the test's own user folder), so the tour is due.
    Remove-Item (Join-Path $roaming 'settings.xml') -Force -ErrorAction SilentlyContinue
    $mark = (LogText).Length
    Start-Process (Join-Path $portable 'TaskbarNet.exe')
    Check 'portable: starts as not installed, not self-updating, settings beside it' (Wait-Until { (LogText).Substring($mark) -match ('start: installed=False admin=False selfUpdating=False settings=' + [regex]::Escape((Join-Path $portable 'settings.xml')) + ' existed=False') } 15)
    # Started again at once (as two startup entries would at sign-in): the second copy leaves quietly.
    Start-Process (Join-Path $portable 'TaskbarNet.exe')
    Check 'second copy in the first seconds: leaves without a message' ((Wait-Until { ((LogText).Substring($mark) -split 'another copy is already running').Count -eq 2 } 10) -and -not ((LogText).Substring($mark) -match 'dialog: TaskbarNet is already running'))
    Check 'tour: a fresh copy shows the first-run tour once, without What''s new' ((Wait-Until { (LogText).Substring($mark) -match 'tour: start' } 15) -and -not ((LogText).Substring($mark) -match 'dialog: What''s new'))
    Check 'portable: told about the newer version' (Wait-Until { (LogText).Substring($mark) -match 'update: Available 0% \| Version 9\.9\.9 is available\.' } 40)
    Check 'portable: a CHANGELOG.md that does not name the new version is not used; the release text is' ((LogText).Substring($mark) -match 'update: Available .* news: 9\.9\.9\r?\n')
    Start-Sleep -Seconds 2
    Check 'portable: downloaded nothing and did not restart' (-not ((LogText).Substring($mark) -match 'Downloading|restart to update') -and -not (Test-Path (Join-Path $local 'update\*')))
    # Started again by hand later: the second copy says where the first one is, and leaves.
    Start-Process (Join-Path $portable 'TaskbarNet.exe')
    Check 'second copy started by hand: says TaskbarNet is already running' (Wait-Until { (LogText).Substring($mark) -match 'dialog: TaskbarNet is already running' } 10)
    Check 'second copy: still exactly one test meter' (Wait-Until { (TestMeters).Count -eq 1 } 10) "$((TestMeters).Count)"
    Check 'tour: shown only once' ([regex]::Matches((LogText).Substring($mark), 'tour: start').Count -eq 1)
    $null = Run-Hidden (Join-Path $portable 'TaskbarNet.exe') '--exit' 20
    Check 'portable: closes' (Wait-Until { (TestMeters).Count -eq 0 } 10)

    # ---- 3b. Installing by hand over a running older copy whose own --exit cannot find it --------------------------
    $state.tag = 'v1.1.9'   # nothing newer, so that copy does not update by itself
    $code = Run-Hidden $oldSetup "/S /D=$home1"
    $mark = (LogText).Length
    Start-Process $exe
    $null = Wait-Until { (LogText).Substring($mark) -match '1\.1\.9 start: installed=True' } 15
    Start-Sleep -Seconds 2
    $null = Run-Hidden $exe '--exit' 20
    Start-Sleep -Seconds 1
    Check 'over an older copy: that copy runs and its own --exit does not find it' ($code -eq 0 -and (TestMeters).Count -eq 1) "exit $code, $((TestMeters).Count) running"
    $code = Run-Hidden $newSetup "/S /D=$home1"
    Check 'over an older copy: the new installer closes it and installs' ($code -eq 0 -and (TestMeters).Count -eq 0 -and (Get-Item $exe).VersionInfo.ProductVersion -eq $newVersion) "exit $code, $((TestMeters).Count) running, $((Get-Item $exe).VersionInfo.ProductVersion)"
    Check 'over an older copy: nothing extra is left in the install folder' (-not (Test-Path (Join-Path $home1 'TaskbarNet-close.exe')))

    # ---- 3c. An update that cannot replace the app's file: the old version stays and its meter comes back ----------
    $null = Run-Hidden $oldSetup "/S /D=$home1"
    $mark = (LogText).Length
    Start-Process $exe
    $null = Wait-Until { (LogText).Substring($mark) -match '1\.1\.9 start: installed=True' } 15   # the process is there before its meter, and only a meter can be closed
    Start-Sleep -Seconds 2
    $was = @(TestMeters | ForEach-Object Id)
    $mark = (LogText).Length
    $hold = [IO.File]::Open($exe, 'Open', 'Read', 'Read')   # as a virus scanner might: it can be read and run, but not replaced
    try { $code = Run-Hidden $newSetup "/S /update /D=$home1" 90 } finally { $hold.Dispose() }
    Check 'blocked update: the installer gives up with 2' ($code -eq 2) "exit $code"
    Check 'blocked update: the old version is still the installed one' ((Get-Item $exe).VersionInfo.ProductVersion -eq '1.1.9' -and (Get-ItemProperty $uninstKey).DisplayVersion -eq '1.1.9') "$((Get-Item $exe).VersionInfo.ProductVersion), record $((Get-ItemProperty $uninstKey).DisplayVersion)"
    Check 'blocked update: the meter was closed and started again' ($was.Count -eq 1 -and (LogText).Substring($mark) -match '1\.1\.9 main: the meter closed' -and (Wait-Until { (LogText).Substring($mark) -match '1\.1\.9 start: installed=True' } 15) -and (Wait-Until { $now = @(TestMeters); $now.Count -eq 1 -and $now[0].Id -ne $was[0] -and $now[0].Path -eq $exe } 5)) "before $($was -join ','), after $((TestMeters | ForEach-Object Id) -join ',')"
    Check 'blocked update: nothing extra is left in the install folder' (-not (Test-Path (Join-Path $home1 'TaskbarNet-close.exe')))
    # ---- 3d. An update that stops half-way (a folder stands where a file has to go): the old version, its record and its meter come back
    foreach ($way in @(@{ name = 'TaskbarNet.new.exe'; what = 'the new file cannot be written' }, @{ name = 'TaskbarNet.old.exe'; what = 'the old file cannot be set aside' }, @{ name = 'Uninstall.exe.old'; what = 'it stops after the program was replaced' })) {
        $block = Join-Path $home1 $way.name
        $null = Wait-Until { (TestMeters).Count -eq 1 } 15; Start-Sleep -Seconds 2
        $was = @(TestMeters | ForEach-Object Id); $mark = (LogText).Length
        $null = New-Item -ItemType Directory -Force $block; Set-Content (Join-Path $block 'keep.txt') 'x'
        $code = Run-Hidden $newSetup "/S /update /D=$home1" 90
        Check "half an update ($($way.what)): the installer gives up with 2" ($code -eq 2) "exit $code"
        Check "half an update ($($way.what)): the old version and its record are back" ((Test-Path $exe -PathType Leaf) -and (Get-Item $exe).VersionInfo.ProductVersion -eq '1.1.9' -and (Get-ItemProperty $uninstKey).DisplayVersion -eq '1.1.9' -and (Get-Item (Join-Path $home1 'Uninstall.exe')).VersionInfo.ProductVersion -eq '1.1.9') "$((Get-Item $exe -ErrorAction SilentlyContinue).VersionInfo.ProductVersion), record $((Get-ItemProperty $uninstKey).DisplayVersion), uninstaller $((Get-Item (Join-Path $home1 'Uninstall.exe')).VersionInfo.ProductVersion)"
        Check "half an update ($($way.what)): its meter runs again" ($was.Count -eq 1 -and (Wait-Until { (LogText).Substring($mark) -match '1\.1\.9 start: installed=True' } 15) -and (Wait-Until { $now = @(TestMeters); $now.Count -eq 1 -and $now[0].Id -ne $was[0] -and $now[0].Path -eq $exe } 5)) "before $($was -join ','), after $((TestMeters | ForEach-Object Id) -join ',')"
        Remove-Item $block -Recurse -Force
        Check "half an update ($($way.what)): nothing extra is left" (@(Get-ChildItem $home1 -Force | Where-Object { $_.Name -match '^TaskbarNet[-.](close|new|old)|^Uninstall\.(new|exe\.old)' }).Count -eq 0) "$((Get-ChildItem $home1 | ForEach-Object Name) -join ', ')"
    }
    # The same when the installer was started by hand (no /update): the meter that ran comes back too.
    $block = Join-Path $home1 'TaskbarNet.old.exe'; $null = Wait-Until { (TestMeters).Count -eq 1 } 15; Start-Sleep -Seconds 2; $was = @(TestMeters | ForEach-Object Id)
    $null = New-Item -ItemType Directory -Force $block; Set-Content (Join-Path $block 'keep.txt') 'x'
    $code = Run-Hidden $newSetup "/S /D=$home1" 90
    Check 'half an installation by hand: gives up with 2 and the meter that ran is back' ($code -eq 2 -and $was.Count -eq 1 -and (Wait-Until { $now = @(TestMeters); $now.Count -eq 1 -and $now[0].Id -ne $was[0] } 20)) "exit $code, before $($was -join ','), after $((TestMeters | ForEach-Object Id) -join ',')"
    Remove-Item -LiteralPath $block -Recurse -Force
    # Two at once: the second leaves everything alone.
    $made = $false; $other = New-Object Threading.Mutex($true, 'Global\TaskbarNetTest-setup', [ref]$made); $was = @(TestMeters | ForEach-Object Id)
    $code = Run-Hidden $newSetup "/S /update /D=$home1" 30
    Check 'two installers at once: the second one gives up and touches nothing' ($made -and $code -eq 4 -and (Get-Item $exe).VersionInfo.ProductVersion -eq '1.1.9' -and "$(@(TestMeters | ForEach-Object Id))" -eq "$was") "exit $code"
    $other.Dispose()
    # A first installation that fails leaves nothing.
    $fresh = Join-Path (Split-Path $home1) 'TaskbarNetTest-fresh'; Rename-Item -LiteralPath $uninstKey 'TaskbarNetTest-kept'
    $null = New-Item -ItemType Directory -Force (Join-Path $fresh 'Uninstall.exe'); Set-Content (Join-Path $fresh 'Uninstall.exe\keep.txt') 'x'; $null = New-Item -ItemType Directory -Force (Join-Path $fresh 'Uninstall.exe.old'); Set-Content (Join-Path $fresh 'Uninstall.exe.old\keep.txt') 'x'
    $code = Run-Hidden $newSetup "/S /D=$fresh" 90
    Check 'a first installation that fails: 2, no program and no record left' ($code -eq 2 -and -not (Test-Path (Join-Path $fresh 'TaskbarNet.exe')) -and -not (Test-Path $uninstKey)) "exit $code, $((Get-ChildItem $fresh | ForEach-Object Name) -join ', '), record $(Test-Path $uninstKey)"
    if (Test-Path $uninstKey) { Remove-Item $uninstKey -Recurse -Force }
    Rename-Item -LiteralPath ($uninstKey + '-kept') 'TaskbarNetTest'
    # The person is told: a meter that finds the older version after it had started an update says so, once.
    # The older test copy's own --exit finds nothing (see above), so the new version's closes it.
    $null = Run-Hidden (Join-Path $S 'new\TaskbarNet.exe') '--exit' 20; $null = Wait-Until { (TestMeters).Count -eq 0 } 10
    $own = Join-Path $roaming 'settings.xml'
    [IO.File]::WriteAllText($own, ([IO.File]::ReadAllText($own) -replace '<UpdatingTo\s*/>|<UpdatingTo>.*?</UpdatingTo>', "<UpdatingTo>$newVersion</UpdatingTo>"))
    foreach ($told in $true, $false) {
        $mark = (LogText).Length; Start-Process $exe
        $null = Wait-Until { (LogText).Substring($mark) -match '1\.1\.9 start: installed=True' } 15
        $said = Wait-Until { (LogText).Substring($mark) -match "dialog: The update didn't finish" } 6
        Check "half an update: the next start says so ($(if ($told) { 'the first time' } else { 'not again' }))" ($said -eq $told)
        $null = Run-Hidden (Join-Path $S 'new\TaskbarNet.exe') '--exit' 20; $null = Wait-Until { (TestMeters).Count -eq 0 } 10
    }
    $code = Run-Hidden $newSetup "/S /update /D=$home1"
    Check 'blocked update: the same update goes through once the file is free' ($code -eq 0 -and (Get-Item $exe).VersionInfo.ProductVersion -eq $newVersion -and (Wait-Until { (TestMeters).Count -eq 1 } 15)) "exit $code, $((Get-Item $exe).VersionInfo.ProductVersion), $((TestMeters).Count) running"
    $null = Run-Hidden $exe '--exit' 20
    $null = Wait-Until { (TestMeters).Count -eq 0 } 10

    # A removal that stopped half-way (the program already has its other name) can be done again. Then everything is put back for the next part.
    Rename-Item -LiteralPath $exe 'TaskbarNet-remove.exe'
    $null = Run-Hidden (Join-Path $home1 'Uninstall.exe') '/S' 30
    Check 'half a removal: the next one finishes it' (Wait-Until { -not (Test-Path $uninstKey) -and -not (Test-Path (Join-Path $home1 'TaskbarNet-remove.exe')) -and -not (Test-Path (Join-Path $home1 'Uninstall.exe')) } 20) "$((Get-ChildItem $home1 -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', ')"
    Start-Sleep -Seconds 1; $code = Run-Hidden $newSetup "/S /D=$home1"
    Check 'half a removal: installing again works' ($code -eq 0 -and (Test-Path $exe)) "exit $code"

    # ---- 4. Uninstall while the installed copy is running ---------------------------------------------------------
    $state.tag = "v$newVersion"
    Start-Process $exe
    $null = Wait-Until { (TestMeters).Count -eq 1 } 10
    # The record of data used by apps, of a normal and of an administrator-run meter: not a setting, so it goes too.
    foreach ($record in (Join-Path $roaming 'data-use.xml'), (Join-Path $roaming 'data-use.xml.tmp'), (Join-Path $home1 'data-use-S-1-5-21-1.xml')) { Set-Content $record '<DayUseFile />' -Encoding UTF8 }

    $code = Run-Hidden (Join-Path $home1 'Uninstall.exe') '/S' 30
    # Since 1.3.1 the settings an administrator-run meter saved in the install folder are kept too, so the folder stays
    # with nothing but those in it.

    Check 'uninstall: app and uninstaller are gone; only the settings files stay' (Wait-Until { -not (Test-Path $exe) -and -not (Test-Path (Join-Path $home1 'Uninstall.exe')) -and @(Get-ChildItem $home1 -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike 'settings*.xml' }).Count -eq 0 } 40) "$((Get-ChildItem $home1 -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', ')"
    Check 'uninstall: the running copy was closed' ((TestMeters).Count -eq 0)
    Check 'uninstall: record, shortcut and Start with Windows entry are gone' (-not (Test-Path $uninstKey) -and -not (Test-Path $shortcut) -and -not (Get-ItemProperty $runKey).TaskbarNetTest)
    Check 'uninstall: downloaded updates folder is gone' (-not (Test-Path $local))
    Check 'uninstall: the record of data used by apps is gone' (@(Get-ChildItem $roaming, $home1 -Filter 'data-use*' -ErrorAction SilentlyContinue).Count -eq 0)
    Check 'uninstall: settings are kept' ((Test-Path (Join-Path $roaming 'settings.xml')) -and @(Get-ChildItem $home1 -Filter 'settings-S-1-*.xml' -ErrorAction SilentlyContinue).Count -eq 1)
    Check 'no unexpected error was recorded by the safety net (errors.log)' (-not (Test-Path (Join-Path $roaming 'errors.log')) -and -not (Test-Path (Join-Path $portable 'errors.log')))
    Check 'uninstall: the stand-in Program Files folder itself is untouched' (Test-Path $pf)
} catch {
    Check "the test script itself" $false $_.Exception.Message
} finally {
    if ($other) { $other.Dispose() }
    $fg = Stop-Fg @($S)
    # Leave nothing behind, whatever happened.
    foreach ($m in TestMeters) { try { $m.Kill() } catch { } }
    if ($feed) { $state.stop = $true; Start-Sleep -Milliseconds 400; $feed.Dispose() }
    Remove-Item $testKey -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $uninstKey, ($uninstKey + '-kept') -Recurse -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty $runKey TaskbarNetTest -ErrorAction SilentlyContinue
    foreach ($leftover in $roaming, $local, $shortcut) { if (Test-Path $leftover) { Remove-Item $leftover -Recurse -Force -ErrorAction SilentlyContinue } }
}
$after = Real-State
foreach ($k in $before.Keys) { Check "the real TaskbarNet is untouched: $k" ($before[$k] -eq $after[$k]) }
if ($global:FgBad -gt 0) { Check 'no test window came to the front' $false "$($global:FgBad)" }
Exit-TestTurn
$results
$fg
'windows that were in front during the test:'; [Fg]::Seen.Keys | ForEach-Object { "  $_" }
"feed requests served: $($state.hits)"
"RESULT: $($results.Count - $script:failed) of $($results.Count) passed"
'--- log'; LogText
exit $script:failed
