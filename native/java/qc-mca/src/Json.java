import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/** 最小 JSON 读写（Java 8 兼容）：对象 → LinkedHashMap，数组 → ArrayList。 */
final class Json {
    private Json() { }

    static Map<String, Object> obj(Object... kv) {
        LinkedHashMap<String, Object> m = new LinkedHashMap<String, Object>();
        for (int i = 0; i + 1 < kv.length; i += 2) m.put((String) kv[i], kv[i + 1]);
        return m;
    }

    static List<Object> arr(Object... items) {
        ArrayList<Object> l = new ArrayList<Object>();
        for (Object o : items) l.add(o);
        return l;
    }

    @SuppressWarnings("unchecked")
    static Map<String, Object> asObj(Object o) {
        return o instanceof Map ? (Map<String, Object>) o : null;
    }

    @SuppressWarnings("unchecked")
    static List<Object> asArr(Object o) {
        return o instanceof List ? (List<Object>) o : null;
    }

    static String str(Map<String, Object> m, String key, String def) {
        if (m == null) return def;
        Object v = m.get(key);
        return v instanceof String ? (String) v : def;
    }

    static int i(Map<String, Object> m, String key, int def) {
        if (m == null) return def;
        Object v = m.get(key);
        if (v instanceof Number) return ((Number) v).intValue();
        if (v instanceof String) {
            try { return Integer.parseInt(((String) v).trim()); } catch (Exception e) { return def; }
        }
        return def;
    }

    static long l(Map<String, Object> m, String key, long def) {
        if (m == null) return def;
        Object v = m.get(key);
        if (v instanceof Number) return ((Number) v).longValue();
        if (v instanceof String) {
            try { return Long.parseLong(((String) v).trim()); } catch (Exception e) { return def; }
        }
        return def;
    }

    static boolean b(Map<String, Object> m, String key, boolean def) {
        if (m == null) return def;
        Object v = m.get(key);
        return v instanceof Boolean ? ((Boolean) v).booleanValue() : def;
    }

    // ------------------------------------------------------------ 解析

    static Object parse(String s) {
        P p = new P(s);
        Object v = p.value(0);
        p.ws();
        if (p.i != p.n) throw new IllegalArgumentException("JSON 末尾有多余内容（位置 " + p.i + "）");
        return v;
    }

    private static final class P {
        final String s;
        final int n;
        int i;
        P(String s) { this.s = s; this.n = s.length(); }

        void ws() {
            while (i < n) {
                char c = s.charAt(i);
                if (c == ' ' || c == '\n' || c == '\r' || c == '\t') i++; else break;
            }
        }

        Object value(int depth) {
            if (depth > 256) throw new IllegalArgumentException("JSON 嵌套过深");
            ws();
            if (i >= n) throw new IllegalArgumentException("JSON 意外结束");
            char c = s.charAt(i);
            switch (c) {
                case '{': return object(depth);
                case '[': return array(depth);
                case '"': return string();
                case 't': expect("true"); return Boolean.TRUE;
                case 'f': expect("false"); return Boolean.FALSE;
                case 'n': expect("null"); return null;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return number();
                    throw new IllegalArgumentException("JSON 非法字符 '" + c + "'（位置 " + i + "）");
            }
        }

        void expect(String lit) {
            if (!s.startsWith(lit, i)) throw new IllegalArgumentException("JSON 期望 " + lit + "（位置 " + i + "）");
            i += lit.length();
        }

        Map<String, Object> object(int depth) {
            LinkedHashMap<String, Object> m = new LinkedHashMap<String, Object>();
            i++; // {
            ws();
            if (i < n && s.charAt(i) == '}') { i++; return m; }
            while (true) {
                ws();
                if (i >= n || s.charAt(i) != '"') throw new IllegalArgumentException("JSON 对象键必须是字符串（位置 " + i + "）");
                String k = string();
                ws();
                if (i >= n || s.charAt(i) != ':') throw new IllegalArgumentException("JSON 对象缺少冒号（位置 " + i + "）");
                i++;
                m.put(k, value(depth + 1));
                ws();
                if (i >= n) throw new IllegalArgumentException("JSON 对象未闭合");
                char c = s.charAt(i++);
                if (c == '}') return m;
                if (c != ',') throw new IllegalArgumentException("JSON 对象期望逗号或右括号（位置 " + (i - 1) + "）");
            }
        }

        List<Object> array(int depth) {
            ArrayList<Object> l = new ArrayList<Object>();
            i++; // [
            ws();
            if (i < n && s.charAt(i) == ']') { i++; return l; }
            while (true) {
                l.add(value(depth + 1));
                ws();
                if (i >= n) throw new IllegalArgumentException("JSON 数组未闭合");
                char c = s.charAt(i++);
                if (c == ']') return l;
                if (c != ',') throw new IllegalArgumentException("JSON 数组期望逗号或右括号（位置 " + (i - 1) + "）");
            }
        }

