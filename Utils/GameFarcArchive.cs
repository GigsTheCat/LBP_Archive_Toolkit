using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Reader for unencrypted LittleBigPlanet game .farc archives (e.g. data.farc, patch archives),
    /// rewritten in pure C# based on cwlib's FileArchive.
    /// Does not perform any decryption and never reads .edat/NPDRM files.
    /// </summary>
    public sealed class GameFarcArchive : IDisposable
    {
        private const uint FarcMagic = 0x46415243; // "FARC"
        private const int FatEntrySize = 28;       // 20-byte SHA-1 + 4-byte offset + 4-byte size
        private const int MaxEntryCount = 5_000_000;
        public const int MaxExtractBytes = 32 * 1024 * 1024; // 32 MB safety cap

        public readonly record struct FatLocation(uint Offset, int Size);

        public string ArchivePath { get; }
        public long FatOffset { get; }
        public Dictionary<Sha1Digest, FatLocation> Entries { get; }

        private readonly System.Threading.Lock _handleLock = new();
        private SafeFileHandle? _sharedHandle;
        private bool _disposed;

        private GameFarcArchive(string archivePath, long fatOffset, Dictionary<Sha1Digest, FatLocation> entries)
        {
            ArchivePath = archivePath;
            FatOffset = fatOffset;
            Entries = entries;
        }

        private SafeFileHandle? AcquireSharedHandle(out bool addRefd)
        {
            addRefd = false;
            lock (_handleLock)
            {
                if (_disposed) return null;
                if (_sharedHandle == null || _sharedHandle.IsInvalid || _sharedHandle.IsClosed)
                {
                    _sharedHandle = File.OpenHandle(
                        ArchivePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        FileOptions.RandomAccess);
                }
                _sharedHandle.DangerousAddRef(ref addRefd);
                return _sharedHandle;
            }
        }

        public void Dispose()
        {
            SafeFileHandle? toDispose;
            lock (_handleLock)
            {
                if (_disposed) return;
                _disposed = true;
                toDispose = _sharedHandle;
                _sharedHandle = null;
            }
            toDispose?.Dispose();
        }

        /// <summary>
        /// Reads only the 8-byte footer and FAT table of a .farc file into memory.
        /// Payload data is read lazily on demand via RandomAccess.Read.
        /// </summary>
        public static GameFarcArchive? TryOpen(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long fileLength = fs.Length;
                if (fileLength < 8)
                    return null;

                fs.Seek(fileLength - 8, SeekOrigin.Begin);
                Span<byte> footer = stackalloc byte[8];
                fs.ReadExactly(footer);

                uint entryCountRaw = BinaryPrimitives.ReadUInt32BigEndian(footer[..4]);
                uint magic = BinaryPrimitives.ReadUInt32BigEndian(footer.Slice(4, 4));
                if (magic != FarcMagic)
                    return null;

                if (entryCountRaw > MaxEntryCount)
                    return null;

                int entryCount = (int)entryCountRaw;
                long fatSize = (long)entryCount * FatEntrySize;
                long fatOffset = fileLength - 8 - fatSize;
                if (fatOffset < 0)
                    return null;

                var entries = new Dictionary<Sha1Digest, FatLocation>(entryCount);
                if (entryCount == 0)
                    return new GameFarcArchive(path, fatOffset, entries);

                fs.Seek(fatOffset, SeekOrigin.Begin);
                byte[] fatBuffer = new byte[fatSize];
                fs.ReadExactly(fatBuffer);

                ReadOnlySpan<byte> fatSpan = fatBuffer;
                for (int i = 0; i < entryCount; i++)
                {
                    int entryOffset = i * FatEntrySize;
                    var sha1 = new Sha1Digest(fatSpan.Slice(entryOffset, 20));
                    uint offset = BinaryPrimitives.ReadUInt32BigEndian(fatSpan.Slice(entryOffset + 20, 4));
                    int size = BinaryPrimitives.ReadInt32BigEndian(fatSpan.Slice(entryOffset + 24, 4));

                    if (size < 0 || (long)offset + size > fatOffset)
                        continue;

                    entries[sha1] = new FatLocation(offset, size);
                }

                return new GameFarcArchive(path, fatOffset, entries);
            }
            catch (Exception ex)
            {
                LogManager.Log($"GameFarcArchive.TryOpen ({path})", ex);
                return null;
            }
        }

        /// <summary>
        /// Extracts the raw serialized resource bytes for the given SHA-1 hash from disk,
        /// returning null if not found or exceeding <paramref name="maxBytes"/>.
        /// </summary>
        public byte[]? TryExtract(Sha1Digest sha1, int maxBytes = MaxExtractBytes)
        {
            if (!Entries.TryGetValue(sha1, out var loc))
                return null;

            return TryExtract(loc, maxBytes);
        }

        /// <summary>
        /// Extracts raw bytes for a known FAT entry using positioned read-only I/O.
        /// Safe to call concurrently from multiple threads and while RPCS3 is running.
        /// </summary>
        public byte[]? TryExtract(FatLocation loc, int maxBytes = MaxExtractBytes)
        {
            if (loc.Size <= 0 || loc.Size > maxBytes || (long)loc.Offset + loc.Size > FatOffset)
                return null;

            try
            {
                SafeFileHandle? shared = AcquireSharedHandle(out bool addRefd);
                if (shared != null)
                {
                    try
                    {
                        return ReadAt(shared, loc);
                    }
                    finally
                    {
                        if (addRefd) shared.DangerousRelease();
                    }
                }

                // Fallback if Dispose() raced with an in-flight lookup from GameDataService.
                using SafeFileHandle handle = File.OpenHandle(
                    ArchivePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.RandomAccess);
                return ReadAt(handle, loc);
            }
            catch (Exception ex)
            {
                LogManager.Log($"GameFarcArchive.TryExtract ({ArchivePath})", ex);
                return null;
            }
        }

        private static byte[]? ReadAt(SafeFileHandle handle, FatLocation loc)
        {
            byte[] buffer = new byte[loc.Size];
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = RandomAccess.Read(handle, buffer.AsSpan(totalRead), loc.Offset + totalRead);
                if (read == 0) return null;
                totalRead += read;
            }
            return buffer;
        }
    }
}
