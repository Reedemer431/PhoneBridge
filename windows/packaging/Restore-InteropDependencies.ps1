[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$directory = Join-Path $root 'target/m1-deps'
$name = 'bouncycastle.cryptography.2.6.2.nupkg'
$archive = Join-Path $directory $name
$expectedSHA256 = '623936FB1FD171579C706390390711282898CF2C759A5167852E5AB82208F8CB'
New-Item -ItemType Directory -Force -Path $directory | Out-Null

function Test-Archive {
    (Test-Path -LiteralPath $archive) -and (Get-FileHash -LiteralPath $archive).Hash -eq $expectedSHA256
}

if (!(Test-Archive)) {
    $download = Join-Path $directory ([Guid]::NewGuid().ToString('N') + '.download')
    try {
        Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/bouncycastle.cryptography/2.6.2/$name" -OutFile $download
        if ((Get-FileHash -LiteralPath $download).Hash -ne $expectedSHA256) { throw 'Bouncy Castle NuGet digest mismatch.' }
        Move-Item -LiteralPath $download -Destination $archive -Force
    } finally {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $entry = $zip.GetEntry('lib/net461/BouncyCastle.Cryptography.dll')
    if ($null -eq $entry) { throw 'Expected Bouncy Castle net461 runtime in the NuGet archive.' }
    $destination = Join-Path $directory 'BouncyCastle.Cryptography.dll'
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination, $true)
} finally {
    $zip.Dispose()
}
