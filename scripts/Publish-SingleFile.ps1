<#
.SYNOPSIS
    一键产出「自包含压缩单文件 exe」（AGENTS §0.4 / §0.6.4）。

.DESCRIPTION
    与 scripts\Build.ps1（多文件本地验证构建）互补：本脚本走 dotnet publish +
    PublishProfile=<rid>-single，产出 PublishSingleFile + EnableCompressionInSingleFile
    + SelfContained=true 的**自包含**单文件 exe：.NET 10 运行时随 exe 一起打包，
    目标机**无需安装任何 .NET 运行时 / SDK** 即可双击运行。
    脚本显式传 --self-contained（与 profile 双保险），并在出件后用体积下限
    机械校验运行时确实被打进去（自包含 WPF 单文件约 70-90 MB，
    框架依赖的单文件仅几 MB）——低于阈值直接判失败，防止 profile 被改后静默退化。

    产物落点严格遵守 §0.0「两棵树用途二分」：
      · 默认（测试件）→ pcl-next\bin-net10\<代号>\<版本名>\<RID>\single\ 三段树的
        single 子层，与 Build.ps1 的多文件产物分开（版本名自带构建号，如 2.1010-1519）
      · -Archive（发布归档件）→ ReleaseArtifacts\<代号>\<版本名>\<RID>\（归档树不放子层）

    **禁止第三落点**：pubxml 里写死的 publish\win-x64\<渠道>\ 会被本脚本用
    命令行 -p:PublishDir 覆盖（MSBuild 全局属性优先级高于 pubxml 的普通属性）。
    因此本脚本产出后 publish\ 下不会留下任何可交付产物。

    复用现成 profile（win-x64-single / win-arm64-single）而不是在命令行重列
    PublishSingleFile 等开关，避免两处配置漂移；入口工程**显式**带 -r，
    满足 Directory.Build.props 的 PclRidGuard（求值期读不到 pubxml 的 RID）。

    关键护栏：
      · 构建号缓存先刷新（MSBuild 求值期不能跑 git）
      · obj\pcl-build.rid 先置空，防止上一轮 RID 污染
      · -p:PclNoBump=true：发布构建不递增构建号，双 RID 同源
      · x64 / arm64 分别用各自的 profile，PublishDir 分开
      · 显式 --self-contained：强制把 .NET 运行时打进 exe
      · PE Machine 机械校验：x64 = 0x8664，arm64 = 0xAA64（不看体积）
      · 自包含体积校验：exe >= 30 MB，低于判为运行时未打入（独立于架构校验）

.PARAMETER Channel
    开发代号：Dev / Slush / Alpha / Beta / Rc / Snapshot。默认 Dev。

.PARAMETER Rid
    目标架构：win-x64 / win-arm64。默认 win-x64。

.PARAMETER Both
    同时产出 win-x64 与 win-arm64 两份（CI 发布为强制要求，§0.4）。
    指定时忽略 -Rid。

.PARAMETER Version
    版本名（如 2.1010-1519）。默认从 ModBase.cs 的 VersionBaseName 读取。

.PARAMETER Configuration
    构建配置，默认 Release。

.PARAMETER Archive
    产物落到 ReleaseArtifacts 归档树（发布件）。未指定时落到 bin-net10 测试树。
    归档目录若已有同名 exe，默认拒绝覆盖（§0.6.5 禁止覆盖同名旧版），
    需显式 -Force 才就地重出。

.PARAMETER Clean
    发布前清空测试树的 single\ 单文件子层（不影响树根的多文件产物与 PCL\ 运行数据）。
    归档树不使用本开关，请改用 -Force。

.PARAMETER Force
    允许覆盖归档树里已存在的同名 exe（仅限 -Archive）。

.PARAMETER DevSeq
    GitHub 发布序号（dev.1 / slush.2 里的 x），**发布时手动填**，脚本不推导。
    指定后在产物旁额外生成一份完整发布名副本：
      PCL-Next-<版本名>-<dev.x>-<build号>-<日期>.exe（arm64 加 -arm64）
    例：-DevSeq 1 → PCL-Next-2.1010-1519-dev.1-5.57-20261213.exe
    不指定则只产出常规版本化副本（本地测试用）。

.EXAMPLE
    .\scripts\Publish-SingleFile.ps1
    # → bin-net10/Dev/<版本>/win-x64/single/pcl-next.exe（测试单文件，单独存放）

.EXAMPLE
    .\scripts\Publish-SingleFile.ps1 -Channel Slush -Both -Archive -Force
    # → ReleaseArtifacts/Slush/<版本>/{win-x64,win-arm64}/pcl-next.exe（发布归档，无子层）

