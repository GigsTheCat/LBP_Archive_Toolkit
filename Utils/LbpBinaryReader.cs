using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Big-endian read-only binary stream reader matching cwlib's MemoryInputStream,
    /// supporting CompressionFlags (ULEB128 integers and bitmask-compressed 4x4 matrices).
    /// </summary>
    public sealed class LbpBinaryReader
    {
        private readonly byte[] _buffer;
        private readonly int _length;
        private readonly byte _compressionFlags;

        public int Position { get; set; }
        public int Length => _length;
        public int Remaining => Math.Max(0, _length - Position);
        public bool CompressedIntegers => (_compressionFlags & LbpResourceContainer.CompressionIntegers) != 0;
        public bool CompressedMatrices => (_compressionFlags & LbpResourceContainer.CompressionMatrices) != 0;

        public LbpBinaryReader(byte[] buffer, byte compressionFlags)
        {
            _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
            _length = buffer.Length;
            _compressionFlags = compressionFlags;
        }

        public bool CanRead(int byteCount) => byteCount >= 0 && Position + byteCount <= _length;

        public byte ReadByte()
        {
            if (Position >= _length) throw new EndOfStreamException();
            return _buffer[Position++];
        }

        public bool ReadBool() => ReadByte() != 0;

        public byte[] ReadBytes(int count)
        {
            if (count < 0 || !CanRead(count)) throw new EndOfStreamException();
            if (count == 0) return [];
            var result = new byte[count];
            Buffer.BlockCopy(_buffer, Position, result, 0, count);
            Position += count;
            return result;
        }

        public byte[] ReadByteArray()
        {
            int len = ReadI32();
            if (len < 0 || !CanRead(len)) throw new InvalidDataException($"Invalid byte array length: {len}");
            return ReadBytes(len);
        }

        public short ReadI16()
        {
            if (!CanRead(2)) throw new EndOfStreamException();
            short v = BinaryPrimitives.ReadInt16BigEndian(_buffer.AsSpan(Position, 2));
            Position += 2;
            return v;
        }

        public ushort ReadU16() => unchecked((ushort)ReadI16());

        public int ReadU24()
        {
            if (!CanRead(3)) throw new EndOfStreamException();
            int v = (_buffer[Position] << 16) | (_buffer[Position + 1] << 8) | _buffer[Position + 2];
            Position += 3;
            return v;
        }

        public int ReadI32(bool force32 = false)
        {
            if (force32 || !CompressedIntegers)
            {
                if (!CanRead(4)) throw new EndOfStreamException();
                int v = BinaryPrimitives.ReadInt32BigEndian(_buffer.AsSpan(Position, 4));
                Position += 4;
                return v;
            }
            return unchecked((int)(ReadUleb128() & 0xFFFFFFFFUL));
        }

        public int ReadS32()
        {
            if (!CompressedIntegers) return ReadI32(true);
            uint v = unchecked((uint)ReadUleb128());
            return (int)((v >> 1) ^ (uint)-(int)(v & 1));
        }

        public uint ReadU32(bool force32 = false) => unchecked((uint)ReadI32(force32));

        public bool ReadIntBool() => ReadI32() != 0;

        public ulong ReadUleb128()
        {
            ulong result = 0;
            int shift = 0;
            while (true)
            {
                byte b = ReadByte();
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
                if (shift > 63) throw new InvalidDataException("ULEB128 overflow.");
            }
        }

        public float ReadF32() => BitConverter.Int32BitsToSingle(ReadI32(true));

        public float ReadF16()
        {
            ushort half = ReadU16();
            return (float)BitConverter.UInt16BitsToHalf(half);
        }

        public string ReadFixedString(int byteCount)
        {
            if (byteCount <= 0) return string.Empty;
            byte[] raw = ReadBytes(byteCount);
            int nullIdx = Array.IndexOf(raw, (byte)0);
            int len = nullIdx >= 0 ? nullIdx : raw.Length;
            return Encoding.ASCII.GetString(raw, 0, len);
        }

        public string ReadString()
        {
            int len = ReadS32();
            if (len < 0 || !CanRead(len)) throw new InvalidDataException($"Invalid string length: {len}");
            return len == 0 ? string.Empty : ReadFixedString(len);
        }

        public float[] ReadFloatArray()
        {
            int count = ReadI32();
            if (count < 0 || (long)count * 4 > Remaining) throw new InvalidDataException($"Invalid float array length: {count}");
            var arr = new float[count];
            for (int i = 0; i < count; i++) arr[i] = ReadF32();
            return arr;
        }

        public short[] ReadShortArray()
        {
            int count = ReadI32();
            if (count < 0 || (long)count * 2 > Remaining) throw new InvalidDataException($"Invalid short array length: {count}");
            var arr = new short[count];
            for (int i = 0; i < count; i++) arr[i] = ReadI16();
            return arr;
        }

        public Vector3D ReadV4()
        {
            float x = ReadF32();
            float y = ReadF32();
            float z = ReadF32();
            _ = ReadF32(); // w
            return new Vector3D(x, y, z);
        }

        public Matrix3D ReadM44()
        {
            Span<float> m =
            [
                1, 0, 0, 0,
                0, 1, 0, 0,
                0, 0, 1, 0,
                0, 0, 0, 1
            ];

            int flags = 0xFFFF;
            if (CompressedMatrices)
                flags = ReadU16();

            for (int i = 0; i < 16; i++)
            {
                if ((flags & (1 << i)) != 0)
                    m[i] = ReadF32();
            }

            // Column-major JOML Matrix4f maps directly to row-vector WPF Matrix3D (m12..m14 -> OffsetX..Z).
            return new Matrix3D(
                m[0], m[1], m[2], m[3],
                m[4], m[5], m[6], m[7],
                m[8], m[9], m[10], m[11],
                m[12], m[13], m[14], m[15]);
        }

        public LbpResourceRef? ReadResourceDescriptor(int version, int resourceTypeId, bool isDescriptor = false, bool isClassPointer = true)
        {
            byte hashBit = (version < 0x191 && isClassPointer) ? (byte)2 : (byte)1;
            byte guidBit = (version < 0x191 && isClassPointer) ? (byte)1 : (byte)2;

            if (version > 0x22e && !isDescriptor)
                _ = ReadI32(); // resource flags

            byte ghFlag = ReadByte();
            if (ghFlag == 0) return null;

            uint guid = 0;
            string sha1 = string.Empty;

            if ((ghFlag & guidBit) != 0)
                guid = ReadU32();
            if ((ghFlag & hashBit) != 0)
                sha1 = Convert.ToHexStringLower(ReadBytes(20));

            if (guid == 0 && string.IsNullOrEmpty(sha1))
                return null;

            return new LbpResourceRef(guid, sha1, resourceTypeId);
        }

        /// <summary>
        /// Unpacks a 24-bit LBP vertex normal (matches cwlib Bytes.unpackNormal24).
        /// </summary>
        public static Vector3D UnpackNormal24(int normal)
        {
            double x = normal & 0x7FF;
            x = (normal & 0x800) != 0 ? -(0x800 - x) / 0x7FF : x / 0x7FF;

            double y = (normal >> 12) & 0x3FF;
            y = ((normal >> 12) & 0x400) != 0 ? -(0x400 - y) / 0x3FF : y / 0x3FF;

            double zSq = Math.Max(0.0, 1.0 - (x * x + y * y));
            double zSign = ((normal >> 23) & 1) != 0 ? -1.0 : 1.0;
            double z = zSign * Math.Sqrt(zSq);

            var v = new Vector3D(x, y, z);
            if (v.LengthSquared > 1e-12) v.Normalize();
            return v;
        }
    }
}
