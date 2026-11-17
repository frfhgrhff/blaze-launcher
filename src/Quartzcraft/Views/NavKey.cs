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
    }
}
