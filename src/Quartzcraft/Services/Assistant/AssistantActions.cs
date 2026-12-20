using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Views;

namespace Quartzcraft.Services.Assistant;

/// <summary>
/// 本地动作的结果。
/// Handled=false 表示这句话没匹配到任何内置动作，交给在线大模型（或提示用法）。
/// Badge 为空表示这不是「执行了什么」，只是一条信息（例如内存推荐、帮助）。
/// </summary>
public sealed record AssistantActionResult(bool Handled, string? Badge, string Text)
{
    public static AssistantActionResult Miss() => new(false, null, "");
    public static AssistantActionResult Done(string text, bool ok = true) => new(true, ok ? "已执行" : "未执行", text);
    public static AssistantActionResult Info(string text) => new(true, null, text);
}

/// <summary>
/// 助手「动手」的那一半：把中文口语匹配成启动器能做的动作，并真的去执行。
///
/// 和在线大模型的分工是死的：安装 / 启动 / 检查这类动作只走这里的关键词匹配，
/// 不让模型决定装什么、删什么；模型只负责闲聊、解释和看报错。
/// </summary>
public sealed class AssistantActions
{
    private readonly AppServices _app;
    private readonly Action<NavKey> _navigate;
    private readonly Func<McInstance, Task> _toggleGame;

    public AssistantActions(AppServices app, Action<NavKey> navigate, Func<McInstance, Task> toggleGame)
    {
        _app = app;
        _navigate = navigate;
        _toggleGame = toggleGame;
    }

    private static readonly string[] StopWords =
    {
        "帮我", "给我", "麻烦", "请", "能不能", "可以", "我想", "我要", "一下",
        "装一个", "装个", "安装", "下载", "获取", "弄个", "来一个", "来个",
        "模组", "mod", "模组包", "光影", "着色器", "资源包", "材质包", "整合包",
        "shader", "resourcepack", "modpack", "到", "进去", "里面", "吧", "啊", "呀", "呢",
    };

