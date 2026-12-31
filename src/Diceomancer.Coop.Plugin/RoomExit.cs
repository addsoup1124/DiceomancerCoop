using System;
using System.Reflection;
using HarmonyLib;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 「回主菜单 = 离开房间」，两头都要管。
    ///
    /// 挂点：`UI.LevelLoader::LoadMainMenuScene`（全游戏只有
    /// `UI.GameOverScreen::BackToMainMenu` 与 `UI.PauseMenu::BackToMainMenu` 两个调用点）。
    ///
    /// 规则（用户 m00922）：
    ///   · 客人回主菜单 → 只有这个客人离开，其余照常；
    ///   · 房主回主菜单 → 房间结束，所有客人跟着回主界面。
    ///
    /// 第二条靠什么感知：房主退房 = 连接关闭，客人侧传输层会抛
    /// `LiteNetTransport.PeerDisconnectedEvent` 的 else 分支
    /// （`LiteNetTransport.cs:82` `Error?.Invoke("[Coop] 与主机断开：…")`），
    /// 经 `CoopSession.Error` → `CoopRuntime.OnError` 到这里。
    /// 没有轮询、没有超时窗口。
    /// </summary>
    internal static class RoomExit
    {
        private static bool _installed;
        private static bool _busy;          // 正在退房/切场景，防重入
        private static CoopRuntime _hooked;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                var post = new HarmonyMethod(typeof(RoomExit).GetMethod(nameof(AfterLoadMainMenu),
                    BindingFlags.Static | BindingFlags.NonPublic));
                var t = asm == null ? null : asm.GetType("UI.LevelLoader", false);
                var m = t == null ? null : t.GetMethod("LoadMainMenuScene",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null, Type.EmptyTypes, null);
                if (m == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 找不到 LoadMainMenuScene()，回主菜单不会退房");
                    return;
                }
                harmony.Patch(m, postfix: post);
                DiceCoopPlugin.Log?.LogInfo("[Coop][房间] ✔ 回主菜单=离开房间 已挂（LevelLoader.LoadMainMenuScene postfix）");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 装不上：" + e.GetType().Name + " " + e.Message);
            }
        }

        /// <summary>由 `CoopHooks.Bind(runtime)` 调用：订阅「主机没了」这条信号。</summary>
        internal static void Subscribe(CoopRuntime rt)
        {
            if (rt == null || ReferenceEquals(rt, _hooked)) return;
            _hooked = rt;
            try
            {
                rt.OnError += OnCoopError;
                // 0.4.6.34：统一终止事件（Steam 房主离场 / P2P 终局失败），不再只依赖错误字符串。
                rt.RoomTerminated += reason =>
                {
                    if (_busy) return;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][房间] RoomTerminated：" + reason);
                    GoMainMenu(string.IsNullOrEmpty(reason) ? "房主已结束房间" : reason);
                };
                // 0.4.6.34：LinkRestored 后让所有“签名没变就不发”的模块真正重推一次。
                rt.LinkRestored += peer =>
                {
                    try
                    {
                        StatePusher.ForceAll();
                        EnemySync.InvalidateLastSent();
                        DiceCoopPlugin.Log?.LogInfo("[Coop][链路] " + peer + " 恢复 → 强制重推全部状态");
                    }
                    catch (Exception e)
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][链路] LinkRestored 重推失败：" + e.Message);
                    }
                };
                // 0.4.6.34 最小可见状态：非阻塞提示条（不抢焦点、不吃点击）。
                // 交互式 [重新探测]/[离开房间] 按钮尚待接入（见 WORKORDER）。
                rt.PeerLinkStateChanged += (peer, state) =>
                {
                    try
                    {
                        if (state == LinkState.Recovering)
                            Banner.Show("与 " + peer + " 的连接波动，正在尝试重建…", 4f);
                        else if (state == LinkState.LinkDead)
                            Banner.Show("与 " + peer + " 的连接失败，请重试或离开房间", 6f);
                    }
                    catch { }
                };
                DiceCoopPlugin.Log?.LogInfo("[Coop][房间] ✔ 已订阅「与主机断开」/ RoomTerminated → 房主结束房间时客人跟回主界面");
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 订阅失败：" + e.GetType().Name + " " + e.Message);
            }
        }

        private static void OnCoopError(string msg)
        {
            if (_busy || msg == null) return;
            if (msg.IndexOf("与主机断开", StringComparison.Ordinal) < 0) return;
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 收到「" + msg + "」→ 房主已结束房间，客人跟回主界面");
            GoMainMenu("房主已结束房间");
        }

        private static void AfterLoadMainMenu()
        {
            if (_busy) return;
            if (DiceCoopPlugin.Runtime == null) return;   // 本来就不在房间里
            _busy = true;
            try
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 回到主菜单 → 自动离开房间（原来这里不退房，房间会一直挂着）");
                WipeMarkers();
                try { DiceCoopPlugin.Runtime?.UnlockRunSeats(); } catch { }
                LobbyFlow.LeaveRoom();
                ResetRngLayer();
            }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 退房失败：" + e.GetType().Name + " " + e.Message);
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>
        /// 0.4.6.34：给 UI 的 [离开房间] 按钮用的统一出口（含 Banner / 清标记 / 退房 / 回主界面）。
        /// </summary>
        internal static void LeaveToMainMenu(string reason)
        {
            if (_busy) return;
            GoMainMenu(string.IsNullOrEmpty(reason) ? "已离开房间" : reason);
        }

        /// <summary>房主结束房间：清掉地图上的远端点名录 → 退房 → 回主界面。</summary>
        private static void GoMainMenu(string reason)
        {
            _busy = true;
            try
            {
                try { Banner.Show(reason, 4f); } catch { }
                WipeMarkers();
                try { LobbyFlow.LeaveRoom(); } catch (Exception e)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 退房失败：" + e.GetType().Name + " " + e.Message);
                }
                ResetRngLayer();
                _hooked = null;
                try
                {
                    var asm = StaticReferences.GameAssembly();
                    var t = asm == null ? null : asm.GetType("UI.LevelLoader", false);
                    var inst = t == null ? null : t.GetField("Instance",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
                    var m = t == null ? null : t.GetMethod("LoadMainMenuScene",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        null, Type.EmptyTypes, null);
                    if (inst != null && m != null)
                    {
                        DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 回主界面（游戏自己的 LoadMainMenuScene）");
                        m.Invoke(inst, null);
                    }
                    else
                    {
                        DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 回主界面失败：拿不到 LevelLoader 或方法");
                    }
                }
                catch (Exception e)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 回主界面异常：" + e.GetType().Name + " " + e.Message);
                }
            }
            finally
            {
                _busy = false;
            }
        }

        /// <summary>
        /// 清掉"一个会话一个进程"式的随机定序残留：磁带 + 定序状态。
        /// 不清就会带进下一局（单人新局也一样），下一张图贴着上一局的带子长，
        /// 生成器拿到不属于这张图的数值 → 内部集空 → 游戏自己的 foreach 抛
        /// `Enumeration already finished`（0.4.6.2 日志 18:05:42 实证）。
        /// </summary>
        private static void ResetRngLayer()
        {
            // 存档目录也要还给游戏原来的路径（0.4.6.5）
            try { SaveIsolation.RevertToBase(); }
            catch (Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 还原存档路径失败：" + e.Message); }
            try { MapTapeFlow.Reset(); }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 复位磁带失败：" + e.GetType().Name + " " + e.Message);
            }
            try { RandPin.ResetAll(); }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 复位定序失败：" + e.GetType().Name + " " + e.Message);
            }
            DiceCoopPlugin.Log?.LogInfo("[Coop][房间] 已把随机定序/磁带状态清干净（不留到下一局）");
        }

        /// <summary>清掉地图上的远端小人（`MapMarkers.Destroy()` = ClearAll + RestoreNativeHero）。</summary>
        private static void WipeMarkers()
        {
            try { MapMarkers.Destroy(); }
            catch (Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][房间] 清远端小人失败：" + e.GetType().Name + " " + e.Message);
            }
        }
    }
}
