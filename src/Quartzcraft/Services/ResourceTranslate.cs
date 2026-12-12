using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// 翻译引擎抽象。默认实现走用户配置的 AI 提供商；
/// 自检时注入本地假实现，既能验证「命中缓存不再发请求」，又完全不打真网。
/// </summary>
public interface ITranslateEngine
{
    string Name { get; }
    bool IsConfigured { get; }
    Task<string> TranslateAsync(string title, string text, CancellationToken ct);
}

/// <summary>用助手当前配置的大模型做翻译（OpenAI 兼容 /chat/completions）。</summary>
public sealed class AssistantTranslateEngine : ITranslateEngine
{
    private readonly Settings _settings;
    private readonly AssistantService _service = new();

    public AssistantTranslateEngine(Settings settings) => _settings = settings;

    public string Name
    {
        get
        {
            var provider = AssistantService.GetProvider(_settings.AssistantProvider);
            return provider.Key == "custom" ? "自定义接口" : provider.Name;
        }
    }

    public bool IsConfigured =>
        AssistantService.GetProvider(_settings.AssistantProvider).Key != "local" &&
        AssistantService.IsConfigured(_settings);

    public async Task<string> TranslateAsync(string title, string text, CancellationToken ct)
    {
        var system =
            "你是 Minecraft 模组 / 光影 / 资源包简介的中文翻译。把用户给的英文（或其它语言）内容翻译成简体中文，" +
            "只输出译文本身：不要解释、不要加引号、不要复述原文、不要输出 Markdown 代码块。\n" +
            "规则：\n" +
            "1. 模组名、作者名、许可证名、版本号、链接、命令、配置文件键名保留原文；\n" +
            "2. 专有名词（Fabric、Forge、NeoForge、Iris、Sodium 等）保留英文；\n" +
            "3. 保持原文的句子顺序与换行，不要合并或拆分段落。";

        var user = $"标题：{title}\n简介：{text}";
        var reply = await _service.ChatAsync(_settings, new[]
        {
            new AssistantService.ChatTurn("system", system),
            new AssistantService.ChatTurn("user", user),
        }, ct);

        return Clean(reply);
    }

    /// <summary>模型偶尔会加「译文：」前缀或整段加引号，这里统一剥掉。</summary>
    private static string Clean(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline > 0) text = text[(firstNewline + 1)..];
            if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            text = text.Trim();
        }
        foreach (var prefix in new[] { "译文：", "译文:", "翻译：", "翻译:" })
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                text = text[prefix.Length..].Trim();
                break;
            }
        }
        if (text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '「' && text[^1] == '」')))
            text = text[1..^1].Trim();
        return text;
    }
}

/// <summary>
/// 资源简介汉化：把 Modrinth / CurseForge 的英文简介用用户自己的 AI 翻译成中文，
/// 结果按「资源 id + 语言」缓存到 <c>cache/resource-i18n/&lt;hash&gt;.json</c>，
/// 命中缓存不再请求；失败、未配 Key、翻译开关关掉时一律回退原文，绝不伪造译文。
/// </summary>
public sealed class ResourceTranslate
{
    public const string Language = "zh-CN";

    public static string DefaultCacheDir => Path.Combine(Paths.CacheDir, "resource-i18n");

    public sealed record Result(string Text, bool Translated, string? Note)
    {
        public string Badge => Translated ? "译" : "原文";
    }

    private sealed class CacheEntry
    {
        public string Id { get; set; } = "";
        public string Lang { get; set; } = Language;
        public string SourceHash { get; set; } = "";
        public string Title { get; set; } = "";
        public string Text { get; set; } = "";
        public DateTime At { get; set; } = DateTime.Now;
    }

    private sealed class Options
    {
        public bool Enabled { get; set; } = true;
    }

    private readonly ITranslateEngine _engine;
    private readonly string _cacheDir;
    private readonly string _optionsPath;
    private readonly ConcurrentDictionary<string, Task<Result>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 全局并发闸门。
    ///
    /// 之前只有批量接口限流，单条 TranslateAsync 不限——而下载页一屏会同时挂 20 个
    /// TranslatedText，每个挂载即发请求，于是 20 个 AI 请求一起涌出去，
    /// 用户看到的就是「一直卡在翻译中」。
    /// 现在所有翻译共用这个闸门，同时最多 2 个在跑，其余排队。
    /// 2 而不是更高：AI 接口本身有速率限制，并发太高反而全被限流、整体更慢。
    /// </summary>
    private static readonly SemaphoreSlim GlobalGate = new(2, 2);

