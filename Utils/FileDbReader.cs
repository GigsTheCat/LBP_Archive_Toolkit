using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Compact, allocation-free 20-byte SHA-1 digest value type for indexing
    /// LBP FileDB (.map) and FileArchive (.farc) entries.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct Sha1Digest : IEquatable<Sha1Digest>
    {
        private readonly ulong _part0;
        private readonly ulong _part1;
        private readonly uint _part2;

        public Sha1Digest(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 20)
                throw new ArgumentException("SHA-1 digest requires 20 bytes.", nameof(bytes));

            _part0 = BinaryPrimitives.ReadUInt64LittleEndian(bytes[..8]);
            _part1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8, 8));
            _part2 = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
        }

        public bool IsZero => _part0 == 0 && _part1 == 0 && _part2 == 0;

        public bool Equals(Sha1Digest other) =>
            _part0 == other._part0 && _part1 == other._part1 && _part2 == other._part2;

        public override bool Equals(object? obj) => obj is Sha1Digest other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_part0, _part1, _part2);

        public static bool operator ==(Sha1Digest left, Sha1Digest right) => left.Equals(right);
        public static bool operator !=(Sha1Digest left, Sha1Digest right) => !left.Equals(right);

        public override string ToString()
        {
            Span<byte> buf = stackalloc byte[20];
            BinaryPrimitives.WriteUInt64LittleEndian(buf[..8], _part0);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.Slice(8, 8), _part1);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(16, 4), _part2);
            return Convert.ToHexStringLower(buf);
        }
    }

    /// <summary>
    /// Minimal reader for LittleBigPlanet FileDB (.map) files (e.g. blurayguids.map, brg_patch.map),
    /// rewritten in pure C# based on the binary layout documented by cwlib's FileDB.
    /// Maps 32-bit GUIDs to their corresponding 20-byte SHA-1 hashes.
    /// </summary>
    public sealed class FileDbReader
    {
        // Sanity cap to reject corrupt/crafted .map headers before allocating dictionaries.
        private const int MaxEntryCount = 5_000_000;
        private const int MaxPathLength = 4096;

        public int Revision { get; }
        public bool IsLbp3 { get; }
        public Dictionary<uint, Sha1Digest> GuidToSha1 { get; }

        private FileDbReader(int revision, bool isLbp3, Dictionary<uint, Sha1Digest> guidToSha1)
        {
            Revision = revision;
            IsLbp3 = isLbp3;
            GuidToSha1 = guidToSha1;
        }

        /// <summary>
        /// Reads a .map file from disk using FileShare.ReadWrite so it remains safe if RPCS3 is open.
        /// Returns null if the file is missing, truncated, or malformed.
        /// </summary>
        public static FileDbReader? TryLoadFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return TryLoad(fs);
            }
            catch (Exception ex)
            {
                LogManager.Log($"FileDbReader.TryLoadFromFile ({path})", ex);
                return null;
            }
        }

        /// <summary>
        /// Parses a .map database from a readable stream.
        /// Format (big-endian):
        ///   int32  revision
        ///   int32  entryCount
        ///   For each entry:
        ///     LBP3 (revision >> 16 >= 0x148): int16 pathLen, byte[pathLen] path, uint32 timestamp
        ///     LBP1/2:                         int32 pathLen, byte[pathLen] path, int64  timestamp
        ///     uint32 size
        ///     byte[20] sha1
        ///     uint32 guid  (0 = null)
        /// </summary>
        public static FileDbReader? TryLoad(Stream stream)
        {
            if (stream == null || !stream.CanRead)
                return null;

            try
            {
                using var buffered = new BufferedStream(stream, 65536);
                Span<byte> header = stackalloc byte[8];
                if (!ReadExactOrFalse(buffered, header))
                    return null;

                int revision = BinaryPrimitives.ReadInt32BigEndian(header[..4]);
                int count = BinaryPrimitives.ReadInt32BigEndian(header.Slice(4, 4));

                if (count < 0 || count > MaxEntryCount)
                    return null;

                bool isLbp3 = (revision >> 16) >= 0x148;
                // Fixed tail after path: timestamp (4 or 8) + size (4) + sha1 (20) + guid (4).
                int fixedTailSize = (isLbp3 ? 4 : 8) + 4 + 20 + 4;
                int lengthPrefixSize = isLbp3 ? 2 : 4;

                // Validate minimum possible size using the buffered stream's logical position
                // (reading the header may have filled the internal buffer and advanced the underlying stream).
                if (buffered.CanSeek)
                {
                    long remaining = buffered.Length - buffered.Position;
                    long minEntryBytes = lengthPrefixSize + fixedTailSize;
                    if (count * minEntryBytes > remaining)
                        return null;
                }

                var lookup = new Dictionary<uint, Sha1Digest>(Math.Min(count, 500_000));
                Span<byte> lenBuf = stackalloc byte[4];
                Span<byte> tailBuf = stackalloc byte[36]; // Max fixedTailSize = 8 + 4 + 20 + 4 = 36
                Span<byte> skipBuf = stackalloc byte[256];

                for (int i = 0; i < count; i++)
                {
                    if (!ReadExactOrFalse(buffered, lenBuf[..lengthPrefixSize]))
                        return null;

                    int pathLen = isLbp3
                        ? BinaryPrimitives.ReadInt16BigEndian(lenBuf[..2])
                        : BinaryPrimitives.ReadInt32BigEndian(lenBuf);

                    if (pathLen < 0 || pathLen > MaxPathLength)
                        return null;

                    // We only need GUID -> SHA-1 for icon/asset lookup, so skip the path bytes
                    // directly without allocating a string for each of the 100k+ entries.
                    if (!SkipExact(buffered, pathLen, skipBuf))
                        return null;

                    Span<byte> tail = tailBuf[..fixedTailSize];
                    if (!ReadExactOrFalse(buffered, tail))
                        return null;

                    int sha1Offset = (isLbp3 ? 4 : 8) + 4;
                    int guidOffset = sha1Offset + 20;

                    uint guid = BinaryPrimitives.ReadUInt32BigEndian(tail.Slice(guidOffset, 4));
                    if (guid == 0)
                        continue;

                    // Match cwlib's FileDB behavior: keep the first entry when a GUID is duplicated.
                    if (!lookup.ContainsKey(guid))
                    {
                        var sha1 = new Sha1Digest(tail.Slice(sha1Offset, 20));
                        lookup[guid] = sha1;
                    }
                }

                return new FileDbReader(revision, isLbp3, lookup);
            }
            catch (Exception ex)
            {
                LogManager.Log("FileDbReader.TryLoad", ex);
                return null;
            }
        }

        private static bool ReadExactOrFalse(Stream stream, Span<byte> buffer)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(totalRead));
                if (read == 0) return false;
                totalRead += read;
            }
            return true;
        }

        private static bool SkipExact(Stream stream, int count, Span<byte> scratch)
        {
            int remaining = count;
            while (remaining > 0)
            {
                int toRead = Math.Min(remaining, scratch.Length);
                if (!ReadExactOrFalse(stream, scratch[..toRead]))
                    return false;
                remaining -= toRead;
            }
            return true;
        }
    }
}
