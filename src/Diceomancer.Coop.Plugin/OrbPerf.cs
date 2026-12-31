using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 职业选择界面里「能量球」的取球卡顿（用户 m04227 / m04301：`拿起来的时候大多是有明显卡顿`）。
    ///
    /// ── 反编译看到的事实（`SmallGames.WorldBetween.SubGame.ChooseColorEOrbForSubGame`） ──
    /// 拾取是 `OnMouseDown`（`OnMouse` 消息，靠 Collider2D 命中），它做四件事：
    ///   1. `_holder.RemoveOrb()`
    ///   2. `DOTween.ShortcutExtensions.DOShakePosition(...)` 抖一下
    ///   3. `AudioManager.PlaySFXOnce(chooseCampaignColorESubGame.pickUpOrb.eventReference)`
    ///   4. `targetVfx.SetFloat("SpawnRate", 2f)`  —— `targetVfx` 是 `UnityEngine.VFX.VisualEffect`
    /// 拖动 `OnMouseDrag` 每帧：`Transform.DOMove`（每帧新建一个 0.5 秒的 tween）、
    ///   `GetNearestOrbHolder()`（只循环几个 holder 算距离，便宜）、
    ///   `holder.SetIntensity(100)` → `spriteRenderer.material.SetFloat("_GlowIntensity", 100)`
    ///   `holder.SetGlowColor(colorE)` → `spriteRenderer.material.SetColor(...)`
    ///   `targetVfx.SetVector2("TarDir", ...)`
    ///
    /// 所以卡顿只可能落在三处：(a) VFX Graph 首次绑定/GPU 缓冲分配，(b) FMOD 事件首次加载，
    /// (c) 每帧对 Material 写入打断合批。**没有测量之前不猜**，所以这里做两件事：
    ///
    ///   1. 计时（默认开，成本是两个 stopwatch）：把 `OnMouseDown` / `OnMouseDrag` / `OnMouseUp`
    ///      各自花了多少毫秒量出来，超过 1.5 ms 才写一行日志。有这一行就能立刻分清
    ///      "是球自己的代码慢" 还是 "代码不慢、但帧还是掉了"（后者是渲染线程/GPU，改代码没用）。
    ///   2. 去重（默认开，零视觉变化）：拖动时每帧都把 `_GlowIntensity=100`、同一个发光颜色
    ///      再写一遍 Material。值没变就跳过一次原生调用 —— 少两次 `Renderer.material`
    ///      取值 + 两次 `Material.SetXxx`，也不再去打断 SRP 合批。
    ///   3. 预热（默认关，`DICE_COOP_ORB_WARM=1` 才开）：每颗球 `Start` 之后对它的
    ///      `targetVfx` 调一次 `Reinit()`，把 VFX Graph 的首次初始化提前到进面板那一刻。
    ///      这一条是**猜测**，所以要 A/B 对比，不默认开。
    ///
    /// 一切只读/只省，不改任何游戏逻辑分支。
    /// </summary>
    internal static class OrbPerf
    {
        private const BindingFlags F =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private static bool _warm =
            string.Equals(Environment.GetEnvironmentVariable("DICE_COOP_ORB_WARM"), "1", StringComparison.Ordinal);

        // ── 计时 ──────────────────────────────────────────────
        private static readonly Dictionary<string, double> Ms = new Dictionary<string, double>();
        private static string _cur;
        private static long _t0;
        private static double _nextReport;

        // ── 去重用的上一次值 ──────────────────────────────────
        private static readonly Dictionary<int, float> LastIntensity = new Dictionary<int, float>();
        private static readonly Dictionary<int, int> LastGlow = new Dictionary<int, int>();

        private static FieldInfo _fTargetVfx;
        private static int _warmLogged;

        internal static bool Install(HarmonyLib.Harmony harmony)
        {
            try
            {
                var asm = StaticReferences.GameAssembly();
                if (asm == null) return false;

                var orb = asm.GetType("SmallGames.WorldBetween.SubGame.ChooseColorEOrbForSubGame");
                var holder = asm.GetType("SmallGames.WorldBetween.SubGame.OrbHolderForSubGame");
                if (orb == null || holder == null)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][取球] 没找到职业选择球的类型，跳过（游戏改名了？）");
                    return false;
                }

                _fTargetVfx = orb.GetField("targetVfx", F);

                PatchTimed(harmony, orb, "OnMouseDown");
                PatchTimed(harmony, orb, "OnMouseDrag");
                PatchTimed(harmony, orb, "OnMouseUp");

                var setInt = holder.GetMethod("SetIntensity", F);
                if (setInt != null)
                    harmony.Patch(setInt, prefix: new HarmonyMethod(
                        typeof(OrbPerf).GetMethod(nameof(IntensityPrefix), BindingFlags.NonPublic | BindingFlags.Static)));

                var setGlow = holder.GetMethod("SetGlowColor", F);
                if (setGlow != null)
                    harmony.Patch(setGlow, prefix: new HarmonyMethod(
                        typeof(OrbPerf).GetMethod(nameof(GlowPrefix), BindingFlags.NonPublic | BindingFlags.Static)));

                var start = orb.GetMethod("Start", F);
                if (start != null)
                    harmony.Patch(start, postfix: new HarmonyMethod(
                        typeof(OrbPerf).GetMethod(nameof(StartPostfix), BindingFlags.NonPublic | BindingFlags.Static)));

                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][取球] ✔ 已挂职业选择球（计时 + 发光去重" + (_warm ? " + VFX 预热" : "") + "）");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][取球] 挂钩失败：" + ex.Message);
                return false;
            }
        }

        private static void PatchTimed(HarmonyLib.Harmony harmony, Type t, string name)
        {
            var m = t.GetMethod(name, F);
            if (m == null) return;
            harmony.Patch(m,
                prefix: new HarmonyMethod(typeof(OrbPerf).GetMethod(nameof(Begin),
                    BindingFlags.NonPublic | BindingFlags.Static)),
                postfix: new HarmonyMethod(typeof(OrbPerf).GetMethod(nameof(End),
                    BindingFlags.NonPublic | BindingFlags.Static)));
        }

        private static void Begin(MethodBase __originalMethod)
        {
            _cur = __originalMethod != null ? __originalMethod.Name : "?";
            _t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        private static void End()
        {
            if (_cur == null) return;
            long dt = System.Diagnostics.Stopwatch.GetTimestamp() - _t0;
            double ms = dt * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            double old;
            Ms.TryGetValue(_cur, out old);
            Ms[_cur] = old + ms;
            _cur = null;

            double now = CoopClock.Seconds;
            if (now < _nextReport) return;
            _nextReport = now + 1.0;

            double worst = 0d;
            string worstName = null;
            foreach (var kv in Ms)
            {
                if (kv.Value > worst) { worst = kv.Value; worstName = kv.Key; }
            }
            Ms.Clear();

            if (worst >= 1.5d)
            {
                DiceCoopPlugin.Log?.LogInfo(
                    "[Coop][取球] 上一秒球自己的代码花了 " + worst.ToString("0.0") + " ms（" + worstName + "）");
            }
        }

        /// <summary>发光强度：值没变就不写 Material（拖动时游戏每帧都写 100）。</summary>
        private static bool IntensityPrefix(object __instance, float __0)
        {
            try
            {
                var c = __instance as Component;
                if (c == null) return true;
                int id = c.GetInstanceID();
                float last;
                if (LastIntensity.TryGetValue(id, out last) && Mathf.Approximately(last, __0)) return false;
                LastIntensity[id] = __0;
            }
            catch { }
            return true;
        }

        /// <summary>发光颜色：同上，颜色没变就不写。</summary>
        private static bool GlowPrefix(object __instance, object __0)
        {
            try
            {
                var c = __instance as Component;
                if (c == null) return true;
                int id = c.GetInstanceID();
                int now = Convert.ToInt32(__0);
                int last;
                if (LastGlow.TryGetValue(id, out last) && last == now) return false;
                LastGlow[id] = now;
            }
            catch { }
            return true;
        }

        /// <summary>
        /// `DICE_COOP_ORB_WARM=1` 时：把 VFX Graph 的首次初始化提前。
        /// 用反射调 `Reinit()`，不依赖 UnityEngine.VFXModule 的编译期引用。
        /// </summary>
        private static void StartPostfix(object __instance)
        {
            if (!_warm || _fTargetVfx == null) return;
            try
            {
                object vfx = _fTargetVfx.GetValue(__instance);
                if (vfx == null)
                {
                    if (_warmLogged < 4)
                    {
                        _warmLogged++;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][取球] 这颗球没有 targetVfx（走的是纯 sprite 表现）");
                    }
                    return;
                }

                var mi = vfx.GetType().GetMethod("Reinit", Type.EmptyTypes);
                if (mi == null)
                {
                    if (_warmLogged < 4)
                    {
                        _warmLogged++;
                        DiceCoopPlugin.Log?.LogInfo("[Coop][取球] targetVfx 上没有 Reinit：" + vfx.GetType().Name);
                    }
                    return;
                }

                mi.Invoke(vfx, null);
                if (_warmLogged < 4)
                {
                    _warmLogged++;
                    DiceCoopPlugin.Log?.LogInfo("[Coop][取球] 已预热 VFX：" + ((Component)vfx).name);
                }
            }
            catch (Exception ex)
            {
                if (_warmLogged < 4)
                {
                    _warmLogged++;
                    var inner = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][取球] 预热失败：" + inner.GetType().Name + "：" + inner.Message);
                }
            }
        }
    }
}
