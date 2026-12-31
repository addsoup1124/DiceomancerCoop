using System;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// Steam 好友"直接加入"的接线处。
    ///
    /// ── 真实链路（不是模拟）────────────────────────────────────
    ///   房主建大厅 → `SteamFriends.SetRichPresence("connect", "+connect_lobby <id>")`
    ///   → 好友的 Steam 好友列表里出现「加入游戏」，或在弹窗里点接受
    ///   → Steam 回调 `GameLobbyJoinRequested_t`（或进程命令行带 `+connect_lobby <id>`）
    ///   → 我们把大厅号记下来，交给 <see cref="LobbyFlow.JoinRoom"/> 建客户端会话。
    ///
    /// 大厅回调由 <see cref="SteamTransport"/> 自己注册（它持有 `Callback&lt;GameLobbyJoinRequested_t&gt;`），
    /// 这里只是订阅它抛出来的静态事件 + 补一条命令行入口。
    /// </summary>
    internal static class SteamJoin
    {
        /// <summary>Steam 送进来的大厅号。0 = 还没收到邀请。</summary>
        internal static ulong PendingLobby;

        /// <summary>方便 UI 判断能不能点「加入房间」。</summary>
        internal static bool HasInvite => PendingLobby != 0;

        private static bool _installed;

        internal static void Install()
        {
            if (_installed) return;
            _installed = true;

            // 没开房也要能收到「加入游戏」（见 SteamTransport.ListenInvites 的注释）
            SteamTransport.ListenInvites();

            // 1) Steam 回调 → 静态事件
            try
            {
                SteamTransport.LobbyInviteReceived += OnInvite;
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ Steam 好友加入：已挂 GameLobbyJoinRequested");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] Steam 好友加入挂钩失败：" + ex.Message);
            }

            // 2) 命令行 +connect_lobby（Steam 从外部把游戏拉起来时走这条）
            try
            {
                ulong fromArgs = SteamTransport.ParseConnectLobbyArg(Environment.GetCommandLineArgs());
                if (fromArgs != 0)
                {
                    DiceCoopPlugin.Log?.LogInfo($"[Coop] 命令行带了 +connect_lobby {fromArgs}");
                    PendingLobby = fromArgs;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 解析 +connect_lobby 失败：" + ex.Message);
            }
        }

        private static void OnInvite(ulong lobbyId)
        {
            if (lobbyId == 0) return;
            PendingLobby = lobbyId;
            DiceCoopPlugin.Log?.LogInfo($"[Coop][Steam] 好友邀请进来：大厅 {lobbyId}");

            // **不自动进房**（用户 m04040）。
            // 邀请是别人的动作，进不进这个房间是玩家自己的动作：我们只把界面推到
            // 他眼前，把大厅号写在连接信息那行，剩下的交给「加入房间」。
            try
            {
                AutoPilot.NoteLobbyFromMenu();
                if (DiceCoopPlugin.Runtime != null)
                {
                    Banner.Show("收到好友的房间邀请，但你已经在房间里了", 5f);
                    return;
                }
                LobbyFlow.Open();
                Banner.Show("收到好友邀请：在联机房间里点「加入房间」", 8f);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][Steam] 处理邀请失败：" + ex.Message);
            }
        }

        /// <summary>房主：打开 Steam 好友邀请弹窗。</summary>
        internal static bool InviteFriends()
        {
            var t = DiceCoopPlugin.Runtime?.Session?.Transport as SteamTransport;
            if (t == null) return false;
            return t.InviteFriends();
        }

        /// <summary>调试用：把状态打进日志。</summary>
        internal static string DebugState() =>
            $"待处理邀请={PendingLobby} 大厅={(DiceCoopPlugin.Runtime?.Session?.Transport as SteamTransport)?.LobbyId ?? 0}";
    }
}
