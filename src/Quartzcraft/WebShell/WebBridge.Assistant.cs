using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Services.Assistant;
using Quartzcraft.Views;

namespace Quartzcraft.WebShell;

/// <summary>
/// Breeze 助手的新版界面桥接：
///   · 本地动作（装版本 / 装模组 / 补前置 / 启动游戏 / 检查 Java / 推荐内存 / 清缓存 / 打开目录…）
///     直接复用旧界面同一个 <see cref="AssistantActions"/>，新版界面同样能「动手」。
///   · 本地动作没命中时，已配置大模型则走 <see cref="AssistantService.ChatAsync"/>，否则给出用法提示。
///   · 对话记录与旧界面共用 <see cref="AssistantStore"/>（assistant/sessions.json）。
/// </summary>
public sealed partial class WebBridge
{
    private readonly AssistantService _assistantLlm = new();
    private AssistantActions? _assistantLocal;
    private AssistantActions AssistantLocal =>
        _assistantLocal ??= new AssistantActions(_app, AssistantNavigate, AssistantToggleGameAsync);

    private static readonly Dictionary<NavKey, string> AssistantNavMap = new()
    {
        [NavKey.Home] = "home",
        [NavKey.Instances] = "instances",
        [NavKey.InstallVersion] = "install",
        [NavKey.Download] = "download",
        [NavKey.SeedMap] = "seedmap",
        [NavKey.Projection] = "projection",
        [NavKey.Tasks] = "tasks",
        [NavKey.Skin] = "skin",
        [NavKey.Server] = "server",
        [NavKey.Link] = "link",
        [NavKey.Bot] = "bot",
        [NavKey.Settings] = "settings",
        [NavKey.ChunkEditor] = "chunk",
        [NavKey.Editor] = "editor",
        [NavKey.Assistant] = "assistant",
        [NavKey.Bedrock] = "bedrock",
        [NavKey.NetEase] = "netease",
        [NavKey.More] = "more",
    };

    private void AssistantNavigate(NavKey key)
    {
        if (AssistantNavMap.TryGetValue(key, out var page))
        {
            // 让前端（AssistantPage）切到对应页面；旧界面里也有同名映射
            _window.PushEvent("assistant.navigate", new { page });
        }
    }

    private async Task AssistantToggleGameAsync(McInstance instance)
    {
        if (_app.Launch.IsRunningInstance(instance))
        {
            _app.Launch.StopGame();
            return;
        }
        var result = await LaunchInstanceAsync(instance.Name, "", "");
        if (result is null) throw new InvalidOperationException("启动 " + (instance.DisplayName ?? instance.Name) + " 失败");
    }

    private object AssistantInfo()
    {
        var s = _app.Settings;
        var provider = AssistantService.GetProvider(s.AssistantProvider);
        List<object> messages = new();
        string sessionId = "";
        try
        {
            var store = new AssistantStore();
            store.Load();
            var active = store.Find(store.ActiveId) ?? store.Sessions.FirstOrDefault();
            if (active is not null)
            {
                sessionId = active.Id;
                messages = active.Messages.TakeLast(80).Select(m => (object)new { role = m.Role, text = m.Text, at = m.At, badge = m.Badge }).ToList();
            }
        }
        catch (Exception ex) { Log.Warn("Assistant", "读取会话失败：" + ex.Message); }
        return new
        {
            ok = true,
            configured = AssistantService.IsConfigured(s),
            providerKey = provider.Key,
            providerName = provider.Name,
            needsKey = provider.NeedsKey,
            hint = provider.Hint,
            model = AssistantService.ResolveModel(s),
            baseUrl = AssistantService.ResolveBaseUrlSafe(s),
            providers = AssistantService.Providers.Select(p => new { key = p.Key, name = p.Name, needsKey = p.NeedsKey, defaultModel = p.DefaultModel, hint = p.Hint }).ToArray(),
            apiKey = s.AssistantApiKey ?? "",
            customModel = s.AssistantModel ?? "",
            customBaseUrl = s.AssistantBaseUrl ?? "",
            localMode = provider.Key == "local",
            sessionId,
            messages,
        };
    }

