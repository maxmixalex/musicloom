namespace MusicLoom.Core.Configuration;

public static class LibraryPathSafety
{
    public static void Validate(MusicLoomSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (string.IsNullOrWhiteSpace(
                settings.Path.SourceDirectory))
        {
            throw new InvalidDataException(
                "Source library path must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(
                settings.Path.DestinationDirectory))
        {
            throw new InvalidDataException(
                "Destination library path must not be empty.");
        }

        string source =
            Normalize(settings.Path.SourceDirectory);
        string destination =
            Normalize(settings.Path.DestinationDirectory);
        ValidateRoots(source, destination);
        ValidateRoots(ResolveDirectory(source), ResolveDirectory(destination));
    }

    private static void ValidateRoots(string source, string destination)
    {
        StringComparison comparison = PathComparison;
        if (string.Equals(
                source,
                destination,
                comparison))
        {
            throw new InvalidDataException(
                "Source and destination libraries must be different directories.");
        }

        if (IsInside(destination, source, comparison))
        {
            throw new InvalidDataException(
                "Destination library must not be inside the source library. " +
                "That would cause MusicLoom to rescan its own output.");
        }

        if (IsInside(source, destination, comparison))
        {
            throw new InvalidDataException(
                "Source library must not be inside the destination library. " +
                "That layout could place generated output back inside the source tree.");
        }
    }

    public static void ValidateStatePath(
        MusicLoomSettings settings,
        string statePath)
    {
        Validate(settings);

        if (string.IsNullOrWhiteSpace(statePath))
        {
            throw new InvalidDataException(
                "Incremental state path must not be empty.");
        }

        string source =
            Normalize(settings.Path.SourceDirectory);
        string state = Path.GetFullPath(statePath);
        ValidateStateLocation(source, state);
        if (new FileInfo(state).LinkTarget is not null)
            throw new InvalidDataException("Incremental state must not be a symbolic link.");
        string? parent = Path.GetDirectoryName(state);
        if (parent is not null)
            ValidateStateLocation(ResolveDirectory(source),
                Path.Combine(ResolveDirectory(parent), Path.GetFileName(state)));
    }

    private static void ValidateStateLocation(string source, string state)
    {
        StringComparison comparison = PathComparison;

        if (string.Equals(
                state,
                source,
                comparison)
            || IsInside(state, source, comparison))
        {
            throw new InvalidDataException(
                "Incremental state must not be stored inside the source library. " +
                "Live sync never writes into the source tree.");
        }
    }

    // GetFullPath only resolves lexical components. Follow existing links
    // in either root, including a linked parent of a not-yet-created target.
    private static string ResolveDirectory(string path, int hops = 0)
    {
        if (hops > 40) throw new InvalidDataException("Too many directory links.");
        DirectoryInfo directory = new(path);
        if (directory.Parent is null) return directory.FullName;
        string parent = ResolveDirectory(directory.Parent.FullName, hops);
        string resolved = Path.Combine(parent, directory.Name);
        if (new DirectoryInfo(resolved).LinkTarget is not string link) return resolved;
        return ResolveDirectory(Normalize(Path.GetFullPath(link, parent)), hops + 1);
    }

    // Never follow a link beneath the output root into another collection
    // when editing tags, copying a file or cleaning up a previous path.
    internal static void ValidateOutput(string root, string path)
    {
        string full = Normalize(path);
        string boundary = Normalize(root);
        if (!IsInside(full, boundary, PathComparison))
            throw new InvalidDataException($"Output path is outside the destination library: {path}");
        if (new FileInfo(full).LinkTarget is not null)
            throw new InvalidDataException($"Output is a symbolic link: {path}");

        for (DirectoryInfo? parent = Directory.GetParent(full);
             parent is not null && !string.Equals(parent.FullName, boundary, PathComparison);
             parent = parent.Parent)
        {
            if (parent.LinkTarget is not null)
                throw new InvalidDataException($"Output directory is a link: {parent.FullName}");
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static bool IsInside(
        string candidate,
        string parent,
        StringComparison comparison)
    {
        string prefix = Path.EndsInDirectorySeparator(parent)
            ? parent : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, comparison);
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(path));
}
