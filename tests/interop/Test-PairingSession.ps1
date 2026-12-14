[CmdletBinding()]
param([Parameter(Mandatory)][string] $Csc)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root 'target/m1-hosted-pairing'
New-Item -ItemType Directory -Force $out | Out-Null
& (Join-Path $root 'windows/packaging/Restore-InteropDependencies.ps1')
$bc = Join-Path $root 'target/m1-deps/BouncyCastle.Cryptography.dll'
Copy-Item -LiteralPath $bc -Destination $out
$code = Join-Path $root 'windows/src/Interop'
$sources = 'LanTls.cs', 'PairFrames.cs', 'PairBindingStore.cs', 'ManualPairing.cs', 'DesktopPairing.cs' |
    ForEach-Object { Join-Path $code $_ }
$exe = Join-Path $out 'WindowsPairingSession.exe'
& $Csc /nologo /target:exe /platform:x64 /reference:System.Runtime.Serialization.dll /reference:System.Xml.dll `
    /reference:System.Web.Extensions.dll "/reference:$bc" "/out:$exe" @sources (Join-Path $PSScriptRoot 'WindowsPairingSession.cs')
if ($LASTEXITCODE -ne 0) { throw "Pairing fixture compiler failed ($LASTEXITCODE)" }
& $exe (Join-Path $root 'contracts/wire/v1/pairing-vectors.json') $out
if ($LASTEXITCODE -ne 0) { throw "Pairing fixture failed ($LASTEXITCODE)" }
