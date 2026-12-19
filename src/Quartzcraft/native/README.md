# native —— 种子地图用的原生库

`cubiomes.dll` 是用 C 重写的 Minecraft 世界生成算法（[Cubitect/cubiomes](https://github.com/Cubitect/cubiomes)），
种子地图靠它算出与游戏一致的群系边界、结构位置和出生点。

托管侧入口：`Services/SeedMapNative.cs`；页面：`Views/Pages/SeedMapPage.cs`。

## 文件

| 文件 | 说明 |
|---|---|
| `blaze_seedmap.c` | 精简 C ABI 包装（版本表 / 生物群系网格 / 结构 / 出生点 / 配色），只暴露参数扁平的导出函数 |
| `cubiomes.dll` | 编译产物，`win-x64`，643 KB |
| `build.sh` | 编译脚本 |

## 为什么要有这一层包装

cubiomes 的 `Generator` 里内嵌 `LayerStack`、`BiomeNoise` 等大块缓冲，直接在 C# 侧
用 `[StructLayout]` 复刻既容易出错、又会随上游版本漂移。所以这里只在 C 侧做
「参数进、数组出」的薄封装，C# 只管传种子和收 `int[]`。

## 重新编译

需要 cubiomes 源码和 MSVC（Visual Studio Build Tools 的 C++ 工作负载）：

```bash
# 1. 拉源码到 ../cubiomes-master（相对本目录的上两级）
curl -L https://codeload.github.com/Cubitect/cubiomes/zip/refs/heads/master -o cubiomes.zip
unzip cubiomes.zip && mv cubiomes-master ../..    # 位置按 build.sh 里的 $C 调整

# 2. 编译（build.sh 里已经手工拼好 INCLUDE / LIB）
./build.sh
```

`build.sh` 没有调用 `vcvars64.bat`：那个脚本内部会起 `reg.exe`，在某些受限环境
（包括我们的沙箱）会被安全策略拦掉。所以这里直接指向 MSVC 与 Windows SDK 的
include / lib 目录。MSVC 版本号写死在脚本里，换机器要改。

## 注意

- `cubiomes.dll` 必须和 `BreezeLauncher.exe` 在同一目录。发布包里已经带上，
  如果用户单独移动 exe 会看到「原生库缺失」。
- 版本表只到 1.21 Winter Drop。上游加了新版本时，改 `blaze_seedmap.c` 里的
  `VERSIONS[]` 再重编即可。
- `getSpawn` 依赖草方块，个别种子会返回 `(0,0)`，代码里退回 `estimateSpawn`。

## 2026-12 升级（5.0.1）

上游 `Cubitect/cubiomes` 的 master 只支持到 1.21.4（MC_1_21_WD）。为了支持更新的版本，
改用 Axolotl 启动器所用的 fork：`https://github.com/xpple/cubiomes`（commit a49d5bc5…），
它带有 `MC_1_21_5 / 1_21_6 / 1_21_9 / 1_21_11 / 26_1 … 26_4`，最高 `MC_NEWEST = MC_26_4`。

- `breeze_seedmap.c` 的版本表追加了 1.21.5 ～ 26.4 的条目；`SeedMapMeta` / 前端下拉框自动出现这些版本。
- fork 里用了 MSVC 不支持的 C99 VLA 与几个 GCC 内建函数，编译前做了等价改写（固定上限数组 / malloc、
  `_BitScanForward64` 等）。补丁保存在 `cubiomes-msvc-fixes.patch`（相对 fork a49d5bc5 的 `git diff`）；
  `rng.h` 的 MSVC 兼容宏也在这个补丁里。
- 编译命令（在 fork 目录里，源码打上补丁 + 本目录 `breeze_seedmap.c`）：
  `cl -nologo -LD -O2 -MT -W1 -utf-8 breeze_seedmap.c generator.c layers.c biomes.c noise.c biomenoise.c finders.c util.c quadbase.c carver.c terrainnoise.c sin.c xradv.c xrms.c features\abandoned_camp.c features\end_city.c features\fortress.c features\mineshaft.c features\ocean_ruin.c features\ore.c features\overworld_fossil.c features\stronghold.c -I. -Ifeatures -Fe:cubiomes.dll`
- 新 `cubiomes.dll` 约 1.34 MB（旧 1.21.4 版 644 KB）。