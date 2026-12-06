param([ValidateSet('Status','Uninstall')][string]$Mode='Status')
$ErrorActionPreference='Stop'
$agentRoot=[IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
$agentRegistry='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\GushuIllustratorTextTools'
$agentConfigurationRemoved=$false;$agentCleanupMutex=$null;$agentCleanupOwns=$false
try{
 $agentOwner=Get-Content -LiteralPath (Join-Path $agentRoot '_installer-owner.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 if($agentOwner.product -ne 'IllustratorTextToolsInstaller' -or $agentOwner.distribution -ne 'agent' -or $agentOwner.id -ne (Split-Path -Leaf $agentRoot) -or $agentOwner.userSid -ne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value){throw '安装归属或 Windows 用户不符，未修改。'}
 if($Mode -eq 'Status'){return [pscustomobject]@{ok=$true;root=$agentRoot;owner=$agentOwner}}
 $agentPs=Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
 $agentOutput=& $agentPs -NoProfile -STA -ExecutionPolicy Bypass -File (Join-Path $agentRoot 'installer-management.ps1') -Mode Uninstall -PackageRoot $agentRoot 2>&1
 if($LASTEXITCODE -ne 0){throw ($agentOutput -join "`n")}
 $agentConfigurationRemoved=$true
 $agentCleanupMutex=New-Object Threading.Mutex($false,'Local\IllustratorTextToolsInstall')
 try{$agentCleanupOwns=$agentCleanupMutex.WaitOne(0)}catch [Threading.AbandonedMutexException]{$agentCleanupOwns=$true}
 if(!$agentCleanupOwns){throw '启动配置已卸载；另一部署正在执行，暂保留文件。'}
 if(Test-Path -LiteralPath $agentRegistry){$agentValue=Get-ItemProperty -LiteralPath $agentRegistry;if($agentValue.InstallLocation -eq $agentRoot){Remove-Item -LiteralPath $agentRegistry}}
 $agentManifest=Get-Content -LiteralPath (Join-Path $agentRoot 'FILE-MANIFEST.json') -Raw -Encoding UTF8 | ConvertFrom-Json
 $agentKnown=New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase);[void]$agentKnown.Add('FILE-MANIFEST.json')
 foreach($agentEntry in $agentManifest.files){
  $agentFile=[IO.Path]::GetFullPath((Join-Path $agentRoot $agentEntry.path))
  if(!$agentFile.StartsWith($agentRoot+'\',[StringComparison]::OrdinalIgnoreCase)){throw '清单路径超出插件目录，文件保留。'}
  [void]$agentKnown.Add($agentEntry.path.Replace('/','\'))
  if(!(Test-Path -LiteralPath $agentFile) -or (Get-FileHash -LiteralPath $agentFile).Hash -ne $agentEntry.sha256){throw '配置已卸载；目录文件发生变化，保留文件供检查。'}
 }
 $agentQueue=New-Object 'System.Collections.Generic.Queue[string]';$agentQueue.Enqueue($agentRoot)
 while($agentQueue.Count){foreach($agentFile in @(Get-ChildItem -LiteralPath $agentQueue.Dequeue() -Force)){
  if($agentFile.Attributes -band [IO.FileAttributes]::ReparsePoint){throw '配置已卸载；目录包含链接，保留文件。'}
  if($agentFile.PSIsContainer){$agentQueue.Enqueue($agentFile.FullName)}elseif(!$agentKnown.Contains($agentFile.FullName.Substring($agentRoot.Length+1))){throw '配置已卸载；目录含用户文件，保留文件。'}
 }}
 $agentSource=[IO.File]::ReadAllText((Join-Path $agentRoot 'recycle-obsolete.ps1'),[Text.Encoding]::UTF8)
 $agentType=[regex]::Match($agentSource,"(?s)Add-Type -TypeDefinition @'\r?\n(.*?)\r?\n'@}").Groups[1].Value
 if(!$agentType.Contains('public static class TextToolsRecycle')){throw '回收模块缺失，保留插件文件。'}
 if(!('TextToolsRecycle' -as [type])){Add-Type -TypeDefinition $agentType}
 if([TextToolsRecycle]::Resolve($agentRoot) -ne $agentRoot){throw '插件路径身份发生变化，保留文件。'}
 [TextToolsRecycle]::Send($agentRoot)
 if(Test-Path -LiteralPath $agentRoot){throw '配置已卸载，文件暂被占用，已保留。'}
 return [pscustomobject]@{ok=$true;uninstalled=$true;root=$agentRoot;recycled=$true;illustrator_preserved=$true}
}catch{
 $agentDenied=$false;$agentException=$_.Exception
 while($agentException){if($agentException -is [UnauthorizedAccessException] -or $agentException -is [Security.SecurityException] -or ($agentException.HResult -band 65535) -eq 5){$agentDenied=$true};$agentException=$agentException.InnerException}
 if($LASTEXITCODE -eq 5){$agentDenied=$true}
 return [pscustomobject]@{ok=$false;mode=$Mode;error=$_.Exception.Message;root=$agentRoot;configuration_uninstalled=$agentConfigurationRemoved;files_retained=$true;permission_required=$agentDenied;requires_user_confirmation=$agentDenied;instruction='保留目录供检查。权限不足时请先说明具体路径并取得用户确认；不要删除未知文件或修改安全设置。'}
}finally{if($agentCleanupOwns){$agentCleanupMutex.ReleaseMutex()};if($agentCleanupMutex){$agentCleanupMutex.Dispose()}}
