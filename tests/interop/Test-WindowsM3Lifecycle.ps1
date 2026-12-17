[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Layout,
    [Parameter(Mandatory)][string] $Csc
)

$ErrorActionPreference = 'Stop'
$layoutPath = (Resolve-Path -LiteralPath $Layout).Path
$desktop = Join-Path $layoutPath 'PhoneBridge.Desktop.exe'
$exe = Join-Path $layoutPath 'WindowsM3Lifecycle.exe'
$framework = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
& $Csc /nologo /platform:x64 /target:exe "/out:$exe" "/r:$desktop" "/r:$framework/WindowsBase.dll" "/r:$framework/PresentationCore.dll" `
    (Join-Path $PSScriptRoot 'WindowsM3Lifecycle.cs') (Join-Path $PSScriptRoot 'WindowsM3DirectTransfer.cs') `
    (Join-Path $PSScriptRoot 'WindowsM3Audio.cs')
if ($LASTEXITCODE -ne 0) { throw "M3 lifecycle fixture compiler failed ($LASTEXITCODE)." }
$fixtureRoot = Join-Path $PSScriptRoot '../../target/m3-direct-runs'
$fixturePath = [IO.Path]::GetFullPath((Join-Path $fixtureRoot ([guid]::NewGuid().ToString('N').Substring(0, 12))))
& $exe $fixturePath
if ($LASTEXITCODE -ne 0) { throw "M3 lifecycle fixture failed ($LASTEXITCODE)." }
