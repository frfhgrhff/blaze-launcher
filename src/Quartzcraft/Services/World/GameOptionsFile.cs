using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// options.txt 的读写。文件是纯文本 key:value，一行一项；
/// 这里保留原文件的键顺序和未知键（模组/新版本新增的项），只改真正需要改的行。
/// </summary>
public sealed class GameOptionsDocument
{
    private readonly List<string> _order = new();
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public string Path { get; }
    public bool ExistedAtLoad { get; private set; }

    public IReadOnlyList<string> Keys => _order;

    internal GameOptionsDocument(string path) => Path = path;

    public static GameOptionsDocument Load(string path)
    {
        var doc = new GameOptionsDocument(path) { ExistedAtLoad = File.Exists(path) };
        if (!doc.ExistedAtLoad) return doc;

        foreach (var rawLine in File.ReadAllLines(path, Encoding.UTF8))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;

            var key = line[..colon];
            var value = line[(colon + 1)..];

            // 重复键以最后一次为准，但位置保持第一次出现的地方。
            if (!doc._values.ContainsKey(key)) doc._order.Add(key);
            doc._values[key] = value;
        }
        return doc;
    }

    public bool Contains(string key) => _values.ContainsKey(key);

    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    public string Get(string key, string fallback) => _values.TryGetValue(key, out var value) ? value : fallback;

    public void Set(string key, string value)
    {
        if (!_values.ContainsKey(key)) _order.Add(key);
        _values[key] = value ?? "";
    }

    public bool Remove(string key)
    {
        if (!_values.Remove(key)) return false;
        _order.Remove(key);
        return true;
    }

    /// <summary>所有 key_ 开头的行（按键绑定），按文件中的顺序返回。</summary>
    public IEnumerable<KeyValuePair<string, string>> KeyBindingLines()
    {
        foreach (var key in _order)
        {
            if (key.StartsWith(KeyBindings.OptionPrefix, StringComparison.Ordinal))
                yield return new KeyValuePair<string, string>(key, _values[key]);
        }
    }

    public string ToText()
    {
        var sb = new StringBuilder();
        foreach (var key in _order)
        {
            sb.Append(key).Append(':').Append(_values[key]).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// 原子写入 + 读回核对。写入前保留 options.txt.bak（只留最近一份）。
    /// 核对失败自动还原备份并抛错，避免留下半截文件。
    /// </summary>
    public GameOptionsSaveResult Save()
    {
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string? backup = null;
        if (File.Exists(Path))
        {
            backup = Path + ".bak";
            File.Copy(Path, backup, overwrite: true);
        }

        var text = ToText();
        var tmp = Path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));

        if (File.Exists(Path))
        {
            try { File.Replace(tmp, Path, null, ignoreMetadataErrors: true); }
            catch (Exception ex)
            {
                Log.Warn("Options", $"File.Replace 失败，回退 Move：{ex.Message}");
                File.Move(tmp, Path, overwrite: true);
            }
        }
        else
        {
            File.Move(tmp, Path);
        }

        // 读回并核对每一个键值，确认落盘内容与内存一致。
        var checks = new List<WorldFieldCheck>();
        GameOptionsDocument reloaded;
        try
        {
            reloaded = Load(Path);
        }
        catch (Exception ex)
        {
            if (backup is not null && File.Exists(backup)) File.Copy(backup, Path, true);
            throw new IOException("options.txt 写入后无法重新读取：" + ex.Message, ex);
        }

        foreach (var key in _order)
        {
            var expected = _values[key];
            var actual = reloaded.Get(key) ?? "(缺失)";
            checks.Add(new WorldFieldCheck
            {
                Field = "options." + key,
                Expected = expected,
                Actual = actual,
                Ok = string.Equals(expected, actual, StringComparison.Ordinal),
            });
        }

        var result = new GameOptionsSaveResult { BackupPath = backup ?? "", Checks = checks };
        if (!result.Ok)
        {
            if (backup is not null && File.Exists(backup)) File.Copy(backup, Path, true);
            var failed = string.Join("；", checks.Where(c => !c.Ok).Take(3)
                .Select(c => $"{c.Field}（期望 {c.Expected}，实际 {c.Actual}）"));
            throw new IOException("options.txt 写回校验失败：" + failed);
        }

        Log.Info("Options", $"已写入 {Path}（{checks.Count} 项校验通过）");
        return result;
    }
}

public sealed class GameOptionsSaveResult
{
    public string BackupPath { get; init; } = "";
    public List<WorldFieldCheck> Checks { get; init; } = new();
    public bool Ok => Checks.All(c => c.Ok);
}

