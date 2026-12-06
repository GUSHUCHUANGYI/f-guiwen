param(
    [ValidateSet('Check','Install','Status','Repair','Uninstall')][string]$Mode = 'Check',
    [string]$DestinationBase,
    [switch]$Direct
)
$ErrorActionPreference = 'Stop'
$worker = $null
$reports = Join-Path $PSScriptRoot 'reports'
$step = 'prepare_report'
$workerLog = $null
try {
    foreach ($start in @($PSScriptRoot, $reports)) {
        $cursor = [IO.Path]::GetFullPath($start)
        while ($cursor) {
            if ((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw ('Agent 路径包含链接：' + $cursor)
            }
            $cursor = Split-Path -Parent $cursor
        }
    }
    [void][IO.Directory]::CreateDirectory($reports)
    $token = [Guid]::NewGuid().ToString('N')
    $configPath = Join-Path $reports ($token + '.config.json')
    $resultPath = Join-Path $reports ($token + '.result.json')
    $workerLog = Join-Path $reports ($token + '.log')
    $config = @{ token = $token; mode = $Mode; destination = $DestinationBase; result = $resultPath; log = $workerLog }
    [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json), (New-Object Text.UTF8Encoding($false)))

    # A 32-bit caller on x64 Windows must use the same native PowerShell as setup.
    $system = if ([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess) { 'Sysnative' } else { 'System32' }
    $ps = Join-Path $env:WINDIR ($system + '\WindowsPowerShell\v1.0\powershell.exe')
    $arguments = '-NoLogo -NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "' +
        (Join-Path $PSScriptRoot 'agent-worker.ps1') + '" -ConfigPath "' + $configPath + '"'
    $step = 'start_worker'
    $worker = Start-Process -FilePath $ps -ArgumentList $arguments -WorkingDirectory $PSScriptRoot -WindowStyle Hidden -PassThru
    $step = 'wait_for_worker'
    if (!$worker.WaitForExit(900000)) { throw "部署仍在执行，进程 $($worker.Id)。请等待结果；报告目录：$reports" }
    if (![IO.File]::Exists($resultPath)) { throw "部署助手未写出报告，Windows 退出码 $($worker.ExitCode)。日志：$workerLog" }
    $result = [IO.File]::ReadAllText($resultPath, [Text.Encoding]::UTF8)
    $outcome = $result | ConvertFrom-Json
    Write-Output $result
    if (!$outcome.ok) {
        if ($outcome.permission_required) { exit 5 }
        exit 1
    }
    exit 0
} catch {
    $failure = $_
    $denied = $false
    $exception = $failure.Exception
    while ($exception) {
        if ($exception -is [UnauthorizedAccessException] -or $exception -is [Security.SecurityException] -or
            ($exception.HResult -band 65535) -eq 5 -or
            ($exception -is [ComponentModel.Win32Exception] -and $exception.NativeErrorCode -eq 5)) { $denied = $true }
        $exception = $exception.InnerException
    }
    [pscustomobject]@{
        ok = $false; mode = $Mode; stage = $step; error = $failure.Exception.Message
        hresult = ('0x{0:X8}' -f $failure.Exception.HResult); stack = $failure.ScriptStackTrace
        permission_required = $denied; requires_user_confirmation = $denied; reports = $reports; log = $workerLog
        instruction = if ($denied) { '请将失败步骤和路径告知用户，取得确认后重试。' } else { '请查看报告并按对应步骤排查。' }
    } | ConvertTo-Json -Depth 5
    if ($denied) { exit 5 }
    exit 1
} finally {
    if ($worker) { $worker.Dispose() }
}
