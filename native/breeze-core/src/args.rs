//! 启动参数展开（纯计算）：规则求值（os / arch / features）+ ${token} 占位符替换。
//!
//! 与 C# LaunchService.ExpandArguments / ReplaceToken / GameService.MatchesRules 逐条对齐：
//!   - 规则列表为空 → 允许；逐条命中时 allowed = (action == "allow")，大小写不敏感；
//!   - os.name 非空则必须与平台名相等（忽略大小写）；os.arch 非空则必须与平台架构相等
//!     （忽略大小写；os.name 恰为 "osx" 且 arch 为 "x86" 时按 "x64" 比较）；
//!   - features 里任何一项为 true → 该条规则不命中（本启动器不开启任何特性）；null / false 无约束；
//!   - 参数是字符串直接展开；是对象则先过规则，再取 value（字符串）或 values（字符串数组）；
//!   - 占位符 ${key} 与 ${key:-默认值}：key 为 [A-Za-z0-9_]+；token 缺失或为空串且带默认值时用默认值；
//!     没有默认值且 token 缺失时保留原文。
//!
//! 输入是 C# 序列化出来的 JSON（camelCase；这里读属性名一律忽略大小写）。

use serde_json::{Map, Value};

fn get_ci<'a>(map: &'a Map<String, Value>, name: &str) -> Option<&'a Value> {
    if let Some(v) = map.get(name) {
        return Some(v);
    }
    map.iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(name))
        .map(|(_, v)| v)
}

fn rule_matches(rule: &Value, platform: &str, arch: &str) -> bool {
    let Some(map) = rule.as_object() else {
        return true;
    };
    if let Some(os) = get_ci(map, "os").and_then(|v| v.as_object()) {
        let name = get_ci(os, "name").and_then(|v| v.as_str()).unwrap_or("");
        if !name.is_empty() && !name.eq_ignore_ascii_case(platform) {
            return false;
        }
        let want_raw = get_ci(os, "arch").and_then(|v| v.as_str()).unwrap_or("");
        if !want_raw.is_empty() {
            // C#：if (rule.Os.Name == "osx" && want == "x86") want = "x64";（序号比较，大小写敏感）
            let want = if name == "osx" && want_raw == "x86" { "x64" } else { want_raw };
            if !arch.eq_ignore_ascii_case(want) {
                return false;
            }
        }
    }
    if let Some(features) = get_ci(map, "features").and_then(|v| v.as_object()) {
        for fv in features.values() {
            if fv.as_bool() == Some(true) {
                return false;
            }
        }
    }
    true
}

fn matches_rules(rules: &[Value], platform: &str, arch: &str) -> bool {
    if rules.is_empty() {
        return true;
    }
    let mut allowed = false;
    for rule in rules {
        if !rule_matches(rule, platform, arch) {
            continue;
        }
        let action = rule
            .as_object()
            .and_then(|m| get_ci(m, "action"))
            .and_then(|v| v.as_str())
            .unwrap_or("allow");
        allowed = action.eq_ignore_ascii_case("allow");
    }
    allowed
}

fn resolve_token<'a>(
    key: &str,
    fallback: Option<&'a str>,
    original: &'a str,
    tokens: &'a Map<String, Value>,
) -> &'a str {
    if let Some(v) = tokens.get(key).and_then(|v| v.as_str()) {
        // token 存在且不是「空串 + 带默认值」→ 用 token 值
        if !(v.is_empty() && fallback.is_some()) {
            return v;
        }
    }
    fallback.unwrap_or(original)
}

