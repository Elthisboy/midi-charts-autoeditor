using System.IO;
using System.Text;

namespace MidiLyricEditor.Services;

/// <summary>
/// A Clone Hero / YARG <c>song.ini</c>: an ordered list of <c>key = value</c> lines under
/// <c>[song]</c>. Unknown keys and their order are preserved; lookups are case-insensitive.
/// </summary>
public sealed class SongIni
{
    private readonly List<(string Key, string Value)> _entries = [];
    private string _section = "song";

    public IReadOnlyList<(string Key, string Value)> Entries => _entries;

    public string? Get(string key) =>
        _entries.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;

    public int GetInt(string key, int fallback)
        => int.TryParse(Get(key)?.Trim(), out var v) ? v : fallback;

    /// <summary>Replaces the value in place, or appends the key at the end.</summary>
    public void Set(string key, string value)
    {
        int i = _entries.FindIndex(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) _entries[i] = (_entries[i].Key, value);
        else _entries.Add((key, value));
    }

    public void Remove(string key) =>
        _entries.RemoveAll(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    public static SongIni Load(string path)
    {
        var ini = new SongIni();
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { ini._section = line[1..^1].Trim(); continue; }
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            ini._entries.Add((line[..eq].Trim(), line[(eq + 1)..].Trim()));
        }
        return ini;
    }

    public static SongIni? TryLoad(string? folder)
    {
        if (folder is null) return null;
        var p = Path.Combine(folder, "song.ini");
        try { return File.Exists(p) ? Load(p) : null; }
        catch { return null; }
    }

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.Append('[').Append(string.IsNullOrWhiteSpace(_section) ? "song" : _section).Append("]\r\n");
        foreach (var (k, v) in _entries) sb.Append(k).Append(" = ").Append(v).Append("\r\n");
        return sb.ToString();
    }

    public void Save(string path) => File.WriteAllText(path, ToText(), new UTF8Encoding(false));
}
