[CmdletBinding()]
param([Parameter(Mandatory)][string] $Csc)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root 'target/m1-startup-fixture'
New-Item -ItemType Directory -Force $out | Out-Null
$exe = Join-Path $out 'WindowsStartupStatus.exe'
& $Csc /nologo /target:exe /define:PHONEBRIDGE_TEST_FEATURES /main:WindowsStartupStatus "/out:$exe" `
    (Join-Path $root 'windows/src/Interop/DesktopBootstrap.cs') `
    (Join-Path $root 'windows/src/Desktop/Contracts/UiContracts.cs') `
    (Join-Path $root 'windows/src/Desktop/Services/LiveHostUnavailableGateway.cs') `
    (Join-Path $PSScriptRoot 'WindowsStartupStatus.cs')
if ($LASTEXITCODE -ne 0) { throw "Startup fixture compiler failed ($LASTEXITCODE)" }
& $exe
if ($LASTEXITCODE -ne 0) { throw "Startup fixture failed ($LASTEXITCODE)" }
