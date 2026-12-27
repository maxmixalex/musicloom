using MusicLoom.Core.Configuration;
using MusicLoom.Core.Lyrics;

namespace MusicLoom.Core.Scanning;

internal static class OutputConflicts
{
    // Report all participants, including the first and any already-synced
    // owner. Picking a winner would depend on parallel copy completion order.
    public static Dictionary<int, string> Find(
        IReadOnlyList<PlanEntry> entries, MusicLoomSettings settings)
    {
        bool sidecars = settings.Organizer.Lyrics.Enabled
            && LyricsStorageModes.Normalize(settings.Organizer.Lyrics.StorageMode) == LyricsStorageModes.Sidecar;
        Dictionary<string, int> owners = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, string> conflicts = [];
        for (int i = 0; i < entries.Count; i++)
        {
            PlanEntry entry = entries[i];
            if (entry.Status == PlanEntryStatus.Error || entry.DestinationPath is null) continue;
            string path = Path.GetFullPath(entry.DestinationPath);
            Claim(path, i);
            if (sidecars) Claim(SidecarLrcLyricsWriter.GetSidecarPath(path), i);
        }
        return conflicts;

        void Claim(string path, int index)
        {
            if (owners.TryAdd(path, index)) return;
            conflicts.TryAdd(owners[path], path);
            conflicts.TryAdd(index, path);
        }
    }
}