        String string() {
            i++; // opening quote
            StringBuilder sb = new StringBuilder();
            while (i < n) {
                char c = s.charAt(i++);
                if (c == '"') return sb.toString();
                if (c == '\\') {
                    if (i >= n) throw new IllegalArgumentException("JSON 字符串转义不完整");
                    char e = s.charAt(i++);
                    switch (e) {
                        case '"': sb.append('"'); break;
                        case '\\': sb.append('\\'); break;
                        case '/': sb.append('/'); break;
                        case 'b': sb.append('\b'); break;
                        case 'f': sb.append('\f'); break;
                        case 'n': sb.append('\n'); break;
                        case 'r': sb.append('\r'); break;
                        case 't': sb.append('\t'); break;
                        case 'u':
                            if (i + 4 > n) throw new IllegalArgumentException("JSON \\u 转义不完整");
                            int cp = Integer.parseInt(s.substring(i, i + 4), 16);
                            sb.append((char) cp);
                            i += 4;
                            break;
                        default: throw new IllegalArgumentException("JSON 非法转义 \\" + e);
                    }
                } else if (c < 0x20) {
                    throw new IllegalArgumentException("JSON 字符串含未转义控制字符");
                } else {
                    sb.append(c);
                }
            }
            throw new IllegalArgumentException("JSON 字符串未闭合");
        }

        Object number() {
            int start = i;
            if (s.charAt(i) == '-') i++;
            while (i < n) {
                char c = s.charAt(i);
                if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') i++; else break;
            }
            String t = s.substring(start, i);
            try {
                if (t.indexOf('.') < 0 && t.indexOf('e') < 0 && t.indexOf('E') < 0) return Long.valueOf(Long.parseLong(t));
                return Double.valueOf(Double.parseDouble(t));
            } catch (NumberFormatException e) {
                throw new IllegalArgumentException("JSON 非法数字：" + t);
            }
        }
    }

    // ------------------------------------------------------------ 输出

    static String write(Object o) {
        StringBuilder sb = new StringBuilder(256);
        w(o, sb);
        return sb.toString();
    }

    private static void w(Object o, StringBuilder sb) {
        if (o == null) { sb.append("null"); return; }
        if (o instanceof Boolean) { sb.append(o.toString()); return; }
        if (o instanceof Number) {
            if (o instanceof Double || o instanceof Float) {
                double d = ((Number) o).doubleValue();
                if (Double.isNaN(d) || Double.isInfinite(d)) sb.append("null"); else sb.append(o.toString());
            } else {
                sb.append(o.toString());
            }
            return;
        }
        if (o instanceof String) { q((String) o, sb); return; }
        if (o instanceof Map) {
            sb.append('{');
            boolean first = true;
            for (Object eo : ((Map<?, ?>) o).entrySet()) {
                Map.Entry<?, ?> e = (Map.Entry<?, ?>) eo;
                if (!first) sb.append(',');
                first = false;
                q(String.valueOf(e.getKey()), sb);
                sb.append(':');
                w(e.getValue(), sb);
            }
            sb.append('}');
            return;
        }
        if (o instanceof Iterable) {
            sb.append('[');
            boolean first = true;
            for (Object it : (Iterable<?>) o) {
                if (!first) sb.append(',');
                first = false;
                w(it, sb);
            }
            sb.append(']');
            return;
        }
        if (o instanceof Object[]) {
            sb.append('[');
            Object[] a = (Object[]) o;
            for (int i = 0; i < a.length; i++) {
                if (i > 0) sb.append(',');
                w(a[i], sb);
            }
            sb.append(']');
            return;
        }
        if (o instanceof int[]) {
            int[] a = (int[]) o;
            sb.append('[');
            for (int i = 0; i < a.length; i++) { if (i > 0) sb.append(','); sb.append(a[i]); }
            sb.append(']');
            return;
        }
        q(String.valueOf(o), sb);
    }

    private static void q(String s, StringBuilder sb) {
        sb.append('"');
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            switch (c) {
                case '"': sb.append("\\\""); break;
                case '\\': sb.append("\\\\"); break;
                case '\b': sb.append("\\b"); break;
                case '\f': sb.append("\\f"); break;
                case '\n': sb.append("\\n"); break;
                case '\r': sb.append("\\r"); break;
                case '\t': sb.append("\\t"); break;
                default:
                    if (c < 0x20) {
                        sb.append("\\u");
                        String hex = Integer.toHexString(c);
                        for (int k = hex.length(); k < 4; k++) sb.append('0');
                        sb.append(hex);
                    } else {
                        sb.append(c);
                    }
            }
        }
        sb.append('"');
    }
}
