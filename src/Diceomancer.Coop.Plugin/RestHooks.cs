using System;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 篝火场景里只剩一件事：**倒下的人被送到篝火界面看戏**。
    ///
    /// 原来这里还克隆过一张「小游戏」卡片、自己画了一个扫雷面板 —— 用户 m08213 原话：
    /// 「篝火点的小游戏是可以用，但是质量很差，我说要达到原生游戏的水准」。
    /// 结论：不要自己画。游戏本身就带一整套小游戏（`CommandSmallGame` /
    /// `SetCurrentSmallGameAndStartGame` / `GetSmallGamePrefabByName` / `EnterSubSmallGame`），
    /// 篝火上的「小游戏」卡是原生入口，点下去走的是原生流程，卡面/动画/音效天然一致。
    /// 所以这里把自绘面板和克隆卡**全部删掉**，篝火完全交给游戏自己。
    ///
    /// IL 依据：
    ///   · `Rest.RestSceneManager::OpenRestScene()` / `Close()`
    ///   · `Rest.RestSceneManager.restOptions`（`RestOptionBase[]`）
    ///   · `Rest.RestOptionBase`：`enabled` 关掉后卡片仍可见但点不动
    /// </summary>
    internal static class RestHooks
    {
        private static bool _resolved, _failed;
        private static Type _sceneType, _optionType;
        private static MethodInfo _open, _close;
        private static FieldInfo _optionsField;
        private static MethodInfo _wmInstance;      // `World.WorldManager::get_Instance`
        private static FieldInfo _wmRestField;      // `World.WorldManager::restSceneManager`

        private static GameObject _note;
        private static bool _downedView;
        private static bool _openedView;             // 现在这块篝火界面是**我为了看戏打开的**
        private static MethodInfo _wmLeave;          // `WorldManager::LeaveRestScene()`（原生离场路径）
        private static object _scene;

        internal static void Install(Harmony harmony)
        {
            Resolve();
            if (_failed) return;

            try
            {
                var target = _open ?? _sceneType?.GetMethod("OpenRestScene", Type.EmptyTypes);
                if (target != null)
                {
                    harmony.Patch(target, postfix: new HarmonyMethod(
                        typeof(RestHooks).GetMethod(nameof(OpenPostfix), BindingFlags.NonPublic | BindingFlags.Static)));
                }
                // 倒地时任何休息/充能选项都不可生效：原生 OnPointerClick 之外再兜一层前缀，
                // 防止其它入口（键盘/脚本/延迟点击）绕过 enabled=false 与灰显。
                var asm = StaticReferences.GameAssembly();
                var prefix = typeof(RestHooks).GetMethod(nameof(OnOptionClickPrefix),
                    BindingFlags.NonPublic | BindingFlags.Static);
                foreach (var name in new[] { "Rest.RestOptionHeal", "Rest.RestOptionChargeDice" })
                {
                    var t = asm.GetType(name);
                    var click = t?.GetMethod("OnPointerClick",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                        null, new[] { typeof(UnityEngine.EventSystems.PointerEventData) }, null);
                    if (click != null) harmony.Patch(click, prefix: new HarmonyMethod(prefix));
                }
                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 篝火：已接（小游戏用游戏原生的；倒下时把人送到篝火界面）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop] 篝火接线失败：" + ex.Message);
            }
        }

        /// <summary>倒地时拒绝篝火选项的点击（灰显 + enabled=false + 这里三重保险）。</summary>
        private static bool OnOptionClickPrefix()
        {
            return !(DeathSync.SelfDown || _downedView);
        }

        private static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                _sceneType = asm.GetType("Rest.RestSceneManager");
                _optionType = asm.GetType("Rest.RestOptionBase");

                if (_sceneType == null || _optionType == null) { _failed = true; return; }

                _open = _sceneType.GetMethod("OpenRestScene", Type.EmptyTypes);
                _close = _sceneType.GetMethod("Close", Type.EmptyTypes);
                _optionsField = _sceneType.GetField("restOptions",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                // 篝火管理器平时是关着的，`FindObjectOfType` 找不到它 —— 从世界管理器里拿。
                var wmType = asm.GetType("World.WorldManager");
                if (wmType != null)
                {
                    _wmInstance = wmType.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.Static)?.GetGetMethod();
                    _wmRestField = wmType.GetField("restSceneManager",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _wmLeave = wmType.GetMethod("LeaveRestScene", Type.EmptyTypes);
                }
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 篝火解析异常：" + ex.Message);
            }
        }

        // ── 打开篝火界面时：只处理"我倒下了"这一种状态 ─────────
        private static void OpenPostfix(object __instance)
        {
            _scene = __instance;
            try { ApplyDownedState(__instance); } catch { }
            try { DumpOptions(__instance); } catch { }
            // 复活卡：进篝火这一刻克隆一张原生卡（事件驱动，不再每 0.5 秒扫）
            try { ReviveSync.OnRestOpened(__instance); } catch { }
        }

        /// <summary>
        /// 篝火界面上的第一张原生选项卡（`restOptions` 里第一个非空项的 GameObject）。
        /// 给 <see cref="ReviveSync"/> 克隆用 —— 要的是**原生卡面**，不是自绘色块。
        /// </summary>
        internal static GameObject FirstCardObject(object scene)
        {
            try
            {
                var options = _optionsField?.GetValue(scene) as Array;
                if (options == null) return null;
                for (int i = 0; i < options.Length; i++)
                {
                    var comp = options.GetValue(i) as Component;
                    if (comp != null && comp.gameObject != null) return comp.gameObject;
                }
            }
            catch { }
            return null;
        }

        /// <summary>篝火里的全部原生选项卡（`restOptions` 里非空项的 GameObject）。给复活卡对齐位置用。</summary>
        internal static System.Collections.Generic.List<GameObject> CardObjects(object scene)
        {
            var list = new System.Collections.Generic.List<GameObject>();
            try
            {
                var options = _optionsField?.GetValue(scene) as Array;
                if (options == null) return list;
                for (int i = 0; i < options.Length; i++)
                {
                    var comp = options.GetValue(i) as Component;
                    if (comp != null && comp.gameObject != null) list.Add(comp.gameObject);
                }
            }
            catch { }
            return list;
        }

        /// <summary>
        /// 把篝火界面上的卡片逐张列出来（类型名 + 卡面文字）。
        /// 自查用：如果这里出现「小游戏」字样，说明还有克隆卡没清干净；
        /// 全是「休息 / 升级 / 骰子充能」这种，就说明篝火是纯原生的。
        /// </summary>
        private static void DumpOptions(object scene)
        {
            var options = _optionsField?.GetValue(scene) as Array;
            if (options == null)
            {
                DiceCoopPlugin.Log?.LogInfo("[Coop][篝火] 选项清单：读不到 restOptions");
                return;
            }

            var sb = new System.Text.StringBuilder();
            sb.Append("[Coop][篝火] 选项清单 ").Append(options.Length).Append(" 张：");
            for (int i = 0; i < options.Length; i++)
            {
                var o = options.GetValue(i);
                if (o == null) { sb.Append(" [").Append(i).Append("]=空"); continue; }

                sb.Append(" [").Append(i).Append("]=").Append(o.GetType().Name);

                string text = null;
                try
                {
                    var comp = o as Component;
                    if (comp != null)
                    {
                        var tmps = comp.GetComponentsInChildren<TMP_Text>(true);
                        var parts = new System.Collections.Generic.List<string>();
                        foreach (var t in tmps)
                        {
                            if (t == null || string.IsNullOrEmpty(t.text)) continue;
                            string v = t.text.Replace("\n", "/").Trim();
                            if (v.Length > 20) v = v.Substring(0, 20);
                            if (!parts.Contains(v)) parts.Add(v);
                            if (parts.Count >= 3) break;
                        }
                        if (parts.Count > 0) text = string.Join("·", parts);
                    }
                }
                catch { }

                if (!string.IsNullOrEmpty(text)) sb.Append("（").Append(text).Append("）");
            }

            DiceCoopPlugin.Log?.LogInfo(sb.ToString());
        }

        internal static void Tick()
        {
            bool down = DeathSync.SelfDown;
            // 每一帧都把“倒地 = 全部选项灰显不可点”的视觉与交互锁重新落实一次：
            // 原生 OpenRestScene/Initialize/动画可能把颜色或交互状态改回来。
            if (down)
            {
                try
                {
                    var sc = _scene ?? FindScene();
                    if (sc != null && StillOpen(sc)) ApplyDownedState(sc);
                }
                catch { }
            }
            if (down != _downedView)
            {
                _downedView = down;
                _openedView = false;

                // 站起来：把提示条收掉、篝火界面关掉（不管是被队友扶起来的还是自动复活的）
                if (!down) DownedLeave(_scene ?? FindScene());
                return;
            }

            if (!down || _openedView) return;

            // ★ 用户 m04534：「队友打赢，本身就会扶队友起来，不可能就因为 1.5 秒的等待时间，
            //   如果还倒着就送篝火去。反倒是没扶起来这个事件本身，是个 bug」。
            //
            // 所以这里**没有任何等待窗口**：只有这一场已经被按失败收掉
            // （`BattleAbort` 真跑过 = 我独自倒下、场上没人能扶我）才切篝火；
            // 队友在场打赢的情况归 `DeathSync` 的自动复活管，它没扶起来就是它的 bug。
            if (!BattleAbort.Aborted) return;
            if (EnemySync.AnyEnemy) return;

            // ★ 用户 m03025：战斗世界还没退干净时开篝火，篝火是"盖在战斗画面上"的一层，
            //   复活后关掉它又露出战斗画面，回不到地图、小地图也点不动。
            //   所以这里只做一件事：把离场再推一次，等下一帧真正离开战斗再开篝火。
            if (BattleScope.LocalInBattle)
            {
                BattleAbort.EnsureLeftBattle();
                return;
            }

            DiceCoopPlugin.Log?.LogInfo("[Coop][篝火] 这一场已经按失败收掉、也没人把我救起来 → 现在才切到篝火界面");
            DownedEnter(_scene ?? FindScene());
        }


        private static object FindScene()
        {
            try
            {
                if (_sceneType == null) return null;

                // ① 世界管理器里的那个篝火管理器：它**一直都在**，只是 GameObject 平时关着
                //    （`RestSceneManager::OpenRestScene` 第一件事就是 `gameObject.SetActive(true)`）。
                if (_wmInstance != null && _wmRestField != null)
                {
                    var wm = _wmInstance.Invoke(null, null);
                    if (wm != null)
                    {
                        var m = _wmRestField.GetValue(wm);
                        if (m != null) return m;
                    }
                }

                // ② 兜底：`FindObjectOfType` 只看**已激活**的对象，所以人在路上倒下时它永远返回 null
                //    （用户 m03709：「即便是一个人战斗，没有队友在身边，也无法将视角转到篝火页」）。
                //    这里改用 `FindObjectsOfTypeAll`（含未激活）。
                var all = UnityEngine.Resources.FindObjectsOfTypeAll(_sceneType);
                for (int i = 0; i < all.Length; i++)
                {
                    var o = all[i];
                    if (o == null) continue;
                    if (_optionsField != null && _optionsField.GetValue(o) is Array arr && arr.Length > 0) return o;
                }
                return all.Length > 0 ? all[0] : null;
            }
            catch { return null; }
        }

        private static void DownedEnter(object scene)
        {
            try
            {
                if (scene == null) scene = FindScene();
                if (scene == null)
                {
                    DiceCoopPlugin.Log?.LogInfo("[Coop][篝火] 场上没有篝火界面，倒下后只能待在原地看着");
                    return;
                }

                _scene = scene;
                _open?.Invoke(scene, null);          // 打开（等于游戏自己进篝火）
                _openedView = true;
                ApplyDownedState(scene);
                ShowNote(true);

                DiceCoopPlugin.Log?.LogInfo("[Coop][篝火] 我倒了 —— 视角切到篝火界面（选项都锁着，可以看小地图找队友）");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][篝火] 切到篝火失败：" + ex.Message);
            }
        }

        private static void DownedLeave(object scene)
        {
            try
            {
                ShowNote(false);
                if (scene == null) scene = _scene ?? FindScene();
                if (scene == null) return;

                _openedView = false;
                ApplyDownedState(scene);             // 先把选项的 enabled 恢复，免得关了以后点不动
                _close?.Invoke(scene, null);

                // ★ 用户 m04218 的第二条：「队友打过了，倒下的玩家原地复活，结果呢？这个篝火的界面还在，
                //   无法取消，因为死亡进入篝火是无法交互这些卡片的，导致就一直被遮挡了」。
                //   关一次不够就再走一遍原生离场路径（`WorldManager::LeaveRestScene` =
                //   `RestSceneManager.Close()` + `WorldManager.MapDisengage()`），最后再看一眼到底关没关。
                if (StillOpen(scene))
                {
                    MaybeLeaveRestScene();
                }

                // 站起来之后如果人还在战斗世界里，再兜一次原生离场，保证落到地图上。
                if (BattleScope.LocalInBattle)
                {
                    BattleAbort.EnsureLeftBattle();
                }

                DiceCoopPlugin.Log?.LogInfo(StillOpen(scene)
                    ? "[Coop][篝火] 被救起来了 —— 但篝火界面还开着（关不掉），已记日志"
                    : "[Coop][篝火] 被救起来了 —— 关掉篝火界面回到地图");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][篝火] 关篝火失败：" + ex.Message);
            }
        }

        private static bool StillOpen(object scene)
        {
            try
            {
                var comp = scene as Component;
                return comp != null && comp.gameObject != null && comp.gameObject.activeInHierarchy;
            }
            catch { return false; }
        }

        private static void MaybeLeaveRestScene()
        {
            try
            {
                if (_wmInstance == null || _wmLeave == null) return;
                var wm = _wmInstance.Invoke(null, null);
                if (wm == null) return;
                _wmLeave.Invoke(wm, null);
                DiceCoopPlugin.Log?.LogInfo("[Coop][篝火] 关一次没关掉，走原生离场（LeaveRestScene）再试一次");
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][篝火] 原生离场也失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 倒下时把篝火的选项全锁上 —— 用户要的是"只是无法交互"，
        /// 所以不是藏起来，而是把 `RestOptionBase` 组件的 `enabled` 关掉：卡还看得见，但点不动。
        /// </summary>
        private static void ApplyDownedState(object scene)
        {
            var options = _optionsField?.GetValue(scene) as Array;
            if (options == null) return;
            bool down = _downedView || DeathSync.SelfDown;

            for (int i = 0; i < options.Length; i++)
            {
                var b = options.GetValue(i) as Behaviour;
                if (b == null) continue;
                b.enabled = !down;
                // enabled=false 只阻止点击，不会让牌变灰；用 CanvasGroup 把整张牌压暗并挡住交互。
                var comp = b as Component;
                if (comp == null) continue;
                var group = comp.GetComponent<CanvasGroup>();
                if (group == null) group = comp.gameObject.AddComponent<CanvasGroup>();
                group.alpha = down ? 0.35f : 1f;
                group.interactable = !down;
                group.blocksRaycasts = true;
            }
        }

        private static void ShowNote(bool on)
        {
            try
            {
                if (on)
                {
                    if (_note != null) { _note.SetActive(true); return; }
                    var canvas = CoopStyle.NewCanvas("CoopDownedNote");
                    var panel = CoopStyle.NewImage(canvas.transform, "Panel",
                        new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -150f),
                        new Vector2(620f, 64f), CoopStyle.Parchment, CoopStyle.RoundSprite());
                    CoopStyle.NewText(panel.transform, "Text",
                        "你已经倒下 —— 等队友在篝火救你（右上角小地图可以看队友在哪）", 20f, CoopStyle.Ink,
                        TextAlignmentOptions.Center, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
                    _note = canvas;
                }
                else if (_note != null)
                {
                    UnityEngine.Object.Destroy(_note);
                    _note = null;
                }
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][篝火] 提示条失败：" + ex.Message);
            }
        }

        internal static void Destroy()
        {
            if (_note != null) UnityEngine.Object.Destroy(_note);
            _note = null;
        }
    }
}
