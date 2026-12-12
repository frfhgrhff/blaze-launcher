using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 模组依赖图。
///
/// 体检（<see cref="ModHealth"/>）只告诉你「缺什么」，但玩家真正想知道的往往是：
///   · 我装的这些模组之间谁依赖谁？
///   · 哪些是「底座」（很多模组依赖它）？
///   · 哪些是「孤岛」（没有任何东西依赖它，可能删得掉）？
///
/// 这里把 mods 目录解析成一张有向图（模组 → 它依赖的模组），
/// 并提供两个对玩家最有用的视图：
///   · 按「被依赖次数」排序 → 一眼看出哪些是核心前置
///   · 按「孤立」标记 → 哪些装了很久但没被用到
///
/// 解析逻辑与 ModHealth 共用同一套 JiJ 识别（内嵌 jar 也算已提供），
/// 否则会出现「图里显示缺失，但体检说没问题」的矛盾。
/// </summary>
public static class ModGraph
{
    /// <summary>图中的一个模组节点。</summary>
    public sealed record Node(
        string Id,
        string Name,
        string FileName,
        string Version,
        bool FromEmbedded,          // 来自内嵌 jar（不是顶层模组）
        string? EmbeddedIn,         // 如果是内嵌，它被哪个顶层文件内嵌
        List<string> DependsOn,
        List<string> DependedBy);

    /// <summary>整张图。</summary>
    public sealed record Graph(
        List<Node> Nodes,
        List<(string From, string To)> Edges,
        List<string> Missing,
        int TopLevelCount,
        int EmbeddedCount)
    {
        /// <summary>被依赖最多的前 N 个（核心前置）。</summary>
        public IEnumerable<Node> CoreMods(int take = 8) =>
            Nodes.Where(n => n.DependedBy.Count > 0)
                 .OrderByDescending(n => n.DependedBy.Count)
                 .Take(take);

        /// <summary>没有任何东西依赖它的顶层模组（可能是多余或功能孤岛）。</summary>
        public IEnumerable<Node> Isolated() =>
            Nodes.Where(n => !n.FromEmbedded && n.DependedBy.Count == 0)
                 .OrderBy(n => n.Name);

        public string Describe() =>
            $"{TopLevelCount} 个顶层模组 + {EmbeddedCount} 个内嵌依赖，{Edges.Count} 条依赖关系";
    }

    /// <summary>建立依赖图。</summary>
    public static Task<Graph> BuildAsync(McInstance instance, CancellationToken ct = default) =>
        Task.Run(() => Build(instance, ct), ct);

    private static Graph Build(McInstance instance, CancellationToken ct)
    {
        var modsDir = DependencyInstaller.ModsDir(instance);
        var nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(modsDir))
            return new Graph(new List<Node>(), new List<(string, string)>(), new List<string>(), 0, 0);

