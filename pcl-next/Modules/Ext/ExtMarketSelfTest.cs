using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 扩展市场「安装链路」的无界面自检（--ext-install-test）。
    /// 从真实索引挑第一条可安装条目，完整走一遍
    /// 下载 → sha256 校验 → 写临时包 → ExtStore.Install → 卸载清理，
    /// and 把每一步结果写进 &lt;工作目录&gt;\PCL\ext-install-test.txt。
    /// 它覆盖的是界面按钮背后真正干活的那段代码，与鼠标点击无关。
    /// </summary>
    public static class ExtMarketSelfTest
    {
        public static void Run()
        {
            var lines = new List<string>();
            lines.Add("扩展市场安装链路自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            lines.Add("");

            ExtMarketResult result;
            try
            {
                result = ExtMarket.Load();
                lines.Add($"[1] 索引：来源「{result.SourceLabel}」，条目 {result.Entries.Count}，"
                          + $"错误 {result.Errors.Count}，缓存 {result.FromCache}，过期 {result.Stale}");
                foreach (var item in result.Entries)
                {
                    string state = !item.IsValid
                        ? "无效：" + item.Error
                        : item.Installable ? "可安装" : "不可安装：" + item.Note;
                    string version = item.IsOfficialBundle ? "（自动选择版本）" : " v" + item.Version;
                    lines.Add($"    - {item.Id}{version}（来源 {item.Source}）→ {state}");
                    if (item.IsOfficialBundle)
                    {
                        lines.Add($"        包含修复：{string.Join("、", item.FixTitles)}");
                        if (item.SelectedPackages.Count > 0)
                            lines.Add($"        Next 将自动选择：{string.Join("、", item.SelectedPackages)}");
                    }
                }
                foreach (string error in result.Errors)
                    lines.Add("    ! " + error);
            }
            catch (Exception ex)
            {
                lines.Add("[1] 索引加载失败：" + ex.Message);
                Write(lines);
                return;
            }

            var official = result.Entries.FirstOrDefault(item => item.IsValid && item.IsOfficial);
            var entry = official is null
                ? result.Entries.FirstOrDefault(item => item.IsValid && item.Installable)
                : (official.Installable ? official : null);
            if (entry is null)
            {
                if (official is not null)
                    lines.Add("[2] 官方条目当前不可安装：" + official.Note + "；跳过安装");
                else
                    lines.Add("[2] 索引里没有可安装条目，安装链路无法验证（这不算失败）");
                Write(lines);
                return;
            }

            if (entry.IsOfficialBundle)
                lines.Add($"[2] 选中条目：{entry.Id}（官方补丁扩展，由 Next 自动选择版本）");
            else
                lines.Add($"[2] 选中条目：{entry.Id} v{entry.Version}（{entry.Level}，"
                          + $"包 {entry.PackageUrl}，sha256 {entry.Sha256?.Substring(0, 12)}…）");

            var installedIds = new List<string>();
            try
            {
                if (entry.IsOfficialBundle)
                {
                    installedIds.AddRange(ExtMarketInstall.InstallOfficialBundle(
                        entry, stage => lines.Add("    · " + stage)));
                }
                else
                {
                    installedIds.Add(ExtMarketInstall.Install(
                        entry, stage => lines.Add("    · " + stage)));
                }
                lines.Add($"[3] 安装返回 id：{string.Join("、", installedIds)}");

                for (int i = 0; i < installedIds.Count; i++)
                {
                    string installedId = installedIds[i];
                    string dir = Path.Combine(ExtStore.RootDir, installedId);
                    bool dirExists = Directory.Exists(dir);
                    int fileCount = dirExists
                        ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length
                        : 0;
                    lines.Add($"[4.{i + 1}] {installedId} 目录存在：{dirExists}；文件数：{fileCount}");

                    var record = ExtStore.Records.FirstOrDefault(
                        item => string.Equals(item.Id, installedId, StringComparison.OrdinalIgnoreCase));
                    lines.Add($"[5.{i + 1}] 安装后能被扩展扫描识别：{record is not null}"
                              + (record is null
                                  ? ""
                                  : $"（{record.DisplayName} {record.DisplayVersion}，启用 {record.Enabled}，"
                                    + $"清单错误 {(string.IsNullOrEmpty(record.Error) ? "无" : record.Error)}）"));
                    lines.Add($"[6.{i + 1}] plugin.json 就位：{File.Exists(Path.Combine(dir, ExtMarket.ManifestFileName))}");
                }
            }
            catch (Exception ex)
            {
                lines.Add("[!] 安装失败：" + ex.Message);
            }
            finally
            {
                foreach (string installedId in installedIds)
                {
                    if (string.IsNullOrEmpty(installedId)) continue;
                    bool removed = ExtStore.Uninstall(installedId);
                    bool stillThere = Directory.Exists(Path.Combine(ExtStore.RootDir, installedId));
                    lines.Add($"[7] {installedId} 卸载返回：{removed}；目录残留：{stillThere}");
                }
            }

            Write(lines);
        }

        private static void Write(List<string> lines)
        {
            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                string path = Paths.Base + @"PCL\ext-install-test.txt";
                File.WriteAllText(path, string.Join("\r\n", lines), new UTF8Encoding(false));
                Logger.Info("[ExtMarket] 安装链路自检写入 " + path);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[ExtMarket] 自检报告写入失败");
            }

            foreach (string line in lines) Logger.Info("[ExtMarketSelfTest] " + line);
        }
    }
}
