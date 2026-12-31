using System;

namespace Diceomancer.Coop
{
    /// <summary>
    /// LiteNetLib 传输层的链路参数。
    ///
    /// 存在的唯一理由：内网穿透（Radmin VPN / ZeroTier / Tailscale / frp / 花生壳 …）
    /// 会把 UDP 变成「封装后的小包 + 有抖动的 NAT 映射表」，默认参数在这种链路会出三类错：
    ///   1) MTU 自动探测量到的是本地网卡的 1400+，但穿透封装吃掉了 60~80 字节；
    ///      大包（状态快照、ReliableOrdered 的批量动作）静默丢 —— 日志里看不出丢包，只看到卡。
    ///   2) DisconnectTimeout 10000 对穿透链路太短，一次抖动就被判掉线。
    ///   3) 心跳 1000ms 对 NAT 映射表够用，但对质量差的穿透中继不够。
    ///
    /// **所有默认值都等于改造前的行为**，所以不配这项的 Steam / 局域网用户感受不到任何差别。
    /// </summary>
    public sealed class LiteNetOptions
    {
        /// <summary>0 = 让 LiteNetLib 自己探测（老行为）。穿透建议 1200。</summary>
        public int MtuOverride;

        /// <summary>false = 关掉 MTU 自动探测，直接信 MtuOverride。</summary>
        public bool MtuDiscovery = true;

        /// <summary>多少毫秒收不到包就判定断线。老行为 = 10000。</summary>
        public int DisconnectTimeoutMs = 10000;

        /// <summary>心跳间隔（毫秒）。老行为 = 1000。</summary>
        public int PingIntervalMs = 1000;

        /// <summary>断线后重连的间隔（毫秒）。老行为 = 300。</summary>
        public int ReconnectDelayMs = 300;

        /// <summary>首次连接最多尝试几次。老行为 = 10。</summary>
        public int MaxConnectAttempts = 10;

        /// <summary>每隔这么多毫秒打一行链路摘要（RTT / MTU / 丢包）。0 = 不打。</summary>
        public int LinkLogIntervalMs;

        /// <summary>给人看的一行说明，进日志和房间界面（"内网穿透"/"局域网 IP 直连"）。</summary>
        public string Describe = string.Empty;

        public LiteNetOptions Clone()
        {
            return new LiteNetOptions
            {
                MtuOverride = MtuOverride,
                MtuDiscovery = MtuDiscovery,
                DisconnectTimeoutMs = DisconnectTimeoutMs,
                PingIntervalMs = PingIntervalMs,
                ReconnectDelayMs = ReconnectDelayMs,
                MaxConnectAttempts = MaxConnectAttempts,
                LinkLogIntervalMs = LinkLogIntervalMs,
                Describe = Describe
            };
        }
    }
}
