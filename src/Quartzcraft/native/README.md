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
