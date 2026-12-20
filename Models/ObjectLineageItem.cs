using System;

namespace LbpArchiveToolkit.Models
{
    public sealed record ObjectLineageItem(
        long LevelId,
        string LevelName,
        string Creator,
        int ObjectCount)
    {
        public bool HasKnownCreator =>
            !string.IsNullOrWhiteSpace(Creator) &&
            !string.Equals(Creator, "Unknown", StringComparison.OrdinalIgnoreCase);

        public string? KnownCreator => HasKnownCreator ? Creator : null;
    }
}
