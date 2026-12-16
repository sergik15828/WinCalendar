param([switch]$NoLaunch)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$sourceDir = Join-Path $root 'dist'
$sourceExe = Join-Path $sourceDir 'WinDate.exe'
if (!(Test-Path $sourceExe)) { & (Join-Path $root 'build.ps1') }
$installDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\WinDate'
$installedExe = Join-Path $installDir 'WinDate.exe'
New-Item -ItemType Directory -Force -Path $installDir | Out-Null
function Get-BinaryHash([string]$path) {
    $stream = [IO.File]::OpenRead($path)
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { return [Convert]::ToBase64String($sha.ComputeHash($stream)) }
        finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}
$changed = !(Test-Path $installedExe) -or (Get-BinaryHash $sourceExe) -ne (Get-BinaryHash $installedExe)
if ($changed) {
    Get-Process -Name WinDate -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $sourceExe -or $_.Path -eq $installedExe } | ForEach-Object {
        Stop-Process -Id $_.Id
        [void]$_.WaitForExit(3000)
    }
    Copy-Item $sourceExe $installedExe -Force
}
Copy-Item (Join-Path $sourceDir 'WinDate.exe.config') ($installedExe + '.config') -Force
Copy-Item (Join-Path $root 'Settings.cmd') (Join-Path $installDir 'Settings.cmd') -Force
foreach ($prototypeCommand in @('EnableWeatherPrototype.cmd', 'DisableWeatherPrototype.cmd')) {
    $prototypePath = Join-Path $root $prototypeCommand
    if (Test-Path $prototypePath) { Copy-Item $prototypePath (Join-Path $installDir $prototypeCommand) -Force }
}
# Keep an existing startup preference when moving out of the development folder.
$run = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $true)
if ($null -ne $run) {
    try {
        $previous = $run.GetValue('WinCalendar') -as [string]
        $legacyExe = Join-Path $sourceDir 'WinCalendar.exe'
        if ($previous -eq ('"' + $sourceExe + '" --background') -or $previous -eq ('"' + $legacyExe + '" --background') -or $previous -eq ('"' + $installedExe + '" --background')) {
            $run.SetValue('WinCalendar', '"' + $installedExe + '" --background')
        }
    } finally { $run.Dispose() }
}
if (!$NoLaunch) {
    Start-Process -FilePath $installedExe
}
Write-Output ('Installed: ' + $installedExe)
