<#
.SYNOPSIS
    校验《分支与发布规范》§5.2 的版本号规则（2026-12-12 新体系）。

.DESCRIPTION
    在临时目录里对 scripts\Set-VersionInfo.ps1 跑一组标签用例，逐个读回写入的
    版本名与 VersionCode，然后校验三件事：

      1. 每个用例算出的版本名 / 版本号与规范给出的期望值一致；
      2. 同一大版本号下，渠道档位严格递增：dev < slush < alpha < beta < 正式 < 快照；
      3. 正式版不得带渠道位、大版本号末位必须为 0（反例必须被脚本拒绝）。

    脚本只读仓库源码，运行在临时副本上，不会改动工作区。

.EXAMPLE
    ./scripts/Test-VersionMatrix.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

# ── 定位仓库根 ──────────────────────────────────────────────────────────────
$Root = $PSScriptRoot
while ($Root -and -not (Test-Path (Join-Path $Root 'pcl-next\pcl-next.csproj'))) {
    $Root = Split-Path -Parent $Root
}
if (-not $Root) { throw '未找到仓库根目录（应包含 pcl-next\pcl-next.csproj）' }
$Script = Join-Path $Root 'scripts\Set-VersionInfo.ps1'
if (-not (Test-Path $Script)) { throw "未找到版本脚本：$Script" }

# ── 用例：标签 → 期望版本名 / 期望 VersionCode ───────────────────────────────
# VersionCode = 大版本号 × 100000 + 档位 × 10000 + 构建号
#              档位：dev 1 / slush 2 / alpha 4 / beta 6 / 正式 8 / 快照 1
$Cases = @(
    @{ Tag = 'v2.1010-1205';        Name = '2.1010-1205'; Code = 101010205; What = 'dev 起点' }
    @{ Tag = 'v2.1010-1419';        Name = '2.1010-1419'; Code = 101010419; What = 'dev 4.19 示例' }
    @{ Tag = 'v2.1010-1999';        Name = '2.1010-1999'; Code = 101010999; What = 'dev 满位' }
    @{ Tag = 'v2.1010-11000';       Name = '2.1010-11000'; Code = 101011000; What = 'dev 进位成 5 位' }
    @{ Tag = 'v2.1010-2205';        Name = '2.1010-2205'; Code = 101020205; What = 'slush' }
    @{ Tag = 'v2.1010-4205';        Name = '2.1010-4205'; Code = 101040205; What = 'alpha' }
    @{ Tag = 'v2.1010-6205';        Name = '2.1010-6205'; Code = 101060205; What = 'beta' }
    @{ Tag = 'v2.1010';             Name = '2.1010';      Code = 101080000; What = '正式版（不带渠道位）' }
    @{ Tag = 'v2.1011-1205';        Name = '2.1011-1205'; Code = 101110205; What = '快照 SP1（沿用 dev 渠道位）' }
    @{ Tag = 'v2.1012-1205';        Name = '2.1012-1205'; Code = 101210205; What = '快照 SP2' }
    @{ Tag = 'v2.1020-1205';        Name = '2.1020-1205'; Code = 102010205; What = '下一周期 dev' }
    @{ Tag = 'v2.1010-1205-Windows'; Name = '2.1010-1205'; Code = 101010205; What = '带平台后缀' }
)

# ── 必须被拒绝的反例 ────────────────────────────────────────────────────────
$BadCases = @(
    @{ Tag = 'v2.1022'; Why = '正式版大版本号末位非 0' }
)

# ── 准备临时副本 ────────────────────────────────────────────────────────────
$Tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("pclmatrix_" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path (Join-Path $Tmp 'scripts') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $Tmp 'pcl-next\Modules\Base') -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $Tmp 'pcl-next\My Project') -Force | Out-Null
Copy-Item $Script (Join-Path $Tmp 'scripts\Set-VersionInfo.ps1') -Force
Copy-Item (Join-Path $Root 'pcl-next\Modules\Base\ModBase.cs') (Join-Path $Tmp 'pcl-next\Modules\Base\ModBase.cs') -Force
Copy-Item (Join-Path $Root 'pcl-next\Modules\Base\ModBuildChannel.cs') (Join-Path $Tmp 'pcl-next\Modules\Base\ModBuildChannel.cs') -Force
Copy-Item (Join-Path $Root 'pcl-next\My Project\AssemblyInfo.cs') (Join-Path $Tmp 'pcl-next\My Project\AssemblyInfo.cs') -Force
# csproj 只用于让脚本识别出仓库根，内容无需有效
Set-Content -Path (Join-Path $Tmp 'pcl-next\pcl-next.csproj') -Value '<Project />' -Encoding UTF8

