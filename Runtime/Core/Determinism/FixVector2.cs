#nullable enable
using System;

namespace NetSync.Determinism
{
    /// <summary>确定性二维向量（分量均为 Q32.32 Fix64）。所有运算只走 Fix64/FixedMath，跨平台逐位一致。</summary>
    [Serializable]
    public readonly struct FixVector2 : IEquatable<FixVector2>
    {
        public readonly Fix64 X;
        public readonly Fix64 Y;

        public FixVector2(Fix64 x, Fix64 y)
        {
            X = x;
            Y = y;
        }

        public FixVector2(int x, int y)
        {
            X = Fix64.FromInt(x);
            Y = Fix64.FromInt(y);
        }

        public static FixVector2 Zero => new FixVector2(Fix64.Zero, Fix64.Zero);

        public static FixVector2 One => new FixVector2(Fix64.One, Fix64.One);

        public static FixVector2 Right => new FixVector2(Fix64.One, Fix64.Zero);

        public static FixVector2 Left => new FixVector2(Fix64.NegativeOne, Fix64.Zero);

        public static FixVector2 Up => new FixVector2(Fix64.Zero, Fix64.One);

        public static FixVector2 Down => new FixVector2(Fix64.Zero, Fix64.NegativeOne);

        public Fix64 SqrMagnitude => X * X + Y * Y;

        public Fix64 Magnitude => FixedMath.Sqrt(SqrMagnitude);

        public Fix64 LengthSquared() => SqrMagnitude;

        public Fix64 Length() => Magnitude;

        public FixVector2 Normalized
        {
            get
            {
                var len = Magnitude;
                if (len.Raw == 0) return Zero;
                return new FixVector2(X / len, Y / len);
            }
        }

        public static FixVector2 Normalize(FixVector2 value) => value.Normalized;

        public static Fix64 Dot(FixVector2 a, FixVector2 b) => a.X * b.X + a.Y * b.Y;

        public static Fix64 DistanceSquared(FixVector2 a, FixVector2 b)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        public static Fix64 Distance(FixVector2 a, FixVector2 b) => FixedMath.Sqrt(DistanceSquared(a, b));

        public static FixVector2 Lerp(FixVector2 a, FixVector2 b, Fix64 t)
        {
            var clamped = FixedMath.Clamp01(t);
            return new FixVector2(a.X + (b.X - a.X) * clamped, a.Y + (b.Y - a.Y) * clamped);
        }

        public static FixVector2 LerpUnclamped(FixVector2 a, FixVector2 b, Fix64 t)
        {
            return new FixVector2(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }

        public static FixVector2 Min(FixVector2 a, FixVector2 b) => new FixVector2(FixedMath.Min(a.X, b.X), FixedMath.Min(a.Y, b.Y));

        public static FixVector2 Max(FixVector2 a, FixVector2 b) => new FixVector2(FixedMath.Max(a.X, b.X), FixedMath.Max(a.Y, b.Y));

        public static FixVector2 ClampMagnitude(FixVector2 value, Fix64 maxLength)
        {
            var sqr = value.SqrMagnitude;
            var maxSqr = maxLength * maxLength;
            if (sqr.Raw <= maxSqr.Raw || sqr.Raw == 0) return value;
            var scale = maxLength / FixedMath.Sqrt(sqr);
            return new FixVector2(value.X * scale, value.Y * scale);
        }

        public static FixVector2 operator +(FixVector2 a, FixVector2 b) => new FixVector2(a.X + b.X, a.Y + b.Y);

        public static FixVector2 operator -(FixVector2 a, FixVector2 b) => new FixVector2(a.X - b.X, a.Y - b.Y);

        public static FixVector2 operator -(FixVector2 a) => new FixVector2(-a.X, -a.Y);

        public static FixVector2 operator *(FixVector2 a, Fix64 scale) => new FixVector2(a.X * scale, a.Y * scale);

        public static FixVector2 operator *(Fix64 scale, FixVector2 a) => new FixVector2(a.X * scale, a.Y * scale);

        public static FixVector2 operator /(FixVector2 a, Fix64 scale) => new FixVector2(a.X / scale, a.Y / scale);

        public static bool operator ==(FixVector2 a, FixVector2 b) => a.X.Raw == b.X.Raw && a.Y.Raw == b.Y.Raw;

        public static bool operator !=(FixVector2 a, FixVector2 b) => !(a == b);

        public bool Equals(FixVector2 other) => X.Raw == other.X.Raw && Y.Raw == other.Y.Raw;

        public override bool Equals(object? obj) => obj is FixVector2 other && Equals(other);

        public override int GetHashCode() => unchecked((X.Raw.GetHashCode() * 397) ^ Y.Raw.GetHashCode());

        public override string ToString() => "(" + X.ToString() + ", " + Y.ToString() + ")";
    }
}
