# Breeze Launcher

一个从零自研的 **Minecraft Java 版启动器**，使用 **Avalonia 11.3 + C# / .NET 10** 编写，
同一份代码可在 **Windows / Linux / macOS** 上运行。

本项目是独立实现：不包含、不移植任何 PCL、HMCL、Axolotl 或其他启动器的源码。
功能规划参考了社区启动器的通用做法，代码全部自写。

> 内部命名空间仍为 `Quartzcraft`（历史原因），界面品牌、数据目录和发行文件均已切换为 **Breeze Launcher / Breeze Data**。

---

## 5.0 界面重构（Avalonia 壳 + WebView2）

从 5.0 开始，Windows 上的主界面改为 **Avalonia 窗口 + 一个填满窗口的 WebView2**，界面由 `web/app/`（Vue 3 + Vite + TypeScript）构建后输出到 `src/Quartzcraft/WebUI/` 并随程序发布。

- 壳只负责窗口（无边框拖动 / 缩放、最小化 / 最大化 / 关闭）、WebView2 初始化与消息桥接：
  - C# → JS：`InvokeScriptAsync`（`window.__breezeEvent` / `window.__breezeResolve`）
  - JS → C#：`invokeCSharpAction(JSON字符串)`，格式 `{ "id": "...", "action": "...", "payload": { ... } }`，由 `WebMessageReceived` 解析并分发
- 桥接代码在 `src/Quartzcraft/WebShell/`（`WebShellWindow.cs`、`WebBridge*.cs`、`CurseForgeFast.cs`）。原有 C# 后端类与方法保持不动，只加桥接层。
- 新界面覆盖：首页（当前实例 / 存档一键进入 / servers.dat 服务器 / 最近实例）、实例库、安装版本、资源搜索（Modrinth / CurseForge 快速通道）、下载任务（文件级进度：JAR / JSON / 依赖库 / 资源……）、种子地图（结构图标、三档维度筛选）、区块编辑（左键选中 / 右键菜单：重新生成、替换为空气、复制、剪切、粘贴、撤销；真实写 `region/*.mca`，写前备份）、投影蓝图库（来自 mcschematic.top，按实例版本过滤）、设置、更多。
- 皮肤 / 网易服务器 / 联机 / 基岩版 / 服务器 / 假人 BOT / 文件编辑器 / Breeze 助手：5.0.3～5.0.5 已全部迁到新版 WebView 界面（「更多」工具卡片）；旧版 Avalonia 界面原样保留，入口「更多 → 旧版完整界面」。
- 旧界面原样保留：`--legacy-ui`（或 `QC_LEGACY_UI=1`）启动旧界面；`--shots`、`--selftest` 也仍走旧界面。
- 以管理员身份运行时 WebView2 无法挂载到提权窗口，程序会自动改用普通权限（`runas /trustlevel:0x20000`）重新启动自己。
- 需要系统安装 **WebView2 Runtime**（Win11 自带；Win10 可从微软官网装 Evergreen Runtime）。非 Windows 平台仍走旧界面。
- 前端构建：`cd web/app && npm install && npm run build`（输出到 `src/Quartzcraft/WebUI/`）。

### 5.0.1

- 种子地图：cubiomes 升级为 xpple fork（Axolotl 启动器同款），支持 1.21.5 / 1.21.6 / 1.21.9 / 1.21.11 / 26.1～26.4。
- 种子地图 2D：滚轮以鼠标位置为中心缩放（1:1 ~ 1:256）；点击居中保留。
- 种子地图 3D 漫游：WebGL2 高度场（颜色用群系配色，高度为按群系估算的示意值）；WASD 移动、空格上升、Shift 下降、点击画面鼠标转视角、Esc 释放、滚轮调速。
- 修复结构复选框过滤无效（掩码被当成负数回退成默认集）。
- 投影：3D 预览 + WASD / 空格 / Shift 漫游，使用官方方块贴图（沿用旧界面的 BlockTextures：本地客户端 jar → 官方资源镜像缓存，取不到时退回近似色），支持 Y 层范围；可打开 .litematic / .schem / .nbt / .schematic 或直接点实例 schematics 目录里的文件。
- 蓝图站 API：参数 `pageSize` 改为 `limit`（2026-12 起旧参数返回 400）；作者改读 `author.displayName`。
- CurseForge 快速通道：不再向镜像传 `gameVersion` / `modLoaderType`（会 15 秒断开），拿到结果后本地按 `latestFilesIndexes` 过滤版本/加载器；镜像可用时冷请求约 3.7 秒、缓存命中 0.3 秒（Modrinth 约 0.8 秒）。
- 正版登录：与 PCL2 的设备码流程逐段对照一致（devicecode → XBL `d=` token → XSTS → `login_with_xbox`）；补充 XSTS 错误码、429/403/503 与无效客户端 ID 的中文提示。仍需自备 Azure 客户端 ID，本轮没有真实账号可实测。
### 5.0.2

- **修复 Fabric / Quilt 首次启动 remap 失败**（`client-intermediary.jar.tmp can't be written` / `ReadOnlyFileSystemException`）：部分受限环境里 Java 的 `Files.isWritable` 对新文件误报只读，导致 TinyRemapper 把输出 jar 当只读。现在随程序附带 `Assets/java/fabric-remap-agent.jar`（源码 `native/java/FabricRemapAgent.java`），只在没有 remap 缓存、需要现场 remap 时挂上 `-javaagent`，只修正 ZipFileSystem / TinyRemapper 的只读误判。已有 remap 缓存时仍走原来的跳过逻辑。
- **种子地图 3D 漫游**：接入官方方块贴图（草方块 / 泥土 / 石头 / 沙子 / 水 / 雪 / 沙砾 / 砂岩等，来自客户端 jar 或官方资源缓存），草方块与水按群系染色；高度估算做了两遍 3×3 平滑并降低竖向夸张，地形不再是一根根断崖。
- **区块编辑支持直接导入存档**：工具栏「导入存档…」选任意 Java 版存档文件夹（含 `level.dat` + `region`）即可编辑，不需要对应版本已安装、也不需要属于任何实例；实例存档与导入存档在下拉框里分组显示。写盘前仍自动备份、可撤销。
- （5.0.1 已包含：cubiomes 升级到 1.21.5～26.4、2D 滚轮缩放、投影 3D 官方贴图 + WASD、蓝图站 API `limit`、CF 本地筛选、登录错误提示。）
### 5.0.3

- 继续把旧模块迁到新版 WebView 界面（入口在「更多」的工具卡片里）：
  - **皮肤**：皮肤列表（内置 / 本地导入 / CustomSkinLoader 本地皮肤）、贴图预览、导入 PNG、切换离线皮肤、恢复默认。
  - **网易服务器**：记录服务器地址（Java / 基岩），选 Java 实例直连启动；基岩版条目直接唤起 Minecraft for Windows；复制地址、删除。
  - **联机**：Terracotta 局域网联机——下载/启动/关闭组件、创建房间、输入房间码加入、离开房间、实时状态与房间码、日志。
  - **基岩版**：检测本机 Minecraft for Windows（版本、安装位置、存档目录）、启动、Microsoft Store 与资源站链接。
- 其余模块（服务器、假人 BOT、文件编辑器、Breeze 助手、旧版完整界面）当时仍在旧界面打开；5.0.4 / 5.0.5 已迁完。
### 5.0.4

- 再把三个模块迁到新版界面（入口在「更多」工具卡片）：
  - **服务器**：新建本地服务端（原版 / Paper / Purpur / Fabric / Forge / NeoForge / Quilt，可选版本与内存）、启动 / 停止 / 强制结束、同意 EULA、控制台输出与发送指令、移除条目。
  - **假人 BOT**：通过 RCON 连接服务端（主机 / 端口 / 密码），用 Carpet 的 `/player` 指令生成、踢出假人，查看在线玩家，发送自定义指令；指令日志。
  - **文件编辑器**：列出当前实例目录里的配置 / 文本文件（`options.txt`、`config/*.json5`、`.toml`、`.properties` 等约 20 种扩展名），过滤、读取、编辑、Ctrl+S 保存（UTF-8 无 BOM 写盘），有未保存提示。
- 旧版界面里的完整 FileEditor（语法高亮、编译运行）和 Breeze 助手当时仍在旧界面；5.0.5 已迁 Breeze 助手。
### 5.0.5

- **Breeze 助手迁到新版界面**：对话气泡、多行输入（Enter 发送 / Shift+Enter 换行）、快速提问、清空对话、错误提示；对话记录与旧界面共用 `Breeze 助手` 的 `assistant/sessions.json` 会话。复用 `AssistantService.ChatAsync`（非流式）。
- **设置新增「Breeze 助手」分组**：模型提供方下拉（8 个提供方，标注是否需要 Key）、API Key、模型、接口地址，保存后立即生效；状态显示是否就绪。桥接的 `settings.update` 白名单加入 `assistantProvider / assistantApiKey / assistantModel / assistantBaseUrl`。
- 说明：新版的助手是纯对话，不执行本地动作（启动游戏 / 安装等本地指令仍在旧界面 AssistantPage）；旧界面 AssistantActions 未迁移。
- 至此 17 个模块都有新版 WebView 页面；「更多 → 其它模块」只剩「旧版完整界面」作为回退入口。
### 5.0.6

**全面审计并修复；3D 漫游与投影参考 PCL-Living-Fork 1.8.1 的设计思路（代码全部自写）**

- 种子地图 3D 漫游：
  - 初始俯瞰视角对准中心地形（不再只露画面底部）；`R` / `Home` 用 420ms 缓出动画平滑飞回初始视角；`E` / `Q` 也可升降（与空格 / Shift 一致）；
  - 右上角 HUD 显示朝向（八方向）、相机方块坐标与估算高度；
  - 材质按群系颜色 + 估算高度判断（水 / 雪 / 恶地陶瓦 / 沙漠 / 石头 / 沙砾 / 草方块），修掉把浅色沙滩误判成雪、下界群系配主世界草方块贴图的问题；
  - 下界 / 末地按维度切换天空与雾色（不再把下界的山放在蓝天里）；两维度都有按群系的示意高度；
  - 重建网格只在群系配色 PNG 解码完成后进行（之前会先用上一张图的颜色建一次）。
- 3D 投影预览：`R` / `Home` 重置视角；自由飞行速度随投影尺寸放大（下限 6 格/秒）；离开页面释放指针锁定与 WebGL 上下文。
- 修复（审计发现的真实问题）：
  - 实例库「禁用模组」后无法再启用（`xxx.jar.disabled.disabled`）；`instances.toggleMod` 同时校验文件名、拒绝路径穿越；
  - 强调色 / 主题 / 「界面动效」开关之前不完整：启动时不套用强调色与动效开关；现在按明暗主题展开 `--accent-hover / --accent-soft / --accent-text / --text-invert / --ring`，按对比度自动挑选强调色上的文字色；动效开关落成 `html.no-anim` 真正停止动画；
  - `tasks.list` 新增 `gameRunning / runningInstance`（取自 LaunchService）：App 之前把「有下载任务」误当成「游戏在运行」；
  - 区块编辑：「粘贴到选区中心」会用到上一次右键菜单残留的坐标；导入的存档（无实例）点「撤销」无反应；
  - 设置页之前不回显、保存时可能清掉 Breeze 助手的 API Key / 模型 / 接口地址（`settings.get` 漏了这四项）；
  - 文件编辑器：有未保存修改时「重新读取」会悄悄覆盖；切换实例会把旧文件留在编辑区；未选实例时误报「目录不存在」；
  - CurseForge 快速通道：本地过滤后一页不满 24 条、翻页会重复/漏；改为按 50 条原始页顺序本地过滤 + 去重后切片（实测第 1、2 页 0 重叠），并给出超时 / HTTP 错误提示；加载器匹配精确区分 Forge 与 NeoForge；
  - 服务器创建时版本 / 加载器为空串的回退；`install.run` 校验实例名（非法字符、结尾点、超长）；
  - WebView2 首次导航偶发 `ConnectionAborted` 白屏：导航失败自动退避重试（最多 5 次），仍失败显示可读的错误提示；
  - `devtools.args` 只接受白名单调试参数；命令行参数按 Windows 规则转义引号；
  - 正版登录：取消/超时后后台轮询访问已释放 token 的竞态；`Dispose` 释放登录 CTS 并异步断开 BOT 的 RCON；
  - 结果序列化失败时也必定回包（之前前端要等 120 秒超时）；`bridge.invoke` 清理定时器；
  - 皮肤预览：`PngWriter` 保留 alpha，不再把透明像素写成黑色；预览底色改棋盘格；
  - 种子地图：滚轮连续缩放以排队中的目标档位为基准；版本默认值以实例详情为准（之前首次打开固定显示 26.4）；缩放只取 1/4/16/64/256 档、Y 范围乱序自动纠正；字符串种子 FNV 偏移基量修正；
  - 登录码复制失败时回退到 `execCommand`（之前误发一个后端不存在的 `clipboard` action）；等待复制完成再提示；
  - 安装事件：重新进入安装页时通过 `install.started` 恢复安装中状态；导入版本失败时给出提示；
  - 实例卡片「当前」标记在设为当前后同步更新；`Modal` 的 Esc 监听去重；文案与现状对齐。
