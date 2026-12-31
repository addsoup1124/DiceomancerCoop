// 文件路径: Diceomancer.Coop.Plugin/CastRejectBanner.cs
namespace Diceomancer.Coop.Plugin
{
    /// <summary>
    /// 出牌/操作拒绝提示入口：复用 <see cref="Banner.ShowReject"/>，避免维护两套顶部 Canvas，
    /// 且完全由主帧 <see cref="Banner.Tick"/> 淡出（不依赖 Coroutine，不惧非活动对象调用）。
    /// </summary>
    internal static class CastRejectBanner
    {
        internal static void ShowFromRuntime(CoopRuntime rt, float seconds = 3.5f)
        {
            string raw = rt != null ? rt.LastLocalRejectReason : string.Empty;
            Show(TranslateReason(raw), seconds);
        }

        internal static void Show(string message, float seconds = 3.5f)
        {
            if (string.IsNullOrEmpty(message)) return;
            Banner.ShowReject(message, seconds);
        }

        // TODO(待游戏目录恢复并接入内部手牌 API):
        // 退回已离手卡牌至原手牌槽位，并恢复费用/魔力槽原色后触发一次 0.25s 深红褐边框脉冲
        internal static void NotifyHandReturnPending(int cardInstanceId)
        {
            Banner.ShowReject("本次出牌未生效（若牌面显示异常，请轻晃手牌刷新）", 3.5f);
        }

        private static string TranslateReason(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "操作暂未生效：联机状态正在调整中";
            string lower = raw.ToLowerInvariant();
            if (lower.Contains("resync")) return "暂无法出牌：正在同步对局状态，请稍后再试";
            if (lower.Contains("identity")) return "操作未生效：联机身份校验异常，建议退房重连";
            if (lower.Contains("link") || lower.Contains("disconnect") || lower.Contains("recover"))
                return "暂无法出牌：与同行者的连接尚未就绪";
            return "操作未生效：" + raw;
        }
    }
}
