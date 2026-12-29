using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Big-endian binary stream writer matching cwlib's MemoryOutputStream,
    /// supporting CompressionFlags (ULEB128 integers, packed int vectors, and
    /// bitmask-compressed 4x4 matrices).
    /// </summary>
    public sealed class LbpBinaryWriter
    {
        private readonly MemoryStream _ms;
        private readonly byte _compressionFlags;

        public byte CompressionFlags => _compressionFlags;
        public bool CompressedIntegers => (_compressionFlags & LbpResourceContainer.CompressionIntegers) != 0;
        public bool CompressedVectors => (_compressionFlags & LbpResourceContainer.CompressionVectors) != 0;
        public bool CompressedMatrices => (_compressionFlags & LbpResourceContainer.CompressionMatrices) != 0;
        public int Position => (int)_ms.Position;

        public LbpBinaryWriter(byte compressionFlags, int initialCapacity = 4096)
        {
            _compressionFlags = compressionFlags;
            _ms = new MemoryStream(initialCapacity);
        }

        public byte[] ToArray() => _ms.ToArray();

        public void WriteByte(byte value) => _ms.WriteByte(value);
        public void WriteBool(bool value) => _ms.WriteByte(value ? (byte)1 : (byte)0);

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > 0) _ms.Write(bytes);
        }

        public void WriteZeros(int count)
        {
            if (count <= 0) return;
            Span<byte> buf = stackalloc byte[Math.Min(count, 64)];
            buf.Clear();
            while (count > 0)
            {
                int chunk = Math.Min(count, buf.Length);
                _ms.Write(buf[..chunk]);
                count -= chunk;
            }
        }

        public void WriteByteArray(ReadOnlySpan<byte> bytes)
        {
            WriteI32(bytes.Length);
            WriteBytes(bytes);
        }

        public void WriteI16(short value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(buf, value);
            _ms.Write(buf);
        }

        public void WriteU16(ushort value) => WriteI16(unchecked((short)value));

        public void WriteI32(int value, bool force32 = false)
        {
            if (force32 || !CompressedIntegers)
            {
                Span<byte> buf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(buf, value);
                _ms.Write(buf);
                return;
            }
            WriteUleb128(unchecked((uint)value));
        }

        public void WriteU32(uint value, bool force32 = false) =>
            WriteI32(unchecked((int)value), force32);

        public void WriteS32(int value)
        {
            if (!CompressedIntegers)
            {
                WriteI32(value, force32: true);
                return;
            }
            // cwlib: ((value & 0x7fffffff) << 1) ^ (value >> 31)
            uint zigzag = (uint)((value & 0x7FFFFFFF) << 1) ^ unchecked((uint)(value >> 31));
            WriteUleb128(zigzag);
        }

        public void WriteS64(long value, bool force64 = false)
        {
            if (force64 || !CompressedIntegers)
            {
                Span<byte> buf = stackalloc byte[8];
                BinaryPrimitives.WriteInt64BigEndian(buf, value);
                _ms.Write(buf);
                return;
            }
            // cwlib: (value << 1) ^ (value >> 63)
            ulong zigzag = unchecked((ulong)((value << 1) ^ (value >> 63)));
            WriteUleb128(zigzag);
        }

        public void WriteUleb128(ulong value)
        {
            do
            {
                byte b = (byte)(value & 0x7F);
                value >>= 7;
                if (value != 0) b |= 0x80;
                _ms.WriteByte(b);
            } while (value != 0);
        }

        public void WriteF32(float value) => WriteI32(BitConverter.SingleToInt32Bits(value), force32: true);

        public void WriteV4(float x, float y, float z, float w)
        {
            WriteF32(x);
            WriteF32(y);
            WriteF32(z);
            WriteF32(w);
        }

        public void WriteRawM44(ReadOnlySpan<float> m)
        {
            if (m.Length != 16) throw new ArgumentException("Matrix4x4 requires 16 floats.", nameof(m));
            if (CompressedMatrices)
            {
                ReadOnlySpan<float> identity =
                [
                    1, 0, 0, 0,
                    0, 1, 0, 0,
                    0, 0, 1, 0,
                    0, 0, 0, 1
                ];
                ushort flags = 0;
                for (int i = 0; i < 16; i++)
                {
                    if (BitConverter.SingleToInt32Bits(m[i]) != BitConverter.SingleToInt32Bits(identity[i]))
                        flags |= (ushort)(1 << i);
                }
                WriteU16(flags);
                for (int i = 0; i < 16; i++)
                {
                    if ((flags & (1 << i)) != 0)
                        WriteF32(m[i]);
                }
            }
            else
            {
                for (int i = 0; i < 16; i++)
                    WriteF32(m[i]);
            }
        }

        public void WriteFixedString(string? value, int byteCount)
        {
            byte[] buf = new byte[byteCount];
            if (!string.IsNullOrEmpty(value))
            {
                int copied = Encoding.ASCII.GetBytes(value, buf);
                if (copied < byteCount) buf[copied] = 0;
            }
            _ms.Write(buf);
        }

        public void WriteString(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                WriteS32(0);
                return;
            }
            byte[] bytes = Encoding.ASCII.GetBytes(value);
            WriteS32(bytes.Length);
            _ms.Write(bytes);
        }

        public void WriteWstr(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                WriteS32(0);
                return;
            }
            byte[] bytes = Encoding.BigEndianUnicode.GetBytes(value);
            WriteS32(value.Length);
            _ms.Write(bytes);
        }

        public void WriteIntVector(int[]? values, bool signed = false)
        {
            if (!CompressedVectors)
            {
                int len = values?.Length ?? 0;
                WriteI32(len);
                for (int i = 0; i < len; i++)
                {
                    if (signed) WriteS32(values![i]);
                    else WriteI32(values![i]);
                }
                return;
            }

            if (values == null || values.Length == 0)
            {
                WriteI32(0);
                return;
            }

            uint[] vec = new uint[values.Length];
            uint max = 0;
            for (int i = 0; i < values.Length; i++)
            {
                uint v = signed
                    ? unchecked((uint)((values[i] & 0x7FFFFFFF) << 1) ^ unchecked((uint)(values[i] >> 31)))
                    : unchecked((uint)values[i]);
                vec[i] = v;
                if (v > max) max = v;
            }

            WriteI32(vec.Length);
            if (max == 0)
            {
                WriteByte(0);
                return;
            }

            int bytes = 0;
            uint tmp = max;
            while (tmp != 0)
            {
                bytes++;
                tmp >>= 8;
            }

            WriteByte((byte)bytes);
            for (int b = 0; b < bytes; b++)
            {
                int shift = b * 8;
                for (int j = 0; j < vec.Length; j++)
                    _ms.WriteByte((byte)((vec[j] >> shift) & 0xFF));
            }
        }

        public void WriteResourceDescriptor(LbpResourceRef? resource, int version, bool isDescriptor = false, int resourceFlags = 0)
        {
            if (version > 0x22e && !isDescriptor)
                WriteI32(resourceFlags);

            if (!resource.HasValue || (!resource.Value.IsGuid && !resource.Value.IsSha1))
            {
                WriteByte(0);
                return;
            }

            var r = resource.Value;
            byte hashBit = (version < 0x191 && !isDescriptor) ? (byte)2 : (byte)1;
            byte guidBit = (version < 0x191 && !isDescriptor) ? (byte)1 : (byte)2;
            byte flags = 0;
            if (r.IsSha1) flags |= hashBit;
            if (r.Guid != 0) flags |= guidBit;

            WriteByte(flags);
            if ((flags & guidBit) != 0)
                WriteU32(r.Guid);
            if ((flags & hashBit) != 0)
                WriteBytes(Convert.FromHexString(r.Sha1Hex));
        }
    }
}
