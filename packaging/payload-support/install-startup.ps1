param([string]$PreviousRoot)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'session-launcher.ps1')

$operation = New-Object Threading.Mutex($false, 'Local\IllustratorTextToolsOperation')
$ownsOperation = $false
$changed = $false
$stoppedPrevious = $false
$previousLink = $null
try {
    try { $ownsOperation = $operation.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $ownsOperation = $true }
    if (!$ownsOperation) { throw '文字助手正在处理任务。完成后可重新安装。' }

    # Check the actual engines before changing the active startup entry.
    $runtime = Invoke-TextToolsUserProbe $PSScriptRoot 'runtime' 90
    if (!$runtime.ok) { throw ('离线引擎自检失败：' + $runtime.message) }

    $startupBefore = Get-TextToolsStartupRoot
    if ($startupBefore -and $startupBefore -ne $PreviousRoot) { throw '文字助手启动快捷方式刚被其他操作修改。' }
    if ($startupBefore) { $previousLink = [IO.File]::ReadAllBytes($textToolsStartupLink) }
    $stoppedPrevious = $true
    Stop-TextToolsSession
    Set-TextToolsStartup $PSScriptRoot $startupBefore
    $changed = $true
    if ((Get-TextToolsStartupRoot) -ne $PSScriptRoot) { throw 'Windows 启动快捷方式未指向新版本。' }
    Start-TextToolsWatcher $PSScriptRoot
    Write-Output '离线引擎自检通过，当前用户启动入口已登记。'
} catch {
    $failure = $_
    $rollbackError = $null
    if ($stoppedPrevious) {
        try {
            if ($changed) {
                Stop-TextToolsSession
                if ((Get-TextToolsStartupRoot) -ne $PSScriptRoot) { throw '启动快捷方式已被其他操作修改。' }
                if ($null -eq $previousLink) { [IO.File]::Delete($textToolsStartupLink) }
                else { [IO.File]::WriteAllBytes($textToolsStartupLink, $previousLink) }
            }
            if ($previousLink) { Start-TextToolsWatcher $PreviousRoot }
            elseif ($PreviousRoot -and @(Get-Process -Name Illustrator -ErrorAction SilentlyContinue).Count) {
                $oldGuard = Start-TextToolsSession $PreviousRoot
                if ($oldGuard) { $oldGuard.Dispose() }
            }
        } catch { $rollbackError = $_ }
    }
    if ($rollbackError) {
        $failure.Exception.Data['rollback_failed'] = $true
        $failure.Exception.Data['rollback_error'] = $rollbackError.Exception.Message
    }
    throw $failure
} finally {
    if ($ownsOperation) { $operation.ReleaseMutex() }
    $operation.Dispose()
}
