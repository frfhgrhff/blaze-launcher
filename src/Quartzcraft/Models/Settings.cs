using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Quartzcraft.Core;

namespace Quartzcraft.Models;

/// <summary>全局设置（保存到 settings.json）。</summary>
public sealed class Settings
{
    // 界面
    public string Theme { get; set; } = "light";             // dark / light / system（5.0 起默认浅色）
    /// <summary>5.0 迁移标记：老版本的默认 Theme 是 dark，升级后第一次启动强制切浅色一次。</summary>
    public bool ThemeDefaultLight { get; set; }
    /// <summary>java / bedrock：两套模式相互独立，切换后隐藏不可用的模块。</summary>
    public string Edition { get; set; } = "java";
    public string AccentColor { get; set; } = "#6BA8F5";
    public bool Animations { get; set; } = true;
    public double UiScale { get; set; } = 1.0;
    public string Language { get; set; } = "zh-CN";
    public bool ShowSidebarLabels { get; set; } = true;

    // 游戏目录
    public List<string> GameDirs { get; set; } = new();
    public string? SelectedInstance { get; set; }

    /// <summary>
    /// 上次停留的页面（NavKey 的名字）。
    /// 自动更新后重启时恢复到这个页面，而不是把用户丢回首页。
    /// </summary>
    public string? LastPage { get; set; }

    /// <summary>
    /// 自定义更新源前缀（例如自建反代 https://gh.example.com/）。
    /// 留空则只用内置的 GitHub 直连 + 公共镜像。
    /// 填了会**优先尝试**它，失败再回退到内置源。
    /// </summary>
    public string CustomUpdateSource { get; set; } = "";

    // ---- 实例库的视图偏好（排序 / 分组筛选 / 卡片或紧凑）
    // 之前这些只存在页面内存里，切走再回来就重置，用户每次都要重新设一遍。
    public int InstanceSort { get; set; }
    public int InstanceGroupFilter { get; set; }
    public bool InstanceCompact { get; set; }

    // 「引用原位置」导入的外部版本文件夹完整路径（不复制文件，一切修改在原位置进行）
    public List<string> ExternalVersions { get; set; } = new();

    // 启动
    public int MaxMemoryMb { get; set; } = 4096;
    public int MinMemoryMb { get; set; } = 512;
    public string JvmArgs { get; set; } = "-XX:+UnlockExperimentalVMOptions -XX:+UseG1GC -XX:G1NewSizePercent=20 -XX:G1ReservePercent=20 -XX:MaxGCPauseMillis=50 -XX:G1HeapRegionSize=32M -Dfile.encoding=UTF-8";
    public string GameArgs { get; set; } = "";
    public string? CustomJavaPath { get; set; }
    public bool AutoJava { get; set; } = true;
    public bool Fullscreen { get; set; } = false;
    public bool ShowGameConsole { get; set; } = true;
    public string? PreferredAccountId { get; set; }
    public bool CheckGameFile { get; set; } = true;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 800;

    // 下载
    public int DownloadThreads { get; set; } = 85;
    public string DownloadSource { get; set; } = "auto";      // auto / official / mirror / thirdparty
    public bool EnableSpeedLimit { get; set; } = false;
    public double SpeedLimitMb { get; set; } = 0;
    public bool CurseForgeEnabled { get; set; } = false;

    /// <summary>CurseForge 官方 API Key（console.curseforge.com 生成）。留空则只走 Modrinth。</summary>
    public string? CurseForgeApiKey { get; set; }

    /// <summary>智能内存：按物理内存与实例模组量自动推荐，手动拖滑杆后自动关闭。</summary>
    public bool SmartMemory { get; set; } = true;

    // 外观 / 壁纸
    /// <summary>布局等比缩放：最大化后整个界面按比例放大，元素比例一丝不变。</summary>
    public bool LayoutScale { get; set; } = false;   // 默认关：整窗等比缩放会让拖动窗口时界面不停跳大小
    /// <summary>自定义背景图路径（空则用纯色）。</summary>
    public string? BackgroundPath { get; set; }
    /// <summary>背景模糊半径（0 表示不模糊）。</summary>
    public double BackgroundBlur { get; set; } = 18;
    /// <summary>背景压暗比例，0~0.85，避免壁纸太亮看不清字。</summary>
    public double BackgroundDim { get; set; } = 0.35;
    /// <summary>面板不透明度，越低越"透"。默认 0.78：内置壁纸下卡片能明显透出风景，又不影响读字。</summary>
    public double PanelOpacity { get; set; } = 0.78;
    /// <summary>尝试启用系统亚克力模糊（Win11 有效，失败自动退回自绘模糊）。</summary>
    public bool AcrylicBlur { get; set; } = false;
    /// <summary>动态壁纸：壁纸缓慢平移缩放，看起来像在动（不额外占 CPU）。</summary>
    public bool DynamicWallpaper { get; set; } = false;

