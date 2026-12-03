$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$framework = Split-Path $compiler
$source = Join-Path $PSScriptRoot 'TaskbarNet.cs'
$exe = Join-Path $PSScriptRoot 'TaskbarNet.exe'
$icon = Join-Path $PSScriptRoot 'TaskbarNet.ico'

# Every message is the app's own dialog (AppDialog), never a Windows message box. Stop the build if one comes back.
if (Select-String -LiteralPath $source -Pattern 'MessageBox\.Show' -Quiet) { throw 'TaskbarNet.cs uses a Windows message box. Use AppDialog.Show instead.' }

function Compile {
    $arguments = @('/nologo', '/target:winexe', '/platform:anycpu', '/optimize+', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Xml.dll', '/r:System.Core.dll',
        ('/r:' + (Join-Path $framework 'WPF/PresentationFramework.dll')), ('/r:' + (Join-Path $framework 'WPF/PresentationCore.dll')),
        ('/r:' + (Join-Path $framework 'WPF/UIAutomationClient.dll')), ('/r:' + (Join-Path $framework 'WPF/UIAutomationTypes.dll')), ('/r:' + (Join-Path $framework 'WPF/WindowsBase.dll')),
        ('/win32manifest:' + (Join-Path $PSScriptRoot 'app.manifest')),
        # What's new is read from CHANGELOG.md, the one source, carried inside the app.
        ('/resource:' + (Join-Path $PSScriptRoot 'CHANGELOG.md') + ',CHANGELOG.md'))
    if (Test-Path -LiteralPath $icon) { $arguments += '/win32icon:' + $icon }
    $arguments += '/out:' + $exe
    $arguments += $source
    & $compiler $arguments
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed. (If the error names TaskbarNet.ico, delete that file and build again: the build redraws it.)' }
}

Compile

# The icon is drawn by the app's own code (AppIcon in TaskbarNet.cs). Ask the fresh build for it (no window opens);
# if the drawing changed, or the icon file is missing, save the new file and build once more so the app carries it.
$fresh = Join-Path ([IO.Path]::GetTempPath()) ('TaskbarNet-icon-' + $PID + '.ico')
try {
    $made = Start-Process -FilePath $exe -ArgumentList '--make-icon', ('"' + $fresh + '"') -PassThru -WindowStyle Hidden
    $null = $made.Handle   # keeps the exit code readable after the process ends
    if (-not $made.WaitForExit(30000)) { try { $made.Kill() } catch { }; throw 'The build could not draw its icon (--make-icon did not finish in 30 seconds).' }
    if ($made.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $fresh)) { throw 'The build could not draw its icon (--make-icon failed).' }
    if (-not (Test-Path -LiteralPath $icon) -or (Get-FileHash -LiteralPath $fresh).Hash -ne (Get-FileHash -LiteralPath $icon).Hash) {
        Copy-Item -LiteralPath $fresh -Destination $icon -Force
        Compile
        Write-Host 'Icon redrawn: TaskbarNet.ico updated and built in.'
    }
} finally {
    if (Test-Path -LiteralPath $fresh) { Remove-Item -LiteralPath $fresh -Force }
}
Write-Host "Built $exe"
