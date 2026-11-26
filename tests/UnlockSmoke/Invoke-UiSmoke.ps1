<#
.SYNOPSIS
Renders the production unlock page with synthetic data and checks row virtualization
#>
param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$build = Join-Path $root 'src\Win10ExplorerKit\bin\Release\net48'
$workspace = Join-Path $root ('.work\unlock-ui-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workspace | Out-Null
Copy-Item -LiteralPath (Join-Path $build 'Win10ExplorerKit.exe') -Destination $workspace
Copy-Item -LiteralPath (Join-Path $build 'Win10ExplorerKit.exe.config') -Destination (Join-Path $workspace 'Win10ExplorerKit.Tests.exe.config')
Get-ChildItem -LiteralPath $build -Filter '*.dll' | Copy-Item -Destination $workspace
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$references = @('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') | ForEach-Object { '/reference:' + (Join-Path $framework ('WPF\' + $_)) }
$references += Get-ChildItem -LiteralPath $build -Filter '*.dll' | ForEach-Object { '/reference:' + $_.FullName }
& (Join-Path $framework 'csc.exe') /nologo /target:exe /platform:anycpu /reference:System.Xaml.dll @references "/reference:$build\Win10ExplorerKit.exe" "/out:$workspace\Win10ExplorerKit.Tests.exe" (Join-Path $PSScriptRoot 'Ui.cs')
if ($LASTEXITCODE -ne 0) { throw 'UI harness compilation failed' }
& (Join-Path $workspace 'Win10ExplorerKit.Tests.exe') $workspace (Join-Path $root 'src\Win10ExplorerKit\App.xaml')
if ($LASTEXITCODE -ne 0) { throw "UI checks failed: $workspace" }
Get-Content -LiteralPath (Join-Path $workspace 'report.txt')
Write-Host "UI render checks passed: $workspace"
