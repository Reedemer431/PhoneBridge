[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Package,
    [Parameter(Mandatory)][string] $Csc,
    [Parameter(Mandatory)][string] $SdkBin,
    [switch] $Transfer,
    [switch] $TraySwitch,
    [switch] $TrayControl,
    [switch] $PublicationRecovery
)

$ErrorActionPreference = 'Stop'
$packagePath = (Resolve-Path -LiteralPath $Package).Path
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$work = Join-Path $root ('target/m2-live/live-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path (Split-Path -Parent $work) -Force | Out-Null
$null = New-Item -ItemType Directory -Path $work
$layout = Join-Path $work 'layout'
& "$SdkBin/makeappx.exe" unpack /p $packagePath /d $layout
if ($LASTEXITCODE -ne 0) { throw "MSIX unpack failed ($LASTEXITCODE)." }

$framework = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8'
$fixture = Join-Path $layout 'WindowsLiveDesktop.exe'
$desktop = Join-Path $layout 'PhoneBridge.Desktop.exe'
& $Csc /nologo /target:exe /platform:x64 "/out:$layout/WindowsIndependentEditor.exe" /r:System.Windows.Forms.dll /r:System.Drawing.dll (Join-Path $PSScriptRoot 'WindowsIndependentEditor.cs')
if ($LASTEXITCODE -ne 0) { throw 'Independent editor compilation failed.' }
$compile = @(
    '/nologo', '/platform:x64', '/target:exe', '/codepage:65001', '/main:WindowsLiveDesktop', "/out:$fixture"
    "/r:$desktop", '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Web.Extensions.dll'
    '/r:System.Runtime.Serialization.dll', '/r:System.Xml.dll'
    "/r:$framework/WindowsBase.dll", "/r:$framework/PresentationCore.dll", "/r:$framework/PresentationFramework.dll"
    "/r:$framework/UIAutomationClient.dll", "/r:$framework/UIAutomationTypes.dll"
    (Join-Path $root 'windows/src/Interop/LanTls.cs')
    (Join-Path $root 'windows/src/Interop/PairFrames.cs')
    (Join-Path $root 'windows/src/Interop/PairBindingStore.cs')
    (Join-Path $root 'windows/src/Interop/TransferMessage.cs')
    (Join-Path $root 'windows/src/Interop/DesktopReceiveFile.cs')
    (Join-Path $PSScriptRoot 'WindowsFocusProbe.cs')
    (Join-Path $PSScriptRoot 'WindowsTrayFocus.cs')
    (Join-Path $PSScriptRoot 'WindowsLiveDesktop.cs')
    (Join-Path $PSScriptRoot 'WindowsLiveTransfer.cs')
)
& $Csc @compile
if ($LASTEXITCODE -ne 0) { throw "LIVE desktop fixture compiler failed ($LASTEXITCODE)." }

$actualLocal = [Environment]::GetFolderPath('LocalApplicationData')
$appState = Join-Path $work 'state'
$stateDirectory = Join-Path $appState 'Binding'
$journal = Join-Path $stateDirectory 'slots-v1.json'
if (Test-Path -LiteralPath $journal) { throw "Refusing to use an existing binding journal at $journal." }
$initialStateWasPresent = Test-Path -LiteralPath $appState
$initialBindingWasPresent = Test-Path -LiteralPath $stateDirectory
$binding = [guid]::NewGuid().ToString('D')
$marker = 'PB-R4-PRIVATE-BODY-' + [guid]::NewGuid().ToString('N')
$roots = @(
    $appState
    (Join-Path $actualLocal 'PhoneBridge')
    (Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'PhoneBridge')
    (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'PhoneBridge')
    (Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Downloads/PhoneBridge')
)
$roots += @(Get-AppxPackage -Name PhoneBridge.M0 | ForEach-Object {
    Join-Path $actualLocal ('Packages/' + $_.PackageFamilyName + '/LocalState')
    Join-Path $actualLocal ('Packages/' + $_.PackageFamilyName + '/LocalCache')
    Join-Path $actualLocal ('Packages/' + $_.PackageFamilyName + '/RoamingState')
    Join-Path $actualLocal ('Packages/' + $_.PackageFamilyName + '/TempState')
})

function Invoke-LiveCheck([string] $Mode, [int] $ExpectedExit = 0) {
    $run = Start-Process -FilePath $fixture -ArgumentList @($Mode, $binding, ('"' + $journal + '"'), $marker) -WorkingDirectory $layout -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $work "$Mode.txt") -RedirectStandardError (Join-Path $work "$Mode-errors.txt")
    if (!$run.WaitForExit(90000)) {
        $run.Kill()
        $run.WaitForExit()
        Get-Content -LiteralPath (Join-Path $work "$Mode.txt"), (Join-Path $work "$Mode-errors.txt")
        throw "LIVE desktop fixture timed out in $Mode."
    }
    Get-Content -LiteralPath (Join-Path $work "$Mode.txt")
    Get-Content -LiteralPath (Join-Path $work "$Mode-errors.txt")
    if ($run.ExitCode -ne $ExpectedExit) { throw "LIVE desktop fixture failed in $Mode ($($run.ExitCode), expected $ExpectedExit)." }
}

try {
    if ($PublicationRecovery) {
        foreach ($boundary in @('before', 'after')) {
            Invoke-LiveCheck "crash-$boundary" 73
            Invoke-LiveCheck "recover-$boundary"
        }
    } elseif ($TrayControl) { Invoke-LiveCheck 'tray-control' }
    elseif ($TraySwitch) { Invoke-LiveCheck 'tray-switch' }
    elseif ($Transfer) { Invoke-LiveCheck 'transfer' }
    else { Invoke-LiveCheck 'notify' }
    Invoke-LiveCheck 'restart'
    $binaryText = [Text.Encoding]::GetEncoding(28591)
    $patterns = foreach ($value in @($marker, '002718')) {
        foreach ($enc in @([Text.Encoding]::UTF8, [Text.Encoding]::Unicode, [Text.Encoding]::BigEndianUnicode)) {
            $binaryText.GetString($enc.GetBytes($value))
        }
    }
    $matches = 0
    $files = 0
    foreach ($path in $roots | Select-Object -Unique) {
        $present = Test-Path -LiteralPath $path -PathType Container
        $entries = @(if ($present) { Get-ChildItem -LiteralPath $path -File -Recurse -Force })
        foreach ($entry in $entries) {
            $bytes = $binaryText.GetString([IO.File]::ReadAllBytes($entry.FullName))
            foreach ($pattern in $patterns) {
                if ($bytes.Contains($pattern)) { $matches++; Write-Output "matched=$($entry.FullName)" }
            }
            $files++
        }
        Write-Output "persistencePath=$path present=$present files=$($entries.Count)"
    }
    Write-Output "scannedFiles=$files plaintextMatches=$matches encodings=UTF8,UTF16LE,UTF16BE"
    if ($files -eq 0 -or $matches -ne 0) { throw 'LIVE persistence did not pass the plaintext scan.' }
}
finally {
    if ((Test-Path -LiteralPath $journal) -and ((Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json).ActiveId -eq $binding)) {
        Remove-Item -LiteralPath $journal
    }
    if (!$initialBindingWasPresent -and (Test-Path -LiteralPath $stateDirectory) -and
        !(Get-ChildItem -LiteralPath $stateDirectory -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $stateDirectory
    }
    if (!$initialStateWasPresent -and (Test-Path -LiteralPath $appState) -and
        !(Get-ChildItem -LiteralPath $appState -Force | Select-Object -First 1)) {
        Remove-Item -LiteralPath $appState
    }
}
