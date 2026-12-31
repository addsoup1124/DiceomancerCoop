using System;
using System.Collections.Generic;
using Diceomancer.Coop;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 队友详情里的「遗物清单」：**点开才问、问一次答一次**。
    ///
    /// 为什么不常推：遗物是自己攒的、自己看的（`PlayerStateSync.Capture` 里写着同一条理由）。
    /// 但"想看的时侯能看"是用户要的 —— 队友面板二级界面被打开的那一刻，向那一端要一份，
    /// 回了就够。没人点 = 一个字都不走网络；点开一次 = 一问一答两条报文。
    ///
    /// 两端都注册同一对报文：谁点谁问，对面的**本人**回答（点对点，不广播）。
    /// 走 `SendGuaranteed`：一次性事件，丢一条那页就永远空着，而"空着"跟"他没有"
    /// 长得一模一样，等多久也不会自己好。
    ///
    /// 缓存只在内存里，换会话（<see cref="Reset"/>）就清 —— 绝不留着上一局的遗物当现在的。
    /// </summary>
    internal static class TeammateDetail
    {
        private sealed class Entry
        {
            public int Count;
            public string Relics = "";
            public string Descs = "";
            public double At;
        }

        private static CoopRuntime _bound;
        private static readonly Dictionary<int, Entry> _cache = new Dictionary<int, Entry>();
        private static readonly Dictionary<int, double> _askedAt = new Dictionary<int, double>();

        /// <summary>
        /// 同一个座位两次请求之间的最小间隔。
        /// **不是超时**（没有任何"等够多久就自己走"）：纯粹防连点 ——
        /// 点开 → 关掉 → 立刻又点开，这种手速下别连着发两条一样的报文。
        /// </summary>
        private const double AskGap = 2.0;

        /// <summary>换会话 / 重开一局：旧局读到的东西一律丢掉。</summary>
        internal static void Reset()
        {
            _cache.Clear();
            _askedAt.Clear();
            _bound = null;
        }

        /// <summary>
        /// 我手上有没有这个座位的遗物清单。
        /// `count &lt; 0` = 对方回了，但那一端读不到（旧版本 / 还没进局）。
        /// </summary>
        internal static bool TryGet(int seat, out string relics, out int count)
        {
            relics = "";
            count = 0;

            Entry e;
            if (!_cache.TryGetValue(seat, out e) || e == null) return false;

            relics = e.Relics ?? "";
            count = e.Count;
            return true;
        }

        /// <summary>同一份缓存里的说明（和 <see cref="TryGet"/> 的 `relics` 同下标对应）。</summary>
        internal static string Descs(int seat)
        {
            Entry e;
            if (!_cache.TryGetValue(seat, out e) || e == null) return null;
            return e.Descs;
        }

        /// <summary>
        /// 点开某人的详情：向他要一份遗物清单。
        /// 他回不回是他的事 —— 面板会先显示"还没收到"，回了下一帧就变。
        /// </summary>
        internal static void Request(int seat)
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null || seat < 0) return;
                if (seat == DiceCoopPlugin.LocalPeerIndex) return;   // 自己的遗物不用问

                Bind(rt);

                double now = CoopClock.Seconds;
                double last;
                if (_askedAt.TryGetValue(seat, out last) && now - last < AskGap) return;
                _askedAt[seat] = now;

                var msg = new TeammateDetailRequestMsg
                {
                    Peer = DiceCoopPlugin.LocalPeerIndex,
                    About = seat
                };
                rt.Session.SendGuaranteed(NetMsg.TeammateDetailRequest, msg, new PeerId(seat), ok =>
                {
                    if (ok)
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][队友] P" + seat + " 的遗物清单：请求已送达，等他回");
                    }
                    else
                    {
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][队友] P" + seat + " 的遗物清单：请求没送达（他掉线了，或者对端还是没有这条报文的旧版本）");
                    }
                });

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 打开 P" + seat + " 的详情 → 向他要一份遗物清单");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 请求遗物清单出错：" + ex.Message);
            }
        }

        /// <summary>有人要看我的遗物：把自己身上的念一份回去（点对点）。</summary>
        private static void OnRequest(PeerId from, TeammateDetailRequestMsg msg)
        {
            try
            {
                var rt = DiceCoopPlugin.Runtime;
                if (rt == null || rt.Session == null) return;

                if (msg == null) return;

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 收到请求：P" + msg.Peer +
                                            " 想看 P" + msg.About + " 的遗物（From=" + from.Value + "）");

                // 座位号 0 是**房主本人**，合法。以前这里写 `> 0`，房主点开队友详情时
                // asker 被算成 0 就直接 return —— 请求在对端静默消失，两边日志一个字都没有。
                int asker = msg.Peer >= 0 ? msg.Peer : from.Value;
                if (asker < 0) return;

                int about = msg == null ? 0 : msg.About;
                if (about <= 0) about = DiceCoopPlugin.LocalPeerIndex;

                // 问的不是我 → 这条包只可能是"客机问另一个客机"（星形传输，先落到房主手里）。
                // 房主转给该答的那一端；客机自己收到这种包说明谁把地址搞错了，丢掉别乱答。
                // **绝不代答**：把房主的遗物画在别人名字底下，比"暂时看不到"糟得多。
                if (about != DiceCoopPlugin.LocalPeerIndex)
                {
                    if (!rt.IsHost)
                    {
                        DiceCoopPlugin.Log?.LogWarning(
                            "[Coop][队友] 收到问 P" + about + " 遗物的请求，但我不是他也不是房主 → 丢掉");
                        return;
                    }

                    rt.Session.SendGuaranteed(NetMsg.TeammateDetailRequest, msg, new PeerId(about), ok =>
                    {
                        if (!ok)
                        {
                            DiceCoopPlugin.Log?.LogWarning(
                                "[Coop][队友] 把 P" + asker + " 的请求转给 P" + about + " 没送达（他掉线了）");
                        }
                    });

                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][队友] P" + asker + " 要看 P" + about + " 的遗物 → 房主转给他");
                    return;
                }

                int count;
                string descs;
                string names = PlayerStateSync.CaptureRelics(out count, out descs);

                var reply = new TeammateDetailReplyMsg
                {
                    Peer = DiceCoopPlugin.LocalPeerIndex,
                    Ask = asker,
                    // null = 我这儿读不到（还没进局 / 反射没抓到手柄）→ 让面板如实写"读不到"，
                    // 不要拿 0 冒充"他没有遗物"。
                    Count = names == null ? -1 : count,
                    Relics = names ?? "",
                    Descs = descs ?? ""
                };

                rt.Session.SendGuaranteed(NetMsg.TeammateDetailReply, reply, new PeerId(asker), ok =>
                {
                    if (!ok)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 回 P" + asker + " 的遗物清单没送达（他掉线了）");
                    }
                });

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] P" + asker + " 要看我的遗物 → 回了他 " +
                                            (names == null ? "「读不到」" : count + " 个"));
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 回应遗物清单出错：" + ex.Message);
            }
        }

        /// <summary>他回了：记下来，面板下一次刷新就会画出来。</summary>
        private static void OnReply(PeerId from, TeammateDetailReplyMsg msg)
        {
            try
            {
                if (msg == null) return;

                // 这条回答不是给我的 → 客机回的包同样只能落到房主手里，房主转给提问的那个人。
                // 房主自己问的时候 Ask 就是房主，直接往下收。
                if (msg.Ask >= 0 && msg.Ask != DiceCoopPlugin.LocalPeerIndex)
                {
                    var rtRelay = DiceCoopPlugin.Runtime;
                    if (rtRelay == null || rtRelay.Session == null || !rtRelay.IsHost) return;

                    rtRelay.Session.SendGuaranteed(NetMsg.TeammateDetailReply, msg, new PeerId(msg.Ask), ok =>
                    {
                        if (!ok)
                        {
                            DiceCoopPlugin.Log?.LogWarning(
                                "[Coop][队友] 把 P" + msg.Peer + " 的遗物转给 P" + msg.Ask + " 没送达（他掉线了）");
                        }
                    });

                    DiceCoopPlugin.Log?.LogInfo(
                        "[Coop][队友] P" + msg.Peer + " 的遗物清单 → 房主转给 P" + msg.Ask);
                    return;
                }

                int who = msg.Peer >= 0 ? msg.Peer : from.Value;
                if (who < 0 || who == DiceCoopPlugin.LocalPeerIndex) return;

                _cache[who] = new Entry
                {
                    Count = msg.Count,
                    Relics = msg.Relics ?? "",
                    Descs = msg.Descs ?? "",
                    At = CoopClock.Seconds
                };

                DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 收到 P" + who + " 的遗物清单：" +
                                            (msg.Count < 0 ? "那边读不到" : msg.Count + " 个"));
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 收遗物清单出错：" + ex.Message);
            }
        }

        /// <summary>
        /// 绑报文（每个运行时只绑一次；换会话重新绑并清空缓存）。
        /// 调用点：`TeammatePanel.Tick` 每帧（幂等，只做一次引用比较）+ `Request` 里兜底。
        /// **必须有人无条件调它**：被问的那一端也得先绑上，否则"先被人看"的人永远不回答。
        /// </summary>
        internal static void Bind(CoopRuntime rt)
        {
            if (rt == null || rt.Session == null) return;
            if (ReferenceEquals(_bound, rt)) return;

            Reset();
            _bound = rt;

            try { rt.Session.Register<TeammateDetailRequestMsg>(NetMsg.TeammateDetailRequest, OnRequest); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 注册「要我遗物」报文失败：" + ex.Message);
            }

            try { rt.Session.Register<TeammateDetailReplyMsg>(NetMsg.TeammateDetailReply, OnReply); }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][队友] 注册「遗物清单回应」报文失败：" + ex.Message);
            }
        }
    }
}
