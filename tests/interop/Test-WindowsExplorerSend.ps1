# Run against an enabled portable installation. Enumerate verbs without invoking a transfer.
param([Parameter(Mandatory)][string] $DesktopExe)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $DesktopExe).Path
$classes = [Microsoft.Win32.Registry]::ClassesRoot
$verb = 'AllFilesystemObjects\shell\PhoneBridge.SendFiles'
$fileKey = $classes.OpenSubKey($verb)
if (!$fileKey -or $fileKey.GetValue('MultiSelectModel') -ne 'Player' -or $classes.OpenSubKey('*\shell\PhoneBridge.SendFiles')) {
    throw 'Missing unified selection verb or duplicate single-file registration.'
}
$label = $fileKey.GetValue('')
if ($label -ne 'PhoneBridge - 发送到手机' -or $fileKey.GetValue('MUIVerb') -ne $label) {
    throw "Unexpected menu label: $label"
}
if ($fileKey.GetValue('Position') -ne 'Top' -or $null -eq $fileKey.GetValue('NeverDefault')) {
    throw 'Expected a prominent, non-default file menu action.'
}
$server = $classes.OpenSubKey("$verb\command").GetValue('DelegateExecute')
if (!$server -or $classes.OpenSubKey("CLSID\$server\LocalServer32").GetValue('') -ne ('"{0}" --explorer-selection' -f $exe)) {
    throw 'Explorer must pass the entire selection to the installed executable.'
}
$background = 'Directory\Background\shell\PhoneBridge.SendClipboard\command'
if ($classes.OpenSubKey($background).GetValue('') -ne ('"{0}" --send-clipboard' -f $exe)) {
    throw 'Missing clipboard command.'
}
$path = Join-Path ([Environment]::GetFolderPath('SendTo')) 'PhoneBridge - 发送文件到手机.lnk'
if (!(Test-Path -LiteralPath $path)) { throw 'Missing Send To shortcut.' }
$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($path)
if ($shortcut.TargetPath -ne $exe -or $shortcut.Arguments -ne '--send-files') {
    throw 'Incorrect multi-file shortcut.'
}
$shell = New-Object -ComObject Shell.Application
$directory = $shell.NameSpace((Split-Path -Parent $exe))
foreach ($item in @($directory.ParseName('PhoneBridge-使用说明.txt'), $directory.ParseName('PhoneBridge.Desktop.exe'), $directory.Self)) {
    $matchesForFile = @($item.Verbs() | Where-Object { $_.Name -eq $label })
    if ($matchesForFile.Count -ne 1) { throw "Expected one PhoneBridge menu entry for $($item.Name)." }
}
Write-Output 'PASS: file and directory menus, selection server, Send To shortcut, clipboard command.'
