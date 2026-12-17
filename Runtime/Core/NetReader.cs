#nullable enable
using System;
using System.Text;

namespace NetSync
{
    /// <summary>小端字节读取器，与 <see cref="NetWriter"/> 配对。</summary>
    public sealed class NetReader
    {
        private readonly byte[] _buffer;
        private readonly int _end;
        private int _position;

        public NetReader(byte[] buffer) : this(buffer, 0, buffer.Length)
        {
        }

        public NetReader(byte[] buffer, int offset, int count)
        {
            _buffer = buffer;
            _position = offset;
            _end = offset + count;
        }

        public int Position => _position;

        public int Remaining => _end - _position;

        /// <summary>底层缓冲（与 Position/长度配合可做零拷贝子视图）。</summary>
        internal byte[] RawBuffer => _buffer;

        public void Skip(int count)
        {
            Require(count);
            _position += count;
        }

        private void Require(int count)
        {
            if (count < 0 || _position + count > _end)
            {
                throw new InvalidOperationException($"NetReader overflow: need {count}, remaining {Remaining}");
            }
        }

        public byte ReadByte()
        {
            Require(1);
            return _buffer[_position++];
        }

        public bool ReadBool()
        {
            return ReadByte() != 0;
        }

        public sbyte ReadSByte()
        {
            return (sbyte)ReadByte();
        }

        public short ReadShort()
        {
            Require(2);
            var value = (short)(_buffer[_position] | (_buffer[_position + 1] << 8));
            _position += 2;
            return value;
        }

        public ushort ReadUShort()
        {
            Require(2);
            var value = (ushort)(_buffer[_position] | (_buffer[_position + 1] << 8));
            _position += 2;
            return value;
        }

        public int ReadInt()
        {
            Require(4);
            var value = _buffer[_position]
                        | (_buffer[_position + 1] << 8)
                        | (_buffer[_position + 2] << 16)
                        | (_buffer[_position + 3] << 24);
            _position += 4;
            return value;
        }

        public uint ReadUInt()
        {
            return (uint)ReadInt();
        }

        public long ReadLong()
        {
            Require(8);
            long value = 0;
            for (var i = 0; i < 8; i++)
            {
                value |= (long)_buffer[_position + i] << (i * 8);
            }

            _position += 8;
            return value;
        }

        public ulong ReadULong()
        {
            return (ulong)ReadLong();
        }

        public float ReadFloat()
        {
            return BitConverter.Int32BitsToSingle(ReadInt());
        }

        public double ReadDouble()
        {
            return BitConverter.Int64BitsToDouble(ReadLong());
        }

        public string? ReadString()
        {
            var length = ReadInt();
            if (length < 0) return null;
            if (length == 0) return string.Empty;
            Require(length);
            var value = Encoding.UTF8.GetString(_buffer, _position, length);
            _position += length;
            return value;
        }

        public byte[]? ReadBytes()
        {
            var length = ReadInt();
            if (length < 0) return null;
            return ReadRawBytes(length);
        }

        public byte[] ReadRawBytes(int count)
        {
            Require(count);
            var result = new byte[count];
            if (count > 0) Buffer.BlockCopy(_buffer, _position, result, 0, count);
            _position += count;
            return result;
        }
    }
}
