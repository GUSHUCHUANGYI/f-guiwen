param([Parameter(Mandatory=$true)][string]$ConfigPath)
$ErrorActionPreference='Stop'
$agentReportRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'reports'))
$agentConfigPath=[IO.Path]::GetFullPath($ConfigPath)
if((Split-Path -Parent $agentConfigPath) -ne $agentReportRoot){throw 'Agent 配置路径无效。'}
$agentConfig=Get-Content -LiteralPath $agentConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
if($agentConfig.token -notmatch '^[0-9a-f]{32}$' -or (Split-Path -Leaf $agentConfigPath) -ne ($agentConfig.token+'.config.json') -or $agentConfig.mode -notin @('Check','Install','Status','Repair','Uninstall')){throw 'Agent 配置归属无效。'}
foreach($agentP in @($agentConfig.result,$agentConfig.log)){if((Split-Path -Parent ([IO.Path]::GetFullPath($agentP))) -ne $agentReportRoot){throw '报告路径超出本文件包。'}}
try{
 Start-Transcript -LiteralPath $agentConfig.log -Force | Out-Null
 $agentValue=& (Join-Path $PSScriptRoot 'deploy-core.ps1') -Mode $agentConfig.mode -DestinationBase $agentConfig.destination
 $agentText=$agentValue | ConvertTo-Json -Depth 8
}catch{
 $agentDenied=$false;$agentException=$_.Exception
 while($agentException){if($agentException -is [UnauthorizedAccessException] -or $agentException -is [Security.SecurityException] -or ($agentException.HResult -band 65535) -eq 5){$agentDenied=$true};$agentException=$agentException.InnerException}
 $agentText=[pscustomobject]@{ok=$false;error=$_.Exception.Message;permission_required=$agentDenied;requires_user_confirmation=$agentDenied;stage='worker';log=$agentConfig.log} | ConvertTo-Json
}
finally{try{Stop-Transcript | Out-Null}catch{}}
[IO.File]::WriteAllText($agentConfig.result,$agentText,(New-Object Text.UTF8Encoding($false)))
