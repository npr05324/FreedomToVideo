namespace FreedomToVideo.Models;

/// <summary>A lightweight entry for the File → Recent files menu and welcome list.</summary>
public sealed class RecentFileItem
{
    public required string Path { get; init; }

    public string FileName => System.IO.Path.GetFileName(Path);

    public string Directory => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

    public string DisplayName => FileName;

    public string ToolTip => Path;
}