    private async Task<object?> AssistantSendAsync(JsonElement p)
    {
        var text = Str(p, "text").Trim();
        if (text.Length == 0) return new { ok = false, error = "请输入内容" };
        var s = _app.Settings;
        AssistantSession? session = null;
        try
        {
            var store = new AssistantStore();
            store.Load();
            session = store.Find(store.ActiveId) ?? store.Sessions.FirstOrDefault();
            if (session is null) session = store.Create("Breeze 助手");
            store.Append(session, new AssistantMessage { Role = "user", Text = text }, save: true);

            // ① 本地动作：与旧界面同一套关键词匹配 + 真实执行（安装、启动、清理缓存…）。
            //    本地动作优先于大模型，模型无权决定装什么 / 删什么。
            AssistantActionResult action;
            try
            {
                action = await AssistantLocal.HandleAsync(text, _ => { /* 进度通过最终回复体现 */ }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log.Warn("Assistant", "本地动作失败：" + ex.Message);
                store.Append(session, new AssistantMessage { Role = "assistant", Text = "本地动作执行失败：" + AssistantService.DescribeNetworkError(ex) }, save: true);
                return new { ok = false, error = "本地动作执行失败：" + AssistantService.DescribeNetworkError(ex), info = AssistantInfo() };
            }
            if (action.Handled)
            {
                var badge = action.Badge ?? "";
                store.Append(session, new AssistantMessage
                {
                    Role = "action",
                    Text = action.Text,
                    Badge = badge,
                    Executed = badge.Length > 0,
                }, save: true);
                // 动作可能改了实例 / 设置 / 运行状态：刷新前端的实例与状态缓存
                try { await _app.Instances.ScanAsync(); } catch { }
                _window.PushEvent("assistant.action", new { badge, text = action.Text });
                return new { ok = true, reply = action.Text, handled = true, badge, info = AssistantInfo() };
            }

            var provider = AssistantService.GetProvider(s.AssistantProvider);
            if (!AssistantService.IsConfigured(s))
            {
                if (provider.Key == "local")
                {
                    var miss = "这句没匹配到本地动作。本地指令模式不调用大模型，可以试试：\n" +
                               "· 补前置模组 / 补 Fabric API\n· 装个 sodium / 装个模组 sodium\n· 装个 1.21.4 fabric（装游戏版本）\n" +
                               "· 检查 Java\n· 该分多少内存\n· 启动游戏 / 结束游戏\n· 清理缓存\n· 打开目录 / 打开日志目录\n· 换皮肤\n\n" +
                               "想闲聊或问复杂问题：到「设置 → Breeze 助手」把模型提供方换成 Pollinations（免费）或填一个 API Key。";
                    store.Append(session, new AssistantMessage { Role = "assistant", Text = miss }, save: true);
                    return new { ok = true, reply = miss, handled = false, info = AssistantInfo() };
                }
                var hint = $"当前模型提供方「{provider.Name}」还没有配置好（{provider.Hint}）。可以到「设置 → Breeze 助手」填写 API Key / 接口地址，或换成本地指令模式 / Pollinations。";
                return new { ok = false, error = hint, info = AssistantInfo() };
            }

            // ② 在线大模型：system + 最近 14 条历史（含本地动作结果）+ 当前消息。
            var system =
                "你是 Breeze Launcher（开源的 Minecraft Java 版启动器）内置的助手，名字叫 Breeze。" +
                "请用简洁、友好的中文回答，可以用 Markdown（粗体、列表、代码块）。" +
                "你了解启动器的功能：实例库、资源下载、种子地图、区块编辑、投影预览、皮肤、假人 BOT、下载任务、联机、设置。" +
                "不要编造已经执行过的操作。\n" +
                $"当前环境：数据目录 {Paths.DataDir}；实例数 {_app.Instances.Instances.Count}；" +
                $"当前实例：{_app.Instances.FindByName(s.SelectedInstance ?? "")?.DisplayName ?? _app.Instances.FindByName(s.SelectedInstance ?? "")?.Name ?? "未选择"}；" +
                $"游戏运行中：{(_app.Launch.IsRunning ? "是" : "否")}；当前模型提供方：{provider.Name}。";
            var turns = new List<AssistantService.ChatTurn> { new("system", system) };
            var history = session.Messages.TakeLast(14).ToList();
            foreach (var m in history)
            {
                if (m.Role == "user") turns.Add(new("user", m.Text));
                else if (m.Role == "assistant") turns.Add(new("assistant", m.Text));
                else if (m.Role == "action") turns.Add(new("assistant", "（本地动作结果）" + m.Text));
            }
            if (!turns.Any(t => t.Role == "user" && t.Content == text)) turns.Add(new("user", text));

            var reply = await _assistantLlm.ChatAsync(s, turns);
            store.Append(session, new AssistantMessage { Role = "assistant", Text = reply ?? "" }, save: true);
            return new { ok = true, reply = reply ?? "", handled = false, info = AssistantInfo() };
        }
        catch (Exception ex)
        {
            Log.Warn("Assistant", "对话失败：" + ex.Message);
            var msg = AssistantService.DescribeNetworkError(ex);
            try
            {
                if (session is not null)
                {
                    var store = new AssistantStore();
                    store.Load();
                    var s2 = store.Find(session.Id);
                    if (s2 is not null) store.Append(s2, new AssistantMessage { Role = "assistant", Text = "⚠ 请求没有成功：" + msg }, save: true);
                }
            }
            catch { }
            return new { ok = false, error = "对话失败：" + msg, info = AssistantInfo() };
        }
    }

    private async Task<object?> AssistantTestAsync()
    {
        var s = _app.Settings;
        if (!AssistantService.IsConfigured(s))
            return new { ok = false, message = "当前提供方（" + AssistantService.GetProvider(s.AssistantProvider).Name + "）没有配置好，不需要测试连接。" };
        var r = await _assistantLlm.TestAsync(s);
        return new { ok = r.Ok, message = r.Message, elapsedMs = (int)r.Elapsed.TotalMilliseconds };
    }

    private object AssistantClear()
    {
        try
        {
            var store = new AssistantStore();
            store.Load();
            var active = store.Find(store.ActiveId) ?? store.Sessions.FirstOrDefault();
            if (active is not null) { store.ClearMessages(active); store.Save(); }
        }
        catch (Exception ex) { Log.Warn("Assistant", "清空会话失败：" + ex.Message); }
        return AssistantInfo();
    }
}
