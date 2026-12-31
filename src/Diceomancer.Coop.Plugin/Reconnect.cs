using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 掉线自动重连 + 掉线提示。
    ///
    /// 规则（都是"别打扰玩家"优先）：
    ///   · **客人**掉线 → 记住上次的大厅号，自己重试 3 次（间隔 3 / 6 / 12 秒），
    ///     每次在横幅上报一句；三次都失败就停下来，提示让房主再邀请一次。
    ///   · **房主**不重连 —— 房间是他开的，大厅还在，他只需要等人回来。
    ///   · 用户自己点「离开房间」→ `Suppressed = true`，绝不偷偷把连接拉回来。
    ///   · 队友掉线 / 回来 → 横幅提示一句，不弹窗、不拦操作。
    ///
    /// 重连成功之后，`RunBootstrap` 会发现名单变多，自动重发种子 / 地图 / 紫雾 / 敌人快照，
    /// 所以重连回来的人拿到的是当前世界状态，而不是自己新生成的一张图。
    /// </summary>
    internal static class Reconnect
    {
        private const int MaxAttempts = 3;
        private static readonly float[] Backoff = { 3f, 6f, 12f };

        /// <summary>上次成功进过的大厅号（Steam 模式下客人靠它重连）。</summary>
        internal static ulong LastLobby;

        /// <summary>
        /// 上一次客机用的 join 目标原样记下来（"大厅号"或"IP:端口"都行，`StartClient` 本来就吃字符串）。
        ///
        /// 为什么需要它：`LastLobby` 只有 Steam 传输才填得出来。IP 直连时它恒为 0，
        /// 掉线后 `if (LastLobby == 0) return;` 会让重连**静默失效** —— 玩家只觉得卡住了。
        /// </summary>
        internal static string LastTarget;

        /// <summary>用户主动离开了 → 不要自动重连。</summary>
        internal static bool Suppressed;

        private static bool _hadSession;
        private static bool _wasClient;
        private static float _lostAt;
        private static int _attempts;
        private static float _nextAttempt;

        private static readonly List<int> _lastSeats = new List<int>();

        /// <summary>用户主动断开时调用。</summary>
        internal static void OnIntentionalLeave()
        {
            Suppressed = true;
            _hadSession = false;
            _wasClient = false;
            _lostAt = 0f;
            _attempts = 0;
        }

        /// <summary>房主开房 / 客人首次进房成功后调用，清掉"用户主动离开"的抑制。</summary>
        internal static void OnJoined()
        {
            Suppressed = false;
            _attempts = 0;
            _lostAt = 0f;
        }

        internal static void Tick()
        {
            try
            {
                float now = (float)CoopClock.Seconds;
                var rt = DiceCoopPlugin.Runtime;
                bool live = rt?.Session != null;

                if (live)
                {
                    // 记下大厅号，掉线后要用它回去
                    var steam = rt.Session.Transport as Diceomancer.Coop.SteamTransport;
                    if (steam != null && steam.LobbyId != 0) LastLobby = steam.LobbyId;
                    _wasClient = DiceCoopPlugin.LocalPeerIndex != 0;

                    if (!_hadSession)
                    {
                        _hadSession = true;
                        _attempts = 0;
                    }
                    _lostAt = 0f;
                    _nextAttempt = 0f;
                }

                WatchSeats(rt, live);

                if (!live) WatchSessionLost(now);

                Banner.Tick();
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][重连] 出错：" + ex.Message);
            }
        }

        /// <summary>队友掉线 / 回来各报一句。只在真的变了的时候说，别刷屏。</summary>
        private static void WatchSeats(Diceomancer.Coop.CoopRuntime rt, bool live)
        {
            if (!live)
            {
                _lastSeats.Clear();
                return;
            }

            int me = DiceCoopPlugin.LocalPeerIndex;
            var seats = rt.Roster.Where(s => s != me).ToList();
            seats.Sort();

            if (_lastSeats.Count > 0)
            {
                foreach (var gone in _lastSeats.Where(s => !seats.Contains(s)).ToList())
                {
                    bool stale = PlayerStateSync.StateOf(gone) != null;
                    Banner.Show("P" + gone + (stale ? " 掉线了" : " 离开房间了"), 3.5f);
                }
                foreach (var back in seats.Where(s => !_lastSeats.Contains(s)).ToList())
                    Banner.Show("P" + back + " 来了", 3f);
            }

            _lastSeats.Clear();
            _lastSeats.AddRange(seats);
        }

        private static void WatchSessionLost(float now)
        {
            if (Suppressed || !_hadSession) return;

            if (_lostAt <= 0f)
            {
                _lostAt = now;
                Banner.Show("和房间的连接断了" + (_wasClient ? "，正在尝试重连…" : "（房间还开着，等人回来）"), 5f);
            }

            // 房主不重连：房间是他开的，大厅还在
            if (!_wasClient) return;

            string target = LastLobby != 0 ? LastLobby.ToString() : LastTarget;
            if (string.IsNullOrEmpty(target))
            {
                // 走到这里说明连"上次连的是哪儿"都不知道，重连无从谈起 —— 至少说一句
                if (_attempts == 0)
                {
                    _attempts = MaxAttempts;
                    Banner.Show("不知道上次连的是哪个房间，重连不了：让对方再邀请你一次", 8f);
                }
                return;
            }
            if (_attempts >= MaxAttempts)
            {
                Suppressed = true;
                Banner.Show("重连失败：让对方在 Steam 里再邀请你一次", 8f);
                return;
            }

            if (now < _nextAttempt) return;

            _attempts++;
            _nextAttempt = now + Backoff[Mathf.Min(_attempts - 1, Backoff.Length - 1)];

            var plugin = DiceCoopPlugin.Instance;
            if (plugin == null) return;

            DiceCoopPlugin.Log?.LogInfo("[Coop][重连] 第 " + _attempts + "/" + MaxAttempts + " 次尝试回到房间 " + target);
            Banner.Show("正在重连（" + _attempts + "/" + MaxAttempts + "）…", 3f);
            try { plugin.StartClient(target); }
            catch (Exception ex) { DiceCoopPlugin.Log?.LogWarning("[Coop][重连] 启动失败：" + ex.Message); }
        }

        internal static void Reset()
        {
            _hadSession = false;
            _wasClient = false;
            _lostAt = 0f;
            _attempts = 0;
            _nextAttempt = 0f;
            _lastSeats.Clear();
        }
    }
}
