using Microsoft.Data.Sqlite;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LbpArchiveToolkit.Services
{
    public readonly record struct EarthPatchProgress(int Current, int Total, string MainMessage, string SubMessage);

    /// <summary>
    /// Applies a self-contained EARTHP01 columnar binary patch to an existing
    /// fastdry.db (adding missing Earth Viewer columns and lookup indexes).
    /// Zero external dependencies beyond System.IO.Compression and Microsoft.Data.Sqlite.
    /// </summary>
    public sealed class EarthDatabasePatcher
    {
        private static ReadOnlySpan<byte> Magic => "EARTHP01"u8;
        private const uint SupportedVersion = 1;
        private const int ExpectedSectionCount = 11;
        private const int HeaderSize = 48;
        private const int SectionEntrySize = 24;
        private const uint FlagCompressedZlib = 1;

        private readonly record struct SectionMeta(long Offset, ulong RawLength, ulong CompLength, uint RawCrc32, uint Flags);

        public static Task ApplyPatchAsync(
            string patchPath,
            string targetDbPath,
            IProgress<string>? progress,
            int batchSize = 100_000,
            bool skipIndexes = false,
            CancellationToken cancellationToken = default)
        {
            IProgress<EarthPatchProgress>? detailed = progress == null
                ? null
                : new Progress<EarthPatchProgress>(p => progress.Report(string.IsNullOrEmpty(p.SubMessage) ? p.MainMessage : $"{p.MainMessage} — {p.SubMessage}"));
            return ApplyPatchAsync(patchPath, targetDbPath, detailed, batchSize, skipIndexes, cancellationToken);
        }

        public static async Task ApplyPatchAsync(
            string patchPath,
            string targetDbPath,
            IProgress<EarthPatchProgress>? progress = null,
            int batchSize = 100_000,
            bool skipIndexes = false,
            CancellationToken cancellationToken = default)
        {
            if (!File.Exists(patchPath))
                throw new FileNotFoundException("Patch file not found.", patchPath);
            if (!File.Exists(targetDbPath))
                throw new FileNotFoundException("Target database not found.", targetDbPath);

            progress?.Report(new EarthPatchProgress(0, 100, "Verifying patch integrity...", "Checking SHA-256 checksum"));
            await VerifyFileSha256Async(patchPath, cancellationToken).ConfigureAwait(false);

            var (slotCount, userCount, dictCount, sections) = ReadHeaderAndTable(patchPath);

            progress?.Report(new EarthPatchProgress(2, 100, "Loading patch sections...", "Decompressing and verifying CRC32"));
            var loaded = new byte[ExpectedSectionCount][];
            for (int i = 0; i < ExpectedSectionCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                loaded[i] = await LoadSectionAsync(patchPath, sections[i], cancellationToken).ConfigureAwait(false);
            }

            progress?.Report(new EarthPatchProgress(5, 100, "Opening target database...", Path.GetFileName(targetDbPath)));
            var connBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = targetDbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            };

            using var conn = new SqliteConnection(connBuilder.ConnectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            ExecuteNonQuery(conn, "PRAGMA cache_size = -262144; PRAGMA temp_store = MEMORY; PRAGMA synchronous = NORMAL;");
            ExecuteNonQuery(conn, "CREATE TABLE IF NOT EXISTS \"_earth_patch_state\" (\"in_progress\" INTEGER NOT NULL DEFAULT 1)");

            var slotCols = GetColumnNames(conn, "slot");
            var userCols = GetColumnNames(conn, "user");

            bool freshSlotLoc = !slotCols.Contains("locationX") && !slotCols.Contains("locationY");
            if (!slotCols.Contains("locationX"))
            {
                progress?.Report(new EarthPatchProgress(6, 100, "Updating database schema...", "Adding slot.locationX"));
                ExecuteNonQuery(conn, "ALTER TABLE \"slot\" ADD COLUMN \"locationX\" UINT16 NOT NULL DEFAULT 0");
            }
            if (!slotCols.Contains("locationY"))
            {
                progress?.Report(new EarthPatchProgress(6, 100, "Updating database schema...", "Adding slot.locationY"));
                ExecuteNonQuery(conn, "ALTER TABLE \"slot\" ADD COLUMN \"locationY\" UINT16 NOT NULL DEFAULT 0");
            }

            if (!userCols.Contains("planets"))
            {
                progress?.Report(new EarthPatchProgress(7, 100, "Updating database schema...", "Adding user.planets"));
                ExecuteNonQuery(conn, "ALTER TABLE \"user\" ADD COLUMN \"planets\" BLOB");
            }
            if (!userCols.Contains("locationX"))
            {
                progress?.Report(new EarthPatchProgress(7, 100, "Updating database schema...", "Adding user.locationX"));
                ExecuteNonQuery(conn, "ALTER TABLE \"user\" ADD COLUMN \"locationX\" UINT16 NOT NULL DEFAULT 0");
            }
            if (!userCols.Contains("locationY"))
            {
                progress?.Report(new EarthPatchProgress(7, 100, "Updating database schema...", "Adding user.locationY"));
                ExecuteNonQuery(conn, "ALTER TABLE \"user\" ADD COLUMN \"locationY\" UINT16 NOT NULL DEFAULT 0");
            }
            if (!userCols.Contains("commentsEnabled"))
            {
                progress?.Report(new EarthPatchProgress(7, 100, "Updating database schema...", "Adding user.commentsEnabled"));
                ExecuteNonQuery(conn, "ALTER TABLE \"user\" ADD COLUMN \"commentsEnabled\" BIT NOT NULL DEFAULT 0");
            }

            // Progress budget:
            //   8..68  = slot updates
            //  68..90  = user updates
            //  90..98  = indexes
            //  98..100 = WAL checkpoint
            ApplySlotUpdates(conn, slotCount, dictCount, loaded, freshSlotLoc, batchSize, progress, cancellationToken);
            ApplyUserUpdates(conn, userCount, loaded, batchSize, progress, cancellationToken);

            if (!skipIndexes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new EarthPatchProgress(90, 100, "Building lookup indexes...", "idx_slot_nphandle_nocase"));
                ExecuteNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_slot_nphandle_nocase ON slot(npHandle COLLATE NOCASE)");

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new EarthPatchProgress(95, 100, "Building lookup indexes...", "idx_user_nphandle_nocase"));
                ExecuteNonQuery(conn, "CREATE INDEX IF NOT EXISTS idx_user_nphandle_nocase ON user(npHandle COLLATE NOCASE)");
            }

            cancellationToken.ThrowIfCancellationRequested();
            ExecuteNonQuery(conn, "DROP TABLE IF EXISTS \"_earth_patch_state\"");

            progress?.Report(new EarthPatchProgress(98, 100, "Finalizing database...", "Flushing WAL file"));
            try
            {
                ExecuteNonQuery(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
            catch
            {
                // Best effort: database may not be in WAL mode or may be busy on a non-critical checkpoint.
            }

            progress?.Report(new EarthPatchProgress(100, 100, "Earth Viewer update installed!", "Complete"));
        }

        private static void ApplySlotUpdates(
            SqliteConnection conn,
            uint slotCount,
            uint dictCount,
            byte[][] loaded,
            bool skipZeroCoords,
            int batchSize,
            IProgress<EarthPatchProgress>? progress,
            CancellationToken ct)
        {
            byte[] secDict = loaded[0];
            byte[] secIds = loaded[1];
            byte[] secCodes = loaded[2];
            byte[] secExtras = loaded[3];
            byte[] secOverflow = loaded[4];

            var dictX = new uint[dictCount];
            var dictY = new uint[dictCount];
            for (int i = 0; i < dictCount; i++)
            {
                dictX[i] = BinaryPrimitives.ReadUInt32LittleEndian(secDict.AsSpan(i * 8, 4));
                dictY[i] = BinaryPrimitives.ReadUInt32LittleEndian(secDict.AsSpan(i * 8 + 4, 4));
            }

            uint overflowCount = BinaryPrimitives.ReadUInt32LittleEndian(secOverflow.AsSpan(0, 4));
            var overflowMap = new Dictionary<ulong, (uint X, uint Y)>((int)overflowCount);
            int ovPos = 4;
            for (uint i = 0; i < overflowCount; i++)
            {
                ulong sid = BinaryPrimitives.ReadUInt64LittleEndian(secOverflow.AsSpan(ovPos, 8));
                uint ox = BinaryPrimitives.ReadUInt32LittleEndian(secOverflow.AsSpan(ovPos + 8, 4));
                uint oy = BinaryPrimitives.ReadUInt32LittleEndian(secOverflow.AsSpan(ovPos + 12, 4));
                overflowMap[sid] = (ox, oy);
                ovPos += 16;
            }

            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE slot SET locationX = $x, locationY = $y WHERE id = $id";
            var pX = cmd.Parameters.Add("$x", SqliteType.Integer);
            var pY = cmd.Parameters.Add("$y", SqliteType.Integer);
            var pId = cmd.Parameters.Add("$id", SqliteType.Integer);

            SqliteTransaction? tx = null;
            int inBatch = 0;
            int idPos = 0;
            int exPos = 0;
            ulong prevId = 0;

            progress?.Report(new EarthPatchProgress(8, 100, "Updating level coordinates...", $"0 / {slotCount:N0}"));

            try
            {
                for (uint i = 0; i < slotCount; i++)
                {
                    ulong delta = 0;
                    int shift = 0;
                    while (true)
                    {
                        if (idPos >= secIds.Length)
                            throw new InvalidDataException("Unexpected EOF in SLOT_ID_DELTAS.");
                        byte b = secIds[idPos++];
                        delta |= (ulong)(b & 0x7F) << shift;
                        if ((b & 0x80) == 0) break;
                        shift += 7;
                    }

                    ulong sid = prevId + delta;
                    prevId = sid;

                    byte code = secCodes[i];
                    uint x, y;
                    if (code < dictCount)
                    {
                        x = dictX[code];
                        y = dictY[code];
                    }
                    else if (code == 255)
                    {
                        x = BinaryPrimitives.ReadUInt16LittleEndian(secExtras.AsSpan(exPos, 2));
                        y = BinaryPrimitives.ReadUInt16LittleEndian(secExtras.AsSpan(exPos + 2, 2));
                        exPos += 4;
                    }
                    else
                    {
                        throw new InvalidDataException($"Invalid slot dictionary code {code} at index {i}.");
                    }

                    if (overflowMap.TryGetValue(sid, out var ov))
                    {
                        x = ov.X;
                        y = ov.Y;
                    }

                    if (skipZeroCoords && x == 0 && y == 0)
                        continue;

                    if (tx == null)
                    {
                        ct.ThrowIfCancellationRequested();
                        tx = conn.BeginTransaction();
                        cmd.Transaction = tx;
                        cmd.Prepare();
                    }

                    pX.Value = (long)x;
                    pY.Value = (long)y;
                    pId.Value = unchecked((long)sid);
                    cmd.ExecuteNonQuery();
                    inBatch++;

                    if (inBatch >= batchSize)
                    {
                        tx.Commit();
                        tx.Dispose();
                        tx = null;
                        inBatch = 0;
                        int pct = 8 + (int)(((long)(i + 1) * 60) / Math.Max(1u, slotCount));
                        progress?.Report(new EarthPatchProgress(
                            pct,
                            100,
                            "Updating level coordinates...",
                            $"{i + 1:N0} / {slotCount:N0} ({(i + 1) * 100.0 / Math.Max(1u, slotCount):F1}%)"));
                    }
                }

                if (tx != null)
                {
                    tx.Commit();
                    tx.Dispose();
                    tx = null;
                }
            }
            finally
            {
                tx?.Dispose();
            }

            if (idPos != secIds.Length)
                throw new InvalidDataException("Trailing bytes in SLOT_ID_DELTAS.");
            if (exPos != secExtras.Length)
                throw new InvalidDataException("Trailing bytes in SLOT_EXTRAS.");
        }

        private static void ApplyUserUpdates(
            SqliteConnection conn,
            uint userCount,
            byte[][] loaded,
            int batchSize,
            IProgress<EarthPatchProgress>? progress,
            CancellationToken ct)
        {
            byte[] secHandles = loaded[5];
            byte[] secX = loaded[6];
            byte[] secY = loaded[7];
            byte[] secComments = loaded[8];
            byte[] secPlens = loaded[9];
            byte[] secPbytes = loaded[10];

            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "UPDATE user SET locationX = $x, locationY = $y, planets = $p, commentsEnabled = $c WHERE npHandle = $h";
            var pX = cmd.Parameters.Add("$x", SqliteType.Integer);
            var pY = cmd.Parameters.Add("$y", SqliteType.Integer);
            var pP = cmd.Parameters.Add("$p", SqliteType.Blob);
            var pC = cmd.Parameters.Add("$c", SqliteType.Integer);
            var pH = cmd.Parameters.Add("$h", SqliteType.Text);

            SqliteTransaction? tx = null;
            int inBatch = 0;
            int hPos = 0;
            int pPos = 0;

            progress?.Report(new EarthPatchProgress(68, 100, "Updating creator Earth data...", $"0 / {userCount:N0}"));

            try
            {
                for (uint i = 0; i < userCount; i++)
                {
                    int hEnd = hPos;
                    while (hEnd < secHandles.Length && secHandles[hEnd] != (byte)'\n')
                        hEnd++;
                    if (i + 1 < userCount && hEnd >= secHandles.Length)
                        throw new InvalidDataException($"Unexpected EOF in USER_HANDLES at user {i}.");

                    string handle = Encoding.UTF8.GetString(secHandles, hPos, hEnd - hPos);
                    hPos = hEnd + 1;

                    ushort x = BinaryPrimitives.ReadUInt16LittleEndian(secX.AsSpan((int)i * 2, 2));
                    ushort y = BinaryPrimitives.ReadUInt16LittleEndian(secY.AsSpan((int)i * 2, 2));
                    int c = (secComments[i >> 3] >> (int)(i & 7)) & 1;

                    byte plen = secPlens[i];
                    object planetsVal;
                    if (plen == 255)
                    {
                        planetsVal = DBNull.Value;
                    }
                    else
                    {
                        if (pPos + plen > secPbytes.Length)
                            throw new InvalidDataException($"Unexpected EOF in USER_PLANETS_DATA at user {i}.");
                        byte[] blob = plen == 0 ? [] : secPbytes.AsSpan(pPos, plen).ToArray();
                        pPos += plen;
                        planetsVal = blob;
                    }

                    if (tx == null)
                    {
                        ct.ThrowIfCancellationRequested();
                        tx = conn.BeginTransaction();
                        cmd.Transaction = tx;
                        cmd.Prepare();
                    }

                    pX.Value = (int)x;
                    pY.Value = (int)y;
                    pP.Value = planetsVal;
                    pC.Value = c;
                    pH.Value = handle;
                    cmd.ExecuteNonQuery();
                    inBatch++;

                    if (inBatch >= batchSize)
                    {
                        tx.Commit();
                        tx.Dispose();
                        tx = null;
                        inBatch = 0;
                        int pct = 68 + (int)(((long)(i + 1) * 22) / Math.Max(1u, userCount));
                        progress?.Report(new EarthPatchProgress(
                            pct,
                            100,
                            "Updating creator Earth data...",
                            $"{i + 1:N0} / {userCount:N0} ({(i + 1) * 100.0 / Math.Max(1u, userCount):F1}%)"));
                    }
                }

                if (tx != null)
                {
                    tx.Commit();
                    tx.Dispose();
                    tx = null;
                }
            }
            finally
            {
                tx?.Dispose();
            }

            if (pPos != secPbytes.Length)
                throw new InvalidDataException("Trailing bytes in USER_PLANETS_DATA.");
        }

        public static async Task VerifyFileSha256Async(string path, CancellationToken ct = default)
        {
            long size = new FileInfo(path).Length;
            long minSize = HeaderSize + ExpectedSectionCount * SectionEntrySize + 32;
            if (size < minSize)
                throw new InvalidDataException($"Patch file too small ({size} bytes).");

            long remaining = size - 32;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            byte[] buffer = new byte[1024 * 1024];
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(remaining, buffer.Length);
                int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException("Unexpected EOF while hashing patch file.");
                sha.AppendData(buffer, 0, read);
                remaining -= read;
            }

            byte[] expected = new byte[32];
            await fs.ReadExactlyAsync(expected, ct).ConfigureAwait(false);
            byte[] actual = sha.GetHashAndReset();

            if (!actual.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("Patch file SHA-256 verification failed (file may be corrupted).");
        }

        private static (uint SlotCount, uint UserCount, uint DictCount, SectionMeta[] Sections) ReadHeaderAndTable(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[HeaderSize];
            fs.ReadExactly(header);

            if (!header[..8].SequenceEqual(Magic))
                throw new InvalidDataException("Invalid patch file magic (expected EARTHP01).");

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
            if (version != SupportedVersion)
                throw new InvalidDataException($"Unsupported patch version: {version}.");

            uint slotCount = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
            uint userCount = BinaryPrimitives.ReadUInt32LittleEndian(header[20..24]);
            uint dictCount = BinaryPrimitives.ReadUInt32LittleEndian(header[24..28]);
            uint sectionCount = BinaryPrimitives.ReadUInt32LittleEndian(header[28..32]);
            if (sectionCount != ExpectedSectionCount)
                throw new InvalidDataException($"Unexpected section count: {sectionCount}.");

            var rawMeta = new (ulong RawLen, ulong CompLen, uint Crc, uint Flags)[sectionCount];
            Span<byte> entry = stackalloc byte[SectionEntrySize];
            for (int i = 0; i < sectionCount; i++)
            {
                fs.ReadExactly(entry);
                rawMeta[i] = (
                    BinaryPrimitives.ReadUInt64LittleEndian(entry[0..8]),
                    BinaryPrimitives.ReadUInt64LittleEndian(entry[8..16]),
                    BinaryPrimitives.ReadUInt32LittleEndian(entry[16..20]),
                    BinaryPrimitives.ReadUInt32LittleEndian(entry[20..24])
                );
            }

            long offset = fs.Position;
            var sections = new SectionMeta[sectionCount];
            for (int i = 0; i < sectionCount; i++)
            {
                sections[i] = new SectionMeta(offset, rawMeta[i].RawLen, rawMeta[i].CompLen, rawMeta[i].Crc, rawMeta[i].Flags);
                offset += checked((long)rawMeta[i].CompLen);
            }

            return (slotCount, userCount, dictCount, sections);
        }

        private static async Task<byte[]> LoadSectionAsync(string path, SectionMeta meta, CancellationToken ct)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            fs.Position = meta.Offset;

            byte[] comp = new byte[checked((int)meta.CompLength)];
            await fs.ReadExactlyAsync(comp, ct).ConfigureAwait(false);

            byte[] raw;
            if ((meta.Flags & FlagCompressedZlib) != 0)
            {
                using var ms = new MemoryStream(comp);
                using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
                raw = new byte[checked((int)meta.RawLength)];
                int total = 0;
                while (total < raw.Length)
                {
                    int r = await zlib.ReadAsync(raw.AsMemory(total, raw.Length - total), ct).ConfigureAwait(false);
                    if (r == 0)
                        throw new InvalidDataException("Premature end of zlib section.");
                    total += r;
                }
                if (zlib.ReadByte() != -1)
                    throw new InvalidDataException("Extra trailing bytes after zlib section.");
            }
            else
            {
                raw = comp;
                if ((ulong)raw.Length != meta.RawLength)
                    throw new InvalidDataException("Section raw length mismatch.");
            }

            uint actualCrc = ComputeCrc32(raw);
            if (actualCrc != meta.RawCrc32)
                throw new InvalidDataException($"Section CRC32 mismatch (expected {meta.RawCrc32:X8}, got {actualCrc:X8}).");

            return raw;
        }

        private static HashSet<string> GetColumnNames(SqliteConnection conn, string table)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = new SqliteCommand($"PRAGMA table_info(\"{table}\")", conn);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                set.Add(reader.GetString(1));
            return set;
        }

        private static void ExecuteNonQuery(SqliteConnection conn, string sql)
        {
            using var cmd = new SqliteCommand(sql, conn);
            cmd.ExecuteNonQuery();
        }

        private static readonly uint[] Crc32Table = BuildCrc32Table();

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                table[i] = c;
            }
            return table;
        }

        private static uint ComputeCrc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in data)
                crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }
    }
}