    // 右栏
    public bool ShowAccountRail { get; set; } = true;

    // 启动前体检
    public bool AutoCheckJava { get; set; } = true;
    public bool AutoVerifyFiles { get; set; } = true;

    // 皮肤
    public string? ActiveSkinPath { get; set; }
    /// <summary>最近一次选择的手臂模型：classic = 粗臂（经典 4px），slim = 细臂（Alex 3px）。</summary>
    public string SkinModel { get; set; } = "classic";
    /// <summary>每张皮肤各自选择的手臂模型（键 = 皮肤条目路径，内置史蒂夫用空串；值 = classic / slim）。没选过的皮肤走默认（正版获取到的按 Mojang 的 variant，其余经典）。</summary>
    public Dictionary<string, string> SkinModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // 联机
    public bool EnableTerracotta { get; set; } = true;
    public string TerracottaVersion { get; set; } = "latest";
    public string PlayerName { get; set; } = "";
    public string? LastRoomCode { get; set; }

    // Breez Agent
    /// <summary>local = 只执行本地动作；其余值见 AssistantService.Providers。</summary>
    public string AssistantProvider { get; set; } = "local";
    public string? AssistantApiKey { get; set; }
    public string? AssistantModel { get; set; }
    public string? AssistantBaseUrl { get; set; }

    // 服务器

    /// <summary>
    /// 微软账号登录用的 Azure 客户端 ID。
    ///
    /// 正版登录需要你自己在 Azure 门户注册一个「移动和桌面应用」并填入它的客户端 ID，
    /// 这是微软的强制要求（不能内置一个通用 ID，否则任何人都能冒充你的应用）。
    /// 之前这里是硬编码空串，导致「正版账号不可用」而且用户完全不知道该怎么办 ——
    /// 现在放进设置里，用户可以在「设置 → 账号」自行填写。
    /// </summary>
    public string MicrosoftClientId { get; set; } = "";
    public string ServerJavaArgs { get; set; } = "-XX:+UseG1GC -Xmx2G";

    // 其他
    public bool HideOthers { get; set; } = false;
    public bool NotifyUpdate { get; set; } = true;
    public bool AutoUpdate { get; set; } = false;
    /// <summary>启动前自动把实例里可更新的模组/资源包/光影替换为兼容版本。</summary>
    public bool AutoUpdateResources { get; set; } = false;
    public string WindowMode { get; set; } = "basic";       // 用于隐藏高级选项的外观预设

    [JsonIgnore] public string? RuntimeMessages { get; set; }

    /// <summary>配置结构版本号，用于一次性迁移旧默认值。</summary>
    public int ConfigVersion { get; set; }

    public static Settings Load()
    {
        var s = Json.Load<Settings>(Paths.SettingsFile) ?? new Settings();
        if (s.ConfigVersion < 2)
        {
            // 旧版本默认值是 32 线程、固定内存；升级上来的一次性改成新默认，用户手动改过的不动
            if (s.DownloadThreads == 32) s.DownloadThreads = 85;
            s.ConfigVersion = 2;
        }
        if (s.ConfigVersion < 3)
        {
            // 2.0.12 起内置默认壁纸，面板默认更透一点（0.86 → 0.78）。
            // 只在用户仍然是旧默认值时才改，手调过的不动。
            if (Math.Abs(s.PanelOpacity - 0.86) < 0.001) s.PanelOpacity = 0.78;
            s.ConfigVersion = 3;
        }
        if (s.ConfigVersion < 4)
        {
            // 2.1 起默认主色调改为淡蓝（#6BA8F5）。仍然停在旧默认苔绿的用户跟着换，
            // 手动选过颜色（含主动选了苔绿以外任何色）的人保持原样。
            if (string.Equals(s.AccentColor, "#4C9A7C", StringComparison.OrdinalIgnoreCase))
                s.AccentColor = "#6BA8F5";
            s.ConfigVersion = 4;
        }
        if (s.GameDirs.Count == 0)
        {
            // 默认只加「便携游戏目录」（exe 同级的 .minecraft），不再自动扫 %APPDATA% 或全盘。
            //
            // 之前会自动把 %APPDATA%\.minecraft 和其它带 versions 的目录收进来，
            // 用户打开启动器就看到一堆自己没在本启动器里建过的版本（甚至别的启动器的残留），
            // 误以为是「示例版本」。启动器不该替用户决定用哪个游戏目录。
            //
            // 需要别的目录，到「实例库 → 添加游戏目录」手动加一次即可，加了就会记住。
            var portable = Paths.PortableGameDir;
            Paths.EnsureDir(portable);
            s.GameDirs.Add(portable);

        }
        return s;
    }

    public void Save() => Json.Save(Paths.SettingsFile, this);
}
