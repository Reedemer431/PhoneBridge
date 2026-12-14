#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $MSBuild,
    [string] $Cargo = 'cargo.exe',
    [string] $OutputDirectory = 'target/release/windows'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $repoRoot)
$stage = Join-Path $output ('zip-build-' + [guid]::NewGuid().ToString('N'))
$payload = Join-Path $stage 'payload'
New-Item -ItemType Directory -Path $stage -Force | Out-Null

try {
    & (Join-Path $PSScriptRoot 'Build-DesktopPayload.ps1') -MSBuild $MSBuild -Cargo $Cargo `
        -BuildDirectory $stage -PayloadDirectory $payload
    $desktop = Get-Item -LiteralPath (Join-Path $payload 'PhoneBridge.Desktop.exe')
    $version = $desktop.VersionInfo.FileVersion
    if ($version -notmatch '^\d+(\.\d+){3}$') { throw 'The desktop EXE has no valid file version.' }

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Start-Here.zh-CN.txt') -Destination $payload
    $name = "PhoneBridge-$version-win-x64.zip"
    $stagedZip = Join-Path $stage $name
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $stagedZip, [IO.Compression.CompressionLevel]::NoCompression, $false)
    $verified = Join-Path $stage 'verified'
    Expand-Archive -LiteralPath $stagedZip -DestinationPath $verified
    foreach ($file in Get-ChildItem -LiteralPath $payload -File) {
        $extracted = Join-Path $verified $file.Name
        if (!(Test-Path -LiteralPath $extracted -PathType Leaf) -or
            (Get-FileHash -LiteralPath $extracted).Hash -cne (Get-FileHash -LiteralPath $file.FullName).Hash) {
            throw "ZIP extraction did not reproduce $($file.Name)."
        }
    }
    $zip = Join-Path $output $name
    [IO.File]::Move($stagedZip, $zip, $true)
    Get-FileHash -LiteralPath $zip -Algorithm SHA256
} finally {
    $resolvedStage = (Resolve-Path -LiteralPath $stage).Path
    $outputPrefix = (Resolve-Path -LiteralPath $output).Path.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    if ($resolvedStage.StartsWith($outputPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
