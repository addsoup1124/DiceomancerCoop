using UnityEngine;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 联机 UI 的"停靠场"：所有克隆出来的界面元素（篝火复活卡、主菜单项）
    /// 不跟着场景销毁，而是**收进这里**，下次需要时再挂回去。
    ///
    /// 为什么不是"打包成 prefab 资源"：本插件是运行时注入的 BepInEx 插件，没有自己的
    /// AssetBundle，游戏也不加载外部资源包。唯一能保证"原生效果"的素材来源就是游戏
    /// **正在用的那个实例**（原生选项卡 / 原生小人的真实实例 / 原生菜单项）——
    /// 它身上的 Sprite、TMP 字体、材质、动画参数都是原生的。
    /// 所以能做到的最接近"预置资源"的做法是：
    ///
    ///   1. **第一次需要时克隆一次**，把原生的点击行为剥掉（`RestOptionBase.enabled=false`），
    ///      变成我们自己的"预制件"；
    ///   2. 用完之后 `SetActive(false)` + 挂到这个停靠场（`DontDestroyOnLoad`），
    ///      **不销毁、不重新克隆**；
    ///   3. 下次进篝火 / 回主菜单，只做 `SetParent(新场景里的同一列)` + `SetActive(true)`，
    ///      外加位置对齐 —— 没有 `Instantiate`，没有逐组件反射。
    ///
    /// 这跟"每次要用才当场克隆"的差别，正是用户 m02241 说的那一层：克隆动作只发生一次，
    /// 之后就是开关一个已经做好的东西。
    /// </summary>
    internal static class UiRecycle
    {
        private static Transform _holder;

        internal static Transform Holder
        {
            get
            {
                if (_holder != null) return _holder;
                var go = new GameObject("CoopAssetHolder");
                Object.DontDestroyOnLoad(go);
                _holder = go.transform;
                return _holder;
            }
        }

        /// <summary>把做好的界面元素收起来（保留，不销毁）。</summary>
        internal static void Park(GameObject go)
        {
            if (go == null) return;
            try
            {
                go.SetActive(false);
                go.transform.SetParent(Holder, false);
            }
            catch { }
        }

        /// <summary>把收起来的元素挂回某个父级（不重建）。</summary>
        internal static void Attach(GameObject go, Transform parent, int siblingIndex = -1)
        {
            if (go == null || parent == null) return;
            try
            {
                go.transform.SetParent(parent, false);
                if (siblingIndex >= 0) go.transform.SetSiblingIndex(siblingIndex);
                go.SetActive(true);
            }
            catch { }
        }

        /// <summary>它现在是不是正停在停靠场里。</summary>
        internal static bool IsParked(GameObject go)
        {
            if (go == null) return true;
            var p = go.transform.parent;
            return p == null || (_holder != null && p == _holder);
        }
    }
}
