// 每帧驱动：不再完全依赖插件自己的 Update()。
//
// 背景（2026-10-25，朋友那台）：他的日志里，插件初始化成功、所有 Harmony 挂点都在，
// 但启动后 0.3~2 秒就出现
//     [Coop] 游戏适配层已卸载
//     [Coop] 已断开
// 这两行只有 DiceCoopPlugin.OnDestroy() → Disconnect() 会打 ⇒ **插件对象被销毁了**。
// 之后他的日志彻底没有 [Coop][菜单] 之类的行：每帧循环死了，主菜单项自然插不上、
// F12 也没人响应。而 Harmony 补丁是独立的，所以快速SL 的暂停菜单钩子照样在跑。
//
// 所以这里自建一个 DontDestroyOnLoad 的小对象来跑"必须每帧跑的那点事"：
//   · 主菜单项监视（插「联机游戏」）
//   · F12 后路（主菜单里打开联机界面）
// 这两件事全部只依赖静态状态，即使插件对象没了也还能用。
// 插件对象还活着时，正文（RunFrame）仍由它跑，两者用同一帧号去重，不会重复执行。

namespace Diceomancer.Coop.Plugin
{
    internal sealed class Ticker : UnityEngine.MonoBehaviour
    {
        private static Ticker _inst;
        private static int _frame = -1;

        /// <summary>同一帧只让一个驱动干活（插件自己的 Update 与这个 Ticker 共用）。</summary>
        internal static bool Claim()
        {
            int f = UnityEngine.Time.frameCount;
            if (f == _frame) return false;
            _frame = f;
            return true;
        }

        internal static void Ensure()
        {
            if (_inst != null) return;
            try
            {
                var go = new UnityEngine.GameObject("DiceomancerCoop.Ticker");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _inst = go.AddComponent<Ticker>();
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 自建每帧驱动已挂（DontDestroyOnLoad：插件对象若被销毁，主菜单项与 F12 仍能工作）");
            }
            catch (System.Exception e)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] ✘ 自建每帧驱动失败：" + e.Message);
            }
        }

        private void Update()
        {
            if (!Claim()) return;

            // ① 插件对象还活着：照常跑全部每帧逻辑
            var inst = DiceCoopPlugin.Instance;
            if (inst != null)
            {
                try { inst.RunFrame(); }
                catch (System.Exception e) { DiceCoopPlugin.Log?.LogWarning("[Coop] 每帧逻辑异常：" + e.Message); }
                return;
            }

            // ② 插件对象已经没了：至少保住"进得去联机界面"这一条命
            try { MainMenuCoopEntry.Tick(); } catch { }
            try { MainMenuCoopEntry.HotkeyTick(); } catch { }
        }
    }
}
