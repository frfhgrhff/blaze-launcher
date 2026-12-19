using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Services.Assistant;

namespace Quartzcraft.WebShell;

/// <summary>Breeze 助手的新版界面桥接：复用 AssistantService（ChatAsync）与 AssistantStore（会话持久化）。</summary>
public sealed partial class WebBridge
{
    private readonly AssistantService _assistantLlm = new();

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
            baseUrl = AssistantService.ResolveBaseUrl(s),
            providers = AssistantService.Providers.Select(p => new { key = p.Key, name = p.Name, needsKey = p.NeedsKey, defaultModel = p.DefaultModel, hint = p.Hint }).ToArray(),
            apiKey = s.AssistantApiKey ?? "",
            customModel = s.AssistantModel ?? "",
            customBaseUrl = s.AssistantBaseUrl ?? "",
            sessionId,
            messages,
        };
    }

    private async Task<object?> AssistantSendAsync(JsonElement p)
    {
        var text = Str(p, "text").Trim();
        if (text.Length == 0) return new { ok = false, error = "请输入内容" };
        var s = _app.Settings;
        if (!AssistantService.IsConfigured(s))
            return new { ok = false, error = "当前模型提供方「" + AssistantService.GetProvider(s.AssistantProvider).Name + "」还没有配置好，请到「设置 → Breeze 助手」填写 API Key 或更换提供方", info = AssistantInfo() };
        try
        {
            var store = new AssistantStore();
            store.Load();
            var session = store.Find(store.ActiveId) ?? store.Sessions.FirstOrDefault();
            if (session is null) { session = store.Create("Breeze 助手"); }
            store.Append(session, new AssistantMessage { Role = "user", Text = text }, save: true);

            var provider = AssistantService.GetProvider(s.AssistantProvider);
            var system =
                "你是 Breeze Launcher（开源的 Minecraft Java 版启动器）内置的助手，名字叫 Breeze。" +
                "请用简洁、友好的中文回答，可以用 Markdown（粗体、列表、代码块）。" +
                "你了解启动器的功能：实例库、资源下载、种子地图、区块编辑、投影预览、皮肤、假人 BOT、下载任务、联机、设置。" +
                "不要编造已经执行过的操作。\n" +
                $"当前环境：数据目录 {Paths.DataDir}；实例数 {_app.Instances.Instances.Count}；当前模型提供方：{provider.Name}。";
            var turns = new List<AssistantService.ChatTurn> { new("system", system) };
            foreach (var m in session.Messages.TakeLast(14))
            {
                if (m.Role == "user") turns.Add(new("user", m.Text));
                else if (m.Role == "assistant") turns.Add(new("assistant", m.Text));
                else if (m.Role == "action") turns.Add(new("assistant", "（本地动作结果）" + m.Text));
            }
            if (!turns.Any(t => t.Role == "user" && t.Content == text)) turns.Add(new("user", text));

            var reply = await _assistantLlm.ChatAsync(s, turns);
            store.Append(session, new AssistantMessage { Role = "assistant", Text = reply ?? "" }, save: true);
            return new { ok = true, reply = reply ?? "", info = AssistantInfo() };
        }
        catch (Exception ex)
        {
            Log.Warn("Assistant", "对话失败：" + ex.Message);
            return new { ok = false, error = "对话失败：" + ex.Message, info = AssistantInfo() };
        }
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