fn replace_tokens(input: &str, tokens: &Map<String, Value>) -> String {
    if !input.contains("${") {
        return input.to_string();
    }
    let b = input.as_bytes();
    let mut out = String::with_capacity(input.len());
    let mut i = 0usize;
    while i < b.len() {
        if b[i] == b'$' && i + 1 < b.len() && b[i + 1] == b'{' {
            let mut j = i + 2;
            while j < b.len() && (b[j].is_ascii_alphanumeric() || b[j] == b'_') {
                j += 1;
            }
            if j > i + 2 {
                if j < b.len() && b[j] == b'}' {
                    let key = &input[i + 2..j];
                    let whole = &input[i..=j];
                    out.push_str(resolve_token(key, None, whole, tokens));
                    i = j + 1;
                    continue;
                }
                if j + 1 < b.len() && b[j] == b':' && b[j + 1] == b'-' {
                    let start = j + 2;
                    if let Some(rel) = input[start..].find('}') {
                        let end = start + rel;
                        let key = &input[i + 2..j];
                        let fallback = &input[start..end];
                        out.push_str(resolve_token(key, Some(fallback), "", tokens));
                        i = end + 1;
                        continue;
                    }
                }
            }
        }
        // 没匹配上：原样输出一个完整字符（UTF-8 安全）
        let ch = input[i..].chars().next().unwrap_or('\u{fffd}');
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

/// 展开参数数组。返回 JSON 字符串数组；输入不是合法 JSON / 形状不对返回 None。
pub fn expand_arguments_json(args_json: &str, tokens_json: &str, platform: &str, arch: &str) -> Option<String> {
    let args: Value = serde_json::from_str(args_json).ok()?;
    let tokens_val: Value = serde_json::from_str(tokens_json).ok()?;
    let arr = args.as_array()?;
    let tokens = tokens_val.as_object()?;

    let mut out: Vec<String> = Vec::new();
    for item in arr {
        match item {
            Value::String(s) => out.push(replace_tokens(s, tokens)),
            Value::Object(map) => {
                if let Some(rules) = get_ci(map, "rules").and_then(|v| v.as_array()) {
                    if !matches_rules(rules, platform, arch) {
                        continue;
                    }
                }
                // 与 C# 一致：value 非空时只取 value；否则取 values 数组
                if let Some(v) = get_ci(map, "value").and_then(|v| v.as_str()) {
                    out.push(replace_tokens(v, tokens));
                } else if let Some(vals) = get_ci(map, "values").and_then(|v| v.as_array()) {
                    for v in vals {
                        if let Some(s) = v.as_str() {
                            out.push(replace_tokens(s, tokens));
                        }
                    }
                }
            }
            _ => {}
        }
    }
    Some(Value::Array(out.into_iter().map(Value::String).collect()).to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tok(pairs: &[(&str, &str)]) -> String {
        let mut m = Map::new();
        for (k, v) in pairs {
            m.insert((*k).to_string(), Value::String((*v).to_string()));
        }
        Value::Object(m).to_string()
    }

    fn expand(args: &str, tokens: &str, platform: &str, arch: &str) -> Vec<String> {
        let s = expand_arguments_json(args, tokens, platform, arch).unwrap();
        serde_json::from_str::<Vec<String>>(&s).unwrap()
    }

    #[test]
    fn plain_strings_and_tokens() {
        let args = r#"["-Djava.library.path=${natives_directory}","-cp","${classpath}","--version","${version_name}"]"#;
        let t = tok(&[("natives_directory", "C:/n"), ("classpath", "a;b"), ("version_name", "1.21")]);
        assert_eq!(
            expand(args, &t, "windows", "x64"),
            vec!["-Djava.library.path=C:/n", "-cp", "a;b", "--version", "1.21"]
        );
    }

    #[test]
    fn missing_token_kept_or_default() {
        let args = r#"["${a}","${a:-fb}","${b:-fb}","${b}","${c:-}","x${a}y"]"#;
        let t = tok(&[("b", ""), ("a", "A")]);
        // b 为空串且带默认值 → 用默认值；${b} 空串直接替换为空；未知 key 带默认值 → 默认值
        assert_eq!(expand(args, &t, "windows", "x64"), vec!["A", "A", "fb", "", "", "xAy"]);
    }

    #[test]
    fn token_charset_and_unclosed() {
        let args = r#"["${}","${a-b}","${a:-x}y","${a","$a","${a b}","${a:-b}"]"#;
        let t = tok(&[("a", "1"), ("a-b", "no")]);
        assert_eq!(
            expand(args, &t, "windows", "x64"),
            vec!["${}", "${a-b}", "1y", "${a", "$a", "${a b}", "1"]
        );
    }

    #[test]
    fn nested_fallback_takes_first_brace() {
        // 与 C# 正则 [^}]* 一致：默认值在遇到第一个 } 时结束
        let args = r#"["${b:-${a}}"]"#;
        let t = tok(&[("a", "1")]);
        assert_eq!(expand(args, &t, "windows", "x64"), vec!["${a}"]);
    }

    #[test]
    fn rules_os_arch_features() {
        let args = r#"[
            "always",
            {"rules":[{"action":"allow","os":{"name":"windows"}}],"value":"win"},
            {"rules":[{"action":"allow","os":{"name":"osx"}}],"value":"mac"},
            {"rules":[{"action":"allow","os":{"name":"windows","arch":"x86"}}],"value":"win32"},
            {"rules":[{"action":"allow","os":{"name":"osx","arch":"x86"}}],"value":"mac-intel"},
            {"rules":[{"action":"allow"}],"value":"all"},
            {"rules":[{"action":"allow","features":{"has_custom_resolution":true}}],"value":"customres"},
            {"rules":[{"action":"allow","features":{"is_demo_user":false}}],"value":"notdemo"},
            {"rules":[{"action":"allow","features":{"is_demo_user":null}}],"value":"nulldemo"},
            {"rules":[{"action":"allow"}],"values":["v1","v2"]},
            {"rules":[{"action":"allow"},{"action":"disallow","os":{"name":"windows"}}],"value":"notwin"}
        ]"#;
        let t = tok(&[]);
        assert_eq!(
            expand(args, &t, "windows", "x64"),
            vec!["always", "win", "all", "notdemo", "nulldemo", "v1", "v2"]
        );
        assert_eq!(
            expand(args, &t, "osx", "x64"),
            vec!["always", "mac", "mac-intel", "all", "notdemo", "nulldemo", "v1", "v2", "notwin"]
        );
        // C# 的 osx/x86 归一化是大小写敏感的：Name 写成 "OSX" 时不做 x86→x64 归一，
        // 于是 osx/x64 不命中、osx/x86 命中（与 C# 行为一致）
        let upper = r#"[{"rules":[{"action":"allow","os":{"name":"OSX","arch":"x86"}}],"value":"mac-intel"}]"#;
        assert_eq!(expand(upper, &t, "osx", "x86"), vec!["mac-intel"]);
        assert!(expand(upper, &t, "osx", "x64").is_empty());
    }

    #[test]
    fn bad_input_returns_none() {
        assert!(expand_arguments_json("not json", "{}", "windows", "x64").is_none());
        assert!(expand_arguments_json("{}", "{}", "windows", "x64").is_none());
        assert!(expand_arguments_json("[]", "[]", "windows", "x64").is_none());
    }
}