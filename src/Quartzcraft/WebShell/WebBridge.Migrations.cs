using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Models;
using Quartzcraft.Services;

namespace Quartzcraft.WebShell;

/// <summary>
/// 从旧界面迁移到新版的补全能力：
///   · 服务器 server.properties 原样读取 / 保存 + 快捷写入 RCON / 端口等键（旧 ServerPage 的配置编辑）
///   · 基岩版存档互转（SaveConverter：只迁移种子与生成设置）
///   · 文件编辑器项目文件夹模式 + dotnet build / publish（旧 FileEditor 的编译 / 打包）
/// </summary>
public sealed partial class WebBridge
{
    // ------------------------------------------------------------ 服务器属性

    private static Dictionary<string, string> ParseProperties(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('!')) continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            values[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return values;
    }

    private static object ServerPropertiesGet(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return new { ok = false, error = "找不到服务端目录" };
        try
        {
            var path = Path.Combine(dir, "server.properties");
            var text = File.Exists(path) ? File.ReadAllText(path) : "";
            var values = ParseProperties(text);
            return new
            {
                ok = true,
                path,
                dir,
                exists = File.Exists(path),
                text,
                port = values.TryGetValue("server-port", out var p) ? p : "",
                rconEnabled = values.TryGetValue("enable-rcon", out var er) && er.Equals("true", StringComparison.OrdinalIgnoreCase),
                rconPort = values.TryGetValue("rcon.port", out var rp) ? rp : "25575",
                rconPassword = values.TryGetValue("rcon.password", out var rw) ? rw : "",
                motd = values.TryGetValue("motd", out var motd) ? motd : "",
                whiteList = values.TryGetValue("white-list", out var wl) ? wl : "false",
                maxPlayers = values.TryGetValue("max-players", out var mp) ? mp : "20",
                onlineMode = values.TryGetValue("online-mode", out var om) ? om : "true",
                difficulty = values.TryGetValue("difficulty", out var df) ? df : "easy",
            };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private object ServerPropertiesSave(JsonElement p)
    {
        var dir = Str(p, "dir");
        var e = FindServer(dir);
        if (e is null) return new { ok = false, error = "找不到这个服务端条目" };
        try
        {
            // 两种输入：text（整份 server.properties 原文）或 values（键值对对象）
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in vals.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(kv.Name)) continue;
                    // 防止换行注入：server.properties 一个键只能占一行
                    var v = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString() ?? "" : kv.Value.GetRawText();
                    v = v.Replace("\r", "").Replace("\n", "\\n");
                    values[kv.Name.Trim()] = v;
                }
            }
            else
            {
                var text = Str(p, "text");
                values = ParseProperties(text).ToDictionary(kv => kv.Key, kv => kv.Value.Replace("\r", "").Replace("\n", "\\n"));
            }
            if (values.Count == 0) return new { ok = false, error = "没有可保存的配置项" };

            if (dir is not null && _app.Servers.IsRunning(e))
                return new { ok = false, error = "服务端正在运行：请先停止再改配置（改动在下次启动生效）" };

            // 整份原文保存时保留注释与顺序：直接用原文写文件；只写键值对时走 SaveProperties 合并
            var propsPath = Path.Combine(e.Dir, "server.properties");
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
            {
                var text = (tEl.GetString() ?? "").Replace("\r\n", "\n");
                Directory.CreateDirectory(e.Dir);
                File.WriteAllText(propsPath, text, new UTF8Encoding(false));
            }
            else
            {
                _app.Servers.SaveProperties(e, values);
            }
            e.Port = ServerService.ReadPort(e.Dir);
            _app.Servers.Save();
            return new { ok = true, message = "server.properties 已保存（改动在下次启动服务端时生效）", port = e.Port, info = ServerPropertiesGet(e.Dir) };
        }
        catch (Exception ex) { return new { ok = false, error = "保存失败：" + ex.Message }; }
    }

    // ------------------------------------------------------------ 基岩版存档互转

    private async Task<object?> BedrockConvertAsync(JsonElement p)
    {
        try
        {
            var direction = Str(p, "direction", "toBedrock").ToLowerInvariant();
            var toBedrock = direction is "tobedrock" or "java2bedrock" or "java";
            var disclaimer = SaveConverter.Disclaimer;

            string? src = Str(p, "src");
            if (string.IsNullOrWhiteSpace(src))
                src = await FilePicker.PickFolderAsync(_window, toBedrock ? "选择 Java 存档目录（含 level.dat）" : "选择基岩版存档目录");
            if (string.IsNullOrWhiteSpace(src)) return new { ok = false, cancelled = true, disclaimer };
            if (!Directory.Exists(src)) return new { ok = false, error = "源目录不存在：" + src, disclaimer };

            string? output = Str(p, "output");
            if (string.IsNullOrWhiteSpace(output))
                output = await FilePicker.PickFolderAsync(_window, "选择输出位置（转换结果会写进这里的新目录，不覆盖源存档）");
            if (string.IsNullOrWhiteSpace(output)) return new { ok = false, cancelled = true, disclaimer };
            if (!Directory.Exists(output)) return new { ok = false, error = "输出目录不存在：" + output, disclaimer };

            var name = Str(p, "name");
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            name = string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            if (name.Length == 0) name = "converted-world";

            var result = toBedrock
                ? await SaveConverter.JavaToBedrockAsync(src, output, name)
                : await SaveConverter.BedrockToJavaAsync(src, output, name);
            Log.Info("SaveConvert", (toBedrock ? "Java→基岩 " : "基岩→Java ") + result.Message);
            return new { ok = result.Ok, message = result.Message, outputDir = result.OutputDir, seed = result.Seed, disclaimer };
        }
        catch (Exception ex)
        {
            Log.Error("SaveConvert", ex.Message);
            return new { ok = false, error = "转换失败：" + ex.Message, disclaimer = SaveConverter.Disclaimer };
        }
    }

    // ------------------------------------------------------------ 文件编辑器：项目文件夹 + 编译

    private async Task<object?> EditorProjectPickAsync(JsonElement p)
    {
        try
        {
            // 可选 path 参数（脚本 / 自动化 / 将来的拖放直接给目录）；界面不给时弹文件夹选择框
            var folder = Str(p, "path");
            if (string.IsNullOrWhiteSpace(folder))
                folder = await FilePicker.PickFolderAsync(_window, "选择项目文件夹（里面有 .csproj / 源码）");
            if (string.IsNullOrWhiteSpace(folder)) return new { ok = false, cancelled = true };
            folder = Path.GetFullPath(folder);
            if (!Directory.Exists(folder)) return new { ok = false, error = "目录不存在" };
            var existing = _editorProjects.FirstOrDefault(kv => string.Equals(kv.Value, folder, StringComparison.OrdinalIgnoreCase)).Key;
            var token = existing ?? ("project:" + _editorProjects.Count);
            _editorProjects[token] = folder;
            var listing = EditorListPayload(token);
            return new { ok = true, token, name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)), root = folder, listing };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private async Task<object?> EditorBuildAsync(JsonElement p)
    {
        var token = Str(p, "instance");
        var root = EditorRoot(token);
        if (root is null) return new { ok = false, error = "没有打开的项目文件夹 / 实例" };
        var project = Str(p, "project");
        var full = EditorResolve(root, project);
        if (full is null || !full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            return new { ok = false, error = "请选择一个存在的 .csproj 项目文件" };
        if (IsProjectLocked(full)) return new { ok = false, error = "这个项目有其它编译正在进行，稍等它结束" };

        var mode = Str(p, "mode", "build").ToLowerInvariant();
        var publish = mode == "publish";
        var args = publish
            ? new[] { "publish", full, "-c", "Release", "-nologo", "-v:minimal" }
            : new[] { "build", full, "-nologo", "-v:minimal" };
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(full)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var sw = Stopwatch.StartNew();
        try
        {
            lock (_editorBuilds) _editorBuilds.Add(full);
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return new { ok = false, error = "无法启动 dotnet 进程" };
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(10));
            try { await proc.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new { ok = false, error = "编译超过 10 分钟，已终止", output = SafeAwait(outTask), elapsedMs = (int)sw.ElapsedMilliseconds };
            }
            var stdout = SafeAwait(outTask);
            var stderr = SafeAwait(errTask);
            var output = (stdout + "\n" + stderr).Trim();
            if (output.Length > 60000) output = output[^60000..];
            sw.Stop();
            return new
            {
                ok = proc.ExitCode == 0,
                exitCode = proc.ExitCode,
                mode,
                project,
                output,
                elapsedMs = (int)sw.ElapsedMilliseconds,
                message = proc.ExitCode == 0 ? (publish ? "发布成功" : "编译成功") : (publish ? "发布失败" : "编译失败") + $"（退出码 {proc.ExitCode}）",
            };
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return new { ok = false, error = "找不到 dotnet：请确认已安装 .NET SDK 并在 PATH 中。" + ex.Message };
        }
        catch (Exception ex) { return new { ok = false, error = "编译失败：" + ex.Message }; }
        finally
        {
            lock (_editorBuilds) _editorBuilds.Remove(full);
        }
    }

    private static string SafeAwait(Task<string> t)
    {
        try { return t.Wait(TimeSpan.FromSeconds(2)) ? t.Result : ""; } catch { return ""; }
    }

    private readonly HashSet<string> _editorBuilds = new(StringComparer.OrdinalIgnoreCase);
    private bool IsProjectLocked(string full) { lock (_editorBuilds) return _editorBuilds.Contains(full); }
}
