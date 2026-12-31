using System;
using System.Reflection;
using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 进阶等级（Ascension）的读写。
    ///
    /// 来自用户 m05634：「联机准备界面，没有进阶的选择啊」。
    ///
    /// IL 实录 `SmallGames.AscensionBox`：
    ///   · `GetAscensionLevel()` / `GetMaxAscensionLevelAcrossAllClass()` —— 读
    ///   · `TryAddAscension()` / `TryDecreaseAscension()` —— 界面上左右箭头调的**就是这两个**，
    ///     它们自己会夹在 0 和本职业已解锁上限之间，并且刷新 UI 与 `AscensionManager`
    ///   · 所以"设成 N"没有直达的 setter，正确做法是：从当前值开始，该加就加、该减就减
    ///     （每次 ±1，内部有 UI 刷新，不能跳级）
    ///
    /// 开局时 `SmallGameMainMenu.LeaveHomeAndNewRoundGameInitialize()` 读
    /// `ascensionBox.GetAscensionLevel()` 写进这一局，所以只要在点「开始游戏」之前设好即可。
    /// </summary>
    internal static class AscensionControl
    {
        private static bool _resolved, _failed;
        private static Type _boxType;
        private static MethodInfo _getLevel, _getMax, _add, _decrease;
        private static MethodInfo _updateText, _updateButtons;
        private static FieldInfo _unlockedF, _levelF;

        /// <summary>本职业已解锁的最高进阶；读不到返回 -1。</summary>
        internal static int MaxLevel
        {
            get
            {
                Resolve();
                try
                {
                    var box = Box();
                    if (box == null || _getMax == null) return -1;
                    return (int)_getMax.Invoke(box, null);
                }
                catch { return -1; }
            }
        }

        internal static int CurrentLevel
        {
            get
            {
                Resolve();
                try
                {
                    var box = Box();
                    if (box == null || _getLevel == null) return -1;
                    return (int)_getLevel.Invoke(box, null);
                }
                catch { return -1; }
            }
        }

        internal static bool Ready => !_failed && _boxType != null && _add != null;

        internal static void Resolve()
        {
            if (_resolved) return;
            _resolved = true;
            try
            {
                var asm = StaticReferences.GameAssembly();
                _boxType = asm.GetType("SmallGames.AscensionBox");
                if (_boxType == null)
                {
                    _failed = true;
                    return;
                }

                // 注意：`TryAddAscension` / `TryDecreaseAscension` 在 IL 转储里是**包内私有**的
                // （缩进 11 空格那种），只查 public 会一个都拿不到 —— 必须带 NonPublic。
                const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _getLevel = _boxType.GetMethod("GetAscensionLevel", Any, null, Type.EmptyTypes, null);
                _getMax = _boxType.GetMethod("GetMaxAscensionLevelAcrossAllClass", Any, null, Type.EmptyTypes, null);
                _add = _boxType.GetMethod("TryAddAscension", Any, null, Type.EmptyTypes, null);
                _decrease = _boxType.GetMethod("TryDecreaseAscension", Any, null, Type.EmptyTypes, null);
            _updateText = _boxType.GetMethod("UpdateLevelText", Any, null, Type.EmptyTypes, null);
            _updateButtons = _boxType.GetMethod("UpdateButtonState", Any, null, Type.EmptyTypes, null);
            _unlockedF = _boxType.GetField("_isAscensionUnLocked", Any);
            _levelF = _boxType.GetField("_currentLevel", Any);

                if (_getLevel == null || _add == null || _decrease == null)
                {
                    _failed = true;
                    DiceCoopPlugin.Log?.LogWarning("[Coop] ✘ 进阶等级：AscensionBox 方法没找全");
                    return;
                }

                DiceCoopPlugin.Log?.LogInfo("[Coop] ✔ 进阶等级：已就绪（开局前按房间设置设进 AscensionBox）");
            }
            catch (Exception ex)
            {
                _failed = true;
                DiceCoopPlugin.Log?.LogWarning("[Coop] 进阶等级解析异常：" + ex.Message);
            }
        }

        private static object Box()
        {
            try
            {
                if (_boxType == null) return null;
                return UnityEngine.Object.FindObjectOfType(_boxType);
            }
            catch { return null; }
        }

        /// <summary>
        /// 把进阶设成 <paramref name="want"/>。
        ///
        /// 逐级调游戏自己的加减方法（不能跳级：那些方法里有 UI 刷新与锁）。
        /// 上限是"本职业已解锁的最高进阶"，想要更高也只会停在那里 —— 如实记一行日志。
        /// </summary>
        internal static bool SetLevel(int want)
        {
            Resolve();
            if (!Ready) return false;

            try
            {
                var box = Box();
                if (box == null)
                {
                    DiceCoopPlugin.Log?.LogWarning("[Coop][进阶] 场上没有 AscensionBox（还没进准备房间？），先跳过");
                    return false;
                }

                int cur = (int)_getLevel.Invoke(box, null);
                int max = _getMax != null ? (int)_getMax.Invoke(box, null) : 20;
                if (want > max)
                {
                    DiceCoopPlugin.Log?.LogWarning($"[Coop][进阶] 想设 {want}，但本职业最高只解锁到 {max}，按 {max} 开");
                    want = max;
                }
                if (want < 0) want = 0;

                int guard = 0;
                while (cur < want && guard++ < 40)
                {
                    _add.Invoke(box, null);
                    int next = (int)_getLevel.Invoke(box, null);
                    if (next == cur) break;       // 到顶了，游戏自己不动
                    cur = next;
                }
                while (cur > want && guard++ < 80)
                {
                    _decrease.Invoke(box, null);
                    int next = (int)_getLevel.Invoke(box, null);
                    if (next == cur) break;
                    cur = next;
                }

                if (cur != want)
                {
                    // IL 实录 `SmallGames.AscensionBox::TryAddAscension` 的头两行就是
                    //   `if (!_isAscensionUnLocked || _currentLevel >= _maxLevel) return;`
                    // —— 客人那台机上这个箱子常常还没解锁/还没初始化，按钮按不动，
                    // 于是"出发前的进阶设置同步不了"（用户 m03627）。这里直接写显示值，
                    // 再调它自己的两个刷新方法，效果和人按按钮一样。
                    if (_levelF != null && _unlockedF != null)
                    {
                        try
                        {
                            _unlockedF.SetValue(box, true);
                            _levelF.SetValue(box, want);
                            _updateText?.Invoke(box, null);
                            _updateButtons?.Invoke(box, null);
                            int forced = (int)_getLevel.Invoke(box, null);
                            DiceCoopPlugin.Log?.LogInfo(
                                $"[Coop][进阶] 箱子按不动（未解锁/没初始化），直接把显示值写成 {forced}（目标 {want}）");
                            return forced == want;
                        }
                        catch (Exception ex2)
                        {
                            DiceCoopPlugin.Log?.LogWarning("[Coop][进阶] 直接写显示值也失败：" + ex2.Message);
                        }
                    }
                }

                DiceCoopPlugin.Log?.LogInfo($"[Coop][进阶] 进阶等级 = {cur}（目标 {want}）");
                return cur == want;
            }
            catch (Exception ex)
            {
                DiceCoopPlugin.Log?.LogWarning("[Coop][进阶] 设置失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 读**玩家此刻在准备房间里真正选的**进阶等级（房主的权威值）。
        ///
        /// 以前的错法：开局一律按 `RoomSettings.AscensionLevel` 写一遍 —— 而那个值在
        /// 玩家用游戏自带的「进阶」箱子选等级时根本不会变，结果两边都被摁成 0
        /// （用户 m03411：「两台机子选了各自的进阶，但是进入游戏后实际上并没有进阶」）。
        /// </summary>
        internal static bool TryRead(out int level)
        {
            level = 0;
            Resolve();
            if (!Ready) return false;
            try
            {
                var box = Box();
                if (box == null) return false;
                level = (int)_getLevel.Invoke(box, null);
                return true;
            }
            catch { return false; }
        }
    }
}
