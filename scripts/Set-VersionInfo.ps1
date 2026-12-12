<#
.SYNOPSIS
    按《分支与发布规范》§5.1 / §5.2 写入 pcl-next 的版本常量。

.DESCRIPTION
    版本常量一律由发布流程写入（《分支与发布规范》§2「版本常量」一行）。
    本脚本是该流程的唯一入口。

    ── 2026-12-12 版本号体系改造（《计划-版本号体系改造.md》）──

    版本名 = 2.<大版本号4位>[-<渠道位><构建号>]

      · 大版本号 4 位 = 3 位周期号 + 1 位修订位；
        修订位 0 = 正式版基号，1~9 = 快照（SP）序号。
      · 渠道位：dev=1 / slush=2 / alpha=4 / beta=6；
        正式版不带后缀；快照沿用 dev 的 1。
      · 构建号 = 自固定锚点以来的提交数（不再叠加本机编译次数），
        至少 3 位补零，如 205 → 1205；满 999 进位后自然变 4 位（1000 → 11000）。

    示例：
        v2.1010-1205           → 开发版 2.1010-1205，VersionCode 101010205
        v2.1010-2205           → 收敛版 2.1010-2205，VersionCode 101020205
        v2.1010-4205           → 内测版 2.1010-4205，VersionCode 101040205
        v2.1010-6205           → 公测版 2.1010-6205，VersionCode 101060205
        v2.1010                → 正式版 2.1010，     VersionCode 101080000
        v2.1011-1205           → 快照 SP1 2.1011-1205，VersionCode 101110205

    VersionCode = 大版本号 × 100000 + 档位 × 10000 + 构建号，
    与「先比大版本号、再比渠道位、最后比构建号」的字典序等价。

    写入位置：
      · pcl-next/Modules/Base/ModBase.cs         → VersionBaseName / VersionCode / CommitHash
      · pcl-next/Modules/Base/ModBuildChannel.cs → ChannelVersionCodeBase（大版本号基址）
      · pcl-next/My Project/AssemblyInfo.cs      → AssemblyVersion / AssemblyFileVersion

.PARAMETER Channel
    渠道：Dev / Slush / Alpha / Beta / Rc / Snapshot。给了 -Tag 时以标签推导为准。

.PARAMETER Tag
    版本标签，如 v2.1010-1205。

.PARAMETER CommitHash
    提交哈希，写入 ModBase.CommitHash。

.PARAMETER BaseVersion
    4 位大版本号（如 1020）。用于 dev / slush 阶段推进周期：
    不带 -Tag 时，按它改写当前渠道的版本名。最迟在 alpha 第 1 版冻结。

.EXAMPLE
    ./scripts/Set-VersionInfo.ps1 -Tag v2.1010-1205 -CommitHash abc123
    ./scripts/Set-VersionInfo.ps1 -Channel Alpha -BaseVersion 1020
#>
[CmdletBinding()]
param(
    [ValidateSet('Dev', 'Slush', 'Alpha', 'Beta', 'Rc', 'Snapshot')]
    [string]$Channel = 'Dev',
    [string]$Tag = '',
    [string]$CommitHash = '',
    [int]$BaseVersion = 0
)

$ErrorActionPreference = 'Stop'
# 仓库根 = 含 pcl-next\pcl-next.csproj 的目录
$Root = $PSScriptRoot
while ($Root -and -not (Test-Path (Join-Path $Root 'pcl-next\pcl-next.csproj'))) {
    $Root = Split-Path -Parent $Root
}
if (-not $Root) { throw '未找到仓库根目录（应包含 pcl-next\pcl-next.csproj）' }

# ── 渠道 ↔ 渠道位 / 比较档位（《分支与发布规范》§5.2）────────────────────────
# 渠道位用于版本名（正式版不打印，快照沿用 dev 的 1）；
# 档位用于 VersionCode 与比较规则，必须严格递增：dev < slush < alpha < beta < 正式。
$Digit = @{ Dev = 1; Slush = 2; Alpha = 4; Beta = 6; Rc = 0; Snapshot = 1 }
$Rank = @{ Dev = 1; Slush = 2; Alpha = 4; Beta = 6; Rc = 8; Snapshot = 1 }
$ChannelOfDigit = @{ 1 = 'Dev'; 2 = 'Slush'; 4 = 'Alpha'; 6 = 'Beta' }

