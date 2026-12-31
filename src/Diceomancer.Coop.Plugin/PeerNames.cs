using System;
using System.Collections.Generic;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 座位号 → 玩家昵称。
    ///
    /// 目的：现在界面上一律写 "P0 / P1"，将来真的用 Steam 联机时应该显示对方的 Steam 昵称。
    /// 所以先把「哪里取名字」这一层抽出来，界面只问 `PeerNames.Of(seat)`：
    ///
    ///   - 有名字（Steam 昵称 / 以后做的手输名字）→ 显示名字
    ///   - 没有名字（本地双开、离线、Steam 没起来）→ 退回 "P0 / P1"
    ///
    /// 取名字的来源按优先级：
    ///   1. `Set(seat, name)` 显式设定的（以后可以在联机房间里手动改名）
    ///   2. 会话里对方带的昵称（`CoopRuntime.PeerName(peer)`，传输层握手时带上）
    ///   3. Steam：`Steamworks.SteamFriends.GetPersonaName()`（只有本机自己的名字能从
    ///      Steam 直接拿到；别人的昵称要靠 Steam 大厅/好友接口，属于后面接 Steam 联机时再补）
    ///
    /// 这一层不做任何渲染，只做"名字从哪来"的兜底。
    /// </summary>
    internal static class PeerNames
    {
        // 显式设定的名字（座位号 → 昵称）
        private static readonly Dictionary<int, string> _manual = new Dictionary<int, string>();

        private static bool _steamProbed;
        private static string _localSteamName;
        private static int _localSeat = -1;

        /// <summary>手动指定某个座位的名字（空字符串表示清掉，退回默认）。</summary>
        internal static void Set(int seat, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) _manual.Remove(seat);
            else _manual[seat] = name.Trim();
        }

        /// <summary>当前本机的座位号（由 Runtime 在开局时告知；单人时是 0）。</summary>
        internal static void SetLocalSeat(int seat) { _localSeat = seat; }

        /// <summary>
        /// 座位号 → 显示用名字。永远不返回 null/空（兜底 "P{seat}"）。
        /// </summary>
        internal static string Of(int seat)
        {
            string s;
            if (_manual.TryGetValue(seat, out s) && !string.IsNullOrWhiteSpace(s)) return s;

            // 会话里对方带来的昵称（传输层如果带了的话）
            s = FromSession(seat);
            if (!string.IsNullOrWhiteSpace(s)) return s;

            // 本机自己的名字：Steam 昵称
            if (seat == _localSeat || (seat == 0 && _localSeat < 0))
            {
                s = LocalSteamName();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }

            return "P" + seat;
        }

        /// <summary>"名字（P1）" 这种形式，日志里用来同时看人和座位。</summary>
        internal static string OfWithSeat(int seat)
        {
            string n = Of(seat);
            return n == "P" + seat ? n : n + "（P" + seat + "）";
        }

        private static string FromSession(int seat)
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null) return null;
                var m = rt.GetType().GetMethod("PeerName",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                if (m == null) return null;
                return m.Invoke(rt, new object[] { seat }) as string;
            }
            catch { return null; }
        }

        /// <summary>
        /// 本机 Steam 昵称。Steamworks 不在/没初始化就返回 null（本地双开就是这种情况）。
        /// 反射调用，避免给不装 Steam 的构建加硬依赖。
        /// </summary>
        private static string LocalSteamName()
        {
            if (_steamProbed) return _localSteamName;
            _steamProbed = true;
            try
            {
                Type t = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    t = asm.GetType("Steamworks.SteamFriends", false);
                    if (t != null) break;
                }
                if (t == null) return null;

                // Steam 没初始化时 GetPersonaName 会返回 "Player" 或抛，两种都当没有
                var m = t.GetMethod("GetPersonaName", BindingFlags.Public | BindingFlags.Static);
                var name = m?.Invoke(null, null) as string;
                if (!string.IsNullOrWhiteSpace(name) && name != "Player") _localSteamName = name.Trim();
            }
            catch { }
            return _localSteamName;
        }
    }
}
