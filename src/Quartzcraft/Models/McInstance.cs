using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Quartzcraft.Models;

/// <summary>
/// 一个 Minecraft Java 版本实例（对应 versions/&lt;name&gt;/&lt;name&gt;.json）。
/// 同时作为实例库卡片的数据源。
/// </summary>
public sealed class McInstance
{
    public string Name { get; set; } = "";
    public string GameDir { get; set; } = "";
    public string VersionId { get; set; } = "";
    public string Type { get; set; } = "release";
    public string? InheritsFrom { get; set; }
    public string? DisplayName { get; set; }
    public string? IconPath { get; set; }
    public List<string> Loaders { get; set; } = new();
    public int ProtocolVersion { get; set; }
    public DateTime? ReleaseTime { get; set; }
    public DateTime? LastModified { get; set; }
    public long SizeBytes { get; set; }
    public string? JavaPath { get; set; }
    public string? JavaVersion { get; set; }
    public bool Isolated { get; set; }
    public int? MemoryMb { get; set; }
    public string? ServerAddress { get; set; }
    public string? Description { get; set; }

    /// <summary>分组名（对应 Prism 的 Group）；空 = 未分组，实例库按它分节显示。</summary>
    public string? Group { get; set; }
    public string? BackgroundImage { get; set; }
    public string? WindowTitle { get; set; }
    public List<string> JvmArgsOverride { get; set; } = new();
    public List<string> GameArgsOverride { get; set; } = new();
    public Dictionary<string, bool> ModEnabled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>true = 「引用原位置」导入的外部版本，删除实例只能移除引用，不能碰原文件。</summary>
    public bool IsExternal { get; set; }

    /// <summary>
    /// assets 目录覆盖。运行区模式下 assets 留在原游戏目录（游戏只读它，不需要可写），
    /// --assetsDir 必须指向那里，否则声音 / 语言文件全部缺失。
    /// </summary>
    [JsonIgnore] public string? AssetDirOverride { get; set; }

    /// <summary>
    /// 可写运行区模式下强制指定工作目录（--gameDir）。
    /// 运行区把 mods / config / saves 都放在 runs/&lt;实例&gt;/.minecraft 下，
    /// 而 Dir 仍按 GameDir/versions/&lt;名字&gt; 计算；不覆盖的话 ContentRoot
    /// 会指到空的版本子目录，游戏就读不到复制过去的模组和配置。
    /// </summary>
    [JsonIgnore] public string? ContentRootOverride { get; set; }

    [JsonIgnore] public string Dir => System.IO.Path.Combine(GameDir, "versions", Name);

    /// <summary>
    /// 实例真正的工作目录（传给游戏的 --gameDir）：
    /// 隔离实例用 versions/&lt;名字&gt;/ 自己的一套 mods、saves、config；
    /// 非隔离实例沿用游戏根目录，和官方启动器一致。
    ///
    /// 但很多人在「非隔离」实例里把模组放在了 versions/&lt;名字&gt;/mods 下
    /// （其他启动器的整合包、手工整理、从别处拷来的实例都是这样），
    /// 此时 ContentRoot 指到游戏根目录就会读不到那批模组——界面上显示 0 个，
    /// 游戏里也加载不到。所以这里再判断一次：实例目录里确实有内容时，优先用它。
    /// </summary>
    [JsonIgnore]
    public string ContentRoot
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ContentRootOverride)) return ContentRootOverride;
            if (Isolated) return Dir;
            // 非隔离实例：实例目录里已经有 mods/saves/config 之类的实际内容 → 就用实例目录
            try
            {
                if (System.IO.Directory.Exists(Dir))
                {
                    foreach (var sub in ContentSubDirs)
                    {
                        var p = System.IO.Path.Combine(Dir, sub);
                        if (!System.IO.Directory.Exists(p)) continue;
                        // 目录非空才算「确实在用」
                        using var e = System.IO.Directory.EnumerateFileSystemEntries(p).GetEnumerator();
                        if (e.MoveNext()) return Dir;
                    }
                }
            }
            catch { }
            return GameDir;
        }
    }

    /// <summary>能说明「这个实例在用自己目录」的子目录。</summary>
    private static readonly string[] ContentSubDirs = { "mods", "saves", "config", "resourcepacks", "shaderpacks" };

    [JsonIgnore] public string JsonPath => System.IO.Path.Combine(Dir, Name + ".json");
    [JsonIgnore] public string InstanceFile => System.IO.Path.Combine(Dir, "quartzcraft.json");
    [JsonIgnore] public string AutoIconPath => System.IO.Path.Combine(Dir, "icon.png");

    [JsonIgnore]
    public string LoaderText => Loaders.Count == 0 ? "原版" : string.Join(" + ", Loaders);

    [JsonIgnore]
    public bool IsModded => Loaders.Count > 0 || FileExistsSafe(System.IO.Path.Combine(Dir, "mods"));

    private static bool FileExistsSafe(string p) => System.IO.Directory.Exists(p);

    [JsonIgnore] public bool HasLogo => File.Exists(IconPath ?? "");
}

public sealed class InstanceMetadata
{
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public string? Group { get; set; }
    public string? Icon { get; set; }
    public string? Background { get; set; }
    public string? JavaPath { get; set; }
    public int? MemoryMb { get; set; }
    public string? ServerAddress { get; set; }
    public bool Isolated { get; set; }
    public string? WindowTitle { get; set; }
    public List<string> JvmArgs { get; set; } = new();
    public List<string> GameArgs { get; set; } = new();
    public DateTime? CreatedAt { get; set; }
    public DateTime? LastLaunched { get; set; }
    public TimeSpan? TotalPlayTime { get; set; }
}

public sealed class JavaRuntime
{
    public string Path { get; set; } = "";
    public string Version { get; set; } = "";
    public int Major { get; set; }
    public string Vendor { get; set; } = "";
    public string Arch { get; set; } = "";
    public bool Is64Bit { get; set; }
    public string? Source { get; set; }

    public override string ToString() => $"Java {Version} · {Vendor}";
}

public sealed class ServerEntry
{
    public string GameDir { get; set; } = "";
    public string Instance { get; set; } = "";
    public string Dir { get; set; } = "";
    public string Type { get; set; } = "vanilla";
    public string LoaderVersion { get; set; } = "";
    public string McVersion { get; set; } = "";
    public int Port { get; set; } = 25565;
    public int MemoryMb { get; set; } = 2048;
    public string? JavaPath { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? LastStarted { get; set; }
    public bool EulaAccepted { get; set; }

    public string StartBat => System.IO.Path.Combine(Dir, OperatingSystem.IsWindows() ? "start.bat" : "start.sh");
}

public sealed class ServerStore
{
    public List<ServerEntry> Servers { get; set; } = new();
}
