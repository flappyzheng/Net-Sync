#nullable enable
using System;

namespace NetSync.Determinism
{
    /// <summary>确定性四元数（分量均为 Q32.32 Fix64）。旋转约定：v' = q * v * q^-1（右手系）。</summary>
    [Serializable]
    public readonly struct FixQuaternion : IEquatable<FixQuaternion>
    {
        public readonly Fix64 X;
        public readonly Fix64 Y;
        public readonly Fix64 Z;
        public readonly Fix64 W;

        public FixQuaternion(Fix64 x, Fix64 y, Fix64 z, Fix64 w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }

        public static FixQuaternion Identity => new FixQuaternion(Fix64.Zero, Fix64.Zero, Fix64.Zero, Fix64.One);

        /// <summary>由绕单位轴 axis 旋转 angle 弧度（右手）构造；axis 自动归一化，零轴返回 Identity。</summary>
        public static FixQuaternion FromAxisAngle(FixVector3 axis, Fix64 angleRadians)
        {
            var n = axis.Normalized;
            if (n.SqrMagnitude.Raw == 0) return Identity;
            var half = angleRadians * Fix64.FromRaw(Fix64.HalfRaw); // angle / 2
            FixedMath.SinCos(half, out var sin, out var cos);
            return new FixQuaternion(n.X * sin, n.Y * sin, n.Z * sin, cos);
        }

        /// <summary>单位四元数 by 欧拉角（弧度，先绕 X 再 Y 再 Z；q = qz * qy * qx）。</summary>
        public static FixQuaternion FromEuler(Fix64 xRad, Fix64 yRad, Fix64 zRad)
        {
            var half = Fix64.FromRaw(Fix64.HalfRaw);
            FixedMath.SinCos(xRad * half, out var sx, out var cx);
            FixedMath.SinCos(yRad * half, out var sy, out var cy);
            FixedMath.SinCos(zRad * half, out var sz, out var cz);
            var qx = new FixQuaternion(sx, Fix64.Zero, Fix64.Zero, cx);
            var qy = new FixQuaternion(Fix64.Zero, sy, Fix64.Zero, cy);
            var qz = new FixQuaternion(Fix64.Zero, Fix64.Zero, sz, cz);
            return qz * qy * qx;
        }

        public Fix64 SqrMagnitude => X * X + Y * Y + Z * Z + W * W;

        public Fix64 Magnitude => FixedMath.Sqrt(SqrMagnitude);

        public FixQuaternion Conjugate => new FixQuaternion(-X, -Y, -Z, W);

        public FixQuaternion Normalized
        {
            get
            {
                var len = Magnitude;
                if (len.Raw == 0) return Identity;
                return new FixQuaternion(X / len, Y / len, Z / len, W / len);
            }
        }

        public static FixQuaternion Normalize(FixQuaternion q) => q.Normalized;

        public static FixQuaternion Inverse(FixQuaternion q)
        {
            var norm = q.SqrMagnitude;
            if (norm.Raw == 0) return Identity;
            return new FixQuaternion(-q.X / norm, -q.Y / norm, -q.Z / norm, q.W / norm);
        }

        public static Fix64 Dot(FixQuaternion a, FixQuaternion b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

        public static FixQuaternion operator *(FixQuaternion a, FixQuaternion b)
        {
            return new FixQuaternion(
                a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
                a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
                a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
                a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
        }

        /// <summary>用四元数旋转向量（调用方需保证 q 为单位四元数；非单位四元数结果不准确）。</summary>
        public static FixVector3 Rotate(FixQuaternion q, FixVector3 v)
        {
            var x = q.X;
            var y = q.Y;
            var z = q.Z;
            var w = q.W;
            // t = 2 * cross(q.xyz, v)
            var tx = (y * v.Z - z * v.Y) * Fix64.FromInt(2);
            var ty = (z * v.X - x * v.Z) * Fix64.FromInt(2);
            var tz = (x * v.Y - y * v.X) * Fix64.FromInt(2);
            // v' = v + w * t + cross(q.xyz, t)
            return new FixVector3(
                v.X + w * tx + (y * tz - z * ty),
                v.Y + w * ty + (z * tx - x * tz),
                v.Z + w * tz + (x * ty - y * tx));
        }

        public FixVector3 Rotate(FixVector3 v) => Rotate(this, v);

        public static FixQuaternion Lerp(FixQuaternion a, FixQuaternion b, Fix64 t)
        {
            var clamped = FixedMath.Clamp01(t);
            var bx = b.X;
            var by = b.Y;
            var bz = b.Z;
            var bw = b.W;
            if (Dot(a, b).Raw < 0)
            {
                bx = -bx;
                by = -by;
                bz = -bz;
                bw = -bw;
            }

            return new FixQuaternion(
                a.X + (bx - a.X) * clamped,
                a.Y + (by - a.Y) * clamped,
                a.Z + (bz - a.Z) * clamped,
                a.W + (bw - a.W) * clamped).Normalized;
        }

        public static bool operator ==(FixQuaternion a, FixQuaternion b) =>
            a.X.Raw == b.X.Raw && a.Y.Raw == b.Y.Raw && a.Z.Raw == b.Z.Raw && a.W.Raw == b.W.Raw;

        public static bool operator !=(FixQuaternion a, FixQuaternion b) => !(a == b);

        public bool Equals(FixQuaternion other) =>
            X.Raw == other.X.Raw && Y.Raw == other.Y.Raw && Z.Raw == other.Z.Raw && W.Raw == other.W.Raw;

        public override bool Equals(object? obj) => obj is FixQuaternion other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                var h = X.Raw.GetHashCode() * 397 ^ Y.Raw.GetHashCode();
                h = h * 397 ^ Z.Raw.GetHashCode();
                return h * 397 ^ W.Raw.GetHashCode();
            }
        }

        public override string ToString() =>
            "(" + X.ToString() + ", " + Y.ToString() + ", " + Z.ToString() + ", " + W.ToString() + ")";
    }
}
