#nullable enable
using System;

namespace NetSync.Determinism
{
    /// <summary>
    /// 确定性随机数（xorshift128+，128 位状态，64 位输出）。
    /// 固定算法、固定测试向量，不依赖运行时/平台随机源。
    ///
    /// 算法常量与固定向量（seed = 123456789）：
    ///   s0 = 2466975172287755897UL
    ///   s1 = 8832083440362974766UL
    ///   NextULong() #1 = 12593569025416416538UL  (NextUInt = 2932168782)
    ///   NextULong() #2 = 17794250748714895737UL  (NextUInt = 4143046855)
    ///   NextULong() #3 = 3396150792924753897UL   (NextUInt = 790727975)
    ///   NextULong() #4 = 15194631381006128383UL  (NextUInt = 3537775804)
    /// </summary>
    public sealed class DeterministicRandom
    {
        private ulong _s0;
        private ulong _s1;

        public DeterministicRandom(ulong seed)
        {
            Reset(seed);
        }

        public DeterministicRandom(ulong state0, ulong state1)
        {
            _s0 = state0;
            _s1 = state1;
            if (_s0 == 0UL && _s1 == 0UL)
            {
                _s0 = 0x9E3779B97F4A7C15UL;
                _s1 = 0xBF58476D1CE4E5B9UL;
            }
        }

        public void Reset(ulong seed)
        {
            var state = seed;
            _s0 = SplitMix64(ref state);
            _s1 = SplitMix64(ref state);
            if (_s0 == 0UL && _s1 == 0UL)
            {
                _s0 = 0x9E3779B97F4A7C15UL;
                _s1 = 0xBF58476D1CE4E5B9UL;
            }
        }

        /// <summary>SplitMix64 状态推进（种子派生 / 多回合确定性派生）。</summary>
        public static ulong SplitMix64(ref ulong state)
        {
            unchecked
            {
                state += 0x9E3779B97F4A7C15UL;
                var z = state;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        public ulong NextULong()
        {
            unchecked
            {
                var x = _s0;
                var y = _s1;
                _s0 = y;
                x ^= x << 23;
                _s1 = x ^ y ^ (x >> 17) ^ (y >> 26);
                return _s1 + y;
            }
        }

        public uint NextUInt()
        {
            return (uint)(NextULong() >> 32);
        }

        /// <summary>返回 [0, 1) 的 Fix64（Q32.32 原始值直接取 32 位随机数）。</summary>
        public Fix64 NextUnitFix64()
        {
            return new Fix64(NextUInt());
        }

        /// <summary>当前 128 位状态（随检查点/快照保存，保证读档后随机序列连续）。</summary>
        public ulong State0 => _s0;

        public ulong State1 => _s1;

        public void GetState(out ulong state0, out ulong state1)
        {
            state0 = _s0;
            state1 = _s1;
        }

        /// <summary>恢复状态（与 GetState 配对；全 0 非法状态与构造时一致回退到固定常量）。</summary>
        public void SetState(ulong state0, ulong state1)
        {
            _s0 = state0;
            _s1 = state1;
            if (_s0 == 0UL && _s1 == 0UL)
            {
                _s0 = 0x9E3779B97F4A7C15UL;
                _s1 = 0xBF58476D1CE4E5B9UL;
            }
        }

        /// <summary>复制当前状态（读档/分叉模拟用）。</summary>
        public DeterministicRandom Clone()
        {
            return new DeterministicRandom(_s0, _s1);
        }

        /// <summary>返回 [0, maxExclusive) 的 int（拒绝采样，无模偏差）。</summary>
        public int NextInt(int maxExclusive)
        {
            if (maxExclusive <= 0) throw new ArgumentOutOfRangeException(nameof(maxExclusive));
            var limit = (uint)maxExclusive;
            var threshold = (uint)((0x100000000UL - limit) % limit);
            while (true)
            {
                var r = NextUInt();
                if (r >= threshold) return (int)(r % limit);
            }
        }
    }
}
