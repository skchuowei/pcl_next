param(
    [switch]$SkipPublish,
    [string]$OutputDir = ""
)

# 打包官方联机扩展 official.nextlink 为 .pclnx（zip 容器，plugin.json 在包根）。
#   包内只放运行时需要的文件：plugin.json、README.md、tools\*（5 个 .cmd + NextLink.exe）；
#   src\（源码）、docs\、packages\ 不进包。
#   默认先 dotnet publish 重编 NextLink.exe 到 tools\，-SkipPublish 跳过重编只打包。

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path -Parent $PSScriptRoot
$extDir = Join-Path $repoRoot "extensions\official.nextlink"
$srcProj = Join-Path $extDir "src\NextLink.csproj"
$toolsDir = Join-Path $extDir "tools"
$manifestPath = Join-Path $extDir "plugin.json"

if (-not (Test-Path -LiteralPath $manifestPath)) { throw "找不到 plugin.json：$manifestPath" }
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$id = [string]$manifest.id
$version = [string]$manifest.version
if ([string]::IsNullOrWhiteSpace($id) -or [string]::IsNullOrWhiteSpace($version)) {
    throw "plugin.json 缺少 id 或 version"
}

if (-not $SkipPublish) {
    $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source)
    if (-not $dotnet) {
        $fallback = "C:\Program Files\dotnet\dotnet.exe"
        if (Test-Path -LiteralPath $fallback) { $dotnet = $fallback } else { throw "找不到 dotnet，无法编译 NextLink.exe" }
    }
    New-Item -ItemType Directory -Force -Path $toolsDir | Out-Null
    # 仓库根 Directory.Build.props 的 PclRidGuard 要求显式传 -r；自包含单文件属性都写在 NextLink.csproj 里。
    $publishDirArg = "PublishDir=$toolsDir\"
    Write-Output "publish: $srcProj -> $toolsDir"
    & $dotnet publish $srcProj -c Release -r win-x64 --self-contained true "-p:$publishDirArg" -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE）" }
}

$exePath = Join-Path $toolsDir "NextLink.exe"
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "找不到 $exePath（请先不带 -SkipPublish 运行本脚本编译一次）"
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $extDir "packages"
}
$outFull = [System.IO.Path]::GetFullPath($OutputDir)
New-Item -ItemType Directory -Force -Path $outFull | Out-Null
$outFile = Join-Path $outFull "$id-$version.pclnx"
if (Test-Path -LiteralPath $outFile) { Remove-Item -LiteralPath $outFile -Force }

# 暂存目录：只放要进包的文件
$stage = Join-Path ([System.IO.Path]::GetTempPath()) ("nl-pack-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $stage "tools") | Out-Null
    Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $stage "plugin.json")
    Copy-Item -LiteralPath (Join-Path $extDir "README.md") -Destination (Join-Path $stage "README.md")
    Get-ChildItem -LiteralPath $toolsDir -File | Copy-Item -Destination (Join-Path $stage "tools")
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $outFile, [System.IO.Compression.CompressionLevel]::Optimal, $false)
}
finally {
    Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
}

# 自检：条目清单、根 plugin.json、禁用本地库后缀、包大小上限（扩展市场 PackageMaxBytes = 32 MB）
$forbidden = @(".so", ".dylib", ".node")
$maxBytes = 32L * 1024 * 1024
$zip = [System.IO.Compression.ZipFile]::OpenRead($outFile)
try {
    $names = @($zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
    if ($names -notcontains "plugin.json") { throw "包根缺少 plugin.json" }
    foreach ($name in $names) {
        $ext = [System.IO.Path]::GetExtension($name).ToLowerInvariant()
        if ($forbidden -contains $ext) { throw "包内含禁止的本地库：$name" }
        if ($name.StartsWith("src/") -or $name.StartsWith("docs/") -or $name.StartsWith("packages/")) {
            throw "包内混入了不该进包的文件：$name"
        }
    }
}
finally {
    $zip.Dispose()
}

$bytes = [System.IO.File]::ReadAllBytes($outFile)
if ($bytes.LongLength -gt $maxBytes) {
    throw ("包大小 {0} 字节超过扩展市场 32 MB 上限（{1} 字节）" -f $bytes.LongLength, $maxBytes)
}
$sha256 = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
Write-Output "package: $outFile"
Write-Output "id: $id"
Write-Output "version: $version"
Write-Output "entries: $($names.Count)"
$names | Sort-Object | ForEach-Object { Write-Output "  $_" }
Write-Output "size: $($bytes.LongLength)"
Write-Output "sha256: $sha256"