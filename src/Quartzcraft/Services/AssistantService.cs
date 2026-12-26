using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>
/// Breez Agent的在线大模型接入。统一走 OpenAI 兼容的 /chat/completions，
/// 内置几家免费 / 本地服务，也允许自定义 BaseUrl。
/// </summary>
public sealed class AssistantService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(75) };

    public sealed record Provider(string Key, string Name, string BaseUrl, string DefaultModel, bool NeedsKey, string Hint, bool Vision = false);

    public static readonly Provider[] Providers =
    {
        new("local", "仅本地指令（不联网）", "", "", false, "只执行内置的安装 / 启动 / 检查等动作，不调用大模型。"),
        new("pollinations", "Pollinations（免费，无需 Key）", "https://text.pollinations.ai/openai", "openai-fast", false, "公共免费接口：匿名每 45 秒 1 条；在 enter.pollinations.ai 申请 API Key 后填在下方的 API Key 里可不受此限。"),
        new("llm7", "LLM7（免费，无需 Key）", "https://api.llm7.io/v1", "gpt-oss:20b", false, "免费公共兼容接口，无需 Key；单个网络约 45 秒 1 条（遇限额会明确提示还要等几秒）。在 dash.llm7.io 申请 Key 填在下方可提高额度。"),
        new("openrouter", "OpenRouter 免费模型", "https://openrouter.ai/api/v1", "meta-llama/llama-3.3-70b-instruct:free", true, "在 openrouter.ai 注册后创建 Key，免费模型带 :free 后缀。"),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.0-flash", true, "Google AI Studio 可免费申请 Key。", Vision: true),
        new("groq", "Groq（免费额度）", "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile", true, "Groq Console 创建 Key，响应很快。"),
        new("ollama", "本地 Ollama", "http://127.0.0.1:11434/v1", "llama3.2", false, "先在本机运行 ollama serve，并 ollama pull llama3.2。"),
        new("lmstudio", "本地 LM Studio", "http://127.0.0.1:1234/v1", "local-model", false, "在 LM Studio 里开启 Local Server。"),
        new("custom", "自定义 OpenAI 兼容接口", "", "", false, "填入服务地址（通常以 /v1 结尾）和模型名。"),
    };

    public static Provider GetProvider(string? key) =>
        Providers.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? Providers[2];   // 未知键 → LLM7（当前可用的免费提供方）

    public static bool IsConfigured(Settings settings)
    {
        var provider = GetProvider(settings.AssistantProvider);
        if (provider.Key == "local") return false;
        if (provider.Key == "custom") return !string.IsNullOrWhiteSpace(settings.AssistantBaseUrl);
        if (provider.NeedsKey && string.IsNullOrWhiteSpace(settings.AssistantApiKey)) return false;
        return true;
    }

    public static string ResolveBaseUrl(Settings settings)
    {
        var provider = GetProvider(settings.AssistantProvider);
        var url = provider.Key == "custom" ? settings.AssistantBaseUrl : provider.BaseUrl;
        url = (url ?? "").Trim().TrimEnd('/');
        if (url.Length == 0) throw new InvalidOperationException("还没有填写接口地址");
        if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            url += "/chat/completions";
        return url;
    }

    /// <summary>不抛异常的 ResolveBaseUrl（用于界面回显，未配置时返回空串）。</summary>
    public static string ResolveBaseUrlSafe(Settings settings)
    {
        try { return ResolveBaseUrl(settings); } catch { return ""; }
    }

    public static string ResolveModel(Settings settings) =>
        string.IsNullOrWhiteSpace(settings.AssistantModel) ? GetProvider(settings.AssistantProvider).DefaultModel : settings.AssistantModel.Trim();

    /// <summary>一条消息。Images 是 data:image/...;base64 形式，只有多模态模型才应该带。</summary>
    public sealed record ChatTurn(string Role, string Content, IReadOnlyList<string>? Images = null);

    /// <summary>把消息序列化成 OpenAI 兼容的 content：纯文本用字符串，带图时用分段数组。</summary>
    private static JsonObject MessageNode(ChatTurn turn)
    {
        if (turn.Images is not { Count: > 0 })
            return new JsonObject { ["role"] = turn.Role, ["content"] = turn.Content };

        var parts = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = turn.Content } };
        foreach (var image in turn.Images)
        {
            if (string.IsNullOrWhiteSpace(image)) continue;
            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject { ["url"] = image },
            });
        }
        return new JsonObject { ["role"] = turn.Role, ["content"] = parts };
    }

    public async Task<string> ChatAsync(Settings settings, IReadOnlyList<ChatTurn> turns, CancellationToken ct = default)
    {
        var url = ResolveBaseUrl(settings);
        var body = new JsonObject
        {
            ["model"] = ResolveModel(settings),
            ["temperature"] = 0.6,
            ["max_tokens"] = 900,
            ["messages"] = new JsonArray(turns.Select(t => (JsonNode)MessageNode(t)).ToArray()),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        ApplyHeaders(request, settings);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new IOException(DescribeHttpError((int)response.StatusCode, text));

        try
        {
            var node = JsonNode.Parse(text);
            var content = node?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(content)) return content.Trim();
            // 少数兼容接口把回复放在 text / response 字段
            content = node?["choices"]?[0]?["text"]?.GetValue<string>() ?? node?["response"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(content)) return content.Trim();
        }
        catch (Exception ex)
        {
            throw new IOException("返回内容解析失败：" + ex.Message + "\n" + Trim(text, 300));
        }
        throw new IOException("接口没有返回文本内容：" + Trim(text, 300));
    }

    /// <summary>
    /// 流式对话（SSE）：边收边把增量交给 <paramref name="onDelta"/>，页面据此逐字气泡。
    /// 接口不支持流式（没有给出任何增量）时，自动回退成一次性的 <see cref="ChatAsync"/>。
    /// 网络细节与 <see cref="ChatAsync"/> 完全共用，避免弹窗 / 整页各维护一套。
    /// </summary>
    public async Task<string> ChatStreamAsync(
        Settings settings,
        IReadOnlyList<ChatTurn> turns,
        Action<string> onDelta,
        CancellationToken ct = default)
    {
        var url = ResolveBaseUrl(settings);
        var body = new JsonObject
        {
            ["model"] = ResolveModel(settings),
            ["temperature"] = 0.6,
            ["max_tokens"] = 900,
            ["stream"] = true,
            ["messages"] = new JsonArray(turns.Select(t => (JsonNode)MessageNode(t)).ToArray()),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        ApplyHeaders(request, settings);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            throw new IOException(DescribeHttpError((int)response.StatusCode, error));
        }

        var builder = new StringBuilder();
        var gotDelta = false;

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (await reader.ReadLineAsync(ct) is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith(':')) continue; // SSE 注释行

            // 标准 SSE：data: {...}，结束标记 data: [DONE]
            if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var payload = line[5..].Trim();
                if (payload == "[DONE]") break;
                if (payload.Length == 0) continue;
                if (TryReadDelta(payload, out var delta))
                {
                    builder.Append(delta);
                    gotDelta = true;
                    onDelta(delta);
                }
                continue;
            }

            // 少数兼容接口忽略 stream，直接回整段 JSON
            if (TryReadDelta(line, out var whole))
            {
                builder.Append(whole);
                gotDelta = true;
                onDelta(whole);
            }
        }

        // 一个增量都没拿到：说明服务端不支持流式，退回一次性请求。
        if (!gotDelta) return await ChatAsync(settings, turns, ct);

        return builder.ToString().Trim();
    }

    /// <summary>从一段 JSON 里取增量文本；兼容 delta / message 两种形状。</summary>
    private static bool TryReadDelta(string json, out string delta)
    {
        delta = "";
        try
        {
            var node = JsonNode.Parse(json);
            var text = node?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>()
                       ?? node?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()
                       ?? node?["choices"]?[0]?["text"]?.GetValue<string>();
            if (string.IsNullOrEmpty(text)) return false;
            delta = text;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把接口返回的 JSON 错误整理成用户看得懂的中文提示。
    /// 现在不少免费接口用 402 / 自定义 code 表示额度用完，原样把整段 JSON 甩给用户（或只说「SSL 错误」）毫无帮助。
    /// </summary>
    private static string DescribeHttpError(int status, string body)
    {
        string? message = null, code = null;
        var retryAfter = -1;
        try
        {
            var node = JsonNode.Parse(body);
            code = node?["error"]?["code"]?.GetValue<string>() ?? node?["code"]?.GetValue<string>();
            message = node?["error"]?["message"]?.GetValue<string>() ?? node?["message"]?.GetValue<string>();
            if (message is null && node?["error"] is JsonValue ev) message = ev.ToString();
            var m = System.Text.RegularExpressions.Regex.Match(message ?? "", @"Retry after (\d+)s", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var sec)) retryAfter = sec;
        }
        catch { /* 不是 JSON，用原文 */ }

        var wait = retryAfter > 0 ? $"还要等约 {retryAfter} 秒。" : "";
        if (string.Equals(code, "FREE_LIMIT", StringComparison.OrdinalIgnoreCase) || status == 402 || (status == 429 && message?.Contains("limit", StringComparison.OrdinalIgnoreCase) == true))
        {
            var who = code == "FREE_LIMIT" || status == 402 ? "Pollinations 的免费额度" : "接口的调用频率限制";
            return $"{who}暂时用完了（HTTP {status}）：匿名使用每 45 秒只能发 1 条，{wait}过一会儿再发一次即可。" +
                   "想不限速、更稳定的话：到 enter.pollinations.ai 申请一个 API Key 填到「设置 → Breez Agent → API Key」里，或换用其它提供方（LLM7 免费无需 Key / OpenRouter 免费模型 / 本地 Ollama 等）。";
        }
        if (status == 400 && message?.Contains("model", StringComparison.OrdinalIgnoreCase) == true)
            return $"模型名无效（HTTP 400）：{Trim(message, 200)}。请到「设置 → Breez Agent → 模型」把模型名改成提供方当前支持的（Pollinations 可填 openai-fast），或留空使用默认模型。";
        if (status is 401 or 403)
        {
            var kind = status == 401 ? "API Key 无效或没有填写（HTTP 401）" : "没有权限（HTTP 403：Key 无效、已过期，或该模型需要更高权限）";
            return kind + (message is null ? "" : "：" + Trim(message, 220));
        }
        if (status == 404) return "接口地址不存在（HTTP 404）。请检查「接口地址」是不是填成了 /chat/completions 之外的路径。" + (message is null ? "" : "：" + Trim(message, 200));
        if (status >= 500) return $"模型服务端出错（HTTP {status}），稍后再试。" + (message is null ? "" : "：" + Trim(message, 200));
        return $"接口返回 HTTP {status}：{Trim(message ?? body, 300)}";
    }

    /// <summary>各家的鉴权 / 附加头：弹窗、整页、设置里的连通性测试共用。</summary>
    private static void ApplyHeaders(HttpRequestMessage request, Settings settings)
    {
        var provider = GetProvider(settings.AssistantProvider);
        if (!string.IsNullOrWhiteSpace(settings.AssistantApiKey))
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + settings.AssistantApiKey.Trim());
        if (provider.Key is "openrouter")
        {
            request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/blaze-launcher");
            request.Headers.TryAddWithoutValidation("X-Title", "Breeze Launcher");
        }
        if (provider.Key == "gemini" && !string.IsNullOrWhiteSpace(settings.AssistantApiKey))
            request.Headers.TryAddWithoutValidation("x-goog-api-key", settings.AssistantApiKey.Trim());
    }

    /// <summary>连通性测试：发一句极短的问候，返回耗时与回复。</summary>
    public async Task<(bool Ok, string Message, TimeSpan Elapsed)> TestAsync(Settings settings, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var reply = await ChatAsync(settings, new[]
            {
                new ChatTurn("system", "你是一个连通性测试助手，只回复两个字：正常。"),
                new ChatTurn("user", "ping"),
            }, ct);
            sw.Stop();
            var shortReply = reply.Replace('\n', ' ');
            if (shortReply.Length > 80) shortReply = shortReply[..79] + "…";
            return (true, $"连接成功（{sw.ElapsedMilliseconds} ms）：{shortReply}", sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, "连接失败：" + DescribeNetworkError(ex), sw.Elapsed);
        }
    }

    /// <summary>把网络异常展开成可读的中文：System.Net.Http 的 "The SSL connection..." 之外，真正的原因都在 InnerException 里。</summary>
    public static string DescribeNetworkError(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var msg = e.Message;
            if (string.IsNullOrWhiteSpace(msg) || parts.Contains(msg)) continue;
            parts.Add(msg);
        }
        var all = string.Join(" → ", parts);
        if (ex is TaskCanceledException or TimeoutException || all.Contains("timed out", StringComparison.OrdinalIgnoreCase) || all.Contains("Timeout", StringComparison.Ordinal) && ex is OperationCanceledException)
            return "连接超时：模型提供方的接口在这台机器上连不上或响应太慢。可以稍后重试、换一个提供方，或在设置里填写 API Key / 接口地址。" + all;
        if (all.Contains("SSL", StringComparison.OrdinalIgnoreCase) || all.Contains("certificate", StringComparison.OrdinalIgnoreCase) || all.Contains("Authentication", StringComparison.OrdinalIgnoreCase) && ex is System.Security.Authentication.AuthenticationException)
            return "TLS 握手失败（SSL 连接建立不起来）：通常是网络中断、代理/防火墙拦截了 HTTPS，或系统时间不对。请检查网络或代理后重试；也可以换一个提供方。" + all;
        if (all.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase) || all.Contains("No such host", StringComparison.OrdinalIgnoreCase) || all.Contains("未能解析", StringComparison.Ordinal))
            return "域名解析失败：当前网络连不上模型提供方的地址。请检查网络 / DNS / 代理。" + all;
        if (all.Contains("actively refused", StringComparison.OrdinalIgnoreCase) || all.Contains("积极拒绝", StringComparison.Ordinal))
            return "连接被拒绝：目标端口没有在监听。如果这是本地提供方（Ollama / LM Studio），请确认服务已经启动、端口正确。" + all;
        return all;
    }

    private static string Trim(string text, int max) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}

public sealed class AssistantChatStore
{
    public List<AssistantChatEntry> Messages { get; set; } = new();
}

public sealed class AssistantChatEntry
{
    public bool Mine { get; set; }
    public string Text { get; set; } = "";
    public DateTime At { get; set; } = DateTime.Now;
}
