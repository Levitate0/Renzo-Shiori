namespace RenzoBackend.Models.Enums;

public enum ArchiveResult
{
    Fine,
    NotAnArchive,
    NoImages,
    NotFound,
    /// <summary>The file is there but couldn't be read (I/O or permission error): never deleted on.</summary>
    Unreadable,
}