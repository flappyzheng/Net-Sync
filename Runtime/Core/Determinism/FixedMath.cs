#nullable enable
using System;

namespace NetSync.Determinism
{
    /// <summary>
    /// 确定性数学函数（整数定点实现，禁止调用 System.Math）。
    /// Sqrt = 逐位整数开方；Sin/Cos/Atan2 = 固定迭代 CORDIC；Acos = Atan2(Sqrt(1-x²), x)。
    /// 所有常量与迭代次数固定，跨平台逐位一致。
    /// </summary>
    public static class FixedMath
    {
        public const long PiRaw = 13493037705L;
        public const long TwoPiRaw = 26986075409L;
        public const long HalfPiRaw = 6746518852L;

        private const long CordicGainRaw = 2608131496L; // 0.6072529350088814 * 2^32

        private static readonly long[] AtanTable =
        {
            3373259426L, 1991351318L, 1052175346L, 534100635L, 268086748L,
            134174063L, 67103403L, 33553749L, 16777131L, 8388597L,
            4194303L, 2097152L, 1048576L, 524288L, 262144L,
            131072L, 65536L, 32768L, 16384L, 8192L,
            4096L, 2048L, 1024L, 512L, 256L,
            128L, 64L, 32L, 16L, 8L,
        };

        public static Fix64 Zero => Fix64.Zero;

        public static Fix64 One => Fix64.One;

        public static Fix64 Pi => new Fix64(PiRaw);

        public static Fix64 TwoPi => new Fix64(TwoPiRaw);

        public static Fix64 HalfPi => new Fix64(HalfPiRaw);

        public static Fix64 Abs(Fix64 value) => value.Raw < 0 ? new Fix64(checked(-value.Raw)) : value;

        public static Fix64 Min(Fix64 a, Fix64 b) => a.Raw <= b.Raw ? a : b;

        public static Fix64 Max(Fix64 a, Fix64 b) => a.Raw >= b.Raw ? a : b;

        public static Fix64 Floor(Fix64 value) => value.Floor();

        public static Fix64 Round(Fix64 value) => value.Round();

        /// <summary>向正无穷取整。</summary>
        public static Fix64 Ceiling(Fix64 value)
        {
            if (value.Raw >= 0)
            {
                return new Fix64(checked((value.Raw + Fix64.FractionMask) & ~Fix64.FractionMask));
            }

            return new Fix64(value.Raw & ~Fix64.FractionMask);
        }

        public static int Sign(Fix64 value) => value.Raw > 0 ? 1 : value.Raw < 0 ? -1 : 0;

        // 整数重载：与 Math.* 对应，避免确定性程序集调用 System.Math
        public static int Abs(int value)
        {
            if (value == int.MinValue) throw new OverflowException("FixedMath.Abs overflow");
            return value < 0 ? -value : value;
        }

        public static int Min(int a, int b) => a <= b ? a : b;

        public static int Max(int a, int b) => a >= b ? a : b;

        public static int Sign(int value) => value > 0 ? 1 : value < 0 ? -1 : 0;

        public static long Abs(long value)
        {
            if (value == long.MinValue) throw new OverflowException("FixedMath.Abs overflow");
            return value < 0 ? -value : value;
        }

        public static long Min(long a, long b) => a <= b ? a : b;

        public static long Max(long a, long b) => a >= b ? a : b;

        /// <summary>开方（非负输入），结果向零截断；负数抛 ArgumentOutOfRangeException。</summary>
        public static Fix64 Sqrt(Fix64 value)
        {
            if (value.Raw < 0) throw new ArgumentOutOfRangeException(nameof(value), "FixedMath.Sqrt negative input");
            if (value.Raw == 0) return Fix64.Zero;

            // raw_result = floor(sqrt(Raw * 2^32))
            var u = (ulong)value.Raw;
            var n = new U128(u >> 32, u << 32);

            ulong root = 0;
            ulong rem = 0;
            for (var i = 63; i >= 0; i--)
            {
                var pair = n.GetBitPair(i);
                var rem2 = (rem << 2) | pair;
                var trial = (root << 2) | 1UL;
                if (rem2 >= trial)
                {
                    rem = rem2 - trial;
                    root = (root << 1) | 1UL;
                }
                else
                {
                    rem = rem2;
                    root <<= 1;
                }
            }

            if (root > 0x7FFFFFFFFFFFFFFFUL) throw new OverflowException("FixedMath.Sqrt overflow");
            return new Fix64((long)root);
        }

        /// <summary>正弦（弧度）。</summary>
        public static Fix64 Sin(Fix64 angle)
        {
            CordicSinCos(angle.Raw, out _, out var sin);
            return new Fix64(sin);
        }

        /// <summary>余弦（弧度）。</summary>
        public static Fix64 Cos(Fix64 angle)
        {
            CordicSinCos(angle.Raw, out var cos, out _);
            return new Fix64(cos);
        }

        public static void SinCos(Fix64 angle, out Fix64 sin, out Fix64 cos)
        {
            CordicSinCos(angle.Raw, out var c, out var s);
            cos = new Fix64(c);
            sin = new Fix64(s);
        }

