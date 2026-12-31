using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 用代码走完「选职业 + 开局」，不碰鼠标。
    ///
    /// 从 IL 读出来的真实链路（不是猜的）：
    ///
    /// <code>
    /// MainMenu.Play()            → LevelLoader.LoadMainScene(章节1) → 准备房间
    /// SmallGameMainMenu.EnterSubGame(Powers)   → EnterSubSmallGame(_subSmallGameChooseColor, true)   ← 打开职业选择
    /// 把 3 颗能量球放进 chooseColorESlots      → IsAllSlotHasOrb() == true
    /// SubSmallGameChooseColor.LeaveSubSmallGame() → 这就是「确认」按钮（_submitted / SetMainMenuSmallGameColorEs /
    ///                                              SetStartDeckAndRelics / EndSubSmallGame）
    /// SmallGameMainMenu.EnterSubGame(Play)     → LeaveHomeAndNewRoundGameInitialize()  ← 真正开一局
    /// </code>
    ///
    /// 几个必须照做的细节：
    ///
    /// 1. `EnterSubGame` 的参数是枚举 `MainMenuSubGame`，取值 **UpgradeAndQuests=0 / Ascension=1 /
    ///    Play=2 / Powers=3 / Journal=4**。「准备」那颗按钮对应的是 **Powers**（打开职业选择），
    ///    **Play** 才是开一局 —— 名字和按钮上的字没关系，别按字面猜。
    /// 2. 填槽必须走 `orb.SetHolder(slot)` + `slot.PutOrb(orb)` 两个调用，缺一个槽里就是空的。
    ///    这两个都是 `async void`，所以填完要等一帧再确认，不能同一帧调完。
    /// 3. 确认前后要写 `_hasChanged = true`，否则 `SetStartDeckAndRelics(false)` 不会重建起始牌组。
    /// 4. **选法必须两端完全一致**：能量球按 `ColorE` 数值排序后取前几个，
    ///    绝不依赖"场景里 FindObjectsOfType 出来的顺序"（那个顺序不保证跨进程稳定）。
    /// </summary>
    internal static class CareerPicker
    {
        private const int StateFree = 2; // Career.ColorEState { Locked=0, MustUse=1, Free=2 }

        private static bool _resolved;
        private static bool _failed;

        private static Type _mainT;
        private static Type _chooseT;
        private static Type _slotT;
        private static Type _orbT;

        private static MethodInfo _enterSubGame;
        private static MethodInfo _leaveSub;
        private static MethodInfo _isAllSlotHasOrb;
        private static MethodInfo _putOrb;
        private static MethodInfo _getOrb;
        private static MethodInfo _setHolder;
        private static MethodInfo _getColorE;

        private static void Resolve()
        {
            if (_resolved || _failed) return;
            var asm = StaticReferences.GameAssembly();
            if (asm == null) return;

            const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            _mainT = asm.GetType("SmallGames.WorldBetween.SmallGameMainMenu");
            _chooseT = asm.GetType("SmallGames.WorldBetween.SubSmallGameChooseColor");
            _slotT = asm.GetType("SmallGames.WorldBetween.SubGame.ChooseColorESlotForSubGame");
            _orbT = asm.GetType("SmallGames.WorldBetween.SubGame.ChooseColorEOrbForSubGame");

            if (_mainT == null || _chooseT == null || _slotT == null || _orbT == null)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][职业] 游戏类型改名了，自动选职业不可用：" +
                    $"main={_mainT != null} choose={_chooseT != null} slot={_slotT != null} orb={_orbT != null}");
                return;
            }

            _enterSubGame = _mainT.GetMethod("EnterSubGame", F);
            _leaveSub = _chooseT.GetMethod("LeaveSubSmallGame", F);
            _isAllSlotHasOrb = _chooseT.GetMethod("IsAllSlotHasOrb", F);
            _putOrb = _slotT.GetMethod("PutOrb", F);
            _getOrb = _slotT.GetMethod("GetOrb", F);
            _setHolder = _orbT.GetMethod("SetHolder", F);
            _getColorE = _orbT.GetMethod("GetColorE", F);

            _resolved = _enterSubGame != null && _leaveSub != null && _isAllSlotHasOrb != null
                        && _putOrb != null && _getOrb != null && _setHolder != null && _getColorE != null;

            if (_resolved)
                DiceCoopPlugin.Log?.LogInfo("[Coop][职业] 反射就绪：可以代码选职业");
            else
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop][职业] 方法签名对不上，自动选职业不可用");
            }
        }

        internal static bool Ready { get { Resolve(); return _resolved; } }

        /// <summary>
        /// 准备房间（`SmallGameMainMenu`）在不在。
        /// 记住第一次找到的引用：子面板打开期间房间可能被临时 SetActive(false)，
        /// 那样 FindObjectOfType 会找不到，但引用还在，能继续用。
        /// </summary>
        internal static object HomeRoom()
        {
            Resolve();
            if (!_resolved) return null;

            if (_roomCache != null && (_roomCache as Object) != null) return _roomCache;
            if (MissFresh(_roomMiss)) return null;

            var found = Object.FindObjectOfType(_mainT);
            if (found != null) { _roomCache = found; return found; }

            // **`FindObjectOfType` 会跳过未激活的物体**，而准备房间在打开子面板（职业选择 /
            // 升级 / 图鉴）时会把自己 SetActive(false) —— 那一刻就找不到房间了，于是
            // "房主收到队友的开局请求却什么都没做"（用户 m07770 预判的正是这个坑）。
            // `Resources.FindObjectsOfTypeAll` 连未激活的一起返回，再按"属于已加载场景"
            // 过滤掉预制体资源。
            var all = Resources.FindObjectsOfTypeAll(_mainT);
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i] as Component;
                if (c == null) continue;
                var go = c.gameObject;
                if (go == null || !go.scene.IsValid()) continue;
                _roomCache = c;
                _roomMiss = -1;
                return c;
            }
            _roomMiss = Time.frameCount;
            return null;
        }

        private static object _roomCache;

        // 「找不到」的负缓存：`Resources.FindObjectsOfTypeAll` 是全资源扫描（Unity 里最贵的查找），
        // 原来在"确实没有"的情况下每次调用都重扫一遍 —— HomeGate 每 0.4 秒一次、客人的等待
        // 日志每 3 秒一次，稳态下持续分配大数组。这里只缓存"没有"这个结论，寿命按帧数算
        // （不是按时间轮询，也不是任何状态判定），留 20 帧余量：场景后来才把房间造出来的那种
        // 时序最多晚 1/3 秒被发现。
        private const int MissFrames = 20;
        private static int _roomMiss = -1;
        private static int _panelMiss = -1;

        private static bool MissFresh(int miss)
        {
            if (miss < 0) return false;
            int d = Time.frameCount - miss;
            return d >= 0 && d < MissFrames;
        }

        internal static void ForgetRoom() { _roomCache = null; _roomMiss = -1; _panelMiss = -1; }

        /// <summary>
        /// 触发一次 `EnterSubGame(tag)`。
        /// tag: "Play" 开一局 / "Powers" 打开职业选择 / "UpgradeAndQuests" / "Ascension" / "Journal"。
        /// </summary>
        internal static bool EnterSubGame(object room, string tag)
        {
            Resolve();
            if (!_resolved || room == null || _enterSubGame == null) return false;

            var ps = _enterSubGame.GetParameters();
            if (ps.Length != 1) return false;

            object value;
            try { value = Enum.Parse(ps[0].ParameterType, tag); }
            catch
            {
                DiceCoopPlugin.Log?.LogWarning($"[Coop][职业] 枚举里没有 {tag}");
                return false;
            }

            try
            {
                _enterSubGame.Invoke(room, new[] { value });
                DiceCoopPlugin.Log?.LogInfo($"[Coop][职业] EnterSubGame({tag})");
                return true;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][职业] EnterSubGame 出错：" + ex.Message);
                return false;
            }
        }

        /// <summary>职业选择面板在不在（先在准备房间里找字段，找不到就全局找）。</summary>
        internal static object Panel(object room)
        {
            Resolve();
            if (!_resolved) return null;

            if (room != null)
            {
                var f = _mainT.GetField("_subSmallGameChooseColor",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var v = f?.GetValue(room);
                if (v != null && (v as Object) != null) return v;
            }
            if (MissFresh(_panelMiss)) return null;

            var direct = Object.FindObjectOfType(_chooseT);
            if (direct != null) { _panelMiss = -1; return direct; }

            // 同上：面板收起（未激活）时 `FindObjectOfType` 看不见它，但"已经确认过没有"
            // 这个判断要成立，所以未激活的也要找得到。
            var all = Resources.FindObjectsOfTypeAll(_chooseT);
            for (int i = 0; i < all.Length; i++)
            {
                var c = all[i] as Component;
                if (c == null) continue;
                var go = c.gameObject;
                if (go == null || !go.scene.IsValid()) continue;
                _panelMiss = -1;
                return c;
            }
            _panelMiss = Time.frameCount;
            return null;
        }

        /// <summary>
        /// 把能量球填进空槽。返回 true 表示这一轮至少填了一个。
        /// **两端选法一致**：按 ColorE 数值排序，颜色不重复。
        /// </summary>
        internal static bool Fill(object panel, out string note)
        {
            note = "";
            Resolve();
            if (!_resolved || panel == null) { note = "还没打开职业选择"; return false; }

            IList slots;
            try { slots = Field(panel, "chooseColorESlots") as IList; }
            catch (Exception ex) { note = "取槽位出错：" + ex.Message; return false; }

            if (slots == null || slots.Count == 0) { note = "槽位列表是空的"; return false; }

            var orbs = Object.FindObjectsOfType(_orbT);
            var free = new List<object>();
            foreach (var o in orbs)
            {
                if (o == null) continue;
                if (ColorState(o) != StateFree) continue;

                var holder = Field(o, "_holder");
                if (holder != null && _slotT.IsInstanceOfType(holder)) continue; // 已经在槽里了
                free.Add(o);
            }

            // 固定顺序：ColorE 数值升序。绝不依赖场景里的枚举顺序。
            // 自动化双开测试时让两端尽量取不同的组合（主取前3、客取后3），避免同职业同种子同路线。
            free.Sort((a, b) =>
            {
                int ca = SafeColor(a), cb = SafeColor(b);
                if (ca != cb) return ca.CompareTo(cb);
                return string.CompareOrdinal(Name(a), Name(b));
            });
            bool diversify = Environment.GetEnvironmentVariable("DICE_COOP_AUTO") == "force";
            if (diversify && free.Count > 3)
            {
                bool second = DiceCoopPlugin.LocalPeerIndex != 0;
                var rotated = new List<object>(free.Count);
                int offset = second ? (free.Count - 3) : 0;
                for (int k = 0; k < free.Count; k++) rotated.Add(free[(offset + k) % free.Count]);
                free = rotated;
            }

            var used = new HashSet<int>();
            int next = 0, filled = 0, already = 0;

            foreach (var slot in slots)
            {
                var existing = _getOrb.Invoke(slot, null);
                if (existing != null && !(existing as Object == null))
                {
                    used.Add(SafeColor(existing));
                    already++;
                    continue;
                }

                while (next < free.Count)
                {
                    var orb = free[next++];
                    int c = SafeColor(orb);
                    if (!used.Add(c)) continue;

                    try
                    {
                        _setHolder.Invoke(orb, new[] { slot });
                        _putOrb.Invoke(slot, new[] { orb });
                        filled++;
                    }
                    catch (Exception ex)
                    {
                        note = "放球出错：" + ex.Message;
                        DiceCoopPlugin.Log?.LogWarning("[Coop][职业] " + note);
                    }
                    break;
                }
            }

            note = $"已占位 {already} 个，本轮填入 {filled} 个，可用能量球 {free.Count} 个";
            LastFilled = PickedColors(panel);
            return filled > 0;
        }

        /// <summary>点「确认」。槽没填满会拒绝执行（游戏自己也这么判）。</summary>
        internal static bool Confirm(object panel, out string note)
        {
            note = "";
            Resolve();
            if (!_resolved || panel == null) { note = "没有职业选择面板"; return false; }

            bool all;
            try { all = (bool)_isAllSlotHasOrb.Invoke(panel, null); }
            catch (Exception ex) { note = "查槽位状态出错：" + ex.Message; return false; }

            if (!all) { note = "槽还没填满，先不确认"; return false; }

            try
            {
                SetField(panel, "_hasChanged", true); // 不置这个，起始牌组不会重建
                _leaveSub.Invoke(panel, null);
                note = "已确认职业";
                DiceCoopPlugin.Log?.LogInfo("[Coop][职业] " + note);
                return true;
            }
            catch (Exception ex)
            {
                note = "确认出错：" + ex.Message;
                DiceCoopPlugin.Log?.LogWarning("[Coop][职业] " + note);
                return false;
            }
        }

        // ── 小工具 ───────────────────────────────────────────────

        private static object Field(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(o);
                t = t.BaseType;
            }
            return null;
        }

        private static void SetField(object o, string name, object value)
        {
            if (o == null) return;
            var t = o.GetType();
            while (t != null)
            {
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) { f.SetValue(o, value); return; }
                t = t.BaseType;
            }
        }

        private static int ColorState(object orb) { return ToInt(Field(orb, "colorEState")); }

        /// <summary>
        /// 玩家已经点过「确认」了吗？
        ///
        /// 判据是面板自己的 `_submitted` —— `LeaveSubSmallGame()` 一进来就把它置 true
        /// （之后 SetMainMenuSmallGameColorEs / SetStartDeckAndRelics / Initialize 才开始干活）。
        /// 所以这个字段为真 = 确认真的发生了，不是"三个槽填满了"这种近似判断。
        /// </summary>
        internal static bool IsSubmitted(object panel)
        {
            Resolve();
            if (!_resolved || panel == null) return false;
            try
            {
                object v = Field(panel, "_submitted");
                return v is bool b && b;
            }
            catch { return false; }
        }

        /// <summary>读当前三个槽里已经放好的颜色（按槽位顺序）。空槽记 -1。</summary>
        internal static int[] PickedColors(object panel)
        {
            Resolve();
            if (!_resolved || panel == null) return null;
            try
            {
                var slots = Field(panel, "chooseColorESlots") as IList;
                if (slots == null) return null;
                var res = new int[slots.Count];
                for (int i = 0; i < slots.Count; i++)
                {
                    var orb = _getOrb.Invoke(slots[i], null);
                    if (orb == null || orb as Object == null) { res[i] = -1; continue; }
                    res[i] = SafeColor(orb);
                }
                return res;
            }
            catch { return null; }
        }

        /// <summary>
        /// 按**指定的三色**填槽（主机说了算）。
        /// 找不到对应颜色的球时退回自动填法，并如实记一句。
        /// </summary>
        internal static bool FillWith(object panel, int[] want, out string note)
        {
            note = "";
            Resolve();
            if (!_resolved || panel == null) { note = "还没打开职业选择"; return false; }
            if (want == null || want.Length == 0) return Fill(panel, out note);

            IList slots;
            try { slots = Field(panel, "chooseColorESlots") as IList; }
            catch (Exception ex) { note = "取槽位出错：" + ex.Message; return false; }
            if (slots == null || slots.Count == 0) { note = "槽位列表是空的"; return false; }

            var orbs = Object.FindObjectsOfType(_orbT);
            var pool = new List<object>();
            foreach (var o in orbs)
            {
                if (o == null) continue;
                if (ColorState(o) != StateFree) continue;
                var holder = Field(o, "_holder");
                if (holder != null && _slotT.IsInstanceOfType(holder)) continue;
                pool.Add(o);
            }

            int filled = 0, already = 0;
            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                var existing = _getOrb.Invoke(slot, null);
                if (existing != null && !(existing as Object == null)) { already++; continue; }

                int color = i < want.Length ? want[i] : -1;
                object pick = null;
                for (int k = 0; k < pool.Count; k++)
                {
                    if (pool[k] == null) continue;
                    if (color < 0 || SafeColor(pool[k]) == color) { pick = pool[k]; break; }
                }
                if (pick == null) { note = $"第 {i + 1} 个槽要颜色 {color}，场上没有这颗球"; continue; }

                pool.Remove(pick);
                try
                {
                    _setHolder.Invoke(pick, new[] { slot });
                    _putOrb.Invoke(slot, new[] { pick });
                    filled++;
                }
                catch (Exception ex)
                {
                    note = "放球出错：" + ex.Message;
                    DiceCoopPlugin.Log?.LogWarning("[Coop][职业] " + note);
                }
            }

            LastFilled = PickedColors(panel);
            note = $"按主机的颜色填：已占位 {already} 个，本轮填入 {filled} 个";
            return filled > 0;
        }

        /// <summary>上一次填进去的三色（主机广播用）。</summary>
        internal static int[] LastFilled;

        private static int SafeColor(object orb)
        {
            try { return ToInt(_getColorE.Invoke(orb, null)); }
            catch { return int.MaxValue; }
        }

        private static int ToInt(object v)
        {
            if (v == null) return -1;
            try { return Convert.ToInt32(v); } catch { return -1; }
        }

        private static string Name(object o)
        {
            var u = o as Object;
            return u != null ? u.name : "";
        }
    }
}
