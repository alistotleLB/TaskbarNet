# Proves that the newer self-test checks (18, 20 to 28) and the build guard can fail: each case is a copy of the source
# with one deliberate mistake, built in a work folder, which must end with the expected code.
param([string]$Project = (Split-Path $PSScriptRoot), [string]$Work = (Join-Path $env:TEMP 'TaskbarNet-tests\neg'))
. (Join-Path $PSScriptRoot 'Foreground.ps1')
# Low priority, inherited by the 50+ builds and test copies: the person working on this PC always comes first.
[Diagnostics.Process]::GetCurrentProcess().PriorityClass = 'BelowNormal'
$root = $Work
if (Test-Path $root) { Remove-Item $root -Recurse -Force }
$utf8 = New-Object Text.UTF8Encoding($false)
$source = [IO.File]::ReadAllText((Join-Path $Project 'TaskbarNet.cs'), $utf8)
$cases = @(
    @{ want = 20; name = 'a look-alike folder counts as inside Program Files'; old = "inner[outer.Length] == '\\' && inner.StartsWith"; new = 'inner.StartsWith' },
    @{ want = 20; name = 'installed without being inside a protected folder'; old = 'foreach (string root in roots ?? new string[0]) if (Within(here, root)) return true;'; new = 'foreach (string root in roots ?? new string[0]) return true;' },
    @{ want = 20; name = 'installed although the record points somewhere else'; old = 'there.Length == 0 || !string.Equals(here, there, StringComparison.OrdinalIgnoreCase)) return false;'; new = 'there.Length == 0) return false;' },
    @{ want = 20; name = 'a portable copy may start as administrator'; old = 'return !installed ? AdminStart.NeedsInstall :'; new = 'return !installed && !admin ? AdminStart.NeedsInstall :' },
    @{ want = 20; name = 'a path with ".." in it is not tidied first'; old = "return Path.GetFullPath(path).TrimEnd('\\');"; new = "return path.Replace('/', '\\').TrimEnd('\\');" },
    @{ want = 'BUILD'; name = 'a permission-changing call comes back (build guard)'; old = 'internal static int AfterInstall() {'; new = 'internal static int AfterInstall() { Directory.SetAccessControl(Folder, null);' },
    @{ want = 21; name = 'an installer of another version is accepted'; old = ' && !Newer(details.ProductVersion, version) && !Newer(version, details.ProductVersion);'; new = ';' },
    @{ want = 21; name = 'the waiting installer is not kept from being swapped'; old = 'lock (gate) { held = keep; keep = null; SetupPath = real; }'; new = 'lock (gate) { keep.Dispose(); keep = null; SetupPath = real; }' },
    @{ want = 21; name = 'a download that was changed on disk is accepted (fingerprints not compared)'; old = 'if (!sent.SequenceEqual(kept) || !IsSetup(real, Latest)) throw'; new = 'if (!IsSetup(real, Latest)) throw' },
    @{ want = 21; name = 'the kept installer can still be written to by others'; old = 'keep = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);'; new = 'keep = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);' },
    @{ want = 20; name = 'a meter running as administrator saves settings in the user folder'; old = 'if (installed) return admin ? Path.Combine(folder, AdminSettingsName(MySid())) : roaming;'; new = 'if (installed) return roaming;' },
    @{ want = 20; name = 'a portable copy running as administrator saves in its own folder'; old = '        if (admin) return "";'; new = '' },
    @{ want = 26; name = 'the popup footer is drawn over the second note line'; old = "internal int BodyLines { get { return rows.Count > 0 ? rows.Count : Math.Max(1, note.Split('\n').Length); } }"; new = 'internal int BodyLines { get { return Math.Max(1, rows.Count); } }' },
    @{ want = 27; name = 'a damaged newer settings file wins over a good older one'; old = 'foreach (string place in newestFirst) {'; new = 'foreach (string place in newestFirst.Take(1)) {' },
    @{ want = 27; name = 'a damaged settings file is overwritten, not kept'; old = 'try { File.Copy(place, Path.Combine(Path.GetDirectoryName(place), "settings.bad.xml"), true); } catch (Exception) { }'; new = '{ }' },
    @{ want = 27; name = 'a test release makes every update check fail'; old = 'if (SkippedTestTag) return Phase.Current;'; new = '' },
    @{ want = 27; name = 'a test release throws away a waiting update'; old = 'SkippedTestTag = cut > 0 && Parts(tag.Trim().Substring(0, cut)) != null;'; new = 'SkippedTestTag = false; if (cut > 0 && Parts(tag.Trim().Substring(0, cut)) != null) return Phase.Current;' },
    @{ want = 27; name = 'the time limit for Task Scheduler never applies'; old = 'if (!process.WaitForExit(limit)) {'; new = 'process.WaitForExit(); if (limit < 0) {' },
    @{ want = 27; name = 'a long link runs past the edge of a dialog'; old = 'while (word.Length > 1 && TextRenderer.MeasureText(word, font, Size.Empty, One).Width > width) {'; new = 'while (word.Length < 0) {' },
    @{ want = 27; name = 'one sign-in task for the whole PC again'; old = 'return Program.Id + " (" + (clean.Length > 0 ? clean : "user") + ")";'; new = 'return Program.Id;' },
    @{ want = 27; name = 'any task counts as starting with full rights'; old = '"<RunLevel>HighestAvailable</RunLevel>", StringComparison.Ordinal) >= 0; }'; new = '"<RunLevel>", StringComparison.Ordinal) >= 0; }' },
    @{ want = 27; name = 'a meter started with another account runs anyway'; old = 'return string.Equals(signedIn.Trim(), mine.Trim(), StringComparison.OrdinalIgnoreCase);'; new = 'return true;' },
    @{ want = 27; name = 'IPv4 loopback written the IPv6 way counts as internet'; old = '            if (mapped) return true;'; new = '' },
    @{ want = 27; name = 'the safety net does not record errors'; old = 'int count = Interlocked.Increment(ref Troubles);'; new = 'int count = Troubles + 1;' },
    @{ want = 21; name = 'no percentage while downloading'; old = ' + Percent + "%";'; new = ';' },
    @{ want = 21; name = '"Restart to update" can be pressed before the download is complete'; old = 'restart, true, phase == Updates.Phase.Downloading));'; new = 'restart, true, false));' },
    @{ want = 21; name = 'a failed download is not reported'; old = 'DownloadFailed = true; return Phase.Available;'; new = 'return Phase.Available;' },
    @{ want = 21; name = 'the wrong file is accepted as the installer'; old = 'if (!sent.SequenceEqual(kept) || !IsSetup(real, Latest)) throw'; new = 'if (!sent.SequenceEqual(kept)) throw' },
    @{ want = 21; name = 'an unencrypted address is trusted'; old = '|| address.Scheme != "https") return false;'; new = ') return false;' },
    @{ want = 21; name = 'a failed later check throws the waiting update away'; old = 'else if (result == Phase.Failed && Fetched()) result = Phase.Ready;'; new = '' },
    @{ want = 21; name = 'a portable copy does not say that it does not update itself'; old = " This is a portable copy: it tells you about a new version but doesn't update itself."; new = '' },
    @{ want = 22; name = 'a second copy at sign-in shows "already running"'; old = 'return meterFound && unchecked(now - startedAt) >= QuietStartMs;'; new = 'return meterFound;' },
    @{ want = 22; name = 'the meter does not say when it started'; old = 'Native.SetProp(Handle, Native.StartedProperty, new IntPtr(Environment.TickCount | 1));'; new = '' },
    @{ want = 23; name = 'menu rows stay at the old WinForms height'; old = 'extra = Math.Max(0, MenuRow(scale) - bare);'; new = 'extra = 6;' },
    @{ want = 23; name = 'menu text stays small'; old = 'menuFont = Fluent.Text(MenuTextPx * menuScale, FontStyle.Regular); }'; new = 'menuFont = Fluent.Text(12 * menuScale, FontStyle.Regular); }' },
    @{ want = 23; name = 'the menu opened from the meter does not take the keyboard'; old = 'if (!Program.TestQuiet) Foreground(menu.Handle);'; new = '' },
    @{ want = 23; name = 'the keyboard is pulled back after clicking into another app'; old = 'return hadOne && menuHoldsKeyboard && reason != ToolStripDropDownCloseReason.AppFocusChange;'; new = 'return hadOne && menuHoldsKeyboard;' },
    @{ want = 24; name = 'the highlight sits on the wrong row'; old = 'cell % 2 == 0 ? 0 : half, Math.Min(Width, right + side), cell % 2 == 0 ? half : Height);'; new = 'cell % 2 == 0 ? half : 0, Math.Min(Width, right + side), cell % 2 == 0 ? Height : half);' },
    @{ want = 24; name = 'the highlight is far stronger than Windows'' own'; old = 'Solid(15, 255, 255, 255)'; new = 'Solid(60, 255, 255, 255)' },
    @{ want = 25; name = 'the tour shows again after an update'; old = 'return !settingsExisted && !seen && !whatsNew;'; new = 'return !seen && !whatsNew;' },
    @{ want = 25; name = 'the tour pointer is not aimed at its target'; old = 'tip = new Point(Math.Max(x + corner, Math.Min(targetX, x + card.Width - corner)), tipY);'; new = 'tip = new Point(x + card.Width / 2, tipY);' },
    @{ want = 25; name = '"Skip tour" does nothing'; old = 'skip.Click += delegate { Finish(false); };'; new = 'skip.Click += delegate { };' },
    @{ want = 25; name = 'the tour does not mark itself seen'; old = 'settings.TourSeen = true; if (!Program.SelfTest) SaveSettings();'; new = 'if (!Program.SelfTest) SaveSettings();' },
    @{ want = 18; name = 'the tour card takes the keyboard when it appears'; old = 'if (Quiet) Opacity = 0;'; new = 'if (Quiet) Opacity = 0; TopMost = true;' },
    @{ want = 26; name = '"Keep it this way" is not ticked to begin with'; old = 'if (installed) text.Rows.Add(DialogRow.Tick(KeepAdmin, true));'; new = 'if (installed) text.Rows.Add(DialogRow.Tick(KeepAdmin, false));' },
    @{ want = 26; name = 'a portable copy offers to start as administrator at sign-in'; old = 'if (installed) text.Rows.Add(DialogRow.Tick(KeepAdmin, true));'; new = 'text.Rows.Add(DialogRow.Tick(KeepAdmin, true)); if (installed) { }' },
    @{ want = 26; name = 'the restarted copy makes the sign-in task without the rights'; old = 'return asked && installed && admin; }'; new = 'return asked && installed; }' },
    @{ want = 26; name = 'the tick box does not change when clicked'; old = 'public void Toggle() { Checked = !Checked;'; new = 'public void Toggle() {' },
    @{ want = 26; name = 'the old "Restart as administrator" menu item comes back'; old = 'if (!isAdmin) menu.Items.Add(NetworkMenuText, null, delegate { AskForNetwork(); });'; new = 'if (!isAdmin) menu.Items.Add("Restart as administrator", null, delegate { AskForNetwork(); });' },
    @{ want = 28; name = 'the hover popup opens under other windows'; old = '        Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0400);   // HWND_TOPMOST'; new = '        // HWND_TOPMOST' },
    @{ want = 28; name = 'pointing at a number never opens the popup'; old = '            cardShown = true; lastQuery = 0;'; new = '            return;' },
    @{ want = 23; name = 'a tiny wobble during a click counts as a drag'; old = 'return Math.Abs(to.X - from.X) > d.Width / 2 || Math.Abs(to.Y - from.Y) > d.Height / 2; }'; new = 'return to != from; }' },
    @{ want = 23; name = 'the empty column comes back on the left of the menu'; old = '        menu.ShowImageMargin = false;'; new = '        menu.ShowImageMargin = true;' }
)
Start-Fg
$ok = 0; $n = 0
foreach ($case in $cases) {
    $n++
    $dir = Join-Path $root "$n"; $null = New-Item -ItemType Directory -Force $dir
    foreach ($f in 'app.manifest', 'TaskbarNet.ico', 'CHANGELOG.md', 'LICENSE', 'Build.ps1') { Copy-Item (Join-Path $Project $f) $dir }
    if (-not $source.Contains($case.old)) { "FAIL  $n $($case.name): THE MISTAKE COULD NOT BE PLANTED (text not found)"; continue }
    [IO.File]::WriteAllText((Join-Path $dir 'TaskbarNet.cs'), $source.Replace($case.old, $case.new), $utf8)
    $got = 'BUILD'
    try { & (Join-Path $dir 'Build.ps1') -NoPackage 3>$null | Out-Null; $built = $true } catch { $built = $false; $why = $_.Exception.Message }
    if ($built) {
        $p = Start-Process (Join-Path $dir 'TaskbarNet.exe') -ArgumentList '--self-test', ('"' + (Join-Path $dir 'preview.png') + '"') -PassThru -WindowStyle Hidden; $null = $p.Handle
        if (-not $p.WaitForExit(120000)) { $p.Kill(); $got = 'TIMEOUT' } else { $got = $p.ExitCode }
    } elseif ($case.want -ne 'BUILD') { $got = "BUILD FAILED: $why" }
    if ("$got" -eq "$($case.want)") { $ok++; "PASS  $n $($case.name): $got" } else { "FAIL  $n $($case.name): wanted $($case.want), got $got" }
}
Stop-Fg @($root)
"RESULT: $ok of $($cases.Count) mistakes were caught"
# The planted copies are only needed while the run lasts (about 30 MB each).
try { Remove-Item $root -Recurse -Force -ErrorAction Stop } catch { "note: some planted copies could not be removed: $($_.Exception.Message)" }
if ($global:FgBad -gt 0) { "FAILED: a test window came to the front"; exit 1 }
