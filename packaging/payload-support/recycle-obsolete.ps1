param([Parameter(Mandatory=$true)][string]$CurrentPackage,[string[]]$OldPackages,[string[]]$OldArchives)
$ErrorActionPreference='Stop'

# Only complete, older packages registered by this plugin are candidates.
# Resolve Windows package/AppData redirection as well as ordinary junctions.
if(!('TextToolsRecycle' -as [type])){Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
[ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ITextToolsShellItem {
 [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
 [PreserveSig] int GetParent(out ITextToolsShellItem parent);
 [PreserveSig] int GetDisplayName(uint type, out IntPtr name);
 [PreserveSig] int GetAttributes(uint mask, out uint attributes);
 [PreserveSig] int Compare(ITextToolsShellItem other, uint hints, out int order);
}
[ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ITextToolsFileOperation {
 [PreserveSig] int Advise(IntPtr sink, out uint cookie);
 [PreserveSig] int Unadvise(uint cookie);
 [PreserveSig] int SetOperationFlags(uint flags);
 [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
 [PreserveSig] int SetProgressDialog(IntPtr dialog);
 [PreserveSig] int SetProperties(IntPtr changes);
 [PreserveSig] int SetOwnerWindow(IntPtr window);
 [PreserveSig] int ApplyPropertiesToItem(IntPtr item);
 [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
 [PreserveSig] int RenameItem(IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
 [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
 [PreserveSig] int MoveItem(IntPtr item, IntPtr target, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
 [PreserveSig] int MoveItems(IntPtr items, IntPtr target);
 [PreserveSig] int CopyItem(IntPtr item, IntPtr target, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
 [PreserveSig] int CopyItems(IntPtr items, IntPtr target);
 [PreserveSig] int DeleteItem(ITextToolsShellItem item, IntPtr sink);
 [PreserveSig] int DeleteItems(IntPtr items);
 [PreserveSig] int NewItem(IntPtr target, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string template, IntPtr sink);
 [PreserveSig] int PerformOperations();
 [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
}
public static class TextToolsRecycle {
 [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
 static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
 [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
 static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
 [DllImport("shell32.dll", CharSet=CharSet.Unicode, PreserveSig=true)]
 static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out ITextToolsShellItem item);
 static void Check(int hr){if(hr<0)Marshal.ThrowExceptionForHR(hr);}
 public static string Resolve(string path){
  using(var handle=CreateFile(path,0,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero)){
   if(handle.IsInvalid)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
   var buffer=new StringBuilder(32768);
   if(GetFinalPathNameByHandle(handle,buffer,(uint)buffer.Capacity,0)==0)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
   string result=buffer.ToString();
   if(result.StartsWith("\\\\?\\UNC\\"))return "\\\\"+result.Substring(8);
   return result.StartsWith("\\\\?\\")?result.Substring(4):result;
  }
 }
 public static void Send(string path){
  if(System.Threading.Thread.CurrentThread.GetApartmentState()!=System.Threading.ApartmentState.STA)throw new InvalidOperationException("STA required");
  object operation=Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09")));
  ITextToolsShellItem item=null;
  try{
   var files=(ITextToolsFileOperation)operation;
   // RECYCLEONDELETE, EARLYFAILURE, ALLOWUNDO, NO_UI, WANTNUKEWARNING.
   // A recycle failure never falls back to a direct filesystem delete.
   Check(files.SetOperationFlags(0x00080000u|0x00100000u|0x00000040u|0x00000614u|0x00004000u));
   Guid iid=new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
   Check(SHCreateItemFromParsingName(path,IntPtr.Zero,ref iid,out item));
   Check(files.DeleteItem(item,IntPtr.Zero));Check(files.PerformOperations());
   bool aborted;Check(files.GetAnyOperationsAborted(out aborted));
   if(aborted)throw new InvalidOperationException("Recycle operation aborted");
  }finally{if(item!=null)Marshal.ReleaseComObject(item);Marshal.ReleaseComObject(operation);}
 }
}
'@}

$taskCurrent=[TextToolsRecycle]::Resolve($CurrentPackage)
$taskManifest=Get-Content -LiteralPath (Join-Path $taskCurrent 'FILE-MANIFEST.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$taskVersion=[version]$(if($taskManifest.installerRevision){$taskManifest.installerRevision}else{$taskManifest.version})
$taskResults=New-Object 'System.Collections.Generic.List[object]'
$taskArchiveCandidates=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
foreach($taskArchivePath in @($OldArchives | Where-Object {$_})){[void]$taskArchiveCandidates.Add($taskArchivePath)}
function Add-TaskResult([string]$Path,[bool]$Done,[string]$Message){$taskResults.Add([pscustomobject]@{path=$Path;recycled=$Done;message=$Message})}
function Test-TaskOverlap([string]$Path){
 return $Path -eq $taskCurrent -or $Path.StartsWith($taskCurrent+'\',[StringComparison]::OrdinalIgnoreCase) -or $taskCurrent.StartsWith($Path+'\',[StringComparison]::OrdinalIgnoreCase)
}
function Send-TaskOwned([string]$Path,[string]$Scope){
 $taskAbsolute=[IO.Path]::GetFullPath($Path)
 if($taskAbsolute -ne $Scope -and !$taskAbsolute.StartsWith($Scope+'\',[StringComparison]::OrdinalIgnoreCase)){throw '回收路径超出旧插件范围。'}
 if(Test-TaskOverlap $taskAbsolute){throw '不能回收当前版本。'}
 [TextToolsRecycle]::Send($taskAbsolute)
 if(Test-Path -LiteralPath $taskAbsolute){throw '旧文件仍被占用，已保留。'}
 Add-TaskResult $taskAbsolute $true '已移入回收站'
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach($taskOld in @($OldPackages | Where-Object {$_} | Select-Object -Unique)){
 if(!(Test-Path -LiteralPath $taskOld -PathType Container)){continue}
 try{
  $taskRoot=[TextToolsRecycle]::Resolve($taskOld)
  if(Test-TaskOverlap $taskRoot){continue}
  $taskOldManifest=Get-Content -LiteralPath (Join-Path $taskRoot 'FILE-MANIFEST.json') -Raw -Encoding UTF8 | ConvertFrom-Json
  $taskExe=Join-Path $taskRoot 'AI文字助手.exe'
  $taskOldRevision=if($taskOldManifest.installerRevision){$taskOldManifest.installerRevision}else{$taskOldManifest.version}
  if([version]$taskOldRevision -ge $taskVersion){continue}
  if((Get-Item -LiteralPath $taskExe).VersionInfo.ProductVersion -ne $taskOldManifest.version){throw '旧目录版本标记不一致，已保留。'}
  $taskKnown=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  [void]$taskKnown.Add('FILE-MANIFEST.json')
  foreach($taskFile in $taskOldManifest.files){
   $taskInside=[IO.Path]::GetFullPath((Join-Path $taskRoot $taskFile.path))
   if(!$taskInside.StartsWith($taskRoot+'\',[StringComparison]::OrdinalIgnoreCase)){throw '旧版本清单路径无效，已保留。'}
   [void]$taskKnown.Add($taskFile.path.Replace('/','\'))
  }
  foreach($taskEssential in @('AI文字助手.exe','assets\host.jsx','assets\ocr_worker.py','runtime\python\python.exe','models\Hy-MT2-1.8B-Q4_K_M.gguf')){
   if(!$taskKnown.Contains($taskEssential) -or !(Test-Path -LiteralPath (Join-Path $taskRoot $taskEssential) -PathType Leaf)){throw '旧目录不是完整的文字助手安装，已保留。'}
  }
  $taskQueue=New-Object 'System.Collections.Generic.Queue[string]';$taskQueue.Enqueue($taskRoot)
  $taskLinks=New-Object 'System.Collections.Generic.List[string]'
  while($taskQueue.Count){
   foreach($taskFile in @(Get-ChildItem -LiteralPath $taskQueue.Dequeue() -Force)){
    $taskRelative=$taskFile.FullName.Substring($taskRoot.Length+1)
    if($taskFile.Attributes -band [IO.FileAttributes]::ReparsePoint){
     if(!$taskKnown.Contains($taskRelative) -and !(@($taskKnown | Where-Object { $_.StartsWith($taskRelative+'\',[StringComparison]::OrdinalIgnoreCase) }).Count)){throw ('旧目录含其他链接，已保留：'+$taskRelative)}
     $taskLinks.Add($taskFile.FullName)
    }elseif($taskFile.PSIsContainer){$taskQueue.Enqueue($taskFile.FullName)}
    elseif(!$taskKnown.Contains($taskRelative) -and $taskRelative -ne 'AI文字助手.pdb' -and $taskRelative -notmatch '(?i)^(runtime|_source)\\.*\\__pycache__\\[^\\]+\.pyc$'){
     throw ('旧目录含用户或未知文件，已保留：'+$taskRelative)
    }
   }
  }
  # Inspect only exact sibling installation archives, never arbitrary folders.
  $taskParent=Split-Path -Parent $taskRoot
  $taskArchives=New-Object 'System.Collections.Generic.List[string]'
  foreach($taskZip in @(Get-ChildItem -LiteralPath $taskParent -File -Filter 'AI文字助手-v*-完整安装包.zip')){
   if($taskZip.Name -notmatch '^AI文字助手-v(\d+\.\d+\.\d+)-完整安装包\.zip$' -or [version]$Matches[1] -ge $taskVersion){continue}
   $taskArchive=$null
   try{
    $taskArchive=[IO.Compression.ZipFile]::OpenRead($taskZip.FullName)
    $taskEntry=$taskArchive.GetEntry('AI文字助手/FILE-MANIFEST.json')
    if(!$taskEntry -or !$taskArchive.GetEntry('AI文字助手/AI文字助手.exe')){continue}
    $taskReader=New-Object IO.StreamReader($taskEntry.Open(),[Text.Encoding]::UTF8)
    try{$taskZipManifest=$taskReader.ReadToEnd() | ConvertFrom-Json}finally{$taskReader.Dispose()}
    if([version]$taskZipManifest.version -lt $taskVersion){$taskArchives.Add($taskZip.FullName)}
   }finally{if($taskArchive){$taskArchive.Dispose()}}
  }
  foreach($taskLink in $taskLinks){Send-TaskOwned $taskLink $taskRoot}
  Send-TaskOwned $taskRoot $taskRoot
  foreach($taskZip in $taskArchives){[void]$taskArchiveCandidates.Add($taskZip)}
 }catch{Add-TaskResult $taskOld $false $_.Exception.Message}
}
foreach($taskZip in $taskArchiveCandidates){
 if(!(Test-Path -LiteralPath $taskZip -PathType Leaf)){continue}
 $taskArchive=$null
 try{
  $taskZipItem=Get-Item -LiteralPath $taskZip
  if($taskZipItem.Name -notmatch '^AI文字助手-v(\d+\.\d+\.\d+)-完整安装包\.zip$'){throw '登记归档的文件名不符，已保留。'}
  $taskZipVersion=[version]$Matches[1]
  if($taskZipVersion -ge $taskVersion){continue}
  $taskArchive=[IO.Compression.ZipFile]::OpenRead($taskZip)
  $taskEntry=$taskArchive.GetEntry('AI文字助手/FILE-MANIFEST.json')
  if(!$taskEntry -or !$taskArchive.GetEntry('AI文字助手/AI文字助手.exe')){throw '归档缺少文字助手清单，已保留。'}
  $taskReader=New-Object IO.StreamReader($taskEntry.Open(),[Text.Encoding]::UTF8)
  try{$taskZipManifest=$taskReader.ReadToEnd() | ConvertFrom-Json}finally{$taskReader.Dispose()}
  if([version]$taskZipManifest.version -ne $taskZipVersion){throw '归档版本标记不一致，已保留。'}
  $taskZipKnown=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
  [void]$taskZipKnown.Add('AI文字助手/FILE-MANIFEST.json')
  foreach($taskZipFile in $taskZipManifest.files){[void]$taskZipKnown.Add('AI文字助手/'+$taskZipFile.path.Replace('\','/'))}
  foreach($taskZipEntry in $taskArchive.Entries){if(!$taskZipEntry.FullName.EndsWith('/') -and !$taskZipKnown.Contains($taskZipEntry.FullName)){throw '归档含未知文件，已保留。'}}
  $taskArchive.Dispose();$taskArchive=$null
  $taskAbsolute=[TextToolsRecycle]::Resolve($taskZip)
  Send-TaskOwned $taskAbsolute (Split-Path -Parent $taskAbsolute)
 }catch{Add-TaskResult $taskZip $false $_.Exception.Message}
 finally{if($taskArchive){$taskArchive.Dispose()}}
}
[pscustomobject]@{version=$taskManifest.version;items=$taskResults.ToArray()}
