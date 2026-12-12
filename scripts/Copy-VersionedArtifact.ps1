<#
.SYNOPSIS
    给编译产物复制一份带版本与代号的副本文件名，便于一眼看出「这个 exe 是哪个版本 / 哪个渠道」。

.DESCRIPTION
    原始产物名固定为 pcl-next.exe（AssemblyName 不能改：XAML 里大量
    `/pcl-next;component/...` 的资源 URI 依赖它）。本脚本在其旁边**另存**一份
    `PCL-Next-<版本名>-<代号>[-dirty].exe`，原文件保留，
    因此不会影响增量构建、dotnet run 或 XAML 资源解析。

    2026-12-12 起版本名本身已含渠道位与构建号（如 2.1010-1205），
    制品名不再重复拼构建号；版本名由 MSBuild 传 -Version（= $(PclVersion)）给出，
    不再从 FileVersion 读——新体系下 AssemblyVersion 是 4 段数字（2.101.0.205），
    与显示用版本名不是一回事。

.PARAMETER ExePath
    原始产物路径（pcl-next.exe）。

.PARAMETER Channel
    渠道（Dev / Slush / Alpha / Beta / Rc / Snapshot），映射为小写代号。

.PARAMETER Version
    显示用版本名（如 2.1010-1205），由 MSBuild 传入；缺省时退回读 FileVersion。

.EXAMPLE
    .\scripts\Copy-VersionedArtifact.ps1 -ExePath .\bin\pcl-next.exe -Channel Dev -Version 2.1010-1205
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ExePath,
    [string]$Channel = 'Dev',
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ExePath)) { return }

# 只接受真正的本机 apphost：扩展名必须是 .exe，且 PE 里不能有 CLR 头（托管程序集的特征）。
# 起因：C# 工程的 $(TargetPath) 指向 pcl-next.dll，误传进来会把 dll 改名成 exe，
# 得到一个双击就跑不起来的假 exe（曾累积两个 2.9 MB 的假产物）。
if ([IO.Path]::GetExtension($ExePath) -ne '.exe') {
    throw "Copy-VersionedArtifact: 拒绝复制 $ExePath —— 只能是 .exe（apphost），不能是 .dll。"
}
$bytes = [IO.File]::ReadAllBytes($ExePath)
if ($bytes.Length -lt 0x40 -or $bytes[0] -ne 0x4D -or $bytes[1] -ne 0x5A) {
    throw "Copy-VersionedArtifact: 拒绝复制 $ExePath —— 不是有效的 PE 文件（缺 MZ 头）。"
}
$peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
$optStart = $peOffset + 24
$magic = [BitConverter]::ToUInt16($bytes, $optStart)
$dirStart = if ($magic -eq 0x20B) { $optStart + 112 } else { $optStart + 96 }
$clrRva = [BitConverter]::ToUInt32($bytes, $dirStart + 14 * 8)  # DataDirectory[14] = CLR Runtime Header
if ($clrRva -ne 0) {
    throw "Copy-VersionedArtifact: 拒绝复制 $ExePath —— 它是 .NET 托管程序集（含 CLR 头），不是可执行入口；请传 <AssemblyName>.exe apphost。"
}

# 版本名：优先用 MSBuild 传入的 $(PclVersion)（显示用版本名，含渠道位与构建号）；
# 缺省时退回读产物 FileVersion（老产物只有 4 段数字，仍可兜底）。
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExePath).FileVersion
}
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = '0.0.0.0' }

# dirty 标记：产物自身的 ProductVersion（= AssemblyInformationalVersion）以 .dirty 结尾
$prodVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ExePath).ProductVersion
$dirtyTag = ''
if ($prodVersion -and $prodVersion.EndsWith('.dirty')) { $dirtyTag = '-dirty' }

$code = $Channel.ToLowerInvariant()

$name = "PCL-Next-$Version-$code$dirtyTag.exe"
$dest = Join-Path (Split-Path -Parent $ExePath) $name

# 内容一致就不重复复制（80MB 的单文件产物，避免每次构建都白写一遍）
if (Test-Path -LiteralPath $dest) {
    $src = Get-Item -LiteralPath $ExePath
    $old = Get-Item -LiteralPath $dest
    if ($old.Length -eq $src.Length -and $old.LastWriteTimeUtc -ge $src.LastWriteTimeUtc) {
        Write-Output $dest
        return
    }
}

Copy-Item -LiteralPath $ExePath -Destination $dest -Force
Write-Output $dest
