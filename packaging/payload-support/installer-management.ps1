param([ValidateSet('Validate','Uninstall')][string]$Mode,[string]$PackageRoot)
$ErrorActionPreference='Stop'
$taskUser=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$taskRoot=[IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
$taskInstallMutex=$null
$taskInstallOwns=$false
$taskOperationMutex=$null
$taskOperationOwns=$false
function Test-TaskNativeStorage {
 $taskSystemAssembly=Join-Path ([Runtime.InteropServices.RuntimeEnvironment]::GetRuntimeDirectory()) 'System.dll'
 if(!('TextToolsInstallerStorage' -as [type])){Add-Type -ReferencedAssemblies $taskSystemAssembly -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class TextToolsInstallerStorage {
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern SafeFileHandle CreateFile(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern uint GetFinalPathNameByHandle(SafeFileHandle handle,StringBuilder path,uint length,uint flags);
 public static string Resolve(string path){using(var file=CreateFile(path,0,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero)){if(file.IsInvalid)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());var buffer=new StringBuilder(32768);if(GetFinalPathNameByHandle(file,buffer,(uint)buffer.Capacity,0)==0)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());var result=buffer.ToString();if(result.StartsWith("\\\\?\\UNC\\"))return "\\\\"+result.Substring(8);return result.StartsWith("\\\\?\\")?result.Substring(4):result;}}
}
'@}
 $taskData=[Environment]::GetFolderPath('LocalApplicationData')
 $taskName='.TextTools-native-storage-'+[Guid]::NewGuid().ToString('N')+'.tmp'
 $taskProbe=Join-Path $taskData $taskName
 try{
  $taskExpected=Join-Path ([TextToolsInstallerStorage]::Resolve($taskData)) $taskName
  [IO.File]::WriteAllText($taskProbe,'IllustratorTextTools owned storage probe')
  if(![string]::Equals([TextToolsInstallerStorage]::Resolve($taskProbe),$taskExpected,[StringComparison]::OrdinalIgnoreCase)){
   throw '当前启动方式会隔离安装文件和登记信息。请在当前 Windows 登录用户的普通桌面会话中运行安装程序或完整解压后的 Agent。'
  }
 }finally{if([IO.File]::Exists($taskProbe)){[IO.File]::Delete($taskProbe)}}
}
function Test-TaskPlainPath([string]$Path){
 $taskCursor=$Path
 while($taskCursor){
  if(Test-Path -LiteralPath $taskCursor){if((Get-Item -LiteralPath $taskCursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw '安装目录请使用本地普通文件夹，不能使用目录链接。'}}
  $taskParent=Split-Path -Parent $taskCursor
  if($taskParent -eq $taskCursor){break};$taskCursor=$taskParent
 }
}
function Get-TaskOwner {
 Test-TaskPlainPath $taskRoot
 $taskPath=Join-Path $taskRoot '_installer-owner.json'
 $taskOwner=[IO.File]::ReadAllText($taskPath,[Text.Encoding]::UTF8) | ConvertFrom-Json
 if($taskOwner.product -ne 'IllustratorTextToolsInstaller' -or $taskOwner.version -ne '0.1.7' -or $taskOwner.id -notmatch '^0\.1\.7-\d+-\d+$' -or (Split-Path -Leaf $taskRoot) -ne $taskOwner.id){throw '安装目录归属标记不一致，未修改。'}
 return $taskOwner
}
function Test-TaskPackageNoLinks {
 $taskQueue=New-Object 'System.Collections.Generic.Queue[string]'
 $taskQueue.Enqueue($taskRoot)
 while($taskQueue.Count){
  foreach($taskEntry in @(Get-ChildItem -LiteralPath $taskQueue.Dequeue() -Force)){
   if($taskEntry.Attributes -band [IO.FileAttributes]::ReparsePoint){throw '安装目录内包含文件或目录链接。为保护链接目标，未卸载；请先还原安装目录内的链接。'}
   if($taskEntry.PSIsContainer){$taskQueue.Enqueue($taskEntry.FullName)}
  }
 }
}
function Test-TaskPermissionDenied($ErrorObject){
 $taskException=if($ErrorObject -is [Management.Automation.ErrorRecord]){$ErrorObject.Exception}else{$ErrorObject}
 while($taskException){
  if($taskException -is [UnauthorizedAccessException] -or $taskException -is [Security.SecurityException] -or ($taskException.HResult -band 65535) -eq 5 -or ($taskException -is [ComponentModel.Win32Exception] -and $taskException.NativeErrorCode -eq 5)){return $true}
  $taskException=$taskException.InnerException
 }
 return $false
}
function Test-TaskDirectoryWritable([string]$Path){
 $taskExisting=$Path
 while(!(Test-Path -LiteralPath $taskExisting)){$taskExisting=Split-Path -Parent $taskExisting;if(!$taskExisting){throw ('没有找到安装目录的父目录：'+$Path)}}
 if(!(Get-Item -LiteralPath $taskExisting -Force).PSIsContainer){throw ('安装路径被文件占用：'+$taskExisting)}
 $taskProbe=Join-Path $taskExisting ('.TextTools-permission-'+[Guid]::NewGuid().ToString('N')+'.tmp')
 try{[IO.File]::WriteAllText($taskProbe,'IllustratorTextTools installer permission probe')}
 catch{throw (New-Object IO.IOException(('无法写入目录：'+$taskExisting),$_.Exception))}
 finally{if([IO.File]::Exists($taskProbe)){[IO.File]::Delete($taskProbe)}}
}
try{
 Test-TaskNativeStorage
 if($Mode -eq 'Validate'){
  if(![Environment]::Is64BitOperatingSystem -or [Environment]::OSVersion.Version.Major -lt 10){throw '需要 Windows 10/11 64 位。'}
  if($taskRoot.StartsWith('\\') -or $taskRoot.Length -gt 90){throw '请选择路径较短的本地磁盘文件夹。'}
  Test-TaskPlainPath $taskRoot
  $taskDrive=New-Object IO.DriveInfo([IO.Path]::GetPathRoot($taskRoot))
  if($taskDrive.DriveType -ne [IO.DriveType]::Fixed -or $taskDrive.AvailableFreeSpace -lt 2500MB){throw '请选择本地固定磁盘，并预留至少 2.5 GB 可用空间。'}
  Test-TaskDirectoryWritable $taskRoot
  foreach($taskUserFolder in @([Environment]::GetFolderPath('Startup'),[Environment]::GetFolderPath('Programs'))){
   if(!$taskUserFolder){throw '找不到当前用户的 Windows 开始菜单或启动文件夹。'}
   Test-TaskPlainPath $taskUserFolder
   Test-TaskDirectoryWritable $taskUserFolder
  }
  $taskOperationProbe=New-Object Threading.Mutex($false,'Local\IllustratorTextToolsOperation')
  $taskProbeOwns=$false
  try{
   try{$taskProbeOwns=$taskOperationProbe.WaitOne(0)}catch [Threading.AbandonedMutexException]{$taskProbeOwns=$true}
   if(!$taskProbeOwns){throw '文字助手正在处理任务，未开始安装。请等待任务完成后重试。'}
  }finally{if($taskProbeOwns){$taskOperationProbe.ReleaseMutex()};$taskOperationProbe.Dispose()}
  Write-Output '环境检查通过。';exit 0
 }
 $taskInstallMutex=New-Object Threading.Mutex($false,'Local\IllustratorTextToolsInstall')
 try{$taskInstallOwns=$taskInstallMutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$taskInstallOwns=$true}
 if(!$taskInstallOwns){throw '另一个文字助手安装或卸载正在执行，请等其结束。'}
 $taskOwner=Get-TaskOwner
 Test-TaskPackageNoLinks
 if($taskOwner.userSid -ne $taskUser -or $taskOwner.distribution -ne 'agent'){throw '请使用安装文字助手的同一个 Windows 账户卸载。'}
 $taskOperationMutex=New-Object Threading.Mutex($false,'Local\IllustratorTextToolsOperation')
 try{$taskOperationOwns=$taskOperationMutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$taskOperationOwns=$true}
 if(!$taskOperationOwns){throw '文字助手正在处理任务，请等待完成后再卸载。'}
 . (Join-Path $taskRoot 'session-launcher.ps1')
 if((Get-TextToolsStartupRoot) -eq $taskRoot){
  Stop-TextToolsSession
  if((Get-TextToolsStartupRoot) -ne $taskRoot){throw '启动快捷方式刚被其他操作修改，已保留。'}
  try{[IO.File]::Delete($textToolsStartupLink)}catch{Start-TextToolsWatcher $taskRoot;throw}
 }
 # Never remove another installation's start-menu links.
 $taskMenu=Join-Path ([Environment]::GetFolderPath('Programs')) 'AI文字助手'
 if(Test-Path -LiteralPath $taskMenu){
  $taskShell=New-Object -ComObject WScript.Shell
  foreach($taskLink in @(Get-ChildItem -LiteralPath $taskMenu -Filter '*.lnk' -File)){
   $taskShortcut=$taskShell.CreateShortcut($taskLink.FullName)
   if($taskShortcut.TargetPath.StartsWith($taskRoot+'\',[StringComparison]::OrdinalIgnoreCase) -or $taskShortcut.Arguments.Contains($taskRoot+'\')){[IO.File]::Delete($taskLink.FullName)}
  }
  if(!@(Get-ChildItem -LiteralPath $taskMenu -Force).Count){[IO.Directory]::Delete($taskMenu)}
 }
 Write-Output '卸载配置已清理。用户添加的其他文件会保留。';exit 0
}catch{
 $taskError=$_.Exception.Message
 $taskPermissionDenied=Test-TaskPermissionDenied $_
 if($taskPermissionDenied){$taskError+=' 当前账户没有所需权限，请向用户说明受限路径并取得确认。'}
 Write-Output $taskError
 if($taskPermissionDenied){exit 5};exit 1
}finally{
 if($taskOperationOwns){$taskOperationMutex.ReleaseMutex()}
 if($taskOperationMutex){$taskOperationMutex.Dispose()}
 if($taskInstallOwns){$taskInstallMutex.ReleaseMutex()}
 if($taskInstallMutex){$taskInstallMutex.Dispose()}
}
