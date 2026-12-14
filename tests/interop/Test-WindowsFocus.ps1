[CmdletBinding()]
param(
    [string] $Csc = "$env:windir/Microsoft.NET/Framework64/v4.0.30319/csc.exe",
    [string] $OutputDirectory = 'target/m0-windows-focus'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$out = [IO.Path]::GetFullPath($OutputDirectory, $root)
$framework = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
$installed = Get-AppxPackage -Name PhoneBridge.M0
if (!$installed) { throw 'Install the PhoneBridge.M0 MSIX first.' }
New-Item -ItemType Directory -Path $out -Force | Out-Null
$exe = Join-Path $out 'WindowsFocusProbe.exe'
& $Csc /nologo /platform:x64 /target:exe /warnaserror+ "/out:$exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll `
    "/r:$framework/WindowsBase.dll" "/r:$framework/UIAutomationClient.dll" "/r:$framework/UIAutomationTypes.dll" `
    (Join-Path $PSScriptRoot 'WindowsFocusProbe.cs')
if ($LASTEXITCODE -ne 0) { throw "Focus fixture build failed ($LASTEXITCODE)." }

& $exe ($installed.PackageFamilyName + '!PhoneBridge') 2>&1 | Tee-Object -FilePath (Join-Path $out 'windows-focus.txt')
if ($LASTEXITCODE -ne 0) { throw "Installed focus probe failed ($LASTEXITCODE)." }
