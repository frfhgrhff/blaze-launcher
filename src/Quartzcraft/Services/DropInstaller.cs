using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Views;

namespace Quartzcraft.Services;

/// <summary>
/// 把文件拖进启动器窗口就能装：整合包、实例包、模组、资源包、光影、地图、投影、世界存档。
/// 类型靠扩展名 + 压缩包内结构判断，判断不出来时按资源包处理并提示。
/// </summary>
public static class DropInstaller
{
    public enum Kind { ModpackMrpack, ModpackCurse, Instance, Mod, ResourcePack, Shader, World, Schematic, Unknown }

    public static async Task InstallAsync(AppServices app, Window owner, IReadOnlyList<string> paths)
    {
        var files = paths.Where(File.Exists).ToList();
        if (files.Count == 0)
        {
            Toast.Show(owner, "没有识别到本地文件（可能是压缩包内的虚拟文件）", ToastKind.Warning);
            return;
        }

        var instance = ResolveInstance(app);
        var modpacks = new List<string>();
        var instanceArchives = new List<string>();
        var perInstance = new List<(string Path, Kind Kind)>();
        var unknown = new List<string>();

        foreach (var file in files)
        {
            var kind = Detect(file);
            switch (kind)
            {
                case Kind.ModpackMrpack:
                case Kind.ModpackCurse:
                    modpacks.Add(file);
                    break;
                case Kind.Instance:
                    instanceArchives.Add(file);
                    break;
                case Kind.Unknown:
                    unknown.Add(file);
                    break;
                default:
                    perInstance.Add((file, kind));
                    break;
            }
        }

        // 1) 实例包
        foreach (var archive in instanceArchives)
        {
            try
            {
                Toast.Show(owner, $"正在导入实例：{Path.GetFileName(archive)}", ToastKind.Info, 2600);
                var imported = await app.Instances.ImportAsync(archive, app.CurrentGameDir);
                Toast.Show(owner, imported is null ? "导入失败" : $"已导入实例 {imported.DisplayName ?? imported.Name}",
                    imported is null ? ToastKind.Error : ToastKind.Success, 4200);
            }
            catch (Exception ex)
            {
                Log.Error("Drop", ex.ToString());
                Toast.Show(owner, "导入实例失败：" + ex.Message, ToastKind.Error, 6000);
            }
        }

        // 2) 整合包（会自己建实例）
        foreach (var pack in modpacks)
        {
            try
            {
                Toast.Show(owner, $"正在安装整合包：{Path.GetFileName(pack)}", ToastKind.Info, 4000);
                var installer = new ModpackInstaller(app);
                var result = Detect(pack) == Kind.ModpackMrpack
                    ? await installer.InstallMrpackAsync(pack, line => Log.Info("Modpack", line))
                    : await installer.InstallCursePackAsync(pack, line => Log.Info("Modpack", line));
                Toast.Show(owner, result.Message, result.Ok ? ToastKind.Success : ToastKind.Error, result.Ok ? 6000 : 8000);
            }
            catch (Exception ex)
            {
                Log.Error("Drop", ex.ToString());
                Toast.Show(owner, "整合包安装失败：" + ex.Message, ToastKind.Error, 8000);
            }
        }

        // 3) 装到实例里的东西
        if (perInstance.Count > 0)
        {
            if (instance is null)
            {
                Toast.Show(owner, "还没有实例，先在实例库新建一个再拖入模组 / 资源包", ToastKind.Warning, 6000);
            }
            else
            {
                var root = instance.ContentRoot;
                var installed = 0;
                var failures = 0;
                foreach (var (path, kind) in perInstance)
                {
                    try
                    {
                        if (InstallIntoInstance(path, kind, instance, root)) installed++;
                        else failures++;
                    }
                    catch (Exception ex)
                    {
                        failures++;
                        Log.Warn("Drop", $"{Path.GetFileName(path)} 安装失败：{ex.Message}");
                    }
                }
                var target = instance.DisplayName ?? instance.Name;
                Toast.Show(owner,
                    failures == 0 ? $"已装进「{target}」：{installed} 个文件" : $"装进「{target}」：成功 {installed}，失败 {failures}",
                    failures == 0 ? ToastKind.Success : ToastKind.Warning, 5000);
            }
        }

        if (unknown.Count > 0)
            Toast.Show(owner, $"有 {unknown.Count} 个文件类型不认识，已跳过：{string.Join("、", unknown.Take(2).Select(Path.GetFileName))}",
                ToastKind.Info, 6000);
    }

    /// <summary>
    /// 把已下载到本地临时目录的文件按资源类型装进实例（在线安装复用同一套落地逻辑，
    /// 避免「下载能装、拖入不能装」这类不一致）。
    /// </summary>
    public static bool InstallDownloaded(string path, string projectType, McInstance instance)
    {
        var kind = projectType switch
        {
            "resourcepack" => Kind.ResourcePack,
            "shader" => Kind.Shader,
            "world" => Kind.World,
            "schematic" => Kind.Schematic,
            "mod" => Kind.Mod,
            _ => Kind.Unknown
        };
        if (kind == Kind.Unknown) kind = Detect(path);
        return InstallIntoInstance(path, kind, instance, instance.ContentRoot);
    }

    private static McInstance? ResolveInstance(AppServices app)    {
        var selected = app.Settings.SelectedInstance;
        if (!string.IsNullOrEmpty(selected))
        {
            var found = app.Instances.FindByName(selected!);
            if (found is not null) return found;
        }
        return app.Instances.Instances.FirstOrDefault();
    }

