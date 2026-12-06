param([ValidateSet('Check','Install','Status','Repair','Uninstall')][string]$Mode='Check',[string]$DestinationBase)
$ErrorActionPreference='Stop'
$agentPayload=Join-Path $PSScriptRoot 'payload'
$agentBridge=Join-Path (Split-Path -Parent ([Environment]::GetFolderPath('CommonDocuments'))) 'IllustratorTextToolsStartup'
$agentLegacyPointer=Join-Path $agentBridge 'package-root.txt'
. (Join-Path $agentPayload 'session-launcher.ps1')
$agentCurrent=''
$agentRegistry='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\GushuIllustratorTextTools'
$agentWindowsPowerShell=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
$agentUser=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$agentStage='preflight';$agentTarget=$null;$agentCommitted=$false;$agentChangedRegistration=$false;$agentOwns=$false;$agentMutex=$null
$agentRollbackComplete=$true;$agentJournal=$null
function Assert-AgentPlain([string]$Path){
 $agentCursor=[IO.Path]::GetFullPath($Path)
 while($agentCursor){if(Test-Path -LiteralPath $agentCursor){if((Get-Item -LiteralPath $agentCursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw ('路径包含链接，已保留：'+$agentCursor)}};$agentNext=Split-Path -Parent $agentCursor;if($agentNext -eq $agentCursor){break};$agentCursor=$agentNext}
}
function Test-AgentPermission($ErrorObject){
 $agentException=$ErrorObject.Exception
 while($agentException){if($agentException -is [UnauthorizedAccessException] -or $agentException -is [Security.SecurityException] -or ($agentException.HResult -band 65535) -eq 5 -or ($agentException -is [ComponentModel.Win32Exception] -and $agentException.NativeErrorCode -eq 5)){return $true};$agentException=$agentException.InnerException}
 return $false
}
function Test-AgentFiles([string]$Root,$Manifest){
 Assert-AgentPlain $Root
 $agentKnown=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
 $agentActual=New-Object 'System.Collections.Generic.Dictionary[string,System.IO.FileInfo]' ([StringComparer]::OrdinalIgnoreCase)
 $agentScan=New-Object 'System.Collections.Generic.Queue[string]';$agentScan.Enqueue($Root)
 while($agentScan.Count){foreach($agentItem in @(Get-ChildItem -LiteralPath $agentScan.Dequeue() -Force)){
  if($agentItem.Attributes -band [IO.FileAttributes]::ReparsePoint){throw ('载荷包含链接，未继续：'+$agentItem.FullName)}
  if($agentItem.PSIsContainer){$agentScan.Enqueue($agentItem.FullName)}else{$agentActual.Add($agentItem.FullName,$agentItem)}
 }}
 foreach($agentEntry in $Manifest.files){
  $agentPath=[IO.Path]::GetFullPath((Join-Path $Root $agentEntry.path))
  if(!$agentPath.StartsWith($Root.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase) -or !$agentKnown.Add($agentEntry.path.Replace('/','\'))){throw '文件清单路径重复或超出文件包。'}
  if(!$agentActual.ContainsKey($agentPath) -or $agentActual[$agentPath].Length -ne $agentEntry.bytes -or (Get-FileHash -LiteralPath $agentPath -Algorithm SHA256).Hash -ne $agentEntry.sha256){throw ('文件缺失或校验不符：'+$agentEntry.path)}
 }
 return $agentKnown.Count
}
function Get-AgentCurrent {
 $active=Get-TextToolsStartupRoot
 if($active){return $active}
 $registered=(Get-ItemProperty -LiteralPath $agentRegistry -ErrorAction SilentlyContinue).InstallLocation
 if(!$registered){return ''}
 if([IO.File]::Exists($agentLegacyPointer) -and [IO.File]::ReadAllText($agentLegacyPointer,[Text.Encoding]::UTF8).Trim() -eq $registered){return $registered}
 # Keep a registered current version discoverable if its shortcut needs repair.
 $manifest=Assert-AgentOwnedRoot $registered
 if($manifest.startup -eq 'current_user'){return $registered}
 return ''
}
function Get-AgentRunState([string]$Root){
 $session=[Diagnostics.Process]::GetCurrentProcess().SessionId
 $listeners=@(Get-Process 'AI文字助手' -ErrorAction SilentlyContinue | Where-Object {$_.SessionId -eq $session -and $Root -and $_.Path -eq (Join-Path $Root 'AI文字助手.exe')})
 $hasHost=@(Get-Process Illustrator -ErrorAction SilentlyContinue | Where-Object {$_.SessionId -eq $session}).Count -gt 0
 $healthy=$listeners.Count -eq 1 -and (Test-AgentHealth)
 $state=if(!$Root){'not_installed'}elseif($healthy){'ready'}elseif($hasHost){'waiting_for_listener'}else{'waiting_for_illustrator'}
 return @{listeners=$listeners.Count;healthy=$healthy;activation_state=$state}
}
function Retire-AgentLegacy([string]$Root){
 $warnings=@()
 if(!$Root){return $warnings}
 try{
  # An earlier install may still have a Public pointer and an Illustrator hook.
  # Only retire the pointer if its recorded owner is this Windows account.
  if([IO.File]::Exists($agentLegacyPointer) -and [IO.File]::ReadAllText($agentLegacyPointer,[Text.Encoding]::UTF8).Trim() -eq $Root){
   Assert-AgentPlain $agentLegacyPointer
   [void](Assert-AgentOwnedRoot $Root)
   [IO.File]::WriteAllText($agentLegacyPointer,'')
  }
 }catch{$warnings+=('旧版启动指针保留：'+$agentLegacyPointer+'；'+$_.Exception.Message)}
 try{
  $recycle=& (Join-Path $agentTarget 'recycle-obsolete.ps1') -CurrentPackage $agentTarget -OldPackages @($Root)
  foreach($item in @($recycle.items | Where-Object {!$_.recycled})){$warnings+=($item.path+'；'+$item.message)}
 }catch{$warnings+=('旧版目录保留：'+$Root+'；'+$_.Exception.Message)}
 return $warnings
}
function Test-AgentHealth {
 $agentPing=$null;$agentPong=$null
 try{$agentPing=[Threading.EventWaitHandle]::OpenExisting('Local\IllustratorTextToolsPing');$agentPong=[Threading.EventWaitHandle]::OpenExisting('Local\IllustratorTextToolsPong');[void]$agentPong.Reset();[void]$agentPing.Set();return $agentPong.WaitOne(3000)}catch{return $false}finally{if($agentPing){$agentPing.Dispose()};if($agentPong){$agentPong.Dispose()}}
}
function Save-AgentRegistry {
 if(!(Test-Path -LiteralPath $agentRegistry)){return $null}
 $agentKey=Get-Item -LiteralPath $agentRegistry
 $agentValues=@{}
 foreach($agentName in $agentKey.GetValueNames()){$agentValues[$agentName]=[pscustomobject]@{value=$agentKey.GetValue($agentName,$null,[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames);kind=$agentKey.GetValueKind($agentName)}}
 return $agentValues
}
function Restore-AgentRegistration {
 if($null -ne $agentOldRegistry){
  $agentKey=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($agentRegistry.Substring(6),$true)
  if(!$agentKey){throw '无法打开可写的原卸载登记。'}
  try{
  foreach($agentName in @($agentKey.GetValueNames())){if(!$agentOldRegistry.ContainsKey($agentName)){$agentKey.DeleteValue($agentName,$false)}}
  foreach($agentName in $agentOldRegistry.Keys){$agentKey.SetValue($agentName,$agentOldRegistry[$agentName].value,$agentOldRegistry[$agentName].kind)}
  }finally{$agentKey.Dispose()}
 }elseif(Test-Path -LiteralPath $agentRegistry){$agentKey=Get-ItemProperty -LiteralPath $agentRegistry;if($agentKey.InstallLocation -eq $agentTarget){Remove-Item -LiteralPath $agentRegistry}}
 foreach($agentLink in $agentOldLinks.Keys){if($null -eq $agentOldLinks[$agentLink]){if([IO.File]::Exists($agentLink)){[IO.File]::Delete($agentLink)}}else{[IO.File]::WriteAllBytes($agentLink,$agentOldLinks[$agentLink])}}
}
function Assert-AgentOwnedRoot([string]$Root){
 Assert-AgentPlain $Root
 $agentMarker=Get-Content -LiteralPath (Join-Path $Root '_installer-owner.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 $agentStored=Get-Content -LiteralPath (Join-Path $Root 'FILE-MANIFEST.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 if($agentMarker.product -ne 'IllustratorTextToolsInstaller' -or $agentMarker.userSid -ne $agentUser -or $agentMarker.id -ne (Split-Path -Leaf $Root) -or $agentStored.version -ne '0.1.7'){throw '待修复目录不属于当前用户的文字助手，未修改。'}
 $agentAppEntry=@($agentStored.files | Where-Object {$_.path -eq 'AI文字助手.exe'})
 if($agentAppEntry.Count -ne 1 -or (Get-FileHash -LiteralPath (Join-Path $Root 'AI文字助手.exe')).Hash -ne $agentAppEntry[0].sha256){throw '待修复主程序与清单不符，未修改。'}
 return $agentStored
}
function Repair-AgentActiveEntries([string]$Root){
 $agentActiveManifest=Assert-AgentOwnedRoot $Root
 $agentRepairOld=Get-ItemProperty -LiteralPath $agentRegistry -ErrorAction SilentlyContinue
 if($agentRepairOld.InstallLocation -and $agentRepairOld.InstallLocation -ne $Root){[void](Assert-AgentOwnedRoot $agentRepairOld.InstallLocation)}
 $agentRepairMenu=Join-Path ([Environment]::GetFolderPath('Programs')) 'AI文字助手';Assert-AgentPlain $agentRepairMenu
 $agentRepairShell=New-Object -ComObject WScript.Shell
 foreach($agentName in @('启动文字助手.lnk','使用说明.lnk','卸载文字助手.lnk')){
  $agentLink=Join-Path $agentRepairMenu $agentName
  if(Test-Path -LiteralPath $agentLink){$agentExisting=$agentRepairShell.CreateShortcut($agentLink);$agentOwned=$false
   foreach($agentCandidate in @($Root,$agentRepairOld.InstallLocation) | Where-Object {$_}){if($agentExisting.TargetPath.StartsWith($agentCandidate+'\',[StringComparison]::OrdinalIgnoreCase) -or $agentExisting.Arguments.IndexOf($agentCandidate+'\',[StringComparison]::OrdinalIgnoreCase) -ge 0){$agentOwned=$true}}
   if(!$agentOwned){throw ('开始菜单项已有其他内容，未修复：'+$agentLink)}
  }
 }
 $agentRepairVersion=if($agentActiveManifest.installerRevision){$agentActiveManifest.installerRevision}else{$agentActiveManifest.version}
 $agentRepairAgent=Test-Path -LiteralPath (Join-Path $Root 'agent-maintenance.ps1')
 $agentRepairUninstall=if($agentRepairAgent){'"'+$agentWindowsPowerShell+'" -NoProfile -STA -ExecutionPolicy Bypass -File "'+(Join-Path $Root 'agent-maintenance.ps1')+'" -Mode Uninstall'}else{'"'+(Join-Path $Root 'uninstall.exe')+'"'}
 if(!(Test-Path -LiteralPath $agentRegistry)){New-Item -Path $agentRegistry -Force | Out-Null}
 foreach($agentPair in @{DisplayName='AI文字助手';DisplayVersion=$agentRepairVersion;InstallLocation=$Root;DisplayIcon=(Join-Path $Root 'AI文字助手.exe');UninstallString=$agentRepairUninstall}.GetEnumerator()){New-ItemProperty -LiteralPath $agentRegistry -Name $agentPair.Key -Value $agentPair.Value -PropertyType String -Force | Out-Null}
 foreach($agentName in @('NoModify','NoRepair')){New-ItemProperty -LiteralPath $agentRegistry -Name $agentName -Value 1 -PropertyType DWord -Force | Out-Null}
 [void][IO.Directory]::CreateDirectory($agentRepairMenu)
 foreach($agentName in @('启动文字助手.lnk','使用说明.lnk','卸载文字助手.lnk')){
  $agentLink=$agentRepairShell.CreateShortcut((Join-Path $agentRepairMenu $agentName));$agentLink.WorkingDirectory=$Root;$agentLink.WindowStyle=7;$agentLink.IconLocation=(Join-Path $Root 'AI文字助手.exe')+',0'
  if($agentName -eq '使用说明.lnk'){$agentLink.TargetPath=Join-Path $env:WINDIR 'System32\notepad.exe';$agentLink.Arguments='"'+(Join-Path $Root '使用说明.txt')+'"'}
  elseif($agentName -eq '卸载文字助手.lnk' -and !$agentRepairAgent){$agentLink.TargetPath=Join-Path $Root 'uninstall.exe';$agentLink.Arguments=''}
  elseif(!$agentRepairAgent){$agentLink.TargetPath=Join-Path $Root 'start-panel.vbs';$agentLink.Arguments=''}
  else{$agentLink.TargetPath=$agentWindowsPowerShell;$agentScript=if($agentName -eq '卸载文字助手.lnk'){'agent-maintenance.ps1'}else{'start-panel.ps1'};$agentLink.Arguments='-NoProfile -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "'+(Join-Path $Root $agentScript)+'"'+$(if($agentName -eq '卸载文字助手.lnk'){' -Mode Uninstall'}else{''})}
  $agentLink.Save()
 }
}
try{
 $agentCurrent=Get-AgentCurrent
 if($Mode -eq 'Status'){
  $registered=Get-ItemProperty -LiteralPath $agentRegistry -ErrorAction SilentlyContinue
  $activeManifest=if($agentCurrent){Assert-AgentOwnedRoot $agentCurrent}
  $startupRequired=$activeManifest.startup -eq 'current_user'
  $startupRegistered=$agentCurrent -and (Get-TextToolsStartupRoot) -eq $agentCurrent
  $matches=(!$agentCurrent -and !$registered.InstallLocation) -or
    ($agentCurrent -and $registered.InstallLocation -eq $agentCurrent -and (!$startupRequired -or $startupRegistered))
  $run=Get-AgentRunState $agentCurrent
  return [pscustomobject]@{ok=$matches;mode=$Mode;installed_root=$agentCurrent;registered_root=$registered.InstallLocation;needs_repair=(!$matches);package_revision=$activeManifest.installerRevision;startup_registered=[bool]$startupRegistered;listeners=$run.listeners;healthy=$run.healthy;activation_state=$run.activation_state;user_sid=$agentUser}
 }
 if($Mode -eq 'Repair'){
  if(!$agentCurrent){throw '未找到当前启用目录，保留现状，请查看部署报告。'}
  $agentMutex=New-Object Threading.Mutex($false,'Local\IllustratorTextToolsInstall');try{$agentOwns=$agentMutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$agentOwns=$true}
  if(!$agentOwns){throw '另一次部署正在执行，不能同时修复。'}
  Repair-AgentActiveEntries $agentCurrent
  $agentRepairManifest=Assert-AgentOwnedRoot $agentCurrent
  if($agentRepairManifest.startup -eq 'current_user'){
   Set-TextToolsStartup $agentCurrent $agentCurrent
   Start-TextToolsWatcher $agentCurrent
  }
  return [pscustomobject]@{ok=$true;mode=$Mode;installed_root=$agentCurrent;registration_repaired=$true;startup_pointer_unchanged=$true}
 }
 if($Mode -eq 'Uninstall'){
  if(!$agentCurrent){return [pscustomobject]@{ok=$true;mode=$Mode;already_uninstalled=$true}}
  $agentMaintenance=Join-Path $agentCurrent 'agent-maintenance.ps1'
  if(!(Test-Path -LiteralPath $agentMaintenance)){throw '当前版本使用旧安装方式，请先从 Windows 已安装的应用卸载；本 Agent 不执行未知卸载程序。'}
  return (& $agentMaintenance -Mode Uninstall)
 }
 if(![Environment]::Is64BitProcess){throw '预检和部署需要 64 位 Windows PowerShell；请使用 agent.ps1 默认入口，或在已授权的 64 位 PowerShell 中运行 Direct。'}
 $agentRootManifest=Get-Content -LiteralPath (Join-Path $PSScriptRoot 'PACKAGE-MANIFEST.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 if($agentRootManifest.product -ne 'IllustratorTextToolsAgent' -or $agentRootManifest.release -ne '0.1.7-agent18'){throw 'Agent 根清单不符。'}
 foreach($agentEntry in @($agentRootManifest.files | Where-Object {!$_.path.StartsWith('payload/') -or $_.path -eq 'payload/FILE-MANIFEST.json'})){
  $agentPath=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot $agentEntry.path))
  if(!$agentPath.StartsWith($PSScriptRoot+'\',[StringComparison]::OrdinalIgnoreCase) -or !(Test-Path -LiteralPath $agentPath) -or (Get-FileHash -LiteralPath $agentPath).Hash -ne $agentEntry.sha256){throw ('Agent 文件损坏：'+$agentEntry.path)}
 }
 $agentManifestPath=Join-Path $agentPayload 'FILE-MANIFEST.json'
 $agentManifest=Get-Content -LiteralPath $agentManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
 if($agentManifest.product -ne 'IllustratorTextTools' -or $agentManifest.version -ne '0.1.7' -or $agentManifest.distribution -ne 'agent' -or $agentManifest.installerRevision -ne '0.1.7.22'){throw 'Agent 文件包标识不一致。'}
 $agentSourceHash=(Get-FileHash -LiteralPath $agentManifestPath).Hash
 $agentOs=Get-CimInstance Win32_OperatingSystem
 $agentCpu=@(Get-CimInstance Win32_Processor)[0]
 if([version]$agentOs.Version -lt [version]'10.0' -or [int]$agentOs.BuildNumber -lt 14393 -or ![Environment]::Is64BitOperatingSystem -or $agentCpu.Architecture -ne 9){throw '当前文件包需要 Windows 10 1607 或更新的 Windows 10/11 x64（Intel/AMD）。Windows 7/8、32 位和 ARM 原生系统需要独立版本，未继续部署。'}
 if(!$DestinationBase){$DestinationBase=Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'AI文字助手'}
 $DestinationBase=[IO.Path]::GetFullPath($DestinationBase).TrimEnd('\');Assert-AgentPlain $DestinationBase
 $agentProspective=Join-Path $DestinationBase '0.1.7-99999-4294967295'
 $agentValidator=Join-Path $agentPayload 'installer-management.ps1'
 $agentValidatorRecord=@($agentManifest.files | Where-Object {$_.path -eq 'installer-management.ps1'})
 if($agentValidatorRecord.Count -ne 1 -or (Get-FileHash -LiteralPath $agentValidator).Hash -ne $agentValidatorRecord[0].sha256){throw '环境预检脚本损坏，未执行。'}
 $agentValidation=& $agentWindowsPowerShell -NoLogo -NoProfile -STA -ExecutionPolicy Bypass -File (Join-Path $agentPayload 'installer-management.ps1') -Mode Validate -PackageRoot $agentProspective 2>&1
 if($LASTEXITCODE -ne 0){$agentError=New-Object IO.IOException(($agentValidation -join "`n"));$agentError.Data['permission']=($LASTEXITCODE -eq 5);throw $agentError}
 Write-Host '检查完整载荷与 SHA256。'
 $agentKnown=Test-AgentFiles $agentPayload $agentManifest
 $agentChecks=[pscustomobject]@{windows_version=$agentOs.Version;windows_build=$agentOs.BuildNumber;architecture='x64';powershell=$PSVersionTable.PSVersion.ToString();host_required_for_install=$false;user_sid=$agentUser;payload_files=$agentManifest.files.Count;sha256_verified=$true;startup_and_storage_writable=$true;destination_base=$DestinationBase}
 if($Mode -eq 'Check'){return [pscustomobject]@{ok=$true;mode=$Mode;checks=$agentChecks;requires_user_permission=$false;source_manifest_sha256=$agentSourceHash}}
 $agentStage='installation_lock';$agentMutex=New-Object Threading.Mutex($false,'Local\IllustratorTextToolsInstall')
 try{$agentOwns=$agentMutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$agentOwns=$true}
 if(!$agentOwns){throw '另一次文字助手部署正在执行，请等待完成。'}
 $agentCurrent=Get-AgentCurrent
 if($agentCurrent){
  $agentCurrentManifest=Assert-AgentOwnedRoot $agentCurrent
  if($agentCurrentManifest.installerRevision -and [version]$agentCurrentManifest.installerRevision -gt [version]$agentManifest.installerRevision){throw '当前已安装版本更新，请使用新版本的安装包。'}
  $agentCurrentOwner=Get-Content -LiteralPath (Join-Path $agentCurrent '_installer-owner.json') -Raw -Encoding UTF8 | ConvertFrom-Json
  if($agentCurrentOwner.sourceManifestSha256 -eq $agentSourceHash){
   $agentIdempotentRegistration=Get-ItemProperty -LiteralPath $agentRegistry -ErrorAction SilentlyContinue
   if($agentIdempotentRegistration.InstallLocation -ne $agentCurrent){throw '当前文件已部署，入口登记不一致。请先运行 Repair。'}
   [void](Test-AgentFiles $agentCurrent $agentManifest)
   if((Get-TextToolsStartupRoot) -ne $agentCurrent){Set-TextToolsStartup $agentCurrent $agentCurrent}
   Start-TextToolsWatcher $agentCurrent
   $run=Get-AgentRunState $agentCurrent
   return [pscustomobject]@{ok=$true;mode=$Mode;already_installed=$true;installed_root=$agentCurrent;package_revision='0.1.7.22';checks=$agentChecks;startup_registered=$true;runtime_verified=$true;healthy=$run.healthy;activation_state=$run.activation_state}
  }
 }
 $agentStage='copy_payload'
 Write-Host '复制到新的独立版本目录。'
 $agentId='0.1.7-'+$PID+'-'+[Environment]::TickCount.ToString().TrimStart('-')
 $agentTarget=Join-Path $DestinationBase $agentId
 if(Test-Path -LiteralPath $agentTarget){throw '新版本目录已存在，未覆盖。'}
 New-Item -ItemType Directory -Path $agentTarget | Out-Null
 foreach($agentEntry in $agentManifest.files){$agentTo=Join-Path $agentTarget $agentEntry.path;[void][IO.Directory]::CreateDirectory((Split-Path -Parent $agentTo));[IO.File]::Copy((Join-Path $agentPayload $agentEntry.path),$agentTo,$false)}
 [void](Test-AgentFiles $agentTarget $agentManifest)
 $agentOwner=[pscustomobject]@{product='IllustratorTextToolsInstaller';version='0.1.7';installerRevision='0.1.7.22';id=$agentId;userSid=$agentUser;distribution='agent';sourceManifestSha256=$agentSourceHash;created=(Get-Date -Format o)}
 $agentOwnerPath=Join-Path $agentTarget '_installer-owner.json'
 [IO.File]::WriteAllText($agentOwnerPath,($agentOwner | ConvertTo-Json),(New-Object Text.UTF8Encoding($false)))
 $agentManifest.files=@($agentManifest.files)+@([pscustomobject]@{path='_installer-owner.json';bytes=(Get-Item -LiteralPath $agentOwnerPath).Length;sha256=(Get-FileHash -LiteralPath $agentOwnerPath).Hash.ToLowerInvariant()})
 [IO.File]::WriteAllText((Join-Path $agentTarget 'FILE-MANIFEST.json'),($agentManifest | ConvertTo-Json -Depth 8),(New-Object Text.UTF8Encoding($false)))
 $agentStage='register_user_entries';$agentOldRegistry=Save-AgentRegistry
 Write-Host '登记当前用户的启动与卸载入口。'
 if($null -ne $agentOldRegistry -and $agentOldRegistry['InstallLocation'].value -ne $agentCurrent){throw '同名应用登记指向其他目录，已保留。'}
 $agentMenu=Join-Path ([Environment]::GetFolderPath('Programs')) 'AI文字助手';$agentOldLinks=@{};$agentShell=New-Object -ComObject WScript.Shell
 foreach($agentName in @('启动文字助手.lnk','使用说明.lnk','卸载文字助手.lnk')){
  $agentLink=Join-Path $agentMenu $agentName
  $agentOldLinks[$agentLink]=if([IO.File]::Exists($agentLink)){[IO.File]::ReadAllBytes($agentLink)}else{$null}
  if([IO.File]::Exists($agentLink)){$agentExisting=$agentShell.CreateShortcut($agentLink);if(!$agentCurrent -or (!$agentExisting.TargetPath.StartsWith($agentCurrent+'\',[StringComparison]::OrdinalIgnoreCase) -and !$agentExisting.Arguments.Contains($agentCurrent+'\'))){throw ('同名开始菜单项不属于本插件：'+$agentLink)}}
 }
 $agentJournalFolder=Join-Path $PSScriptRoot 'reports';Assert-AgentPlain $agentJournalFolder;[void][IO.Directory]::CreateDirectory($agentJournalFolder)
 $agentJournal=Join-Path $agentJournalFolder ([Guid]::NewGuid().ToString('N')+'.transaction.json')
 $agentJournalLinks=@();foreach($agentName in $agentOldLinks.Keys){$agentJournalLinks+=@([pscustomobject]@{path=$agentName;base64=$(if($null -ne $agentOldLinks[$agentName]){[Convert]::ToBase64String($agentOldLinks[$agentName])}else{$null})})}
 [IO.File]::WriteAllText($agentJournal,([pscustomobject]@{product='IllustratorTextToolsTransaction';userSid=$agentUser;previous=$agentCurrent;target=$agentTarget;registry=$agentOldRegistry;links=$agentJournalLinks;created=(Get-Date -Format o)} | ConvertTo-Json -Depth 8),(New-Object Text.UTF8Encoding($false)))
 $agentChangedRegistration=$true
 if(!(Test-Path -LiteralPath $agentRegistry)){New-Item -Path $agentRegistry -Force | Out-Null}
 foreach($agentPair in @{DisplayName='AI文字助手';DisplayVersion='0.1.7.22';InstallLocation=$agentTarget;DisplayIcon=(Join-Path $agentTarget 'AI文字助手.exe');UninstallString=('"'+$agentWindowsPowerShell+'" -NoProfile -STA -ExecutionPolicy Bypass -File "'+(Join-Path $agentTarget 'agent-maintenance.ps1')+'" -Mode Uninstall')}.GetEnumerator()){New-ItemProperty -LiteralPath $agentRegistry -Name $agentPair.Key -Value $agentPair.Value -PropertyType String -Force | Out-Null}
 foreach($agentName in @('NoModify','NoRepair')){New-ItemProperty -LiteralPath $agentRegistry -Name $agentName -Value 1 -PropertyType DWord -Force | Out-Null}
 [void][IO.Directory]::CreateDirectory($agentMenu)
 foreach($agentName in @('启动文字助手.lnk','使用说明.lnk','卸载文字助手.lnk')){
  $agentLink=$agentShell.CreateShortcut((Join-Path $agentMenu $agentName));$agentLink.TargetPath=$agentWindowsPowerShell;$agentLink.WindowStyle=7;$agentLink.WorkingDirectory=$agentTarget
  if($agentName -eq '使用说明.lnk'){$agentLink.TargetPath=Join-Path $env:WINDIR 'System32\notepad.exe';$agentLink.Arguments='"'+(Join-Path $agentTarget '使用说明.txt')+'"'}
  else{$agentScript=if($agentName -eq '卸载文字助手.lnk'){'agent-maintenance.ps1'}else{'start-panel.ps1'};$agentLink.Arguments='-NoProfile -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "'+(Join-Path $agentTarget $agentScript)+'"'+$(if($agentScript -eq 'agent-maintenance.ps1'){' -Mode Uninstall'}else{''})}
  $agentLink.Save()
 }
 $agentStage='configure_startup'
 Write-Host '检查离线引擎并登记当前用户启动入口。'
 & (Join-Path $agentTarget 'install-startup.ps1') -PreviousRoot $agentCurrent | ForEach-Object {Write-Host $_}
 $agentCommitted=$true
 $agentCleanupWarnings=@(Retire-AgentLegacy $agentCurrent)
 $run=Get-AgentRunState $agentTarget
 return [pscustomobject]@{ok=$true;mode=$Mode;installed_root=$agentTarget;package_revision='0.1.7.22';startup_registered=$true;runtime_verified=$true;healthy=$run.healthy;activation_state=$run.activation_state;checks=$agentChecks;source_manifest_sha256=$agentSourceHash;user_confirmation_required=$false;cleanup_warnings=$agentCleanupWarnings}
}catch{
 $agentFailure=$_
 $agentPermission=(Test-AgentPermission $agentFailure) -or ($agentFailure.Exception.Data['permission'] -eq $true)
 if($agentFailure.Exception.Data['rollback_failed']){$agentRollbackComplete=$false}
 if(!$agentCommitted -and $agentChangedRegistration){try{Restore-AgentRegistration}catch{$agentRollbackComplete=$false;Write-Warning ('登记恢复需要检查：'+$_.Exception.Message)}}
 return [pscustomobject]@{ok=$false;mode=$Mode;stage=$agentStage;error=$agentFailure.Exception.Message;hresult=('0x{0:X8}' -f $agentFailure.Exception.HResult);stack=$agentFailure.ScriptStackTrace;rollback_error=$agentFailure.Exception.Data['rollback_error'];permission_required=$agentPermission;requires_user_confirmation=$agentPermission;instruction=$(if($agentPermission){'请向用户说明受限的具体路径，取得授权后使用同一 Windows 账户重试。不要修改 ACL、系统安全设置或全局执行策略；不要自动提权。'}else{'保留报告，按具体错误处理后重试；需要时执行 Repair 修复当前版本入口。'});installed_root=$(if($agentCommitted){$agentTarget}else{$agentCurrent});staged_root=$agentTarget;previous_configuration_preserved=(!$agentCommitted -and $agentRollbackComplete);needs_repair=(!$agentRollbackComplete);transaction_journal=$agentJournal}
}finally{if($agentOwns){$agentMutex.ReleaseMutex()};if($agentMutex){$agentMutex.Dispose()}}
