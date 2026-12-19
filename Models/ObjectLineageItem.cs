namespace LbpArchiveToolkit.Models
{
    public sealed record ObjectLineageItem(
        long LevelId,
        string LevelName,
        string Creator,
        int ObjectCount);
}
