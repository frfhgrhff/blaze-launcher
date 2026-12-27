using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;
using Quartzcraft.Services.World;

namespace Quartzcraft.WebShell;

/// <summary>
/// WebView 桥接层（薄）。
///
/// 通信规则（固定）：
///   · JS → C#：前端调用 <c>invokeCSharpAction(JSON字符串)</c>（内部是 window.chrome.webview.postMessage），
///     消息统一为 <c>{ "action": "...", "payload": {...} }</c>（可带 id 用于回包）。
///     C# 在 WebMessageReceived 里解析 JSON 并按 action 分发。
///   · C# → JS：用 InvokeScript（CoreWebView2.ExecuteScriptAsync）调用
///     <c>window.__breezeResolve(id, result)</c> / <c>window.__breezeEvent(action, payload)</c>。
///
/// 这一层只做「读现有服务 → 序列化」和「把前端的操作转调现有服务」，
/// 不复制业务逻辑：真正的安装、下载、区块读写、种子算法都还是原来的 C# 服务。
/// </summary>
public sealed partial class WebBridge : IDisposable
{
    private readonly AppServices _app;
    private readonly WebShellWindow _window;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly Dictionary<string, Func<JsonElement, Task<object?>>> _handlers;
    private bool _scanned;

    public WebBridge(AppServices app, WebShellWindow window)
    {
        _app = app;
        _window = window;

        _handlers = new Dictionary<string, Func<JsonElement, Task<object?>>>(StringComparer.Ordinal)
        {
            // 应用 / 窗口
            ["app.info"] = async _ => { await EnsureScanAsync(); return AppInfo(); },
            ["app.openUrl"] = async p => { App.OpenUrl(Str(p, "url")); return new { ok = true }; },
            ["app.openFolder"] = async p => { OpenFolder(Str(p, "path")); return new { ok = true }; },
            ["app.openLegacy"] = async p => OpenLegacy(Str(p, "page")),
            ["win.minimize"] = async _ => { _window.WindowState = Avalonia.Controls.WindowState.Minimized; return new { ok = true }; },
            ["win.maximize"] = async _ => { _window.ToggleMaximize(); return new { ok = true }; },
            ["win.close"] = async _ => { _window.Close(); return new { ok = true }; },
            ["win.drag"] = async _ => { _window.DragWindow(); return new { ok = true }; },
            ["win.resize"] = async p => { _window.ResizeWindow(Str(p, "edge")); return new { ok = true }; },
            // 前端首帧就绪（已挂载、拿到首页数据、画出一帧）：通知窗口从透明变为显示；有 1.5 秒兜底，不调也不会卡住
            ["ui.ready"] = async _ => { _window.NotifyFrontendReady("ui.ready"); return new { ok = true }; },

            // 设置
            ["settings.get"] = async _ => SettingsInfo(),
            ["settings.update"] = async p => await UpdateSettingsAsync(p),

            // 账号
            ["accounts.list"] = async _ => AccountsInfo(),
            ["accounts.select"] = async p => { SelectAccount(Str(p, "id")); return AccountsInfo(); },
            ["accounts.remove"] = async p => { RemoveAccount(Str(p, "id")); return AccountsInfo(); },
            ["accounts.addOffline"] = async p => { AddOffline(Str(p, "name")); return AccountsInfo(); },
            ["auth.start"] = async _ => await StartMicrosoftLoginAsync(),
            ["auth.cancel"] = async _ => { CancelLogin(); return new { ok = true }; },

            // 实例
            ["instances.list"] = async _ => { await EnsureScanAsync(); return InstancesInfo(); },
            ["instances.select"] = async p => { SelectInstance(Str(p, "name")); return InstancesInfo(); },
            ["instances.detail"] = async p => await InstanceDetailAsync(Str(p, "name")),
            ["instances.launch"] = async p => await LaunchInstanceAsync(Str(p, "name"), Str(p, "world"), Str(p, "server")),
            ["instances.stop"] = async _ => { _app.Launch.StopGame(); return new { ok = true }; },
            ["instances.toggleMod"] = async p => ToggleMod(Str(p, "name"), Str(p, "file"), Bool(p, "enabled")),
            ["instances.refresh"] = async _ => { await _app.Instances.ScanAsync(); return InstancesInfo(); },
            ["instances.openFolder"] = async p => { OpenInstanceFolder(Str(p, "name"), Str(p, "sub")); return new { ok = true }; },

            // 首页
            ["home.overview"] = async _ => await HomeOverviewAsync(),

            // 世界 / 服务器
            ["worlds.list"] = async p => WorldsInfo(Str(p, "name")),
            ["servers.ping"] = async p => await ServerPingAsync(p),
            ["app.speedTest"] = async _ => await SpeedTestAsync(),
            ["app.cleanCache"] = async p => await CleanCacheAsync(p),
            ["app.checkUpdate"] = async _ => await CheckUpdateAsync(),
            ["app.openDir"] = async p => OpenAppDir(p),
            ["servers.saved"] = async p => SavedServersInfo(Str(p, "name")),
            ["servers.local"] = async p => LocalServersInfo(Str(p, "name")),

            // 种子地图
            ["seedmap.meta"] = async _ => SeedMapMeta(),
            ["seedmap.render"] = async p => await SeedMapRenderAsync(p),
            ["seedmap.textures"] = async p => await SeedMapTexturesAsync(p),
            ["seedmap.structureIcons"] = async p => await SeedMapStructureIconsAsync(p),

            // 区块编辑
            ["chunk.load"] = async p => await ChunkLoadAsync(p),
            ["chunk.op"] = async p => await ChunkOpAsync(p),
            ["chunk.undo"] = async p => await ChunkUndoAsync(p),
            ["chunk.clipboard"] = async _ => ChunkClipboardInfo(),
            ["chunk.import"] = async p => await ChunkImportAsync(p),
            ["chunk.imported"] = async _ => new { ok = true, worlds = ImportedWorldsInfo() },
            ["chunk.filter"] = async p => await ChunkFilterAsync(p),
            ["chunk.areaAnalyze"] = async p => await ChunkAreaAnalyzeAsync(p),
            ["chunk.transform"] = async p => await ChunkTransformAsync(p),
            ["chunk.selectionExport"] = async p => await ChunkSelectionExportAsync(p),
            ["chunk.selectionImport"] = async p => await ChunkSelectionImportAsync(p),

            // 下载 / 任务
            ["download.search"] = async p => await DownloadSearchAsync(p),
            ["download.install"] = async p => await DownloadInstallAsync(p),
            ["tasks.list"] = async _ => TasksInfo(),
            ["tasks.cancel"] = async p => { WithTask(Str(p, "id"), t => _app.Downloads.Cancel(t)); return TasksInfo(); },
            ["tasks.pause"] = async p => { WithTask(Str(p, "id"), t => _app.Downloads.Pause(t)); return TasksInfo(); },
            ["tasks.resume"] = async p => { WithTask(Str(p, "id"), t => _app.Downloads.Resume(t)); return TasksInfo(); },
            ["tasks.clearFinished"] = async _ => { _app.Downloads.ClearFinished(); return TasksInfo(); },
            ["tasks.cancelAll"] = async _ => { _app.Downloads.CancelAll(); return TasksInfo(); },

            // 安装版本
            ["install.catalog"] = async _ => await InstallCatalogAsync(),
            ["install.run"] = async p => await InstallRunAsync(p),
            ["install.import"] = async _ => await InstallImportAsync(),
            ["projection.pick"] = async _ => await ProjectionPickAsync(),
            ["projection.load"] = async p => await ProjectionLoadAsync(p),
            ["projection.loadBytes"] = async p => await ProjectionLoadBytesAsync(p),
            ["projection.files"] = async p => ProjectionFiles(p),
            ["projection.textures"] = async p => await ProjectionTexturesAsync(p),
            // 其它模块：网易服务器 / 基岩版 / 皮肤 / 联机
            ["netease.list"] = async _ => NetEaseList(),
            ["netease.add"] = async p => NetEaseAdd(p),
            ["netease.remove"] = async p => NetEaseRemove(p),
            ["netease.launch"] = async p => await NetEaseLaunchAsync(p),
            ["bedrock.list"] = async _ => await BedrockListAsync(),
            ["bedrock.launch"] = async p => await BedrockLaunchAsync(p),
            ["bedrock.convert"] = async p => await BedrockConvertAsync(p),
            ["skin.list"] = async _ => SkinList(),
            ["skin.preview"] = async p => SkinPreview(p),
            ["skin.set"] = async p => SkinSet(p),
            ["skin.setModel"] = async p => SkinSetModel(p),
            ["skin.reset"] = async _ => SkinReset(),
            ["skin.import"] = async _ => await SkinImportAsync(),
            ["skin.lookupMojang"] = async p => await SkinLookupMojangAsync(p),
            ["skin.applyAccount"] = async p => SkinApplyToAccount(p),
            ["skin.pack"] = async p => await SkinCreatePackAsync(p),
            ["skin.saveEdited"] = async p => SkinSaveEdited(p),
            ["link.status"] = async _ => await LinkStatusAsync(),
            ["link.action"] = async p => await LinkActionAsync(p),
            ["server.list"] = async _ => ServerList(),
            ["server.create"] = async p => await ServerCreateAsync(p),
            ["server.action"] = async p => await ServerActionAsync(p),
            ["server.properties.get"] = async p => ServerPropertiesGet(Str(p, "dir")),
            ["server.properties.save"] = async p => ServerPropertiesSave(p),
            ["bot.status"] = async _ => BotStatus(),
            ["bot.connect"] = async p => await BotConnectAsync(p),
            ["bot.command"] = async p => await BotCommandAsync(p),
            ["bot.disconnect"] = async _ => await BotDisconnectAsync(),
            ["editor.list"] = async p => EditorList(p),
            ["editor.read"] = async p => EditorRead(p),
            ["editor.save"] = async p => EditorSave(p),
            ["editor.projectPick"] = async p => await EditorProjectPickAsync(p),
            ["editor.build"] = async p => await EditorBuildAsync(p),
            ["assistant.info"] = async _ => AssistantInfo(),
            ["assistant.send"] = async p => await AssistantSendAsync(p),
            ["assistant.clear"] = async _ => AssistantClear(),
            ["assistant.test"] = async _ => await AssistantTestAsync(),
            ["java.list"] = async p => await JavaListAsync(p),
            ["java.install"] = async p => await JavaInstallAsync(p),
        };
    }

