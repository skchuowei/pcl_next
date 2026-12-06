namespace PCL.Download;

/// <summary>
/// 文言（lzh）语言文件 → 简体文言（zh_cn）的补丁构建。
/// 繁转简由宿主注入（Windows 侧用 Microsoft.VisualBasic.Strings.StrConv），内核本身不依赖 VB。
/// </summary>
public static class ModLangWenyan
{
    /// <summary>
    /// 读取 jar 内的 lzh.json 并逐条转换为简体，生成写回 zh_cn.json 的补丁。
    /// </summary>
    /// <param name="jarPath">jar 路径。</param>
    /// <param name="lzhEntryPath">lzh.json 在 jar 内的路径。</param>
    /// <param name="toSimplified">繁转简回调；抛异常或返回空时保留原文。</param>
    public static ModLangPatch BuildPatch(string jarPath, string lzhEntryPath, Func<string, string> toSimplified)
    {
        ArgumentNullException.ThrowIfNull(toSimplified);

        var source = ModLangScanner.ReadEntryFromJar(jarPath, lzhEntryPath, ModLangKind.Json);
        var converted = new Dictionary<string, string>(source.Count, StringComparer.Ordinal);
        foreach (var pair in source)
        {
            string value = pair.Value;
            if (string.IsNullOrEmpty(value))
            {
                converted[pair.Key] = value;
                continue;
            }

            try
            {
                string changed = toSimplified(value);
                converted[pair.Key] = string.IsNullOrEmpty(changed) ? value : changed;
            }
            catch
            {
                converted[pair.Key] = value;
            }
        }

        return new ModLangPatch
        {
            SourceEntryPath = lzhEntryPath,
            TargetEntryPath = ModLangDocument.BuildTargetPath(lzhEntryPath, ModLangKind.Json),
            Kind = ModLangKind.Json,
            Entries = converted,
        };
    }
}
