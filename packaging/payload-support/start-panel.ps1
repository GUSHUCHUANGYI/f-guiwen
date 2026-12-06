$ErrorActionPreference='Stop'
try{
 $taskAi=@(Get-Process Illustrator -ErrorAction SilentlyContinue)
 if($taskAi.Count -ne 1){throw '请先打开一个 Illustrator，进入正常主界面后，再启动文字助手。'}
 $taskAi[0].Refresh()
 if($taskAi[0].MainWindowHandle -eq [IntPtr]::Zero -or !$taskAi[0].Responding -or [string]::IsNullOrWhiteSpace($taskAi[0].MainWindowTitle) -or $taskAi[0].MainWindowTitle -match '(?i)starting|loading|splash'){
  throw 'Illustrator 仍在启动或等待响应，请进入正常主界面后再启动文字助手。'
 }
 $taskExe=Join-Path $PSScriptRoot ('AI'+[char]0x6587+[char]0x5B57+[char]0x52A9+[char]0x624B+'.exe')
 . (Join-Path $PSScriptRoot 'session-launcher.ps1')
 [void](Start-TextToolsSession $PSScriptRoot)
 $taskShell=New-Object -ComObject WScript.Shell
 if($taskShell.AppActivate($taskAi[0].Id)){
  Start-Process -FilePath $taskExe -WorkingDirectory $PSScriptRoot -WindowStyle Hidden
 }else{
  Start-Process -FilePath $taskExe -WorkingDirectory $PSScriptRoot -ArgumentList '--listen' -WindowStyle Hidden
  Add-Type -AssemblyName System.Windows.Forms
  [void][Windows.Forms.MessageBox]::Show('文字助手已启用。请切换到 Illustrator，长按右侧小键盘 1 打开面板。','AI文字助手')
 }
}catch{
 Add-Type -AssemblyName System.Windows.Forms
 [void][Windows.Forms.MessageBox]::Show($_.Exception.Message,'AI文字助手')
 exit 1
}