    // ================================================================ 消息入口

    /// <summary>
    /// 处理一条来自前端的 JSON 字符串，返回要 InvokeScript 的 JS 代码（回包）。
    /// 约定：请求 { id, action, payload }，回包 { id, ok, data | error }。
    /// </summary>
    public async Task<string?> HandleAsync(string rawJson)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(rawJson); }
        catch (Exception ex)
        {
            Log.Warn("WebBridge", "收到无法解析的 JSON：" + ex.Message);
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var action = Str(root, "action");
            var id = root.TryGetProperty("id", out var idEl) ? idEl : default;
            var payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;
            if (string.IsNullOrWhiteSpace(action)) return null;

            object? data = null;
            string? error = null;
            try
            {
                if (!_handlers.TryGetValue(action, out var handler))
                    error = "未知 action：" + action;
                else
                    data = await handler(payload);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log.Error("WebBridge", $"处理 {action} 失败：{ex.Message}");
            }

            if (id.ValueKind == JsonValueKind.Undefined)
            {
                // 没有 id 的请求（纯通知）：失败就写日志，成功不回包
                if (error is not null) Log.Warn("WebBridge", $"{action}：{error}");
                return null;
            }

            var idJson = id.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(id.GetString()) : id.GetRawText();
            string resultJson;
            try
            {
                resultJson = error is null
                    ? "{\"ok\":true,\"data\":" + JsonSerializer.Serialize(data, JsonOpts) + "}"
                    : "{\"ok\":false,\"error\":" + JsonSerializer.Serialize(error) + "}";
            }
            catch (Exception ex)
            {
                // 序列化失败也必须给前端回包，否则那个 Promise 要等到 120 秒超时才 reject
                Log.Error("WebBridge", $"序列化 {action} 的结果失败：{ex.Message}");
                resultJson = "{\"ok\":false,\"error\":" + JsonSerializer.Serialize("结果序列化失败：" + ex.Message) + "}";
            }
            return $"window.__breezeResolve && window.__breezeResolve({idJson},{resultJson});";
        }
    }

    /// <summary>窗口关闭时释放后台登录轮询用的 CTS。</summary>
    public void Dispose()
    {
        try { var cts = _loginCts; CancelLogin(); try { cts?.Dispose(); } catch { } } catch { }
        try
        {
            var rcon = _botRcon;
            _botRcon = null;
            if (rcon is not null)
            {
                // RconClient 的同步量只有 DisposeAsync 才释放：退出前尽量断开，不阻塞关闭流程
                _ = rcon.DisposeAsync().AsTask().ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
            }
        }
        catch { }
        try { DisposeJavaChunkSessions(); } catch { }   // 结束区块编辑的 Java 会话进程
    }
    // ================================================================ 小工具

    private static string Str(JsonElement e, string name, string fallback = "")
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? fallback : fallback;

    private static bool Bool(JsonElement e, string name, bool fallback = false)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : fallback;

    private static int Int(JsonElement e, string name, int fallback = 0)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
           v.TryGetInt32(out var n) ? n : fallback;

    private static long Long(JsonElement e, string name, long fallback = 0)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
           v.TryGetInt64(out var n) ? n : fallback;

    private static double Dbl(JsonElement e, string name, double fallback = 0)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
           v.TryGetDouble(out var n) ? n : fallback;

    private async Task EnsureScanAsync()
    {
        if (_scanned) return;
        _scanned = true;
        try
        {
            await _app.Instances.ScanAsync();
            try { _app.Servers.Discover(); } catch { }
        }
        catch (Exception ex) { Log.Warn("WebBridge", "扫描实例失败：" + ex.Message); }
    }

    /// <summary>旧版界面里还有、WebView 前端尚未迁移的模块（皮肤/服务器/联机/BOT/编辑器/助手/基岩版/网易）。</summary>
    private static readonly Dictionary<string, int> LegacyPages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["home"] = 0,
        ["skin"] = 7,
        ["server"] = 8,
        ["link"] = 9,
        ["bot"] = 10,
        ["settings"] = 11,
        ["editor"] = 13,
        ["assistant"] = 14,
        ["bedrock"] = 15,
        ["netease"] = 16,
    };

    /// <summary>用旧的 Avalonia 界面打开指定模块（QC_LEGACY_UI=1 + QC_PAGE=序号），不动任何后端逻辑。</summary>
    private static object OpenLegacy(string page)
    {
        if (string.IsNullOrWhiteSpace(page) || !LegacyPages.TryGetValue(page, out var idx))
            return new { ok = false, error = "未知的旧界面页面：" + page };
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return new { ok = false, error = "找不到程序路径" };
            var psi = new System.Diagnostics.ProcessStartInfo(exe, "--legacy-ui")
            {
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            psi.Environment["QC_LEGACY_UI"] = "1";
            psi.Environment["QC_PAGE"] = idx.ToString();
            System.Diagnostics.Process.Start(psi);
            return new { ok = true };
        }
        catch (Exception ex)
        {
            Log.Warn("WebBridge", "打开旧界面失败：" + ex.Message);
            return new { ok = false, error = ex.Message };
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Directory.Exists(path)) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
        }
        catch { }
    }

    // ================================================================ 应用信息

    private object AppInfo()
    {
        var asm = typeof(WebBridge).Assembly;
        var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? asm.GetName().Version?.ToString() ?? "?";
        var i = version.IndexOf('+');
        if (i > 0) version = version[..i];

        return new
        {
            product = "Breeze Launcher",
            version,
            theme = NormalizeTheme(_app.Settings.Theme),
            accent = _app.Settings.AccentColor,
            animations = _app.Settings.Animations,
            showSidebarLabels = _app.Settings.ShowSidebarLabels,
            language = _app.Settings.Language,
            selectedInstance = _app.Settings.SelectedInstance,
            dataDir = Paths.DataDir,
            gameDirs = _app.Settings.GameDirs,
            running = _app.Launch.IsRunning,
            runningInstance = _app.Launch.Active?.Instance?.Name,
            hasCurseForgeKey = CurseForgeService.HasKey,
            microsoftClientId = _app.Accounts.MicrosoftClientId,
            accounts = AccountsInfo(),
            instances = InstancesInfo(),
        };
    }

    private static string NormalizeTheme(string? theme)
    {
        // 默认浅色：以前默认 dark，现在界面默认浅色（设置里选过 dark 的仍然尊重）。
        var t = (theme ?? "").Trim().ToLowerInvariant();
        return t is "dark" or "light" or "system" ? t : "light";
    }

    // ================================================================ 设置

    private object SettingsInfo() => new
    {
        theme = NormalizeTheme(_app.Settings.Theme),
        accentColor = _app.Settings.AccentColor,
        animations = _app.Settings.Animations,
        showSidebarLabels = _app.Settings.ShowSidebarLabels,
        language = _app.Settings.Language,
        selectedInstance = _app.Settings.SelectedInstance,
        downloadSource = _app.Settings.DownloadSource,
        downloadThreads = _app.Settings.DownloadThreads,
        enableSpeedLimit = _app.Settings.EnableSpeedLimit,
        speedLimitMb = _app.Settings.SpeedLimitMb,
        maxMemoryMb = _app.Settings.MaxMemoryMb,
        minMemoryMb = _app.Settings.MinMemoryMb,
        jvmArgs = _app.Settings.JvmArgs,
        gameArgs = _app.Settings.GameArgs,
        fullscreen = _app.Settings.Fullscreen,
        showGameConsole = _app.Settings.ShowGameConsole,
        checkGameFile = _app.Settings.CheckGameFile,
        autoVerifyFiles = _app.Settings.AutoVerifyFiles,
        curseForgeApiKey = _app.Settings.CurseForgeApiKey ?? "",
        microsoftClientId = _app.Accounts.MicrosoftClientId,
        showAccountRail = _app.Settings.ShowAccountRail,
        customJavaPath = _app.Settings.CustomJavaPath ?? "",
        autoJava = _app.Settings.AutoJava,
        autoCheckJava = _app.Settings.AutoCheckJava,
        smartMemory = _app.Settings.SmartMemory,
        notifyUpdate = _app.Settings.NotifyUpdate,
        autoUpdate = _app.Settings.AutoUpdate,
        autoUpdateResources = _app.Settings.AutoUpdateResources,
        uiScale = _app.Settings.UiScale,
        terracottaVersion = _app.Settings.TerracottaVersion,
        backgroundPath = _app.Settings.BackgroundPath ?? "",
        backgroundBlur = _app.Settings.BackgroundBlur,
        backgroundDim = _app.Settings.BackgroundDim,
        panelOpacity = _app.Settings.PanelOpacity,
        acrylicBlur = _app.Settings.AcrylicBlur,
        dynamicWallpaper = _app.Settings.DynamicWallpaper,
        customUpdateSource = _app.Settings.CustomUpdateSource,
        gameDirs = _app.Settings.GameDirs,
        // Breez Agent设置：设置页的输入框要用它们回显；之前漏了这四项，界面会把未初始化当成空、保存时又可能清掉已存的 Key
        assistantProvider = string.IsNullOrWhiteSpace(_app.Settings.AssistantProvider) ? "local" : _app.Settings.AssistantProvider,
        assistantApiKey = _app.Settings.AssistantApiKey ?? "",
        assistantModel = _app.Settings.AssistantModel ?? "",
        assistantBaseUrl = _app.Settings.AssistantBaseUrl ?? "",
    };

    private async Task<object?> UpdateSettingsAsync(JsonElement payload)
    {
        var s = _app.Settings;
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in payload.EnumerateObject())
            {
                try
                {
                    switch (prop.Name)
                    {
                        case "theme": s.Theme = NormalizeTheme(prop.Value.GetString()); break;
                        case "accentColor": s.AccentColor = prop.Value.GetString() ?? s.AccentColor; break;
                        case "animations": s.Animations = prop.Value.GetBoolean(); break;
                        case "showSidebarLabels": s.ShowSidebarLabels = prop.Value.GetBoolean(); break;
                        case "language": s.Language = prop.Value.GetString() ?? s.Language; break;
                        case "selectedInstance": s.SelectedInstance = prop.Value.GetString(); break;
                        case "downloadSource": s.DownloadSource = prop.Value.GetString() ?? s.DownloadSource; break;
                        case "downloadThreads": s.DownloadThreads = Math.Clamp(prop.Value.GetInt32(), 1, 256); break;
                        case "enableSpeedLimit": s.EnableSpeedLimit = prop.Value.GetBoolean(); break;
                        case "speedLimitMb": s.SpeedLimitMb = Math.Max(0, prop.Value.GetDouble()); break;
                        case "maxMemoryMb": s.MaxMemoryMb = Math.Max(256, prop.Value.GetInt32()); break;
                        case "minMemoryMb": s.MinMemoryMb = Math.Max(128, prop.Value.GetInt32()); break;
                        case "jvmArgs": s.JvmArgs = prop.Value.GetString() ?? s.JvmArgs; break;
                        case "gameArgs": s.GameArgs = prop.Value.GetString() ?? s.GameArgs; break;
                        case "fullscreen": s.Fullscreen = prop.Value.GetBoolean(); break;
                        case "showGameConsole": s.ShowGameConsole = prop.Value.GetBoolean(); break;
                        case "checkGameFile": s.CheckGameFile = prop.Value.GetBoolean(); break;
                        case "autoVerifyFiles": s.AutoVerifyFiles = prop.Value.GetBoolean(); break;
                        case "curseForgeApiKey": s.CurseForgeApiKey = prop.Value.GetString(); break;
                        case "microsoftClientId": s.MicrosoftClientId = prop.Value.GetString() ?? ""; break;
                        case "showAccountRail": s.ShowAccountRail = prop.Value.GetBoolean(); break;
                        case "customJavaPath": s.CustomJavaPath = string.IsNullOrWhiteSpace(prop.Value.GetString()) ? null : prop.Value.GetString()!.Trim(); s.AutoJava = string.IsNullOrWhiteSpace(s.CustomJavaPath); break;
                        case "autoJava": s.AutoJava = prop.Value.GetBoolean(); break;
                        case "autoCheckJava": s.AutoCheckJava = prop.Value.GetBoolean(); break;
                        case "smartMemory": s.SmartMemory = prop.Value.GetBoolean(); break;
                        case "notifyUpdate": s.NotifyUpdate = prop.Value.GetBoolean(); break;
                        case "autoUpdate": s.AutoUpdate = prop.Value.GetBoolean(); break;
                        case "autoUpdateResources": s.AutoUpdateResources = prop.Value.GetBoolean(); break;
                        case "uiScale": s.UiScale = Math.Clamp(prop.Value.GetDouble(), 0.8, 1.4); break;
                        case "backgroundPath": s.BackgroundPath = string.IsNullOrWhiteSpace(prop.Value.GetString()) ? null : prop.Value.GetString(); break;
                        case "backgroundBlur": s.BackgroundBlur = Math.Clamp(prop.Value.GetDouble(), 0, 60); break;
                        case "backgroundDim": s.BackgroundDim = Math.Clamp(prop.Value.GetDouble(), 0, 0.85); break;
                        case "panelOpacity": s.PanelOpacity = Math.Clamp(prop.Value.GetDouble(), 0.15, 1); break;
                        case "acrylicBlur": s.AcrylicBlur = prop.Value.GetBoolean(); break;
                        case "dynamicWallpaper": s.DynamicWallpaper = prop.Value.GetBoolean(); break;
                        case "gameDirs":
                            if (prop.Value.ValueKind == JsonValueKind.Array)
                            {
                                var dirs = new List<string>();
                                foreach (var d in prop.Value.EnumerateArray()) { var v = d.GetString(); if (!string.IsNullOrWhiteSpace(v) && !dirs.Contains(v!, StringComparer.OrdinalIgnoreCase)) dirs.Add(v!); }
                                if (dirs.Count > 0) { s.GameDirs = dirs; _scanned = false; }
                            }
                            break;
                        case "customUpdateSource": s.CustomUpdateSource = prop.Value.GetString() ?? ""; break;
                        case "assistantProvider": s.AssistantProvider = prop.Value.GetString() ?? s.AssistantProvider; break;
                        case "assistantApiKey": s.AssistantApiKey = prop.Value.GetString(); break;
                        case "assistantModel": s.AssistantModel = prop.Value.GetString(); break;
                        case "assistantBaseUrl": s.AssistantBaseUrl = prop.Value.GetString(); break;
                    }
                }
                catch (Exception ex) { Log.Warn("WebBridge", $"设置 {prop.Name} 失败：{ex.Message}"); }
            }
        }

        try { s.Save(); } catch (Exception ex) { Log.Warn("WebBridge", "保存设置失败：" + ex.Message); }

        // 把主题同步到 Avalonia 侧（窗口底色、旧界面共用同一份设置）。
        try { _app.Theme.Apply(); } catch { }
        await Task.CompletedTask;
        return new { settings = SettingsInfo(), info = AppInfo() };
    }

    // ================================================================ 账号

    private object AccountsInfo()
    {
        var store = _app.Accounts.Store;
        var list = store.Snapshot();
        var current = _app.Accounts.Current;
        return new
        {
            currentId = current?.Id,
            accounts = list.Select(a => new
            {
                id = a.Id,
                name = a.Name,
                uuid = a.Uuid,
                type = a.Type.ToString().ToLowerInvariant(),
                typeName = a.TypeName,
                isExpired = a.IsExpired,
                hasSkin = a.HasSkin,
                skinUrl = a.SkinUrl,
                skinModel = a.SkinModel,
                capeUrl = a.CapeUrl,
                lastUsedAt = a.LastUsedAt,
            }).ToList(),
            microsoftClientId = _app.Accounts.MicrosoftClientId,
        };
    }

    private void SelectAccount(string id)
    {
        var a = _app.Accounts.Store.FindById(id);
        if (a is not null) { _app.Accounts.Select(a); _app.Accounts.Save(); }
    }

    private void RemoveAccount(string id)
    {
        var a = _app.Accounts.Store.FindById(id);
        if (a is not null) { _app.Accounts.Remove(a); _app.Accounts.Save(); }
    }

    private void AddOffline(string name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0 || n.Length > 16) throw new InvalidOperationException("名字需要 1~16 个字符");
        _app.Accounts.AddOffline(n);
        _app.Accounts.Save();
    }

    private CancellationTokenSource? _loginCts;
    private string? _loginState;

    private async Task<object?> StartMicrosoftLoginAsync()
    {
        var clientId = _app.Accounts.MicrosoftClientId;
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("尚未配置微软应用客户端 ID。请在设置 → 账号里填写 Azure 应用客户端 ID。");
        if (_loginState is "waiting") throw new InvalidOperationException("正在等待上一步的登录完成");

        CancelLogin();
        var cts = new CancellationTokenSource();
        _loginCts = cts;
        _loginState = "starting";
        // 先取出 token：CancelLogin / 超时会释放 CTS，后台任务不能再访问 cts.Token（会抛 ObjectDisposedException）
        var token = cts.Token;

        AccountService.DeviceCodeInfo? info;
        try
        {
            info = await _app.Accounts.StartMicrosoftLoginAsync(clientId, token);
            if (info is null) throw new InvalidOperationException("获取设备码失败");
        }
        catch
        {
            if (ReferenceEquals(_loginCts, cts)) { _loginCts = null; _loginState = null; }
            try { cts.Dispose(); } catch { }
            throw;
        }
        _loginState = "waiting";

        // 后台轮询，不阻塞前端；结果通过事件推送。
        _ = Task.Run(async () =>
        {
            try
            {
                var account = await _app.Accounts.PollMicrosoftLoginAsync(clientId, info, token);
                _loginState = account is null ? "expired" : "done";
                if (account is not null)
                {
                    _app.Accounts.Save();
                    _window.PushEvent("auth.done", AccountsInfo());
                }
                else
                {
                    _window.PushEvent("auth.failed", new { error = "设备码已过期，请重新发起登录" });
                }
            }
            catch (OperationCanceledException)
            {
                _loginState = "cancelled";
            }
            catch (Exception ex)
            {
                _loginState = "failed";
                _window.PushEvent("auth.failed", new { error = ex.Message });
            }
            finally
            {
                try { cts.Dispose(); } catch { }
                if (ReferenceEquals(_loginCts, cts)) _loginCts = null;
            }
        });

        return new
        {
            userCode = info.UserCode,
            verificationUri = info.VerificationUri,
            expiresInSeconds = info.ExpiresInSeconds,
            intervalSeconds = info.IntervalSeconds,
        };
    }

    private void CancelLogin()
    {
        // 只发取消信号并摘掉引用；CTS 由轮询任务的 finally（或获取设备码失败时的 catch）统一释放，
        // 避免后台任务在 Dispose 之后访问 cts.Token。
        try { _loginCts?.Cancel(); } catch { }
        _loginCts = null;
        _loginState = null;
    }

    // ================================================================ 实例

    private object InstancesInfo()
    {
        var selected = _app.Settings.SelectedInstance;
        var list = _app.Instances.Instances.Select(i => new
        {
            name = i.Name,
            displayName = i.DisplayName ?? i.Name,
            versionId = i.VersionId,
            type = i.Type,
            loaders = i.Loaders,
            gameDir = i.GameDir,
            isExternal = i.IsExternal,
            lastModified = i.LastModified,
            sizeBytes = i.SizeBytes,
            running = _app.Launch.IsRunningInstance(i),
            selected = string.Equals(i.Name, selected, StringComparison.OrdinalIgnoreCase),
            contentRoot = i.ContentRoot,
        }).ToList();
        return new
        {
            selected,
            selectedInstance = selected is null ? null : _app.Instances.FindByName(selected),
            instances = list,
            running = _app.Launch.IsRunning,
        };
    }

    private void SelectInstance(string name)
    {
        var i = _app.Instances.FindByName(name) ?? _app.Instances.Instances.FirstOrDefault(x => x.Name == name);
        if (i is null) return;
        _app.Settings.SelectedInstance = i.Name;
        try { _app.Settings.Save(); } catch { }
    }

    private McInstance RequireInstance(string name)
    {
        var i = _app.Instances.FindByName(name);
        if (i is null) throw new InvalidOperationException("找不到实例：" + name);
        return i;
    }

    private object ToggleMod(string instanceName, string file, bool enabled)
    {
        var instance = RequireInstance(instanceName);
        // 只允许改 mods 目录下的 .jar / .jar.disabled 文件名本身，拒绝路径分隔符与 ..
        var name = System.IO.Path.GetFileName(file ?? "");
        if (string.IsNullOrWhiteSpace(name) || !string.Equals(name, file, StringComparison.Ordinal))
            throw new InvalidOperationException("无效的模组文件名");
        // 前端列表里给的是磁盘上的真实文件名：禁用的模组以 .jar.disabled 结尾。
        // 统一还原成「启用时的名字」，否则把已禁用的模组重新启用会去找 xxx.jar.disabled.disabled。
        if (name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
            name = name[..^".disabled".Length];
        if (!name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不是模组文件（.jar）");
        var dir = System.IO.Path.Combine(instance.ContentRoot, "mods");
        var path = System.IO.Path.Combine(dir, name);
        var disabled = path + ".disabled";
        if (enabled)
        {
            if (!System.IO.File.Exists(disabled)) throw new InvalidOperationException("文件不存在：" + disabled);
            if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
            System.IO.File.Move(disabled, path);
        }
        else
        {
            if (!System.IO.File.Exists(path)) throw new InvalidOperationException("文件不存在：" + path);
            System.IO.File.Move(path, disabled, overwrite: true);
        }
        return InstanceDetail(instance);
    }

    private void OpenInstanceFolder(string name, string sub)
    {
        var instance = RequireInstance(name);
        var dir = string.IsNullOrWhiteSpace(sub) ? instance.ContentRoot : System.IO.Path.Combine(instance.ContentRoot, sub);
        if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
        OpenFolder(dir);
    }

    private async Task<object?> InstanceDetailAsync(string name)
    {
        await EnsureScanAsync();
        var instance = RequireInstance(name);
        await Task.CompletedTask;
        return InstanceDetail(instance);
    }

    private object InstanceDetail(McInstance i)
    {
        var mods = ListMods(i);
        var worlds = SafeWorlds(i);
        var servers = SafeSavedServers(i);
        var local = SafeLocalServers(i);
        return new
        {
            name = i.Name,
            displayName = i.DisplayName ?? i.Name,
            versionId = i.VersionId,
            type = i.Type,
            loaders = i.Loaders,
            gameDir = i.GameDir,
            contentRoot = i.ContentRoot,
            isExternal = i.IsExternal,
            lastModified = i.LastModified,
            releaseTime = i.ReleaseTime,
            sizeBytes = i.SizeBytes,
            description = i.Description,
            memoryMb = i.MemoryMb,
            running = _app.Launch.IsRunningInstance(i),
            mods,
            worlds,
            savedServers = servers,
            localServers = local,
            resourcePacks = ListFiles(i, "resourcepacks", new[] { ".zip", ".zip.disabled" }),
            shaderPacks = ListFiles(i, "shaderpacks", new[] { ".zip", ".zip.disabled" }),
            screenshotCount = CountFiles(i, "screenshots", new[] { ".png" }),
            // 「原理图」页签：实例目录下 schematics 文件夹里的投影 / 原理图（可直接在 3D 预览中打开）
            schematics = ListFiles(i, "schematics", new[] { ".litematic", ".schem", ".schematic", ".nbt" }),
        };
    }

    /// <summary>
    /// 模组列表 = 文件信息 + Rust 原生核心解析出的 mod 元数据（Fabric / Quilt / Forge / NeoForge / 旧版 mcmod.info）。
    /// 未识别的 jar 仍列出文件名；Rust 不可用时返回空元数据（与旧版行为一致）。
    /// </summary>
    private List<object> ListMods(McInstance i)
    {
        var list = new List<object>();
        try
        {
            var dir = System.IO.Path.Combine(i.ContentRoot, "mods");
            if (!System.IO.Directory.Exists(dir)) return list;
            var meta = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            var engine = "";
            if (BreezeCore.TryScanMods(dir) is { } native && native.TryGetProperty("ok", out var nok) && nok.ValueKind == JsonValueKind.True &&
                native.TryGetProperty("mods", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                engine = BreezeCore.Version;
                foreach (var m in arr.EnumerateArray())
                    if (m.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String) meta[f.GetString()!] = m.Clone();
            }
            string S(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            foreach (var f in new System.IO.DirectoryInfo(dir).EnumerateFiles().OrderBy(f => f.Name))
            {
                var n = f.Name.ToLowerInvariant();
                if (!(n.EndsWith(".jar") || n.EndsWith(".jar.disabled"))) continue;
                var disabled = n.EndsWith(".disabled");
                if (meta.TryGetValue(f.Name, out var m) && m.TryGetProperty("hasMeta", out var hm) && hm.ValueKind == JsonValueKind.True)
                {
                    var authors = new List<string>();
                    if (m.TryGetProperty("authors", out var aa) && aa.ValueKind == JsonValueKind.Array)
                        foreach (var a in aa.EnumerateArray()) if (a.ValueKind == JsonValueKind.String) authors.Add(a.GetString()!);
                    var deps = new List<object>();
                    if (m.TryGetProperty("dependencies", out var dd) && dd.ValueKind == JsonValueKind.Array)
                        foreach (var d in dd.EnumerateArray())
                            deps.Add(new { id = S(d, "id"), versionRange = S(d, "versionRange"), mandatory = d.TryGetProperty("mandatory", out var mm) && mm.ValueKind == JsonValueKind.True });
                    var provides = new List<string>();
                    if (m.TryGetProperty("provides", out var pp) && pp.ValueKind == JsonValueKind.Array)
                        foreach (var pv in pp.EnumerateArray()) if (pv.ValueKind == JsonValueKind.String) provides.Add(pv.GetString()!);
                    list.Add(new
                    {
                        file = f.Name, size = f.Length, modified = f.LastWriteTime, enabled = !disabled,
                        hasMeta = true, id = S(m, "id"), name = S(m, "name"), version = S(m, "version"), loader = S(m, "loader"),
                        description = S(m, "description"), authors = authors.ToArray(), dependencies = deps.ToArray(), provides = provides.ToArray(), engine,
                    });
                }
                else
                {
                    list.Add(new
                    {
                        file = f.Name, size = f.Length, modified = f.LastWriteTime, enabled = !disabled,
                        hasMeta = false, id = "", name = "", version = "", loader = "", description = "",
                        authors = Array.Empty<string>(), dependencies = Array.Empty<object>(), provides = Array.Empty<string>(), engine = "",
                    });
                }
            }
        }
        catch (Exception ex) { Log.Warn("WebBridge", "扫描模组元数据失败：" + ex.Message); }
        return list;
    }

    private static List<object> ListFiles(McInstance i, string sub, string[] exts)
    {
        var list = new List<object>();
        try
        {
            var dir = System.IO.Path.Combine(i.ContentRoot, sub);
            if (!System.IO.Directory.Exists(dir)) return list;
            foreach (var f in new System.IO.DirectoryInfo(dir).EnumerateFiles().OrderBy(f => f.Name))
            {
                var n = f.Name.ToLowerInvariant();
                if (!exts.Any(e => n.EndsWith(e))) continue;
                var disabled = n.EndsWith(".disabled");
                list.Add(new
                {
                    file = f.Name,
                    size = f.Length,
                    modified = f.LastWriteTime,
                    enabled = !disabled,
                });
            }
        }
        catch { }
        return list;
    }

    private static int CountFiles(McInstance i, string sub, string[] exts)
    {
        try
        {
            var dir = System.IO.Path.Combine(i.ContentRoot, sub);
            if (!System.IO.Directory.Exists(dir)) return 0;
            return System.IO.Directory.EnumerateFiles(dir).Count(f => exts.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase)));
        }
        catch { return 0; }
    }

    private List<object> SafeWorlds(McInstance i)
    {
        try
        {
            return _app.Worlds.Scan(i).Select(w => (object)new
            {
                folder = w.Folder,
                name = w.Name,
                path = w.Path,
                version = w.Version,
                gameMode = w.GameMode,
                difficulty = w.Difficulty,
                seed = w.Seed,
                lastPlayed = w.LastPlayed,
                sizeBytes = w.SizeBytes,
                hardcore = w.Hardcore,
            }).ToList();
        }
        catch { return new List<object>(); }
    }

    private List<object> SafeSavedServers(McInstance i)
    {
        try
        {
            return ServerListReader.Read(i).Select(s => (object)new
            {
                name = s.Name,
                ip = s.Ip,
                icon = s.Icon,
                acceptTextures = s.AcceptTextures,
            }).ToList();
        }
        catch { return new List<object>(); }
    }

    private List<object> SafeLocalServers(McInstance i)
    {
        try
        {
            return _app.Servers.Store.Servers
                .Where(s => s.Instance == i.Name && s.GameDir == i.GameDir)
                .Select(s => (object)new
                {
                    dir = s.Dir,
                    type = s.Type,
                    mcVersion = s.McVersion,
                    port = s.Port,
                    running = _app.Servers.IsRunning(s),
                }).ToList();
        }
        catch { return new List<object>(); }
    }

    private async Task<object?> LaunchInstanceAsync(string name, string world, string server)
    {
        var instance = RequireInstance(name);
        if (_app.Launch.IsRunning)
            return new { ok = false, error = "已有游戏在运行，请先结束它" };

        var options = new LaunchOptions
        {
            QuickPlayWorld = string.IsNullOrWhiteSpace(world) ? null : world,
            ServerAddress = string.IsNullOrWhiteSpace(server) ? null : server,
        };
        var result = await _app.Launch.LaunchAsync(instance, options);
        return new
        {
            ok = result.Success,
            error = result.Error,
            warnings = result.Warnings,
            instance = name,
        };
    }

    // ================================================================ 首页 / 世界 / 服务器

    private async Task<object?> HomeOverviewAsync()
    {
        await EnsureScanAsync();
        var instances = _app.Instances.Instances;
        var selected = instances.FirstOrDefault(i => i.Name == _app.Settings.SelectedInstance) ?? instances.FirstOrDefault();
        var worlds = selected is null ? new List<object>() : SafeWorlds(selected);
        var servers = SafeSavedServers(selected!).Take(8).ToList();
        var local = SafeLocalServers(selected!);
        var accounts = AccountsInfo();
        return new
        {
            accounts,
            selectedInstance = selected is null ? null : new
            {
                name = selected.Name,
                displayName = selected.DisplayName ?? selected.Name,
                versionId = selected.VersionId,
                loaders = selected.Loaders,
                running = _app.Launch.IsRunningInstance(selected),
            },
            selectedInstanceName = selected?.Name,
            instances = instances.Select(i => new
            {
                name = i.Name,
                displayName = i.DisplayName ?? i.Name,
                versionId = i.VersionId,
                loaders = i.Loaders,
                running = _app.Launch.IsRunningInstance(i),
                lastModified = i.LastModified,
            }).OrderByDescending(x => x.lastModified).Take(6).ToList(),
            worlds = worlds.Take(6).ToList(),
            servers,
            localServers = local,
            running = _app.Launch.IsRunning,
            plays = _app.Plays is null ? null : SafePlays(),
            // 首页新布局需要的数据：全部实例里最近的世界 / 保存的服务器、游戏日历（真实 PlayLog 记录）
            allWorlds = instances.SelectMany(inst =>
            {
                try
                {
                    return _app.Worlds.Scan(inst).Select(w => (object)new
                    {
                        instance = inst.Name,
                        instanceDisplay = inst.DisplayName ?? inst.Name,
                        folder = w.Folder,
                        name = w.Name,
                        gameMode = w.GameMode,
                        difficulty = w.Difficulty,
                        version = w.Version,
                        lastPlayed = w.LastPlayed,
                        sizeBytes = w.SizeBytes,
                        icon = SafeWorldIcon(inst, w),
                    });
                }
                catch { return Enumerable.Empty<object>(); }
            }).OrderByDescending(x => ((dynamic)x).lastPlayed ?? DateTime.MinValue).Take(24).ToList(),
            savedServersAll = instances.SelectMany(inst =>
            {
                try
                {
                    return _app.Worlds is null ? Enumerable.Empty<object>() : ServerListReader.Read(inst).Select(s => (object)new
                    {
                        instance = inst.Name,
                        instanceDisplay = inst.DisplayName ?? inst.Name,
                        name = s.Name,
                        ip = s.Ip,
                        icon = s.Icon,
                    });
                }
                catch { return Enumerable.Empty<object>(); }
            }).Take(32).ToList(),
            playDays = _app.Plays is null ? new Dictionary<string, int>() : _app.Plays.Days,
            playSessions = _app.Plays is null ? Array.Empty<object>() : _app.Plays.Sessions.Take(200).ToArray(),
            today = DateTime.Today.ToString("yyyy-MM-dd"),
        };
    }

    private async Task<object?> JavaListAsync(JsonElement p)
    {
        try
        {
            var list = await _app.Java.DiscoverAsync(Bool(p, "force"));
            return new
            {
                ok = true,
                count = list.Count,
                customJavaPath = _app.Settings.CustomJavaPath ?? "",
                autoJava = _app.Settings.AutoJava,
                javas = list.Select(j => new { path = j.Path, version = j.Version, major = j.Major, vendor = j.Vendor, arch = j.Arch, is64Bit = j.Is64Bit }).ToArray(),
            };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message, javas = Array.Empty<object>() }; }
    }

    private async Task<object?> JavaInstallAsync(JsonElement p)
    {
        var major = Math.Clamp(Int(p, "major", 21), 8, 25);
        try
        {
            var existing = JavaInstaller.Existing(major);
            if (!string.IsNullOrWhiteSpace(existing)) return new { ok = true, message = $"Java {major} 已存在：{existing}", path = existing };
            var path = await JavaInstaller.InstallAsync(major, msg => _window.PushEvent("java.log", new { message = msg }));
            if (string.IsNullOrWhiteSpace(path)) return new { ok = false, error = $"下载 Java {major} 失败（网络或镜像不可用）" };
            try { await _app.Java.DiscoverAsync(force: true); } catch { }
            return new { ok = true, message = $"已下载并安装 Java {major}", path };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private static string? SafeWorldIcon(McInstance inst, WorldService.WorldInfo w)
    {
        try
        {
            var f = System.IO.Path.Combine(w.Path, "icon.png");
            if (!System.IO.File.Exists(f)) return null;
            var fi = new System.IO.FileInfo(f);
            if (fi.Length <= 0 || fi.Length > 256 * 1024) return null;
            return "data:image/png;base64," + Convert.ToBase64String(System.IO.File.ReadAllBytes(f));
        }
        catch { return null; }
    }

    private object? SafePlays()
    {
        try
        {
            var type = _app.Plays.GetType();
            // PlayLog 的具体字段随版本变化，这里只给前端最近记录数量，不假设内部结构
            var method = type.GetMethod("Recent", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (method is null) return null;
            var value = method.Invoke(_app.Plays, null);
            return value is System.Collections.IEnumerable en ? en.Cast<object>().Take(10).ToList() : null;
        }
        catch { return null; }
    }

    private object WorldsInfo(string name)
    {
        var i = RequireInstance(name);
        return new { instance = name, worlds = SafeWorlds(i) };
    }

    private object SavedServersInfo(string name)
    {
        var i = RequireInstance(name);
        return new { instance = name, servers = SafeSavedServers(i), local = SafeLocalServers(i) };
    }

    private object LocalServersInfo(string name)
    {
        var i = RequireInstance(name);
        return new { instance = name, local = SafeLocalServers(i) };
    }
}
