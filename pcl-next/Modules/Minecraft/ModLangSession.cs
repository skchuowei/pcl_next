using System;
using System.Collections.Generic;
using System.ComponentModel;
using PCL.Download;

#nullable enable

namespace PCL;

/// <summary>
/// 一条“原文 → 译文”对照。一个 Mod 的一个语言文件中的一个键对应一条。
/// Chinese 可在预览页直接编辑，重新打包时使用编辑后的值。
/// </summary>
public sealed class ModLangEntry : INotifyPropertyChanged
{
    public ModLangMod Mod { get; init; } = null!;
    public ModLangSource Source { get; init; } = null!;
    public string Key { get; init; } = "";
    public string English { get; init; } = "";
    public bool Translatable { get; init; }

    private string _chinese = "";

    /// <summary>当前译文；未翻译或用户清空时回退为英文。</summary>
    public string Chinese
    {
        get => _chinese;
        set
        {
            string normalized = value ?? "";
            if (_chinese == normalized) return;
            _chinese = normalized;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Chinese)));
        }
    }

    public string ModName => Mod.FileName;
    public string SourcePath => Source.EntryPath;
    public string TargetPath => Source.TargetEntryPath;

    public string StatusText => Translatable
        ? (string.Equals(Chinese, English, StringComparison.Ordinal) ? "未翻译" : "已翻译")
        : "无需翻译";

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 一次“收集 → 统一翻译 → 预览编辑 → 重新打包”的完整会话。
/// 翻译阶段不写 jar，只有 Apply 阶段才备份并写回。
/// </summary>
public sealed class ModLangSession
{
    public ModMinecraft.McInstance Instance { get; init; } = null!;
    public ModLangOptions Options { get; init; } = new();
    public List<ModLangMod> Mods { get; init; } = new();
    public List<ModLangEntry> Entries { get; init; } = new();
    public List<string> Failures { get; } = new();

    public int TranslatableCount => Entries.FindAll(e => e.Translatable).Count;
    public int ModCount => Mods.Count;
}
