[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Package,
    [Parameter(Mandatory)][string] $Certificate,
    [Parameter(Mandatory)][string] $SdkBin,
    [Parameter(Mandatory)][string] $Dumpbin,
    [switch] $RequireDirect,
    [version] $PackageVersion
)

$ErrorActionPreference = 'Stop'
$packagePath = (Resolve-Path -LiteralPath $Package).Path
$certificatePath = (Resolve-Path -LiteralPath $Certificate).Path
$target = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../target')).Path
$layout = Join-Path $target ('verify-msix-' + [guid]::NewGuid().ToString('N'))
& "$SdkBin/makeappx.exe" unpack /p $packagePath /d $layout | Out-Null
if ($LASTEXITCODE -ne 0) { throw "MSIX unpack failed ($LASTEXITCODE)." }

try {
    Add-Type -AssemblyName System.Security.Cryptography.Pkcs
    $signed = [IO.File]::ReadAllBytes((Join-Path $layout 'AppxSignature.p7x'))
    if ([Text.Encoding]::ASCII.GetString($signed, 0, 4) -ne 'PKCX') { throw 'Unexpected MSIX signature envelope.' }
    $cms = [Security.Cryptography.Pkcs.SignedCms]::new()
    $cms.Decode($signed[4..($signed.Length - 1)])
    $cms.CheckSignature($true)
    if ($cms.SignerInfos.Count -ne 1) { throw 'Unexpected MSIX signer count.' }
    $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certificatePath)
    if ($cms.SignerInfos[0].Certificate.Thumbprint -cne $cert.Thumbprint) { throw 'MSIX signer differs from the supplied certificate.' }
    $blockMapPath = Join-Path $layout 'AppxBlockMap.xml'
    $blockMapDigest = (Get-FileHash -LiteralPath $blockMapPath).Hash
    if (![Convert]::ToHexString($cms.ContentInfo.Content).Contains($blockMapDigest)) {
        throw 'The signed content did not include the block-map SHA-256.'
    }
    [xml] $blockMap = Get-Content -Raw -LiteralPath $blockMapPath
    $buffer = [byte[]]::new(65536)
    $blockCount = 0
    foreach ($entry in $blockMap.BlockMap.File) {
        $path = [IO.Path]::GetFullPath((Join-Path $layout $entry.Name))
        if (!$path.StartsWith($layout + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The package block map points outside its layout.'
        }
        $inputFile = [IO.File]::OpenRead($path)
        try {
            if ($inputFile.Length -ne [long]$entry.Size) { throw "Invalid block-map size for $($entry.Name)." }
            foreach ($block in $entry.Block) {
                $count = [int][Math]::Min([long]$buffer.Length, $inputFile.Length - $inputFile.Position)
                $inputFile.ReadExactly($buffer, 0, $count)
                $bytes = $buffer
                if ($count -lt $buffer.Length) {
                    $bytes = [byte[]]::new($count)
                    [Array]::Copy($buffer, $bytes, $count)
                }
                $hash = [Security.Cryptography.SHA256]::HashData($bytes)
                if ([Convert]::ToBase64String($hash) -cne $block.Hash) {
                    throw "Invalid payload block hash for $($entry.Name)."
                }
                $blockCount++
            }
            if ($inputFile.Position -ne $inputFile.Length) { throw "Incomplete block map for $($entry.Name)." }
        } finally { $inputFile.Dispose() }
    }
    "blockMapSha256=$blockMapDigest payloadBlocks=$blockCount"
    [xml] $manifest = Get-Content -Raw -LiteralPath (Join-Path $layout 'AppxManifest.xml')
    $expectedVersion = if ($PackageVersion) { $PackageVersion.ToString() }
        elseif ($RequireDirect) { '0.4.0.0' } else { '0.3.0.0' }
    if ($manifest.Package.Identity.Version -ne $expectedVersion -or
        $manifest.Package.Dependencies.TargetDeviceFamily.MinVersion -ne '10.0.22000.0') {
        throw 'Unexpected package identity or Windows minimum.'
    }
    "msixVersion=$($manifest.Package.Identity.Version) minimumWindows=$($manifest.Package.Dependencies.TargetDeviceFamily.MinVersion) cms=verified"
    $exe = Join-Path $layout 'PhoneBridge.Desktop.exe'
    $dll = Join-Path $layout 'phonebridge_windows.dll'
    foreach ($binary in $exe, $dll) {
        $headers = & $Dumpbin /nologo /headers $binary
        if ($LASTEXITCODE -ne 0 -or !($headers -match '8664 machine')) { throw "Unexpected PE architecture for $binary." }
        "pe=x64 file=$([IO.Path]::GetFileName($binary)) sha256=$((Get-FileHash -LiteralPath $binary).Hash)"
    }
    $exports = & $Dumpbin /nologo /exports $dll
    if ($LASTEXITCODE -ne 0 -or !($exports -match '\bpb_session_create_transfer_v1\b') -or
        !($exports -match '\bpb_session_queue_transfer_frame_v1\b')) { throw 'MSIX native library is missing M2 exports.' }
    if ($RequireDirect -and (!($exports -match '\bpb_session_create_direct_v1\b') -or
        !($exports -match '\bpb_session_queue_direct_frame_v1\b'))) { throw 'MSIX native library is missing direct exports.' }
    $probe = Start-Process -FilePath $exe -ArgumentList '--native-probe' -WindowStyle Hidden -Wait -PassThru
    if ($probe.ExitCode -ne 0) { throw "Packaged native probe failed ($($probe.ExitCode))." }
    $result = Join-Path $layout 'self-test.txt'
    $selfTest = Start-Process -FilePath $exe -ArgumentList '--self-test','--report-file',$result -WindowStyle Hidden -Wait -PassThru
    $expectedTests = if ($RequireDirect) { 25 } else { 20 }
    if ($selfTest.ExitCode -ne 0 -or !(Select-String -LiteralPath $result -SimpleMatch "SUMMARY: passed=$expectedTests, failed=0")) {
        Get-Content -LiteralPath $result
        throw "Packaged WPF self-test failed ($($selfTest.ExitCode))."
    }
    Get-Content -LiteralPath $result
    "msixSha256=$((Get-FileHash -LiteralPath $packagePath).Hash)"
    "certificateSha256=$((Get-FileHash -LiteralPath $certificatePath).Hash)"
} finally {
    $resolved = (Resolve-Path -LiteralPath $layout).Path
    if ($resolved.StartsWith($target + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
