using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace LbpArchiveToolkit.Utils
{
    public static class Far4Archive
    {
        // Shared FAR4/FAR5 archive layout metadata detected from the chunk file names in a
        // backup directory. ReadSaveArchive and ReadSltbOnly use this so their platform
        // detection cannot drift between the two readers.
        private sealed class ArchiveLayout
        {
            public string[] ChunkPaths = Array.Empty<string>();
            public bool IsPs4;
        }

        private static ArchiveLayout DetectArchiveLayout(string bkpDir)
        {
            bool isPs4 = File.Exists(Path.Combine(bkpDir, "L0")) || File.Exists(Path.Combine(bkpDir, "sce_sys", "param.sfo"));
            var paths = new List<string>();
            for (int i = 0; ; i++)
            {
                string path = Path.Combine(bkpDir, isPs4 ? $"L{i}" : i.ToString());
                if (!File.Exists(path)) break;
                paths.Add(path);
            }
            return new ArchiveLayout { ChunkPaths = paths.ToArray(), IsPs4 = isPs4 };
        }

        // Validates the FAR4/FAR5 footer located at the end of a save archive.
        // archiveTail holds the last 12 bytes of the archive; totalLength is the full
        // archive size. Returns (isVita, rawEntryCount, rawFragments) or throws InvalidDataException.
        private static (bool isVita, uint rawEntryCount, uint rawFragments) ValidateSaveFooter(long totalLength, ReadOnlySpan<byte> archiveTail)
        {
            // Minimum non-Vita archive size: 132 saveKey + 20 HMAC-SHA1 MAC + 8 footer.
            if (totalLength < 160)
                throw new InvalidDataException($"Save archive is truncated or corrupted ({totalLength} bytes; expected at least 160 bytes).");

            uint magic = BinaryPrimitives.ReadUInt32BigEndian(archiveTail[^4..]);
            if (magic != 0x46415234 && magic != 0x46415235)
                throw new InvalidDataException("Invalid save archive header/footer magic (expected FAR4 or FAR5).");
            bool isVita = magic == 0x46415235;

            // Minimum Vita archive size: 140 saveKey + 20 MAC + 12 footer.
            if (isVita && totalLength < 172)
                throw new InvalidDataException($"Vita save archive is truncated or corrupted ({totalLength} bytes; expected at least 172 bytes).");

            uint rawEntryCount = BinaryPrimitives.ReadUInt32BigEndian(archiveTail[^8..^4]);
            uint rawFragments = 0;
            if (isVita)
                rawFragments = BinaryPrimitives.ReadUInt32LittleEndian(archiveTail[^12..^8]);

            return (isVita, rawEntryCount, rawFragments);
        }

        // Computes long-armed archive region offsets from the validated footer values.
        // All offsets computed with long arithmetic so crafted/corrupted values cannot wrap around in int.
        // (Maximum rawFragments * 4 is ~16 GiB and rawEntryCount * 0x1c is ~78 GiB, both
        // far below long.MaxValue, so these products cannot overflow in 64 bits.)
        private static (bool isVita, long saveKeyOffset, long fatOffset, long hashOffset) ComputeArchiveOffsets(long totalLength, bool isVita, uint rawEntryCount, uint rawFragments)
        {
            long footerSize = isVita ? 12L : 8L;
            long saveKeySize = isVita ? (140L + 4L * rawFragments) : 132L;
            long fatOffset = totalLength - footerSize - 20L - (rawEntryCount * 0x1cL);
            long saveKeyOffset = fatOffset - saveKeySize;
            long hashOffset = (isVita ? 0x50L : 0x48L) + (saveKeySize - (isVita ? 140L : 132L));
            return (isVita, saveKeyOffset, fatOffset, hashOffset);
        }

        // Shared bounds check so ReadSaveArchive and ReadSltbOnly cannot drift on validation rules.
        private static void ValidateArchiveOffsets(long totalLength, bool isVita, long saveKeyOffset, long fatOffset, long hashOffset, uint rawEntryCount)
        {
            long footerSize = isVita ? 12L : 8L;
            if (rawEntryCount > int.MaxValue
                || saveKeyOffset < 0 || saveKeyOffset + hashOffset + 20L > fatOffset
                || fatOffset < 0 || fatOffset > totalLength - footerSize - 20)
                throw new InvalidDataException("Save archive footer or FAT table is corrupted.");
        }

        public static (uint head, ushort branchId, ushort branchRev, byte[] sltHash, SortedDictionary<string, byte[]> hashes) ReadSaveArchive(string bkpDir, CancellationToken token = default)
        {
            var layout = DetectArchiveLayout(bkpDir);
            if (layout.ChunkPaths.Length == 0)
                throw new InvalidDataException("Backup directory does not contain a valid FAR4 save archive (missing chunk files).");

            using var msArchive = new MemoryStream();
            for (int i = 0; i < layout.ChunkPaths.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                byte[] chunk = File.ReadAllBytes(layout.ChunkPaths[i]);

                // The last chunk stores the archive magic unencrypted in its final 4 bytes,
                // so decrypt everything except those bytes.
                int xxteaEnd = chunk.Length;
                if (i == layout.ChunkPaths.Length - 1) xxteaEnd -= 4;

                Far4Crypto.XxteaDecrypt(chunk, xxteaEnd);

                msArchive.Write(chunk, 0, chunk.Length);
            }

            if (msArchive.Length == 0)
                throw new InvalidDataException("Backup directory does not contain a valid FAR4 save archive (missing chunk files).");

            if (!msArchive.TryGetBuffer(out ArraySegment<byte> bufferSegment))
            {
                bufferSegment = new ArraySegment<byte>(msArchive.ToArray());
            }
            byte[] buffer = bufferSegment.Array!;
            int bufferLength = bufferSegment.Count;

            var (isVita, rawEntryCount, rawFragments) = ValidateSaveFooter(bufferLength, new ReadOnlySpan<byte>(buffer, bufferSegment.Offset, bufferLength));
            var (_, saveKeyOffset, fatOffset, hashOffset) = ComputeArchiveOffsets(bufferLength, isVita, rawEntryCount, rawFragments);
            ValidateArchiveOffsets(bufferLength, isVita, saveKeyOffset, fatOffset, hashOffset, rawEntryCount);

            using var ms = new MemoryStream(buffer, bufferSegment.Offset, bufferLength, writable: false);
            using var br = new BinaryReader(ms);

            int entryCount = (int)rawEntryCount;
            int fatOffsetInt = (int)fatOffset;
            int saveKeyOffsetInt = (int)saveKeyOffset;

            ms.Position = saveKeyOffsetInt;
            
            bool isLittleEndianSaveKey = isVita;
            if (!isVita && buffer[bufferSegment.Offset + saveKeyOffsetInt + 0x8] != 0) {
                isLittleEndianSaveKey = true;
            }
            
            uint head = isLittleEndianSaveKey ? BinaryPrimitives.ReadUInt32LittleEndian(br.ReadBytes(4)) : BinaryPrimitives.ReadUInt32BigEndian(br.ReadBytes(4));
            
            ushort branchId = 0;
            ushort branchRev = 0;
            if (isLittleEndianSaveKey)
            {
                branchId = BinaryPrimitives.ReadUInt16LittleEndian(br.ReadBytes(2));
                branchRev = BinaryPrimitives.ReadUInt16LittleEndian(br.ReadBytes(2));
            }
            else
            {
                branchId = BinaryPrimitives.ReadUInt16BigEndian(br.ReadBytes(2));
                branchRev = BinaryPrimitives.ReadUInt16BigEndian(br.ReadBytes(2));
            }

            ms.Position = saveKeyOffsetInt + (int)hashOffset;
            byte[] sltHash = br.ReadBytes(20);

            ms.Position = fatOffsetInt;
            var hashes = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            Span<byte> hashBuf = stackalloc byte[20];
            Span<byte> uintBuf = stackalloc byte[4];

            for (int i = 0; i < entryCount; i++)
            {
                token.ThrowIfCancellationRequested();
                ms.ReadExactly(hashBuf);
                string hash = Convert.ToHexStringLower(hashBuf);
                
                ms.ReadExactly(uintBuf);
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(uintBuf);
                
                ms.ReadExactly(uintBuf);
                uint size = BinaryPrimitives.ReadUInt32BigEndian(uintBuf);

                // Cast to long before adding so overflowing offsets/sizes cannot wrap around uint addition.
                if ((long)offset + size > saveKeyOffsetInt) continue;

                byte[] data = new byte[size];
                Array.Copy(buffer, bufferSegment.Offset + (int)offset, data, 0, size);
                hashes[hash] = data;
            }

            return (head, branchId, branchRev, sltHash, hashes);
        }

        // Lazily reads and XXTEA-decrypts each chunk at most once per ReadSltbOnly call,
        // so only the chunks touched by the read ranges pay for decryption. Decrypted
        // payloads are cached by chunk index for the lifetime of the call.
        private sealed class LazyChunkReader
        {
            private readonly string[] _chunkPaths;
            private readonly long[] _startOffsets;
            private readonly int[] _lengths;
            private readonly byte[]?[] _decrypted;

            public LazyChunkReader(string[] chunkPaths, long[] startOffsets, int[] lengths)
            {
                _chunkPaths = chunkPaths;
                _startOffsets = startOffsets;
                _lengths = lengths;
                _decrypted = new byte[]?[chunkPaths.Length];
            }

            private ReadOnlySpan<byte> GetChunk(int index)
            {
                byte[]? cached = _decrypted[index];
                if (cached != null) return cached;

                byte[] chunk = File.ReadAllBytes(_chunkPaths[index]);
                int chunkLength = chunk.Length;

                // The last chunk stores the archive magic unencrypted in its final 4 bytes,
                // so decrypt everything except those bytes (same rule as ReadSaveArchive).
                bool isLast = index == _chunkPaths.Length - 1;
                int xxteaEnd = isLast ? chunkLength - 4 : chunkLength;
                Far4Crypto.XxteaDecrypt(chunk, xxteaEnd);

                _decrypted[index] = chunk;
                return chunk;
            }

            // Copies bytes [archiveOffset, archiveOffset + destination.Length) from the
            // (virtual) contiguous archive into destination, transparently spanning the
            // PS3 0x240000 chunk boundaries.
            public void Copy(long archiveOffset, Span<byte> destination)
            {
                long remaining = destination.Length;
                long cursor = archiveOffset;
                int written = 0;

                while (remaining > 0)
                {
                    int index = _startOffsets.Length - 1;
                    while (index > 0 && cursor < _startOffsets[index]) index--;

                    int relative = (int)(cursor - _startOffsets[index]);
                    int available = _lengths[index] - relative;
                    if (available <= 0)
                        throw new InvalidDataException($"Save archive is truncated ({Path.GetFileName(_chunkPaths[index])}).");

                    int take = (int)Math.Min(available, remaining);
                    ReadOnlySpan<byte> chunk = GetChunk(index);
                    chunk[relative..(relative + take)].CopyTo(destination.Slice(written, take));
                    cursor += take;
                    written += take;
                    remaining -= take;
                }
            }
        }

        /// <summary>
        /// Reads only the SLTb resource bytes from a save archive: validates the shared
        /// FAR4/FAR5 footer, locates the matching FAT entry via the save-key SLTb hash,
        /// and decrypts/copies just those bytes. Unlike <see cref="ReadSaveArchive"/>,
        /// no resource dictionary, hex-string keys, or unrelated resource payloads are
        /// allocated. Returns <c>null</c> when no valid FAT entry matches the SLTb hash.
        /// </summary>
        public static byte[]? ReadSltbOnly(string bkpDir, CancellationToken token = default)
        {
            var layout = DetectArchiveLayout(bkpDir);
            if (layout.ChunkPaths.Length == 0)
                throw new InvalidDataException("Backup directory does not contain a valid FAR4 save archive (missing chunk files).");

            // Collect chunk metadata without reading the payloads up front; token is checked
            // per chunk so a large multi-chunk archive can be cancelled mid-enumeration.
            var chunkPaths = new List<string>(layout.ChunkPaths.Length);
            var startOffsets = new List<long>(layout.ChunkPaths.Length);
            var lengths = new List<int>(layout.ChunkPaths.Length);
            long totalLength = 0;
            foreach (string path in layout.ChunkPaths)
            {
                token.ThrowIfCancellationRequested();
                FileInfo info = new(path);
                if (!info.Exists || info.Length == 0)
                    throw new InvalidDataException($"Save archive is truncated or corrupted ({info.Name}; missing or empty chunk).");

                chunkPaths.Add(path);
                startOffsets.Add(totalLength);
                if (info.Length > int.MaxValue)
                    throw new InvalidDataException($"Save archive chunk is too large ({info.Name}).");
                lengths.Add((int)info.Length);
                totalLength += info.Length;
            }

            if (totalLength < 160)
                throw new InvalidDataException($"Save archive is truncated or corrupted ({totalLength} bytes; expected at least 160 bytes).");

            var chunks = new LazyChunkReader(chunkPaths.ToArray(), startOffsets.ToArray(), lengths.ToArray());

            // 1. Validate footer magic, entry count, fragment count and compute offsets.
            Span<byte> tailBuffer = stackalloc byte[12];
            chunks.Copy(totalLength - 12, tailBuffer);
            var (isVita, rawEntryCount, rawFragments) = ValidateSaveFooter(totalLength, tailBuffer);
            var (_, saveKeyOffset, fatOffset, hashOffset) = ComputeArchiveOffsets(totalLength, isVita, rawEntryCount, rawFragments);
            ValidateArchiveOffsets(totalLength, isVita, saveKeyOffset, fatOffset, hashOffset, rawEntryCount);

            // 2. Read the 20-byte SLTb hash from the save key.
            Span<byte> sltHash = stackalloc byte[20];
            chunks.Copy(saveKeyOffset + hashOffset, sltHash);

            // 3. Scan FAT entries (28 bytes each: 20-byte hash, 4-byte BE offset, 4-byte BE size)
            //    without allocating strings or byte arrays per entry. On a duplicate hash the
            //    last matching entry wins, matching ReadSaveArchive's hashes[hash] = data semantics.
            int entryCount = (int)rawEntryCount;
            Span<byte> entryBuf = stackalloc byte[28];
            Span<byte> hash = entryBuf[..20];
            Span<byte> values = entryBuf[20..];
            bool found = false;
            uint foundOffset = 0, foundSize = 0;

            for (int i = 0; i < entryCount; i++)
            {
                token.ThrowIfCancellationRequested();
                chunks.Copy(fatOffset + (long)i * 28, entryBuf);

                uint offset = BinaryPrimitives.ReadUInt32BigEndian(values);
                uint size = BinaryPrimitives.ReadUInt32BigEndian(values[4..]);

                // Cast to long before adding so overflowing offsets/sizes cannot wrap around uint addition.
                if ((long)offset + size > saveKeyOffset) continue;
                if (!hash.SequenceEqual(sltHash)) continue;

                foundOffset = offset;
                foundSize = size;
                found = true;
            }

            if (!found) return null;

            // 4. Read the SLTb payload in one allocation.
            byte[] data = foundSize == 0 ? Array.Empty<byte>() : new byte[foundSize];
            if (data.Length > 0)
                chunks.Copy(foundOffset, data);
            return data;
        }

        public static void MakeSaveArchive(uint head, ushort branchId, ushort branchRev, byte[] sltHash, SortedDictionary<string, byte[]> hashes, string bkpDir, bool isPs4 = false, CancellationToken token = default)
        {
            int payloadSize = hashes.Sum(x => x.Value.Length);
            uint pad1 = (uint)(payloadSize % 4);
            int padBytes1 = pad1 == 0 ? 0 : (int)(4 - pad1);
            
            int entriesCount = hashes.Count;
            int fatSize = entriesCount * 28;
            
            int numChunks = 1;
            if (!isPs4)
            {
                while (true)
                {
                    int saveKeySize = 132;
                    int footerSize = 8;
                    int predictedLength = payloadSize + padBytes1 + saveKeySize + fatSize + 20 + footerSize;
                    int newChunks = (predictedLength + 0x240000 - 1) / 0x240000;
                    if (newChunks == numChunks) break;
                    numChunks = newChunks;
                }
            }

            using var arc = new MemoryStream();
            var entries = new List<(byte[] hash, uint offset, uint size)>();

            foreach (var kvp in hashes)
            {
                uint offset = (uint)arc.Position;
                arc.Write(kvp.Value, 0, kvp.Value.Length);
                entries.Add((Convert.FromHexString(kvp.Key), offset, (uint)kvp.Value.Length));
            }

            if (padBytes1 > 0) arc.Write(new byte[padBytes1], 0, padBytes1);

            var w = new BinaryWriter(arc);
            
            if (isPs4)
            {
                w.WriteUInt32LE(head);
                w.WriteUInt16LE(branchId);
                w.WriteUInt16LE(branchRev);
                w.WriteUInt32LE(1000); // local user ID — real PS4 backups use 1000 here, not an incrementing index
                w.Write(new byte[4 * 10]);
                w.WriteUInt32LE(0);
                w.WriteUInt32LE(29);
                w.Write(new byte[4 * 3]);
                w.Write(sltHash);
                w.Write(new byte[4 * 10]);
            }
            else
            {
                w.WriteUInt32BE(head);
                w.WriteUInt16BE(branchId);
                w.WriteUInt16BE(branchRev);
                w.WriteUInt32BE(1);
                w.Write(new byte[4 * 10]);
                w.WriteUInt32BE(0);
                w.WriteUInt32BE(29);
                w.Write(new byte[4 * 3]);
                w.Write(sltHash);
                w.Write(new byte[4 * 10]);
            }
 
            foreach (var entry in entries)
            {
                w.Write(entry.hash);
                // FAT offset/size are always big-endian, even on PS4 — only the save
                // key (head/branch/localUserID/copied/rootType/rootHash) is written
                // little-endian, since that's the only part treated as a native
                // memory-mapped struct. Confirmed against a real PS4 backup.
                w.WriteUInt32BE(entry.offset);
                w.WriteUInt32BE(entry.size);
            }

            uint hashinateOffset = (uint)arc.Position;
            w.Write(new byte[0x14]);
            
            w.WriteUInt32BE((uint)entries.Count);
            w.Write("FAR4"u8);
            w.Flush();

            if (!arc.TryGetBuffer(out ArraySegment<byte> buffer)) throw new InvalidOperationException("Could not get stream buffer.");

            byte[] hashinateKey = new byte[] { 0x2A, 0xFD, 0xA3, 0xCA, 0x86, 0x02, 0x19, 0xB3, 0xE6, 0x8A, 0xFF, 0xCC, 0x82, 0xC7, 0x6B, 0x8A, 0xFE, 0x0A, 0xD8, 0x13, 0x5F, 0x60, 0x47, 0x5B, 0xDF, 0x5D, 0x37, 0xBC, 0x57, 0x1C, 0xB5, 0xE7, 0x96, 0x75, 0xD5, 0x28, 0xA2, 0xFA, 0x90, 0xED, 0xDF, 0xA3, 0x45, 0xB4, 0x1F, 0xF9, 0x1F, 0x25, 0xE7, 0x42, 0x45, 0x3B, 0x2B, 0xB5, 0x3E, 0x16, 0xC9, 0x58, 0x19, 0x7B, 0xE7, 0x18, 0xC0, 0x80 };
            
            int finalLength = (int)arc.Length;
            byte[] mac = HMACSHA1.HashData(hashinateKey, new ReadOnlySpan<byte>(buffer.Array!, buffer.Offset, finalLength));

            arc.Position = hashinateOffset;
            arc.Write(mac, 0, mac.Length);

            int chunkSize = isPs4 ? finalLength : 0x240000;

            Parallel.For(0, numChunks, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = token }, i =>
            {
                int start = i * chunkSize;
                int len = Math.Min(chunkSize, finalLength - start);

                byte[] chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
                try
                {
                    Array.Copy(buffer.Array!, buffer.Offset + start, chunk, 0, len);
                    int xxteaEnd = len;
                    if (i == numChunks - 1) xxteaEnd -= 4; // Ignore magic for encryption

                    Far4Crypto.XxteaEncrypt(chunk, xxteaEnd);

                    string fileName = isPs4 ? $"L{i}" : i.ToString();
                    using SafeFileHandle handle = File.OpenHandle(Path.Combine(bkpDir, fileName), FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None);
                    RandomAccess.Write(handle, chunk.AsSpan(0, len), 0);
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
                }
            });
        }

        /// <summary>
        /// Represents a live, unencrypted PS3 FAR4 save archive (e.g. dev_hdd0/game/*_USER*/USRDIR/bigfart*).
        /// Preserves the exact 132-byte SaveKey metadata so only the root resource hash needs updating.
        /// </summary>
        public sealed class RawSaveArchive
        {
            public uint Head { get; set; }
            public ushort BranchId { get; set; }
            public ushort BranchRev { get; set; }
            public int RootType { get; set; }
            public byte[] RootHash { get; set; } = new byte[20];
            public byte[] RawSaveKey { get; set; } = new byte[132];
            public bool IsLittleEndianSaveKey { get; set; }
            public SortedDictionary<string, byte[]> Entries { get; } = new(StringComparer.Ordinal);
        }

        /// <summary>
        /// Reads a live, unencrypted FAR4 save archive file (bigfart*) directly from disk.
        /// </summary>
        public static RawSaveArchive ReadRawSaveArchive(string filePath, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("Save archive file not found.", filePath);

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long totalLength = fs.Length;
            if (totalLength < 160)
                throw new InvalidDataException($"Save archive is truncated or corrupted ({totalLength} bytes).");

            Span<byte> tail = stackalloc byte[12];
            fs.Seek(totalLength - 12, SeekOrigin.Begin);
            fs.ReadExactly(tail);

            var (isVita, rawEntryCount, rawFragments) = ValidateSaveFooter(totalLength, tail);
            if (isVita)
                throw new NotSupportedException("Vita FAR5 save archives are not supported by the PS3 RPCS3 importer.");

            var (_, saveKeyOffset, fatOffset, hashOffset) = ComputeArchiveOffsets(totalLength, isVita: false, rawEntryCount, rawFragments);
            ValidateArchiveOffsets(totalLength, isVita: false, saveKeyOffset, fatOffset, hashOffset, rawEntryCount);

            var result = new RawSaveArchive();
            fs.Seek(saveKeyOffset, SeekOrigin.Begin);
            fs.ReadExactly(result.RawSaveKey);

            bool isLe = result.RawSaveKey[0x08] != 0;
            result.IsLittleEndianSaveKey = isLe;
            result.Head = isLe
                ? BinaryPrimitives.ReadUInt32LittleEndian(result.RawSaveKey.AsSpan(0, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(result.RawSaveKey.AsSpan(0, 4));
            result.BranchId = isLe
                ? BinaryPrimitives.ReadUInt16LittleEndian(result.RawSaveKey.AsSpan(4, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(result.RawSaveKey.AsSpan(4, 2));
            result.BranchRev = isLe
                ? BinaryPrimitives.ReadUInt16LittleEndian(result.RawSaveKey.AsSpan(6, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(result.RawSaveKey.AsSpan(6, 2));
            result.RootType = isLe
                ? BinaryPrimitives.ReadInt32LittleEndian(result.RawSaveKey.AsSpan(0x38, 4))
                : BinaryPrimitives.ReadInt32BigEndian(result.RawSaveKey.AsSpan(0x38, 4));
            Buffer.BlockCopy(result.RawSaveKey, (int)hashOffset, result.RootHash, 0, 20);

            int entryCount = (int)rawEntryCount;
            byte[] fatBytes = new byte[entryCount * 28];
            fs.Seek(fatOffset, SeekOrigin.Begin);
            fs.ReadExactly(fatBytes);

            for (int i = 0; i < entryCount; i++)
            {
                token.ThrowIfCancellationRequested();
                ReadOnlySpan<byte> entry = fatBytes.AsSpan(i * 28, 28);
                string hash = Convert.ToHexStringLower(entry[..20]);
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(20, 4));
                uint size = BinaryPrimitives.ReadUInt32BigEndian(entry.Slice(24, 4));

                if ((long)offset + size > saveKeyOffset)
                    throw new InvalidDataException($"FAT entry {hash} exceeds archive data bounds.");

                byte[] payload = new byte[size];
                if (size > 0)
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.ReadExactly(payload);
                }
                result.Entries[hash] = payload;
            }

            return result;
        }

        /// <summary>
        /// Reads only the metadata and set of existing SHA-1 hashes from a live, unencrypted FAR4 file
        /// without loading resource payloads into memory.
        /// </summary>
        public static (uint Head, ushort BranchId, ushort BranchRev, int RootType, string RootHashHex, HashSet<string> Hashes)
            ReadRawSaveArchiveIndex(string filePath, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("Save archive file not found.", filePath);

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long totalLength = fs.Length;
            if (totalLength < 160)
                throw new InvalidDataException($"Save archive is truncated or corrupted ({totalLength} bytes).");

            Span<byte> tail = stackalloc byte[12];
            fs.Seek(totalLength - 12, SeekOrigin.Begin);
            fs.ReadExactly(tail);

            var (isVita, rawEntryCount, rawFragments) = ValidateSaveFooter(totalLength, tail);
            if (isVita)
                throw new NotSupportedException("Vita FAR5 save archives are not supported.");

            var (_, saveKeyOffset, fatOffset, hashOffset) = ComputeArchiveOffsets(totalLength, isVita: false, rawEntryCount, rawFragments);
            ValidateArchiveOffsets(totalLength, isVita: false, saveKeyOffset, fatOffset, hashOffset, rawEntryCount);

            Span<byte> key = stackalloc byte[132];
            fs.Seek(saveKeyOffset, SeekOrigin.Begin);
            fs.ReadExactly(key);

            bool isLe = key[0x08] != 0;
            uint head = isLe ? BinaryPrimitives.ReadUInt32LittleEndian(key[..4]) : BinaryPrimitives.ReadUInt32BigEndian(key[..4]);
            ushort branchId = isLe ? BinaryPrimitives.ReadUInt16LittleEndian(key.Slice(4, 2)) : BinaryPrimitives.ReadUInt16BigEndian(key.Slice(4, 2));
            ushort branchRev = isLe ? BinaryPrimitives.ReadUInt16LittleEndian(key.Slice(6, 2)) : BinaryPrimitives.ReadUInt16BigEndian(key.Slice(6, 2));
            int rootType = isLe ? BinaryPrimitives.ReadInt32LittleEndian(key.Slice(0x38, 4)) : BinaryPrimitives.ReadInt32BigEndian(key.Slice(0x38, 4));
            string rootHashHex = Convert.ToHexStringLower(key.Slice((int)hashOffset, 20));

            int entryCount = (int)rawEntryCount;
            byte[] fatBytes = new byte[entryCount * 28];
            fs.Seek(fatOffset, SeekOrigin.Begin);
            fs.ReadExactly(fatBytes);

            var hashes = new HashSet<string>(entryCount, StringComparer.Ordinal);
            for (int i = 0; i < entryCount; i++)
            {
                token.ThrowIfCancellationRequested();
                hashes.Add(Convert.ToHexStringLower(fatBytes.AsSpan(i * 28, 20)));
            }

            return (head, branchId, branchRev, rootType, rootHashHex, hashes);
        }

        /// <summary>
        /// Writes a live, unencrypted FAR4 save archive atomically (writes to temp file, verifies footer,
        /// then moves into place over <paramref name="targetPath"/>).
        /// </summary>
        public static void WriteRawSaveArchive(RawSaveArchive archive, string targetPath, CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(archive);
            if (archive.RawSaveKey == null || archive.RawSaveKey.Length != 132)
                throw new InvalidDataException("RawSaveKey must be exactly 132 bytes.");
            if (archive.RootHash == null || archive.RootHash.Length != 20)
                throw new InvalidDataException("RootHash must be exactly 20 bytes.");

            string? dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = targetPath + ".tmp";
            var fatEntries = new List<(byte[] Hash, uint Offset, uint Size)>(archive.Entries.Count);

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 65536))
                {
                    long payloadOffset = 0;
                    foreach (var kvp in archive.Entries)
                    {
                        token.ThrowIfCancellationRequested();
                        byte[] hashBytes = Convert.FromHexString(kvp.Key);
                        if (hashBytes.Length != 20)
                            throw new InvalidDataException($"Invalid SHA-1 hash key: {kvp.Key}");
                        byte[] data = kvp.Value;
                        if (payloadOffset + data.Length > uint.MaxValue)
                            throw new InvalidDataException("FAR4 archive exceeds 4 GiB offset limit.");

                        fs.Write(data, 0, data.Length);
                        fatEntries.Add((hashBytes, (uint)payloadOffset, (uint)data.Length));
                        payloadOffset += data.Length;
                    }

                    int rem = (int)(payloadOffset % 4);
                    if (rem != 0)
                    {
                        Span<byte> pad = stackalloc byte[4];
                        pad.Clear();
                        fs.Write(pad[..(4 - rem)]);
                    }

                    byte[] keyCopy = (byte[])archive.RawSaveKey.Clone();
                    Buffer.BlockCopy(archive.RootHash, 0, keyCopy, 0x48, 20);
                    fs.Write(keyCopy, 0, keyCopy.Length);

                    Span<byte> u32Buf = stackalloc byte[4];
                    foreach (var entry in fatEntries)
                    {
                        token.ThrowIfCancellationRequested();
                        fs.Write(entry.Hash, 0, 20);
                        BinaryPrimitives.WriteUInt32BigEndian(u32Buf, entry.Offset);
                        fs.Write(u32Buf);
                        BinaryPrimitives.WriteUInt32BigEndian(u32Buf, entry.Size);
                        fs.Write(u32Buf);
                    }

                    // Live PS3 bigfart files store an all-zero 20-byte hashinate slot.
                    Span<byte> zeroMac = stackalloc byte[20];
                    zeroMac.Clear();
                    fs.Write(zeroMac);

                    BinaryPrimitives.WriteUInt32BigEndian(u32Buf, (uint)fatEntries.Count);
                    fs.Write(u32Buf);
                    fs.Write("FAR4"u8);
                    fs.Flush(flushToDisk: true);
                }

                // Verify the written archive footer before replacing the target file.
                var (head, _, _, rootType, rootHashHex, hashes) = ReadRawSaveArchiveIndex(tempPath, token);
                if (hashes.Count != fatEntries.Count ||
                    rootType != archive.RootType ||
                    !string.Equals(rootHashHex, Convert.ToHexStringLower(archive.RootHash), StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Written FAR4 archive failed post-write verification.");
                }

                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }
    }
}