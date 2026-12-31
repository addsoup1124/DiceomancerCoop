using System;

namespace Diceomancer.Coop
{
    /// <summary>
    /// 黑鱼「死锁」的**全队每回合至尊骰使用预算**（房主侧账本，纯逻辑）。
    ///
    /// 游戏本体会用 `LimitedTheOneDiceRelic` 策略限制每个玩家的
    /// `UseTheOneDiceRelic` 次数；本账本只服务于联机房规：
    /// 「全队共用」时整队的本回合总额度 = 策略数值 X（不是每人 X 次相加）。
    /// 由房主独占计数；客机通过 DiceBudget 的请求/批准拿许可。
    ///
    /// 本类不依赖游戏 / Unity，便于单测。
    /// </summary>
    public sealed class DeadlockPool
    {
        private int _limit;
        private int _used;
        private bool _ready;

        public bool IsReady => _ready;
        public int Limit => _ready ? _limit : 0;
        public int Used => _ready ? _used : 0;
        public int Remaining => _ready ? Math.Max(0, _limit - _used) : 0;

        /// <summary>新回合（或离开战斗）：清空本回合账。</summary>
        public void Reset()
        {
            _limit = 0;
            _used = 0;
            _ready = false;
        }

        /// <summary>
        /// 把本回合额度同步成当前「死锁」策略的数值 X。
        /// 若同一回合内 X 变大/变小，只改上限、不抹掉已经花掉的次数。
        /// </summary>
        public void SyncLimit(int limit)
        {
            if (limit < 0) limit = 0;
            if (!_ready)
            {
                _limit = limit;
                _used = 0;
                _ready = true;
            }
            else
            {
                _limit = limit;
            }
        }

        /// <summary>房主批准一次使用（含批准客机请求）时扣一次。</summary>
        public bool TryConsume()
        {
            if (!_ready || _used >= _limit) return false;
            _used++;
            return true;
        }

        /// <summary>客机拿到许可却实际没能使用（例如本机 CanBeActive 拒绝）时退回一次。</summary>
        public bool Refund()
        {
            if (!_ready || _used <= 0) return false;
            _used--;
            return true;
        }
    }
}