        private static void CordicSinCos(long angleRaw, out long cosRaw, out long sinRaw)
        {
            // 归一到 (-PI, PI]
            var z = angleRaw % TwoPiRaw;
            if (z > PiRaw) z -= TwoPiRaw;
            else if (z <= -PiRaw) z += TwoPiRaw;

            var negateBoth = false;
            if (z > HalfPiRaw)
            {
                z -= PiRaw;
                negateBoth = true;
            }
            else if (z < -HalfPiRaw)
            {
                z += PiRaw;
                negateBoth = true;
            }

            var x = CordicGainRaw;
            var y = 0L;
            for (var i = 0; i < AtanTable.Length; i++)
            {
                var nx = z >= 0 ? x - (y >> i) : x + (y >> i);
                var ny = z >= 0 ? y + (x >> i) : y - (x >> i);
                z = z >= 0 ? z - AtanTable[i] : z + AtanTable[i];
                x = nx;
                y = ny;
            }

            if (negateBoth)
            {
                x = -x;
                y = -y;
            }

            cosRaw = x;
            sinRaw = y;
        }

        /// <summary>atan2(y, x)，返回 (-PI, PI]。</summary>
        public static Fix64 Atan2(Fix64 y, Fix64 x)
        {
            if (x.Raw == 0)
            {
                if (y.Raw == 0) return Fix64.Zero;
                return y.Raw > 0 ? new Fix64(HalfPiRaw) : new Fix64(-HalfPiRaw);
            }

            if (x.Raw > 0)
            {
                return new Fix64(Atan2Core(y.Raw, x.Raw));
            }

            // x < 0
            var ax = checked(-x.Raw);
            if (y.Raw >= 0)
            {
                return new Fix64(PiRaw - Atan2Core(y.Raw, ax));
            }

            return new Fix64(-PiRaw + Atan2Core(-y.Raw, ax));
        }

        private static long Atan2Core(long yRaw, long xRaw)
        {
            // xRaw > 0
            var x = xRaw;
            var y = yRaw;
            var z = 0L;
            for (var i = 0; i < AtanTable.Length; i++)
            {
                if (y > 0)
                {
                    var nx = x + (y >> i);
                    var ny = y - (x >> i);
                    x = nx;
                    y = ny;
                    z += AtanTable[i];
                }
                else if (y < 0)
                {
                    var nx = x - (y >> i);
                    var ny = y + (x >> i);
                    x = nx;
                    y = ny;
                    z -= AtanTable[i];
                }
            }

            return z;
        }

        /// <summary>acos(x)，输入自动钳制到 [-1, 1]。</summary>
        public static Fix64 Acos(Fix64 x)
        {
            var raw = x.Raw;
            if (raw > Fix64.OneRaw) raw = Fix64.OneRaw;
            else if (raw < -Fix64.OneRaw) raw = -Fix64.OneRaw;

            // 1 - x*x（x<=1 时非负）
            var x2 = (new Fix64(raw)) * (new Fix64(raw));
            var oneMinus = new Fix64(Fix64.OneRaw - x2.Raw);
            if (oneMinus.Raw < 0) oneMinus = Fix64.Zero;
            var root = Sqrt(oneMinus);
            return Atan2(root, new Fix64(raw));
        }

        /// <summary>atan(x)，返回 (-PI/2, PI/2)。</summary>
        public static Fix64 Atan(Fix64 x) => Atan2(x, Fix64.One);

        /// <summary>asin(x)，输入自动钳制到 [-1, 1]，返回 [-PI/2, PI/2]。</summary>
        public static Fix64 Asin(Fix64 x)
        {
            var raw = x.Raw;
            if (raw > Fix64.OneRaw) raw = Fix64.OneRaw;
            else if (raw < -Fix64.OneRaw) raw = -Fix64.OneRaw;
            var v = new Fix64(raw);
            var x2 = v * v;
            var oneMinus = new Fix64(Fix64.OneRaw - x2.Raw);
            if (oneMinus.Raw < 0) oneMinus = Fix64.Zero;
            return Atan2(v, Sqrt(oneMinus));
        }

        /// <summary>tan(x) = sin(x)/cos(x)；cos(x) 为 0 时抛 DivideByZeroException。</summary>
        public static Fix64 Tan(Fix64 x)
        {
            SinCos(x, out var sin, out var cos);
            return sin / cos;
        }

        public static Fix64 Lerp(Fix64 a, Fix64 b, Fix64 t) => a + (b - a) * t;

        public static Fix64 Clamp(Fix64 value, Fix64 min, Fix64 max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        public static Fix64 Clamp01(Fix64 value)
        {
            if (value < Fix64.Zero) return Fix64.Zero;
            if (value > Fix64.One) return Fix64.One;
            return value;
        }

        /// <summary>把 t 循环折返到 [0, length)（与 Unity Mathf.Repeat 语义一致）。</summary>
        public static Fix64 Repeat(Fix64 t, Fix64 length)
        {
            if (length.Raw <= 0) throw new ArgumentOutOfRangeException(nameof(length), "FixedMath.Repeat length must be > 0");
            var r = t % length;
            if (r.Raw < 0) r += length;
            if (r.Raw >= length.Raw) r = Fix64.Zero;
            return r;
        }

        /// <summary>两角之间的最短有符号差（弧度，(-PI, PI]）。</summary>
        public static Fix64 DeltaAngle(Fix64 current, Fix64 target)
        {
            var delta = Repeat(target - current, new Fix64(TwoPiRaw));
            if (delta.Raw > PiRaw) delta -= new Fix64(TwoPiRaw);
            return delta;
        }
    }
}
