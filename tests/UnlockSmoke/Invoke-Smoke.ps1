<#
.SYNOPSIS
Checks native unlocking exclusively against newly created fixtures and owned helper processes
.PARAMETER Platform
Architecture of the fixture holders; the application remains AnyCPU
.PARAMETER CoreOnly
Exercise native operations with the current token without requesting UAC
.PARAMETER Elevated
Request one UAC prompt for the fixture harness instead of prompting for every service batch
.PARAMETER ElevationBoundary
Keep the harness unelevated and verify one real worker batch, requesting UAC only when needed
.PARAMETER QueryPath
Run only a read-only production query against an explicitly supplied local file
#>
param([ValidateSet('x86','x64')][string]$Platform = 'x64', [switch]$CoreOnly, [switch]$Elevated, [switch]$ElevationBoundary, [string]$QueryPath)
$ErrorActionPreference = 'Stop'
if ($ElevationBoundary -and ($CoreOnly -or $Elevated)) { throw 'ElevationBoundary must run without CoreOnly or Elevated' }
if ($QueryPath -and ($CoreOnly -or $Elevated -or $ElevationBoundary)) { throw 'QueryPath must run alone without elevation' }
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$build = Join-Path $root 'src\Win10ExplorerKit\bin\Release\net48'
$workspace = Join-Path $root ('.work\unlock-smoke-' + [Guid]::NewGuid().ToString('N'))
$runner = Join-Path $workspace 'runner'
$product = Join-Path $runner 'product'
New-Item -ItemType Directory -Path $product | Out-Null
Copy-Item -LiteralPath (Join-Path $build 'Win10ExplorerKit.exe') -Destination $product
Get-ChildItem -LiteralPath $build -Filter '*.dll' | Copy-Item -Destination $product
Copy-Item -LiteralPath (Join-Path $build 'Win10ExplorerKit.exe.config') -Destination $runner
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $compiler /nologo /target:exe /platform:anycpu "/out:$runner\Win10ExplorerKit.Tests.exe" "/reference:$build\Win10ExplorerKit.exe" (Join-Path $PSScriptRoot 'Host.cs')
if ($LASTEXITCODE -ne 0) { throw 'Unlock harness compilation failed' }
Move-Item -LiteralPath (Join-Path $runner 'Win10ExplorerKit.Tests.exe') -Destination (Join-Path $runner 'Win10ExplorerKit.exe')
& $compiler /nologo /target:exe "/platform:$Platform" "/out:$workspace\Holder.exe" (Join-Path $PSScriptRoot 'Holder.cs')
if ($LASTEXITCODE -ne 0) { throw 'Fixture holder compilation failed' }
& $compiler /nologo /target:library /platform:anycpu "/out:$workspace\Fixture.dll" (Join-Path $PSScriptRoot 'Fixture.cs')
if ($LASTEXITCODE -ne 0) { throw 'Fixture module compilation failed' }
$arguments = @()
if ($CoreOnly) { $arguments += '--core-only' }
if ($ElevationBoundary) { $arguments += '--elevation-boundary' }
if ($QueryPath) { $arguments += @('--query', $QueryPath) }
if ($Elevated) {
    $start = @{ FilePath = (Join-Path $runner 'Win10ExplorerKit.exe'); Verb = 'RunAs'; WindowStyle = 'Hidden'; PassThru = $true; Wait = $true }
    if ($arguments.Count) { $start.ArgumentList = $arguments }
    $process = Start-Process @start
    try { $exitCode = $process.ExitCode } finally { $process.Dispose() }
    if (Test-Path -LiteralPath (Join-Path $workspace 'report.txt')) { Get-Content -LiteralPath (Join-Path $workspace 'report.txt') }
} else {
    & (Join-Path $runner 'Win10ExplorerKit.exe') @arguments
    $exitCode = $LASTEXITCODE
}
if ($exitCode -ne 0) { throw "Unlock smoke failed: $workspace" }
Write-Host "Unlock smoke passed: $workspace"
