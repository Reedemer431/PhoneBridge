[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $MSBuild,
    [Parameter(Mandatory)][string] $Cargo,
    [Parameter(Mandatory)][string] $BuildDirectory,
    [Parameter(Mandatory)][string] $PayloadDirectory,
    [switch] $IncludeTestFeatures
)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $windowsRoot 'src/Desktop/PhoneBridge.Desktop.csproj'
$targets = Join-Path $windowsRoot 'src/Interop/PhoneBridge.Native.targets'
$BuildDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BuildDirectory)
$desktopOutput = Join-Path $BuildDirectory 'desktop'
$desktopIntermediate = (Join-Path $BuildDirectory 'obj') + '/'

& (Join-Path $PSScriptRoot 'Restore-InteropDependencies.ps1')
& $MSBuild $project /nologo /v:minimal /t:Build /p:Configuration=Release /p:Platform=x64 /p:UseSharedCompilation=false `
    "/p:OutputPath=$desktopOutput" "/p:BaseIntermediateOutputPath=$desktopIntermediate" `
    "/p:CustomBeforeMicrosoftCommonTargets=$targets" "/p:PhoneBridgeCargo=$Cargo" `
    "/p:PhoneBridgeTestFeatures=$($IncludeTestFeatures.IsPresent)"
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed with exit code $LASTEXITCODE." }

New-Item -ItemType Directory -Path $PayloadDirectory -Force | Out-Null
Get-ChildItem -LiteralPath $desktopOutput -File | Where-Object Extension -in '.exe','.dll','.config' |
    Copy-Item -Destination $PayloadDirectory
Copy-Item -LiteralPath (Join-Path $desktopOutput 'PhoneBridge-使用说明.txt') -Destination $PayloadDirectory
foreach ($name in 'PhoneBridge.Desktop.exe', 'phonebridge_windows.dll', 'BouncyCastle.Cryptography.dll', 'PhoneBridge-使用说明.txt') {
    if (!(Test-Path -LiteralPath (Join-Path $PayloadDirectory $name) -PathType Leaf)) {
        throw "Desktop build did not produce $name."
    }
}