        var jars = Directory.EnumerateFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly).ToList();

        // ---- 第一遍：收集所有顶层模组 + 它们内嵌的依赖 ----
        foreach (var jar in jars)
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(jar);
            try
            {
#pragma warning disable CA2000 // zip 由 using var 持有，try 块结束必然释放；分析器无法跨 catch 追踪
                using var zip = ZipFile.OpenRead(jar);
#pragma warning restore CA2000

                // 顶层元数据
                var top = ReadFabricMeta(zip) ?? ReadForgeMeta(zip);
                if (top is not null && !string.IsNullOrWhiteSpace(top.Id))
                {
                    nodes[top.Id] = new Node(
                        top.Id, top.Name, fileName, top.Version,
                        FromEmbedded: false, EmbeddedIn: null,
                        top.Depends.ToList(), new List<string>());
                }

                // 内嵌 jar（JiJ）：这些 id 也算「已提供」，标记来源
                foreach (var embedded in ReadEmbeddedMetas(zip))
                {
                    if (string.IsNullOrWhiteSpace(embedded.Id)) continue;
                    if (nodes.ContainsKey(embedded.Id)) continue;   // 顶层优先
                    nodes[embedded.Id] = new Node(
                        embedded.Id, embedded.Name, embedded.FileName, embedded.Version,
                        FromEmbedded: true, EmbeddedIn: fileName,
                        embedded.Depends.ToList(), new List<string>());
                }
            }
            catch (Exception ex)
            {
                Log.Debug("ModGraph", $"解析 {fileName} 失败：{ex.Message}");
            }
        }

        // ---- 第二遍：连边，顺便统计「被谁依赖」 ----
        var edges = new List<(string From, string To)>();
        var missing = new List<string>();

        foreach (var node in nodes.Values.ToList())
        {
            foreach (var depId in node.DependsOn.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (nodes.TryGetValue(depId, out var target))
                {
                    edges.Add((node.Id, depId));
                    if (!target.DependedBy.Contains(node.Id, StringComparer.OrdinalIgnoreCase))
                        target.DependedBy.Add(node.Id);
                }
                else if (!missing.Contains(depId, StringComparer.OrdinalIgnoreCase))
                {
                    missing.Add(depId);
                }
            }
        }

        var list = nodes.Values
            .OrderByDescending(n => n.DependedBy.Count)
            .ThenBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new Graph(
            list, edges, missing,
            list.Count(n => !n.FromEmbedded),
            list.Count(n => n.FromEmbedded));
    }

    // ---------------------------------------------------------------- 元数据读取

    private sealed record Meta(string Id, string Name, string Version, List<string> Depends, string FileName);

    private static Meta? ReadFabricMeta(ZipArchive zip)
    {
        try
        {
            var entry = zip.GetEntry("fabric.mod.json");
            if (entry is null) return null;

            using var stream = entry.Open();
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            var id = Str(root, "id");
            if (string.IsNullOrWhiteSpace(id)) return null;

            var depends = new List<string>();
            if (root.TryGetProperty("depends", out var deps) && deps.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in deps.EnumerateObject())
                    if (!IsBuiltin(p.Name)) depends.Add(p.Name);
            }

            var name = Str(root, "name");
            return new Meta(id, string.IsNullOrWhiteSpace(name) ? id : name, Str(root, "version"), depends, "");
        }
        catch { return null; }
    }

    private static Meta? ReadForgeMeta(ZipArchive zip)
    {
        try
        {
            var entry = zip.GetEntry("META-INF/mods.toml") ?? zip.GetEntry("META-INF/neoforge.mods.toml")
                        ?? zip.GetEntry("mods.toml");
            if (entry is null) return null;

            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();

            var id = TomlValue(text, "modId");
            if (string.IsNullOrWhiteSpace(id)) return null;

            var depends = new List<string>();
            foreach (var block in SplitBlocks(text))
            {
                var depId = TomlValue(block, "modId");
                if (string.IsNullOrWhiteSpace(depId) || IsBuiltin(depId)) continue;
                var mandatory = !TomlValue(block, "mandatory").Equals("false", StringComparison.OrdinalIgnoreCase);
                if (mandatory && !depends.Contains(depId, StringComparer.OrdinalIgnoreCase))
                    depends.Add(depId);
            }

            var name = TomlValue(text, "displayName");
            return new Meta(id, string.IsNullOrWhiteSpace(name) ? id : name, TomlValue(text, "version"), depends, "");
        }
        catch { return null; }
    }

    /// <summary>读一个 jar 里所有内嵌 jar 的元数据。</summary>
    /// <summary>
    /// 读一个 jar 里所有内嵌 jar 的元数据。
    ///
    /// 注意用「先收集再返回」而不是 yield：yield 迭代器里的 using 资源
    /// 释放时机由调用方的枚举节奏决定，分析器无法证明所有路径都释放（CA2000）。
    /// 改成列表后作用域清晰，也避免调用方枚举到一半中断时泄漏 ZipArchive。
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000",         Justification = "innerZip 由 using 语句持有；MemoryStream 由 ZipArchive 接管，随 innerZip 一起释放。")]
    private static List<Meta> ReadEmbeddedMetas(ZipArchive zip)
    {
        var result = new List<Meta>();

        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith("META-INF/jars/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.FullName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                byte[] bytes;
                using (var inner = entry.Open())
                using (var buffer = new MemoryStream())
                {
                    inner.CopyTo(buffer);
                    bytes = buffer.ToArray();
                }

                Meta? meta;
                using (var innerZip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
                    meta = ReadFabricMeta(innerZip) ?? ReadForgeMeta(innerZip);

                if (meta is not null)
                    result.Add(meta with { FileName = Path.GetFileName(entry.FullName) });
            }
            catch { }
        }

        return result;
    }

    private static bool IsBuiltin(string id) =>
        id.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("java", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabricloader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabric-loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("fabric", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt_loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt-loader", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("quilt", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("forge", StringComparison.OrdinalIgnoreCase) ||
        id.Equals("neoforge", StringComparison.OrdinalIgnoreCase);

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static List<string> SplitBlocks(string text)
    {
        var blocks = new List<string>();
        var current = new System.Text.StringBuilder();
        var inBlock = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("[[dependencies", StringComparison.OrdinalIgnoreCase))
            {
                if (inBlock && current.Length > 0) blocks.Add(current.ToString());
                current.Clear();
                inBlock = true;
                continue;
            }
            if (inBlock && line.StartsWith("[[", StringComparison.Ordinal))
            {
                blocks.Add(current.ToString());
                current.Clear();
                inBlock = false;
                continue;
            }
            if (inBlock) current.AppendLine(raw);
        }
        if (inBlock && current.Length > 0) blocks.Add(current.ToString());
        return blocks;
    }

    private static string TomlValue(string text, string key)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(key, StringComparison.OrdinalIgnoreCase)) continue;
            var eq = line.IndexOf('=');
            if (eq < 0) continue;
            return line[(eq + 1)..].Trim().Trim('"', '\'').Trim();
        }
        return "";
    }
}
