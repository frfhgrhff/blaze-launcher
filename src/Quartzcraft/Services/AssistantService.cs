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
/// Blaze 助手的在线大模型接入。统一走 OpenAI 兼容的 /chat/completions，
/// 内置几家免费 / 本地服务，也允许自定义 BaseUrl。
/// </summary>
public sealed class AssistantService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(75) };

    public sealed record Provider(string Key, string Name, string BaseUrl, string DefaultModel, bool NeedsKey, string Hint);

    public static readonly Provider[] Providers =
    {
        new("local", "仅本地指令（不联网）", "", "", false, "只执行内置的安装 / 启动 / 检查等动作，不调用大模型。"),
        new("pollinations", "Pollinations（免费，无需 Key）", "https://text.pollinations.ai/openai", "openai", false, "公共免费接口，速度一般但开箱即用。"),
        new("openrouter", "OpenRouter 免费模型", "https://openrouter.ai/api/v1", "meta-llama/llama-3.3-70b-instruct:free", true, "在 openrouter.ai 注册后创建 Key，免费模型带 :free 后缀。"),
        new("gemini", "Google Gemini", "https://generativelanguage.googleapis.com/v1beta/openai", "gemini-2.0-flash", true, "Google AI Studio 可免费申请 Key。"),
        new("groq", "Groq（免费额度）", "https://api.groq.com/openai/v1", "llama-3.3-70b-versatile", true, "Groq Console 创建 Key，响应很快。"),
        new("ollama", "本地 Ollama", "http://127.0.0.1:11434/v1", "llama3.2", false, "先在本机运行 ollama serve，并 ollama pull llama3.2。"),
        new("lmstudio", "本地 LM Studio", "http://127.0.0.1:1234/v1", "local-model", false, "在 LM Studio 里开启 Local Server。"),
        new("custom", "自定义 OpenAI 兼容接口", "", "", false, "填入服务地址（通常以 /v1 结尾）和模型名。"),
    };

    public static Provider GetProvider(string? key) =>
        Providers.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? Providers[1];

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

    public static string ResolveModel(Settings settings) =>
        string.IsNullOrWhiteSpace(settings.AssistantModel) ? GetProvider(settings.AssistantProvider).DefaultModel : settings.AssistantModel.Trim();

    public sealed record ChatTurn(string Role, string Content);

    public async Task<string> ChatAsync(Settings settings, IReadOnlyList<ChatTurn> turns, CancellationToken ct = default)
    {
        var url = ResolveBaseUrl(settings);
        var body = new JsonObject
        {
            ["model"] = ResolveModel(settings),
            ["temperature"] = 0.6,
            ["max_tokens"] = 900,
            ["messages"] = new JsonArray(turns.Select(t => (JsonNode)new JsonObject
            {
                ["role"] = t.Role,
                ["content"] = t.Content,
            }).ToArray()),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var provider = GetProvider(settings.AssistantProvider);
        if (!string.IsNullOrWhiteSpace(settings.AssistantApiKey))
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + settings.AssistantApiKey.Trim());
        if (provider.Key is "openrouter")
        {
            request.Headers.TryAddWithoutValidation("HTTP-Referer", "https://github.com/blaze-launcher");
            request.Headers.TryAddWithoutValidation("X-Title", "Blaze Launcher");
        }
        if (provider.Key == "gemini" && !string.IsNullOrWhiteSpace(settings.AssistantApiKey))
            request.Headers.TryAddWithoutValidation("x-goog-api-key", settings.AssistantApiKey.Trim());

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new IOException($"接口返回 {(int)response.StatusCode}：{Trim(text, 300)}");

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
            return (false, "连接失败：" + ex.Message, sw.Elapsed);
        }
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