function Read-TextFile([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    $text = [System.Text.Encoding]::UTF8.GetString($bytes, $(if ($hasBom) { 3 } else { 0 }), $bytes.Length - $(if ($hasBom) { 3 } else { 0 }))
    return @{ Text = $text; Bom = $hasBom }
}

function Write-TextFile([string]$Path, [string]$Text, [bool]$Bom) {
    $enc = [System.Text.UTF8Encoding]::new($Bom)
    [System.IO.File]::WriteAllText($Path, $Text, $enc)
}

function Replace-Once([string]$Text, [string]$Pattern, [string]$Replacement, [string]$What) {
    $rx = [System.Text.RegularExpressions.Regex]::new($Pattern)
    if (-not $rx.IsMatch($Text)) { throw "未能在源码中找到待替换项：$What" }
    # .NET 的替换串里 $ 有特殊含义，先转义
    $safe = $Replacement -replace '\$', '$$$$'
    return $rx.Replace($Text, $safe, 1)
}

# ── 解析标签 / 推导版本名与版本号 ────────────────────────────────────────────
$VersionName = $null
$Build = 0

if ($Tag) {
    # 平台后缀（-Windows / -Linux / -Android）不参与版本推导，只做语法兼容。
    $m = [regex]::Match($Tag, '^(?:v)?2\.(?<bs>\d{4})(?:-(?<suffix>\d{3,}))?(?:-(?<platform>Windows|Linux|Android))?$')
    if (-not $m.Success) { throw "无法解析版本标签：$Tag（应形如 v2.1010-1205 / v2.1010）" }
    $BaseVersion = [int]$m.Groups['bs'].Value
    if ($m.Groups['suffix'].Success) {
        $suffix = $m.Groups['suffix'].Value
        $digit = [int]$suffix.Substring(0, 1)
        $Build = [int]$suffix.Substring(1)
        if (-not $ChannelOfDigit.ContainsKey($digit)) { throw "未知渠道位 $digit（标签 $Tag）：只允许 1 / 2 / 4 / 6" }
        $Channel = $ChannelOfDigit[$digit]
        # 修订位 > 0 的快照沿用 dev 渠道位，渠道以修订位为准
        if (($BaseVersion % 10) -gt 0) { $Channel = 'Snapshot' }
        elseif ($Channel -eq 'Snapshot') { throw "快照标签必须带非 0 修订位（如 v2.1011-1205），实际：$Tag" }
        $VersionName = "2.$BaseVersion-$suffix"
    }
    else {
        # 无后缀 = 正式版；末位必须是 0
        if (($BaseVersion % 10) -ne 0) { throw "正式版大版本号末位必须为 0（如 2.1010），实际：$Tag" }
        $Channel = 'Rc'
        $Build = 0
        $VersionName = "2.$BaseVersion"
    }
}
else {
    if ($BaseVersion -gt 0 -and ($BaseVersion -lt 1000 -or $BaseVersion -gt 9999)) {
        throw "-BaseVersion 必须是 4 位大版本号（如 1020），实际：$BaseVersion"
    }
    $base = Read-TextFile (Join-Path $Root 'pcl-next\Modules\Base\ModBase.cs')
    $m = [regex]::Match($base.Text, 'VersionBaseName\s*=\s*"(?<ver>[^"]+)"')
    if (-not $m.Success) { throw "无法从 ModBase.cs 读取 VersionBaseName" }
    $vm = [regex]::Match($m.Groups['ver'].Value, '^2\.(?<bs>\d{4})(?:-(?<suffix>\d{3,}))?$')
    if (-not $vm.Success) { throw "现有 VersionBaseName「$($m.Groups['ver'].Value)」不符合新格式 2.<4位>[-<渠道位构建号>]" }
    $current = [int]$vm.Groups['bs'].Value

    # 构建号：优先沿用现有后缀里的数字；没有后缀（正式版）时为 0
    if ($vm.Groups['suffix'].Success) {
        $Build = [int]$vm.Groups['suffix'].Value.Substring(1)
    }
    if ($BaseVersion -eq 0) {
        # 未指定大版本号：保持现有大版本号
        $BaseVersion = $current
    }
    else {
        $rev = $BaseVersion % 10
        if ($Channel -eq 'Rc' -and $rev -ne 0) { throw "正式版大版本号末位必须为 0，实际：$BaseVersion" }
        if ($Channel -ne 'Rc' -and $Channel -ne 'Snapshot' -and $rev -ne 0) {
            throw "dev / slush / alpha / beta 的大版本号末位必须为 0（修订位只给快照用），实际：$BaseVersion"
        }
    }
    if ($Channel -eq 'Rc') {
        $Build = 0
        $VersionName = "2.$BaseVersion"
    }
    else {
        $suffix = '{0}{1:000}' -f $Digit[$Channel], $Build
        $VersionName = "2.$BaseVersion-$suffix"
    }
}

$rev = $BaseVersion % 10
$cycle = [int][math]::Floor($BaseVersion / 10)
if ($Build -gt 9999) {
    throw "构建号 $Build 超出 9999：VersionCode 会溢出，请先推进周期号（-BaseVersion）"
}
$VersionCode = $BaseVersion * 100000 + $Rank[$Channel] * 10000 + $Build
$VersionCodeBase = $BaseVersion * 100000

# AssemblyVersion / AssemblyFileVersion 必须是 4 段数字，不能带短横与渠道位文字
$AssemblyVersion = "2.$cycle.$rev.$Build"

Write-Host "渠道：$Channel    版本名：$VersionName    版本号：$VersionCode    大版本号基址：$VersionCodeBase"

# ── 写入 ModBase.cs ──────────────────────────────────────────────────────────
# 注意：C# 工程才是实际参与编译的工程（pcl-next.csproj），.vb 那套已不参与构建。
$path = Join-Path $Root 'pcl-next\Modules\Base\ModBase.cs'
$f = Read-TextFile $path
$text = $f.Text
$text = Replace-Once $text 'public const string VersionBaseName = "[^"]*"' "public const string VersionBaseName = `"$VersionName`"" 'VersionBaseName'
$text = Replace-Once $text 'public const int VersionCode = [^;]*;' "public const int VersionCode = $VersionCode;" 'VersionCode'
$text = Replace-Once $text 'public const string CommitHash = "[^"]*"' "public const string CommitHash = `"$CommitHash`"" 'CommitHash'
Write-TextFile $path $text $f.Bom

# ── 写入 ModBuildChannel.cs（大版本号基址）────────────────────────────────────
$path = Join-Path $Root 'pcl-next\Modules\Base\ModBuildChannel.cs'
$f = Read-TextFile $path
$text = Replace-Once $f.Text 'public const int ChannelVersionCodeBase = \d+;' "public const int ChannelVersionCodeBase = $VersionCodeBase;" 'ChannelVersionCodeBase'
Write-TextFile $path $text $f.Bom

# ── 写入 AssemblyInfo.cs ─────────────────────────────────────────────────────
$path = Join-Path $Root 'pcl-next\My Project\AssemblyInfo.cs'
$f = Read-TextFile $path
$text = $f.Text
$text = Replace-Once $text '\[assembly: AssemblyVersion\("[^"]*"\)\]' "[assembly: AssemblyVersion(`"$AssemblyVersion`")]" 'AssemblyVersion'
$text = Replace-Once $text '\[assembly: AssemblyFileVersion\("[^"]*"\)\]' "[assembly: AssemblyFileVersion(`"$AssemblyVersion`")]" 'AssemblyFileVersion'
Write-TextFile $path $text $f.Bom

Write-Host "版本常量已写入（AssemblyVersion = $AssemblyVersion）。"