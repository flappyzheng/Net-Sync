#nullable enable
using System;

namespace NetSync.Determinism
{
    /// <summary>确定性 3x3 矩阵（行主序，列向量约定 v' = M * v）。</summary>
    [Serializable]
    public readonly struct FixMatrix3x3 : IEquatable<FixMatrix3x3>
    {
        public readonly Fix64 M11;
        public readonly Fix64 M12;
        public readonly Fix64 M13;
        public readonly Fix64 M21;
        public readonly Fix64 M22;
        public readonly Fix64 M23;
        public readonly Fix64 M31;
        public readonly Fix64 M32;
        public readonly Fix64 M33;

        public FixMatrix3x3(
            Fix64 m11, Fix64 m12, Fix64 m13,
            Fix64 m21, Fix64 m22, Fix64 m23,
            Fix64 m31, Fix64 m32, Fix64 m33)
        {
            M11 = m11;
            M12 = m12;
            M13 = m13;
            M21 = m21;
            M22 = m22;
            M23 = m23;
            M31 = m31;
            M32 = m32;
            M33 = m33;
        }

        public static FixMatrix3x3 Identity => new FixMatrix3x3(
            Fix64.One, Fix64.Zero, Fix64.Zero,
            Fix64.Zero, Fix64.One, Fix64.Zero,
            Fix64.Zero, Fix64.Zero, Fix64.One);

        /// <summary>由四元数构造旋转矩阵（q 非单位时先归一化）。</summary>
        public static FixMatrix3x3 CreateFromQuaternion(FixQuaternion q)
        {
            q = q.Normalized;
            var x = q.X;
            var y = q.Y;
            var z = q.Z;
            var w = q.W;
            var two = Fix64.FromInt(2);
            var xx = x * x;
            var yy = y * y;
            var zz = z * z;
            var xy = x * y;
            var xz = x * z;
            var yz = y * z;
            var wx = w * x;
            var wy = w * y;
            var wz = w * z;

            return new FixMatrix3x3(
                Fix64.One - two * (yy + zz), two * (xy - wz), two * (xz + wy),
                two * (xy + wz), Fix64.One - two * (xx + zz), two * (yz - wx),
                two * (xz - wy), two * (yz + wx), Fix64.One - two * (xx + yy));
        }

        public static FixMatrix3x3 Transpose(FixMatrix3x3 m)
        {
            return new FixMatrix3x3(
                m.M11, m.M21, m.M31,
                m.M12, m.M22, m.M32,
                m.M13, m.M23, m.M33);
        }

        public static Fix64 Determinant(FixMatrix3x3 m)
        {
            return m.M11 * (m.M22 * m.M33 - m.M23 * m.M32)
                   - m.M12 * (m.M21 * m.M33 - m.M23 * m.M31)
                   + m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);
        }

        public static FixVector3 Transform(FixMatrix3x3 m, FixVector3 v)
        {
            return new FixVector3(
                m.M11 * v.X + m.M12 * v.Y + m.M13 * v.Z,
                m.M21 * v.X + m.M22 * v.Y + m.M23 * v.Z,
                m.M31 * v.X + m.M32 * v.Y + m.M33 * v.Z);
        }

        public FixVector3 Transform(FixVector3 v) => Transform(this, v);

        public static FixMatrix3x3 operator *(FixMatrix3x3 a, FixMatrix3x3 b)
        {
            return new FixMatrix3x3(
                a.M11 * b.M11 + a.M12 * b.M21 + a.M13 * b.M31,
                a.M11 * b.M12 + a.M12 * b.M22 + a.M13 * b.M32,
                a.M11 * b.M13 + a.M12 * b.M23 + a.M13 * b.M33,

                a.M21 * b.M11 + a.M22 * b.M21 + a.M23 * b.M31,
                a.M21 * b.M12 + a.M22 * b.M22 + a.M23 * b.M32,
                a.M21 * b.M13 + a.M22 * b.M23 + a.M23 * b.M33,

                a.M31 * b.M11 + a.M32 * b.M21 + a.M33 * b.M31,
                a.M31 * b.M12 + a.M32 * b.M22 + a.M33 * b.M32,
                a.M31 * b.M13 + a.M32 * b.M23 + a.M33 * b.M33);
        }

        public static bool operator ==(FixMatrix3x3 a, FixMatrix3x3 b) =>
            a.M11.Raw == b.M11.Raw && a.M12.Raw == b.M12.Raw && a.M13.Raw == b.M13.Raw
            && a.M21.Raw == b.M21.Raw && a.M22.Raw == b.M22.Raw && a.M23.Raw == b.M23.Raw
            && a.M31.Raw == b.M31.Raw && a.M32.Raw == b.M32.Raw && a.M33.Raw == b.M33.Raw;

        public static bool operator !=(FixMatrix3x3 a, FixMatrix3x3 b) => !(a == b);

        public bool Equals(FixMatrix3x3 other) =>
            M11.Raw == other.M11.Raw && M12.Raw == other.M12.Raw && M13.Raw == other.M13.Raw
            && M21.Raw == other.M21.Raw && M22.Raw == other.M22.Raw && M23.Raw == other.M23.Raw
            && M31.Raw == other.M31.Raw && M32.Raw == other.M32.Raw && M33.Raw == other.M33.Raw;

        public override bool Equals(object? obj) => obj is FixMatrix3x3 other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = M11.Raw.GetHashCode();
                h = h * 397 ^ M12.Raw.GetHashCode();
                h = h * 397 ^ M13.Raw.GetHashCode();
                h = h * 397 ^ M21.Raw.GetHashCode();
                h = h * 397 ^ M22.Raw.GetHashCode();
                h = h * 397 ^ M23.Raw.GetHashCode();
                h = h * 397 ^ M31.Raw.GetHashCode();
                h = h * 397 ^ M32.Raw.GetHashCode();
                return h * 397 ^ M33.Raw.GetHashCode();
            }
        }
    }
}
