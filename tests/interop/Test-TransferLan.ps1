[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Csc,
    [Parameter(Mandatory)][string] $JavaHome,
    [string] $Cargo = 'cargo.exe',
    [ValidateRange(1, 9223372036854775807)][long] $Bytes = 1048593,
    [string] $ReceiveDirectory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$out = Join-Path $root 'target/m2-transfer-lan'
$native = Join-Path $root 'target/x86_64-pc-windows-msvc/release'
New-Item -ItemType Directory -Path $out -Force | Out-Null

& $Cargo build --locked -p phonebridge-windows -p phonebridge-android --release --target x86_64-pc-windows-msvc `
    --target-dir (Join-Path $root 'target') --manifest-path (Join-Path $root 'Cargo.toml')
if ($LASTEXITCODE -ne 0) { throw "Rust build failed ($LASTEXITCODE)" }
Copy-Item -LiteralPath @((Join-Path $native 'phonebridge_windows.dll'), (Join-Path $native 'phonebridge_android.dll')) -Destination $out

$desktop = Join-Path $out 'WindowsTransferSession.exe'
$interop = Join-Path $root 'windows/src/Interop'
& $Csc /nologo /target:exe /platform:x64 /reference:System.Web.Extensions.dll /reference:System.Runtime.Serialization.dll /reference:System.Xml.dll "/out:$desktop" `
    (Join-Path $interop 'DesktopSession.cs') (Join-Path $interop 'DesktopReceiveFile.cs') `
    (Join-Path $interop 'TransferMessage.cs') (Join-Path $interop 'PairFrames.cs') (Join-Path $interop 'PairBindingStore.cs') `
    (Join-Path $interop 'LanTls.cs') (Join-Path $PSScriptRoot 'WindowsTransferSession.cs')
if ($LASTEXITCODE -ne 0) { throw "C# compile failed ($LASTEXITCODE)" }

& (Join-Path $JavaHome 'bin/javac.exe') -d $out `
    (Join-Path $PSScriptRoot 'NativeSession.java') (Join-Path $PSScriptRoot 'SessionListener.java')
if ($LASTEXITCODE -ne 0) { throw "Java compile failed ($LASTEXITCODE)" }

$keyTool = Join-Path $JavaHome 'bin/keytool.exe'
$fixtureId = [guid]::NewGuid()
$p12 = Join-Path $out "fixture-$fixtureId.p12"
$cert = Join-Path $out "fixture-$fixtureId.cer"
$receiveRoot = $null
try {
    & $keyTool -genkeypair -alias synthetic -keyalg EC -groupname secp256r1 -dname 'CN=PhoneBridge transfer fixture' `
        -validity 1 -storetype PKCS12 -keystore $p12 -storepass phonebridge-test
    if ($LASTEXITCODE -ne 0) { throw "Fixture key generation failed ($LASTEXITCODE)" }
    & $keyTool -exportcert -alias synthetic -keystore $p12 -storepass phonebridge-test -file $cert
    if ($LASTEXITCODE -ne 0) { throw "Fixture certificate export failed ($LASTEXITCODE)" }
    $commandArgs = @((Join-Path $out 'phonebridge_android.dll'), $desktop, $out, '--transfer-lan', $p12, $cert, "$Bytes")
    if ($ReceiveDirectory) {
        $parent = Get-Item -LiteralPath $ReceiveDirectory
        if (!$parent.PSIsContainer -or $parent.PSProvider.Name -ne 'FileSystem') { throw 'Choose a receive directory on a filesystem.' }
        $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($parent.FullName))
        if ($drive.AvailableFreeSpace - $Bytes -lt 268435456) { throw 'Insufficient temporary storage for one full receive object.' }
        $receiveRoot = Join-Path $parent.FullName "PhoneBridge-TransferFixture-$fixtureId"
        New-Item -ItemType Directory -Path $receiveRoot | Out-Null
        $commandArgs += $receiveRoot
    }
    & (Join-Path $JavaHome 'bin/java.exe') -Xmx64m -Xcheck:jni -cp $out org.phonebridge.platform.NativeSession @commandArgs
    if ($LASTEXITCODE -ne 0) { throw "Transfer TLS fixture failed ($LASTEXITCODE)" }
} finally {
    foreach ($path in $p12, $cert) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    if ($receiveRoot -and (Test-Path -LiteralPath $receiveRoot) -and !(Get-ChildItem -LiteralPath $receiveRoot -Force)) {
        Remove-Item -LiteralPath $receiveRoot
    }
}
