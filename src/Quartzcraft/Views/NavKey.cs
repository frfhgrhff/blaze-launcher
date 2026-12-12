using System;

namespace Quartzcraft.Views
{
    public enum NavKey
    {
        Home = 0,
        Instances = 1,
        /// <summary>不是页面：点它是打开「安装版本」弹窗。</summary>
        InstallVersion = 2,
        Download = 3,
        SeedMap = 4,
        Projection = 5,
        Tasks = 6,
        Skin = 7,
        Server = 8,
        Link = 9,
        Bot = 10,
        Settings = 11,
        /// <summary>区块编辑器（MCA Selector 那套用法，长在种子地图上）。</summary>
        ChunkEditor = 12,
        /// <summary>文件编辑器（VS Code 式，带语法高亮与编译打包）。</summary>
        Editor = 13,
        /// <summary>Breeze 助手整页面（不再是弹窗）。</summary>
        Assistant = 14,
        /// <summary>基岩版模式首页（检测本机 Minecraft for Windows）。</summary>
        Bedrock = 15,
        /// <summary>网易服务器条目（Java / 基岩）。</summary>
        NetEase = 16,
        /// <summary>「更多功能」聚合页：种子地图 / 区块编辑 / 投影 / 假人 / 编辑器 / 助手都从这里进。</summary>
        More = 17,
    }
}
