param(
    [Parameter(Mandatory = $true)]
    [string]$ExtensionDir,
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$extFull = [System.IO.Path]::GetFullPath($ExtensionDir)
$manifestPath = Join-Path $extFull "plugin.json"
if (-not (Test-Path -LiteralPath $manifestPath)) {
    throw "找不到 plugin.json：$manifestPath"
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$id = [string]$manifest.id
$version = [string]$manifest.version
if ([string]::IsNullOrWhiteSpace($id) -or [string]::IsNullOrWhiteSpace($version)) {
    throw "plugin.json 缺少 id 或 version"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $OutputDir = Join-Path $repoRoot "extensions\official.hotfix\packages"
}
$outFull = [System.IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Force -Path $outFull | Out-Null

$fileName = "$id-$version.pclnx"
$outFile = Join-Path $outFull $fileName
if (Test-Path -LiteralPath $outFile) {
    Remove-Item -LiteralPath $outFile -Force
}

[System.IO.Compression.ZipFile]::CreateFromDirectory($extFull, $outFile, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$bytes = [System.IO.File]::ReadAllBytes($outFile)
$sha256 = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
Write-Output "package: $outFile"
Write-Output "id: $id"
Write-Output "version: $version"
Write-Output "size: $($bytes.LongLength)"
Write-Output "sha256: $sha256"
Write-Output "把上面的 size / sha256 填进 extensions\official.hotfix\index.json 对应通道。"