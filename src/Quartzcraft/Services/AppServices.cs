using Quartzcraft.Core;
using Quartzcraft.Models;

namespace Quartzcraft.Services;

/// <summary>应用级服务聚合，所有页面通过它访问后端能力。</summary>
public sealed class AppServices
{
    public Settings Settings { get; }
    public AccountStore AccountStore { get; }
    public DownloadService Download { get; }
    public DownloadCenter Downloads { get; }
    public GameService Game { get; }
    public JavaService Java { get; }
    public InstanceManager Instances { get; }
    public LaunchService Launch { get; }
    public AccountService Accounts { get; }
    public RecentService Recent { get; }
    public ServerService Servers { get; }
    public TerracottaService Terracotta { get; }
    public WorldService Worlds { get; }
    public TextureService Textures { get; }
    public ThemeService Theme { get; }
    public VersionInstaller Installer { get; }
    public ModrinthService Modrinth { get; }
    public CurseForgeService CurseForge { get; }
    public BbsmcService Bbsmc { get; }
    public BlueprintService Blueprints { get; }
    public ModpackInstaller Modpacks { get; }
    public DependencyInstaller Depends { get; }
    public ResourceUpdater Updater { get; }
    public SkinService Skins { get; }
    public CartStore Cart { get; }
    public FavoriteStore Favorites { get; }
    public PlayLog Plays { get; }
    public InstanceStats Stats { get; }

    /// <summary>启动时的目录体检结果（配置目录能不能写、哪些游戏目录可用）。</summary>
    public FirstRunSetup.Result FirstRun { get; }

    public string CurrentGameDir => Settings.GameDirs.FirstOrDefault() ?? "";

    public AppServices()
    {
        Settings = Settings.Load();
        Views.Anim.Enabled = Settings.Animations;

        // 先把配置目录和游戏目录骨架建出来，并把"写不进去"的目录剔掉。
        // 这一步必须早于其它服务：后面所有下载、安装都假设目录是可写的。
        FirstRun = FirstRunSetup.Run(Settings.GameDirs.ToList(), Settings.GameDirs.FirstOrDefault());

        // 只在「用户配的目录一个都用不了」时才回退到便携目录。
        // 原来的写法是无条件用体检结果覆盖 Settings.GameDirs：
        // 只要体检意外判定某个目录不可写，用户手选的路径就会被静默改写成便携目录，
        // 下次启动看到的是完全不同的 .minecraft —— 排查起来极其费解。
        if (FirstRun.GameDirs.Count == 0)
        {
            Settings.GameDirs.Clear();
            Settings.GameDirs.Add(Paths.PortableGameDir);
            try { Settings.Save(); } catch { }
        }
        else if (FirstRun.GameDirs.Count != Settings.GameDirs.Count ||
                 FirstRun.GameDirs.Where((d, i) => i >= Settings.GameDirs.Count ||
                                                    !string.Equals(d, Settings.GameDirs[i], StringComparison.OrdinalIgnoreCase)).Any())
        {
            // 体检剔除掉了部分不可写目录：这时才同步，且把原因写进日志备查
            foreach (var dropped in Settings.GameDirs.Except(FirstRun.GameDirs, StringComparer.OrdinalIgnoreCase))
                Core.Log.Warn("GameDir", $"体检未通过，已从可用列表移除：{dropped}");
            Settings.GameDirs.Clear();
            Settings.GameDirs.AddRange(FirstRun.GameDirs);
            try { Settings.Save(); } catch { }
        }

        AccountStore = AccountStore.Load();
        Cart = CartStore.Load();
        Favorites = FavoriteStore.Load();
        Plays = PlayLog.Load();
        Stats = InstanceStats.Load();
        Download = new DownloadService(Settings.DownloadSource, Settings.DownloadThreads, Settings.EnableSpeedLimit ? Settings.SpeedLimitMb : 0);
        Downloads = new DownloadCenter();
        Game = new GameService(Download);
        Java = new JavaService();
        Instances = new InstanceManager(this);
        Launch = new LaunchService(this);
        Accounts = new AccountService(this);
        Recent = new RecentService();
        Servers = new ServerService(this);
        Terracotta = new TerracottaService(this);
        Worlds = new WorldService();
        Textures = new TextureService();
        Theme = new ThemeService(this);
        Installer = new VersionInstaller(this);
        Modrinth = new ModrinthService();
        CurseForge = new CurseForgeService();
        Bbsmc = new BbsmcService();
        Blueprints = new BlueprintService();
        Modpacks = new ModpackInstaller(this);
        Depends = new DependencyInstaller(this);
        Updater = new ResourceUpdater(this);

        Skins = new SkinService { AppSettings = Settings };
        try { Skins.Initialize(CurrentGameDir); } catch (Exception ex) { Core.Log.Warn("Skin", ex.Message); }

        Warmup();

        // 开发入口：--assistant-shot <png>（不接线侧栏也能单独截图自测）
        Views.Pages.AssistantPage.ScheduleDevShotFromArgs();
    }

    /// <summary>
    /// 启动后在后台把两个资源接口的 TLS 连接握好。
    /// 用户第一次点「资源下载」时省掉 DNS + 握手那 1~3 秒，观感差别很明显。
    /// 失败完全无所谓，只是预热。
    /// </summary>
    private static void Warmup()
    {
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var resp = await DownloadService.Http.GetAsync("https://api.modrinth.com/v2/tag/project_type", cts.Token);
            }
            catch { }

            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var resp = await DownloadService.Http.GetAsync("https://mod.mcimirror.top/curseforge/v1/mods/238222", cts.Token);
            }
            catch { }
        });
    }
}
