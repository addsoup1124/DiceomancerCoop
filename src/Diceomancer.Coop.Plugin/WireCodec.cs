using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 同步报文的自带编解码器。**不要再换回 `JsonUtility`。**
    ///
    /// 为什么：`JsonUtility` 在这个插件里把每一个动作都序列化成 `"{}"` ——
    /// 加上 `[Serializable]` 也没用（实测 `编解码自检 … json={}`），
    /// 结果每条报文都对端"无法解码"，看起来就像网络没通。
    /// 自己写一个反射编解码器反而最稳：不依赖 Unity 序列化器的任何怪癖。
    ///
    /// 格式（纯文本，`=` 左边是路径，右边是值；一行一条，方便直接看日志）：
    /// <code>
    /// =@                      ← 这是一个对象
    /// .HandIndex=i:2          ← 整数 / 布尔 / 枚举
    /// .TargetKind=i:1
    /// .Note=s:随便什么
    /// .Cost=f:1.5             ← 浮点
    /// .Args=#:2               ← 数组，长度 2
    /// .Args[0]=@
    /// .Args[0].Kind=i:1
    /// .Args[0].L=i:7
    /// </code>
    ///
    /// 支持：基本类型、枚举、字符串、`IList`/数组、任意嵌套的普通类（按 public 实例字段递归）。
    /// 不支持：字典、Unity 对象引用 —— 这类东西本来也不该进报文，身份要编码成 ID 再传。
    /// </summary>
    internal static class WireCodec
    {
        private const string NullMark = "~null";

        internal static string Write(object root)
        {
            var sb = new StringBuilder();
            W(sb, "", root);
            return sb.ToString();
        }

        internal static object Read(Type type, string text)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in text.Split('\n'))
            {
                if (line.Length == 0) continue;
                int eq = line.IndexOf('=');
                // 根对象的键是空串，所以这里只能是 `eq < 0`，不能是 `eq <= 0`
                if (eq < 0) continue;
                map[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
            if (map.Count == 0) return null;
            return R(map, "", type);
        }

        // ── 写 ─────────────────────────────────────────────────────

        private static void W(StringBuilder sb, string key, object v)
        {
            if (v == null) { Line(sb, key, NullMark); return; }

            var t = v.GetType();

            if (v is string s) { Line(sb, key, "s:" + Escape(s)); return; }
            if (v is bool b) { Line(sb, key, b ? "i:1" : "i:0"); return; }
            if (t.IsEnum) { Line(sb, key, "i:" + Convert.ToInt64(v, CultureInfo.InvariantCulture)); return; }

            if (v is float || v is double || v is decimal)
            {
                Line(sb, key, "f:" + Convert.ToDouble(v, CultureInfo.InvariantCulture)
                    .ToString("R", CultureInfo.InvariantCulture));
                return;
            }

            if (v is byte || v is sbyte || v is short || v is ushort ||
                v is int || v is uint || v is long || v is ulong || v is char)
            {
                Line(sb, key, "i:" + Convert.ToInt64(v, CultureInfo.InvariantCulture));
                return;
            }

            if (v is IList list)
            {
                Line(sb, key, "#:" + list.Count);
                for (int i = 0; i < list.Count; i++) W(sb, key + "[" + i + "]", list[i]);
                return;
            }

            Line(sb, key, "@");
            foreach (var f in Fields(t))
            {
                var fv = f.GetValue(v);
                if (fv == null) continue;                 // 空字段不写，省字节
                W(sb, key + "." + f.Name, fv);
            }
        }

        private static void Line(StringBuilder sb, string key, string val)
        {
            sb.Append(key).Append('=').Append(val).Append('\n');
        }

        // ── 读 ─────────────────────────────────────────────────────

        private static object R(Dictionary<string, string> map, string key, Type type)
        {
            map.TryGetValue(key, out var raw);
            if (raw == null) return Default(type);
            if (raw == NullMark) return null;

            if (raw.StartsWith("#:", StringComparison.Ordinal))
            {
                int n = int.Parse(raw.Substring(2), CultureInfo.InvariantCulture);
                var elemT = type.IsArray ? type.GetElementType() : typeof(object);
                var arr = Array.CreateInstance(elemT, n);
                for (int i = 0; i < n; i++) arr.SetValue(R(map, key + "[" + i + "]", elemT), i);
                return arr;
            }

            if (raw == "@")
            {
                object obj;
                try { obj = Activator.CreateInstance(type, true); }
                catch { return Default(type); }

                foreach (var f in Fields(type))
                {
                    if (!map.ContainsKey(key + "." + f.Name)) continue;
                    var fv = R(map, key + "." + f.Name, f.FieldType);
                    if (fv != null || !f.FieldType.IsValueType) f.SetValue(obj, fv);
                }
                return obj;
            }

            if (raw.StartsWith("s:", StringComparison.Ordinal))
            {
                string s = Unescape(raw.Substring(2));
                return type == typeof(string) ? s : s;
            }

            if (raw.StartsWith("f:", StringComparison.Ordinal))
            {
                double d = double.Parse(raw.Substring(2), CultureInfo.InvariantCulture);
                if (type == typeof(float)) return (float)d;
                if (type == typeof(double)) return d;
                return Convert.ChangeType(d, type, CultureInfo.InvariantCulture);
            }

            if (raw.StartsWith("i:", StringComparison.Ordinal))
            {
                long l = long.Parse(raw.Substring(2), CultureInfo.InvariantCulture);
                if (type.IsEnum) return Enum.ToObject(type, l);
                if (type == typeof(bool)) return l != 0;
                if (type == typeof(char)) return (char)l;
                try { return Convert.ChangeType(l, type, CultureInfo.InvariantCulture); }
                catch { return Default(type); }
            }

            return Default(type);
        }

        private static object Default(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;

        private static IEnumerable<FieldInfo> Fields(Type t)
        {
            // 只取 public 实例字段 —— 报文里出现的本来就是这些
            return t.GetFields(BindingFlags.Public | BindingFlags.Instance);
        }

        private static string Escape(string s)
        {
            if (s.IndexOf('\\') < 0 && s.IndexOf('\n') < 0 && s.IndexOf('\r') < 0) return s;
            return s.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r");
        }

        private static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    i++;
                    sb.Append(s[i] == 'n' ? '\n' : s[i] == 'r' ? '\r' : s[i]);
                }
                else sb.Append(s[i]);
            }
            return sb.ToString();
        }
    }
}
