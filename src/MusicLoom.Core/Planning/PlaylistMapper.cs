namespace MusicLoom.Core.Planning;

public static class PlaylistMapper
{
    public static IReadOnlyList<string> ParseM3u(IEnumerable<string> lines)
    {
        List<string> paths = [];
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            paths.Add(line);
        }

        return paths;
    }

    public static IEnumerable<string> ResolvePaths(IEnumerable<string> paths, string directory)
    {
        foreach (string path in paths)
        {
            string full;
            try
            {
                // MusicBee may export Windows separators in relative entries.
                // Resolve against the playlist, never the working directory.
                full = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), directory);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            yield return full;
        }
    }

    public static IReadOnlyList<string> Map(
        IEnumerable<string> sourcePaths,
        IReadOnlyDictionary<string, string> pathMapping,
        string destinationDirectory,
        string destinationPlaylistBase)
    {
        List<string> output = [];
        string basePath = NormalizeDestinationBase(destinationPlaylistBase);
        foreach (string sourcePath in sourcePaths)
        {
            if (!pathMapping.TryGetValue(sourcePath, out string? destinationPath))
            {
                continue;
            }

            output.Add(FormatDestination(destinationDirectory, destinationPath, basePath));
        }

        return output;
    }

    public static string FormatDestination(
        string directory, string destinationPath, string normalizedBase)
    {
        string relative = Path.GetRelativePath(directory, destinationPath).Replace('\\', '/');
        return normalizedBase switch
        {
            "" => relative,
            "/" => "/" + relative,
            _ => $"{normalizedBase}/{relative}",
        };
    }

    public static string NormalizeDestinationBase(
        string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string normalized =
            value.Trim()
                .Replace('\\', '/');

        while (normalized.Length > 1
            && normalized.EndsWith(
                "/",
                StringComparison.Ordinal))
        {
            normalized =
                normalized[..^1];
        }

        return normalized;
    }
}
