$ErrorActionPreference = 'SilentlyContinue'
$installDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$startMenuDir = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\DUSMP Launcher'
$desktopShortcut = Join-Path ([Environment]::GetFolderPath('Desktop')) 'DUSMP Launcher.lnk'

Unregister-ScheduledTask -TaskName 'DUSMP Updater' -Confirm:$false
Get-CimInstance Win32_Process -Filter "Name='DusmpLauncher.exe'" | Where-Object { $_.ExecutablePath -eq (Join-Path $installDir 'DusmpLauncher.exe') } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'DUSMP Launcher'
Remove-Item $startMenuDir -Recurse -Force
Remove-Item $desktopShortcut -Force
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DusmpLauncher' -Recurse -Force
Remove-Item $installDir -Recurse -Force
