using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 面板里的"手写命中"：不依赖 GraphicRaycaster 的射线顺序，
    /// 每一帧用矩形包含关系判断鼠标落在哪个格子上，然后直接把 Unity 的
    /// pointerEnter/pointerExit/pointerClick 事件投递给那个物体。
    ///
    /// 为什么要有它：详情页里的卡牌格 / 遗物图标挂了监听，但游戏自己的
    /// 画布和我们的遮罩会抢射线，实测"点了没反应"。这里绕开射线：
    /// 命中判定由我们自己算，事件由 ExecuteEvents 直接派发。
    /// </summary>
    internal class TeammatePointer : MonoBehaviour
    {
        internal Transform Area;

        private GameObject _hover;
        private GameObject _down;

        /// <summary>
        /// 挂在面板格子上的那些 `TipHover`（命中只有它们算数）。
        /// 面板内容不变时这份列表也不会变，所以每帧只需要遍历十几个元素、零分配；
        /// 只有面板真的重建了才置脏重扫（见 <see cref="Invalidate"/>）。
        /// </summary>
        private static readonly List<RectTransform> _cand = new List<RectTransform>();
        private static bool _dirty = true;
        private static Canvas _canvas;

        private void Update()
        {
            if (Area == null || !Area.gameObject.activeInHierarchy) return;
            if (EventSystem.current == null) return;

            if (_dirty) Rebuild();
            if (_cand.Count == 0) return;

            Vector2 mouse = Input.mousePosition;
            var camForRect = _canvas != null ? _canvas.worldCamera : null;

            GameObject hit = null;
            for (int i = 0; i < _cand.Count; i++)
            {
                var rt = _cand[i];
                if (rt == null) { _dirty = true; break; }             // 格子被销毁了：下一帧重扫
                if (!rt.gameObject.activeInHierarchy) continue;
                if (!RectTransformUtility.RectangleContainsScreenPoint(rt, mouse, camForRect)) continue;
                hit = rt.gameObject;
                break;
            }

            if (hit != _hover)
            {
                if (_hover != null)
                {
                    var exit = new PointerEventData(EventSystem.current) { position = mouse };
                    ExecuteEvents.Execute(_hover, exit, ExecuteEvents.pointerExitHandler);
                }
                if (hit != null)
                {
                    var enter = new PointerEventData(EventSystem.current) { position = mouse };
                    ExecuteEvents.Execute(hit, enter, ExecuteEvents.pointerEnterHandler);
                }
                _hover = hit;
            }

            if (Input.GetMouseButtonDown(0))
            {
                _down = hit;
            }
            else if (Input.GetMouseButtonUp(0))
            {
                if (hit != null && hit == _down)
                {
                    var click = new PointerEventData(EventSystem.current)
                    {
                        position = mouse,
                        button = PointerEventData.InputButton.Left,
                        clickCount = 1
                    };
                    ExecuteEvents.Execute(hit, click, ExecuteEvents.pointerClickHandler);
                }
                _down = null;
            }
        }

        /// <summary>面板重建了（格子增删/换内容）→ 下一帧重扫一次候选。</summary>
        internal static void Invalidate() => _dirty = true;

        /// <summary>
        /// 重扫候选：只在见到脏标记时跑。
        /// 仍然扫所有后代（格子可能被包在容器里），但一次重建只扫一遍、之后零分配。
        /// </summary>
        private void Rebuild()
        {
            _dirty = false;
            _cand.Clear();
            try
            {
                if (Area == null) return;
                if (_canvas == null) _canvas = Area.GetComponentInParent<Canvas>();

                var allMb = Area.GetComponentsInChildren<MonoBehaviour>(true);
                for (int i = 0; i < allMb.Length; i++)
                {
                    var mb0 = allMb[i];
                    if (mb0 == null) continue;
                    // 只认挂了 TipHover 的格子（遗物浮窗 / 卡牌点击都挂在它上面）
                    if (mb0.GetType().Name != "TipHover") continue;
                    var rt = mb0.transform as RectTransform;
                    if (rt == null) continue;
                    _cand.Add(rt);
                }
            }
            catch { }
        }

        internal static void Attach(Transform area)
        {
            if (area == null) return;
            var p = area.gameObject.GetComponent<TeammatePointer>();
            if (p == null) p = area.gameObject.AddComponent<TeammatePointer>();
            p.Area = area;
            _dirty = true;   // 换了区域，候选必须重算
        }
    }
}
