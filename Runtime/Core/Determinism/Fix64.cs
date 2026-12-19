#nullable enable
using System;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace NetSync.Determinism
{
    /// <summary>
    /// Q32.32（二进制小数点后 32 位）确定性定点数。
    /// 1.0 = 1L &lt;&lt; 32；数值范围 [-2^31, 2^31)；精度 2^-32。
    /// 所有运算只用整数指令（不调用 System.Math、不经 double/float），跨平台逐位一致。
    /// 不提供 double/float → Fix64 的隐式或构造转换。
    /// </summary>
    public readonly struct Fix64 : IComparable<Fix64>, IEquatable<Fix64>
    {
        public const int FractionalBits = 32;
        public const long OneRaw = 1L << FractionalBits;
        public const long HalfRaw = 1L << (FractionalBits - 1);
        public const long FractionMask = 0xFFFFFFFFL;

        /// <summary>原始 Q32.32 整数表示。</summary>
        public readonly long Raw;

        /// <summary>按原始 Q32.32 位构造（不是整数值；整数值请用 FromInt/FromLong/Parse）。</summary>
        public Fix64(long raw)
        {
            Raw = raw;
        }

        public static Fix64 Zero => new Fix64(0);

        public static Fix64 One => new Fix64(OneRaw);

        public static Fix64 NegativeOne => new Fix64(-OneRaw);

        public static Fix64 FromRaw(long raw) => new Fix64(raw);

        public static Fix64 FromInt(int value) => new Fix64((long)value << FractionalBits);

        public static Fix64 FromLong(long value)
        {
            if (value > int.MaxValue || value < int.MinValue + 1L)
            {
                // 边界：-2^31 可表示（Raw = long.MinValue）
                if (value == int.MinValue) return new Fix64(long.MinValue);
                throw new OverflowException("Fix64.FromLong overflow: " + value);
            }

            return new Fix64(value << FractionalBits);
        }

        // ---------------- 算术运算 ----------------

        public static Fix64 operator +(Fix64 a, Fix64 b)
        {
            return new Fix64(checked(a.Raw + b.Raw));
        }

        public static Fix64 operator -(Fix64 a, Fix64 b)
        {
            return new Fix64(checked(a.Raw - b.Raw));
        }

        public static Fix64 operator -(Fix64 a)
        {
            return new Fix64(checked(-a.Raw));
        }

        public static Fix64 operator *(Fix64 a, Fix64 b)
        {
            return new Fix64(MulRaw(a.Raw, b.Raw));
        }

        public static Fix64 operator /(Fix64 a, Fix64 b)
        {
            if (b.Raw == 0) throw new DivideByZeroException("Fix64 division by zero");
            return new Fix64(DivRaw(a.Raw, b.Raw));
        }

        /// <summary>取余：与 C#/JS 一致，符号随被除数（同一 Q32.32 比例下 raw 取余等价于数值取余）。</summary>
        public static Fix64 operator %(Fix64 a, Fix64 b)
        {
            if (b.Raw == 0) throw new DivideByZeroException("Fix64 modulo by zero");
            return new Fix64(a.Raw % b.Raw);
        }

        public static Fix64 operator ++(Fix64 a) => new Fix64(checked(a.Raw + OneRaw));

        public static Fix64 operator --(Fix64 a) => new Fix64(checked(a.Raw - OneRaw));

        public static bool operator ==(Fix64 a, Fix64 b) => a.Raw == b.Raw;

        public static bool operator !=(Fix64 a, Fix64 b) => a.Raw != b.Raw;

        public static bool operator <(Fix64 a, Fix64 b) => a.Raw < b.Raw;

        public static bool operator >(Fix64 a, Fix64 b) => a.Raw > b.Raw;

        public static bool operator <=(Fix64 a, Fix64 b) => a.Raw <= b.Raw;

        public static bool operator >=(Fix64 a, Fix64 b) => a.Raw >= b.Raw;

        // 整数与定点数的便捷转换（仅限整数；按规范不提供 double/float → Fix64 转换）
        public static implicit operator Fix64(int value) => FromInt(value);

        public static implicit operator Fix64(long value) => FromLong(value);

        public static explicit operator int(Fix64 value) => value.ToInt();

        public static explicit operator long(Fix64 value) => value.ToLong();

        /// <summary>64×64→128 位乘法后右移 32 位，向零截断（4 个 32×32 拆解，不依赖 Int128）。</summary>
        private static long MulRaw(long a, long b)
        {
            var neg = (a < 0) ^ (b < 0);
            var ua = a < 0 ? unchecked((ulong)(-a)) : (ulong)a;
            var ub = b < 0 ? unchecked((ulong)(-b)) : (ulong)b;

            var aLo = ua & 0xFFFFFFFFUL;
            var aHi = ua >> 32;
            var bLo = ub & 0xFFFFFFFFUL;
            var bHi = ub >> 32;

            var p0 = aLo * bLo;
            var p1 = aLo * bHi;
            var p2 = aHi * bLo;
            var p3 = aHi * bHi;

            var mid = (p0 >> 32) + (p1 & 0xFFFFFFFFUL) + (p2 & 0xFFFFFFFFUL);
            var lo = (p0 & 0xFFFFFFFFUL) | (mid << 32);
            var hi = p3 + (p1 >> 32) + (p2 >> 32) + (mid >> 32);

            // 结果绝对值 = floor(absProduct / 2^32)
            if ((hi >> 32) != 0) throw new OverflowException("Fix64 multiply overflow");
            var q = (hi << 32) | (lo >> 32);
            if (neg)
            {
                if (q > 0x8000000000000000UL) throw new OverflowException("Fix64 multiply overflow");
                return unchecked(-(long)q);
            }

            if (q > 0x7FFFFFFFFFFFFFFFUL) throw new OverflowException("Fix64 multiply overflow");
            return (long)q;
        }

        /// <summary>128÷64 长除法（被除数 = |a| &lt;&lt; 32），向零截断。</summary>
        private static long DivRaw(long a, long b)
        {
            var neg = (a < 0) ^ (b < 0);
            var ua = a < 0 ? unchecked((ulong)(-a)) : (ulong)a;
            var ub = b < 0 ? unchecked((ulong)(-b)) : (ulong)b;

            var nHi = ua >> 32;
            var nLo = ua << 32;
            if (nHi >= ub) throw new OverflowException("Fix64 divide overflow");

            var rem = nHi;
            var quot = 0UL;
            for (var i = 63; i >= 0; i--)
            {
                var carry = (rem >> 63) != 0;
                rem = (rem << 1) | ((nLo >> i) & 1UL);
                if (carry || rem >= ub)
                {
                    rem -= ub;
                    quot |= 1UL << i;
                }
            }

            if (neg)
            {
                if (quot > 0x8000000000000000UL) throw new OverflowException("Fix64 divide overflow");
                return unchecked(-(long)quot);
            }

            if (quot > 0x7FFFFFFFFFFFFFFFUL) throw new OverflowException("Fix64 divide overflow");
            return (long)quot;
        }

        // ---------------- 取整 ----------------

        /// <summary>向负无穷取整。</summary>
        public Fix64 Floor()
        {
            return new Fix64(Raw & ~FractionMask);
        }

        /// <summary>四舍五入，恰好 .5 远离零。</summary>
        public Fix64 Round()
        {
            if (Raw >= 0)
            {
                return new Fix64((Raw + HalfRaw) & ~FractionMask);
            }

            var mag = unchecked((ulong)(-Raw));
            var rounded = (mag + (ulong)HalfRaw) & ~(ulong)FractionMask;
            if (rounded > 0x8000000000000000UL) throw new OverflowException("Fix64 Round overflow");
            return new Fix64(unchecked(-(long)rounded));
        }

        /// <summary>向零截断为 int。</summary>
        public int ToInt()
        {
            var mag = Raw < 0 ? unchecked((ulong)(-Raw)) : (ulong)Raw;
            var q = mag >> FractionalBits;
            if (q > int.MaxValue) throw new OverflowException("Fix64.ToInt overflow");
            return Raw < 0 ? -(int)q : (int)q;
        }

        public long ToLong()
        {
            var mag = Raw < 0 ? unchecked((ulong)(-Raw)) : (ulong)Raw;
            var q = mag >> FractionalBits;
            if (q > 0x8000000000000000UL) throw new OverflowException("Fix64.ToLong overflow");
            return Raw < 0 ? unchecked(-(long)q) : (long)q;
        }

        // ---------------- 解析 / 格式化 ----------------

        /// <summary>精确十进制解析（InvariantCulture + BigInteger），不经 double/float。</summary>
        public static Fix64 Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            var s = text.Trim();
            if (s.Length == 0) throw new FormatException("Fix64.Parse: empty string");

            var index = 0;
            var negative = false;
            if (s[index] == '+' || s[index] == '-')
            {
                negative = s[index] == '-';
                index++;
            }

            if (index >= s.Length) throw new FormatException("Fix64.Parse: " + text);

            BigInteger acc = BigInteger.Zero;
            var fracDigits = 0;
            var seenDot = false;
            var seenDigit = false;
            for (; index < s.Length; index++)
            {
                var c = s[index];
                if (c == '.')
                {
                    if (seenDot) throw new FormatException("Fix64.Parse: " + text);
                    seenDot = true;
                    continue;
                }

                if (c < '0' || c > '9') throw new FormatException("Fix64.Parse: " + text);
                seenDigit = true;
                acc = acc * 10 + (c - '0');
                if (seenDot) fracDigits++;
            }

            if (!seenDigit) throw new FormatException("Fix64.Parse: " + text);

            var shifted = (acc << FractionalBits);
            if (fracDigits > 0)
            {
                BigInteger pow10 = BigInteger.Pow(10, fracDigits);
                shifted = shifted / pow10; // 向零截断（BigInteger 除法向零截断）
            }

            if (negative) shifted = -shifted;
            if (shifted > long.MaxValue || shifted < long.MinValue) throw new OverflowException("Fix64.Parse overflow: " + text);
            return new Fix64((long)shifted);
        }

        /// <summary>复刻 JS toFixed(2) 语义（半数远离零）。</summary>
        public string ToFixed2String()
        {
            var neg = Raw < 0;
            var mag = Raw < 0 ? unchecked((ulong)(-Raw)) : (ulong)Raw;
            var prod = U128.MulSmall(mag, 100UL);
            var sum = U128.Add(prod, U128.FromU64((ulong)HalfRaw));
            var cents = sum.ShiftRightToU64(32);
            var whole = cents / 100UL;
            var frac = cents % 100UL;
            var sb = new StringBuilder(24);
            if (neg) sb.Append('-');
            sb.Append(whole.ToString(CultureInfo.InvariantCulture));
            sb.Append('.');
            sb.Append(frac.ToString("00", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public override string ToString()
        {
            var neg = Raw < 0;
            var mag = Raw < 0 ? unchecked((ulong)(-Raw)) : (ulong)Raw;
            var whole = mag >> FractionalBits;
            var frac = mag & 0xFFFFFFFFUL;
            if (frac == 0)
            {
                return (neg ? "-" : string.Empty) + whole.ToString(CultureInfo.InvariantCulture);
            }

            // 用长整型把小数部分扩到 9 位十进制，（frac * 1e9）< 2^62 不溢出
            var frac9 = (frac * 1000000000UL) >> FractionalBits;
            var digits = frac9.ToString("000000000", CultureInfo.InvariantCulture).TrimEnd('0');
            return (neg ? "-" : string.Empty) + whole.ToString(CultureInfo.InvariantCulture) + "." + digits;
        }

        public int CompareTo(Fix64 other) => Raw.CompareTo(other.Raw);

        public bool Equals(Fix64 other) => Raw == other.Raw;

        public override bool Equals(object? obj) => obj is Fix64 other && Raw == other.Raw;

        public override int GetHashCode() => Raw.GetHashCode();

        // ---------------- 数学便捷入口（实现在 FixedMath） ----------------

        public static Fix64 Sqrt(Fix64 value) => FixedMath.Sqrt(value);

        public static Fix64 Abs(Fix64 value)
        {
            if (value.Raw == long.MinValue) throw new OverflowException("Fix64.Abs overflow");
            return value.Raw < 0 ? new Fix64(-value.Raw) : value;
        }
    }

    /// <summary>无符号 128 位辅助（仅用于乘法/除法/开方/格式化，不依赖 System.Int128）。</summary>
    internal struct U128
    {
        public ulong Hi;
        public ulong Lo;

        public U128(ulong hi, ulong lo)
        {
            Hi = hi;
            Lo = lo;
        }

        public static U128 FromU64(ulong v) => new U128(0, v);

        public static U128 MulSmall(ulong value, ulong factor)
        {
            // value * factor (factor 很小但用通用 64x64 拆解)
            var aLo = value & 0xFFFFFFFFUL;
            var aHi = value >> 32;
            var bLo = factor & 0xFFFFFFFFUL;
            var bHi = factor >> 32;
            var p0 = aLo * bLo;
            var p1 = aLo * bHi;
            var p2 = aHi * bLo;
            var p3 = aHi * bHi;
            var mid = (p0 >> 32) + (p1 & 0xFFFFFFFFUL) + (p2 & 0xFFFFFFFFUL);
            var lo = (p0 & 0xFFFFFFFFUL) | (mid << 32);
            var hi = p3 + (p1 >> 32) + (p2 >> 32) + (mid >> 32);
            return new U128(hi, lo);
        }

        public static U128 Add(U128 a, U128 b)
        {
            var lo = unchecked(a.Lo + b.Lo);
            var carry = lo < a.Lo ? 1UL : 0UL;
            var hi = unchecked(a.Hi + b.Hi + carry);
            return new U128(hi, lo);
        }

        public static U128 Sub(U128 a, U128 b)
        {
            var borrow = a.Lo < b.Lo ? 1UL : 0UL;
            var lo = unchecked(a.Lo - b.Lo);
            var hi = unchecked(a.Hi - b.Hi - borrow);
            return new U128(hi, lo);
        }

        public static int Compare(U128 a, U128 b)
        {
            if (a.Hi != b.Hi) return a.Hi < b.Hi ? -1 : 1;
            if (a.Lo != b.Lo) return a.Lo < b.Lo ? -1 : 1;
            return 0;
        }

        /// <summary>右移 32 位后截断为 ulong（调用方保证高位不丢失）。</summary>
        public ulong ShiftRightToU64(int bits)
        {
            if (bits == 32)
            {
                if ((Hi >> 32) != 0) throw new OverflowException("U128 shift overflow");
                return (Hi << 32) | (Lo >> 32);
            }

            throw new NotSupportedException("U128.ShiftRightToU64 only supports 32");
        }

        public ulong GetBitPair(int pairIndex)
        {
            // 返回 bits [2*pairIndex+1, 2*pairIndex]
            var p = pairIndex * 2;
            if (p <= 62) return (Lo >> p) & 3UL;
            if (p == 63) return ((Lo >> 63) & 1UL) | ((Hi & 1UL) << 1);
            return (Hi >> (p - 64)) & 3UL;
        }
    }
}