$Failed = 0
$Rows = New-Object System.Collections.Generic.List[object]

try {
    foreach ($c in $Cases) {
        & (Join-Path $Tmp 'scripts\Set-VersionInfo.ps1') -Tag $c.Tag -CommitHash 'matrix-test' *> $null
        $text = [System.IO.File]::ReadAllText((Join-Path $Tmp 'pcl-next\Modules\Base\ModBase.cs'))
        $ms = [regex]::Match($text, 'VersionBaseName\s*=\s*"([^"]+)"')
        $mc = [regex]::Match($text, 'public const int VersionCode = (\d+)')
        if (-not $ms.Success -or -not $mc.Success) { throw "用例 $($c.Tag) 未能读回版本常量" }
        $actualName = $ms.Groups[1].Value
        $actualCode = [int]$mc.Groups[1].Value
        $ok = ($actualName -eq $c.Name -and $actualCode -eq $c.Code)
        if (-not $ok) { $Failed++ }
        $Rows.Add([pscustomobject]@{
            用例 = $c.What
            标签 = $c.Tag
            期望 = "$($c.Name) / $($c.Code)"
            实际 = "$actualName / $actualCode"
            结果 = $(if ($ok) { '通过' } else { '失败' })
        })
    }

    foreach ($b in $BadCases) {
        $rejected = $false
        try { & (Join-Path $Tmp 'scripts\Set-VersionInfo.ps1') -Tag $b.Tag *> $null }
        catch { $rejected = $true }
        if (-not $rejected) { $Failed++ }
        $Rows.Add([pscustomobject]@{
            用例 = "反例：$($b.Why)"
            标签 = $b.Tag
            期望 = '脚本拒绝'
            实际 = $(if ($rejected) { '已拒绝' } else { '被接受（错误）' })
            结果 = $(if ($rejected) { '通过' } else { '失败' })
        })
    }

    # ── 校验档位严格递增（同一大版本号、同一构建号）───────────────────────────
    $Base = 1010
    $Build = 205
    $ladder = @(
        @{ Name = 'dev';      Tag = "v2.$Base-1$Build" }
        @{ Name = 'slush';    Tag = "v2.$Base-2$Build" }
        @{ Name = 'alpha';    Tag = "v2.$Base-4$Build" }
        @{ Name = 'beta';     Tag = "v2.$Base-6$Build" }
        @{ Name = '正式';      Tag = "v2.$Base" }
        @{ Name = '快照 SP1';  Tag = "v2.$($Base + 1)-1$Build" }
        @{ Name = '下一周期';  Tag = "v2.$($Base + 10)-1$Build" }
    )
    $prev = -1
    foreach ($step in $ladder) {
        & (Join-Path $Tmp 'scripts\Set-VersionInfo.ps1') -Tag $step.Tag *> $null
        $text = [System.IO.File]::ReadAllText((Join-Path $Tmp 'pcl-next\Modules\Base\ModBase.cs'))
        $code = [int][regex]::Match($text, 'public const int VersionCode = (\d+)').Groups[1].Value
        if ($code -le $prev) {
            $Failed++
            Write-Host "号段未严格递增：$($step.Name) 的 $code 未大于上一档 $prev" -ForegroundColor Red
        }
        $prev = $code
    }
}
finally {
    Remove-Item $Tmp -Recurse -Force -ErrorAction SilentlyContinue
}

# ── 输出 ────────────────────────────────────────────────────────────────────
Write-Host ''
Write-Host '版本号矩阵（2.<大版本号4位>[-<渠道位><构建号>]）' -ForegroundColor Cyan
Write-Host ('-' * 78)
$Rows | Format-Table -AutoSize | Out-String | Write-Host

if ($Failed -gt 0) {
    Write-Host "验证失败：$Failed 个用例不符合《分支与发布规范》§5.2。" -ForegroundColor Red
    exit 1
}
Write-Host "验证通过：$($Cases.Count) 个正例 + $($BadCases.Count) 个反例，七档顺序严格递增。" -ForegroundColor Green
exit 0