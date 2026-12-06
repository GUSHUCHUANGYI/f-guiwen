# Current-user startup, shared by setup, repair and the Start menu.
$textToolsPowerShell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
$textToolsStartupLink = Join-Path ([Environment]::GetFolderPath('Startup')) 'GushuIllustratorTextTools.lnk'

function Get-TextToolsWatcherArguments([string]$Root) {
    return '-NoLogo -NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + (Join-Path $Root 'watch-illustrator.ps1') + '"'
}

function Get-TextToolsStartupRoot {
    if (![IO.File]::Exists($textToolsStartupLink)) { return '' }
    if ((Get-Item -LiteralPath $textToolsStartupLink -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "启动快捷方式是文件链接，已保留：$textToolsStartupLink"
    }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($textToolsStartupLink)
    if (!$link.WorkingDirectory -or $link.TargetPath -ne $textToolsPowerShell -or
        $link.Arguments -ne (Get-TextToolsWatcherArguments $link.WorkingDirectory)) {
        throw "同名启动快捷方式的归属不明，已保留：$textToolsStartupLink"
    }
    return $link.WorkingDirectory
}

function Set-TextToolsStartup([string]$Root, [string]$PreviousRoot) {
    $before = Get-TextToolsStartupRoot
    if ($before -and $before -ne $PreviousRoot) { throw "启动快捷方式已指向其他目录：$textToolsStartupLink" }
    $folder = Split-Path -Parent $textToolsStartupLink
    [void][IO.Directory]::CreateDirectory($folder)
    $temp = Join-Path $folder ('.TextTools-' + [Guid]::NewGuid().ToString('N') + '.lnk')
    try {
        $link = (New-Object -ComObject WScript.Shell).CreateShortcut($temp)
        $link.TargetPath = $textToolsPowerShell
        $link.Arguments = Get-TextToolsWatcherArguments $Root
        $link.WorkingDirectory = $Root
        $link.WindowStyle = 7
        $link.IconLocation = (Join-Path $Root 'AI文字助手.exe') + ',0'
        $link.Save()
        if ($before) { [IO.File]::Replace($temp, $textToolsStartupLink, [NullString]::Value) }
        else { [IO.File]::Move($temp, $textToolsStartupLink) }
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

function Wait-TextToolsMutex([string]$Name, [int]$TimeoutMilliseconds) {
    $mutex = New-Object Threading.Mutex($false, $Name)
    try {
        try { $free = $mutex.WaitOne($TimeoutMilliseconds) }
        catch [Threading.AbandonedMutexException] { $free = $true }
        if ($free) { $mutex.ReleaseMutex() }
        return $free
    } finally { $mutex.Dispose() }
}

function Send-TextToolsSignal([string]$Name) {
    try { $signal = [Threading.EventWaitHandle]::OpenExisting($Name) }
    catch [Threading.WaitHandleCannotBeOpenedException] { return }
    try { [void]$signal.Set() } finally { $signal.Dispose() }
}

function Stop-TextToolsSession {
    Send-TextToolsSignal 'Local\IllustratorTextToolsStopWatcher'
    if (!(Wait-TextToolsMutex 'Local\IllustratorTextToolsSessionWatcher' 8000)) { throw '文字助手启动监视进程尚未退出。' }
    Send-TextToolsSignal 'Local\IllustratorTextToolsStopGuard'
    Send-TextToolsSignal 'Local\IllustratorTextToolsExit'
    if (!(Wait-TextToolsMutex 'Local\IllustratorTextToolsStartupGuard' 8000) -or
        !(Wait-TextToolsMutex 'Local\IllustratorTextToolsSingleInstance' 8000)) { throw '旧版文字助手尚未退出，稍后可重试。' }
}

function Start-TextToolsSession([string]$PackageRoot) {
    if (!(Wait-TextToolsMutex 'Local\IllustratorTextToolsStartupGuard' 0)) { return }
    $script = Join-Path $PackageRoot 'start-after-open.ps1'
    $arguments = '-NoLogo -NoProfile -NonInteractive -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "' +
        $script + '" -PackageRoot "' + $PackageRoot + '"'
    return Start-Process -FilePath $textToolsPowerShell -ArgumentList $arguments -WorkingDirectory $PackageRoot -WindowStyle Hidden -PassThru
}

function Start-TextToolsWatcher([string]$Root) {
    if (!(Wait-TextToolsMutex 'Local\IllustratorTextToolsSessionWatcher' 0)) { return }
    $name = 'Local\IllustratorTextToolsWatcherReady-' + [Guid]::NewGuid().ToString('N')
    $ready = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::ManualReset, $name)
    $process = $null
    try {
        $process = Start-Process -FilePath $textToolsPowerShell -ArgumentList ((Get-TextToolsWatcherArguments $Root) + ' -ReadyEvent ' + $name) `
            -WorkingDirectory $Root -WindowStyle Hidden -PassThru
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while ([DateTime]::UtcNow -lt $deadline) {
            if ($ready.WaitOne(150)) { return }
            if ($process.HasExited) { throw "文字助手启动监视进程退出，Windows 退出码 $($process.ExitCode)。" }
        }
        throw '文字助手启动监视进程未就绪。'
    } finally {
        if ($process) { $process.Dispose() }
        $ready.Dispose()
    }
}

function Invoke-TextToolsUserProbe([string]$PackageRoot, [ValidateSet('runtime','host')][string]$Mode, [int]$TimeoutSeconds = 90) {
    $probePath = Join-Path ([IO.Path]::GetTempPath()) ('TextTools-' + $Mode + '-' + [Guid]::NewGuid().ToString('N') + '.json')
    $process = $null
    try {
        $exe = Join-Path $PackageRoot 'AI文字助手.exe'
        $process = Start-Process -FilePath $exe -ArgumentList ('--verify-' + $Mode + ' --report "' + $probePath + '"') `
            -WorkingDirectory $PackageRoot -WindowStyle Hidden -PassThru
        if (!$process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill()
            [void]$process.WaitForExit(3000)
            throw "文字助手 $Mode 自检超时。"
        }
        if (![IO.File]::Exists($probePath)) { throw "文字助手 $Mode 自检没有生成报告，Windows 退出码 $($process.ExitCode)。" }
        return [IO.File]::ReadAllText($probePath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    } finally {
        if ($process) { $process.Dispose() }
        if ([IO.File]::Exists($probePath)) { [IO.File]::Delete($probePath) }
    }
}
