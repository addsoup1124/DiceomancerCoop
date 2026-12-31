using System;
using LiteNetLib.Utils;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 快速SL 的联机握手（房主权威）。
    ///
    /// 规则（用户定的）：任意一端发起 → **房主确认** → 两端一起重开。
    ///  · 房主自己点：等于自己同意，直接广播「开始」并重开；
    ///  · 客人点：只发「请求」，自己不重开；房主打开暂停菜单看到「P1 请求中」，
    ///    再点一下「快速SL」= 同意 → 广播「开始」→ 两端各自回到本节点开始前。
    ///  · 客人收到「开始」就跟着重开。
    ///
    /// 只用消息驱动，没有轮询、没有"等够 N 秒"。
    /// </summary>
    internal static class QuickSLCoop
    {
        private const byte KindRequest = 1;
        private const byte KindGrant = 2;

        /// <summary>消息体：Kind + 发起者座位（座位只用于显示，身份以发送方为准）。</summary>
        internal sealed class Msg : INetSerializable
        {
            public byte Kind;
            public byte Seat;

            public void Serialize(NetDataWriter writer)
            {
                writer.Put(Kind);
                writer.Put(Seat);
            }

            public void Deserialize(NetDataReader reader)
            {
                Kind = reader.GetByte();
                Seat = reader.GetByte();
            }
        }

        private static CoopRuntime _rt;

        /// <summary>房主侧：谁在请求（null = 没人请求）。</summary>
        internal static string PendingFrom;

        /// <summary>房主把请求记下来之后，菜单要重画一次（由 QuickSLMenu 消费）。</summary>
        internal static Action Changed;

        internal static bool InRoom
        {
            get { try { return _rt != null && _rt.Session != null; } catch { return false; } }
        }

        internal static bool IsHost
        {
            get { try { return InRoom && _rt.Session.IsHost; } catch { return false; } }
        }

        internal static void Subscribe(CoopRuntime runtime)
        {
            if (runtime == null || runtime.Session == null) return;
            _rt = runtime;
            PendingFrom = null;

            try
            {
                runtime.Session.Register<Msg>(NetMsg.QuickSLCall, OnMsg);
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] ✔ 联机握手已挂（"
                    + (runtime.Session.IsHost ? "房主：客人请求 → 我点一下同意" : "客人：我点 = 发请求给房主")
                    + "）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 联机握手挂失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 按钮被点。返回 true = 已经把这件事交出去了（发了请求 / 已经开始重开）。
        /// </summary>
        internal static bool Ask()
        {
            if (!InRoom)
            {
                // 单机：直接就地重开。
                return QuickSL.Restart();
            }

            try
            {
                if (IsHost)
                {
                    Grant("你自己");
                    return true;
                }

                var msg = new Msg { Kind = KindRequest, Seat = 0 };
                _rt.Session.SendToHost(NetMsg.QuickSLCall, msg, true);
                Banner.Show("已请求快速SL，等房主在暂停菜单里同意", 5f);
                DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 已向房主发出请求（我不自己重开）");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 发起失败：" + ex.Message);
                Banner.Show("快速SL 发起失败，看日志", 5f);
                return false;
            }
        }

        /// <summary>房主同意：广播「开始」，然后自己也重开。</summary>
        private static void Grant(string who)
        {
            PendingFrom = null;
            try
            {
                _rt.Session.Broadcast(NetMsg.QuickSLCall, new Msg { Kind = KindGrant, Seat = 0 }, true);
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 广播「开始」失败（我自己仍会重开）：" + ex.Message);
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 房主同意（发起=" + who + "）→ 广播开始 + 我自己重开");
            Banner.Show("快速SL：两端一起回到本节点开始前", 4f);
            QuickSL.Restart();
        }

        private static void OnMsg(PeerId sender, Msg msg)
        {
            try
            {
                if (msg.Kind == KindRequest)
                {
                    if (!IsHost)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 收到请求但我不是房主，忽略");
                        return;
                    }

                    PendingFrom = sender.ToString();
                    DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] " + PendingFrom
                        + " 请求快速SL（我在暂停菜单点一下「快速SL」就是同意）");
                    Banner.Show(PendingFrom + " 请求快速SL：打开暂停菜单点「快速SL」同意", 6f);

                    var cb = Changed;
                    if (cb != null) { try { cb(); } catch { } }
                    return;
                }

                if (msg.Kind == KindGrant)
                {
                    if (IsHost) return;   // 房主自己已经重开了
                    DiceCoopPlugin.Log?.LogInfo("[Coop][快速SL] 房主同意 → 我跟着重开");
                    Banner.Show("房主开始了快速SL，跟着回到本节点开始前", 4f);
                    QuickSL.Restart();
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][快速SL] 处理联机消息失败：" + ex.Message);
            }
        }
    }
}
