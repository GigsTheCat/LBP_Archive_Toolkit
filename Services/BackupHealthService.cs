using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using LbpArchiveToolkit.Utils;

namespace LbpArchiveToolkit.Services
{
    public sealed record BackupHealthReport(
        bool IsReadable,
        int TotalAssets,
        IReadOnlyList<string> MissingHashes,
        string? ErrorMessage = null)
    {
        public bool IsHealthy => IsReadable && MissingHashes.Count == 0;
    }

    /// <summary>
    /// Offline integrity check for a local backup: reads the FAR4 archive once and reports
    /// which hashes referenced by resources (via <see cref="SltbProcessor.GetDependenciesFast"/>)
    /// are absent from the archive. Never throws for corrupt archives; cancellation propagates.
    /// </summary>
    public static class BackupHealthService
    {
        public static BackupHealthReport Inspect(string bkpDir, CancellationToken token = default)
        {
            try
            {
                var (_, _, _, sltHash, hashes) = Far4Archive.ReadSaveArchive(bkpDir, token);
                return InspectHashes(hashes, sltHash, token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new BackupHealthReport(false, 0, Array.Empty<string>(), ex.Message);
            }
        }

        /// <summary>
        /// Health check over an already-read archive, so callers can inspect the hashes from
        /// the single <see cref="Far4Archive.ReadSaveArchive"/> they already performed.
        /// Cancellation propagates as <see cref="OperationCanceledException"/>.
        /// </summary>
        public static BackupHealthReport InspectHashes(
            IReadOnlyDictionary<string, byte[]> hashes,
            byte[] sltHash,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();

            var present = new HashSet<string>(hashes.Keys.Select(k => k.ToLowerInvariant()), StringComparer.Ordinal);
            string sltHashHex = Convert.ToHexStringLower(sltHash);
            if (!present.Contains(sltHashHex))
                return new BackupHealthReport(false, hashes.Count, Array.Empty<string>(), "Archive is missing its root SLTb entry.");
            var missing = new HashSet<string>(StringComparer.Ordinal);

            foreach (var kvp in hashes)
            {
                token.ThrowIfCancellationRequested();
                foreach (string dep in SltbProcessor.GetDependenciesFast(kvp.Value))
                {
                    if (dep.Length <= 8) continue; // GUID reference, not a hash asset.
                    string normalized = dep.ToLowerInvariant();
                    if (!present.Contains(normalized))
                        missing.Add(normalized);
                }
            }

            List<string> missingList = missing.OrderBy(x => x, StringComparer.Ordinal).ToList();
            return new BackupHealthReport(true, hashes.Count, missingList);
        }
    }
}
