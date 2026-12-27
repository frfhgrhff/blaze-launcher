using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Quartzcraft.Core;
using Quartzcraft.Services;
using Quartzcraft.Services.Skin;

namespace Quartzcraft.WebShell;

/// <summary>新版皮肤页补全旧界面能力：按正版 ID 获取皮肤、应用到当前账号、生成离线皮肤资源包。</summary>
public sealed partial class WebBridge
{
    private readonly Dictionary<string, MojangSkinProfile> _skinProfiles = new(StringComparer.OrdinalIgnoreCase);

    private async Task<object?> SkinLookupMojangAsync(JsonElement p)
    {
        var name = Str(p, "name").Trim();
        if (name.Length == 0) return new { ok = false, error = "请输入正版游戏名" };
        try
        {
            var profile = await MojangSkinClient.FetchAsync(name);
            var entry = _app.Skins.ImportDownloaded(profile);
            if (entry is null) return new { ok = false, error = "已获取正版皮肤，但导入本地皮肤列表失败" };
            _skinProfiles[entry.Path] = profile;
            var list = SkinList();
            return new
            {
                ok = true,
                list,
                entry = new { label = entry.Label, name = entry.Name, originText = entry.OriginText, uuid = profile.Uuid, skinUrl = profile.SkinUrl, capeUrl = profile.CapeUrl ?? "", model = profile.Model, width = profile.Width, height = profile.Height },
                message = $"已获取 {profile.Name} 的正版皮肤（{profile.ModelText}，{profile.Png.Length / 1024.0:0.#} KB），已加入下方皮肤列表。",
            };
        }
        catch (MojangSkinException ex) { return new { ok = false, error = ex.Message }; }
        catch (Exception ex) { return new { ok = false, error = "获取正版皮肤失败：" + ex.Message }; }
    }

    private object SkinApplyToAccount(JsonElement p)
    {
        try
        {
            var idx = Int(p, "index", -1);
            var entries = _app.Skins.Entries;
            if (idx < 0 || idx >= entries.Count) return new { ok = false, error = "没有这个皮肤" };
            var e = entries[idx];
            if (!_skinProfiles.TryGetValue(e.Path, out var profile))
                return new { ok = false, error = "只有刚通过「获取正版皮肤」拉取到的条目才能应用到正版账号（本地皮肤请用「使用这个皮肤」）" };
            var account = _app.Accounts.Current;
            if (account is null) return new { ok = false, error = "还没有当前账号，先在账号管理里添加并选中一个账号" };
            account.SkinUrl = profile.SkinUrl;
            account.CapeUrl = profile.CapeUrl;
            account.SkinModel = SkinModelOf(e);   // 用户在皮肤页选过的粗细优先，否则用 Mojang 的 variant
            _app.Accounts.Save();
            _app.Skins.SetActive(e);
            return new { ok = true, message = $"已把 {profile.Name} 的正版皮肤应用到账号 {account.Name}（模型 {(account.SkinModel == "slim" ? "纤细（Alex 细臂）" : "经典（Steve 粗臂）")}）", accounts = AccountsInfo(), list = SkinList() };
        }
        catch (Exception ex) { return new { ok = false, error = ex.Message }; }
    }

    private async Task<object?> SkinCreatePackAsync(JsonElement p)
    {
        try
        {
            var entries = _app.Skins.Entries;
            var idx = Int(p, "index", -1);
            if (idx < 0 || idx >= entries.Count) return new { ok = false, error = "先选一张皮肤，再生成离线皮肤资源包" };
            var e = entries[idx];
            var instName = Str(p, "instance");
            var instance = (!string.IsNullOrWhiteSpace(instName) ? _app.Instances.FindByName(instName) : null)
                           ?? _app.Instances.Instances.FirstOrDefault(i => i.Name == _app.Settings.SelectedInstance)
                           ?? _app.Instances.Instances.FirstOrDefault();
            if (instance is null) return new { ok = false, error = "还没有实例：先生成一个游戏版本，才有 resourcepacks 目录" };
            var fmt = OfflineSkinPack.GuessPackFormat(instance.VersionId);
            var path = await OfflineSkinPack.CreateAsync(instance, e.Path, OfflineSkinPack.SuggestedName, fmt);
            return new { ok = true, path, instance = instance.Name, message = $"已生成离线皮肤资源包：{Path.GetFileName(path)}，写入实例「{instance.DisplayName ?? instance.Name}」的 resourcepacks，进游戏到「选项 → 资源包」启用即可。" };
        }
        catch (Exception ex) { return new { ok = false, error = "生成失败：" + ex.Message }; }
    }

    /// <summary>新版皮肤像素编辑器保存：把 canvas 导出的 PNG dataURL 写入皮肤目录并加入列表（不覆盖同名旧皮肤）。</summary>
    private object SkinSaveEdited(JsonElement p)
    {
        try
        {
            var name = Str(p, "name").Trim();
            if (name.Length == 0) name = "我的皮肤";
            var bad = Path.GetInvalidFileNameChars();
            var stem = new string(name.Select(ch => bad.Contains(ch) || ch is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : ch).ToArray()).Trim();
            if (stem.Length == 0) stem = "我的皮肤";
            if (stem.Length > 40) stem = stem[..40];
            var data = Str(p, "dataUrl");
            var comma = data.IndexOf(',');
            if (comma < 0 || !data.StartsWith("data:image/png", StringComparison.OrdinalIgnoreCase)) return new { ok = false, error = "图片数据无效" };
            byte[] bytes;
            try { bytes = Convert.FromBase64String(data[(comma + 1)..]); }
            catch { return new { ok = false, error = "图片数据解码失败" }; }
            if (bytes.Length < 8 || bytes.Length > 2 * 1024 * 1024) return new { ok = false, error = "皮肤 PNG 大小异常" };

            Directory.CreateDirectory(Paths.SkinsDir);
            var dest = Path.Combine(Paths.SkinsDir, stem + ".png");
            var n = 1;
            while (File.Exists(dest)) dest = Path.Combine(Paths.SkinsDir, $"{stem} ({n++}).png");
            File.WriteAllBytes(dest, bytes);
            var entry = _app.Skins.Import(dest);
            if (entry is null)
            {
                try { File.Delete(dest); } catch { }
                return new { ok = false, error = "保存的图像不是合法的皮肤（需要 64×64 或 64×32 PNG）" };
            }
            return new { ok = true, list = SkinList(), label = entry.Label, message = $"已保存像素编辑并加入皮肤列表：{entry.Label}" };
        }
        catch (Exception ex) { return new { ok = false, error = "保存失败：" + ex.Message }; }
    }
}
