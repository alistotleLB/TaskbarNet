# Proves that the new self-test checks (20, 21) and the build guard can fail: each case is a copy of the source
# with one deliberate mistake, built in a work folder, which must end with the expected code.
param([string]$Project = (Split-Path $PSScriptRoot), [string]$Work = (Join-Path $env:TEMP 'TaskbarNet-tests\neg'))
. (Join-Path $PSScriptRoot 'Foreground.ps1')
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
    @{ want = 20; name = 'a meter running as administrator saves settings in the user folder'; old = 'if (installed) return admin ? beside : roaming;'; new = 'if (installed) return roaming;' },
    @{ want = 21; name = 'no percentage while downloading'; old = ' + Percent + "%";'; new = ';' },
    @{ want = 21; name = '"Restart to update" can be pressed before the download is complete'; old = 'restart, true, phase == Updates.Phase.Downloading));'; new = 'restart, true, false));' },
    @{ want = 21; name = 'a failed download is not reported'; old = 'DownloadFailed = true; return Phase.Available;'; new = 'return Phase.Available;' },
    @{ want = 21; name = 'the wrong file is accepted as the installer'; old = 'if (!sent.SequenceEqual(kept) || !IsSetup(real, Latest)) throw'; new = 'if (!sent.SequenceEqual(kept)) throw' },
    @{ want = 21; name = 'an unencrypted address is trusted'; old = '|| address.Scheme != "https") return false;'; new = ') return false;' },
    @{ want = 21; name = 'a failed later check throws the waiting update away'; old = 'else if (result == Phase.Failed && Fetched()) result = Phase.Ready;'; new = '' },
    @{ want = 21; name = 'a portable copy does not say that it does not update itself'; old = " This is a portable copy: it tells you about a new version but doesn't update itself."; new = '' }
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