    private static string ExtractQuery(string text)
    {
        var s = text;
        foreach (var w in StopWords)
            s = s.Replace(w, " ", StringComparison.OrdinalIgnoreCase);
        s = Regex.Replace(s, @"[，。！？、,.!?""'（）()\[\]【】:：;；]+", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    public async Task<AssistantActionResult> HandleAsync(string text, Action<string> status, CancellationToken ct)
    {
        var t = text.ToLowerInvariant();
        var hasVerb = t.Contains("装") || t.Contains("安装") || t.Contains("下载") || t.Contains("弄") || t.Contains("来");

        // ---- 装前置（Fabric API / QSL 这一类）：必须排在普通「装模组」之前判断，
        //      否则「装个 fabric api」会先被当成关键字去搜模组，装回来一堆同名附属品。
        if (t.Contains("前置") || t.Contains("依赖") || t.Contains("fabric api") || t.Contains("fabric-api")
            || t.Contains("api") && (t.Contains("fabric") || t.Contains("装") || t.Contains("补")))
        {
            var instance = _app.Instances.Instances.FirstOrDefault();
            if (instance is null)
                return AssistantActionResult.Done("还没有实例，先让我装一个版本（比如「装个 1.21.4 fabric」）。", ok: false);

            if (instance.Loaders.Count == 0)
                return AssistantActionResult.Done("当前实例是原版，没有加载器读取不了模组。先建一个 Fabric / Quilt 实例，我再帮你补前置。", ok: false);

            var named = DependencyInstaller.KnownDependencies
                .FirstOrDefault(d => t.Contains(d.Slug) || t.Contains(d.DisplayName.ToLowerInvariant()));
            if (named is not null)
            {
                status($"正在安装 {named.DisplayName}");
                var outcome = await _app.Depends.InstallAsync(instance, named, false, msg => status(msg), ct);
                return AssistantActionResult.Done(outcome.Ok
                    ? (outcome.Skipped
                        ? $"{named.DisplayName} 早就装好了（{outcome.FileName}），没重复下载。"
                        : outcome.Message)
                    : outcome.Message, outcome.Ok);
            }

            status("正在补齐基础前置");
            var results = await _app.Depends.InstallEssentialsAsync(instance, msg => status(msg), ct);
            var lines = results.Select(r => (r.Ok ? "· " : "× ") + r.Message).ToList();
            await _app.Instances.ScanAsync(ct);
            var okAll = results.All(r => r.Ok);
            return AssistantActionResult.Done(
                $"{instance.LoaderText} 实例「{instance.DisplayName ?? instance.Name}」的前置检查结果：\n" +
                string.Join("\n", lines) +
                "\n\n还需要 Architectury / Cloth Config 这类库的话，去「实例库 → 模组 → 前置模组」里按需勾。",
                okAll);
        }

        // ---- 装版本（先判断，避免「装个 1.21.11 的 sodium」被误判）
        var version = Regex.Match(text, @"(?<![\d.])(\d+\.\d+(?:\.\d+)?)(?![\d.])");
        if (hasVerb && version.Success && !t.Contains("模组") && !t.Contains("光影")
            && !t.Contains("资源包") && !t.Contains("整合包"))
        {
            var mc = version.Groups[1].Value;
            var type = t.Contains("neoforge") ? "neoforge"
                : t.Contains("forge") ? "forge"
                : t.Contains("quilt") ? "quilt"
                : t.Contains("fabric") ? "fabric"
                : "vanilla";

            var dir = _app.CurrentGameDir;
            if (string.IsNullOrEmpty(dir))
                return AssistantActionResult.Done("现在还没绑定游戏目录，先去设置里选一个。", ok: false);

            status($"正在安装 {mc}（{type}）");
            var name = await _app.Installer.InstallAsync(new VersionInstaller.InstallRequest
            {
                GameDir = dir,
                McVersion = mc,
                Type = type,
            }, msg => status(msg), ct);

            await _app.Instances.ScanAsync(ct);
            _navigate(NavKey.Instances);
            return AssistantActionResult.Done($"装好了：{name}。\n已经切到「实例库」，点一下就能启动。");
        }

        // ---- 装资源（模组 / 光影 / 资源包 / 整合包）
        if (hasVerb && (t.Contains("模组") || t.Contains("mod") || t.Contains("光影") || t.Contains("着色器")
                        || t.Contains("资源包") || t.Contains("材质包") || t.Contains("整合包")
                        || ExtractQuery(text).Length > 0))
        {
            var kind = t.Contains("光影") || t.Contains("着色器") ? "shader"
                : t.Contains("资源包") || t.Contains("材质包") ? "resourcepack"
                : t.Contains("整合包") ? "modpack"
                : "mod";

            var query = ExtractQuery(text);
            var looksLikeResource = kind != "mod"
                || t.Contains("模组") || t.Contains("mod")
                || (query.Length > 0 && !Regex.IsMatch(query, @"^\d"));

            if (looksLikeResource && !string.IsNullOrWhiteSpace(query))
            {
                var instance = _app.Instances.Instances.FirstOrDefault();
                if (instance is null)
                    return AssistantActionResult.Done("还没有实例，先让我装个版本（比如「装个 1.21.11 fabric」），资源才有地方放。", ok: false);

                status($"正在搜索「{query}」");
                var loader = instance.Loaders.FirstOrDefault();
                var hits = await _app.Modrinth.SearchAsync(query, kind, loader,
                    kind == "mod" ? instance.VersionId : null, 5, 0, "relevance", ct);

                if (hits.Count == 0)
                    return AssistantActionResult.Done($"没搜到「{query}」。换个英文名会更准，比如 sodium、iris、create。", ok: false);

                var hit = hits[0];
                status($"正在安装 {hit.Title}");
                var ok = await _app.Modrinth.InstallAsync(_app, hit, instance, loader,
                    kind == "mod" ? instance.VersionId : null, msg => status(msg), ct);

                return AssistantActionResult.Done(ok
                    ? $"装好了：{hit.Title}\n装到了「{instance.DisplayName ?? instance.Name}」。进游戏就能用。"
                    : $"{hit.Title} 没有适配 {instance.VersionId} 的版本。可以让我换个实例，或者去「资源下载」手动挑版本。", ok);
            }
        }

        // ---- 检查 Java（缺了顺手装）
        if (t.Contains("java"))
        {
            status("正在扫描 Java");
            await _app.Java.DiscoverAsync(force: true);
            var javas = _app.Java.Cached;
            if (javas.Count > 0)
            {
                var lines = javas.Take(5).Select(j => $"· Java {j.Major} · {j.Vendor} · {j.Path}");
                return AssistantActionResult.Done($"找到 {javas.Count} 个 Java：\n" + string.Join("\n", lines));
            }

            status("没找到 Java，正在装一个");
            const int major = 21;
            var installed = await JavaInstaller.InstallAsync(major, msg => status(msg), CancellationToken.None);
            return installed is null
                ? AssistantActionResult.Done("没找到 Java，自动下载也失败了。可以去「设置 → Java」手动指定路径。", ok: false)
                : AssistantActionResult.Done($"没找到 Java，已经下好一个 Java {major}：\n{installed}\n启动时会自动用它。");
        }

        // ---- 推荐内存
        if ((t.Contains("内存") || t.Contains("分配")) && Regex.IsMatch(t, @"(改成|设为|设置为|调到|改到|换成)\s*(\d{3,5})"))
        {
            var mm = Regex.Match(t, @"(?:改成|设为|设置为|调到|改到|换成)\s*(\d{3,5})");
            if (int.TryParse(mm.Groups[1].Value, out var mb))
            {
                mb = Math.Clamp(mb, 256, 65536);
                var old = _app.Settings.MaxMemoryMb;
                _app.Settings.MaxMemoryMb = mb;
                _app.Settings.Save();
                return AssistantActionResult.Done($"已把最大内存从 {old} MB 改成 {mb} MB（设置 → 启动 → 最大内存）。下次启动游戏生效。");
            }
        }

        // ---- 推荐内存
        if (t.Contains("内存") || t.Contains("分配"))
        {
            var instance = _app.Instances.Instances.FirstOrDefault();
            var mods = instance is null ? 0 : MemoryAdvisor.CountMods(instance.ContentRoot);
            var advice = MemoryAdvisor.Recommend(mods, MemoryAdvisor.TotalMemoryMb());
            return AssistantActionResult.Info(
                $"按当前实例（{mods} 个模组）和本机内存算：建议分配 {advice.MemoryMb} MB（{advice.Reason}）。\n" +
                "要改的话去「设置 → 启动 → 内存」，或直接说「把内存改成 4096」。");
        }

        // ---- 启动 / 结束游戏
        if (t.Contains("启动") || t.Contains("开始游戏") || t.Contains("结束游戏") || t.Contains("停游戏"))
        {
            var instance = _app.Instances.Instances.FirstOrDefault();
            if (instance is null)
                return AssistantActionResult.Done("现在还没有实例，先让我装一个，比如「装个 1.21.11 fabric」。", ok: false);
            status("正在准备启动");
            await _toggleGame(instance);
            return AssistantActionResult.Done(_app.Launch.IsRunningInstance(instance)
                ? $"已经在跑「{instance.DisplayName ?? instance.Name}」了，要停的话跟我说「结束游戏」。"
                : $"正在启动「{instance.DisplayName ?? instance.Name}」。");
        }

        // ---- 清理缓存
        if (t.Contains("清理") || t.Contains("缓存"))
        {
            status("正在清理缓存");
            long freed = 0;
            try
            {
                foreach (var f in Directory.EnumerateFiles(Paths.CacheDir, "*", SearchOption.AllDirectories))
                {
                    try { freed += new FileInfo(f).Length; File.Delete(f); } catch { }
                }
            }
            catch { }
            return AssistantActionResult.Done($"清掉了 {freed / 1024.0 / 1024.0:0.#} MB 缓存。存档和实例一个都没动。");
        }

        // ---- 打开目录
        if (t.Contains("目录") || t.Contains("文件夹") || t.Contains("路径"))
        {
            if (t.Contains("日志"))
            {
                global::Quartzcraft.App.OpenUrl(Paths.LogsDir);
                return AssistantActionResult.Done("已经打开日志目录。");
            }
            global::Quartzcraft.App.OpenUrl(_app.CurrentGameDir);
            return AssistantActionResult.Done("已经打开游戏目录：" + _app.CurrentGameDir);
        }

        // ---- 皮肤
        if (t.Contains("皮肤") || t.Contains("换肤"))
        {
            _navigate(NavKey.Skin);
            return AssistantActionResult.Done("切到皮肤页了，左边可以拖动旋转看 3D 效果。");
        }

        // ---- 下载任务
        if (t.Contains("下载") && (t.Contains("任务") || t.Contains("进度")))
        {
            _navigate(NavKey.Tasks);
            return AssistantActionResult.Done("切到下载任务页了。");
        }

        // ---- 帮助
        if (t.Contains("你能") || t.Contains("帮助") || t.Contains("怎么用") || t.Contains("会什么"))
            return AssistantActionResult.Info(
                "我能真的做事：补前置模组（Fabric API）、装模组 / 光影 / 资源包、装游戏版本、启动或结束游戏、" +
                "检查并安装 Java、推荐内存、清理缓存、打开目录、切换皮肤。\n" +
                "直接说人话就行，比如「补前置」「装个 sodium」「装个 1.21.4 fabric」「启动游戏」「该分多少内存」。");

        return AssistantActionResult.Miss();
    }
}
