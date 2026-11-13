# Quartzcraft 启元

一个从零自研的 **Minecraft Java 版启动器**，使用 **Avalonia 11.3 + C# / .NET 10** 编写，
在 **Windows / Linux / macOS** 上运行同一份代码。

本项目是独立实现：不包含、不移植任何 PCL、HMCL 或其他启动器的源码。
功能规划参考了社区启动器的通用做法，代码全部自写。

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

产物：`src/Quartzcraft/bin/Release/net10.0/Quartzcraft.exe`（Windows）
/ `Quartzcraft`（Linux / macOS）

### 数据存放位置

| 平台 | 路径 |
| --- | --- |
| Windows | `%APPDATA%\Quartzcraft` |
| macOS | `~/Library/Application Support/Quartzcraft` |
| Linux | `~/.config/Quartzcraft` |

启动器目录下放一个名为 `portable` 的空文件即可切换为便携模式（数据存到程序旁的 `QuartzcraftData/`）。
环境变量 `QC_HOME` 可覆盖以上全部行为。

---

## 功能

### 实例与版本

- **实例库**：卡片列表 + 详情页，每个实例独立的世界、模组、设置
- **新建实例**：原版 / Fabric / Quilt / Forge / NeoForge / OptiFine
- **Fabric / Quilt 自下载安装**：直接调官方 meta 接口生成版本 JSON，不依赖任何外部安装器；
  写入前校验 `mainClass` / `libraries`，不合法就不落盘
- **实例管理**：重命名、复制、导出 zip、导入 zip、删除（进回收站）
- **全自动版本升级**：安装目标版本并迁移世界 / 资源包 / 光影 / 配置，生成迁移报告

### 实例子页

概览 / 世界 / 资源包 / 光影 / 模组 / 日志 / 截图 / 服务器 / 联机

- **世界**：读取真实世界名、版本、游戏模式、难度、种子；支持「世界设置」
- **世界设置**：直接读写 `level.dat`（gzip NBT），改游戏模式 / 难度 / 允许作弊 / 世界名 / 种子，
  写入前自动备份 `level.dat.bak`，可一键还原
- **资源包 / 光影**：从包内提取 `pack.png` 作为图标；启用 / 禁用 / 删除
- **模组**：启用 / 禁用（改名加 `.disabled`）、安装、删除
- **日志**：日志与崩溃报告查看器，一键复制
- **截图**：缩略图墙（按宽降采样解码），预览 / 复制图片 / 复制路径 / 重命名 / 删除

### 前置模组自动安装

Fabric API、QSL、Architectury API、Cloth Config、Indium、Balm、Bookshelf、
Kotlin for Forge、Fabric Language Kotlin、GeckoLib。

- 按实例加载器自动筛选该装哪些
- 一键补齐基础前置（Fabric → Fabric API，Quilt → QSL）
- **去重**：已装过直接跳过，不重复下载，也不覆盖用户自己换过的版本
- 装完复核文件真的落到 `mods/` 才报成功

### 资源更新

按资源类型检查 Modrinth 上的新版本：

- **能确定的才认**：启动器自己装的（有安装清单）精确比对；
  用户手动放进来的读 jar 内 `fabric.mod.json` 的 id 去匹配
- 识别不出来标「无法识别来源」，**绝不猜**——猜错会把无关模组替换掉
- 更新流程：下载到临时文件 → 校验 → 备份旧文件 → 替换 → 失败自动回滚

### 下载

- **游戏下载**：版本列表、加载器选择、安装进度全程可见
- **资源下载**：模组 / 整合包 / 资源包 / 光影 / 地图 / 投影，购物车批量安装
- **下载任务**：总进度、当前文件、已下载 / 总大小、实时速度、失败原因，可单个或全部取消

### 服务器与联机

- **本地服务器**：原版 / Fabric / Quilt / Forge / NeoForge / Paper / Purpur，
  一键创建、启停、实时控制台、发指令、EULA 确认、编辑 `server.properties`、
  生成 `start.bat` / `start.sh` 可脱离启动器运行
- **陶瓦联机**：以**外部进程 + 本机 HTTP 接口**方式调用第三方工具「陶瓦联机」，
  不修改、不链接其任何代码；界面标注其版权与 AGPL 例外条款

### 账号

- 离线账号（UUID = `OfflinePlayer:<名字>` 的 MD5）
- 微软账号（设备码 OAuth；需自行在 Azure 注册客户端 ID 后填入 `AccountService.MicrosoftClientId`）
- 第三方登录（authlib-injector 风格接口，如 LittleSkin / Blessing Skin）
- 皮肤 3D 预览、换肤

### 其他

- 设置导出 / 导入（JSON，不含账号与登录信息）
- 最近游玩 / 固定到首页
- 游戏日历（游玩时长热力图）
- 深色 / 浅色主题、6 种强调色
- Java 自动探测与自动安装
- AI 助手「小Q」：本地意图识别 + 真实执行（装前置、装模组、装版本、启动、清缓存等），**不联网、不需要 API Key**
- 投影预览（3D 体素渲染 + 导出 `.schem`）

---

## 技术栈

| 用途 | 选择 |
| --- | --- |
| UI 框架 | Avalonia 11.3（跨平台，Skia 渲染） |
| 运行时 | .NET 10 |
| MVVM | 轻量自写 + CommunityToolkit.Mvvm |
| JSON | System.Text.Json |
| NBT | 自写读写器（支持 gzip / zlib / 未压缩） |

第三方 NuGet 依赖见 `src/Quartzcraft/Quartzcraft.csproj`。

---

## 合规说明

- 本启动器不包含、不链接 Mojang 的任何代码或资源；游戏文件按需从官方源下载
- 陶瓦联机以未修改的二进制形式启动并通过其提供的本机接口通信，符合其 AGPL-3.0 例外条款
- 资源搜索使用 Modrinth 公开 API 与 CurseForge 社区镜像
- 分发时请遵守 Minecraft 最终用户许可协议

---

## 开发

### 页面截图验收

启动器内置截图/自检入口，仅供开发调试（默认关闭）：

```bash
# 逐页渲染 PNG（含实例子页）
QC_DEV=1 Quartzcraft.exe --shots <输出目录>

# 对话框截图
QC_DEV=1 Quartzcraft.exe --dialogs <输出目录>

# 自检
QC_DEV=1 Quartzcraft.exe --selftest <输出目录>
```

### 项目结构

```
src/Quartzcraft/
├─ Core/        基础设施：路径、日志、NBT、文件操作、文件选择器
├─ Models/      数据模型：实例、设置、账号、版本 JSON
├─ Services/    业务逻辑：安装、启动、下载、更新、服务器、联机、皮肤…
├─ Views/
│  ├─ Pages/    一级页面（首页 / 实例库 / 下载 / 服务器 / 联机 / 投影 / 皮肤 / 任务 / 设置）
│  ├─ Dialogs/  对话框
│  ├─ Controls/ 自绘控件（3D 皮肤预览、3D 投影视图）
│  └─ Chrome/   窗口特效
├─ Styles/      XAML 样式
└─ Assets/      图标
```
