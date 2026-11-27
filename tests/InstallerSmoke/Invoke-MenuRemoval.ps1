<#
.SYNOPSIS
Verifies installer menu removal with process-local registry isolation
.DESCRIPTION
Build the application first. Each child uses a disposable registry root and
isolated files under .work; no installed menus, startup entries or settings are changed.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$build = Join-Path $root 'src\Win10ExplorerKit\bin\Release\net48'
if (-not (Test-Path -LiteralPath (Join-Path $build 'Win10ExplorerKit.exe'))) { throw 'Run scripts/Build.ps1 first' }
$workspace = Join-Path $root ('.work\menu-removal-' + [Guid]::NewGuid().ToString('N'))
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
$platforms = if ([Environment]::Is64BitOperatingSystem) { @('x64', 'x86') } else { @('x86') }
foreach ($platform in $platforms) {
    $destination = Join-Path $workspace $platform
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Get-ChildItem -LiteralPath $build -File | Where-Object { $_.Extension -in @('.exe','.dll','.config') } |
        Copy-Item -Destination $destination
    Copy-Item -LiteralPath (Join-Path $build 'Win10ExplorerKit.exe.config') -Destination (Join-Path $destination 'Win10ExplorerKit.Tests.exe.config')
    $hostPath = Join-Path $destination 'Win10ExplorerKit.Tests.exe'
    & $compiler /nologo /target:exe "/platform:$platform" "/out:$hostPath" "/reference:$build\Win10ExplorerKit.exe" (Join-Path $PSScriptRoot 'MenuRemoval.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Menu-removal host compilation failed' }
    & $hostPath
    if ($LASTEXITCODE -ne 0) { throw "Menu-removal checks failed: $platform" }
}
Write-Host 'Installer menu-removal checks passed'
