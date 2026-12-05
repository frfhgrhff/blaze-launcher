using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Quartzcraft.Core;

namespace Quartzcraft.Services.Editor;

/// <summary>编辑器的最近文件 / 最近文件夹，独立存 editor-recent.json，不污染 settings.json。</summary>
public sealed class EditorRecent
{
    private const int MaxItems = 15;

    public List<string> Files { get; set; } = new();
    public List<string> Folders { get; set; } = new();

    public static string FilePath => Path.Combine(Paths.DataDir, "editor-recent.json");

    public static EditorRecent Load() => Json.Load<EditorRecent>(FilePath) ?? new EditorRecent();

    public void Save()
    {
        try { Json.Save(FilePath, this); } catch (Exception ex) { Log.Warn("Editor", "保存最近列表失败：" + ex.Message); }
    }

    public void TouchFile(string path) => Touch(Files, path);

    public void TouchFolder(string path) => Touch(Folders, path);

    private static void Touch(List<string> list, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { path = Path.GetFullPath(path); } catch { return; }
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        if (list.Count > MaxItems) list.RemoveRange(MaxItems, list.Count - MaxItems);
    }
}
