# Proves that the newer self-test checks (18, 20 to 29, 31, 33) and the build guard can fail: each case is a copy of the source
# with one deliberate mistake, built in a work folder, which must end with the expected code.
param([string]$Project = (Split-Path $PSScriptRoot), [string]$Work = (Join-Path $env:TEMP 'TaskbarNet-tests\neg'), [int]$Part = 1, [int]$Of = 1, [int]$Code = 0)
# -Part 2 -Of 4 runs the second quarter of the cases, so four windows can share the work; -Code 29 runs only that check's cases.
. (Join-Path $PSScriptRoot 'Foreground.ps1')
# Low priority, inherited by the 50+ builds and test copies: the person working on this PC always comes first.
[Diagnostics.Process]::GetCurrentProcess().PriorityClass = 'BelowNormal'
$root = if ($Of -gt 1) { "$Work-$Part" } else { $Work }   # parts running side by side never share a folder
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
    @{ want = 22; name = 'a meter in the Start menu''s layer is not found'; old = 'public static List<IntPtr> TopWindows() {'; new = 'delegate bool Each(IntPtr w, IntPtr d); [DllImport("user32.dll")] static extern bool EnumWindows(Each each, IntPtr d); public static List<IntPtr> TopWindows() { List<IntPtr> listed = new List<IntPtr>(); EnumWindows(delegate(IntPtr w, IntPtr d) { listed.Add(w); return true; }, IntPtr.Zero); if (listed.Count > 0) return listed;' },
    @{ want = 22; name = 'the search stops when a window closes meanwhile'; old = 'if (window == IntPtr.Zero && all.Count == before) break;'; new = 'break;' },
    @{ want = 23; name = 'menu rows stay at the old WinForms height'; old = 'extra = Math.Max(0, height - bare);'; new = 'extra = 6;' },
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
    @{ want = 28; name = 'pointing at a number never opens the popup'; old = '            cardShown = true;'; new = '            return;' },
    @{ want = 28; name = 'the popup disappears at once instead of fading out'; old = 'leaving = true; StartFade();'; new = 'Hide();' },
    @{ want = 28; name = 'the popup appears at once instead of fading in'; old = 'if (!Visible) SetLevel(0);'; new = 'if (!Visible) SetLevel(1);' },
    @{ want = 28; name = 'the popup fades although animations are off in Windows'; old = 'if (Animate()) fade.Start(); else FadeTo(1);'; new = 'fade.Start();' },
    @{ want = 28; name = 'a faded popup stays there, unseen'; old = 'if (leaving) { leaving = false; Hide(); }'; new = 'leaving = false;' },
    @{ want = 28; name = 'measuring starts only when the popup opens'; old = 'if (!querying && (lastQuery == 0 ||'; new = 'if (now - hoverSince > Stopwatch.Frequency * 7 / 10 && !querying && (lastQuery == 0 ||' },
    @{ want = 28; name = 'the popup opens with "Measuring" although the figures are there'; old = 'if (measured) ShowReport(cell, readyRows, readyNote); else ShowReport'; new = 'ShowReport' },
    @{ want = 28; name = 'the popup stays away until slow figures are there'; old = 'if (now - hoverSince < Stopwatch.Frequency * (measured ? 4 : 7) / 10) return;'; new = 'if (!measured || now - hoverSince < Stopwatch.Frequency * 4 / 10) return;' },
    @{ want = 28; name = 'the popup waits a whole second again for CPU'; old = 'if (passed < Gap) Pause((int)(Gap - passed));'; new = 'if (passed < Gap) Pause(1000);' },
    @{ want = 28; name = 'two readings may follow each other at once'; old = 'if (passed < Gap) Pause((int)(Gap - passed));'; new = '' },
    @{ want = 28; name = 'network events that come late are missed'; old = 'waited < 1000 && !(handed && Grew(before, now, index))'; new = 'waited < 0' },
    @{ want = 23; name = 'a tiny wobble during a click counts as a drag'; old = 'return Math.Abs(to.X - from.X) > d.Width / 2 || Math.Abs(to.Y - from.Y) > d.Height / 2; }'; new = 'return to != from; }' },
    @{ want = 23; name = 'the empty column comes back on the left of the menu'; old = '        menu.ShowImageMargin = false;'; new = '        menu.ShowImageMargin = true;' },
    @{ want = 29; name = 'a day is kept before it is over'; old = 'return now >= day.Date.AddDays(1).AddMinutes(3); }'; new = 'return now >= day.Date.AddDays(1); }' },
    @{ want = 29; name = 'traffic through a VPN counts twice in the day total'; old = 'if (!real || !r.Virtual) { result.Down'; new = 'if (true) { result.Down' },
    @{ want = 29; name = 'nameless traffic is listed as an app'; old = 'if (r.Id.Length == 0) continue;'; new = '' },
    @{ want = 29; name = 'the upload list is ordered by downloads'; old = 'OrderByDescending(a => a.Up).ThenBy('; new = 'OrderByDescending(a => a.Down).ThenBy(' },
    @{ want = 29; name = 'old days are never dropped'; old = 'string.CompareOrdinal(d.Day, first) < 0 || '; new = '' },
    @{ want = 29; name = 'an older version of an app is not recognised'; old = 'if (deeper != null) return deeper;'; new = '' },
    @{ want = 31; name = 'the numbers of the scale do not match the bars'; old = 'internal int TickY(int n) { return Baseline - n * PerTick * Pitch; }'; new = 'internal int TickY(int n) { return Baseline - n * (PerTick + 1) * Pitch; }' },
    @{ want = 31; name = 'a small amount lights a whole segment'; old = 'bytes * (double)PerTick / tick - k)); }'; new = 'Math.Ceiling(bytes * (double)PerTick / tick) - k)); }' },
    @{ want = 31; name = 'a click on a day does nothing'; old = 'if (at >= 0) Choose(at); }'; new = '}' },
    @{ want = 31; name = 'the chosen day jumps at midnight'; old = 'Math.Min(DayChart.Columns - 1, chart.Selected - passed)'; new = 'Math.Min(DayChart.Columns - 1, chart.Selected)' },
    @{ want = 31; name = 'a day that could not be read offers no retry'; old = 'return readOnce && !reading && Day == null; }'; new = 'return false; }' },
    @{ want = 31; name = 'the menu has no "Data used by apps"'; old = 'menu.Items.Add(DataMenuText, null, delegate { ShowDataWindow(); });'; new = '' },
    @{ want = 29; name = 'free hours before midnight are forgotten'; old = 'new[] { new[] { 0, until }, new[] { from, 24 } }'; new = 'new[] { new[] { 0, until } }' },
    @{ want = 29; name = 'more free data than the whole day'; old = 'day.FreeUp = Math.Min(up, day.Up);'; new = 'day.FreeUp = up;' },
    @{ want = 31; name = 'free data looks like the rest'; old = 'if (lit > counts) FillPart(g, pale, r, upload, lit);'; new = 'if (lit > counts) FillPart(g, on, r, upload, lit);' },
    @{ want = 31; name = 'picked free hours are not handed over to be saved'; old = 'if (FreeChanged != null) FreeChanged(on, from, until);'; new = '' },
    @{ want = 31; name = 'a screen reader cannot press a button'; old = 'owner.BeginInvoke(new Action(owner.Press));'; new = 'return;' },
    @{ want = 31; name = 'uploads wear another colour than downloads'; old = 'SolidBrush on = new SolidBrush(Tone(dark))'; new = 'SolidBrush on = new SolidBrush(upload ? Fluent.Dim(dark) : Tone(dark))' },
    @{ want = 28; name = 'the popup total is never refreshed without administrator rights'; old = 'static void FreshenToday() {'; new = 'static void FreshenToday() { if (!new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)) return;' },
    @{ want = 29; name = 'an incomplete day is kept for good'; old = 'if (found != null && !found.Partial && Over(day, now))'; new = 'if (found != null && Over(day, now))' },
    @{ want = 29; name = 'a day that is not over is saved'; old = 'if (found != null && !found.Partial && Over(day, now))'; new = 'if (found != null && !found.Partial)' },
    @{ want = 29; name = 'an answer with nothing in it counts as a day without data'; old = 'throw new InvalidOperationException("Windows'' record is empty.");'; new = '' },
    @{ want = 29; name = 'an incomplete answer replaces today'; old = 'if (Worse(fresh, known)) return known;'; new = '' },
    @{ want = 29; name = 'a free part that is too small is kept'; old = 'if (!complete && !day.Partial) return false;'; new = '' },
    @{ want = 29; name = 'mobile data counts as a copy'; old = 'return (kind != 6 && kind != 71 && kind != 243 && kind != 244)'; new = 'return (kind != 6 && kind != 71)' },
    @{ want = 29; name = 'another PC''s days are shown'; old = 'if (!ThisPc(content) || content.Version < 2) continue;'; new = 'if (content.Version < 2) continue;' },
    @{ want = 29; name = 'the other file goes before its days are taken over'; old = 'unsaved = kept.Count > Load(new[] { saveTo }).Count; }'; new = 'unsaved = false; }' },
    @{ want = 29; name = 'the columns shift when midnight passes during a refresh'; old = 'if (round == 0 && DataRecord.Now().Date != newest) continue;'; new = '' },
    @{ want = 29; name = 'an old total beats the meter''s own count'; old = 'return recorded >= counted || (recorded > 0 && age < 900); }'; new = 'return recorded > 0; }' },
    @{ want = 31; name = 'the data window keeps the mouse from the meter'; old = "        window.Show();`r`n        if (!AppDialog.Quiet) window.Activate();"; new = '        window.ShowDialog();' },
    @{ want = 31; name = 'picked free hours never reach the settings'; old = '        window.FreeChanged = SetFreeHours;'; new = '' },
    @{ want = 31; name = 'a failed refresh wipes the figures'; old = 'whole[i] = days[i] == null || DataRecord.Worse(days[i], old) ? old : days[i];'; new = 'whole[i] = days[i];' },
    @{ want = 31; name = 'the window runs off a small screen'; old = 'while (ClientSize.Height > available && scale > 1f)'; new = 'while (false)' },
    @{ want = 31; name = 'a screen reader is told every minute'; old = 'if (news != told && !(day == null && reading && readOnce))'; new = 'if (true)' },
    @{ want = 29; name = 'an empty answer in the middle of a run wipes today'; old = '(fresh.Partial || fresh.Down + fresh.Up == 0)'; new = '(fresh.Partial)' },
    @{ want = 29; name = 'the other file goes although it has a day of its own'; old = '!ThisPc(content) || content.Days.Any('; new = '!ThisPc(content) || new DayUse[0].Any(' },
    @{ want = 29; name = 'a left-out app takes its VPN traffic from a total that never had it'; old = 'if (!real || !r.Virtual) { app.OfDown'; new = 'if (true) { app.OfDown' },
    @{ want = 29; name = 'an incomplete answer with a higher total wipes an app'; old = '|| known.Apps.Any(had =>'; new = '|| false && known.Apps.Any(had =>' },
    @{ want = 29; name = 'what an app moved in free hours is not saved'; old = '[XmlAttribute] public long FreeDown, FreeUp;'; new = '[XmlIgnore] public long FreeDown, FreeUp;' },
    @{ want = 31; name = 'an app in the lists is missing from the menu'; old = 'place < 12 || listed.Contains(name)'; new = 'place < 12' },
    @{ want = 31; name = 'the popup shows an incomplete total without saying so'; old = 'return lead + DataWindow.Whole(shown);'; new = 'return lead + DataWindow.Amounts(shown);' },
    @{ want = 29; name = 'the free part still has the left-out app in it'; old = 'Math.Max(0, FreeDown - gone.Sum(a => a.FreeDown))'; new = 'Math.Max(0, FreeDown)' },
    @{ want = 29; name = 'only three apps a day are kept, so none can move up'; old = "StringComparer.Ordinal).ToList();`r`n        result.Pick();"; new = "StringComparer.Ordinal).Take(3).ToList();`r`n        result.Pick();" },
    @{ want = 29; name = 'a trial build''s file with three apps a day is used'; old = '!ThisPc(content) || content.Version < 2)'; new = '!ThisPc(content))' },
    @{ want = 29; name = 'the list of left-out apps is not tidied'; old = '.Distinct(StringComparer.Ordinal).ToList();'; new = '.ToList();' },
    @{ want = 31; name = 'a left-out app stays in the chart'; old = 'whole[i].Without(leftOut);'; new = 'whole[i];' },
    @{ want = 31; name = 'a right-click on an app does nothing'; old = 'if (app != null) Open(AppMenu(app), this, at);'; new = '' },
    @{ want = 31; name = 'a left-out app never reaches the settings'; old = '        window.LeftOutChanged = SetLeftOut;'; new = '' },
    @{ want = 31; name = 'the popup total still has the left-out app in it'; old = 'known == null ? null : known.Without(leftOut);'; new = 'known;' },
    @{ want = 31; name = 'the meter''s own count stands in for a total without an app'; old = 'if (shown != known) return lead'; new = 'if (false) return lead' },
    @{ want = 31; name = 'the popup shows an incomplete total as the whole'; old = 'known.Partial ? double.MaxValue : DataRecord.TodayAge'; new = 'DataRecord.TodayAge' },
    @{ want = 31; name = 'a click outside the data window leaves it open'; old = 'if (!IsDisposed && !Disposing && IsLeftFor(Front())) Close();'; new = '' },
    @{ want = 31; name = 'the data window closes although it is still in front'; old = 'if (front == Handle) return false;'; new = '' },
    @{ want = 31; name = 'the data window closes when its own menu is used'; old = 'while (drop != null && drop != openMenu) drop ='; new = 'drop = null; while (drop != null) drop =' },
    @{ want = 31; name = 'the data window closes when a list inside its menu is used'; old = 'drop = drop.OwnerItem == null ? null : drop.OwnerItem.Owner as ToolStripDropDown;'; new = 'drop = null;' },
    @{ want = 31; name = 'any menu of the app counts as part of the data window'; old = 'while (drop != null && drop != openMenu) drop = drop.OwnerItem == null ? null : drop.OwnerItem.Owner as ToolStripDropDown;'; new = '' },
    @{ want = 31; name = 'a second click on the number leaves the data window open'; old = 'if (!(primary ?? this).CloseDataWindow()) (primary ?? this)'; new = '(primary ?? this)' },
    @{ want = 31; name = 'the note about the home network is not spoken'; old = 'AccessibleName = Heading; AccessibleDescription = Note;'; new = 'AccessibleName = Heading;' },
    @{ want = 23; name = 'a click on upload or download opens the menu'; old = 'return CellVisible(0) && HitCell(at) < 2; }'; new = 'return false; }' },
    @{ want = 31; name = 'a click on upload or download opens nothing'; old = 'CloseDataWindow()) (primary ?? this).ShowDataWindow();'; new = 'CloseDataWindow()) { }' },
    @{ want = 31; name = 'the popup comes back over the window after a click'; old = '        if (hushed) return;'; new = '' },
    @{ want = 31; name = 'the window opens empty although the figures are known'; old = '        window.SetDays(DataRecord.Known('; new = '        if (false) window.SetDays(DataRecord.Known(' },
    @{ want = 29; name = 'the window waits for Windows before it shows the saved days'; old = 'if (days.Any(d => d != null)) show('; new = 'if (false) show(' },
    @{ want = 29; name = 'a first week shows only when all of it has been read'; old = 'if (asked && each != null) each('; new = 'if (false) each(' },
    @{ want = 29; name = 'the time of the last update is never noted'; old = '            fresh.ReadAt = now;'; new = '' },
    @{ want = 31; name = 'the time of the last update is not drawn'; old = 'TextRenderer.DrawText(g, UpdatedText, smallFont'; new = 'if (false) TextRenderer.DrawText(g, UpdatedText, smallFont' },
    @{ want = 33; name = 'only the newest version is listed'; old = 'bool wanted = string.IsNullOrEmpty(from) ? Updates.Same(version, upTo) : Updates.Newer(version, from) && !Updates.Newer(version, upTo);'; new = 'bool wanted = Updates.Same(version, upTo);' },
    @{ want = 33; name = 'versions after the new one are listed too'; old = 'Updates.Newer(version, from) && !Updates.Newer(version, upTo);'; new = 'Updates.Newer(version, from);' },
    @{ want = 33; name = 'the version the user already had is listed again'; old = 'Updates.Newer(version, from) && !Updates.Newer(version, upTo);'; new = '!Updates.Newer(from, version) && !Updates.Newer(version, upTo);' },
    @{ want = 33; name = 'the versions stand in the file''s order, not newest first'; old = '        found.Sort((a, b) => Updates.Newer(a.Version, b.Version) ? -1 : Updates.Newer(b.Version, a.Version) ? 1 : 0);'; new = '' },
    @{ want = 33; name = 'the general line is repeated for every version'; old = 'one.Items.Where(item => !Changelog.IsGeneral(item)).Take(8)'; new = 'one.Items.Take(8)' },
    @{ want = 33; name = 'versions have no heading of their own'; old = 'if (several) text.News.Add(new NewsLine(NewsLine.Sort.Heading,'; new = 'if (false) text.News.Add(new NewsLine(NewsLine.Sort.Heading,' },
    @{ want = 33; name = 'the version before the update is not written down'; old = 'if (updated) kept.NewsFrom = '; new = 'if (updated) kept.LastVersion = ' },
    @{ want = 33; name = 'going back to an older version counts as an update'; old = ' && !Updates.Newer(lastVersion, Program.Version); }'; new = '; }' },
    @{ want = 19; name = 'What''s new shows on a fresh install'; old = 'return settingsExisted && lastVersion != Program.Version'; new = 'return lastVersion != Program.Version' },
    @{ want = 33; name = 'About opens only this version''s list'; old = 'return Say.WhatsNew(Program.Version, from, Changelog.Mine(from)); }'; new = 'return Say.WhatsNew(Program.Version, from, Changelog.Mine("")); }' },
    @{ want = 33; name = 'the new version''s own CHANGELOG.md is never asked for'; old = 'if (result == Phase.Available) ReadNews();'; new = 'if (result == Phase.Available) { Notes = Notes + ""; News = new List<VersionNews> { new VersionNews(Latest, Changelog.Bullets(Notes)) }; }' },
    @{ want = 33; name = 'the list comes from the newest source, not from the release''s tag'; old = '+ Uri.EscapeDataString(tag) + "/CHANGELOG.md";'; new = '+ "main/CHANGELOG.md";' },
    @{ want = 21; name = 'no release text when CHANGELOG.md can''t be read'; old = 'News = only.Items.Count > 0 ? new List<VersionNews> { only } : new List<VersionNews>();'; new = 'News = new List<VersionNews>();' },
    @{ want = 33; name = 'a CHANGELOG.md that doesn''t name the new version is used'; old = 'if (found.Count > 0 && Same(found[0].Version, Latest)) {'; new = 'if (found.Count > 0) {' },
    @{ want = 33; name = 'CHANGELOG.md is fetched again at every check'; old = '        if (newsRead == Latest) return;'; new = '' },
    @{ want = 33; name = 'an endless answer is read to the end'; old = 'if (all.Length > most) throw'; new = 'if (false) throw' },
    @{ want = 33; name = 'an answer that only trickles in is waited for'; old = 'if (took.ElapsedMilliseconds > limit) throw new TimeoutException("The answer'; new = 'if (false) throw new TimeoutException("The answer' },
    @{ want = 33; name = 'a long list is cut off instead of scrolling'; old = '        Scrolls = Whole > most;'; new = '        Scrolls = false; most = Math.Min(most, Whole);' },
    @{ want = 33; name = 'the list makes the dialog taller than the screen'; old = 'Math.Min(S(420), room - y - S(24) - S(32) - pad)'; new = 'S(420)' },
    @{ want = 33; name = 'the keyboard does not scroll the list'; old = 'if (news != null && news.Key(key)) return true;'; new = '' },
    @{ want = 33; name = 'the mouse wheel scrolls the wrong way'; old = 'carry -= delta / 120.0'; new = 'carry += delta / 120.0' },
    @{ want = 33; name = 'the end of the list can''t be reached'; old = 'Scrolls ? Whole - Height : 0, y)'; new = 'Scrolls ? Whole - Height - step * 3 : 0, y)' },
    @{ want = 33; name = 'the scroll bar moves but the text stays'; old = 'bar.ValueChanged += delegate { sheet.Top = -bar.Value; };'; new = 'bar.ValueChanged += delegate { };' },
    @{ want = 33; name = 'an endless line holds up the window'; old = 'item.Length > 600 ? item.Substring(0, 600) + "…" : item'; new = 'item' },
    @{ want = 33; name = 'the closing line looks like part of the oldest version'; old = 'line.Kind == NewsLine.Sort.Closing ? Fluent.Dim(dark) : Fluent.Ink(dark)'; new = 'Fluent.Ink(dark)' },
    @{ want = 33; name = 'a screen reader is not told the changes'; old = 'new[] { text.Body }.Concat(text.News.Select(line => line.Text))'; new = 'new[] { text.Body }' }
)
$cases = @($cases | Where-Object { -not $Code -or $_.want -eq $Code })
if ($Of -gt 1) { $all = $cases; $cases = @(for ($i = $Part - 1; $i -lt $all.Count; $i += $Of) { $all[$i] }) }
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
        if (-not $p.WaitForExit(240000)) { $p.Kill(); $got = 'TIMEOUT' } else { $got = $p.ExitCode }
    } elseif ($case.want -ne 'BUILD') { $got = "BUILD FAILED: $why" }
    if ("$got" -eq "$($case.want)") { $ok++; "PASS  $n $($case.name): $got" } else { "FAIL  $n $($case.name): wanted $($case.want), got $got" }
}
Stop-Fg @($root)
"RESULT: $ok of $($cases.Count) mistakes were caught"
# The planted copies are only needed while the run lasts (about 30 MB each).
try { Remove-Item $root -Recurse -Force -ErrorAction Stop } catch { "note: some planted copies could not be removed: $($_.Exception.Message)" }
if ($global:FgBad -gt 0) { "FAILED: a test window came to the front"; exit 1 }
if ($cases.Count -eq 0) { "FAILED: no case was chosen"; exit 1 }
if ($ok -ne $cases.Count) { exit 1 }
