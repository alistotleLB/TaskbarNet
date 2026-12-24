# Shared by the test scripts. They empty their work folders before a run, and -Work, -Out and -Target can name any folder:
# so a folder is only ever emptied when it is new, empty, or marked as one that these scripts made themselves.
$script:WorkMark = '.taskbarnet-test-folder'
function Assert-TestFolder([string]$Folder) {
    # A folder on the way that was pointed somewhere else (a junction or link) would empty that other place.
    for ($part = [IO.Path]::GetFullPath($Folder); $part; $part = [IO.Path]::GetDirectoryName($part)) {
        if ([IO.Directory]::Exists($part) -and ([IO.File]::GetAttributes($part) -band [IO.FileAttributes]::ReparsePoint)) { throw "The test does not empty $Folder, because $part leads somewhere else." }
    }
    if (-not (Test-Path -LiteralPath $Folder)) { return }
    if (-not (Test-Path -LiteralPath $Folder -PathType Container)) { throw "Not a folder: $Folder" }
    $own = [IO.Path]::GetFullPath((Join-Path $env:TEMP 'TaskbarNet-tests')) + '\'
    if ([IO.Path]::GetFullPath($Folder).StartsWith($own, [StringComparison]::OrdinalIgnoreCase)) { return }   # everything in there is made by these scripts
    if (@(Get-ChildItem -LiteralPath $Folder -Force).Count -gt 0 -and -not (Test-Path -LiteralPath (Join-Path $Folder $script:WorkMark))) { throw "The test would empty $Folder, and there are files in it that it did not make. Name a new or empty folder." }
}
# Makes the folder if needed (emptied first with -Clear) and marks it.
function Use-TestFolder([string]$Folder, [switch]$Clear) {
    Assert-TestFolder $Folder
    if ($Clear -and (Test-Path -LiteralPath $Folder)) { Remove-Item -LiteralPath $Folder -Recurse -Force }
    $null = New-Item -ItemType Directory -Force $Folder
    $null = New-Item -ItemType File -Force (Join-Path $Folder $script:WorkMark)
}
# The install test and the installer's pictures both use the one test identity (TaskbarNetTest) of this account: they take turns.
function Enter-TestTurn([int]$Minutes = 15) {
    $file = Join-Path $env:TEMP 'TaskbarNet-tests\identity.lock'
    $null = New-Item -ItemType Directory -Force (Split-Path $file)
    $until = [DateTime]::Now.AddMinutes($Minutes); $said = $false
    while ($true) {
        try { $global:TestTurn = [IO.File]::Open($file, 'OpenOrCreate', 'ReadWrite', 'None'); return }
        catch [IO.IOException] {
            if ([DateTime]::Now -gt $until) { throw 'Another test has been using the test identity for too long.' }
            if (-not $said) { $said = $true; Write-Host 'Waiting for another install test to end...' }
            Start-Sleep -Seconds 2
        }
    }
}
function Exit-TestTurn { if ($global:TestTurn) { $global:TestTurn.Dispose(); $global:TestTurn = $null } }
