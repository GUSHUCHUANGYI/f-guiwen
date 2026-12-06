@echo off
setlocal
set "TOOL_PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
start "" /b "%TOOL_PS%" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "%~dp0start-after-open.ps1"
exit /b 0
