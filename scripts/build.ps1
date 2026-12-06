$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
dotnet publish (Join-Path $repo 'src\TextTools\TextTools.csproj') -c Release -r win-x64 --self-contained true -o (Join-Path $repo 'artifacts\win-x64')
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Host 'App built. Add the offline runtime with scripts\prepare-runtime.ps1 before running.'

