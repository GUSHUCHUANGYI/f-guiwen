param(
    [Parameter(Mandatory=$true)][string]$RuntimeSource,
    [string]$Output
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $Output) { $Output = Join-Path $repo 'artifacts\win-x64' }
$source = (Resolve-Path -LiteralPath $RuntimeSource).Path
$target = [IO.Path]::GetFullPath($Output)
$required = @('runtime\python\python.exe','runtime\llama\llama-server.exe','runtime\packages\rapidocr','models\Hy-MT2-1.8B-Q4_K_M.gguf')
foreach ($relative in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $source $relative))) { throw "Missing offline dependency: $relative" }
}
if ($target -eq $source -or $target.StartsWith($source + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or $source.StartsWith($target + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Source and output must be separate, non-nested directories.'
}
New-Item -ItemType Directory -Path $target -Force | Out-Null
# Only dependency folders are copied. User history, logs and installation settings are excluded.
foreach ($name in @('runtime','models','licenses')) {
    $dependency = Join-Path $source $name
    if (Test-Path -LiteralPath $dependency) { Copy-Item -LiteralPath $dependency -Destination $target -Recurse -Force }
}
Write-Host "Offline dependencies prepared: $target"

