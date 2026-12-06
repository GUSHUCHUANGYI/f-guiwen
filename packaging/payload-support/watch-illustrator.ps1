param([string]$ReadyEvent)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'session-launcher.ps1')

$watchMutex = New-Object Threading.Mutex($false, 'Local\IllustratorTextToolsSessionWatcher')
$watchOwns = $false
$watchStop = $null
$watchReady = $null
$watchSession = [Diagnostics.Process]::GetCurrentProcess().SessionId
$watchLog = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'IllustratorTextTools\logs\watcher.log'
try {
    try { $watchOwns = $watchMutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $watchOwns = $true }
    if (!$watchOwns) { exit 0 }

    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $watchLog))
    if ((Get-TextToolsStartupRoot) -ne $PSScriptRoot) { exit 0 }
    $watchStop = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::ManualReset, 'Local\IllustratorTextToolsStopWatcher')
    if ($ReadyEvent) {
        $watchReady = [Threading.EventWaitHandle]::OpenExisting($ReadyEvent)
        [void]$watchReady.Set()
    }

    # Start the existing guard once per Illustrator process. A deliberate exit
    # pauses it for that session; another Illustrator launch enables it again.
    $watchSeen = @{}
    while (!$watchStop.WaitOne(0)) {
        $watchPresent = @{}
        foreach ($watchHost in @(Get-Process -Name Illustrator -ErrorAction SilentlyContinue)) {
            try {
                if ($watchHost.SessionId -ne $watchSession) { continue }
                $watchId = $watchHost.Id
                $watchPresent[$watchId] = $true
                if ($watchSeen.ContainsKey($watchId)) { continue }
                if ($watchHost.MainWindowHandle -eq [IntPtr]::Zero -or !$watchHost.Responding -or
                    [string]::IsNullOrWhiteSpace($watchHost.MainWindowTitle) -or $watchHost.MainWindowTitle -match '(?i)starting|loading|splash') { continue }
                $watchProcess = Start-TextToolsSession $PSScriptRoot
                if ($watchProcess) { $watchProcess.Dispose() }
                $watchSeen[$watchId] = $true
            } catch {
                Add-Content -LiteralPath $watchLog -Value ("$(Get-Date -Format o) Illustrator detection: "+$_.Exception.Message) -Encoding UTF8
            } finally { $watchHost.Dispose() }
        }
        foreach ($watchId in @($watchSeen.Keys)) {
            if (!$watchPresent.ContainsKey($watchId)) { $watchSeen.Remove($watchId) }
        }
        if ($watchStop.WaitOne(1200)) { break }
    }
} catch {
    try { Add-Content -LiteralPath $watchLog -Value ("$(Get-Date -Format o) "+$_.Exception.Message) -Encoding UTF8 } catch {}
    exit 1
} finally {
    if ($watchReady) { $watchReady.Dispose() }
    if ($watchStop) { $watchStop.Dispose() }
    if ($watchOwns) { $watchMutex.ReleaseMutex() }
    $watchMutex.Dispose()
}
