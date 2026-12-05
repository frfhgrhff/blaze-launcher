using System;
using System.Collections.Generic;
using System.Linq;

namespace Quartzcraft.Services;

/// <summary>一条按键绑定：options.txt 的键名、界面显示名、原版默认键。</summary>
public sealed record KeyBindingDef(string OptionKey, string Label, string DefaultValue);

/// <summary>按键列表中的一行（来自 options.txt，或补上的原版默认项）。</summary>
public sealed class KeyBindingRow
{
    public string OptionKey { get; init; } = "";
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public bool IsKnown { get; init; }
    public bool IsCustomDefault { get; init; }
}

/// <summary>
/// options.txt 里的按键名称工具。这里只处理字符串，不依赖 Avalonia；
/// 键盘事件 → GLFW 名称的映射放在对话框里（那是 UI 层的事）。
/// </summary>
public static class KeyBindings
{
    public const string OptionPrefix = "key_";

    /// <summary>Minecraft 用来表示“这个功能没有绑定按键”的值。</summary>
    public const string Unknown = "key.keyboard.unknown";

    /// <summary>需求要求至少覆盖的 14 个动作，顺序也按游戏里的习惯排列。</summary>
    public static readonly IReadOnlyList<KeyBindingDef> Required = new KeyBindingDef[]
    {
        new("key_key.forward", "前进", "key.keyboard.w"),
        new("key_key.back", "后退", "key.keyboard.s"),
        new("key_key.left", "左移", "key.keyboard.a"),
        new("key_key.right", "右移", "key.keyboard.d"),
        new("key_key.jump", "跳跃", "key.keyboard.space"),
        new("key_key.sneak", "潜行", "key.keyboard.left.shift"),
        new("key_key.sprint", "疾跑", "key.keyboard.left.control"),
        new("key_key.inventory", "物品栏", "key.keyboard.e"),
        new("key_key.drop", "丢弃物品", "key.keyboard.q"),
        new("key_key.chat", "聊天", "key.keyboard.t"),
        new("key_key.playerlist", "玩家列表", "key.keyboard.tab"),
        new("key_key.pickItem", "选取方块", "key.mouse.middle"),
        new("key_key.attack", "攻击 / 破坏", "key.mouse.left"),
        new("key_key.use", "使用 / 放置", "key.mouse.right"),
    };

    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["key_key.hotbar.1"] = "快捷栏 1",
        ["key_key.hotbar.2"] = "快捷栏 2",
        ["key_key.hotbar.3"] = "快捷栏 3",
        ["key_key.hotbar.4"] = "快捷栏 4",
        ["key_key.hotbar.5"] = "快捷栏 5",
        ["key_key.hotbar.6"] = "快捷栏 6",
        ["key_key.hotbar.7"] = "快捷栏 7",
        ["key_key.hotbar.8"] = "快捷栏 8",
        ["key_key.hotbar.9"] = "快捷栏 9",
        ["key_key.togglePerspective"] = "切换视角",
        ["key_key.fullscreen"] = "全屏",
        ["key_key.saveToolbarActivator"] = "保存快捷栏",
        ["key_key.loadToolbarActivator"] = "加载快捷栏",
        ["key_key.advancements"] = "进度",
        ["key_key.socialInteractions"] = "社交屏幕",
        ["key_key.screenshot"] = "截图",
        ["key_key.toggleHud"] = "隐藏界面",
    };

    /// <summary>
    /// 读取 options.txt 中所有 key_ 开头的项，并把缺失的必需动作补到列表末尾。
    /// 这样旧版存档（某些键还没写进文件）也能在界面上正常显示和绑定。
    /// </summary>
    public static List<KeyBindingRow> ReadAll(GameOptionsDocument doc)
    {
        var rows = new List<KeyBindingRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // 必需动作永远排在最前，顺序固定，方便玩家形成肌肉记忆。
        foreach (var def in Required)
        {
            var fromFile = doc.Contains(def.OptionKey);
            rows.Add(new KeyBindingRow
            {
                OptionKey = def.OptionKey,
                Label = def.Label,
                Value = fromFile ? doc.Get(def.OptionKey) ?? Unknown : def.DefaultValue,
                IsKnown = true,
                IsCustomDefault = !fromFile,
            });
            seen.Add(def.OptionKey);
        }

        foreach (var (key, value) in doc.KeyBindingLines())
        {
            if (!seen.Add(key)) continue;
            rows.Add(new KeyBindingRow
            {
                OptionKey = key,
                Label = LabelFor(key),
                Value = value,
                IsKnown = Labels.ContainsKey(key),
            });
        }

        return rows;
    }

    /// <summary>把 options.txt 的键名翻译成中文功能名；未知项去掉前缀后原样显示。</summary>
    public static string LabelFor(string optionKey)
    {
        if (Labels.TryGetValue(optionKey, out var label)) return label;
        var shortName = optionKey.StartsWith(OptionPrefix, StringComparison.Ordinal)
            ? optionKey[OptionPrefix.Length..]
            : optionKey;
        if (shortName.StartsWith("key.", StringComparison.Ordinal))
            shortName = shortName[4..];
        return string.IsNullOrEmpty(shortName) ? optionKey : shortName;
    }

    /// <summary>把 key.keyboard.w / key.mouse.left 这类内部值变成玩家看得懂的名字。</summary>
    public static string Pretty(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Equals(Unknown, StringComparison.OrdinalIgnoreCase))
            return "未绑定";

        if (value.StartsWith("key.mouse.", StringComparison.OrdinalIgnoreCase))
        {
            return value["key.mouse.".Length..].ToLowerInvariant() switch
            {
                "left" => "鼠标左键",
                "right" => "鼠标右键",
                "middle" => "鼠标中键",
                "3" => "鼠标侧键 1",
                "4" => "鼠标侧键 2",
                var other => "鼠标 " + other,
            };
        }

        if (!value.StartsWith("key.keyboard.", StringComparison.OrdinalIgnoreCase))
            return value;

        var key = value["key.keyboard.".Length..].ToLowerInvariant();
        var named = key switch
        {
            "space" => "空格",
            "escape" => "Esc",
            "enter" => "回车",
            "tab" => "Tab",
            "backspace" => "退格",
            "delete" => "Delete",
            "insert" => "Insert",
            "home" => "Home",
            "end" => "End",
            "page.up" => "PageUp",
            "page.down" => "PageDown",
            "up" => "↑",
            "down" => "↓",
            "left" => "←",
            "right" => "→",
            "left.shift" => "左Shift",
            "right.shift" => "右Shift",
            "left.control" => "左Ctrl",
            "right.control" => "右Ctrl",
            "left.alt" => "左Alt",
            "right.alt" => "右Alt",
            "left.super" => "左Win",
            "right.super" => "右Win",
            "caps.lock" => "CapsLock",
            "scroll.lock" => "ScrollLock",
            "num.lock" => "NumLock",
            "print.screen" => "PrintScreen",
            "pause" => "Pause",
            "menu" => "菜单键",
            "apostrophe" => "'",
            "comma" => ",",
            "minus" => "-",
            "period" => ".",
            "slash" => "/",
            "semicolon" => ";",
            "equal" => "=",
            "left.bracket" => "[",
            "backslash" => "\\",
            "right.bracket" => "]",
            "grave" => "`",
            _ => null,
        };
        if (named is not null) return named;

        if (key.StartsWith("kp.", StringComparison.Ordinal))
            return "小键盘 " + key["kp.".Length..].ToUpperInvariant();

        if (key.Length == 1) return key.ToUpperInvariant();
        if ((key.StartsWith('f') && int.TryParse(key[1..], out var fn))) return "F" + fn;

        return key;
    }

    /// <summary>归一化比较用：Minecraft 一律写小写。</summary>
    public static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Unknown : value.Trim().ToLowerInvariant();

    public static bool IsUnbound(string? value) =>
        string.IsNullOrWhiteSpace(value) || Normalize(value) == Unknown;
}