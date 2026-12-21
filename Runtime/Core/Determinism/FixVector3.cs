#nullable enable
using System;

namespace NetSync.Determinism
{
    /// <summary>确定性三维向量（分量均为 Q32.32 Fix64）。</summary>
    [Serializable]
    public readonly struct FixVector3 : IEquatable<FixVector3>
    {
        public readonly Fix64 X;
        public readonly Fix64 Y;
        public readonly Fix64 Z;

        public FixVector3(Fix64 x, Fix64 y, Fix64 z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public FixVector3(int x, int y, int z)
        {
            X = Fix64.FromInt(x);
            Y = Fix64.FromInt(y);
            Z = Fix64.FromInt(z);
        }

        public FixVector3(FixVector2 v, Fix64 z)
        {
            X = v.X;
            Y = v.Y;
            Z = z;
        }

        public static FixVector3 Zero => new FixVector3(Fix64.Zero, Fix64.Zero, Fix64.Zero);

        public static FixVector3 One => new FixVector3(Fix64.One, Fix64.One, Fix64.One);

        public static FixVector3 Right => new FixVector3(Fix64.One, Fix64.Zero, Fix64.Zero);

        public static FixVector3 Left => new FixVector3(Fix64.NegativeOne, Fix64.Zero, Fix64.Zero);

        public static FixVector3 Up => new FixVector3(Fix64.Zero, Fix64.One, Fix64.Zero);

        public static FixVector3 Down => new FixVector3(Fix64.Zero, Fix64.NegativeOne, Fix64.Zero);

        public static FixVector3 Forward => new FixVector3(Fix64.Zero, Fix64.Zero, Fix64.One);

        public static FixVector3 Back => new FixVector3(Fix64.Zero, Fix64.Zero, Fix64.NegativeOne);

        public Fix64 SqrMagnitude => X * X + Y * Y + Z * Z;

        public Fix64 Magnitude => FixedMath.Sqrt(SqrMagnitude);

        public Fix64 LengthSquared() => SqrMagnitude;

        public Fix64 Length() => Magnitude;

        public FixVector3 Normalized
        {
            get
            {
                var len = Magnitude;
                if (len.Raw == 0) return Zero;
                return new FixVector3(X / len, Y / len, Z / len);
            }
        }

        public static FixVector3 Normalize(FixVector3 value) => value.Normalized;

        public static Fix64 Dot(FixVector3 a, FixVector3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static FixVector3 Cross(FixVector3 a, FixVector3 b)
        {
            return new FixVector3(
                a.Y * b.Z - a.Z * b.Y,
                a.Z * b.X - a.X * b.Z,
                a.X * b.Y - a.Y * b.X);
        }

        public static Fix64 DistanceSquared(FixVector3 a, FixVector3 b)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            var dz = a.Z - b.Z;
            return dx * dx + dy * dy + dz * dz;
        }

        public static Fix64 Distance(FixVector3 a, FixVector3 b) => FixedMath.Sqrt(DistanceSquared(a, b));

        public static FixVector3 Lerp(FixVector3 a, FixVector3 b, Fix64 t)
        {
            var clamped = FixedMath.Clamp01(t);
            return new FixVector3(
                a.X + (b.X - a.X) * clamped,
                a.Y + (b.Y - a.Y) * clamped,
                a.Z + (b.Z - a.Z) * clamped);
        }

        public static FixVector3 LerpUnclamped(FixVector3 a, FixVector3 b, Fix64 t)
        {
            return new FixVector3(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t);
        }

        public static FixVector3 Min(FixVector3 a, FixVector3 b) =>
            new FixVector3(FixedMath.Min(a.X, b.X), FixedMath.Min(a.Y, b.Y), FixedMath.Min(a.Z, b.Z));

        public static FixVector3 Max(FixVector3 a, FixVector3 b) =>
            new FixVector3(FixedMath.Max(a.X, b.X), FixedMath.Max(a.Y, b.Y), FixedMath.Max(a.Z, b.Z));

        public static FixVector3 ClampMagnitude(FixVector3 value, Fix64 maxLength)
        {
            var sqr = value.SqrMagnitude;
            var maxSqr = maxLength * maxLength;
            if (sqr.Raw <= maxSqr.Raw || sqr.Raw == 0) return value;
            var scale = maxLength / FixedMath.Sqrt(sqr);
            return new FixVector3(value.X * scale, value.Y * scale, value.Z * scale);
        }

        public static FixVector3 operator +(FixVector3 a, FixVector3 b) => new FixVector3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static FixVector3 operator -(FixVector3 a, FixVector3 b) => new FixVector3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static FixVector3 operator -(FixVector3 a) => new FixVector3(-a.X, -a.Y, -a.Z);

        public static FixVector3 operator *(FixVector3 a, Fix64 scale) => new FixVector3(a.X * scale, a.Y * scale, a.Z * scale);

        public static FixVector3 operator *(Fix64 scale, FixVector3 a) => new FixVector3(a.X * scale, a.Y * scale, a.Z * scale);

        public static FixVector3 operator /(FixVector3 a, Fix64 scale) => new FixVector3(a.X / scale, a.Y / scale, a.Z / scale);

        public static bool operator ==(FixVector3 a, FixVector3 b) => a.X.Raw == b.X.Raw && a.Y.Raw == b.Y.Raw && a.Z.Raw == b.Z.Raw;

        public static bool operator !=(FixVector3 a, FixVector3 b) => !(a == b);

        public bool Equals(FixVector3 other) => X.Raw == other.X.Raw && Y.Raw == other.Y.Raw && Z.Raw == other.Z.Raw;

        public override bool Equals(object? obj) => obj is FixVector3 other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = X.Raw.GetHashCode() * 397 ^ Y.Raw.GetHashCode();
                return h * 397 ^ Z.Raw.GetHashCode();
            }
        }

        public override string ToString() => "(" + X.ToString() + ", " + Y.ToString() + ", " + Z.ToString() + ")";
    }
}
