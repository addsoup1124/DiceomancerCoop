using System;
using System.Collections.Generic;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// **自测专用**：同一台机器跑两个客户端时，代替"Steam 邀请"把两边连起来。
    ///
    /// 联机正式形态是 Steam 邀请：房主建大厅 → `ActivateGameOverlayInviteDialog` →
    /// 好友接受 → `GameLobbyJoinRequested` → 自动进房。同机双开没有好友、没有邀请弹窗，
    /// 这条路走不通；而屏幕只有一个、两个实例都全屏叠在 0,0，靠真鼠标点会抢前台失败
    /// （实测把「创建房间」点成了「离开房间」）。所以本地联调由这个驱动器代劳：
    /// 它调用的是**面板上那颗按钮的同一个 handler**，不是绕开游戏逻辑的旁路。
    ///
    /// 开关：`DICE_COOP_AUTOLINK=1`，另用 `DICE_COOP_TAG`（A/B）决定谁是房主。
    /// 关掉这个环境变量，一切照旧 —— 玩家永远走 Steam 邀请，不会看到这套东西。
    /// </summary>
    internal static class AutoLink
    {
        private static bool _enabled, _checked;
        private static float _next;
        private static bool _client, _roleKnown;
        private static float _startedAt;

        /// <summary>
        /// 谁是客人：用 `DICE_COOP_TAG=B` 指定。**不能**用 "Runtime 还是 null 就先当房主" ——
        /// 两个刚启动的进程都还没有会话，那样两边都会去建房间，客人永远连不上。
        /// </summary>
        private static bool IsClient
        {
            get
            {
                if (!_roleKnown)
                {
                    _roleKnown = true;
                    _client = string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_TAG"),
                        "B", StringComparison.OrdinalIgnoreCase);
                    if (!_enabled && Environment.GetEnvironmentVariable("DICE_COOP_AUTOLINK") == "1")
                    {
                        // Enabled 可能还没取过，这里顺手记录一次
                        _enabled = true;
                    }
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自测] 本机角色：" + (_client ? "客人(B)" : "房主(A)"));
                }
                return _client;
            }
        }

        /// <summary>已经按过「创建房间 / 加入房间」。</summary>
        private static bool _pressedRoom;
        /// <summary>房主已经按过「开始游戏」。</summary>
        private static bool _pressedStart;
        /// <summary>本机职业已经落子。</summary>
        private static bool _pickedCareer;
        /// <summary>本机职业已经按确认。</summary>
        private static bool _confirmedCareer;

        /// <summary>记录一下最后做过什么，方便日志/诊断。</summary>
        private static string _last = "-";

        internal static bool Enabled
        {
            get
            {
                if (!_checked)
                {
                    _checked = true;
                    _enabled = Environment.GetEnvironmentVariable("DICE_COOP_AUTOLINK") == "1";
                    if (_enabled)
                        DiceCoopPlugin.Log?.LogInfo(
                            "[Coop][自测] 本机双开驱动器已开（只用于同一台机器上连两个客户端；" +
                            "真正的玩家走 Steam 邀请，不经过这里）");
                }
                return _enabled;
            }
        }

        internal static void Tick()
        {
            if (!Enabled) return;

            float now = (float)CoopClock.Seconds;
            if (now < _next) return;
            _next = now + 0.7f;

            try { Step(); }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][自测] 出错：" + e.Message); }
        }

        private static void Step()
        {
            var rt = DiceCoopPlugin.Runtime;
            int roster = rt?.RosterCount ?? 0;
            bool host = !IsClient;

            if (_startedAt <= 0f) _startedAt = (float)CoopClock.Seconds;

            // ① 建/进房间（只在没有会话时做一次）
            if (!_pressedRoom && (rt == null || rt.Session == null))
            {
                _pressedRoom = true;
                _last = host ? "create" : "join";
                LobbyUI.PressForTest(_last);
                return;
            }

            // ② 房主：**必须等真人真的连进来**（Session.PlayerCount >= 2）才按「开始游戏」。
            //
            // 这里原来留了「等 25 秒没人就自己开」的超时兜底，结果就是用户 m09467 看到的：
            // 房主自己进局、客人还停在主菜单。没有"人齐了才开"的判据，就等于没有联机。
            // 所以：不看 RosterCount 缓存，直接看连接的玩家数；人没齐就一直等，并打印在等谁。
            if (host && !_pressedStart && rt?.Session != null)
            {
                int players = rt.Session.PlayerCount;
                // 自测专用：DICE_COOP_SOLO=1 允许一个人就开，用来做"同种子两次生成结果是否一致"的实验。
                // 正常游玩不会有这个变量，所以不影响"人齐才开"。
                bool solo = string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_SOLO"), "1", StringComparison.Ordinal);
                if (players < 2 && !solo)
                {
                    _last = "等队友进房（现在 " + players + " 人）";
                    return;
                }
                // ★ 2026-10-24（用户 m03960）：从这里往下全部删除 ——
                //   「按开始游戏」「挑职业」「按确认」都是玩家自己的动作，模块不替他做。
                _pressedStart = true;
                _last = "人齐了（等玩家自己按「开始游戏」）";
            }

            // ②-③ 已删除：替玩家按「准备」、挑职业、按「确认」、按「开始游戏」。
        }

        /// <summary>
        /// 座位 → 三种颜色。两个人时故意**不一样**：P0 水/火/心，P1 火/心/水。
        /// 这样职业不同，正好能检验"职业不该被同步成同一个人"那条（用户 m09168）。
        /// </summary>
        private static int[] ColorsFor(int seat)
        {
            switch (seat & 3)
            {
                case 0: return new[] { 0, 1, 2 };
                case 1: return new[] { 1, 2, 0 };
                case 2: return new[] { 2, 0, 1 };
                default: return new[] { 0, 2, 1 };
            }
        }

        internal static void Reset()
        {
            _pressedRoom = _pressedStart = _pickedCareer = _confirmedCareer = false;
            _last = "-";
        }

        internal static string Describe() =>
            "自测驱动=" + (Enabled ? "开" : "关") + " 最后动作=" + _last;
    }
}