.EXAMPLE
    .\scripts\Publish-SingleFile.ps1 -Clean -Rid win-arm64
    # → 清空测试树 single\ 子层后重出 arm64 单文件

.EXAMPLE
    .\scripts\Publish-SingleFile.ps1 -Both -Archive -Force -DevSeq 1
    # → 归档双 RID，并各生成一份 PCL-Next-<版本>-dev.1-<build号>-<日期>[-arm64].exe
#>
[CmdletBinding()]
param(
    [ValidateSet('Dev', 'Slush', 'Alpha', 'Beta', 'Rc', 'Snapshot')]
    [string]$Channel = 'Dev',
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Rid = 'win-x64',
    [switch]$Both,
    [string]$Version,
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [switch]$Archive,
    [switch]$Clean,
    [switch]$Force,
    # GitHub 发布序号（dev.1 / slush.2 里的 x）。发布时填，脚本不推导：
    # 指定后额外产出带完整 GitHub 发布名的副本：
    #   PCL-Next-<版本名>-<dev.x>-<build号>-<日期>.exe（arm64 加 -arm64）
    # 不指定则只产出常规版本化副本，供本地测试用。
    [string]$DevSeq
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot   # pcl-next.sln 所在目录
$ModBase  = Join-Path $RepoRoot 'pcl-next\Modules\Base\ModBase.cs'
$MainProj = Join-Path $RepoRoot 'pcl-next\pcl-next.csproj'

if (-not (Test-Path -LiteralPath $MainProj)) {
    throw "找不到主工程：$MainProj"
}

# --- 1. 解析版本名 -----------------------------------------------------------
if (-not $Version) {
    if (-not (Test-Path -LiteralPath $ModBase)) {
        throw "找不到 $ModBase，无法自动读取版本名；请用 -Version 显式指定。"
    }
    $line = Select-String -Path $ModBase -Pattern 'VersionBaseName = "([^"]+)"' |
        Select-Object -First 1
    if (-not $line) {
        throw "无法从 ModBase.cs 解析 VersionBaseName；请用 -Version 显式指定。"
    }
    $Version = $line.Matches[0].Groups[1].Value
}

# --- 1.2 清理 RID 继承缓存 ---------------------------------------------------
# Directory.Build.props 的 PclRidWriteCache 在入口工程 BeforePublish 写入本轮 RID，
# 供被 ProjectReference 移除 RuntimeIdentifier 的依赖工程继承。每轮开头置空，
# 防止不带 -r 的独立求值误继承上一轮 RID（与 Build.ps1 同口径）。
$RidCacheFile = Join-Path $RepoRoot 'obj\pcl-build.rid'
if (Test-Path -LiteralPath $RidCacheFile) {
    [System.IO.File]::WriteAllText($RidCacheFile, '')
}

# --- 1.5 刷新构建号缓存 ------------------------------------------------------
# 目录名/ ProductVersion 里的构建号由缓存文件提供，MSBuild 求值期不能跑 git，
# 必须先落盘再让 publish 读取；顺序颠倒会用到上一次的编号。
$CacheFile = Join-Path $RepoRoot 'pcl-next\.build-cache\pcl-build.small'
$BuildInfo = (& (Join-Path $PSScriptRoot 'Get-BuildSmallVersion.ps1') `
        -RepoRoot $RepoRoot -CacheFile $CacheFile -Json) | ConvertFrom-Json
if (-not $BuildInfo.BuildSmall) {
    throw "无法取得构建号；请检查 scripts\Get-BuildSmallVersion.ps1 是否可执行。"
}
Write-Host "==> 构建标识：$($BuildInfo.Token)  UUID $($BuildInfo.Uuid)" -ForegroundColor DarkGray

# --- 2. 确定本轮 RID 列表与目标目录 ------------------------------------------
$Rids = if ($Both) { @('win-x64', 'win-arm64') } else { @($Rid) }

# 查询工程求值期的 PclBuildSmall（本机实时构建号，如 5.57），与 Directory.Build.props
# 的 PclVersionDir / 与 Build.ps1 同源。目录名断言与 GitHub 发布名副本都要用。
$PclBuildSmall = (& dotnet build $MainProj -getProperty:PclBuildSmall `
        -p:Configuration=$Configuration -p:RuntimeIdentifier=$Rid -p:PclChannel=$Channel 2>$null |
        Out-String).Trim()
$VersionDir = if ($PclBuildSmall) { "$Version-$PclBuildSmall" } else { $Version }
Write-Host "==> 版本段：$VersionDir（版本名 $Version + build 号 $PclBuildSmall）" -ForegroundColor DarkGray

# 归档树路径直接拼（MSBuild 不参与）：ReleaseArtifacts\<代号>\<版本名>\<RID>\
# 测试树路径向工程查询 OutputPath（唯一真相源 Directory.Build.props 的 PclGuiTreeRoot），
# 禁止在脚本里手拼后 -p:OutputPath 硬灌（§0.3.1 事故）。
$Targets = @()
foreach ($r in $Rids) {
    $profile = "$r-single"
    $pubxml = Join-Path $RepoRoot "pcl-next\Properties\PublishProfiles\$profile.pubxml"
    if (-not (Test-Path -LiteralPath $pubxml)) {
        throw "找不到发布配置 $pubxml（$r 必须自带 profile，禁止共用 PublishDir，§5.3.1）。"
    }

    if ($Archive) {
        $dest = Join-Path (Join-Path (Join-Path $RepoRoot 'ReleaseArtifacts') $Channel) $Version
        $dest = Join-Path $dest $r
    }
    else {
        $treeRoot = (& dotnet build $MainProj -getProperty:OutputPath `
                -p:Configuration=$Configuration -p:RuntimeIdentifier=$r -p:PclChannel=$Channel 2>$null |
                Out-String).Trim()
        if ([string]::IsNullOrWhiteSpace($treeRoot)) {
            throw "无法从工程查询 $r 的 OutputPath；请检查 Directory.Build.props 的 PclGuiTreeRoot。"
        }
        $treeRoot = $treeRoot.TrimEnd('\', '/')
        # 防漂移断言：三段树根必须落在 <代号>\<版本名>-<build号>\<RID>（§0.1）
        $expectedTail = "$Channel\$VersionDir\$r"
        if (-not $treeRoot.Replace('/', '\').EndsWith($expectedTail, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "测试树产物路径不符合三段树规范（AGENTS §0.1）：`n  实际：$treeRoot`n  期望以：\$expectedTail 结尾"
        }
        # 单文件单独存放：三段树根下的 single\ 子层，与 Build.ps1 的多文件产物分开。
        # 仍是 bin-net10 三段树内的合法子层（§0.1 允许 cli\ 这类子层），不新增第七个落点。
        $dest = Join-Path $treeRoot 'single'
    }
    $Targets += [pscustomobject]@{ Rid = $r; Profile = $profile; Dest = $dest }
}

Write-Host "==> 渠道 $Channel | 版本 $Version | 配置 $Configuration | 模式 $(if ($Archive) { '发布归档' } else { '本地测试' })" -ForegroundColor Cyan

# --- 2.5 归档覆盖保护 / 目标目录清理 -----------------------------------------
foreach ($t in $Targets) {
    $exe = Join-Path $t.Dest 'pcl-next.exe'
    if ($Archive -and (Test-Path -LiteralPath $exe) -and (-not $Force)) {
        throw "归档目录已有同名 exe：$exe`n归档是版本快照，禁止覆盖同名旧版（§0.6.5）；确认要重出请加 -Force。"
    }
    if ($Clean -and (Test-Path -LiteralPath $t.Dest)) {
        if ($Archive) {
            Write-Warning "-Clean 不作用于归档树（§0.6.5 禁止清理归档）；已忽略。"
        }
        else {
            # single\ 是单文件专用子层，里面只有 exe/ini，没有 PCL\ 运行数据
            # （那在多文件树根，Build.ps1 才需要保留）。这里直接整个清空。
            Get-ChildItem -LiteralPath $t.Dest -Force |
                ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
            Write-Host "==> 已清空 $($t.Rid) 的 single\ 单文件子层"
        }
    }
}

# --- 3. PE Machine 校验工具 --------------------------------------------------
function Get-PEMachine([string]$Path) {
    # 必须转绝对路径：[IO.File] 读的是进程工作目录，不是 PowerShell 的 location
    $full = (Resolve-Path -LiteralPath $Path).ProviderPath
    $fs = [IO.File]::OpenRead($full)
    try {
        $br = [IO.BinaryReader]::new($fs)
        $fs.Position = 0x3C
        $peOffset = $br.ReadInt32()
        $fs.Position = $peOffset + 4
        return $br.ReadUInt16()
    }
    finally { $fs.Dispose() }
}

# --- 4. 逐个 RID 发布 --------------------------------------------------------
foreach ($t in $Targets) {
    Write-Host "==> publish $($t.Rid)  [$($t.Profile)]" -ForegroundColor Cyan
    Write-Host "    目标：$($t.Dest)"

    # 命令行 -p:PublishDir 是全局属性，覆盖 pubxml 里的 publish\... 相对路径。
    # -p:PclNoBump=true：发布不递增构建号，双 RID 同源（与 release.yml 一致）。
    # 入口工程显式 -r：PclRidGuard 在求值期读不到 pubxml 的 RuntimeIdentifier。
    # --self-contained：显式把 .NET 运行时打进 exe（profile 里也有 SelfContained=true，
    #   这里再声明一次做双保险，防止将来 profile 被误改后静默退化成框架依赖版）。
    dotnet publish $MainProj `
        -c $Configuration `
        -r $t.Rid `
        --self-contained `
        -p:SelfContained=true `
        -p:PclChannel=$Channel `
        -p:PublishProfile=$($t.Profile) `
        -p:PublishDir="$($t.Dest)\" `
        -p:PclNoBump=true
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish ($($t.Rid)) 失败，退出码 $LASTEXITCODE。"
    }

    # --- 5. 产物校验 ----------------------------------------------------------
    $exe = Join-Path $t.Dest 'pcl-next.exe'
    if (-not (Test-Path -LiteralPath $exe)) {
        throw "发布命令执行成功但未找到单文件产物：$exe"
    }
    $expectMachine = if ($t.Rid -eq 'win-x64') { 0x8664 } else { 0xAA64 }
    $machine = Get-PEMachine $exe
    if ($machine -ne $expectMachine) {
        throw "$($t.Rid) 产物 PE Machine = 0x$('{0:X4}' -f $machine)，期望 0x$('{0:X4}' -f $expectMachine)；架构错配，禁止当作该 RID 发布。"
    }
    $item = Get-Item -LiteralPath $exe
    Write-Host ("    OK：{0}  PE=0x{1:X4}  {2:N1} MB" -f $item.Name, $machine, ($item.Length / 1MB)) -ForegroundColor Green

    # 自包含校验：.NET 运行时 + WPF 一起打进单文件后约 70-90 MB（现有归档 78-83 MB）。
    # 若退化成框架依赖单文件仅几 MB，目标机没装 .NET 就跑不起来——这里用体积下限
    # 机械拦截。30 MB 阈值远低于真实体积、又远高于框架依赖单文件，不会误伤。
    $minSelfContainedBytes = 30MB
    if ($item.Length -lt $minSelfContainedBytes) {
        throw ("产物仅 {0:N1} MB，低于自包含下限 30 MB —— 疑似 .NET 运行时未被打进 exe（目标机将因缺运行时无法启动）。请检查 --self-contained 与 profile 的 SelfContained=true。" -f ($item.Length / 1MB))
    }
    Write-Host ("    自包含校验：运行时已打入（{0:N1} MB >= 30 MB）" -f ($item.Length / 1MB)) -ForegroundColor DarkGray

    # Publish 后 target 会在 PublishDir 旁生成带版本名的副本；一并报告便于核对命名。
    $versioned = Get-ChildItem -LiteralPath $t.Dest -Filter 'PCL-Next-*.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($versioned) {
        Write-Host ("    版本件：{0}（{1:N1} MB）" -f $versioned.Name, ($versioned.Length / 1MB))
    }

    # --- 6. GitHub 发布名副本（仅指定 -DevSeq 时）--------------------------------
    # 命名：PCL-Next-<版本名>-<dev.x>-<build号>-<日期>[-arm64].exe
    #   · 版本名  = 2.1010-1519（tag 固化，含渠道位与构建号）
    #   · dev.x   = -DevSeq 发布时填（如 1 → dev.1）；渠道代号随 -Channel，Rc 用 stable 无序号
    #   · build号 = PclBuildSmall 本机实时值（5.57），去掉小数点口径不变（这里保留点，便于辨认）
    #   · 日期    = 出件当天 yyyyMMdd
    # 副本与 pcl-next.exe 同目录、内容一致，任选其一上传均可；与原版本化副本共存不覆盖。
    if ($DevSeq) {
        $chanCode = $Channel.ToLowerInvariant()
        $seqPart  = if ($chanCode -eq 'rc') { 'stable' } else { "$chanCode.$DevSeq" }
        $datePart = (Get-Date).ToString('yyyyMMdd')
        $relName  = "PCL-Next-$Version-$seqPart-$PclBuildSmall-$datePart$(if ($t.Rid -eq 'win-arm64') { '-arm64' } else { '' }).exe"
        $relPath  = Join-Path $t.Dest $relName
        Copy-Item -LiteralPath $exe -Destination $relPath -Force
        Write-Host ("    发布名副本：{0}" -f $relName) -ForegroundColor Cyan
    }

    $ini = Join-Path $t.Dest 'DownloadPolicy.ini'
    if (Test-Path -LiteralPath $ini) { Write-Host "    策略文件：DownloadPolicy.ini" }
}

Write-Host "==> 全部完成：$(@($Targets).Count) 个 RID 单文件已产出（$Channel / $Version）。" -ForegroundColor Green