    public static Kind Detect(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".litematic" || ext == ".schematic" || ext == ".schem" || ext == ".nbt") return Kind.Schematic;
        if (ext is ".mrpack") return Kind.ModpackMrpack;
        if (ext is ".jar" or ".litemod") return Kind.Mod;

        if (ext is ".zip" or ".mrpack")
        {
            var packKind = ModpackInstaller.DetectKind(path);
            if (packKind == "mrpack") return Kind.ModpackMrpack;
            if (packKind == "curse") return Kind.ModpackCurse;
        }

        if (ext is ".zip" or ".7z" or ".rar")
            return InspectArchive(path);

        return Kind.Unknown;
    }

    private static Kind InspectArchive(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not ".zip") return Kind.Unknown;
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var names = zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();

            if (names.Any(n => n.EndsWith("level.dat", StringComparison.OrdinalIgnoreCase))) return Kind.World;
            if (names.Any(n => n.EndsWith(".schem") || n.EndsWith(".schematic") || n.EndsWith(".litematic")))
                return Kind.Schematic;
            if (names.Contains("pack.mcmeta")) return Kind.ResourcePack;
            if (names.Any(n => n.StartsWith("shaders/", StringComparison.OrdinalIgnoreCase))) return Kind.Shader;
            if (names.Contains("quartzcraft.json")) return Kind.Instance;
            // 版本 JSON：根目录下有个 json 且带有 inheritsFrom 或 mainClass
            foreach (var entry in zip.Entries.Where(e => !e.FullName.Contains('/') && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    using var stream = entry.Open();
                    using var reader = new StreamReader(stream);
                    var head = reader.ReadToEnd();
                    if (head.Contains("\"inheritsFrom\"", StringComparison.Ordinal) || head.Contains("\"mainClass\"", StringComparison.Ordinal))
                        return Kind.Instance;
                }
                catch { }
            }
            return Kind.ResourcePack;
        }
        catch { return Kind.Unknown; }
    }

    private static bool InstallIntoInstance(string path, Kind kind, McInstance instance, string root)
    {
        switch (kind)
        {
            case Kind.Mod:
                File.Copy(path, UniqueFile(Path.Combine(Ensure(root, "mods"), Path.GetFileName(path))), true);
                return true;
            case Kind.ResourcePack:
                File.Copy(path, UniqueFile(Path.Combine(Ensure(root, "resourcepacks"), Path.GetFileName(path))), true);
                return true;
            case Kind.Shader:
                File.Copy(path, UniqueFile(Path.Combine(Ensure(root, "shaderpacks"), Path.GetFileName(path))), true);
                return true;
            case Kind.Schematic:
            {
                var dir = Ensure(root, "schematics");
                // 投影网站大多打包成 zip，直接丢 zip 进 schematics 认不出来，得拆开
                if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    return ExtractSchematics(path, dir) > 0;
                File.Copy(path, UniqueFile(Path.Combine(dir, Path.GetFileName(path))), true);
                return true;
            }
            case Kind.World:
            {
                var dir = Ensure(root, "saves");
                var name = Path.GetFileNameWithoutExtension(path);
                var target = Path.Combine(dir, name);
                if (Directory.Exists(target)) target = UniqueDirectory(dir, name);
                ExtractWorld(path, target);
                return Directory.Exists(target);
            }
            default:
                return false;
        }
    }

    /// <summary>世界压缩包常见两种结构：直接是 level.dat，或外面套一层文件夹。</summary>
    private static void ExtractWorld(string archive, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        using var zip = ZipFile.OpenRead(archive);
        var levelEntry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').EndsWith("level.dat", StringComparison.OrdinalIgnoreCase));
        var prefix = "";
        if (levelEntry is not null)
        {
            var full = levelEntry.FullName.Replace('\\', '/');
            prefix = full[..(full.Length - "level.dat".Length)];
        }
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (prefix.Length > 0 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                name = name[prefix.Length..];
            if (string.IsNullOrEmpty(name) || name.EndsWith("/")) continue;
            var dest = Path.GetFullPath(Path.Combine(targetDir, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (string.IsNullOrEmpty(entry.Name)) continue;
            entry.ExtractToFile(dest, true);
        }
    }

    /// <summary>从压缩包里挑出投影文件铺进 schematics。</summary>
    private static int ExtractSchematics(string archive, string targetDir)
    {
        var count = 0;
        using var zip = ZipFile.OpenRead(archive);
        foreach (var entry in zip.Entries)
        {
            var ext = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (ext is not (".schem" or ".schematic" or ".litematic" or ".nbt")) continue;
            try
            {
                entry.ExtractToFile(UniqueFile(Path.Combine(targetDir, entry.Name)), true);
                count++;
            }
            catch { }
        }
        return count;
    }

    private static string Ensure(string root, string sub)
    {
        var dir = Path.Combine(root, sub);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string UniqueFile(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var index = 2;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name} ({index}){ext}"); index++; }
        while (File.Exists(candidate));
        return candidate;
    }

    private static string UniqueDirectory(string parent, string name)
    {
        var index = 2;
        string candidate;
        do { candidate = Path.Combine(parent, $"{name} ({index})"); index++; }
        while (Directory.Exists(candidate));
        return candidate;
    }
}