/// <summary>
/// 视频设置页用到的 options.txt 字段。读取时缺失项按原版默认值显示，
/// 保存时全部显式写入，避免“界面上改了、文件里其实没有”的情况。
/// </summary>
public sealed class VideoOptions
{
    public int GraphicsMode { get; set; } = 1;          // 0 流畅 / 1 高品质 / 2 极佳
    public int RenderDistance { get; set; } = 12;
    public int SimulationDistance { get; set; } = 12;
    public int GuiScale { get; set; }                    // 0 自动 / 1-4
    public int Particles { get; set; }                   // 0 全部 / 1 减少 / 2 最少
    public double Fov { get; set; } = 70;
    public double Gamma { get; set; } = 0.5;
    public int MaxFps { get; set; } = 120;
    public bool Fullscreen { get; set; }
    public bool Ao { get; set; } = true;
    public bool EntityShadows { get; set; } = true;
    public bool Vsync { get; set; } = true;
    public bool BobView { get; set; } = true;
    public bool AutoJump { get; set; } = true;

    public static VideoOptions Read(GameOptionsDocument doc)
    {
        var video = new VideoOptions();

        if (doc.Contains("graphicsMode"))
            video.GraphicsMode = ReadInt(doc, "graphicsMode", 1, 0, 2);
        else if (doc.Contains("fancyGraphics"))
            video.GraphicsMode = ReadBool(doc, "fancyGraphics", true) ? 1 : 0;

        video.RenderDistance = ReadInt(doc, "renderDistance", 12, 2, 32);
        video.SimulationDistance = ReadInt(doc, "simulationDistance", 12, 5, 32);
        video.GuiScale = ReadInt(doc, "guiScale", 0, 0, 4);
        video.Particles = ReadInt(doc, "particles", 0, 0, 2);
        video.Fov = ReadDouble(doc, "fov", 70, 30, 110);
        video.Gamma = ReadDouble(doc, "gamma", 0.5, 0, 1);
        video.MaxFps = ReadInt(doc, "maxFps", 120, 10, 260);
        video.Fullscreen = ReadBool(doc, "fullscreen", false);
        video.Ao = ReadBool(doc, "ao", true);
        video.EntityShadows = ReadBool(doc, "entityShadows", true);
        video.Vsync = ReadBool(doc, "enableVsync", true);
        video.BobView = ReadBool(doc, "bobView", true);
        video.AutoJump = ReadBool(doc, "autoJump", true);
        return video;
    }

    /// <summary>写回 options.txt。graphicsMode 与 fancyGraphics 同时写，兼容新旧版本。</summary>
    public void ApplyTo(GameOptionsDocument doc)
    {
        doc.Set("graphicsMode", GraphicsMode.ToString(CultureInfo.InvariantCulture));
        doc.Set("fancyGraphics", GraphicsMode >= 1 ? "true" : "false");
        doc.Set("renderDistance", RenderDistance.ToString(CultureInfo.InvariantCulture));
        doc.Set("simulationDistance", SimulationDistance.ToString(CultureInfo.InvariantCulture));
        doc.Set("guiScale", GuiScale.ToString(CultureInfo.InvariantCulture));
        doc.Set("particles", Particles.ToString(CultureInfo.InvariantCulture));
        doc.Set("fov", FormatDouble(Fov));
        doc.Set("gamma", FormatDouble(Gamma));
        doc.Set("maxFps", MaxFps.ToString(CultureInfo.InvariantCulture));
        doc.Set("fullscreen", Fullscreen ? "true" : "false");
        doc.Set("ao", Ao ? "true" : "false");
        doc.Set("entityShadows", EntityShadows ? "true" : "false");
        doc.Set("enableVsync", Vsync ? "true" : "false");
        doc.Set("bobView", BobView ? "true" : "false");
        doc.Set("autoJump", AutoJump ? "true" : "false");
    }

    /// <summary>用于保存前做“有没有改动”的比较。</summary>
    public Dictionary<string, string> ToMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var temp = new GameOptionsDocument("memory-only");
        ApplyTo(temp);
        foreach (var key in temp.Keys) map[key] = temp.Get(key)!;
        return map;
    }

    private static int ReadInt(GameOptionsDocument doc, string key, int fallback, int min, int max)
    {
        if (!int.TryParse(doc.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return fallback;
        return Math.Clamp(value, min, max);
    }

    private static double ReadDouble(GameOptionsDocument doc, string key, double fallback, double min, double max)
    {
        if (!double.TryParse(doc.Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return fallback;
        return Math.Clamp(value, min, max);
    }

    private static bool ReadBool(GameOptionsDocument doc, string key, bool fallback)
    {
        var raw = doc.Get(key);
        if (raw is null) return fallback;
        return raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1";
    }

    private static string FormatDouble(double value) =>
        value.ToString("0.0###", CultureInfo.InvariantCulture);
}