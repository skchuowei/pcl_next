using System.Text;

namespace PCL.Download.Servers;

/// <summary>
/// server.properties 的最小读写器：保留注释与未知键，写入时把非 ASCII 字符转成 \uXXXX，
/// 避免 Java 以 ISO-8859-1 读取时中文 MOTD 乱码。
/// </summary>
public sealed class ServerPropertiesFile
{
    private readonly string _path;
    private readonly List<string> _lines;
    private readonly Dictionary<string, int> _keyLines = new(StringComparer.OrdinalIgnoreCase);

    private ServerPropertiesFile(string path, List<string> lines)
    {
        _path = path;
        _lines = lines;
        for (var i = 0; i < lines.Count; i++)
        {
            var key = TryGetKey(lines[i]);
            if (key is not null && !_keyLines.ContainsKey(key))
                _keyLines[key] = i;
        }
    }

    public static ServerPropertiesFile Load(string path)
    {
        var lines = File.Exists(path)
            ? File.ReadAllLines(path, Encoding.UTF8).ToList()
            : [];
        return new ServerPropertiesFile(path, lines);
    }

    public string? Get(string key)
        => _keyLines.TryGetValue(key, out var index) ? Unescape(GetValue(_lines[index])) : null;

    public bool GetBool(string key, bool fallback)
        => bool.TryParse(Get(key), out var value) ? value : fallback;

    public int GetInt(string key, int fallback)
        => int.TryParse(Get(key), out var value) ? value : fallback;

    public void Set(string key, string? value)
    {
        var line = key + "=" + Escape(value ?? "");
        if (_keyLines.TryGetValue(key, out var index))
            _lines[index] = line;
        else
        {
            _keyLines[key] = _lines.Count;
            _lines.Add(line);
        }
    }

    public void Set(string key, bool value) => Set(key, value ? "true" : "false");

    public void Set(string key, int value) => Set(key, value.ToString());

    public void Save()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.WriteAllLines(_path, _lines, new UTF8Encoding(false));
    }

    /// <summary>首次创建时写入一组常用键；已存在的键不覆盖。</summary>
    public void EnsureDefaults(int port, string motd, bool onlineMode, string difficulty,
        int maxPlayers, int viewDistance, bool pvp, string levelName)
    {
        SetIfMissing("server-port", port.ToString());
        SetIfMissing("motd", motd);
        SetIfMissing("online-mode", onlineMode ? "true" : "false");
        SetIfMissing("difficulty", difficulty);
        SetIfMissing("max-players", maxPlayers.ToString());
        SetIfMissing("view-distance", viewDistance.ToString());
        SetIfMissing("pvp", pvp ? "true" : "false");
        SetIfMissing("level-name", levelName);
        SetIfMissing("enable-command-block", "false");
        SetIfMissing("allow-flight", "false");
        SetIfMissing("white-list", "false");
        SetIfMissing("enforce-whitelist", "false");
        SetIfMissing("spawn-protection", "16");
    }

    private void SetIfMissing(string key, string value)
    {
        if (!_keyLines.ContainsKey(key)) Set(key, value);
    }

    private static string? TryGetKey(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] is '#' or '!') return null;
        var index = trimmed.IndexOf('=');
        return index <= 0 ? null : trimmed[..index].Trim();
    }

    private static string GetValue(string line)
    {
        var index = line.IndexOf('=');
        return index < 0 ? "" : line[(index + 1)..];
    }

    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is >= ' ' and <= '~') builder.Append(ch);
            else builder.Append("\\u").Append(((int)ch).ToString("X4"));
        }
        return builder.ToString();
    }

    private static string Unescape(string value)
    {
        if (!value.Contains("\\u", StringComparison.Ordinal)) return value;
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 5 < value.Length && value[i + 1] == 'u'
                && int.TryParse(value.AsSpan(i + 2, 4), System.Globalization.NumberStyles.HexNumber, null, out var code))
            {
                builder.Append((char)code);
                i += 5;
            }
            else builder.Append(value[i]);
        }
        return builder.ToString();
    }
}
