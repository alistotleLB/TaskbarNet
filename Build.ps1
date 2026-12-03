$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$framework = Split-Path $compiler
& $compiler /nologo /target:winexe /platform:anycpu /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll /r:System.Core.dll ('/r:' + (Join-Path $framework 'WPF/PresentationFramework.dll')) ('/r:' + (Join-Path $framework 'WPF/PresentationCore.dll')) ('/r:' + (Join-Path $framework 'WPF/UIAutomationClient.dll')) ('/r:' + (Join-Path $framework 'WPF/UIAutomationTypes.dll')) ('/r:' + (Join-Path $framework 'WPF/WindowsBase.dll')) ('/win32manifest:' + (Join-Path $PSScriptRoot 'app.manifest')) ('/out:' + (Join-Path $PSScriptRoot 'TaskbarNet.exe')) (Join-Path $PSScriptRoot 'TaskbarNet.cs')
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
Write-Host "Built $PSScriptRoot/TaskbarNet.exe"


