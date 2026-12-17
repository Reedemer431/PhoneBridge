[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Apk,
    [string] $SdkRoot = $env:ANDROID_HOME,
    [string] $RustLibraries,
    [switch] $RequireTransfer,
    [switch] $RequireDirect,
    [string] $PreviousApk,
    [switch] $AllowPackageMigration,
    [switch] $Production
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$package = (Resolve-Path -LiteralPath $Apk).Path
$ndk = Join-Path $SdkRoot 'ndk/28.2.13676358/toolchains/llvm/prebuilt/windows-x86_64/bin'
$apksigner = Join-Path $SdkRoot 'build-tools/37.0.0/apksigner.bat'
$abis = [ordered]@{ 'arm64-v8a' = 183; 'x86_64' = 62 }
if (!$RustLibraries) { $RustLibraries = Join-Path $root 'android/app/build/rust-jniLibs' }
$RustLibraries = (Resolve-Path -LiteralPath $RustLibraries).Path

function Get-TextDigest([string] $Library, [string] $Label) {
    $copy = Join-Path $temp "$Label.so"
    $text = Join-Path $temp "$Label.text"
    & "$ndk/llvm-objcopy.exe" --dump-section ".text=$text" $Library $copy
    if ($LASTEXITCODE -ne 0 -or (Get-Item -LiteralPath $text).Length -eq 0) {
        throw "Unable to read ELF executable code for $Label."
    }
    return (Get-FileHash -LiteralPath $text -Algorithm SHA256).Hash
}

& $apksigner verify --verbose --print-certs $package
if ($LASTEXITCODE -ne 0) { throw 'APK signature verification failed.' }

$target = (Resolve-Path -LiteralPath (Join-Path $root 'target')).Path
$temp = Join-Path $target ('verify-apk-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    if (@($archive.Entries | Where-Object FullName -Match '^lib/[^/]+/libphonebridge_android\.so$').Count -ne $abis.Count) {
        throw 'Unexpected number of native PhoneBridge APK libraries.'
    }
    foreach ($abi in $abis.Keys) {
        $entryName = "lib/$abi/libphonebridge_android.so"
        $entry = $archive.GetEntry($entryName)
        if (!$entry) { throw "Missing $entryName." }
        $extracted = Join-Path $temp "$abi-apk.so"
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $extracted)
        $header = [IO.File]::ReadAllBytes($extracted)
        if ($header.Length -lt 20 -or [BitConverter]::ToString($header, 0, 6).Replace('-', '') -ne '7F454C460201' `
            -or [BitConverter]::ToUInt16($header, 18) -ne $abis[$abi]) {
            throw "Unexpected ELF architecture for $abi."
        }
        $exports = & "$ndk/llvm-readelf.exe" --dyn-syms --wide $extracted
        if ($LASTEXITCODE -ne 0 -or !($exports -match '\bJava_org_phonebridge_platform_NativeSession_abiVersionV1$')) {
            throw "Missing JNI exports in $abi."
        }
        if ($Production -and ($exports -match '\bJava_org_phonebridge_platform_NativeProbe_runLocalV1$')) {
            throw "Unexpected test probe export in production APK ($abi)."
        }
        if ($RequireTransfer -and (
            !($exports -match '\bJava_org_phonebridge_platform_NativeSession_createTransferV1$') -or
            !($exports -match '\bJava_org_phonebridge_platform_NativeSession_queueTransferFrameV1$'))) {
            throw "Missing transfer JNI exports in $abi."
        }
        if ($RequireDirect -and (
            !($exports -match '\bJava_org_phonebridge_platform_NativeSession_createDirectV1$') -or
            !($exports -match '\bJava_org_phonebridge_platform_NativeSession_queueDirectFrameV1$'))) {
            throw "Missing direct JNI exports in $abi."
        }
        if ($Production) {
            $segments = & "$ndk/llvm-readelf.exe" -lW $extracted | Where-Object { $_ -match '^\s*LOAD\s' }
            if ($LASTEXITCODE -ne 0 -or !$segments) { throw "Missing ELF load segments for $abi." }
            foreach ($segment in $segments) {
                if ($segment -notmatch '\s0x([0-9a-f]+)\s*$' -or [Convert]::ToInt64($Matches[1],16) -lt 16384) {
                    throw "ELF load segment alignment below 16 KB for $abi."
                }
            }
            "abi=$abi 16KB ELF alignment verified"
        }
        $original = Join-Path $RustLibraries "$abi/libphonebridge_android.so"
        $packagedCode = Get-TextDigest $extracted "$abi-packaged"
        $builtCode = Get-TextDigest $original "$abi-built"
        if ($packagedCode -ne $builtCode) { throw "APK code differs from the Gradle Rust input for $abi." }
        "abi=$abi machine=$($abis[$abi]) textSha256=$packagedCode librarySha256=$((Get-FileHash -LiteralPath $extracted).Hash)"
    }
    if ($RequireTransfer -or $Production) {
        $wanted = @{}
        if ($RequireTransfer) { $wanted = @{
            'Lorg/phonebridge/m0/MainActivity;' = @('onNewIntent', 'handleDrop', 'openSystemPermission', 'openNotificationAccess', 'openAppDetailsSettings', 'openAppListSettings')
            'Lorg/phonebridge/m0/SendToComputerActivity;' = @('onCreate', 'handleShare', 'handleProcessText', 'handleOverlayDrop', 'openPanel', 'onActivityResult', 'finishQuietly')
            'Lorg/phonebridge/m0/DropCapsuleOverlay;' = @('start', 'stop', 'handleDrop')
            'Lorg/phonebridge/m0/AndroidLiveGateway;' = @('sendFiles', 'sendCurrentClipboard', 'cancelTransfer', 'captureAndSubmitShareAsync', 'setDropCapsuleEnabled')
            'Lorg/phonebridge/platform/NativeSession;' = @('createTransferV1', 'queueTransferFrameV1')
            'Lorg/phonebridge/platform/PhoneTransfers;' = @('openData', 'completeReceive')
            'Lorg/phonebridge/platform/PendingNotificationBuffer;' = @('offer', 'flush', 'clear')
        } }
        if ($RequireDirect -and $RequireTransfer) {
            $wanted['Lorg/phonebridge/m0/AndroidLiveGateway;'] += 'subscribeDirectV1', 'setWifiDirectEnabled'
            $wanted['Lorg/phonebridge/platform/NativeSession;'] += 'createDirectV1', 'queueDirectFrameV1'
        }
        $dexdump = Join-Path $SdkRoot 'build-tools/37.0.0/dexdump.exe'
        $noLargeIconClasses = @(
            'Lorg/phonebridge/m0/PhoneBridgeLinkService;',
            'Lorg/phonebridge/m0/DirectWifiPrompt;',
            'Lorg/phonebridge/m0/NotificationDeliveryTest;'
        )
        $gatewayClass = 'Lorg/phonebridge/m0/AndroidLiveGateway;'
        $inspectClasses = $noLargeIconClasses + 'Lorg/phonebridge/m0/ComputerShare;' + $gatewayClass
        $foundTransferConstructor = $false
        $eagerTransport = $false
        $foundLongLived = $false
        $foundPerson = $false
        function Invoke-Dexdump([string[]] $Arguments, [string] $OutFile) {
            $proc = Start-Process -FilePath $dexdump -ArgumentList $Arguments -RedirectStandardOutput $OutFile -NoNewWindow -Wait -PassThru
            return $proc.ExitCode
        }
        foreach ($entry in $archive.Entries | Where-Object FullName -Match '^classes\d*\.dex$') {
            $file = Join-Path $temp $entry.Name
            $dumpFile = "$file.txt"
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $file)
            if ((Invoke-Dexdump @($file) $dumpFile) -ne 0) { throw "Unable to decode $($entry.Name)." }
            $needed = $null
            $needsDisasm = $false
            foreach ($line in [IO.File]::ReadLines($dumpFile)) {
                if ($line.Contains('Class descriptor') -and $line -match "^\s*Class descriptor\s*:\s*'([^']+)'") {
                    $needed = $Matches[1]
                    if ($Production -and $needed -match '/(?:ProbeActivity|NativeProbe|SimulatedAndroidGateway)(?:\$[^;]+)?;$') {
                        throw "Unexpected test class in production APK: $needed."
                    }
                    if ($Production -and ($inspectClasses -contains $needed)) { $needsDisasm = $true }
                } elseif ($needed -and $wanted.ContainsKey($needed) -and $line.Contains('name') -and $line -match "^\s*name\s*:\s*'([^']+)'") {
                    $method = $Matches[1]
                    if ($wanted[$needed] -contains $method) {
                        "dex=$($entry.Name) class=$needed method=$method"
                        $wanted[$needed] = @($wanted[$needed] | Where-Object { $_ -ne $method })
                    }
                }
            }
            if ($Production -and $needsDisasm) {
                $disasmFile = "$file.disasm.txt"
                if ((Invoke-Dexdump @('-d', '-n', $file) $disasmFile) -ne 0) { throw "Unable to disassemble $($entry.Name)." }
                $inClass = $null
                foreach ($line in [IO.File]::ReadLines($disasmFile)) {
                    if ($line.Contains('Class descriptor') -and $line -match "^\s*Class descriptor\s*:\s*'([^']+)'") {
                        $inClass = $Matches[1]
                    } elseif ($inClass -and ($noLargeIconClasses -contains $inClass) -and $line.Contains('setLargeIcon')) {
                        throw "Unexpected setLargeIcon call in $inClass."
                    } elseif ($RequireTransfer -and $inClass -eq $gatewayClass) {
                        # PhoneLanLink constructs PhoneTransfers. A bound reference such as
                        # transport::warmStart would re-enter the transport lazy initializer.
                        if ($line -match '^\s*name\s*:') { $readsTransport = $false }
                        if ($line.Contains('AndroidLiveGateway;.getTransport:')) { $readsTransport = $true }
                        if ($line.Contains('PhoneTransfers;.<init>:')) {
                            if ($readsTransport) { $eagerTransport = $true }
                            $foundTransferConstructor = $true
                        }
                    } elseif ($inClass -eq 'Lorg/phonebridge/m0/ComputerShare;') {
                        if ($line.Contains('setLongLived')) { $foundLongLived = $true }
                        if ($line.Contains('setPerson')) { $foundPerson = $true }
                    }
                }
            }
        }
        if ($Production -and $RequireTransfer) {
            if (!$foundTransferConstructor) { throw 'Cannot verify gateway transfer initialization in DEX.' }
            if ($eagerTransport) { throw 'Recursive startup: PhoneTransfers eagerly resolves transport.' }
            'Gateway startup verified: no eager transport lookup during PhoneTransfers construction.'
        }
        if ($Production -and (!$foundLongLived -or !$foundPerson)) {
            throw 'Missing setLongLived or setPerson in ComputerShare.'
        }
        $missing = $wanted.GetEnumerator() | Where-Object { $_.Value.Count -gt 0 }
        if ($missing) { throw "Missing M2 DEX methods: $($missing.Name -join ', ')." }
    }
    if ($Production) {
        $aapt = Join-Path $SdkRoot 'build-tools/37.0.0/aapt.exe'
        $manifest = & $aapt dump xmltree $package AndroidManifest.xml
        if ($LASTEXITCODE -ne 0 -or ($manifest -match '\.ProbeActivity\b')) {
            throw 'Unable to read release manifest or found a probe activity.'
        }
        $badging = & $aapt dump badging $package
        if ($LASTEXITCODE -ne 0 -or ($badging -match '^application-debuggable')) {
            throw 'Unable to read APK metadata or found a debuggable build.'
        }
        $tools = Split-Path -Parent $aapt
        & "$tools/zipalign.exe" -c -P 16 4 $package
        if ($LASTEXITCODE -ne 0) { throw "APK 16 KB alignment failed." }
        if ($PreviousApk) {
            function Get-UpgradeIdentity([string] $File) {
                $info = & $aapt dump badging $File
                if ($LASTEXITCODE -or $info[0] -notmatch "^package: name='([^']+)' versionCode='(\d+)' versionName='([^']+)'") {
                    throw 'Cannot identify APK.'
                }
                $id = $Matches[1]
                $code = [long]$Matches[2]
                $version = $Matches[3]
                $signature = & $apksigner verify --print-certs $File
                $signers = @($signature -match 'certificate SHA-256 digest:')
                if ($LASTEXITCODE -or $signers.Count -ne 1 -or $signers[0] -notmatch 'digest: ([a-f0-9]{64})$') {
                    throw 'Expected a single verified APK signer.'
                }
                [pscustomobject]@{ Id=$id; Code=$code; Version=$version; Cert=$Matches[1] }
            }
            $old = Get-UpgradeIdentity (Resolve-Path -LiteralPath $PreviousApk).Path
            $new = Get-UpgradeIdentity $package
            $expectedProductionCert = '5a850caa1c839a53a8db0a0f58d240c44781785e0d9bfa59e8f79527d0a65a13'
            if ($AllowPackageMigration) {
                $validMigration = ($old.Id -ceq 'org.phonebridge.m0' -and $new.Id -ceq 'org.phonebridge.app')
                if (-not $validMigration -or $old.Cert -ne $new.Cert -or $new.Cert.ToLowerInvariant() -ne $expectedProductionCert -or $new.Code -le $old.Code) {
                    throw "Package migration check failed: old=$($old.Id)($($old.Code)) new=$($new.Id)($($new.Code)) cert=$($new.Cert)."
                }
                "migration=$($old.Id) $($old.Version)($($old.Code)) -> $($new.Id) $($new.Version)($($new.Code)) cert=$($new.Cert)"
            } else {
                if ($old.Id -cne $new.Id -or $old.Cert -ne $new.Cert -or $old.Code -ge $new.Code) {
                    throw 'Application ID, signing certificate or version code incompatible with upgrade.'
                }
                "upgrade=$($old.Id) $($old.Version)($($old.Code)) -> $($new.Version)($($new.Code)) cert=$($new.Cert)"
            }
        }
        if ($badging[0] -match "^package: name='([^']+)' versionCode='(\d+)' versionName='((?:2\.[1-9]|[3-9]\.\d+)[^']*)'") {
            $pkgId = $Matches[1]
            $pkgCode = $Matches[2]
            $pkgVersion = $Matches[3]
            $resources = & "$tools/aapt2.exe" dump resources $package
            if ($LASTEXITCODE) { throw 'Cannot decode APK resources.' }
            function Get-ResourceBlock([string] $Key) {
                $pattern = '^\s*resource (0x[0-9a-f]+) ' + [regex]::Escape($Key) + '$'
                $start = -1
                $id = $null
                for ($i = 0; $i -lt $resources.Count; $i++) {
                    if ($resources[$i] -match $pattern) {
                        $start = $i
                        $id = $Matches[1].ToLowerInvariant()
                        break
                    }
                }
                if ($start -lt 0) { throw "Missing resource $Key." }
                $lines = New-Object System.Collections.Generic.List[string]
                for ($j = $start + 1; $j -lt $resources.Count; $j++) {
                    if ($resources[$j] -match '^\s*(?:resource 0x|type |Package )') { break }
                    $lines.Add($resources[$j])
                }
                [pscustomobject]@{ Id = $id; Lines = @($lines) }
            }
            function Read-ResourceXml([string] $Key) {
                $block = Get-ResourceBlock $Key
                $file = @($block.Lines -match '\(file\) res/.*\.xml type=XML')
                if ($file.Count -eq 0 -or $file[0] -notmatch '\(file\) (res/.*\.xml) type=XML') { throw "Missing XML for $Key." }
                $xml = & $aapt dump xmltree $package $Matches[1]
                if ($LASTEXITCODE) { throw "Invalid compiled XML for $Key." }
                $xml -join "`n"
            }
            $wave = Read-ResourceXml 'drawable/ic_status_wave'
            $launcherOldBlock = Get-ResourceBlock 'mipmap/ic_launcher'
            $launcherNewBlock = Get-ResourceBlock 'mipmap/ic_launcher_pb2'
            $launcherOldId = $launcherOldBlock.Id
            $launcherNewId = $launcherNewBlock.Id
            if ($launcherOldId -ne '0x7f080000' -or $launcherNewId -eq $launcherOldId) {
                throw "Expected mipmap/ic_launcher=0x7f080000 and distinct mipmap/ic_launcher_pb2 (got old=$launcherOldId new=$launcherNewId)."
            }
            $launcherNew = Read-ResourceXml 'mipmap/ic_launcher_pb2'
            $shortcuts = Read-ResourceXml 'xml/shortcuts'
            if ($wave -match 'strokeColor' -or $wave -notmatch 'fillColor.*0xffffffff' -or
                $launcherNew -notmatch 'E: monochrome' -or !($resources -match 'drawable/ic_notification_large$')) {
                throw 'Missing solid white notification vector, monochrome layer or shortcut icon.'
            }
            if (@($launcherOldBlock.Lines -match '\.png type=PNG').Count -ne 5 -or
                @($launcherNewBlock.Lines -match '\.png type=PNG').Count -ne 5) {
                throw 'Missing density fallbacks for ic_launcher or ic_launcher_pb2.'
            }
            $manifestText = $manifest -join "`n"
            if ($manifestText -match ('A: android:(?:roundIcon|icon)\([^)]*\)=@' + [regex]::Escape($launcherOldId))) {
                throw "Manifest still references cached icon ID $launcherOldId."
            }
            if ($manifestText -notmatch ('A: android:icon\([^)]*\)=@' + [regex]::Escape($launcherNewId)) -or
                $manifestText -notmatch ('A: android:roundIcon\([^)]*\)=@' + [regex]::Escape($launcherNewId))) {
                throw "Manifest application/entry icon does not point to new ID $launcherNewId."
            }
            # noHistory would destroy the transparent share owner while the system Wi-Fi panel is open.
            $shareActivity = ($manifestText -split '(?m)^\s*E: activity\s') | Where-Object { $_ -match 'org\.phonebridge\.m0\.SendToComputerActivity' } | Select-Object -First 1
            if ($manifestText -match 'E: activity-alias' -or
                $manifestText -notmatch 'org\.phonebridge\.m0\.SendToComputerActivity' -or
                $manifestText -notmatch 'android\.intent\.action\.SEND"' -or
                $manifestText -notmatch 'android\.intent\.action\.SEND_MULTIPLE"' -or
                $manifestText -notmatch 'android\.intent\.action\.PROCESS_TEXT"' -or
                $manifestText -notmatch 'android\.permission\.WAKE_LOCK"' -or
                $manifestText -notmatch 'android\.permission\.SYSTEM_ALERT_WINDOW"' -or
                $shareActivity -notmatch 'excludeFromRecents\([^)]*\)=\(type 0x12\)0xffffffff' -or
                $shareActivity -match 'noHistory\([^)]*\)=\(type 0x12\)0xffffffff' -or
                $shortcuts -notmatch 'org\.phonebridge\.m0\.SendToComputerActivity' -or
                $shortcuts -notmatch 'org\.phonebridge\.m0\.SEND_TO_COMPUTER') {
                throw 'Missing SendToComputerActivity, PROCESS_TEXT, WAKE_LOCK, SYSTEM_ALERT_WINDOW or updated share-target.'
            }
            foreach ($mime in 'text/plain','text/*','image/*','video/*','audio/*','application/*','*/*') {
                $pattern = 'mimeType.*="' + [regex]::Escape($mime) + '"'
                if (!($manifest -match $pattern) -or $shortcuts -notmatch $pattern) { throw "Missing MIME $mime." }
            }
            if ($manifestText -notmatch ('authorities\([^)]*\)="' + [regex]::Escape($pkgId) + '\.clipboard"')) {
                throw "ClipboardUriProvider authority does not match $pkgId.clipboard."
            }
            if ($pkgId -ceq 'org.phonebridge.app') {
                foreach ($component in @(
                    'org.phonebridge.m0.MainActivity',
                    'org.phonebridge.m0.SendToComputerActivity',
                    'org.phonebridge.m0.ClipboardUriProvider',
                    'org.phonebridge.m0.QrScanActivity',
                    'org.phonebridge.m0.BootReceiver',
                    'org.phonebridge.m0.PhoneBridgeLinkService',
                    'org.phonebridge.platform.NotificationProbeService'
                )) {
                    if ($manifestText -notmatch ('name\([^)]*\)="' + [regex]::Escape($component) + '"')) {
                        throw "Missing fully-qualified manifest component $component."
                    }
                }
            }
            "$pkgVersion($pkgCode) ($pkgId) compiled resources verified: filled white wave, no setLargeIcon in notifications, ic_launcher=$launcherOldId -> ic_launcher_pb2=$launcherNewId (+monochrome +5 PNGs), SendToComputerActivity + PROCESS_TEXT + WAKE_LOCK + SYSTEM_ALERT_WINDOW + 7 MIME types + $pkgId.clipboard"
        }
        'production APK contains no test activity, simulated gateway or native probe'
    }
    "apkSha256=$((Get-FileHash -LiteralPath $package).Hash)"
    "cargoLockSha256=$((Get-FileHash -LiteralPath (Join-Path $root 'Cargo.lock')).Hash)"
} finally {
    $archive.Dispose()
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ($resolved.StartsWith($target + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
