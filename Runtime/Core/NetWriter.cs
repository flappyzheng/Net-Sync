#nullable enable
using System;
using System.Text;

namespace NetSync
{
    /// <summary>小端字节写入器。跨 Unity Mono / .NET 10 手写编解码，不依赖 BitConverter 字节序差异。</summary>
    public sealed class NetWriter
    {
        private byte[] _buffer;
        private int _length;

        public NetWriter(int capacity = 256)
        {
            _buffer = new byte[Math.Max(16, capacity)];
        }

        public int Length => _length;

        public void Reset()
        {
            _length = 0;
        }

        private void Ensure(int extra)
        {
            var required = _length + extra;
            if (required <= _buffer.Length) return;
            var next = _buffer.Length;
            while (next < required) next <<= 1;
            Array.Resize(ref _buffer, next);
        }

        public void WriteByte(byte value)
        {
            Ensure(1);
            _buffer[_length++] = value;
        }

        public void WriteBool(bool value)
        {
            WriteByte(value ? (byte)1 : (byte)0);
        }

        public void WriteSByte(sbyte value)
        {
            WriteByte((byte)value);
        }

        public void WriteShort(short value)
        {
            Ensure(2);
            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
        }

        public void WriteUShort(ushort value)
        {
            Ensure(2);
            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
        }

        public void WriteInt(int value)
        {
            Ensure(4);
            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
            _buffer[_length++] = (byte)(value >> 16);
            _buffer[_length++] = (byte)(value >> 24);
        }

        public void WriteUInt(uint value)
        {
            Ensure(4);
            _buffer[_length++] = (byte)value;
            _buffer[_length++] = (byte)(value >> 8);
            _buffer[_length++] = (byte)(value >> 16);
            _buffer[_length++] = (byte)(value >> 24);
        }

        public void WriteLong(long value)
        {
            Ensure(8);
            for (var i = 0; i < 8; i++)
            {
                _buffer[_length++] = (byte)(value >> (i * 8));
            }
        }

        public void WriteULong(ulong value)
        {
            Ensure(8);
            for (var i = 0; i < 8; i++)
            {
                _buffer[_length++] = (byte)(value >> (i * 8));
            }
        }

        public void WriteFloat(float value)
        {
            WriteInt(BitConverter.SingleToInt32Bits(value));
        }

        public void WriteDouble(double value)
        {
            WriteLong(BitConverter.DoubleToInt64Bits(value));
        }

        public void WriteString(string? value)
        {
            if (value == null)
            {
                WriteInt(-1);
                return;
            }

            if (value.Length == 0)
            {
                WriteInt(0);
                return;
            }

            // 零分配写入：先算 UTF8 字节数，直接编码到内部缓冲
            var byteCount = Encoding.UTF8.GetByteCount(value);
            WriteInt(byteCount);
            Ensure(byteCount);
            _length += Encoding.UTF8.GetBytes(value, 0, value.Length, _buffer, _length);
        }

        public void WriteBytes(byte[]? bytes)
        {
            if (bytes == null)
            {
                WriteInt(-1);
                return;
            }

            WriteInt(bytes.Length);
            WriteBytes(bytes, 0, bytes.Length);
        }

        public void WriteBytes(ArraySegment<byte> bytes)
        {
            WriteInt(bytes.Count);
            if (bytes.Count > 0) WriteBytes(bytes.Array!, bytes.Offset, bytes.Count);
        }

        public void WriteBytes(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            Ensure(count);
            Buffer.BlockCopy(buffer, offset, _buffer, _length, count);
            _length += count;
        }

        public byte[] ToArray()
        {
            var result = new byte[_length];
            if (_length > 0) Buffer.BlockCopy(_buffer, 0, result, 0, _length);
            return result;
        }

        public ArraySegment<byte> ToArraySegment()
        {
            return new ArraySegment<byte>(_buffer, 0, _length);
        }
    }
}
