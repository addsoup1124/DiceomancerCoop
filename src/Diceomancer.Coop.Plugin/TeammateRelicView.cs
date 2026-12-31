using System;
using System.Collections.Generic;
using System.Reflection;

namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 遗物说明文字。
    ///
    /// 反编译实证（`build\tmp\Assembly-CSharp.dll`）：
    ///   `Relic.RelicHolder::GetRelicLocalizedDescriptionForTooltip` = `GetRarityString()` + `Relic.GetEffectDescription(true)`；
    ///   而 `RelicBase::GetEffectDescription` 是**现场拼**的 —— 遍历 `MainRelicEffect` / `_extraRelicEffects`
    ///   调 `GetEffectDescriptionForRelicEffect`，再按 `HasTriggerLimit` / `RelicMainType` 追加分支文字。
    ///   遗物的数据表（`RelicSo` / `RelicInfo`）里**根本没有说明文字字段**，所以任何"查表"的写法都必然落空。
    ///
    /// 所以这里照抄游戏自己的初始化顺序：造一个 RelicBase、灌 RelicInfo、生成效果对象、取文字、扔掉。
    /// 刻意**不**调 `RegisterAllRelicEffect`：那一步会把效果挂进全局触发链，等于凭空多一件遗物在生效。
    /// </summary>
    internal static class TeammateRelicView
    {
        private const BindingFlags All =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        private static readonly Dictionary<string, string> _cache = new Dictionary<string, string>();
        private static readonly HashSet<string> _failed = new HashSet<string>();
        // 我们自己克隆出来的 RelicHolder 的 InstanceID —— 它们的 OnDestroy 要跳过（见 Install）。
        private static readonly HashSet<int> _ours = new HashSet<int>();

        private static bool _probed;
        private static int _warnCount;
        private static Assembly _asm;

        private static Type _relicBaseType;
        private static Type _relicSoType;
        private static Type _dataManagerType;
        private static Type _relicDataManagerType;
        private static FieldInfo _fRelicInfo;
        private static MethodInfo _mGetRelicDataManager;
        private static MethodInfo _mGetRelicSo;
        private static Type _relicManagerType;
        private static Type _relicHolderType;
        private static FieldInfo _fRelicPrefab;

        // `RollNumberManager.Instance` / `allRNumbers`：用来把"我们造的"数字从全局表里摘掉。
        private static bool _rnProbed;
        private static object _rnManager;
        private static FieldInfo _fAllRNumbers;

        /// <summary>
        /// 这条路的开关（0.3.1 起重新打开）。
        ///
        /// 之前关掉它，是因为生成说明会经 `RollNumberManager.GenerateRNumber` 把数字登记进全局
        /// `allRNumbers`，销毁临时 holder 后留下死引用 → 游戏 `Update → SetHighLightRNumber →
        /// GetCloseRNumber` 空引用（用户 m01225）。现在改成**取完文字先把这次新登记的数字从
        /// `allRNumbers` 里摘掉，再销毁 holder**，见 <see cref="DropNewRNumbers"/>。
        /// </summary>
        /// <summary>
        /// **关掉。** 遗物说明现在由对端本人的 `RelicHolder.GetRelicLocalizedDescriptionForTooltip()`
        /// 直接发过来（见 <see cref="TeammateDetail"/> / `Protocol.TeammateDetailReplyMsg.Descs`），
        /// 不需要、也不应该在本机照着重造一个临时遗物：
        ///   · 重造出来 `MainRelicEffect` 可能是空的（至尊骰这类），一取说明就空引用；
        ///   · 重造过程会往 `RollNumberManager.allRNumbers` 塞数字，销毁后留死引用，
        ///     游戏自己的 `GetCloseRNumber` 会空引用（真机表现为一用骰子就报错）。
        /// 留着这个类是为了"万一哪天又要本地算"时有现成代码，但默认不启用。
        /// </summary>
        internal static bool Enabled = false;

        /// <summary>遗物说明（多行，已把 &lt;br&gt; 换成换行）。取不到返回 null。</summary>
        internal static string Describe(string relicName)
        {
            if (string.IsNullOrEmpty(relicName)) return null;
            if (!Enabled) return null;

            string hit;
            if (_cache.TryGetValue(relicName, out hit)) return hit;
            if (_failed.Contains(relicName)) return null;

            string desc = null;
            try
            {
                desc = DescribeCore(relicName);
            }
            catch (Exception e)
            {
                Why("遗物说明生成失败（" + relicName + "）：" + Detail(e));
            }

            if (string.IsNullOrEmpty(desc))
            {
                _failed.Add(relicName);
                return null;
            }

            desc = desc.Replace("<br>", "\n").Replace("<br/>", "\n").Trim();
            _cache[relicName] = desc;
            return desc;
        }

        /// <summary>
        /// 把 GenerateEffectDesForMainRelicEffect 会读到的那些字段全打出来。
        /// 这个方法按 `RelicMainType` 分支，任何一条分支踩到 null 就是我们在真机上看到的空引用。
        /// </summary>
        private static void DumpState(string relicName, object relic, Type implType, object holder)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("遗物说明（").Append(relicName).Append("）状态：");
                sb.Append("MainType=").Append(ReadText(relic, implType, "RelicMainType"));
                sb.Append(" HasChargeRNumber=").Append(ReadText(relic, implType, "HasChargeRNumber"));
                sb.Append(" HasChargeRNumberRequirement=").Append(ReadText(relic, implType, "HasChargeRNumberRequirement"));
                sb.Append(" HasTriggerLimit=").Append(ReadText(relic, implType, "HasTriggerLimit"));

                var main = ReadValue(relic, implType, "MainRelicEffect");
                sb.Append(" 主效果=").Append(main == null ? "空" : main.GetType().Name);
                if (main != null)
                {
                    var effects = ReadValue(main, main.GetType(), "Effects");
                    int n = -1;
                    var arr = effects as Array;
                    if (arr != null) n = arr.Length;
                    sb.Append(" 效果数=").Append(n);
                    sb.Append(" 触发目标=").Append(ReadValue(main, main.GetType(), "TriggerTargetInfo") == null ? "空" : "有");
                }

                if (holder != null)
                {
                    var ht = holder.GetType();
                    sb.Append(" 要求RNumber=").Append(ReadValue(holder, ht, "relicChargeRequirementRNumber") == null ? "空" : "有");
                    sb.Append(" 充能RNumber=").Append(ReadValue(holder, ht, "relicChargeRNumber") == null ? "空" : "有");
                    sb.Append(" 说明TMP=").Append(ReadValue(holder, ht, "relicDescription") == null ? "空" : "有");
                }
                else sb.Append(" holder=空");

                Why(sb.ToString());
            }
            catch (Exception e) { Why("遗物说明（" + relicName + "）状态诊断出错：" + Detail(e)); }
        }

        private static string ReadText(object o, Type t, string name)
        {
            var v = ReadValue(o, t, name);
            return v == null ? "null" : v.ToString();
        }

        private static object ReadValue(object o, Type t, string name)
        {
            try
            {
                var f = t.GetField(name, All);
                if (f != null) return f.GetValue(o);
                var p = t.GetProperty(name, All);
                if (p != null) return p.GetValue(o, null);
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 把异常链剥到底（`TargetInvocationException` 只看外层等于没说），
        /// 输出「类型：消息 ← 类型：消息 … @ 最内层第一行堆栈」。
        /// </summary>
        private static string Detail(Exception e)
        {
            var sb = new System.Text.StringBuilder();
            Exception inner = null;
            int n = 0;
            for (var x = e; x != null && n < 6; x = x.InnerException, n++)
            {
                if (n > 0) sb.Append(" <- ");
                sb.Append(x.GetType().Name).Append("：").Append(x.Message);
                inner = x;
            }
            try
            {
                if (inner != null && !string.IsNullOrEmpty(inner.StackTrace))
                {
                    var lines = inner.StackTrace.Split('\n');
                    if (lines.Length > 0) sb.Append(" @ ").Append(lines[0].Trim());
                }
            }
            catch { }
            return sb.ToString();
        }

        private static string DescribeCore(string relicName)
        {
            Probe();
            if (_relicBaseType == null || _relicSoType == null)
            {
                Why("没找到 RelicBase / RelicSo 类型");
                return null;
            }

            object relicSo = GetRelicSo(relicName);
            if (relicSo == null)
            {
                Why("遗物数据表里没有：" + relicName);
                return null;
            }

            object info = _fRelicInfo != null ? _fRelicInfo.GetValue(relicSo) : null;
            if (info == null)
            {
                Why("RelicSo.relicInfo 是空的：" + relicName);
                return null;
            }

            var infoType = info.GetType();

            // 特殊遗物是 Relic.RelicEffects.Relic<名字> 的子类，说明里有用到它们自己的分支文字。
            Type implType = null;
            if (ReadBool(info, infoType, "isSpecialRelic"))
                implType = _asm != null ? _asm.GetType("Relic.RelicEffects.Relic" + relicName) : null;
            if (implType == null) implType = _relicBaseType;

            object relic = Activator.CreateInstance(implType);
            if (relic == null) return null;
            if (implType != _relicBaseType)
                Why("遗物说明（" + relicName + "）用特殊遗物子类：" + implType.FullName);

            CopyStatic(relic, implType, relicName, relicSo, info, infoType);

            // 效果生成阶段必须有个 RelicHolder 撑着：`GenerateRelicEffectFromRelicEffectInfo`
            // 每造一个数字都要 `RelicHolderParent.relicDescription` 的 transform 和
            // `RelicHolderParent.descriptionRNumberPrefab`（IL 实证）—— 没有 holder 必空引用，
            // 真机日志「遗物步骤 GenerateMainRelicEffect 出错：NullReferenceException」就是它。
            object holder = null;
            HashSet<object> rnBefore = null;
            try
            {
                rnBefore = SnapshotRNumbers();
                holder = SpawnHolder();
                if (holder != null)
                {
                    Set(holder, holder.GetType(), "Relic", relic);
                    Set(relic, implType, "RelicHolderParent", holder);
                }

                // 顺序照抄 RelicBase::InitializeAllEffect，只是拿掉了最后那步 RegisterAllRelicEffect。
                Call(relic, implType, "GenerateMainRelicEffect", info);
                Call(relic, implType, "GenerateExtraRelicEffect", info);
                Call(relic, implType, "AddExtraConditionToRelicEffectTriggerTarget", null);
                Call(relic, implType, "GenAllNonEffectRNumber", info);

                DumpState(relicName, relic, implType, holder);

                var m = implType.GetMethod("GetEffectDescription", All, null,
                                           new[] { typeof(bool) }, null);
                if (m == null)
                {
                    Why("RelicBase 上没有 GetEffectDescription(bool)");
                    return null;
                }

                try
                {
                    return m.Invoke(relic, new object[] { true }) as string;
                }
                catch (Exception first)
                {
                    // 实在还炸（比如限次那段要的东西还是不够），去掉限次那句再取一次。
                    var f0 = first;
                    while (f0.InnerException != null) f0 = f0.InnerException;
                    Why("遗物说明（" + relicName + "）第一遍失败，去掉限次再试：" + Detail(first));
                    Set(relic, implType, "HasTriggerLimit", false);
                    try { Call(relic, implType, "GenAllNonEffectRNumber", info); }
                    catch (Exception e2) { Why("遗物说明（" + relicName + "）重建数字失败：" + Detail(e2)); }
                    return m.Invoke(relic, new object[] { true }) as string;
                }
            }
            finally
            {
                // 顺序很重要：先把这次新登记进全局 `allRNumbers` 的数字摘掉，**再**销毁 holder。
                // 反过来的话（0.2.9 之前就是反的）全局表里会留下死引用的 RNumber，
                // 游戏自己的 `Update → SetHighLightRNumber → GetCloseRNumber` 随即空引用。
                DropNewRNumbers(rnBefore);
                DestroyHolder(holder);
            }
        }

        /// <summary>
        /// 记下此刻全局 `RollNumberManager.allRNumbers` 里都有谁。取不到就返回 null（= 不做清理）。
        /// </summary>
        private static HashSet<object> SnapshotRNumbers()
        {
            try
            {
                var list = AllRNumbers();
                if (list == null) return null;
                var set = new HashSet<object>();
                foreach (var o in list) set.Add(o);
                return set;
            }
            catch { return null; }
        }

        /// <summary>把 `OnGenerate` 之后新出现的那些 RNumber 从全局表里摘掉（它们马上要随 holder 一起销毁）。</summary>
        private static void DropNewRNumbers(HashSet<object> before)
        {
            if (before == null) return;
            try
            {
                var list = AllRNumbers();
                if (list == null) return;
                var drop = new List<object>();
                foreach (var o in list) if (!before.Contains(o)) drop.Add(o);
                foreach (var o in drop) { try { list.Remove(o); } catch { } }
                if (drop.Count > 0)
                    DiceCoopPlugin.Log?.LogInfo("[Coop][队友] 遗物说明：临时数字已从全局表摘除 " + drop.Count + " 个");
            }
            catch { }
        }

        private static System.Collections.IList AllRNumbers()
        {
            try
            {
                if (!_rnProbed)
                {
                    _rnProbed = true;
                    var t = _asm != null ? _asm.GetType("RollNumber.RollNumberManager") : null;
                    if (t != null)
                    {
                        var f = t.GetField("Instance", All);
                        if (f != null) _rnManager = f.GetValue(null);
                        if (_rnManager == null)
                        {
                            var p = t.GetProperty("Instance", All);
                            if (p != null) _rnManager = p.GetValue(null, null);
                        }
                        _fAllRNumbers = t.GetField("allRNumbers", All);
                    }
                }
                if (_rnManager == null || _fAllRNumbers == null) return null;
                return _fAllRNumbers.GetValue(_rnManager) as System.Collections.IList;
            }
            catch { return null; }
        }

        /// <summary>
        /// 克隆一个临时 RelicHolder 给 RelicBase 当爹，用完立刻销毁。
        ///
        /// 为什么要这么绕（都是反编译实证）：
        ///   · 不能调 `RelicManager.GenerateRelic` —— 它开头就 `CareerManager.UnlockRelic`，会改生涯存档；
        ///   · 不能调 `RelicHolder.Initialize` —— 它里面 `InitializeAllEffect` 会 `RegisterAllRelicEffect`
        ///     把效果挂进全局触发链（等于凭空多一件遗物在生效），还会 `add_RefreshTickEvent`，
        ///     对象销毁后那个委托还留在全局事件里；
        ///   · 所以只取它一个"壳"：`RelicManager.relicPrefab` 克隆 → 停用 → 塞给 RelicBase 当
        ///     `RelicHolderParent`，只为了让它能拿到 `relicDescription` 和 `descriptionRNumberPrefab`。
        /// </summary>
        private static object SpawnHolder()
        {
            if (_relicManagerType == null || _relicHolderType == null || _fRelicPrefab == null)
            {
                Why("没找到 RelicManager / RelicHolder / relicPrefab，说明只能退化成「没有数字」的版本");
                return null;
            }

            object mgr = null;
            try
            {
                var f = _relicManagerType.GetField("Instance", All);
                if (f != null) mgr = f.GetValue(null);
                if (mgr == null)
                {
                    var p = _relicManagerType.GetProperty("Instance", All);
                    if (p != null) mgr = p.GetValue(null, null);
                }
            }
            catch (Exception e) { Why("取 RelicManager.Instance 出错：" + e.Message); }
            if (mgr == null)
            {
                Why("RelicManager 没有实例（还没进过游戏？）");
                return null;
            }

            try
            {
                var prefab = _fRelicPrefab.GetValue(mgr) as UnityEngine.Component;
                if (prefab == null)
                {
                    Why("RelicManager.relicPrefab 是空的");
                    return null;
                }

                var go = UnityEngine.Object.Instantiate(prefab.gameObject);
                if (go == null)
                {
                    Why("克隆 RelicHolder 失败");
                    return null;
                }

                var holder = go.GetComponent(_relicHolderType);
                if (holder == null)
                {
                    UnityEngine.Object.Destroy(go);
                    Why("克隆出来的物体上没有 RelicHolder 组件");
                    return null;
                }

                // 收起来：不渲染、不接点击。往里塞 RNumber 跟显示无关。
                try { go.SetActive(false); } catch { }

                // 登记：销毁时必须跳过 RelicHolder.OnDestroy，否则游戏会去 RemoveRelicLogic
                // → RelicBase.Removed()，而我们的遗物从没注册过效果，进去就空引用（用户 m01169）。
                try { _ours.Add(((UnityEngine.Object)holder).GetInstanceID()); } catch { }
                return holder;
            }
            catch (Exception e)
            {
                Why("造临时 RelicHolder 出错：" + e.GetType().Name + " " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 销毁临时 holder。**注意**：销毁它会把 `allRNumbers` 里登记的 RNumber 变成死引用，
        /// 所以 `Enabled` 关着的时候这条路根本走不到；真开起来之前必须先把这里改成"常驻不销毁"。
        /// </summary>
        private static void DestroyHolder(object holder)
        {
            try
            {
                var c = holder as UnityEngine.Component;
                if (c == null || c.gameObject == null) return;
                // 这里**不能**先把自己从 `_ours` 里注销：`Object.Destroy` 只是排队，真正的
                // `RelicHolder.OnDestroy` 要到这一帧末才回调，那时前缀 SkipOnDestroy 还要靠这条
                // 登记来判断"这是我们的壳、别跑原逻辑"。注销交给 SkipOnDestroy 自己去做。
                UnityEngine.Object.Destroy(c.gameObject);
            }
            catch { }
        }

        /// <summary>
        /// 给 `Relic.RelicHolder.OnDestroy` 挂前缀：只拦我们自己克隆的壳。
        /// 直接让游戏的 OnDestroy 跑，会在 `RemoveRelicLogic → RelicBase.Removed → EffectRemoved` 上空引用
        /// （那些效果从没注册过），真机报的就是这条（用户 m01169）。
        /// </summary>
        internal static bool Install(HarmonyLib.Harmony harmony)
        {
            try
            {
                Probe();
                if (_relicHolderType == null)
                {
                    Why("没找到 Relic.RelicHolder，装不上 OnDestroy 前缀");
                    return false;
                }

                var onDestroy = _relicHolderType.GetMethod("OnDestroy", All, null, Type.EmptyTypes, null);
                if (onDestroy == null)
                {
                    Why("RelicHolder 上没有 OnDestroy");
                    return false;
                }

                var prefix = typeof(TeammateRelicView).GetMethod(
                    nameof(SkipOnDestroy), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(onDestroy, prefix: new HarmonyLib.HarmonyMethod(prefix));
                return true;
            }
            catch (Exception e)
            {
                Why("装 RelicHolder.OnDestroy 前缀出错：" + e.GetType().Name + " " + e.Message);
                return false;
            }
        }

        private static bool SkipOnDestroy(object __instance)
        {
            try
            {
                var o = __instance as UnityEngine.Object;
                // 命中就顺手把登记撤了（这个壳马上没了），并跳过原逻辑 ——
                // 原逻辑会 `RemoveRelicLogic → RelicBase.Removed() → EffectRemoved()`，
                // 而我们的遗物从没注册过效果，进去必空引用（用户 m01169 / m01468）。
                if (o != null && _ours.Remove(o.GetInstanceID())) return false;
            }
            catch { }
            return true;
        }

        /// <summary>把 RelicInfo 里那些"构造 RelicBase 时必须灌进去"的字段抄过去。</summary>
        private static void CopyStatic(object relic, Type relicType, string relicName,
                                       object relicSo, object info, Type infoType)
        {
            Set(relic, relicType, "RelicName", relicName);

            var iconField = _relicSoType.GetField("relicIcon", All);
            if (iconField != null) Set(relic, relicType, "RelicIcon", iconField.GetValue(relicSo));

            // 这两个是 RelicInfo 上的方法而不是字段（IL 实证：GetShouldHasChargeCountRNumber）。
            Set(relic, relicType, "HasChargeRNumber", ReadBoolVia(info, infoType, "GetShouldHasChargeCountRNumber"));
            Set(relic, relicType, "HasChargeRNumberRequirement",
                ReadBoolVia(info, infoType, "GetShouldHasRequiredChargeCountRNumber"));

            object mainType = Read(info, infoType, "relicMainType");
            Set(relic, relicType, "RelicMainType", mainType);
            Set(relic, relicType, "CanBeActiveNotInBattle", Read(info, infoType, "canBeActiveNotInBattle"));
            Set(relic, relicType, "RelicTriggerLimitType", Read(info, infoType, "triggerLimitType"));
            Set(relic, relicType, "UseSpecialDesKey", Read(info, infoType, "useSpecialDesKey"));
            Set(relic, relicType, "CanChargeBeyondRequirement", Read(info, infoType, "canChargeBeyondRequirement"));
            Set(relic, relicType, "ExtraTooltip", Read(info, infoType, "extraTooltip"));
            Set(relic, relicType, "IsAcquired", Read(info, infoType, "acquired"));
            Set(relic, relicType, "NoTriggerAfterFullCharge", Read(info, infoType, "noTriggerAfterFullCharge"));

            bool hasLimit = ReadBool(info, infoType, "hasTriggerLimit") && AsInt(mainType) == 2;
            Set(relic, relicType, "HasTriggerLimit", hasLimit);
        }

        private static object GetRelicSo(string relicName)
        {
            Probe();
            if (_mGetRelicSo == null || _dataManagerType == null) return null;

            if (_dataManagerType != null && _mGetRelicDataManager != null)
            {
                object dm = null;
                var f = _dataManagerType.GetField("Instance", All);
                if (f != null) dm = f.GetValue(null);
                if (dm == null)
                {
                    var p = _dataManagerType.GetProperty("Instance", All);
                    if (p != null) dm = p.GetValue(null, null);
                }
                if (dm == null) return null;

                var relicDataMgr = _mGetRelicDataManager.Invoke(dm, null);
                if (relicDataMgr == null) return null;
                var so = _mGetRelicSo.Invoke(relicDataMgr, new object[] { relicName });
                if (so != null) return so;
            }

            return null;
        }

        private static void Probe()
        {
            if (_probed) return;
            _probed = true;
            try
            {
                _asm = StaticReferences.GameAssembly();
                if (_asm == null) return;

                _relicBaseType = _asm.GetType("Relic.RelicEffects.RelicBase");
                _relicSoType = _asm.GetType("Relic.RelicSo");
                _dataManagerType = _asm.GetType("GameData.DataManager");
                _relicDataManagerType = _asm.GetType("GameData.RelicDataManager");
                if (_relicSoType != null)
                    _fRelicInfo = _relicSoType.GetField("relicInfo", All);
                if (_dataManagerType != null)
                    _mGetRelicDataManager = _dataManagerType.GetMethod("GetRelicDataManager", All);
                if (_relicDataManagerType != null)
                    _mGetRelicSo = _relicDataManagerType.GetMethod("GetRelicSo", All);

                // 生成效果时要一个 RelicHolder 撑着（见 SpawnHolder 的注释）。
                _relicManagerType = _asm.GetType("Relic.RelicManager");
                _relicHolderType = _asm.GetType("Relic.RelicHolder");
                if (_relicManagerType != null)
                    _fRelicPrefab = _relicManagerType.GetField("relicPrefab", All);
            }
            catch (Exception e)
            {
                Why("遗物接口探路出错：" + e.Message);
            }
        }

        private static object Read(object target, Type type, string field)
        {
            try
            {
                var f = type.GetField(field, All);
                return f == null ? null : f.GetValue(target);
            }
            catch
            {
                return null;
            }
        }

        private static bool ReadBool(object target, Type type, string field)
        {
            object v = Read(target, type, field);
            return v is bool && (bool)v;
        }

        private static bool ReadBoolVia(object target, Type type, string method)
        {
            try
            {
                var m = type.GetMethod(method, All, null, Type.EmptyTypes, null);
                if (m == null) return false;
                object v = m.Invoke(target, null);
                return v is bool && (bool)v;
            }
            catch
            {
                return false;
            }
        }

        private static int AsInt(object v)
        {
            try
            {
                return v == null ? -1 : Convert.ToInt32(v);
            }
            catch
            {
                return -1;
            }
        }

        private static void Set(object target, Type type, string field, object value)
        {
            if (value == null) return;
            try
            {
                var f = type.GetField(field, All);
                if (f == null) return;
                if (!f.FieldType.IsInstanceOfType(value))
                {
                    // 枚举与 int 之类的小差异：尽量转一次再塞。
                    if (f.FieldType.IsEnum) value = Enum.ToObject(f.FieldType, Convert.ToInt32(value));
                    else if (value.GetType().IsEnum) value = Convert.ChangeType(value, f.FieldType);
                    else return;
                }
                f.SetValue(target, value);
            }
            catch
            {
                // 单个字段抄不过去不影响说明文字，忽略。
            }
        }

        private static void Call(object target, Type type, string method, object arg)
        {
            try
            {
                var m = arg == null
                    ? type.GetMethod(method, All, null, Type.EmptyTypes, null)
                    : type.GetMethod(method, All, null, new[] { arg.GetType() }, null);
                if (m == null) return;
                m.Invoke(target, arg == null ? null : new[] { arg });
            }
            catch (Exception e)
            {
                // 反射调用会把真正的异常包一层 TargetInvocationException —— 只打外层等于什么都没说
                // （真机就只看到"遗物步骤 GenerateMainRelicEffect 出错：TargetInvocationException …"）。
                var t = e;
                while (t is System.Reflection.TargetInvocationException && t.InnerException != null) t = t.InnerException;
                Why("遗物步骤 " + method + " 出错：" + t.GetType().Name + " " + t.Message);
            }
        }

        private static void Why(string s)
        {
            // 以前只打第一条：后面的失败全被吞掉，看着像"只有一处有问题"。
            if (_warnCount >= 12) return;
            _warnCount++;
            DiceCoopPlugin.Log?.LogWarning("[Coop][队友] " + s);
        }
    }
}
