; Breeze Launcher 安装包脚本（Inno Setup 6）
; 编译：ISCC.exe packaging\BreezeLauncher.iss
; 输出：dist\Blaze-Launcher-<版本>-setup.exe
;
; 设计要点：
;  · 装到「当前用户」目录（%LOCALAPPDATA%\Breeze Launcher），不需要管理员权限，不弹 UAC。
;  · 安装后的文件不带「来自网络」的阻止标记，之后双击快捷方式不会再问「未知发布者」。
;  · 卸载不碰「Breeze Data」和 .minecraft，玩家的存档不会丢。

#define MyAppName "Breeze Launcher"
#define MyAppVersion "2.0.11"
#define MyAppPublisher "Breeze Launcher"
#define MyAppExeName "BreezeLauncher.exe"

[Setup]
AppId={{8D1C3F7A-4B2E-4C8A-9F31-7D5E2A6B0C41}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=Blaze-Launcher-{#MyAppVersion}-setup
SetupIconFile=..\src\Quartzcraft\Assets\blaze.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
VersionInfoVersion=2.0.11.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} 安装程序
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
CloseApplications=no
AllowNoIcons=yes

[Languages]
Name: "chs"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："; Flags: checkedonce

[Files]
; 排除便携数据目录：用户可能在发行目录里直接跑过便携版，exe 旁边会生成 Breeze Data / .minecraft
; （存档、模组、截图都在里面），这些是用户的运行数据，绝不能打进安装包。
Source: "..\dist\Breeze Launcher\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "解除锁定.cmd,*.pdb,*.log,Breeze Data\*,.minecraft\*,QuartzcraftData\*"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{group}\使用说明"; Filename: "{app}\使用说明.txt"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 只清掉安装时可能残留的空目录，桌面/开始菜单快捷方式由 Inno 自动清理
Type: filesandordirs; Name: "{app}\Assets"
