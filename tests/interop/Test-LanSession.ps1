[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Csc,
    [Parameter(Mandatory)][string] $JavaHome,
    [string] $Cargo = 'cargo.exe',
    [switch] $Tls12,
    [switch] $MovedAddress,
    [string] $KotlinStdlib
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root 'target/m1-lan-hosted'
$native = Join-Path $root 'target/x86_64-pc-windows-msvc/release'
New-Item -ItemType Directory -Path $out -Force | Out-Null

& $Cargo build --locked -p phonebridge-windows -p phonebridge-android --release --target x86_64-pc-windows-msvc `
    --target-dir (Join-Path $root 'target') --manifest-path (Join-Path $root 'Cargo.toml')
if ($LASTEXITCODE -ne 0) { throw "Rust build failed ($LASTEXITCODE)" }
Copy-Item -LiteralPath @((Join-Path $native 'phonebridge_windows.dll'), (Join-Path $native 'phonebridge_android.dll')) -Destination $out

$desktop = Join-Path $out 'WindowsLanSession.exe'
$interop = Join-Path $root 'windows/src/Interop'
& $Csc /nologo /target:exe /platform:x64 /reference:System.Web.Extensions.dll /reference:System.Runtime.Serialization.dll /reference:System.Xml.dll "/out:$desktop" `
    (Join-Path $interop 'TransferMessage.cs') (Join-Path $interop 'PairFrames.cs') (Join-Path $interop 'PairBindingStore.cs') `
    (Join-Path $interop 'DesktopSession.cs') `
    (Join-Path $interop 'LanTls.cs') `
    (Join-Path $interop 'DesktopLanReceiver.cs') `
    (Join-Path $interop 'DirectLanLease.cs') `
    (Join-Path $interop 'NotificationInbox.cs') `
    (Join-Path $interop 'UdpLanDiscovery.cs') `
    (Join-Path $root 'windows/src/Desktop/Contracts/UiContracts.cs') `
    (Join-Path $PSScriptRoot 'WindowsLanSession.cs')
if ($LASTEXITCODE -ne 0) { throw "C# compile failed ($LASTEXITCODE)" }

$classpath = $out
$sources = @((Join-Path $PSScriptRoot 'NativeSession.java'), (Join-Path $PSScriptRoot 'SessionListener.java'))
if ($MovedAddress) {
    if (!$KotlinStdlib) { throw 'Specify the Kotlin standard-library JAR used by the Android build.' }
    $classes = (Resolve-Path -LiteralPath (Join-Path $root 'android/app/build/tmp/kotlin-classes/debug')).Path
    $classpath = @($out, $classes, (Resolve-Path -LiteralPath $KotlinStdlib).Path) -join [IO.Path]::PathSeparator
    $sources += Join-Path $PSScriptRoot 'UdpRecoveryFixture.java'
}
& (Join-Path $JavaHome 'bin/javac.exe') -cp $classpath -d $out @sources
if ($LASTEXITCODE -ne 0) { throw "Java compile failed ($LASTEXITCODE)" }

$vectors = Get-Content -LiteralPath (Join-Path $root 'contracts/wire/v1/vectors.json') -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
$body = $vectors.notification.payload.body | ConvertTo-Json -Depth 8 -Compress
[IO.File]::WriteAllText((Join-Path $out 'notification-body.json'), $body, [Text.UTF8Encoding]::new($false))

$keyTool = Join-Path $JavaHome 'bin/keytool.exe'
$fixtureId = [guid]::NewGuid()
$p12 = Join-Path $out "fixture-$fixtureId.p12"
$cert = Join-Path $out "fixture-$fixtureId.cer"
try {
    & $keyTool -genkeypair -alias synthetic -keyalg EC -groupname secp256r1 -dname 'CN=PhoneBridge LAN fixture' `
        -validity 1 -storetype PKCS12 -keystore $p12 -storepass phonebridge-test
    if ($LASTEXITCODE -ne 0) { throw "Fixture key generation failed ($LASTEXITCODE)" }
    & $keyTool -exportcert -alias synthetic -keystore $p12 -storepass phonebridge-test -file $cert
    if ($LASTEXITCODE -ne 0) { throw "Fixture certificate export failed ($LASTEXITCODE)" }

    $protocolFlag = if ($Tls12) { '--tls12' } else { '--default' }
    $addressFlag = if ($MovedAddress) { '--move-address' } else { '--default' }
    & (Join-Path $JavaHome 'bin/java.exe') -Xcheck:jni -cp $classpath org.phonebridge.platform.NativeSession `
        (Join-Path $out 'phonebridge_android.dll') $desktop $out --lan $p12 $cert $protocolFlag $addressFlag
    if ($LASTEXITCODE -ne 0) { throw "TLS host fixture failed ($LASTEXITCODE)" }
} finally {
    foreach ($path in $p12, $cert) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
}
