# PowerShell 7. Validate each document without rounding JSON integer literals.
$ErrorActionPreference = 'Stop'
$schema = Join-Path $PSScriptRoot 'ui-v1.schema.json'
$file = Join-Path $PSScriptRoot 'examples.json'
$examples = [System.Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($file))
$count = 0
foreach ($sample in $examples.RootElement.EnumerateObject()) {
    if (!(Test-Json -Json $sample.Value.GetRawText() -SchemaFile $schema)) {
        throw "Invalid example $($sample.Name)"
    }
    $count++
}
$completed = $examples.RootElement.GetProperty('windows').GetRawText()
$paused = $examples.RootElement.GetProperty('disconnectedTransfer').GetRawText()
$invalid = @(
    $completed.Replace('"elapsedMs": 75123', '"elapsedMs": -1')
    $completed.Replace('"completed": 2', '"completed": 65')
    '{"command":"RENAME_PHONE","bindingId":"b","alias":"  "}'
    '{"command":"RENAME_PHONE","bindingId":"b","alias":"x\ny"}'
    '{"command":"RENAME_PHONE","bindingId":"b","alias":"123456789012345678901234567890123"}'
    '{"command":"RENAME_PHONE","alias":"missing-binding"}'
    '{"command":"CHOOSE_RECEIVE_DIRECTORY","path":"D:/private"}'
    '{"command":"RESET_RECEIVE_DIRECTORY","uri":"content://example"}'
    '{"command":"OPEN_RECEIVE_DIRECTORY","path":"file:///tmp"}'
    '{"command":"OPEN_RECEIVED_FILE","transferId":"android-local-3","uri":"content://example"}'
    '{"command":"OPEN_RECEIVED_FOLDER","transferId":""}'
    '{"command": "SUBMIT_MANUAL_PAIRING", "eightDigitCode": "01234567"}'
    '{"command": "SUBMIT_MANUAL_PAIRING", "eightDigitCode": "01234567", "address": "192.0.2.1:1234", "bluetoothDeviceRef": "local-selection-1"}'
    '{"command": "SUBMIT_MANUAL_PAIRING", "eightDigitCode": "01234567", "bluetoothDeviceRef": " "}'
    '{"command": "SUBMIT_MANUAL_PAIRING", "eightDigitCode": "1234567", "bluetoothDeviceRef": "local-selection-1"}'
    '{"command": "SUBMIT_MANUAL_PAIRING", "eightDigitCode": 12345678, "bluetoothDeviceRef": "local-selection-1"}'
    '{"command": "SET_APP_FILTERS_BATCH"}'
    '{"command": "SET_APP_FILTERS_BATCH", "preset": "UNKNOWN"}'
    '{"command": "SET_APP_FILTERS_BATCH", "preset": "ALL_ON", "packageName": "x"}'
    $completed.Replace('4294967313', '18446744073709551616')
    $paused.Replace('LINK_UNAVAILABLE', 'NONE')
    '{"command":"OPEN_RECEIVED_FILE","path":"sample.txt"}'
    '{"command":"OPEN_RECEIVED_FOLDER","transferId":"sample","path":"sample.txt"}'
    '{"command":"DELETE_TRANSFER_RECORD","transferId":"sample","path":"sample.txt"}'
    '{"command":"SEND_CLIPBOARD","text":"sample"}'
    '{"command":"SET_WIFI_DIRECT_ENABLED","enabled":"true"}'
    '{"command":"SET_WIFI_DIRECT_ENABLED","enabled":true,"passphrase":"fixture"}'
    '{"command":"SET_CONNECTION_ENABLED"}'
    '{"command":"SET_CONNECTION_ENABLED","enabled":"false"}'
    '{"command":"SET_CONNECTION_ENABLED","enabled":false,"extra":1}'
    $examples.RootElement.GetProperty('directReady').GetRawText().Replace('"supported": true', '"supported": false')
    $examples.RootElement.GetProperty('directReady').GetRawText().Replace('"supported": true', '"ssid": "fixture", "supported": true')
    $examples.RootElement.GetProperty('directReady').GetRawText().Replace('"mode": "LAN_FULL"', '"mode": "BLUETOOTH_ONLY"')
    $examples.RootElement.GetProperty('directReady').GetRawText().Replace('"LAN_TRANSFER"', '"WIFI_DIRECT_BOOTSTRAP"')
)
foreach ($sample in $invalid) {
    if (Test-Json -Json $sample -SchemaFile $schema -ErrorAction SilentlyContinue) {
        throw 'Invalid sample accepted by UI schema'
    }
}
"PASS: $count UI examples and $($invalid.Count) negative cases"
