using System;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 双开联机自测用的小开关：`DICE_COOP_ROLE=host` 的实例自动开房并自动按「开始游戏」，
    /// `DICE_COOP_ROLE=client` 的实例自动按配置里的 IP 加入。
    ///
    /// 为什么需要它：一台机器上两个游戏窗口，只有一个能拿到前台焦点，
    /// 用鼠标去点另一个窗口的「加入房间」既不可靠、也会打断玩家正在用的程序。
    /// 与其隔着屏幕点按钮，不如让插件自己在后台把房间流程走完——
    /// 这跟 `DICE_COOP_AUTO`（自动驾驶）是同一类"只在自测时启用"的开关，
    /// 平时（没设环境变量）完全不参与任何逻辑。
    /// </summary>
    internal static class LobbyRoleProbe
    {
        private static string _role;
        private static bool _inited;

        private static bool _roomTried;     // 开房 / 加入 已经试过
        private static bool _startTried;    // 开始游戏 已经试过
        private static float _at;
        private static float _startAt = -1f;

        internal static void Tick()
        {
            if (!_inited)
            {
                _inited = true;
                _role = (Environment.GetEnvironmentVariable("DICE_COOP_ROLE") ?? "").Trim().ToLowerInvariant();
                if (_role.Length == 0)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][自测] 没设 DICE_COOP_ROLE，不自动开房/加入（正常）");
                    return;
                }
                _at = (float)CoopClock.Seconds + 8f;
                DiceCoopPlugin.Log?.LogInfo("[Coop][自测] 角色 = " + _role + "，8 秒后自动" +
                    (_role == "host" ? "开房（人齐后再自动开始游戏）" : "加入"));
            }

            if (_role == null || _role.Length == 0) return;

            var plugin = DiceCoopPlugin.Instance;
            if (plugin == null) return;

            // ① 开房 / 加入
            if (!_roomTried)
            {
                if (CoopClock.Seconds < _at) return;

                if (_role == "host")
                {
                    if (DiceCoopPlugin.Runtime != null) { _roomTried = true; }
                    else
                    {
                        _roomTried = true;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自测] 自动开房");
                        plugin.StartHost();
                    }
                }
                else if (_role == "client")
                {
                    if (DiceCoopPlugin.Runtime != null) { _roomTried = true; }
                    // 房主可能要几秒才起来，先等一下再连；万一没连上由 Reconnect 继续重试
                    else if (CoopClock.Seconds >= _at + 6f)
                    {
                        _roomTried = true;
                        string addr = plugin.CfgJoinAddress();
                        DiceCoopPlugin.Log?.LogInfo("[Coop][自测] 自动加入 " + addr);
                        Reconnect.OnJoined();
                        plugin.StartClient(addr);
                    }
                }
            }

            // ② 房主：人齐了按「开始游戏」，把两个人一起送进交界地
            // ★ 2026-10-24（用户 m03925）：自测里"自动开始游戏"的动作已删除 ——
            //   开始游戏只能由玩家自己点。测试脚本要自动开始，请自己点。
        }
    }
}
