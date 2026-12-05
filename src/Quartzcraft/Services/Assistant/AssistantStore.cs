using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services.Assistant;

/// <summary>一条消息。Role：user / assistant / action（本地动作的结果）。</summary>
public sealed class AssistantMessage
{
    public string Role { get; set; } = "assistant";
    public string Text { get; set; } = "";
    public DateTime At { get; set; } = DateTime.Now;

    /// <summary>仅 action 消息有意义：动作是否真的执行成功（界面据此显示「已执行 / 未执行」）。</summary>
    public bool Executed { get; set; }

    /// <summary>只有本地动作消息才会带标记（纯问答不带）。</summary>
    public string? Badge { get; set; }
}

public sealed class AssistantSession
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "新会话";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
    public List<AssistantMessage> Messages { get; set; } = new();

    public bool IsEmpty => Messages.Count == 0;

    public string Preview
    {
        get
        {
            var last = Messages.LastOrDefault(m => m.Role != "action");
            var text = (last?.Text ?? "").Replace('\n', ' ').Trim();
            return text.Length <= 42 ? text : text[..41] + "…";
        }
    }
}

/// <summary>sessions.json 的根对象。</summary>
public sealed class AssistantSessionFile
{
    public int Version { get; set; } = 1;
    public string? ActiveId { get; set; }
    public List<AssistantSession> Sessions { get; set; } = new();
}

/// <summary>
/// 助手会话的持久化：数据目录 <c>assistant/sessions.json</c>。
/// 每次改动都整份落盘（会话很小，几十条消息），原子写由 <see cref="Json.Save{T}"/> 负责。
/// </summary>
public sealed class AssistantStore
{
    public static string DefaultPath => Path.Combine(Paths.DataDir, "assistant", "sessions.json");

    private readonly string _path;

    public AssistantSessionFile Data { get; private set; } = new();

    public IReadOnlyList<AssistantSession> Sessions => Data.Sessions;

    public string? ActiveId
    {
        get => Data.ActiveId;
        set => Data.ActiveId = value;
    }

    public AssistantStore(string? path = null)
    {
        _path = path ?? DefaultPath;
        Load();
    }

    public string FilePath => _path;

    public void Load()
    {
        Data = Json.Load<AssistantSessionFile>(_path) ?? new AssistantSessionFile();
        Data.Sessions ??= new List<AssistantSession>();
        foreach (var session in Data.Sessions)
        {
            session.Messages ??= new List<AssistantMessage>();
            if (string.IsNullOrWhiteSpace(session.Id)) session.Id = NewId();
        }
        if (Data.Sessions.Count == 0) MigrateLegacyChat();
    }

    public void Save() => Json.Save(_path, Data);

    public AssistantSession? Find(string? id) =>
        string.IsNullOrEmpty(id) ? null : Data.Sessions.FirstOrDefault(s => s.Id == id);

    public AssistantSession Create(string? title = null, bool save = true)
    {
        var session = new AssistantSession
        {
            Id = NewId(),
            Title = string.IsNullOrWhiteSpace(title) ? "新会话" : title!.Trim(),
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now,
        };
        Data.Sessions.Insert(0, session);
        Data.ActiveId = session.Id;
        if (save) Save();
        return session;
    }

    public bool Delete(string id)
    {
        var session = Find(id);
        if (session is null) return false;
        Data.Sessions.Remove(session);
        if (Data.ActiveId == id) Data.ActiveId = Data.Sessions.FirstOrDefault()?.Id;
        Save();
        return true;
    }

    public bool Rename(string id, string title)
    {
        var session = Find(id);
        if (session is null || string.IsNullOrWhiteSpace(title)) return false;
        session.Title = title.Trim();
        Save();
        return true;
    }

    /// <summary>追加一条消息并落盘。首条用户消息会顺手把「新会话」改成能认出来的标题。</summary>
    public void Append(AssistantSession session, AssistantMessage message, bool save = true)
    {
        session.Messages.Add(message);
        session.UpdatedAt = message.At;

        if (message.Role == "user" && (session.Title == "新会话" || string.IsNullOrWhiteSpace(session.Title)))
        {
            var t = message.Text.Replace('\n', ' ').Trim();
            session.Title = t.Length <= 18 ? t : t[..17] + "…";
        }

        // 会话太长的老消息挪走一部分，避免文件无限增长（界面只展示最近 200 条）
        if (session.Messages.Count > 400)
            session.Messages.RemoveRange(0, session.Messages.Count - 400);

        if (save) Save();
    }

    public void ClearMessages(AssistantSession session)
    {
        session.Messages.Clear();
        session.UpdatedAt = DateTime.Now;
        Save();
    }

    /// <summary>把旧版弹窗的单轮记录（assistant-chat.json）迁移成一个会话，只做一次。</summary>
    private void MigrateLegacyChat()
    {
        try
        {
            var legacy = Json.Load<AssistantChatStore>(Paths.AssistantChatFile);
            if (legacy is null || legacy.Messages.Count == 0) return;
            var session = new AssistantSession
            {
                Id = NewId(),
                Title = "之前的对话",
                CreatedAt = legacy.Messages[0].At,
                UpdatedAt = legacy.Messages[^1].At,
            };
            foreach (var entry in legacy.Messages)
                session.Messages.Add(new AssistantMessage
                {
                    Role = entry.Mine ? "user" : "assistant",
                    Text = entry.Text,
                    At = entry.At,
                });
            Data.Sessions.Add(session);
            Data.ActiveId = session.Id;
            Save();
            Log.Info("Assistant", $"已把旧聊天记录（{session.Messages.Count} 条）迁移到新会话存储");
        }
        catch (Exception ex)
        {
            Log.Warn("Assistant", "迁移旧聊天记录失败：" + ex.Message);
        }
    }

    private static string NewId() => DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
}