    private bool _enabled = true;

    public ResourceTranslate(ITranslateEngine engine, string? cacheDir = null)
    {
        _engine = engine;
        _cacheDir = cacheDir ?? DefaultCacheDir;
        _optionsPath = Path.Combine(_cacheDir, "_options.json");
        try
        {
            var options = Json.Load<Options>(_optionsPath);
            if (options is not null) _enabled = options.Enabled;
        }
        catch { }
    }

    public ResourceTranslate(AppServices app) : this(new AssistantTranslateEngine(app.Settings)) { }

    /// <summary>
    /// 每个 AppServices 共享一个实例（同一份缓存目录 + 开关 + 在途请求去重）。
    /// 用弱表挂靠，页面反复创建也不会攒下一堆实例。
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AppServices, ResourceTranslate> Shared = new();

    public static ResourceTranslate For(AppServices app) =>
        Shared.GetValue(app, a => new ResourceTranslate(a));

    public string EngineName => _engine.Name;

    public bool CanTranslate => _engine.IsConfigured;

    /// <summary>翻译开关（默认开）。存 <c>cache/resource-i18n/_options.json</c>，不动全局 settings 结构。</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            try { Json.Save(_optionsPath, new Options { Enabled = value }); } catch { }
        }
    }

    public async Task<Result> TranslateAsync(string id, string title, string text, CancellationToken ct = default, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return new Result(text ?? "", false, null);
        if (!Enabled) return new Result(text, false, "资源简介翻译已关闭");
        if (!_engine.IsConfigured) return new Result(text, false, "未配置 AI，无法翻译");

        var path = CachePath(id, text);
        if (!force && TryReadCache(path, text, out var cached)) return new Result(cached!, true, "已翻译（本地缓存）");

        var key = path;
        if (_inFlight.TryGetValue(key, out var running)) return await running;

        var task = TranslateCoreAsync(path, id, title, text, ct);
        _inFlight[key] = task;
        try { return await task; }
        finally { _inFlight.TryRemove(key, out _); }
    }

    private async Task<Result> TranslateCoreAsync(string path, string id, string title, string text, CancellationToken ct)
    {
        // 全局限流：同一时刻最多 2 条翻译在跑。
        // 不做限流时，一屏 20 条资源会同时发 20 个请求，AI 接口排队 + 限流，
        // 表现就是「一直卡在翻译中」且迟迟不出结果。
        var acquired = false;
        try
        {
            await GlobalGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            // 重试策略：最多 3 次，退避 1s / 3s。
            //
            // 之前失败一次就直接回退原文，AI 接口偶发抖动（限流、超时、5xx）时
            // 用户看到的是「翻译失败，先显示原文」，得自己点重试。
            // 但这类失败大多是瞬时的，等一两秒再试往往就成功了。
            //
            // 注意：只在「可重试的错误」上重试 —— 超时、网络异常、5xx。
            // 空译文 / 没真正翻译 / 用户主动取消 不重试（重试也不会变好）。
            var delays = new[] { 1000, 3000 };
            Exception? lastError = null;

            for (var attempt = 0; attempt <= delays.Length; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // 单条超时：AI 接口偶尔会挂住不返回，无限等会让控件永远停在「翻译中」。
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(60));

                    var translated = await _engine.TranslateAsync(title, Clamp(text), timeout.Token).ConfigureAwait(false);

                    // 空译文 / 没真正翻译：不重试，直接回退（重试也不会变好）
                    if (string.IsNullOrWhiteSpace(translated))
                        return new Result(text, false, "AI 返回空译文，先显示原文");
                    if (LooksLikeNoTranslation(text, translated))
                        return new Result(text, false, "AI 没有真正翻译，先显示原文");

                    WriteCache(path, id, title, text, translated);
                    if (attempt > 0)
                        Log.Info("ResourceTranslate", $"第 {attempt + 1} 次尝试成功：{id}");
                    return new Result(translated, true, "已翻译");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;   // 用户主动取消，不重试
                }
                catch (OperationCanceledException ex)
                {
                    // 超时：可重试
                    lastError = ex;
                    if (attempt < delays.Length)
                    {
                        Log.Debug("ResourceTranslate", $"翻译超时，{delays[attempt]}ms 后重试（第 {attempt + 1} 次）：{id}");
                        await Task.Delay(delays[attempt], ct).ConfigureAwait(false);
                        continue;
                    }
                    return new Result(text, false, "翻译超时（60 秒 × 3 次），先显示原文");
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < delays.Length)
                    {
                        Log.Debug("ResourceTranslate", $"翻译失败，{delays[attempt]}ms 后重试（第 {attempt + 1} 次）：{id} — {ex.Message}");
                        await Task.Delay(delays[attempt], ct).ConfigureAwait(false);
                        continue;
                    }
                    break;
                }
            }

            Log.Warn("ResourceTranslate", $"翻译重试 {delays.Length + 1} 次仍失败：{id} — {lastError?.Message}");
            return new Result(text, false, "翻译失败（已重试 3 次），先显示原文：" + (lastError?.Message ?? "未知错误"));
        }
        finally
        {
            if (acquired) GlobalGate.Release();
        }
    }

    /// <summary>
    /// 批量翻译：并发上限 3，逐条回调进度。
    /// 下载页一次只渲染一屏，正常用不到批量；留给「把整页简介都翻一遍」的场景。
    /// </summary>
    public async Task<IReadOnlyList<Result>> TranslateBatchAsync(
        IEnumerable<(string Id, string Title, string Text)> items,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        var list = items.ToList();
        var results = new Result[list.Count];
        var done = 0;
        using var gate = new SemaphoreSlim(3);

        var tasks = list.Select(async (item, index) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                results[index] = await TranslateAsync(item.Id, item.Title, item.Text, ct);
            }
            finally
            {
                gate.Release();
                progress?.Report((Interlocked.Increment(ref done), list.Count));
            }
        }).ToList();

        await Task.WhenAll(tasks);
        return results;
    }

    public int ClearCache()
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(_cacheDir)) return 0;
            foreach (var file in Directory.EnumerateFiles(_cacheDir, "*.json"))
            {
                if (string.Equals(Path.GetFileName(file), "_options.json", StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(file); removed++; } catch { }
            }
        }
        catch { }
        return removed;
    }

    // ------------------------------------------------------------ 缓存

    private string CachePath(string id, string text)
    {
        var key = (id ?? "") + "|" + Language;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_cacheDir, hash[..32] + ".json");
    }

    private static bool TryReadCache(string path, string source, out string? text)
    {
        text = null;
        try
        {
            if (!File.Exists(path)) return false;
            var entry = Json.Load<CacheEntry>(path);
            if (entry is null || string.IsNullOrWhiteSpace(entry.Text)) return false;
            if (!string.Equals(entry.SourceHash, SourceHash(source), StringComparison.Ordinal)) return false;
            text = entry.Text;
            return true;
        }
        catch { return false; }
    }

    private void WriteCache(string path, string id, string title, string source, string translated)
    {
        try
        {
            Json.Save(path, new CacheEntry
            {
                Id = id,
                Lang = Language,
                SourceHash = SourceHash(source),
                Title = title,
                Text = translated,
                At = DateTime.Now,
            });
        }
        catch (Exception ex)
        {
            Log.Debug("ResourceTranslate", "写缓存失败：" + ex.Message);
        }
    }

    private static string SourceHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? ""))).ToLowerInvariant()[..24];

    /// <summary>简介一般不长，超过 1500 字符的部分截掉，避免烧 token。</summary>
    private static string Clamp(string text) => text.Length <= 1500 ? text : text[..1500] + "…";

    /// <summary>模型原样返回英文（或干脆复述提示词）时不要当成译文写进缓存。</summary>
    private static bool LooksLikeNoTranslation(string source, string translated)
    {
        if (string.Equals(source.Trim(), translated.Trim(), StringComparison.Ordinal)) return true;
        // 目标是简体中文：译文里一个汉字都没有，基本可以断定没翻
        return !translated.Any(c => c >= 0x4E00 && c <= 0x9FFF);
    }
}
