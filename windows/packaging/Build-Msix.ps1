[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $MSBuild,
    [Parameter(Mandatory)][string] $SdkBin,
    [string] $Cargo = 'cargo.exe',
    [string] $OutputDirectory,
    [string] $CertificateThumbprint,
    [switch] $CreateDevelopmentCertificate,
    [switch] $IncludeTestFeatures
)

$ErrorActionPreference = 'Stop'
if ($CertificateThumbprint -and $CreateDevelopmentCertificate) {
    throw 'Select either a certificate thumbprint or an ephemeral development signing certificate.'
}
$windowsRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $windowsRoot
$output = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory, $repoRoot) } else { Join-Path $repoRoot 'target/m4-r1/delivery/windows' }
$layout = Join-Path $output ('layout-' + [guid]::NewGuid())
$packageLayout = Join-Path $layout 'package'
$makeAppx = Join-Path $SdkBin 'makeappx.exe'
$signTool = Join-Path $SdkBin 'signtool.exe'
$packageName = if ($CertificateThumbprint -or $CreateDevelopmentCertificate) {
    'PhoneBridge-2.0-x64.msix'
} else {
    'PhoneBridge-2.0-x64.unsigned.msix'
}
$package = Join-Path $output $packageName

function Assert-NativeToolSucceeded([string] $Name) {
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
}

function New-EphemeralSigningCertificate {
    $publisher = 'CN=PhoneBridge M0 Development'
    $key = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            $publisher, $key, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $usage = [Security.Cryptography.X509Certificates.X509KeyUsageFlags]::DigitalSignature
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new($usage, $true))
        $oids = [Security.Cryptography.OidCollection]::new()
        [void]$oids.Add([Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids, $true))
        $now = [DateTimeOffset]::UtcNow
        return $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddDays(30))
    } finally {
        $key.Dispose()
    }
}

$assets = Join-Path $packageLayout 'Assets'
New-Item -ItemType Directory -Path $assets -Force | Out-Null
try {
    & (Join-Path $PSScriptRoot 'Build-DesktopPayload.ps1') -MSBuild $MSBuild -Cargo $Cargo `
        -BuildDirectory $layout -PayloadDirectory $packageLayout -IncludeTestFeatures:$IncludeTestFeatures
    if ($IncludeTestFeatures) {
        $desktop = Join-Path $packageLayout 'PhoneBridge.Desktop.exe'
        $probe = Start-Process -FilePath $desktop -ArgumentList '--native-probe' -WindowStyle Hidden -Wait -PassThru
        if ($probe.ExitCode -ne 0) { throw "WPF P/Invoke probe exited with $($probe.ExitCode)." }
    }

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'AppxManifest.xml') -Destination $packageLayout
    # PNG assets exported from docs/brand/icon-f.svg alongside the application ICO.
    foreach ($logo in 'StoreLogo', 'Square44x44Logo', 'Square150x150Logo') {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot "Assets/$logo.png") -Destination $assets
    }

    $stagedPackage = Join-Path $layout $packageName
    & $makeAppx pack /d $packageLayout /p $stagedPackage
    Assert-NativeToolSucceeded 'MakeAppx'
    if ($CertificateThumbprint) {
        & $signTool sign /fd SHA256 /sha1 $CertificateThumbprint $stagedPackage
        Assert-NativeToolSucceeded 'SignTool'
    } elseif ($CreateDevelopmentCertificate) {
        $certificate = New-EphemeralSigningCertificate
        try {
            $pfx = Join-Path $layout 'development-signing.pfx'
            $password = [guid]::NewGuid().ToString('N')
            $pfxType = [Security.Cryptography.X509Certificates.X509ContentType]::Pfx
            [IO.File]::WriteAllBytes($pfx, $certificate.Export($pfxType, $password))
            & $signTool sign /fd SHA256 /f $pfx /p $password $stagedPackage
            Assert-NativeToolSucceeded 'SignTool'
            $certType = [Security.Cryptography.X509Certificates.X509ContentType]::Cert
            [IO.File]::WriteAllBytes((Join-Path $output 'PhoneBridge-M4-Development.cer'), $certificate.Export($certType))
        } finally {
            $certificate.Dispose()
        }
    }
    Copy-Item -LiteralPath $stagedPackage -Destination $package -Force
    Get-FileHash -LiteralPath $package -Algorithm SHA256
} finally {
    $resolved = (Resolve-Path -LiteralPath $layout).Path
    $allowed = (Resolve-Path -LiteralPath $output).Path + [IO.Path]::DirectorySeparatorChar
    if ($resolved.StartsWith($allowed, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