### 5.5.0-native（原生 Rust 界面 · 实验性预览版）

这次不再在 Avalonia / Tauri / WebView / C# 壳上打补丁：新增 **`native/breeze-app`（BreezeNative.exe，纯 Rust 桌面应用）** —— 窗口、事件循环、绘制全部由 Rust 完成，**不包含任何 WebView、Tauri、Avalonia、C# 宿主或 Web 前端**；渲染走 **eframe 0.31 / egui + glow → OpenGL GPU 硬件渲染**（原生 winit 窗口），数据层直接调用 `breeze-core`（Rust 原生核心）函数，不经过 C# / IPC 桥。

- **已迁移到原生 Rust 界面的页面/能力**（`native/breeze-app/src/main.rs`，可执行文件约 5.1 MB，零 WebView 运行时依赖）
  - **自绘无边框标题栏 + 图标侧栏**：60px 侧栏（首/库/界/模/服/设/关），悬停提示，圆角方形选中态；最小化 / 最大化 / 关闭通过原生 `ViewportCommand`；自定义中文字体（微软雅黑 ttc，失败回退黑体/默认）。
  - **首页**：问候语 + 四卡布局 —— 最近游玩（`playtime.json` 的 days）、游戏日历（当月热力网格 + 今日描边 + 月度统计，纯 Rust 日期算法）、固定的世界（`breeze_core::scan_worlds_json` 直接返回）、固定的服务器（`breeze_core::read_servers_json` + 后台线程 `breeze_core::ping_address_json`，25 秒自动重测；显示开服在线/最大/延迟/SRV 目标或「无法连接 + 中文原因」）。
  - **实例**：扫描 settings.json 的 gameDirs → versions/*.json + quartzcraft.json，显示名称/版本/加载器/大小/路径，可设为当前、跳转世界/模组、打开目录。
  - **世界**：`scan_worlds_json` 真实读档结果：名称、文件夹、版本、模式、难度、种子、大小、最后游玩、极限标记、路径；打开目录。
  - **模组**：`scan_mods_json` 真实解析结果：名称、版本、loader、作者、简介、文件名；**依赖检查**（id + provides，过滤 Fabric API 内嵌模块 / MixinExtras / Xaero xaerolib 等捆绑提供者），缺失时橙色警示，正常时绿色通过。
  - **服务器**：列表 + 后台 Rust SRV/SLP 探测结果；可重新探测全部。
  - **设置（只读状态） / 关于**：当前实例、内存、主题、助手提供方、游戏目录、实例列表、数据目录、技术栈与迁移状态说明。
  - **实测截图**（桌面真实运行，读取本机 Breeze Data 的 3 实例 / 5 世界 / 39 模组 / 3 服务器）：`E:\新建文件夹 (8)\_research\screenshots-5.5\native-home.png` —— 首页显示 2026-12-20/19 游玩记录、日历热力、5 个世界；服务器实时状态：`mc.mchsj.top 开服 · 在线 0/2027 · 77 ms · SRV → be.mchsj.top`、`www.hypixel.net 开服 · 在线 16708/200000 · 564 ms · SRV → mc.hypixel.net`，`mcserverximu.xyz 无法连接 · 域名解析失败`。进程稳定存活，窗口标题 `Breeze Launcher (Native Rust)`。
- **构建方式**：`cd native/breeze-app && cargo build --release`（首次需从 crates.io 镜像下载 eframe/egui/winit/glow 等约 145 个 crate；本机 USTC 稀疏镜像可用）。依赖 `eframe 0.31 (default-features=false, features=["glow","default_fonts"])`、`breeze-core`（path）、`serde_json`。
- **为什么选 glow/OpenGL 而不是 wgpu**：本机先试 wgpu 24 特性组合时 `wgpu-core` / `egui` 编译失败（rustc 退出码 1 无诊断），切换 eframe 的 glow（winit + OpenGL）后完整编译通过；它同样是 GPU 硬件渲染、完全脱离 WebView/Tauri/Avalonia。
- **诚实边界（仍是预览版，不等于全部完成）**：原生 Rust 版本目前覆盖 7 个页面：首页 / 实例 / 世界 / 模组 / 服务器 / 设置(只读状态) / 关于。**尚未迁入原生界面**：种子地图（2D/3D 漫游与方块级）、区块编辑（Java 引擎）、投影预览、联机 Terracotta、皮肤、文件编辑器、Breez Agent、账号管理、新闻、下载/安装、启动游戏、服务器管理、旧版壁纸/亚克力外观、更新自动安装等 —— 这些目前仍只存在于旧的 C# + Avalonia + WebView 版本（BreezeLauncher.exe，5.4.0）；旧宿主并未被删除，所以「彻底脱离 Avalonia/Tauri/WebView」在**代码路径上完成了原生 Rust 应用**，但**功能对等迁移还未完成**，不能宣称全量替代。`GAP-ANALYSIS.md` 与发行说明会继续列出剩余迁移项。
- **5.5.1-native 修复反馈**：去掉控制台窗口（`#![windows_subsystem = "windows"]`）；侧栏改手绘矢量线性图标（1.6px 描边房子/书库/地球/盒子/机架/齿轮/信息圈）；用 Assets/breeze-256.png 设置原生窗口/任务栏图标；卡片强制 max_width 防止长文本撑破列宽堆叠（截图 `_research/screenshots-5.5/native-home-fixed.png`）。发布资产 `BreezeNative-5.5.1-win-x64.zip`。仍为预览版，功能未对等（见上）。
- **发布**：`v5.5.0-native` / `v5.5.1-native` 资产包含 `BreezeNative-*.zip`（BreezeNative.exe + README + LICENSE）。它与 5.4.0 的旧版 exe/zip 并存；原生版需要可用的 Breeze Data（默认读 exe 旁的 `Breeze Data`，也支持 `QC_NATIVE_DATA_DIR` 或 `%APPDATA%\BreezeLauncher`）。
### 5.4.0

**继续向 Rust 迁移：世界扫描 / servers.dat / 模组元数据与依赖检查 · 设置维护区回归 · 参考启动器扩到 7 个并给出差距清单**

- **参考代码仓（研发目录 `_research/launchers`，不进仓库 / 不随包分发）**：在已有 Axolotl（`fe618c5`）、HMCL（`3d69006`）、PCL-Living-Fork（选择性 214 文件）、PCL2-Upstream 之外，新增浅克隆 **PCL2-CE**（`8572226`，C# / Apache-2.0，1883 文件）、**PrismLauncher**（`40dc36e`，C++/Qt / GPL-3.0，1718 文件）、**Terracotta**（`694980b`，Rust / AGPL-3.0，70 文件）、**BakaXL**（`103eda9`，仓库仅 README/docs）。逐个仓库对照后的差距清单、已补项与下一步路线写在 `_research/launchers/GAP-ANALYSIS.md`（参考 README 也有入口）。
- **Rust 原生核心 `breeze-core` 继续接手主体服务（均带 C# 回退，`QC_NO_RUST_CORE=1` 可强制回退）**
  - **世界扫描 `breeze_scan_worlds(saves_dir)`（新 `world.rs`）**：Rust 枚举 saves 目录（跳过 `.` 开头目录）→ 读取并解压 `level.dat`（gzip / 未压缩 / zlib 兜底）→ 自有 NBT 解析器取 LevelName、Version（字符串或 `Version.Name`）、GameType→生存/创造/冒险/旁观、Difficulty→和平/简单/普通/困难、allowCommands、hardcore、LastPlayed、种子（`WorldGenSettings.seed` / `generatorSettings` JSON / `RandomSeed`）→ 递归统计目录大小 → 按 LastPlayed 降序返回 JSON。C# `WorldService.Scan` 优先 Rust，返回字段映射成原 `WorldInfo`。**实测**：三个实例共 7 个真实存档（含 316 MB「新的世界」/ 168 MB 的 1.21 存档）Rust 与 C# 回退输出 JSON **完全一致（1922 字节）**；首页固定世界、实例详情世界页即时使用。
  - **服务器列表 `breeze_read_servers(path)`（`world.rs`）**：Rust 解析 `servers.dat` 的 `servers[]`（name / ip / icon / acceptTextures），C# `ServerListReader.Read` 优先 Rust，失败回退。**实测**：Rust 与 C# 返回 JSON 完全一致（38513 字节，含 3 个服务器图标 base64），首页固定服务器的数据源现在走 Rust。
  - **模组元数据 `breeze_scan_mods(mods_dir)`（新 `mods.rs`）**：纯 Rust 解析 ZIP 中央目录 + raw deflate（flate2，单条目上限 2 MB），识别 `fabric.mod.json`、`quilt.mod.json`、`META-INF/mods.toml` / `META-INF/neoforge.mods.toml`（含 `'''`/`"""` 多行说明、`authors`、`[[dependencies.*]]`、`${file.jarVersion}` 回退 MANIFEST `Implementation-Version`）、`mcmod.info`；输出 `id / name / version / loader / description / authors / dependencies[{id,versionRange,mandatory}] / provides`。**实测**：真实 1.21.11 Fabric 实例 **39 个模组全部识别**（Carpet Mod 1.4.194、Clumps 29.0.0.1、Lithium、Replay Mod、MiniHUD、Mod Menu、Sodium、AppleSkin…），`engine=breeze-core`。构建 `cargo test --release` 现为 **18 个单元测试全部通过**（新增 Fabric JSON、Forge TOML 多行/作者/依赖、坏 JAR 不崩溃、world 空目录 4 项）。
  - Rust 源码现约 **3,208 行**（`lib.rs` 647、`projection.rs` 993、`ping.rs` 569、`mods.rs` 457、`args.rs` 236、`world.rs` 201 + 3 CLI 105）。
- **模组页升级（对齐 Axolotl / HMCL / Prism 的模组信息）**：实例详情「模组」页签每行显示真实名称 + 版本徽章 + loader 徽章 + 作者 + 文件名/大小/启停 + 两行简介 + 声明的必需依赖。新增**依赖检查横幅**：汇总启用模组的 `id` 与 `provides`，检查每个 `mandatory` 依赖是否被提供（排除 Minecraft/Java/加载器等已在 Rust 解析时过滤的伪依赖，并识别 Fabric API 聚合包内嵌的 `fabric-*` / `quilt-*` 子模块、Fabric Loader 内置 MixinExtras、Xaero 两模组自带的 xaerolib、WorldEdit 自带协议 id 等捆绑提供者）；缺前置时以警示色 chip 列出「X 需要 Y」，没有缺失时显示绿色通过条。实测该 39 模组实例显示「依赖检查：已解析 39 个启用模组的元数据…没有发现缺少的必需前置」，未出现误报。
- **设置页「维护 · 测速 · 更新」区回归**（`WebShell/WebBridge.Maintenance.cs`，对应旧 Avalonia SettingsPage 的按钮）
  - **下载源测速** `app.speedTest` → `SpeedTest.TestAllAsync()`：用同一份版本清单小文件测官方 / BMCLAPI / MCIM 的首字节延迟与估算速度并显示每行 `Describe()`；实测「官方：1334 ms；BMCLAPI：1932 ms；MCIM：失败（HTTP 404）」如实显示。
  - **清理启动器缓存** `app.cleanCache {scope:"launcher"}` → `CacheCleaner.CleanLauncherCacheAsync()`；实测清理 281 个文件 / 8.36 MB（仅缓存目录里的可再生成文件，不碰存档 / 实例）。后端也支持 `scope:"game"`（`CleanGameCacheAsync(instances)`，默认保留最近 7 天）。
  - **检查更新** `app.checkUpdate` → `UpdateChecker.CheckAsync()`（GitHub Releases 多源 / 代理，20 秒超时）；实测返回「当前已是最新或较新版本（5.4.0，最新 tag 见返回）」，有新版本时给出下载链接。
  - **目录快捷入口** `app.openDir {which:"data"|"logs"|"cache"|"skins"}`：打开数据 / 日志 / 缓存 / 皮肤目录。
- **版本与文档**：版本号 5.4.0；`_research/launchers/README.md` 更新仓库表；新增 `_research/launchers/GAP-ANALYSIS.md`（差距矩阵 + 已完成 + 仍缺项 + 路线）。
- **语言占比现状（如实）**：Rust 约 3,208 行 ≈ 3.9%，Java 约 2,681 行 ≈ 3.2%，C# 约 68,925 行 ≈ 83%（大头仍是尚未删除的旧 Avalonia 界面），前端 Vue/TS/CSS 约 7,772 行 ≈ 9.4%，其余 C/XAML/PS 等。本轮把「世界列表、服务器列表、模组元数据与依赖信息」这些实例/首页主数据读取搬进了 Rust；**账号、下载、服务端管理、联机、助手、UI 壳仍为 C#**，整体仍未达到 Axolotl 的 Rust 主体。`GAP-ANALYSIS.md` 第 2 节列了下一批可搬迁的服务与仍未对齐的大功能（真实方块级种子地图 / 地下 3D、HTTP/2 分段下载引擎、截图页与世界管理、旧版纯外观设置项等）。
### 5.3.0

**区块编辑器迁到 Java 引擎（对标 MCA Selector 的方块编辑）· Rust 原生核心扩到服务器 SRV 探测与启动参数展开 · Alex 细臂补全 · 缓存一致性修复**

- **区块编辑器：真正的 Java 引擎（`native/java/qc-mca` → `Assets/java/qc-mca.jar`）**
  - 纯 Java 8 兼容、**零第三方依赖**：自写 Anvil `RegionFile`、`Nbt` 读写、`Json`、`ChunkEngine`（常驻会话）、`ChunkOps`（区块操作）。逻辑与 MCA Selector 同类：按 region 读写区块、按 section 调色板 / 压缩位数据改方块与 NBT、写前备份到 `<存档>/backups/`、出错回滚、多步撤销栈、剪贴板可旋转 / 镜像。
  - 常驻进程协议：`qc-mca.jar session <regionDir> <worldDir>`，stdin/stdout 按行 JSON。C# 侧 `McaJavaSession`（`WebShell/McaJava.cs`）按“维度 region 目录”维护持久 Java 会话，`WebBridge.ChunkJava.cs` 把桥接动作路由过去：`chunk.load`、`chunk.op`（copy / cut / paste + 旋转镜像 / regen / air）、`chunk.undo`、`chunk.filter`、`chunk.transform`（全部 14 种字段修改）。
  - 回退与一致性：找不到 Java / jar 缺失 / `QC_NO_MCA_JAVA=1` / 请求发出前会话已失联时安全回退 C# `ChunkMap`；两个引擎各自缓存，Java 写盘后作废 C# 缓存，C# 写盘后关闭 Java 会话；C# 手里还有未撤销历史时优先让 C# 走完撤销，避免丢历史。
  - **实测（QC-Test-World 测试副本，5.3.0 构建）**：`chunk.load` 返回 `engine=java`、2023 个区块；`chunk.filter`（status=full）返回 `engine=java`、534 个；`chunk.transform` `inhabitedTime=123456` 对 2 个区块返回 `engine=java, changed=2, canUndo=true`，再 filter 命中 2 个，`chunk.undo` 后命中 0 个；`chunk.op` copy 1 个区块 → 粘贴到 (-4,-12) `rot90` → `engine=java` 顺时针旋转 90° 成功 → 继续 transform → 连续两次 undo 均 `engine=java` 成功。C# 回退路径 `--chunk-selftest` 仍 exit 0（10 步全过）。
  - 重新编译：`pwsh -File native\java\qc-mca\build.ps1`（要求 `javac` / `jar`，`--release 8`），产出自动复制到 `src\Quartzcraft\Assets\java\qc-mca.jar`；中间 `.class` / `dist` 已加入 `.gitignore`。
- **Rust 原生核心 `breeze-core` 0.4.0（`native/breeze-core` → `breeze_core.dll`，随 exe 发布）**
  - 已有（5.2.3）：真实存档选区分析（矿石 / 容器 / 战利品表 / 物品 / 实体统计，`engine:"rust"`）；投影解析（Litematica / Sponge v1–v3 / 结构方块 / MCEdit，含实体列表，前端用彩色标记盒显示实体位置）。
  - **服务器探测 `breeze_server_ping`（新增）**：自行组装 DNS SRV 查询（`_minecraft._tcp.<域名>`，UDP 优先 223.5.5.5 / 119.29.29.29 / 8.8.8.8 / 1.1.1.1，单解析器 2×450ms）→ 取 SRV 目标主机与端口；无 SRV 回退 A/AAAA。TCP 解析 **IPv4 优先**、多个地址分摊剩余预算，整个探测放进工作线程做**硬超时**（`probe_with_hard_timeout`，总预算 8 秒），避免系统 DNS 或首个不可达 IPv6 把在线服务器误判成超时/关服。错误分类中文说明（超时 / 拒绝连接 / 域名解析失败 / 服务器关闭连接…）。C# `servers.ping` 优先走 Rust，失败回退旧 C# 直连（无 SRV）。
  - **实测**：`qc-ping.exe "www.hypixel.net"` → `ok=true, srv=true, resolvedHost=mc.hypixel.net:25565, online=23197/200000, version=Requires MC 1.8 / 1.21, latency≈0.7s`；应用桥 `servers.ping {address:"www.hypixel.net"}` 返回 `engine:"breeze-core 0.4.0 (rust)"`、`online=23211`。首页「固定服务器」实测显示 `www.hypixel.net 开服 · 在线 23206/200000 · 731 ms · SRV → mc.hypixel.net:25565`。
  - **关于另外两台保存的服务器（如实）**：`服务器列表.dat` 里保存的原文是 `mcserverximu.xyz`（没有 `mcserver` 后面的点）和 `mc.mchsj.top`。前者本机 DNS 返回 NXDOMAIN / SERVFAIL；后者没有 A 记录，SRV 指向 `be.mchsj.top:21328`，TCP 连接被拒绝（`ECONNREFUSED`，本机网络与该主机之间连不上，Node 独立探测结果一致）。这两台在本机网络下确实无法完成 SLP 握手，不是显示逻辑把在线当关服；界面现在只在 SLP 真正返回时显示「开服 · 在线 N/M」，连不上时明确显示**「无法连接 · 具体原因」**（不再武断写「关服」）。若你那边能直连它们（或把地址改成带点的 `mcserver.ximu.xyz`），状态会自动变为开服。
  - **启动参数展开 `breeze_expand_arguments`（新增）**：`LaunchService.ExpandArguments` 优先调用 Rust 做 `rules` 求值（os.name / os.version / os.arch / features allow+disallow）与 `${key}` / `${key:-默认值}` / 嵌套 / 非法 key / 大小写敏感等占位符展开；原生不可用或 `QC_NO_RUST_CORE=1` 时回退原 C# 实现。新增 `--args-selftest` 对照自检：6 组用例（典型 JVM 参数 13 项、典型游戏参数 25 项、占位符边界 24 项、规则边界 10 项、空列表、全部被规则挡掉）**Rust 与 C# 逐项一致，6 通过 / 0 失败**。
  - `cargo test --release`：**14 个单元测试全部通过**（args 6、ping 地址解析 / SRV 组包与解析 4、projection 2、area 2 等）；`qc-area` / `qc-proj` / `qc-ping` 三个独立 CLI 可直接验证。Rust 0.4.0 目前源码约 2,510 行（`lib.rs` 607、`projection.rs` 993、`ping.rs` 569、`args.rs` 236 + 3 个 CLI 105）。
- **皮肤：Alex 细臂（3px）补全**：预览支持粗臂（经典 4px，手臂中心 ±6）/ 细臂（纤细 3px，中心 ±5.5），细臂贴图 UV 按 3×4 展开重新计算；每张皮肤可单独切换并持久化到 `Settings.SkinModels`；`skin.setModel` 桥接、应用到账号时使用皮肤当前粗细（覆盖 Mojang variant）；`skin.list / skin.preview` 返回 `model`。实测把内置史蒂夫切 slim 后 `skin.list` 回读 `史蒂夫[slim]`，再切回 classic 成功；各页面巡览无 console error。
- **投影**：半透明四边形单独通道，每帧按到相机距离从远到近重排索引（修复水中 / 玻璃重叠视差错乱）；Rust 解析的实体用彩色标记盒 + 实体种类统计面板显示（金＝展示类、蓝＝盔甲架/玩家、绿＝友好生物、紫＝水生/史莱姆、红＝其它；最多 4000 个标记，不绘制生物模型）。
- **区块编辑缓存一致性（重要修复）**：`ChunkMap` 摘要缓存升级 **QCC4**：之前缓存只存 `full/partial` 一位，命中缓存后状态被压成 `minecraft:partial`、实体数 / 方块实体数归零、最后更新 / 数据版本丢失，导致撤销 / 二次打开与真实区块不符。现按原文保存状态字符串表 + dataVersion + entityCount + blockEntityCount；每次 Save / Restore / 回滚后按 region 删除旧缓存文件（避免 Windows 时间戳粒度导致同长度文件撞旧键）。
- **按用户反馈修正图标语义与加载器图标**
  - 首页四张卡（最近游玩 / 固定世界 / 固定服务器 / 游戏日历）恢复为通用功能图标，不再把版本类型方块贴到功能卡上。
  - 版本类型图标按指定语义使用旧版自带的等距方块：**草方块 = 正式版、金块 = 愚人节版（2.0 / 15w14a / 1.RV-Pre1 / 3D Shareware v1.34 / 20w14infinite / 22w13oneblockatatime / 23w13a_or_b / 24w14potato / 25w14craftmine 等）、命令方块 = 快照、原石 = 远古版（alpha / beta / infdev 等）**；`versionIcons.ts` 统一判定，安装版本列表每个版本显示对应方块图标 + 中文类型徽章（愚人节版 / 快照 / 远古版 / 正式版），实例库卡片版本号旁显示对应方块图标。
  - **Fabric 图标显示不全修复**：之前 `.inst-icon img` 规则因样式文本里的换行被写成了字面 `\n` 没有生效，128×128 的 Fabric 图标在 40×40 的图标框里被裁剪；现拆成真实规则（30×30，详情大头像 36×36，`object-fit: contain`），三个实例卡片图标完整显示；安装页加载器按钮也带旧版迁来的 Fabric / Quilt / Forge / NeoForge / 原版（草方块）图标。

**语言占比现状（如实）**：Rust 约 2,510 行 / 约 3%，Java 约 2,760 行 / 约 3.3%，C# 仍约 84%（包含大量保留的旧 Avalonia 界面），Vue 约 8.7%，TS/CSS/C 等其余。距离 Axolotl 的 Rust ~40% 仍很远；本次把区块编辑器核心与计算密集模块（选区分析、投影解析、服务器探测、参数展开）搬出了 C#，但**启动、账号、下载、实例管理、服务器管理、助手等主体服务仍未迁移到 Rust**，宿主仍是 C# Avalonia + WebView2 + Vue（GPU 渲染由 WebView2/ANGLE 硬件加速承担，5.2.3 已实测 NVIDIA D3D11）。完整迁移见后续路线：先把无 UI 的服务做成 Rust 库（HTTP/下载 / 认证 / 实例），再替换 Avalonia 壳为 Tauri。
### 5.2.3

**Java 安装改回 JDK · Rust 原生核心接手选区分析与投影解析 · 硬件 GPU 渲染实测 · 首帧就绪后才显示窗口**

- **Java 安装恢复为 JDK（不是 JRE）**：`JavaInstaller` 的 Adoptium `image_type` 与下载目录改回 `jdk`；清华 TUNA 镜像 `/Adoptium/{major}/jdk/x64/windows/{文件}` 优先 → Adoptium 官方 GitHub 回退，下载结果过小（< 4 MB）自动重试；本机 Java 检测不变。
- **Rust 原生核心 `native/breeze-core`**（cdylib；C# 用 P/Invoke 优先调用，DLL 缺失、调用失败、解析失败或设置 `QC_NO_RUST_CORE=1` 时自动回退原 C# 实现）：
  - **区块选区分析**（`chunk.areaAnalyze`）：Rust 直接读 `region/*.mca`、解压、解析 NBT、按 section 调色板解码并统计矿石 / 容器（坐标、`LootTable`、物品）/ 实体。真实存档 AureliaTest 的 256 个区块实测：**51,884 个矿石**（copper_ore 12,976、coal_ore 11,785、iron_ore 7,352、deepslate_redstone_ore 4,781、deepslate_iron_ore 3,933、deepslate_gold_ore 3,219、deepslate_diamond_ore 2,088…）、2 个带 `chests/simple_dungeon` 的箱子、3 个方块实体、0 个实体，返回 `engine:"rust"`，约 70–110 ms；与 C# 回退路径逐项一致。
  - **投影解析**（`projection.load` / `projection.pick` / `projection.loadBytes`）：Litematica、Sponge v1–v3、结构方块、MCEdit 四种格式改由 Rust 解析，输出尺寸、调色板、材料统计与 gzip 压缩的方块索引；颜色与格式名仍在 C# 侧补齐，前端字段不变。6 个测试文件（big.schem 96×40×96、house.schem、test-bed.schem、test.litematic、test.schem、test.schematic）与 C# `ProjectionLoader` 逐项对比：方块数组逐元素 **0 差异**（368,640 / 2,925 / 5,054 / 5,746 / 405 / 17,640 格），调色板、颜色、材料排序全部一致；投影页 house 3D 预览正常；损坏文件仍返回原来的中文错误文案。
  - **构建与验证**：`cd native/breeze-core && cargo build --release`，把 `target/release/breeze_core.dll` 复制到 `src/Quartzcraft/native/`（csproj 自动随生成输出）；`cargo test --release` 4 个单元测试通过；`qc-area`（选区分析）与 `qc-proj`（投影解析）两个 CLI 可独立运行验证。
  - **Rust 占比现状（如实）**：按仓库内代码行数统计，Rust 约 2,200 行 / 6 个文件，占约 2.5%；C# 约 85%（大部分是保留的旧版 Avalonia 界面），Vue 约 8.6%，其余为 TS / CSS / XAML / C 等。离 Axolotl 约 40% Rust 仍很远：原生核心目前只接手了计算密集的两块，启动、下载、安装、账号等后端服务仍在 C#，后续继续往 `breeze-core` 迁。
- **GPU 渲染实测（已是硬件 GPU 加速，无需再改）**：WebView2 显式带 `--enable-gpu-rasterization --ignore-gpu-blocklist --enable-zero-copy`，Avalonia 壳 `RenderingMode = AngleEgl → Software`；通过 CDP 实测 WebGL renderer 为 `ANGLE (NVIDIA, NVIDIA GeForce GTX 1050 Ti (0x00001C82) Direct3D11 vs_5_0 ps_5_0, D3D11)`，`navigator.gpu` 存在——3D 预览（投影 / 种子地图 / 皮肤）都走这块硬件 GPU。
- **首帧就绪后再显示窗口**（参照 Axolotl 的 frontend_ready）：窗口初始透明，前端在初始化完成、首页数据到齐（最多等 1.2 秒）、DOM 更新并画出一帧后发 `ui.ready`，C# 收到才显示窗口；「等一帧」用双 rAF 与 120 ms 定时器赛跑，防止窗口不可见时 rAF 被节流拖住；C# 另有 1.5 秒兜底，前端脚本报错也不会卡在透明窗口。实测冷启动约 3.2–4.1 秒显示（WebView2 浏览器进程 + 378 KB 脚本冷启动约占 2 秒），窗口出现时首页四卡已是真实内容，不再先闪空白 / 白屏；各阶段耗时记在 `window.__qcBoot`，C# 日志记「首帧已就绪，显示窗口（ui.ready，启动耗时 X ms）」。
- 首页四卡头部使用通用功能图标（不再把版本类型方块贴到功能卡上）；实例库卡片保留版本类型方块图标（草方块 = 正式版等，`versionIcons.ts`）与加载器图标。

> 5.2.0 段「未完成的大项」现状：① 仍是 C# Avalonia 壳 + WebView2 + Vue 3（新增 Rust 原生核心承担计算密集部分，未整体改成 Rust / Tauri）；② 区块编辑器仍没有用 Java 重写，种子地图 3D 仍不是逐方块真实生成；④ Rust 占比仍低（约 2.5%）但原生核心已接入两块；⑤ 皮肤像素编辑器已在 5.2.1 迁移，Alex 细臂仍未做；⑥⑦⑧ 不变。

### 5.2.2

- 种子地图右键区域分析面板底部增加「区块编辑 → 分析选区」直达按钮：导入真实存档后可在区块编辑里对选区做真实的矿石 / 容器 / 战利品统计（纯种子仍不估算）。
- 投影：拖入文件但浏览器拿不到完整路径时走字节兜底加载，显示名称还原为用户拖入的原文件名（去掉缓存文件随机前缀）。
- 首页最近游玩：若 PlayLog 里只剩已删除实例的记录，回退显示当前实例列表（不再出现空白 / 点不动的卡片）。
- 5.2.1 的 Terracotta Gitee 源已在发布版上验证：自动下载 + 解压安装 5.9 秒、启动 1.1 秒；详见 5.2.1 段。
### 5.2.1

- **区块编辑新增「分析选区」（真实存档 NBT · 只读）**：选中若干区块后点「分析矿石与战利品」，后端 `chunk.areaAnalyze` 读取真实区块的 `block_states` 调色板与压缩位数据，统计各类**矿石方块数量**（`*_ore`、远古残骸等，含深层变种）、**容器**（箱子 / 桶 / 漏斗 / 熔炉 / 发射器 / 投掷器 / 烟熏炉 / 酿造台 / 潜影盒 / 试炼刷怪笼 / 宝库等）的坐标、`LootTable`（如 `chests/simple_dungeon`）与容器内 `Items`，并统计实体 / 方块实体数量。纯只读、不修改存档；一次最多 4096 个区块。**实测**（只读导入真实存档「新的世界」，未写入）：(-13…-7, -33…-29) 共 35 个区块读到 10,114 个矿石（coal_ore 2445、copper_ore 2152、iron_ore 1382、deepslate_redstone_ore 960、deepslate_diamond_ore 690…），1 个容器 `chest @(-176,-26,-483)` 带 `chests/simple_dungeon` 战利品表，2 个方块实体。这是真实方块级数据；种子地图的纯种子右键框选仍不做矿石 / 战利品估算（没有读取存档上下文）。
- **联机：Terracotta 自动安装已恢复稳定（按 Axolotl 的 Gitee 源优先）**。用发布版 5.2.1 全新数据目录实测：`link.action install` 在 GitHub API 403 时自动按命名规则兜底，下载 URL 变成 Gitee 发行镜像（实测 Gitee 1.88 MB/s、8,135,914 字节 4.3 秒下完；此前 gh-proxy 镜像 27 KB/s 还会停住），**5.9 秒完成下载 + 解压 + 安装**，`link.status installed=true`；`start {player:"QCTest"}` 1.1 秒后 `running=true`、状态「待机中」，`stop` 后进程退出、`running=false`。房间创建仍要求游戏内先对局域网开放（本轮未在游戏内开房）。
- **皮肤：像素编辑器迁移到新版**（旧版 `SkinEditorDialog` 的对应）：在皮肤预览下方点「像素编辑…」打开 64×64 像素画布（棋盘格透明底），左键涂色 / 橡皮擦除、右键吸管取色、20 个调色板色块 + 自定义颜色、最多 30 步撤销、清空／从原皮肤重置；「保存为新皮肤」把画布导出 PNG 经 `skin.saveEdited` 写入皮肤目录并加入列表（不覆盖同名旧皮肤，自动生成「名字 (1)」），随后可直接设为当前皮肤或生成资源包。Alex 细臂（3px）预览仍未做。
- **投影：透明液体 / 玻璃真正使用混合渲染**。渲染器为每个调色板条目算透明度（水 / 气泡柱 0.74、岩浆 0.90、冰 0.78、粘液 / 蜂蜜块 0.80、玻璃 / 染色玻璃 / 玻璃板 0.60、下界 / 末地传送门 0.55，其余 1.0），顶点着色器新增 `aAlpha` 属性，片元输出 `vec4(c, vAlpha)`，WebGL 开启 `BLEND`（SRC_ALPHA / ONE_MINUS_SRC_ALPHA）；配合上一版的液面高度（源 14/16 高、每级下降 1/8、下落 ≥8 满高）玻璃窗可以透视、水 / 岩浆不再是实心不透明方块。仍不做透明面从远到近排序（极端重叠可能略有瑕疵）。
- **首页游戏日历可点选某一天**：选中格高亮描边，卡片底部显示该天真实 `PlayLog.Sessions` 各实例游玩分钟明细（如「12 月 20 日：QC-Remap-Test 2 分钟」）；没有记录显示「这天没有游玩记录」。
- **参考源码补齐**：`_research/launchers/PCL-Living-Fork` 通过 GitHub API 选择性下载了 214 个核心源码文件（`PCLLF.WorldPreview.Core` 全部 30 个：Anvil 读档、ChunkDecoder、Seed/CubiomesBridge、VoxelEngine、Worker/WorldGenRuntime；`PCLLF.WorldPreview.Wpf` 10、`SchematicKit` 20、`PCLLF.Agent.Core` 23、部分 `PCLLF.WPF.Core`、`docs` 55、`licenses` 40）；因 GitHub 连接被重置 / 免认证限流，没有拉全 `modern/classic/PCLCS/presentation` 全量树（说明已写入该目录 README）。关键结论：PCL-LF 的方块级 3D 来自「cubiomes 生成近似地形」+「可选的嵌入式真实世界生成 worker（需客户端 / Java 资源）」两层，`SchematicKit` 用官方方块模型 / 贴图集做体素预览——这也是后续要继续追平方块级 3D 的方向。
- 修正 5.2.0 说明中「透明液体仍按不透明方式绘制」：5.2.1 起已改为 alpha 混合（见上）。
### 5.2.0

**界面重排（纯图标侧栏 · 独立账号 / 新闻页 · 新首页）· 种子地图 / 投影 · 皮肤 3D · 官方登录开箱进入设备码 · Breez Agent 无模型可用**

> 参考源码副本在研发目录 `E:\新建文件夹 (8)\_research\launchers`（Axolotl、HMCL、PCL-Living-Fork、PCL2-Upstream），结论笔记见其中 `README.md`；参考源码不参与构建、不随安装包分发，本项目未复制其 GPL 代码或第三方版权图标。

- **外壳 / 导航（对照 Axolotl 的观感，自写 Vue 实现）**
  - 侧边栏折叠为 **60 px 纯图标栏**；鼠标悬停在图标上显示模块名（自绘 tooltip，不挡操作）；选中模块的指示块由圆形改为**圆角正方形**，随页面切换用带回弹的弹性位移动画滑动；页面切换淡入上浮。原「更多」里的全部模块直接展开回侧栏，右栏（账号）移除。
  - 标题栏仍显示当前账号胶囊（头像 + 名字 + 正版 / 离线小标签），点击进入独立的「账号管理」页。
  - **新闻**成为独立页面（最新版本亮点、使用提示、参考与致谢）。
- **账号管理（独立页）**
  - 每个账号一张**卡牌**：头像 → 名字 → 正版 / 离线属性（含过期提示、UUID）；按最近使用排序（本机使用时间 + 当前账号优先），当前账号高亮；卡牌错落分散堆叠，点击切换。离线账号添加、微软设备码登录在同一页。
- **微软正版登录：默认不再需要用户申请 Azure 客户端**
  - 从 Axolotl 源码确认其使用一个公开桌面 OAuth 客户端；5.2.0 在 `AccountService.DefaultMicrosoftClientId` 内置同一个公开客户端 ID 作为默认值（设置里仍可覆盖成自己的 Azure ID）。
  - **实测**：不改任何配置，`auth.start` 1.7 秒内拿到真实设备码与 `https://www.microsoft.com/link` 链接（900 秒有效）；端点联通。**未完成**：账号所有者在浏览器输入设备码这一步（无账号凭据），所以没有真实正版账号入库。
- **首页重构**
  - 顶部问候语（按时段）+ 日期 / 当前实例 + 启动 / 停止按钮；下方 **田字 2×2** 四张长方形卡片：
    1. **最近游玩**：优先取 `PlayLog.Sessions` 真实游玩记录（日期、时长、实例），没有记录才退回最近修改的实例；点击直接启动。
    2. **固定世界**：跨实例扫描存档（带 level.dat 图标），★ 固定 / 取消（localStorage），点卡片带 `--quickPlayWorld` 直接进入该存档。
    3. **固定服务器**：读取各实例 `servers.dat`，新实现 Minecraft **SLP 状态 Ping**（`WebBridge.Ping.cs`：handshake + status、4 秒超时、解析 `players.online/max`、版本、MOTD、延迟），每 20 秒刷新，显示**实时在线人数 + 开服 / 关服**；★ 固定、点▶进入服务器。用本机假 SLP 服务器实测返回 `online 7 / max 20 / QC Dummy 1.21.11 / 37ms`；本机保存的几个公网地址因网络/DNS 均显示关服并附原因。
    4. **游戏日历**：真实 `PlayLog.Days` 当月热力图（周一起始），显示每日游玩分钟数、本月游玩天数与总时长。
- **设置页回归**
  - 分组：外观 · **Java 与内存**（合并）· 启动与安装 · 下载 · 更新 · 账号与密钥 · Breez Agent · 关于。
  - **Java 与内存**：本机 Java 列表（`java.list` 调 `JavaService.DiscoverAsync`；实测列出 Java 25 与三个 Java 8）+「重新检测」；**直接在设置里下载 Java**（Temurin，`java.install` → `JavaInstaller.InstallAsync`，写入启动器数据目录并自动刷新，进度经 `java.log` 事件）；指定某个 Java / 恢复自动选择；最大 / 最小内存、智能内存、缺少 Java 自动下载、JVM 参数、游戏参数。
  - 启动与安装：全屏、显示游戏控制台、启动前检查完整性、检查游戏文件版本、游戏目录列表 + 添加目录。更新：检查提示、自动更新、自动更新资源、自定义更新源。下载：下载源、线程数、限速、CurseForge Key 等沿用。新增可写字段全部进 `settings.update` 白名单并回显。
  - 未迁移：旧版自绘壁纸 / 亚克力 / 面板透明度 / 窗口等比缩放等只对 Avalonia 旧窗口有效的纯渲染项（WebView 新界面不读取它们），以及皮肤像素编辑器。
- **种子地图布局重构**
  - 顶部压缩为**一行较小的操作区**（版本、种子、缩放、中心 X/Z、出生点、1:1 方块级、巨型群系、维度、显示结构、状态、重新生成）；地图卡片几乎占满剩余高度，按可用空间取最大正方形居中；结构筛选 / 当前视图列表收进可开关的右侧**浮层抽屉**，不再挤占地图宽度。
  - **1:1 方块级**按钮：切到 1:1 —— 2D 每像素 = 1 方块；3D 网格每格 = 1 方块（高度仍是 cubiomes 1:4 噪声采样展开）。3D 渲染一次 256×256 高度网格。
  - **选坐标按 V 进入 3D**：2D 左键点选坐标（橙色标记 + 标签），按 **V** 以该坐标为中心重新渲染并直接把第一人称相机放到该坐标的地表上方（高度取高度网格），HUD 显示绝对世界 X / Z / 估算高度；已在 3D 时再按 V 直接飞回该坐标。实测：点选 (-332, 202) → V → 3D 视图落在该处地表。
  - **右键拖拽框选区域分析**：在地图上按住右键拖出矩形 → 显示框选范围坐标、**真实规模（方块数 × × 区块数）**、地图显示像素尺寸、**框内结构预览（类型图标 + 坐标，来自当前视图结构筛选）**。框选会随地图重绘保留。**矿石统计 / 宝箱战利品**：纯种子估算没有可靠数据来源，界面如实说明需真实世界生成数据，不编造；真实 NBT 数据仍走区块编辑器 / 存档。
  - **结构图标改用官方方块贴图**：新 `seedmap.structureIcons` 从本地客户端 jar（或官方资源缓存）取官方贴图，按结构类型拼成 16×16 徽章（村庄=红砖、下界要塞=下界砖、堡垒=镀金黑石、远古城市=幽匿、末地城=紫珀、要塞=石砖…）；缺 jar 时退回纯色块，不再使用手绘 SVG 线条（保留为兜底）。图标随客户端版本一致，无第三方版权素材。
- **投影 / 原理图预览（修严重 bug + 渲染增强）**
  - **修复拖入窗口显示"正在下载"并自动打开 Axolotl 的 bug**：根因是新版前端没有任何 drop 处理，WebView2 默认把拖入文件当外部拖放任其落到系统文件关联（本机 `.litematic/.schem/.schematic` 关联到 `AxolotlSchematic` → `D:\Axolotl Launcher.exe`）。修复：`AllowExternalDrop=true` + `NavigationStarting` 只允许 `https://breeze.local/`；前端全局捕获 `dragover/drop` 并 `preventDefault`；能取到路径就直接 `projection.load`，取不到路径（或拿不到完整路径）就把文件字节读成 base64 走新 `projection.loadBytes`（落到缓存目录再加载）；非投影扩展名给出提示而不外抛；投影页监听打开事件并消费 `state.pendingProjection`。合成 `File` drop 实测：拖入 `.schem` 字节后直接载入 3D 预览（不再出现下载任务 / 不调用外部程序）。
  - **修复调色板 0/1 基错位**：后端方块 ID 从 1 起（0=空气）而调色板数组从 0 起，旧渲染把最后一个方块当空气、所有材质 / 色调错一位（单位素投影甚至完全不可见）。统一减 1 后，示例 house 正常显示 15×13×15、1016 方块、4768 面。
  - **不完整方块 / 流体近似几何**：渲染器从「每块固定整立方体」改为按调色板名称 / blockstate 生成盒模型：台阶（上 / 下半、双）、楼梯（朝向 + 上半）、栅栏、墙、玻璃板 / 铁栏杆、活板门（开 / 关）、地毯、雪层（layers）、压力板、门 / 栅栏门、箱子 / 末影箱 / 陷阱箱、床、耕地 / 土径、附魔台 / 末地传送门框架、蛋糕、酿造台 / 炼药锅 / 漏斗 / 铁砧 / 堆肥桶 / 讲台、火把、花 / 树苗 / 矮草等；**水 / 岩浆按 level 降低液面**（下落 / level≥8 满高）。不透明整方块才剔除相邻面，避免把台阶 / 玻璃的面剔掉；材质 UV 仍按面取顶 / 底 / 侧。
  - 边界：仅按方块名 + 常见属性近似，不含完整方块状态模型 / 连接（栅栏不连成条、楼梯不做拐角）；**实体与方块实体 NBT 仍未解析或绘制**（与 Axolotl 投影预览相同边界：它也只保留数据、不渲染实体模型）；透明液体仍按不透明方式绘制。
- **皮肤页补全**
  - 新增**可旋转 3D 角色预览**（Canvas 2D 纹理映射，不依赖第三方库）：头 / 身体 / 左右臂 / 左右腿 + 64×64 第二层帽子 / 衣服 / 袖子 / 裤腿；按住拖动改变 yaw / pitch、滚轮缩放、重置视角、可展开原始 64×64 贴图核对；64×32 自动跳过越界第二层。实测内置 Steve 与获取的 Notch 皮肤均完整绘制（含头部）。
  - 新增 **获取正版皮肤**（按正版游戏名 → `MojangSkinClient.FetchAsync` 查 UUID、皮肤 / 披风地址并下载 PNG → `Skins.ImportDownloaded` 入库）：实测 Notch 成功（UUID 069a79f4-…，0.5 KB，经典模型）。
  - 新增 **应用到当前账号**（把该正版皮肤的 SkinUrl / CapeUrl / SkinModel 写入当前账号并 `Accounts.Save()`）：实测对离线测试账号成功写入 Notch 皮肤 URL。
  - 新增 **生成离线皮肤资源包**（`OfflineSkinPack.CreateAsync` 写进当前实例 `resourcepacks`，进游戏启用即可；复用旧版已验证服务）。
  - 仍是 2D / 简单盒体预览，未迁旧版像素编辑器（SkinEditorDialog）与 Alex 细臂（3px）。
- **Blaze / Breeze 助手 → Breez Agent**
  - 全部界面 / 桥接 / 设置文案更名 Breez Agent；侧栏为星芒图标。
  - **默认提供方改为 `local`（不联网、无模型）**：不配置任何模型也能正常回答——新增内置离线 FAQ（能做什么、种子地图、区块编辑、投影、皮肤、启动失败排查、账号 / 正版、新闻、设置、3D / 方块级、内存等）；FAQ 在本地动作前分流（带明确动作意图的如「该分多少内存」「检查 Java」仍优先真实执行）。实测：「区块编辑怎么用」「种子地图怎么玩」「投影怎么打开」「皮肤怎么导入」「启动失败怎么办」得到对应说明（`handled=false, offline=true`）；「检查 Java」→ 真实列出 4 个 Java；「该分多少内存」→ 按 21 个模组 / 15.9G 给出 6656 MB。
  - 设置页「模型提供方」默认显示「仅本地指令（不联网）」，想闲聊或复杂分析时再选在线 / 本地模型（保留 LLM7 / Pollinations / OpenRouter 等与错误中文化）。
- **安装 / 联机 / 实例**
  - 安装版本页只有「安装全新版本」与「导入已有版本」两个入口（核对无第三入口）。
  - 联机页精简为状态条 +「安装陶瓦」（未安装时）+ 启动后并列的「创建房间」「加入房间」两张选项卡（含「导入本地包…」兜底）；Terracotta 下载增加 **Gitee 发行镜像优先**（Axolotl 做法），再依次 gh-proxy 镜像与直连。后端房间接口未改。
  - 实例详情新增「**原理图**」页签：列出实例 `schematics/` 下的 .litematic / .schem / .schematic / .nbt，点击「在 3D 中打开」跳到投影页自动加载。
  - 旧版自带的 **Fabric / Forge / NeoForge / Quilt 加载器图标**与等距方块图标（草方块 = 正式版、命令方块 = 快照、金块、原石）复制到 `web/app/public/legacy-icons` 并接入新版：实例列表 / 详情卡片按加载器显示官方 logo，首页四卡头部使用等距方块图标；`BlockTextures` 增加 gold_block / command_block / ancient_debris 等官方贴图映射供首页与种子图使用。
- **启动 / 渲染**
  - 窗口构造时 `Opacity=0`，等 WebView `NavigationCompleted` 成功后再延时 60 ms 显示（失败兜底路径立即显示）→ 消除启动时先闪纯白 / 空窗口；WebView2 环境追加 `--enable-gpu-rasterization --ignore-gpu-blocklist --enable-zero-copy`（Axolotl 的 Tauri 也是 WebView2 / Chromium GPU 渲染，默认硬件加速；无 wgpu）。
  - 说明：Axolotl 仓库中不存在名为 "QF" 的模块；其启动响应改进来自「窗口隐藏 → 前端双 rAF 后 frontend_ready → 才显示窗口并延后后台同步 / 清理 / 翻译预载」。我们只落了首帧显示与 GPU 开关，**尚未**做 frontend_ready 门控与轻量模式。
- **网易中国版服务器：可行性结论**（已写入网易服务器页说明）
  - 现有 `NetEaseService` 只是地址书签：Java 版用普通 `--server` 参数尝试连接，不处理网易协议。网易中国版服务器有独立的账号认证 / 协议，普通正版 / 离线登录直连会被拒绝；要进入需修改客户端、注入或绕过其登录校验（所谓"脱壳 / 过检"），属于绕过第三方服务认证、违反网易用户协议，且随版本更新极易失效；**结论：不做**。可行路径是网易官方启动器进网易服，或本项目服务器 / 联机页连普通 Java 版服务器 / 自建服务端。基岩版书签只会打开已安装的 Minecraft 基岩版，不自动进服。
- **参考源码与差距（如实）**
  - 已在 `E:\新建文件夹 (8)\_research\launchers` 放入 Axolotl（2026-12-19 `fe618c5`，depth 1）、HMCL（`3d69006`）、PCL2-Upstream（本机）、PCL-Living-Fork（源码，见该目录）；详细对照笔记见 `_research/launchers/README.md`。
  - **未完成的大项**：① 启动器没有从 C# / Avalonia 重写成 Rust / Tauri（仍 C# Avalonia 壳 + WebView2 + Vue 3；GPU 渲染方式与 Axolotl 同为 WebView2，但宿主语言不同）；② 区块编辑器没有用 Java 重写（仍是 C# `ChunkTools` 引擎 + Vue 界面；已确认本机 MCA Selector 2.8 jar 带 headless CLI：select / export / import / delete / change / cache / image，但未集成进本项目，也未自写 Java 版 NBT 引擎）；③ 种子地图 3D 不是逐方块真实世界生成（是 cubiomes 噪声高度 + 1:1 网格；矿石 / 战利品无真实数据源不显示）；④ Rust 语言占比仍未达 5%；⑤ 皮肤像素编辑器 / Alex 细臂未迁；⑥ 旧壁纸 / 亚克力等纯旧窗口外观项未迁；⑦ 匿名免费大模型本轮未重测稳定性（默认改为本地模式，不依赖它们）；⑧ Terracotta 房间端到端与正版登录最终授权仍未由用户完成。
### 5.1.0

**真实感高度图 · 区块编辑对标 MCA Selector · 助手动手 · 旧界面专属能力补齐 · 真实端到端验证**

- **种子地图 3D：噪声高度场（不再是按群系查表）**
  - `cubiomes.dll` 新增导出 `bsm_approx_heights`，调用 cubiomes 的 `mapApproxHeight`：对主世界 1.18+ 的地表密度噪声 + 生物群系深度/尺度参数求地表高度，末地用 `mapEndSurfaceHeight`，1.18 之前用旧的群系深度核。山脉、河谷、海岸线由真实地形噪声算出（实测同一区域高度 36–145 格、按群系估算时只有 52–68）。
  - 海洋 / 河流群系的水面压到海平面 62；输出 `heightsApprox=true` 与 `heightStep`；下界（无高度场）与原生库失败仍回退到按群系估算。材质阈值随真实高度调整（≥120 裸岩、110–120 沙砾）。
  - 说明：这是「近似真实地形高度」（PCL-Living-Fork 缺少客户端 / Java 时的回退地形也是同一算法），不是逐方块世界生成；渲染一次 256×256 约 0.7–0.9 秒。
- **区块编辑：MCA Selector 2.8 风格工具（参考本机安装的 MCA Selector 功能设计，C# / Vue 自写）**
  - **筛选区块**：11 类条件 —— 含有方块 / 结构（短名、前缀、通配符）/ 群系、生成状态、栖息时间、最后更新、数据版本、实体数量、方块实体数量、坐标范围、圆形范围；AND / OR；可选「只在当前选区内找」；结果可「选中匹配 / 追加到选区 / 从选区移除 / 删除匹配区块（走重新生成，仍有备份与撤销）」。筛选统计带缓存，2023 区块首次 ~0.3 s、之后几毫秒。
  - **修改字段**（14 项）：替换方块（按方块 id）、删除实体、删除方块实体、删除结构数据（starts + References，前缀/通配符/全部）、删除 Y 段 section、设置群系、设置生成状态、修复状态（empty→full）、设置栖息时间 / 最后更新 / 数据版本、阻止追溯生成（below_zero_retrogen + full）、强制混合（blending_data + 清高度图 / isLightOn）、清除高度图（由游戏重算）。全部走 `ChunkMap.Transform`：写前备份、异常回滚、整份 region 可撤销；实测设置 InhabitedTime→写入→撤销恢复、dirt→diamond_block 替换后被调色板筛选命中→撤销后恢复。
  - **剪贴板旋转 / 镜像粘贴**：原样、顺时针 90° / 180° / 270°、水平镜像、垂直镜像。section 的 `block_states.data` 按 16×16 平面重排，实体连续坐标与方块实体坐标做对应变换；丢弃光照 / 高度图由游戏重算；只支持 1.16+ 现代 section 格式（旧格式会明确报错）。修复普通粘贴只改 chunk 的 xPos/zPos、不移动实体 / 方块实体坐标的问题（`WithPosition` / `Merge` 现在会按区块差平移位置）。
  - **地图叠加层**：地表方块 / 栖息时间 / 最后更新 / 实体数量 / 方块实体数量 / 数据版本 / 生成状态 / 仅选区高亮，带热力色条与图例；`ChunkSnapshot` 摘要版本升级 QCC3（新增实体 / 方块实体计数）。
  - **选区工具**：全选、反选、清空、导出 CSV、导入 CSV（只选中当前存档里存在的坐标）。
  - `--chunk-selftest` 扩展：调色板 nibble 校验 rot90/180/270、mirrorX/Z 的方块落点、实体与方块实体坐标、WithPosition 平移、筛选匹配、各类字段修改与 merging。实测通过（exit 0）。
- **Breeze 助手：新版界面也能「动手」**
  - `assistant.send` 现在先走旧页面同一套 `AssistantActions`：补前置 / 装模组 / 装版本、检查并安装 Java、启动 / 结束游戏、推荐内存、把内存改成 N、清理缓存、打开目录、换皮肤，全部真实执行；返回 `handled`、动作消息写入会话（role=action + badge），并推送导航事件。未命中时再按提供方走大模型；`local` 提供方为纯本地指令模式。
  - 新增 **LLM7（免费、无需 Key）** 提供方并设为默认（`https://api.llm7.io/v1`，默认模型 `gpt-oss:20b`）；Pollinations 默认模型从无效的 `openai` 改为 `openai-fast`；设置页新增「测试连接」；`invoke` 支持自定义超时（助手动作 10 分钟）。
  - 错误提示：解析提供方 JSON 错误，把 402 / FREE_LIMIT（免费额度：45 秒 1 条，还剩 N 秒）、400 模型无效、401/403、404、5xx 转成中文；网络异常展开 InnerException（TLS 握手、域名解析、连接超时、连接被拒绝）说明原因与建议。不再把裸 SSL 文本或整段 JSON 甩给用户。
  - **诚实说明**：免费匿名大模型的可用性取决于提供方。本轮实测 Pollinations Classic 匿名唯一模型（`openai-fast` / 别名 `openai`）服务端报 400 `Invalid model or alias: "openai/gpt-6-luna:classic"`；LLM7 首次 curl 请求成功（返回 "Hi!"），随后同一网络每日免费额度用尽（429，要求约 24 小时后重试）。因此「匿名免费即开箱即聊」在当前网络未能稳定完成，已用尽可用的无凭据途径；界面如实展示提供方的额度 / 错误说明，本地指令模式不受影响，填自己的 Key（OpenRouter / Groq / Gemini / LLM7 等）或本地 Ollama 即可对话。
- **旧界面专属能力补到新版**
  - **服务器属性 / RCON**：服务器页新增 `server.properties` 原文编辑（保留注释与顺序，运行中禁止保存、下次启动生效）和快捷设置（server-port、MOTD、max-players、online-mode、enable-rcon、rcon.port、rcon.password），一键写入并保存。实测对真实 1.21.11 服务端写入 RCON 配置后启动成功、RCON 连上。
  - **基岩版存档互转**：基岩版页新增 Java→基岩 / 基岩→Java 两个按钮，完整展示 `SaveConverter.Disclaimer`（只迁移种子与生成设置，建筑 / 红石 / 容器 / 实体不保留，源存档不改），输出到新目录并可打开。双向实测成功（注意：当前实现两边输出都是骨架目录，种子 0）。
  - **文件编辑器**：加入语法高亮（C# / JSON / XML·XAML·MSBuild / JS·TS / Java / Python / SQL / Shell / CSS / TOML / YAML / properties / HTML·Vue，超 20 万字符自动关闭），用透明 textarea + 高亮层实现并同步滚动，Tab 插入 4 空格；新增「打开项目文件夹…」（任意项目目录，最多 5 层，跳过 bin/obj/.git 等）、项目 `.csproj` 选择与「编译 (dotnet build) / 发布 (dotnet publish -c Release)」按钮及输出窗口（10 分钟超时）。实测临时项目编译与发布成功并产出 exe。
  - 其余旧按钮 / 文案同步更新（「更多」只剩「旧版完整界面」回退入口）。
- **真实端到端验证（本轮实测，不是只看编译）**
  - **Fabric 首次 remap 开游戏**：新建只含 version json + jar 的测试实例 `QC-Remap-Test`（隔离缓存为空），启动日志出现 `Fabric 首次 remap：已挂载可写性兼容代理`，Fabric Loader 0.19.3 完成 remap 并生成 32 MB `client-intermediary.jar`，游戏日志到 `Setting user`、资源重载、`Sound engine started`、各类纹理图集创建；`tasks.list.gameRunning=true`；`instances.stop` 后 Java 进程退出、状态恢复。测试实例与缓存随后已清理。
  - **Modrinth 实际安装**：隔离测试实例上搜索 sodium → 安装 `AANobbMI` → 磁盘出现 `sodium-fabric-0.8.15+mc1.21.11.jar`（1.87 MB），约 18 秒；测试实例随后清理。
  - **服务端创建 / 启动 / 停止**：`server.create` vanilla 1.21.11 下载 55 MB `server.jar` 15.5 秒；`server.properties` 写入 RCON 配置；同意 EULA；`server.action start` 后控制台出现 `Done (8.511s)!` 与 `RCON running on 0.0.0.0:25575`；假人 BOT 页的 RCON 客户端连上并 `list` 返回 `There are 0 of a max of 5 players online:`；控制台 `say` 指令生效；`stop` 后退出码 0、状态停止。
  - **联机（Terracotta）**：在应用内尝试自动下载 v0.4.2 发行包，`gh-proxy.com` 镜像 45 秒停滞保护触发失败（已换源仍失败）；为网络太慢 / 被拦截的场景新增「导入本地包…」（`link.action import`，`.tar.gz/.zip`），并把前端下载 / 启动超时从 120 秒提到 15 分钟。用 curl 直连 `release-assets.githubusercontent.com` 以 ~27 KB/s 用 5 分钟取到 8,135,914 字节的官方包后，经新版的导入动作安装成功（`installed=true`），`start` 成功启动 Terracotta v0.4.2 并显示「待机中」；`create` 进入「正在扫描本机游戏端口（需先在游戏里『对局域网开放』）」，因为测试时没有在游戏里打开局域网世界，**没有产生房间码，加入房间 / 多人联机的真实端到端未完成**。
  - **正版登录**：`login.microsoftonline.com/consumers/oauth2/v2.0/devicecode` 与 Xbox Live / XSTS / Minecraft Services 端点均可达（空 POST 返回 400/401，符合预期）；但真实登录需要用户自己的 Azure 客户端 ID（`unauthorized_client` 对未注册 ID）并需要账号所有者在浏览器交互输入设备码，本次无法代替完成。**未做真实登录**。
- 仍存边界：3D 高度是噪声近似而非逐方块世界生成；免费匿名大模型额度 / 服务端状态不受控制；Terracotta 发行包因镜像不可用未实测联机；`Rust ≥5%` 未动。
---

## 快速开始

```bash
# 需要 .NET 10 SDK
cd src/Quartzcraft
dotnet run -c Release
```

或者用解决方案：

```bash
dotnet build Quartzcraft.sln -c Release
```

产物：`src/Quartzcraft/bin/Release/net10.0/BreezeLauncher.exe`（Windows）
/ `BreezeLauncher`（Linux / macOS）。

### 数据存放位置

默认优先使用便携模式：数据写在程序同级的 `Breeze Data/`。
如果程序目录不可写，则回退到用户配置目录，并自动迁移旧版 `QuartzcraftData` / `%APPDATA%\Quartzcraft`。

| 内容 | 路径 |
| --- | --- |
| 启动器数据 | `Breeze Data/`（便携）或系统配置目录 |
| 游戏目录 | 用户选择，默认 `Breeze Data` 同级的 `.minecraft` |
| 日志 | `Breeze Data/logs/` |
| 缓存 | `Breeze Data/cache/` |

环境变量 `QC_HOME` 可强制指定数据目录。
程序目录下放一个名为 `portable` 的空文件可强制便携模式。

---

## 功能

### 界面

- 品牌化 **Breeze Launcher**，旋风人风格图标与启动画面
- 62px 图标侧栏：悬停显示模块名，选中态为圆形指示器，切换时播放「圆 → 竖胶囊 → 圆」动画
- 页面交叉淡入 + 轻微滑动；对话框统一圆角无边框与淡入动画
- 深色 / 浅色主题、强调色色板与自定义十六进制取色
- 自定义壁纸 + 半透明面板 + 毛玻璃 / 暗化 / 模糊调节（保持 Windows 中文输入法可用）
- 界面缩放、侧栏文字显隐、动效开关
- **右栏 Minecraft 新闻**：取官方 `launchercontent.mojang.com/v2/news.json`，显示 5 条头条（标题 / 摘要 / 分类 · 日期），
  点击跳官网原文；本地缓存 6 小时，断网时回放上一次内容，不阻塞主界面
- **交互动效**：按钮按下轻微缩放、弹窗内容上浮淡入、Toast 退出下沉、实例列表错开淡入、切标签正文淡入；
  都受「界面动效」开关控制，关掉即全静态

### 实例与版本

- **实例库**：Axolotl 风格左侧实例列表 + 右侧详情页，每个实例独立世界、模组与设置
- **实例分组**：右键「设置分组…」给实例归类（整合包 / 测试 / 长期存档等），列表按组名分节显示；组名写进实例元数据，换机器也带得走（借鉴 Prism 的 Group、HMCL 的实例分组）
- **游玩统计**：实例卡显示「累计 3 小时 12 分 · 2 天前玩过」，概览显示累计时长 / 启动次数 / 最近启动；列表默认按最近玩过排序（借鉴 Prism、XMCL 的 Total playtime）。统计单独存 `Breeze Data/instance-stats.json`，共享实例原目录只读也不丢
- **新建 / 安装版本**：原版 / Fabric / Quilt / Forge / NeoForge / OptiFine，安装入口在侧栏
- **共享模式**：直接引用原版本位置，不复制文件、不额外占用空间；实例卡带「共享」徽标，概览标明原位置，菜单里「移除引用」只摘引用不动文件
- **隔离模式默认开启**：模组 / 存档 / 配置互相独立；可随时关闭，与游戏根目录共用资源
- **实例设置**：显示名、描述、内存上限（0.5–6.0 GB，1 位小数）、跟随全局内存、Java 选择、隔离开关、启动参数、默认服务器
- **版本升级**：安装目标版本并迁移世界 / 资源包 / 光影 / 配置，生成迁移报告
- **补全游戏文件**：一键校验并补全缺失的 libraries / 客户端 jar / 资源索引，不动模组和存档
- **导入 / 导出**：复制导入（含父版本链）、引用原位置、zip 导入导出、回收站删除

### 实例子页

概览 / 世界 / 资源包 / 光影 / 模组 / 日志 / 截图 / 服务器 / 联机

- **世界**：读取真实世界名、版本、模式、难度、种子；世界设置直接读写 `level.dat`（自动备份）；右键可把世界压成 zip 备份、从备份还原（还原前自动留底一份）
- **资源包 / 光影**：从包内提取 `pack.png` 图标；启用 / 禁用 / 删除
- **模组**：启用 / 禁用、安装、删除、前置模组自动补齐
- **日志**：日志与崩溃报告查看器
- **截图**：缩略图墙、预览、复制图片 / 路径、重命名、删除
- **资源更新**：按安装清单或 jar 内元数据匹配 Modrinth 新版本，下载 → 校验 → 备份 → 替换 → 失败回滚

### 资源下载与任务

- 模组 / 整合包 / 资源包 / 光影 / 地图 / 投影，资源类型分源加载
- 搜索、排序、骨架屏、滚到底自动翻页
- 购物车批量安装；**收藏夹**与星标一键收藏
- 下载任务页显示当前文件、分类图标、进度、速度、ETA
- **暂停 / 继续 / 取消**，`.qcpart` 断点续传（HTTP Range），失败自动重试
- 多线程下载与下载源选择

### 种子地图

- 扫描实例里的本地存档，读取 `level.dat` 中的世界种子
- 按种子生成近似的 1024 × 1024 地形预览（含海洋、沙滩、森林、沙漠、雪山的近似着色与山体阴影）
- 支持导入任意存档文件夹、复制种子、随机种子
- 一键跳转 Chunkbase / MCSeedMap 查看精确地图

> 预览是按种子哈希生成的示意渲染，不代表真实群系边界；精确结果以在线地图为准。

### 区块编辑（MCA Selector 的用法）

- 底图是种子生成的群系（cubiomes），叠上来的是存档里**真实存在**的区块，颜色取自区块 NBT 里
  的地表方块；已探索（`InhabitedTime > 0`）的区块描一圈暖色边
- 直接读写 Anvil `.mca` 区域文件：位置表、时间戳表、gzip / zlib / 未压缩三种区块全支持
- 按区块框选后可以「删除选中区块」或「仅保留选中」：删掉的区块下次进游戏会按种子重新生成，
  这是洗掉跑图误加载区块、修复坏区块的标准做法
- 写入前把受影响的区域文件整份备份在内存里，一步之内可以「撤销上一步」；写失败会自动回滚
- 区块解析结果按区域文件缓存（缓存名带文件长度与修改时间），第二次打开同一个世界基本秒开
- **注意**：改存档前请先退出游戏，游戏运行时不要操作同一份存档

### 假人 BOT

- 通过 **RCON** 连接本地服务端，自动从 `server.properties` 读取地址、端口与密码
- 检测 Carpet / Fabric Carpet，使用 `/player` 生成、踢出、跟随、停下、攻击、跳跃、使用、丢物品、看向玩家
- **自然语言指挥**：本地规则优先；配置 Breeze 助手大模型后，复杂指令会交给 LLM 翻译成安全的 `player` 命令
- 指令日志实时回显

### 皮肤

- 3D 皮肤预览，拖动旋转
- 导入 64×64 / 64×32 PNG，列表切换、双击应用
- **像素编辑器**：放大逐像素涂色、右键吸色、橡皮擦、撤销、自定义十六进制颜色，保存为新皮肤
- **离线皮肤资源包**：把当前皮肤打包进实例 `resourcepacks`，离线账号也能在游戏里显示

### 服务器与联机

- **本地服务器**：原版 / Fabric / Quilt / Forge / NeoForge / Paper / Purpur
- 一键创建、启停、实时控制台、发指令、EULA 确认、编辑 `server.properties`、生成启动脚本
- **陶瓦联机**：以外部进程 + 本机 HTTP 接口调用第三方工具，不修改、不链接其代码

### 账号

- 离线账号（UUID = `OfflinePlayer:<名字>` 的 MD5）
- 微软账号（设备码 OAuth）
- 第三方登录（authlib-injector 风格接口）
- 账号头像、皮肤切换

### Breeze 助手

- 本地意图引擎：装前置、装模组、装版本、启动游戏、检查 Java、清缓存等真实动作
- 可选接入 OpenAI 兼容大模型：Pollinations（免 Key）、OpenRouter、Gemini、Groq、Ollama、LM Studio、自定义接口
- 助手设置里可测试连通性；聊天记录持久化

### 中文资源与互转

- **中文关键字搜索**：Modrinth / CurseForge 只认英文，用「钠」「小地图」搜不到东西。
  启动器内置常见模组的中英对照词典，命中就直接用英文查；没命中时可用你自己配置的
  AI 翻译兜底。结果全部来自接口真实返回，不伪造。
- **BBSMC.net 资源入口**：接入中文资源社区 [BBSMC.net](https://bbsmc.net)（不是早已关停的 MCBBS）。
  用当前搜索词可直接跳到对应资源页；下载仍在官网完成，尊重站点的登录与防盗链。
- **投影蓝图库**：投影页可一键打开 [MCS 蓝图站](https://www.mcschematic.top/topics/litematica-blueprints)
  浏览 Litematica 蓝图；站点提供公开 JSON API，后续可做站内列表。
- **Java / 基岩存档互转**：迁移世界种子与生成设置。
  ⚠ 两种存档格式完全不同，**不存在无损转换**；建筑、红石、容器、实体无法迁移，
  导入后由游戏按种子重新生成地形。原始存档不会被修改。

### 调优与体检

- **JVM 参数预设**（实例设置里）：不用再手抄满屏 `-XX:` 开关。内置 6 组带说明的预设——
  均衡（G1，推荐）、低延迟（ZGC）、高吞吐（Parallel）、大堆（16G+）、诊断（崩溃排查）、
  兼容（老 Java）。应用时会**自动清掉同族冲突参数**：同时出现 `-XX:+UseG1GC` 与
  `-XX:+UseZGC` 会让 JVM 直接启动失败，这个坑在代码层就堵住了。
  预设只填入、不锁定，你自己写的 `-D` / `-javaagent` 参数完整保留。
- **模组启动前体检**（实例详情的「模组」页）：直接读 jar 里的 `fabric.mod.json` /
  `mods.toml`，把崩溃日志里最难自查的几类问题提前列出来——
  缺前置（并提示可一键补装）、重复模组（同一 id 出现多次会类冲突）、
  空 jar（下载中断的残骸）、标注版本与本实例不符。只读检查，不改你的文件。
- **启动配方分享**（实例右键菜单）：「导出启动配方」生成一份几 KB 的 JSON，
  只含版本、加载器、内存、JVM/游戏参数、窗口标题、服务器与模组清单（文件名+大小），
  **不含 jar 本体**。朋友「导入启动配方」后配置自动对齐，并列出「你有而他没有」的模组文件名。
  比导出整个实例 zip 轻得多，适合发群里让人照着你配。

### 图标与诊断

- **应用图标 / 标题栏 / 品牌按钮**：全部换成 Minecraft 官方**旋风人（Breeze）**渲染图。
  标题栏 16px 用的是头部近景（全身图缩到 16px 细节会糊），品牌按钮用全身图。
- **实例图标统一**：抽出 `InstanceIcon` 控件，把「方块 + 加载器角标」的逻辑收敛到一处。
  此前侧边栏快捷入口、实例库左栏只画方块、不叠角标，装了 Fabric 的实例看起来和纯原版一样，
  而总览卡片却带角标——同一个实例在三处长得不一样。现在不可能再出现这种不一致。
- **资源简介翻译不再卡住**：AI 翻译此前没有并发上限，一屏 20 条资源会同时发 20 个请求，
  排队加上接口限流，表现就是「一直显示翻译中」。现在三层修复：
  全局并发限 2 条、单条 60 秒超时、控件滚出可视区即取消。
- **文件编辑器编译**：修掉三个真实问题——
  1. 编译前**不保存**未落盘的标签，`dotnet build` 编的是磁盘旧代码（改了却没生效的根因）；
  2. `WaitForExitAsync` 返回时异步输出可能还没读完，**末尾的错误行会丢**（「编译失败但输出是空的」）；
  3. 没有超时，NuGet 还原卡住时界面永远停在「正在编译」。
  另加了编译目标索引的越界防护。

### 界面细节

- 侧边栏可滚轮滚动，选中项自动滑入可视区；「安装版本」是动作按钮，固定在底部不参与选中态
- 实例库分两级：进入先是实例总览，点具体实例才进管理页
- 版本图标使用 Minecraft Wiki 官方等轴测渲染图（草方块＝纯原版、金块＝愚人节、
  命令方块＝快照、原石块＝远古版）；装了加载器的实例额外叠加加载器徽标
- 右侧新闻使用每条新闻的**官方海报图**作缩略图
- 文件编辑器：语法高亮覆盖 Rust / Vue / CSS / TypeScript 等，文件树带语言徽标

### 其他

- 投影预览（3D 体素渲染 + `.schem` 导出 / 编辑）
- 设置导出 / 导入（JSON，不含账号与登录信息）
- 最近游玩 / 固定到首页、游玩日历
- Java 自动探测与自动安装
- 启动前文件体检与失败诊断

---

## 技术栈

| 用途 | 选择 |
| --- | --- |
| UI 框架 | Avalonia 11.3（跨平台，Skia 渲染） |
| 运行时 | .NET 10 |
| MVVM | 轻量自写 + CommunityToolkit.Mvvm |
| JSON | System.Text.Json |
| NBT | 自写读写器（支持 gzip / zlib / 未压缩） |
| RCON | 自写 Source RCON 客户端 |

第三方 NuGet 依赖见 `src/Quartzcraft/Quartzcraft.csproj`。

### 辅助工具（其它语言）

启动器主体是 C#；仓库里另有原生核心与几个独立小工具，各自用最合适的语言写。
其中 `native/breeze-core` 随程序发布（见 5.2.3），其余小工具不参与 exe 构建，只服务于开发与发布流程：

| 目录 | 语言 | 作用 |
| --- | --- | --- |
| `native/breeze-core` | Rust（cdylib，**随程序发布**） | 原生核心：区块选区分析（矿石 / 容器 / 战利品 / 实体）与投影解析（Litematica / Sponge / 结构方块 / MCEdit）。C# 通过 P/Invoke 优先调用，失败自动回退 C# 实现（`QC_NO_RUST_CORE=1` 可强制回退）。源码在 `native/breeze-core`，DLL 副本在 `src/Quartzcraft/native/breeze_core.dll`。 |
| `tools/qc-hash` | Rust | 批量校验资源哈希（sha1 / sha256）。发布前校验整个 `libraries/` + `assets/` 目录时，多线程 + 流式读取比在启动器进程里算快得多。用法见该目录注释。 |
| `web/pack-editor` | Vue + TypeScript + CSS | 整合包清单编辑器。在浏览器里编辑 / 校验 / 互转 Modrinth、CurseForge、Quartzcraft 三种清单格式，导出后可直接导入启动器。 |

```bash
# Rust 原生核心：构建后把 DLL 复制到 src/Quartzcraft/native/（csproj 会自动输出到 exe 目录）
cd native/breeze-core && cargo build --release
cp target/release/breeze_core.dll ../src/Quartzcraft/native/   # Windows PowerShell：Copy-Item target\release\breeze_core.dll ..\..\src\Quartzcraft\native\ -Force
cargo test --release
./target/release/qc-area <region 目录> <x0> <z0> <x1> <z1>   # 选区分析 CLI
./target/release/qc-proj <投影文件>                          # 投影解析 CLI

# Rust 哈希工具
cd tools/qc-hash && cargo build --release
./target/release/qc-hash --verify hashes.txt

# 前端清单编辑器
cd web/pack-editor && npm install && npm run dev
```

---

## 构建发行版

```bash
# Windows 便携版：所有托管依赖打进单个 exe，只保留 3 个图形原生库在 exe 旁边
dotnet publish src/Quartzcraft/Quartzcraft.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false \
  -p:EnableCompressionInSingleFile=false -p:DebugType=None \
  -o "dist/Breeze Launcher"
```

产物目录 `dist/Breeze Launcher/`：

| 文件 | 说明 |
| --- | --- |
| `BreezeLauncher.exe` | 启动器本体（自包含 .NET 运行时） |
| `libSkiaSharp.dll` / `av_libglesv2.dll` / `libHarfBuzzSharp.dll` | 渲染原生库，必须与 exe 放在一起 |
| `cubiomes.dll` | 种子地图用的世界生成库，必须与 exe 放在一起 |
| `Assets/demo/house.schem` | 投影页的示例结构（自检也会读它） |
| `使用说明.txt` / `LICENSE` | 用户说明与许可证 |

首次运行会在 exe 同级创建 `Breeze Data/` 与 `.minecraft/`。

> 也可以把 `IncludeNativeLibrariesForSelfExtract` 设为 `true` 打成真正单文件（约 47 MB），
> 但程序启动时要把原生库解压到 `%TEMP%\.net`。在部分受控文件夹访问 / 安全软件环境下
> 会被拒绝写入而无法启动，因此默认发布「单 exe + 3 个原生库」的稳定版。

### 安装包（Inno Setup 6）

```bash
# 先按上面的命令 publish 到 dist/Breeze Launcher，再编译安装包
"$LOCALAPPDATA/Programs/Inno Setup 6/ISCC.exe" packaging/BreezeLauncher.iss
```

产物：`dist/Blaze-Launcher-<版本>-setup.exe`（lzma2 极限压缩，约 32 MB）。

- 装到 **`%LOCALAPPDATA%\Breeze Launcher`**，`PrivilegesRequired=lowest`，全程不弹 UAC。
- 桌面快捷方式可选（安装向导里的勾选项），开始菜单固定生成「启动器 / 使用说明 / 卸载」三项。
- 卸载由 `unins000.exe` 负责，**不删** `Breeze Data/` 与 `.minecraft/`。
- 安装脚本里的 `AppId` 与版本号都要跟 `Directory.Build.props` 同步，否则会出现两套卸载项。
- 语言文件 `packaging/ChineseSimplified.isl` 由官方 `Default.isl` 复制后逐条替换，保留原始 key，
  避免出现「未知消息名」编译错误。

### 发行清单

| 文件 | 用途 |
| --- | --- |
| `dist/Breeze Launcher/` | 便携目录（直接双击 `BreezeLauncher.exe`） |
| `dist/Blaze-Launcher-<版本>-win-x64.zip` | 便携版压缩包，给别人传这个 |
| `dist/Blaze-Launcher-<版本>-setup.exe` | 安装包，装一次之后双击快捷方式不再提示发布者 |
| `dist/校验值-<版本>.txt` | 上面几个文件的 SHA256（**包含 `BreezeLauncher.exe` 本体**，方便校验直接双击的那个文件） |
| `dist/archive/` | 旧版本安装包与 zip 归档，只留最新一版在 `dist/` 根下，避免拿错 |

> 两个包都没有代码签名：**首次下载双击时 Windows 仍可能拦一次**（白底「无法验证发布者」或
> 蓝底 SmartScreen）。这属于未签名程序的系统行为，只有 OV/EV 代码签名证书能彻底消除。
> 安装包的价值在于「拦一次、装完之后一直安静」：安装出来的文件不带网络标记，
> 之后从桌面 / 开始菜单打开都不会再问。

---

## 开发与验收

启动器内置截图 / 自检入口，仅在 `QC_DEV=1` 时启用：

```bash
# 逐页渲染 PNG
QC_DEV=1 BreezeLauncher.exe --shots <输出目录>

# 对话框截图
QC_DEV=1 BreezeLauncher.exe --dialogs <输出目录>

# 功能自检（网络、下载、NBT、投影、导入、皮肤裁切等）
QC_DEV=1 BreezeLauncher.exe --selftest <输出目录>
```

最近一次自检：**44 项通过 / 0 项失败 / 2 项按需跳过**，总耗时 133 秒（本机实测；含真实下载与 .mrpack 安装）。发行包内的 exe 也跑过同一套。网络类用例在断网或超时时会记为跳过，不算失败；等不到汇总不等于失败，通常要 2–3 分钟。

### 项目结构

```
src/Quartzcraft/
├─ Core/        基础设施：路径、日志、NBT、文件操作、文件选择器
├─ Models/      数据模型：实例、设置、账号、版本 JSON、收藏
├─ Services/    业务逻辑：安装、启动、下载、更新、服务器、联机、皮肤、RCON、助手…
│  └─ World/    区块读写：Anvil 区域文件、区块 NBT 摘要、区块缓存与编辑
├─ Views/
│  ├─ Pages/    一级页面（首页 / 实例库 / 资源下载 / 种子地图 / 区块编辑 / 假人 BOT / 投影 / 皮肤 / 任务 / 设置）
│  ├─ Dialogs/  对话框（含皮肤像素编辑器）
│  ├─ Controls/ 自绘控件（3D 皮肤预览、3D 投影视图）
│  └─ Chrome/   窗口特效
├─ Styles/      XAML 样式
└─ Assets/      图标与内置皮肤
```

---

## 合规说明

- 本启动器不包含、不链接 Mojang 的任何代码或资源；游戏文件按需从官方源下载
- 陶瓦联机以未修改的二进制形式启动，并通过其提供的本机接口通信，符合其 AGPL-3.0 例外条款
- 资源搜索使用 Modrinth 公开 API 与 CurseForge 社区镜像
- 分发时请遵守 Minecraft 最终用户许可协议

## 许可证

MIT License，见 [LICENSE](LICENSE)。
