param([int]$TimeoutSeconds=180,[string]$PackageRoot)
$ErrorActionPreference='Stop'
$taskPackage=$PSScriptRoot
$taskRootFile=Join-Path $PSScriptRoot 'package-root.txt'
if($PackageRoot){$taskPackage=$PackageRoot}elseif(Test-Path -LiteralPath $taskRootFile){$taskPackage=[IO.File]::ReadAllText($taskRootFile,[Text.Encoding]::UTF8).Trim()}
$taskItem=Get-Item -LiteralPath $taskPackage
if($taskItem.LinkType -eq 'Junction'){$taskPackage=(Resolve-Path -LiteralPath @($taskItem.Target)[0]).Path}
$taskExe=Join-Path $taskPackage ('AI'+[char]0x6587+[char]0x5B57+[char]0x52A9+[char]0x624B+'.exe')
if(!('TextToolsPathIdentity' -as [type])){Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class TextToolsPathIdentity {
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern SafeFileHandle CreateFile(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern uint GetFinalPathNameByHandle(SafeFileHandle handle,StringBuilder path,uint length,uint flags);
 public static string Resolve(string path){using(var file=CreateFile(path,0,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero)){if(file.IsInvalid)return System.IO.Path.GetFullPath(path);var buffer=new StringBuilder(32768);if(GetFinalPathNameByHandle(file,buffer,(uint)buffer.Capacity,0)==0)return System.IO.Path.GetFullPath(path);return buffer.ToString();}}
 public static bool Same(string a,string b){return String.Equals(Resolve(a),Resolve(b),StringComparison.OrdinalIgnoreCase);}
}
'@}
$taskLogRoot=Join-Path $env:LOCALAPPDATA 'IllustratorTextTools\logs'
New-Item -ItemType Directory -Path $taskLogRoot -Force | Out-Null
$taskLog=Join-Path $taskLogRoot 'startup.log'
function Write-TaskLog([string]$message){
 try{Add-Content -LiteralPath $taskLog -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff')+' '+$message) -Encoding UTF8}catch{}
}
function Get-TaskListener {
 $taskState=Join-Path $env:LOCALAPPDATA 'IllustratorTextTools\listener-state.json'
 if(Test-Path -LiteralPath $taskState){
  $taskRegistered=$null
  try{
   $taskRecord=[IO.File]::ReadAllText($taskState,[Text.Encoding]::UTF8) | ConvertFrom-Json
   $taskRegistered=Get-Process -Id $taskRecord.pid -ErrorAction Stop
   if(!$taskRegistered.HasExited -and [TextToolsPathIdentity]::Same($taskRegistered.Path,$taskExe)){return $taskRegistered}
  }catch{}
  if($taskRegistered){$taskRegistered.Dispose()}
 }
 if([version](Get-Item -LiteralPath $taskExe).VersionInfo.ProductVersion -ge [version]'0.1.6'){return $null}
 foreach($taskProcess in @(Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($taskExe)) -ErrorAction SilentlyContinue)){
  try{if([TextToolsPathIdentity]::Same($taskProcess.Path,$taskExe)){return $taskProcess}}catch{}
  $taskProcess.Dispose()
 }
 return $null
}
function Test-TaskHealth {
 $taskPing=$null;$taskPong=$null
 try{
  $taskPing=[Threading.EventWaitHandle]::OpenExisting('Local\IllustratorTextToolsPing')
  $taskPong=[Threading.EventWaitHandle]::OpenExisting('Local\IllustratorTextToolsPong')
  [void]$taskPong.Reset();[void]$taskPing.Set()
  return $taskPong.WaitOne(1500)
 }catch{return $false}
 finally{if($taskPing){$taskPing.Dispose()};if($taskPong){$taskPong.Dispose()}}
}
function Stop-TaskUnhealthy($Process){
 # Fence any queued Illustrator script before an emergency restart. Validate
 # both the PID and a generated temp path; never accept an arbitrary file path.
 try{
  $taskFence=Join-Path $env:LOCALAPPDATA ('IllustratorTextTools\active-operation-'+$Process.Id+'.json')
  if(Test-Path -LiteralPath $taskFence){
   $taskRecord=[IO.File]::ReadAllText($taskFence,[Text.Encoding]::UTF8) | ConvertFrom-Json
   $taskTemp=[IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'IllustratorTextTools'))
   $taskCancel=[IO.Path]::GetFullPath($taskRecord.cancelPath)
   $taskParent=Split-Path -Parent $taskCancel
   if($taskRecord.pid -eq $Process.Id -and (Split-Path -Leaf $taskCancel) -eq 'cancelled.flag' -and
      [TextToolsPathIdentity]::Same((Split-Path -Parent $taskParent),$taskTemp) -and (Split-Path -Leaf $taskParent) -match '^[0-9a-f]{32}$' -and (Test-Path -LiteralPath $taskParent)){
    [IO.File]::WriteAllText($taskCancel,'cancelled by lifecycle guard')
   }else{throw 'Active operation identity is invalid; unsafe restart refused.'}
  }
 }catch{Write-TaskLog ('fence failed; restart deferred: '+$_.Exception.Message);return $false}
 try{$taskRestart=[Threading.EventWaitHandle]::OpenExisting('Local\IllustratorTextToolsRestart');[void]$taskRestart.Set();$taskRestart.Dispose()}catch{}
 if(!$Process.WaitForExit(1500)){
  if(![TextToolsPathIdentity]::Same($Process.Path,$taskExe)){throw 'Listener identity changed'}
  $Process.Kill();[void]$Process.WaitForExit(1500)
 }
 return $true
}
function Test-TaskIllustratorReady {
 foreach($taskAi in @(Get-Process -Name Illustrator -ErrorAction SilentlyContinue)){
  try{
   $taskAi.Refresh()
   if($taskAi.MainWindowHandle -ne [IntPtr]::Zero -and $taskAi.Responding -and
      ![string]::IsNullOrWhiteSpace($taskAi.MainWindowTitle) -and $taskAi.MainWindowTitle -notmatch '(?i)starting|loading|splash'){
    return $true
   }
  }catch{}
 }
 return $false
}
$taskMutex=New-Object Threading.Mutex($false,'Local\IllustratorTextToolsStartupGuard')
$taskOwns=$false
$taskStop=$null
$taskStarting=$null
try{
 try{$taskOwns=$taskMutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$taskOwns=$true}
 if(!$taskOwns){Write-TaskLog 'duplicate startup guard ignored';exit 0}
 if(!(Test-Path -LiteralPath $taskExe -PathType Leaf)){throw 'Listener executable missing.'}
 $taskStop=New-Object Threading.EventWaitHandle($false,[Threading.EventResetMode]::AutoReset,'Local\IllustratorTextToolsStopGuard')
 Write-TaskLog ('startup guard waiting for Illustrator; package='+$taskPackage)
 $taskDeadline=[DateTime]::UtcNow.AddSeconds([Math]::Max(5,$TimeoutSeconds))
 while(!(Test-TaskIllustratorReady)){
  if([DateTime]::UtcNow -ge $taskDeadline){Write-TaskLog 'Illustrator readiness timeout';exit 0}
  if($taskStop.WaitOne(500)){Write-TaskLog 'guard stopped by user';exit 0}
 }
 Write-TaskLog 'Illustrator ready; lifecycle guard active'
 $taskNextAttempt=[DateTime]::MinValue
 $taskRestartCount=0
 $taskMisses=0
 while(@(Get-Process -Name Illustrator -ErrorAction SilentlyContinue).Count -gt 0){
  if($taskStop.WaitOne(0)){Write-TaskLog 'guard stopped by user';break}
  $taskListener=Get-TaskListener
  if($taskListener){
   if($taskStarting){$taskStarting.Dispose();$taskStarting=$null}
   try{
    if(Test-TaskHealth){$taskMisses=0}else{$taskMisses++}
    if($taskMisses -ge 3){Write-TaskLog ('listener heartbeat lost pid='+$taskListener.Id);if(Stop-TaskUnhealthy $taskListener){$taskMisses=0;$taskNextAttempt=[DateTime]::UtcNow.AddSeconds(2)}}
   }finally{$taskListener.Dispose()}
  }elseif($taskStarting){
   # The state file is written only after the UI and hooks are ready. Keep
   # the process we launched during cold initialization instead of spawning
   # duplicates or treating an absent heartbeat as a crash.
   if($taskStarting.HasExited){
    Write-TaskLog ('listener exited during startup; code='+$taskStarting.ExitCode)
    $taskStarting.Dispose();$taskStarting=$null
   }elseif([DateTime]::UtcNow -ge $taskStartingDeadline){
    Write-TaskLog ('listener initialization timeout pid='+$taskStarting.Id)
    if(Stop-TaskUnhealthy $taskStarting){$taskStarting.Dispose();$taskStarting=$null;$taskNextAttempt=[DateTime]::UtcNow.AddSeconds(2)}
   }
  }elseif([DateTime]::UtcNow -ge $taskNextAttempt){
   try{
    $taskChild=Start-Process -FilePath $taskExe -ArgumentList '--listen' -WorkingDirectory $taskPackage -WindowStyle Hidden -PassThru
    $taskStarting=$taskChild
    $taskStartingDeadline=[DateTime]::UtcNow.AddSeconds(90)
    $taskRestartCount++
    Write-TaskLog ('listener requested pid='+$taskChild.Id+'; attempt='+$taskRestartCount)
    $taskNextAttempt=[DateTime]::UtcNow.AddSeconds([Math]::Min(60,5*[Math]::Max(1,$taskRestartCount)))
    Write-TaskLog ('listener initializing pid='+$taskChild.Id)
   }catch{Write-TaskLog ('listener start failed: '+$_.Exception.Message);$taskNextAttempt=[DateTime]::UtcNow.AddSeconds(15)}
  }
  if($taskStop.WaitOne(2000)){Write-TaskLog 'guard stopped by user';break}
 }
 Write-TaskLog 'lifecycle guard stopped'
}catch{Write-TaskLog ('startup failed: '+$_.Exception.Message);exit 1}
finally{
 if($taskStarting){$taskStarting.Dispose()}
 if($taskStop){$taskStop.Dispose()}
 if($taskOwns){try{$taskMutex.ReleaseMutex()}catch{}}
 $taskMutex.Dispose()
}
