[CmdletBinding()]
param(
    [string] $Cargo = 'cargo.exe',
    [string] $Java = 'java.exe',
    [string] $Javac = 'javac.exe',
    [string] $Csc = "$env:windir/Microsoft.NET/Framework64/v4.0.30319/csc.exe"
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root 'target/m0-hosted-session'
$abi = 'x86_64-pc-windows-msvc'
$target = Join-Path $root 'target'
$native = Join-Path $target "$abi/release"
New-Item -ItemType Directory -Path $out -Force | Out-Null

& $Cargo build --locked -p phonebridge-windows -p phonebridge-android --release --target $abi `
    --target-dir $target --manifest-path (Join-Path $root 'Cargo.toml')
if ($LASTEXITCODE -ne 0) { throw "Rust build failed ($LASTEXITCODE)" }
Copy-Item -LiteralPath @((Join-Path $native 'phonebridge_windows.dll'), (Join-Path $native 'phonebridge_android.dll')) -Destination $out

$windows = Join-Path $out 'WindowsSession.exe'
& $Csc /nologo /target:exe /platform:x64 /warnaserror+ "/out:$windows" `
    (Join-Path $root 'windows/src/Interop/DesktopSession.cs') (Join-Path $PSScriptRoot 'WindowsSession.cs')
if ($LASTEXITCODE -ne 0) { throw "C# compile failed ($LASTEXITCODE)" }

& $Javac -d $out (Join-Path $PSScriptRoot 'NativeSession.java') (Join-Path $PSScriptRoot 'SessionListener.java')
if ($LASTEXITCODE -ne 0) { throw "Java compile failed ($LASTEXITCODE)" }

$utf8 = [Text.UTF8Encoding]::new($false)
$data = Get-Content -LiteralPath (Join-Path $root 'contracts/wire/v1/vectors.json') -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
$body = $data.notification.payload.body | ConvertTo-Json -Depth 12 -Compress
[IO.File]::WriteAllText((Join-Path $out 'notification-body.json'), $body, $utf8)
foreach ($name in 'incompatibleHello', 'versionError') {
    $entry = $data[$name]
    $prefix = [Convert]::FromHexString($entry.prefixAndKindHex)
    $payload = $utf8.GetBytes(($entry.payload | ConvertTo-Json -Depth 12 -Compress))
    $headerLength = [Convert]::ToUInt32($entry.prefixAndKindHex.Substring(0, 8), 16)
    if ($headerLength -ne $payload.Length + 1 -or $prefix[4] -ne 1) {
        throw "Shared vector header does not match its payload: $name"
    }
    [IO.File]::WriteAllBytes((Join-Path $out "$name.bin"), [byte[]]($prefix + $payload))
}

& $Java -Xcheck:jni -cp $out org.phonebridge.platform.NativeSession `
    (Join-Path $out 'phonebridge_android.dll') $windows $out
if ($LASTEXITCODE -ne 0) { throw "Host interop failed ($LASTEXITCODE)" }
