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
/// Breez Agent的新版界面桥接：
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
            if (session is null) session = store.Create("Breez Agent");
            store.Append(session, new AssistantMessage { Role = "user", Text = text }, save: true);

            // ⓪ 默认本地（无模型）模式：先回答「怎么用」类问题。AssistantActions 的帮助意图很宽（带「怎么」就命中），
            //    如果不先分流，「区块编辑怎么用」只会得到一句通用动作清单。带明确动作意图的仍然优先真实执行。
            var earlyProvider = AssistantService.GetProvider(s.AssistantProvider);
            if (earlyProvider.Key == "local")
            {
                var earlyFaq = AssistantLocalFaq(text);
                var actionIntent = System.Text.RegularExpressions.Regex.IsMatch(text,
                    @"检查|装个|安装|装一|补前置|补\s*fabric|启动游戏|结束游戏|停止游戏|关闭游戏|清理缓存|清理一下|删缓存|改成|设为|设置为|调到|改到|换成|推荐内存|该分多少|多少内存|换皮肤|打开日志|打开目录|打开数据目录|用这个皮肤");
                if (earlyFaq is not null && !actionIntent)
                {
                    store.Append(session, new AssistantMessage { Role = "assistant", Text = earlyFaq }, save: true);
                    return new { ok = true, reply = earlyFaq, handled = false, offline = true, info = AssistantInfo() };
                }
            }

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
                    // 没有任何模型也能回答：内置使用说明 / 排障问答（不联网，不编造执行结果）
                    var faq = AssistantLocalFaq(text);
                    if (faq is not null)
                    {
                        store.Append(session, new AssistantMessage { Role = "assistant", Text = faq }, save: true);
                        return new { ok = true, reply = faq, handled = false, offline = true, info = AssistantInfo() };
                    }
                    var miss = "这句没匹配到本地动作。本地指令模式不调用大模型，可以试试：\n" +
                               "· 补前置模组 / 补 Fabric API\n· 装个 sodium / 装个模组 sodium\n· 装个 1.21.4 fabric（装游戏版本）\n" +
                               "· 检查 Java\n· 该分多少内存\n· 启动游戏 / 结束游戏\n· 清理缓存\n· 打开目录 / 打开日志目录\n· 换皮肤\n\n" +
                               "想闲聊或问复杂问题：到「设置 → Breez Agent」填一个模型提供方的 API Key，或接入本地 Ollama / LM Studio。";
                    store.Append(session, new AssistantMessage { Role = "assistant", Text = miss }, save: true);
                    return new { ok = true, reply = miss, handled = false, info = AssistantInfo() };
                }
                var hint = $"当前模型提供方「{provider.Name}」还没有配置好（{provider.Hint}）。可以到「设置 → Breez Agent」填写 API Key / 接口地址，或换成本地指令模式 / Pollinations。";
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

    /// <summary>
    /// Breez Agent 的无模型回答（默认本地模式）：常见问题给准确的使用说明，不编造动作结果。
    /// 复杂 / 开放问题返回 null，由界面提示配置模型。
    /// </summary>
    private static string? AssistantLocalFaq(string text)
    {
        var t = text.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(w => t.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Has("你能做什么", "你会什么", "你有什么", "怎么用你", "帮助", "help"))
            return "我是 Breez Agent（本地模式，不需要模型也能用）。\n" +
                   "① 我能真的做事：补前置模组 / 补 Fabric API、装个 sodium、装个 1.21.4 fabric、检查 Java、推荐或修改内存、启动 / 结束游戏、清理缓存、打开目录、换皮肤。\n" +
                   "② 我能告诉你功能在哪：首页（最近游玩 / 固定世界 / 固定服务器实时在线 / 游戏日历）、实例库、安装版本（全新安装 / 导入已有）、资源下载（Modrinth / CurseForge / 投影蓝图）、种子地图（2D / 3D，选坐标按 V 飞过去）、区块编辑（筛选 / 修改字段 / 旋转镜像粘贴 / 叠加层）、投影预览、服务器与 RCON、联机、皮肤、文件编辑器、新闻、账号管理。\n" +
                   "③ 需要闲聊或复杂分析时，到「设置 → Breez Agent」填一个模型提供方 / API Key 或接本地 Ollama。";
        if (Has("种子地图", "seed map", "群系地图", "结构位置"))
            return "种子地图：顶部选版本 / 种子 / 缩放 / 中心坐标（留空可点「出生点」）。\n" +
                   "· 2D：滚轮以鼠标位置为中心缩放，点击居中；顶部一行是紧凑操作区，地图几乎铺满窗口。\n" +
                   "· 3D 漫游：地图上先选好坐标，按 V 直接进入该坐标的 3D 视图；WASD 移动、空格 / E 上升、Shift / Q 下降、滚轮调速、R 回视角、Esc 释放鼠标。\n" +
                   "· 3D 高度来自 cubiomes 地表密度噪声（近似真实地形，仍不是逐方块生成）。已加载存档的区域可以直接看真实方块 / 结构 / 矿石 / 箱子战利品统计。";
        if (Has("区块编辑", "区块", "筛选", "替换方块", "旋转", "镜像", "结构数据"))
            return "区块编辑（侧栏的图层图标，鼠标悬停可看到「区块编辑」）：左键点选 / 拖拽框选，右键菜单可重新生成、替换为空气、复制、剪切、粘贴、撤销。\n" +
                   "右侧工具：筛选区块（含方块 / 结构 / 群系 / 状态 / 栖息时间 / 实体数量 / 坐标范围 / 半径，AND 或 OR）、修改字段（替换方块、删除实体 / 方块实体 / 结构数据 / section、设置群系 / 状态 / 时间、强制混合等）、粘贴旋转 / 镜像、地图叠加层、选区 CSV 导出导入。\n" +
                   "每次写入前都会把受影响的 region 文件备份到存档 backups 目录，且可用「撤销」恢复。也可以直接「导入存档…」编辑不属于实例的任意 Java 存档。";
        if (Has("投影", "litematic", "schem", "蓝图"))
            return "投影 / 原理图预览：在「投影」页点「打开文件」选择 .litematic / .schem / .nbt / .schematic，或把文件直接拖进启动器窗口，会自动载入到 3D 预览（不会下载它，也不会调用其它启动器）。支持 WASD + 鼠标看视角、空格 / E 上升、Shift / Q 下降、滚轮调速、R 重置视角，也可以按 Y 层范围切片与查看材料统计。";
        if (Has("皮肤", "skin", "披风", "cape"))
            return "皮肤页：左侧是可拖拽旋转、滚轮缩放的 3D 角色预览（头 / 身体 / 四肢 + 第二层帽子与衣服），还能展开「原始贴图」。支持「导入皮肤 PNG…」「使用这个皮肤」「获取正版皮肤（输入正版游戏名从 Mojang 官方接口下载并加入列表）」「应用到当前账号」「生成离线皮肤资源包」「恢复默认」。离线皮肤写入 CustomSkinLoader 本地皮肤；正版账号进游戏后仍由微软 / Mojang 显示官方皮肤与披风。";
        if (Has("启动失败", "报错", "崩溃", "打不开", "闪退", "remap", "只读"))
            return "启动失败的排查顺序：\n" +
                   "① 看「实例库 → 实例详情 → 日志」或数据目录 logs 里的最后几行报错。\n" +
                   "② 说「检查 Java」——需要 Java 17+（新版本 1.21.x 常用 Java 21 或更高），我会扫描本机；缺了自己下载。\n" +
                   "③ Fabric / Quilt 首次启动 remap 只读报错：启动器会自动挂载随身兼容代理（fabric-remap-agent.jar），无需手动处理。\n" +
                   "④ 内存不够或实例目录不可写也会失败：可以说「该分多少内存」，或检查磁盘空间 / 安全软件拦截。\n" +
                   "把报错原文发给我（本地模式只能对照常见原因，接模型后可以逐行分析日志）。";
        if (Has("账号", "正版", "登录", "离线", "微软", "microsoft"))
            return "账号管理是独立页面（右上角账号胶囊或侧栏「账号管理」图标）：卡牌显示头像、名字、正版 / 离线属性；最近使用的排最上面，点击卡牌切换当前账号。\n" +
                   "可在该页「添加离线账号」或用微软设备码登录正版。微软登录需要可用的 Azure 客户端 ID（在「设置 → 账号与密钥」配置）；没有账号不影响单机离线游玩。";
        if (Has("新闻", "公告", "更新了", "版本"))
            return "新闻是独立页面（侧栏「新闻」图标）：最新版本亮点、使用提示与参考源码说明都在那里；顶部「GitHub Releases」可以打开正式发布页下载最新安装包。";
        if (Has("设置", "主题", "配色", "外观", "动效", "java", "内存"))
            return "设置页现在有：外观（主题 / 强调色 / 动效）、Java 与内存（合并为一组：本机检测 Java、下载 Java、最小 / 最大内存）、启动与安装、下载、账号与密钥、Breez Agent（模型提供方 / Key / 模型 / 接口地址 / 测试连接）、更新与关于。账号单独的「账号管理」页不放在设置里。";
        if (Has("区块级", "方块级", "3d", "真实高度", "高度", "漫游"))
            return "3D 漫游：种子地图的 3D 高度目前是 cubiomes 地表密度噪声近似（不是逐方块生成）。要查看真实方块级地形，最可靠的是读取已生成存档的 region 数据（区块编辑器 / 存档分析）。种子地图里右键框选一片区域（在已加载存档中）可查看真实规模、结构、矿石与箱子战利品统计；没有存档数据的纯种子区域只能给估算。";
        if (Has("内存", "分配", "卡顿", "fps"))
            return "说「该分多少内存」我会按模组数量与本机内存给出建议；说「把内存改成 4096」我直接改设置，下次启动生效。卡顿还可以检查：渲染距离（options.txt video settings）、关闭光影、确认使用的是独立显卡而非集显。";
        return null;
    }
}
