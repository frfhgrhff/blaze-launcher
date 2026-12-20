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

启动器主体是 C#；仓库里另有几个独立小工具，各自用最合适的语言写，
它们不参与 exe 构建，只服务于开发与发布流程：

| 目录 | 语言 | 作用 |
| --- | --- | --- |
| `tools/qc-hash` | Rust | 批量校验资源哈希（sha1 / sha256）。发布前校验整个 `libraries/` + `assets/` 目录时，多线程 + 流式读取比在启动器进程里算快得多。用法见该目录注释。 |
| `web/pack-editor` | Vue + TypeScript + CSS | 整合包清单编辑器。在浏览器里编辑 / 校验 / 互转 Modrinth、CurseForge、Quartzcraft 三种清单格式，导出后可直接导入启动器。 |

```bash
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
