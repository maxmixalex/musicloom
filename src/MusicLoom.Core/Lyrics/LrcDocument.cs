using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MusicLoom.Core.Lyrics;

public sealed partial class LrcDocument
{
    // Increment when the NetEase original/translation merge algorithm
    // changes; existing merged cache entries must be re-fetched.
    public const int MergeAlgorithmVersion = 2;

    private static readonly TimeSpan MergeThreshold = TimeSpan.FromMilliseconds(450);

    public Dictionary<string, string> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<LrcLine> Lines { get; } = [];

    public static LrcDocument Parse(string? text)
    {
        LrcDocument document = new();
        if (string.IsNullOrWhiteSpace(text))
        {
            return document;
        }

        ReadOnlySpan<char> input = text;
        foreach (Range range in input.SplitAny("\r\n"))
        {
            ReadOnlySpan<char> row = input[range].Trim();
            if (row.IsEmpty) continue;

            // Most LRC rows have a single leading timestamp. Parse that
            // shape without MatchCollection, captured groups or Replace.
            // Leave arbitrary placements, metadata and multiple tags to the
            // general parser, which also handles malformed input.
            if (TryReadLeadingTime(row, out TimeSpan timestampValue, out int start))
            {
                string payload = row[start..].Trim().ToString();
                var (content, enhanced) = ParseEnhancedWords(payload);
                document.Lines.Add(new LrcLine(timestampValue, content, enhanced));
                continue;
            }

            string line = row.ToString();
            // MusicLoom's private, base64-encoded ruby extension is stored
            // ONLY in the canonical cache. Generic LRC output omits it.
            // It belongs to the immediately preceding enhanced word line.
            if (line.StartsWith("[ml-ruby:", StringComparison.Ordinal)
                && line.EndsWith(']'))
            {
                if (document.Lines.Count > 0
                    && document.Lines[^1].Words is { Count: > 0 } previous)
                {
                    try
                    {
                        byte[] encoded = Convert.FromBase64String(line[9..^1]);
                        // JsonDocument is trim/NativeAOT-safe: avoid the
                        // reflection-based JsonSerializer overloads here.
                        using var metadata = System.Text.Json.JsonDocument.Parse(encoded);
                        if (metadata.RootElement.ValueKind
                            == System.Text.Json.JsonValueKind.Array)
                        {
                            string?[] annotations = metadata.RootElement
                                .EnumerateArray()
                                .Select(static value => value.ValueKind
                                    == System.Text.Json.JsonValueKind.String
                                        ? value.GetString() : null)
                                .ToArray();
                            if (annotations.Length == previous.Count
                                && annotations.Length <= 256)
                            {
                                LrcLine last = document.Lines[^1];
                                document.Lines[^1] = last with
                                {
                                    Words = previous.Select((word, i) =>
                                        word with { Ruby = annotations[i] }).ToArray(),
                                };
                            }
                        }
                    }
                    catch (FormatException) { }
                    catch (System.Text.Json.JsonException) { }
                }
                continue;
            }

            // A whole-line reading has no trustworthy per-word alignment.
            // Preserve it above the original lyric rather than fabricating
            // karaoke timestamps or adding it as a translation row.
            if (line.StartsWith("[ml-romaji:", StringComparison.Ordinal)
                && line.EndsWith(']'))
            {
                if (document.Lines.Count > 0)
                {
                    try
                    {
                        string value = Encoding.UTF8.GetString(
                            Convert.FromBase64String(
                                line["[ml-romaji:".Length..^1]));
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            LrcLine previous = document.Lines[^1];
                            document.Lines[^1] = previous with
                            {
                                Romanization = value,
                            };
                        }
                    }
                    catch (FormatException) { }
                }
                continue;
            }

            Match metadataMatch = MetadataRegex().Match(line);
            if (metadataMatch.Success)
            {
                document.Metadata[metadataMatch.Groups[1].Value.Trim()] = metadataMatch.Groups[2].Value.Trim();
                continue;
            }

            MatchCollection timestamps = TimestampRegex().Matches(line);
            if (timestamps.Count == 0)
            {
                continue;
            }

            string lyricText = TimestampRegex().Replace(line, string.Empty).Trim();
            (string plainText, IReadOnlyList<LrcWord>? words) =
                ParseEnhancedWords(lyricText);
            foreach (Match timestamp in timestamps)
            {
                if (TryParseClock(timestamp, out var time))
                    document.Lines.Add(new LrcLine(time, plainText, words));
            }
        }

        // Preserve input order when the original and a translation share the
        // same timestamp. List.Sort is unstable and can swap those roles.
        if (IsChronological(document.Lines)) return document;
        LrcLine[] ordered = document.Lines
            .OrderBy(static line => line.Timestamp)
            .ToArray();
        document.Lines.Clear();
        document.Lines.AddRange(ordered);
        return document;
    }

    /// <summary>Shift generated output without modifying source lyrics.</summary>
    public static LrcDocument Shift(LrcDocument source, int offsetMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(source);
        LrcDocument result = new();
        long inheritedOffset = 0;
        foreach ((string key, string value) in source.Metadata)
        {
            if (string.Equals(key, "offset",
                    StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out int parsedOffset))
            {
                // Normalize an existing LRC offset into timestamps exactly
                // once, rather than double-applying it in the output player.
                inheritedOffset = parsedOffset;
                continue;
            }
            result.Metadata[key] = value;
        }
        TimeSpan shift = TimeSpan.FromMilliseconds(
            (double)offsetMilliseconds + inheritedOffset);
        result.Lines.EnsureCapacity(source.Lines.Count);
        foreach (LrcLine line in source.Lines)
        {
            if (shift == TimeSpan.Zero && line.Timestamp >= TimeSpan.Zero && line.Words is null)
            {
                // Plain lines contain only immutable data. Retain independent
                // collections so callers may edit either document safely.
                result.Lines.Add(line);
                continue;
            }
            TimeSpan timestamp = line.Timestamp + shift;
            result.Lines.Add(line with
            {
                Timestamp = timestamp < TimeSpan.Zero ? TimeSpan.Zero : timestamp,
                Words = line.Words?.Select(word => word with
                {
                    Start = word.Start + shift < TimeSpan.Zero
                        ? TimeSpan.Zero : word.Start + shift,
                    End = word.End + shift < TimeSpan.Zero
                        ? TimeSpan.Zero : word.End + shift,
                }).ToArray(),
            });
        }
        return result;
    }

    public static LrcDocument Merge(
        LrcDocument original,
        LrcDocument translated)
    {
        LrcDocument merged = new();
        foreach ((string key, string value)
            in original.Metadata)
        {
            merged.Metadata[key] = value;
        }

        foreach ((string key, string value)
            in translated.Metadata)
        {
            merged.Metadata[key] = value;
        }

        bool[] usedTranslations =
            new bool[translated.Lines.Count];

        // Parsed LRCs are sorted. Keep the old search semantics for callers
        // that assemble an out-of-order document by hand.
        bool chronological = IsChronological(original.Lines) && IsChronological(translated.Lines);
        int searchStart = 0;

        for (int originalIndex = 0;
            originalIndex
                < original.Lines.Count;
            originalIndex++)
        {
            LrcLine originalLine =
                original.Lines[
                    originalIndex];

            merged.Lines.Add(originalLine);

            // Credits, headers and deliberately empty timing markers have
            // no translated counterpart. Matching them consumed the first
            // real translation and shifted the rest of the song.
            if (string.IsNullOrWhiteSpace(originalLine.Text)
                || LooksLikeCreditLine(originalLine.Text))
            {
                continue;
            }

            LrcLine? nextOriginal = null;
            for (int next = originalIndex + 1; next < original.Lines.Count; next++)
            {
                LrcLine candidate = original.Lines[next];
                if (string.IsNullOrWhiteSpace(candidate.Text) || LooksLikeCreditLine(candidate.Text))
                    continue;
                nextOriginal = candidate;
                break;
            }

            // An expired translation cannot match any later original. It
            // still participates in the unmatched-line pass below.
            if (chronological)
            {
                while (searchStart < translated.Lines.Count
                    && originalLine.Timestamp - translated.Lines[searchStart].Timestamp > MergeThreshold)
                    searchStart++;
            }

            int bestIndex = -1;
            TimeSpan smallestDelta =
                MergeThreshold
                + TimeSpan.FromTicks(1);

            for (int i = searchStart;
                i < translated.Lines.Count;
                i++)
            {
                LrcLine translation =
                    translated.Lines[i];

                if (string.IsNullOrWhiteSpace(translation.Text)
                    || LooksLikeCreditLine(translation.Text))
                {
                    continue;
                }

                TimeSpan signedDelta =
                    translation.Timestamp
                    - originalLine.Timestamp;

                if (signedDelta
                    > MergeThreshold)
                {
                    break;
                }

                TimeSpan delta =
                    signedDelta.Duration();

                if (delta > MergeThreshold
                    || delta >= smallestDelta)
                {
                    continue;
                }

                if (nextOriginal is not null)
                {
                    TimeSpan nextDelta =
                        (translation.Timestamp
                            - nextOriginal.Timestamp)
                        .Duration();

                    if (nextDelta < delta)
                    {
                        continue;
                    }
                }

                bestIndex = i;
                smallestDelta = delta;
            }

            if (bestIndex < 0)
            {
                continue;
            }

            LrcLine best =
                translated.Lines[
                    bestIndex];

            // Some tlyric feeds repeat the original in altered punctuation
            // rather than providing a translation. Do not display those as
            // a second line.
            if (!SameLyricText(originalLine.Text, best.Text))
            {
                merged.Lines.Add(
                    best with
                    {
                        Timestamp = originalLine.Timestamp,
                    });
            }

            usedTranslations[bestIndex] = true;

            // Translation matching is monotonic. Once a later translation
            // has been paired, an even later original line cannot go back
            // and steal an earlier translation.
            searchStart =
                bestIndex + 1;
        }

        int firstOriginal = 0;
        for (int i = 0; i < translated.Lines.Count; i++)
        {
            LrcLine translation = translated.Lines[i];
            if (usedTranslations[i] || string.IsNullOrWhiteSpace(translation.Text)) continue;
            if (chronological)
            {
                while (firstOriginal < original.Lines.Count
                    && translation.Timestamp - original.Lines[firstOriginal].Timestamp > MergeThreshold)
                    firstOriginal++;
            }

            // Normalizing strings is expensive. Only compare text within
            // the same time window used for matching.
            bool duplicate = false;
            for (int j = firstOriginal; j < original.Lines.Count; j++)
            {
                LrcLine line = original.Lines[j];
                TimeSpan delta = line.Timestamp - translation.Timestamp;
                if (chronological && delta > MergeThreshold) break;
                if (delta.Duration() <= MergeThreshold
                    && !string.IsNullOrWhiteSpace(line.Text)
                    && SameLyricText(line.Text, translation.Text))
                {
                    duplicate = true;
                    break;
                }
            }
            if (!duplicate) merged.Lines.Add(translation);
        }

        // Stable ordering is required: original first, translation second.
        LrcLine[] ordered = merged.Lines
            .OrderBy(static line => line.Timestamp)
            .ToArray();
        merged.Lines.Clear();
        merged.Lines.AddRange(ordered);

        return merged;
    }

    private static bool IsChronological(List<LrcLine> lines)
    {
        for (int i = 1; i < lines.Count; i++)
            if (lines[i].Timestamp < lines[i - 1].Timestamp) return false;
        return true;
    }

    private static bool SameLyricText(
        string left,
        string right)
    {
        static string Normalize(string value)
        {
            string normalized =
                value.Normalize(NormalizationForm.FormKC);
            return new string(normalized
                .Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant)
                .ToArray());
        }

        return string.Equals(
            Normalize(left),
            Normalize(right),
            StringComparison.Ordinal);
    }

    public static bool LooksLikeCreditLine(
        string text)
    {
        int asciiColon =
            text.IndexOf(':');
        int fullWidthColon =
            text.IndexOf('：');

        int colon =
            asciiColon < 0
                ? fullWidthColon
                : fullWidthColon < 0
                    ? asciiColon
                    : Math.Min(
                        asciiColon,
                        fullWidthColon);

        if (colon <= 0 || colon > 24)
        {
            return false;
        }

        string label =
            text[..colon].Trim();

        return CreditLabels.Contains(
            label);
    }

    private static readonly HashSet<string>
        CreditLabels =
            new(
                [
                    "器乐",
                    "演奏",
                    "作词",
                    "作詞",
                    "词",
                    "詞",
                    "作曲",
                    "曲",
                    "编曲",
                    "編曲",
                    "制作",
                    "制作人",
                    "演唱",
                    "和声",
                    "和聲",
                    "吉他",
                    "贝斯",
                    "貝斯",
                    "鼓",
                    "键盘",
                    "鍵盤",
                    "弦乐",
                    "弦楽",
                    "混音",
                    "母带",
                    "母帶",
                    "录音",
                    "錄音",
                    "监制",
                    "監製",
                    "lyrics",
                    "lyricist",
                    "composer",
                    "arranger",
                    "arrangement",
                    "instrumental",
                    "guitar",
                    "bass",
                    "drums",
                    "keyboard",
                    "producer",
                    "mix",
                    "mixing",
                    "mastering",
                    "recording",
                ],
                StringComparer.OrdinalIgnoreCase);

    public override string ToString() => Serialize(includeRuby: true);

    /// <summary>
    /// Standard LRC for destination sidecars and audio tags. Internal ruby
    /// annotations do not leak into players that cannot interpret them.
    /// </summary>
    public string ToStandardLrcString() => Serialize(includeRuby: false);

    /// <summary>
    /// Materialize human-readable romanization as separately timestamped
    /// LRC rows ONLY when the user opts into target synchronization.
    /// Canonical lyrics, their ruby annotations and the database remain
    /// unchanged, and normal exports never leak MusicLoom private tags.
    /// </summary>
    public LrcDocument ForSynchronization(bool includeRomanization)
    {
        if (!includeRomanization) return this;
        LrcDocument output = new();
        foreach ((string key, string value) in Metadata)
            output.Metadata[key] = value;
        foreach (LrcLine line in Lines)
        {
            output.Lines.Add(line);
            string? reading = line.Romanization;
            if (string.IsNullOrWhiteSpace(reading)
                && line.Words is { Count: > 0 } words
                && words.Any(static word => !string.IsNullOrWhiteSpace(word.Ruby)))
            {
                reading = string.Join(" ", words
                    .Select(static word => word.Ruby?.Trim())
                    .Where(static word => !string.IsNullOrWhiteSpace(word)));
            }
            if (!string.IsNullOrWhiteSpace(reading))
                output.Lines.Add(new LrcLine(line.Timestamp, reading));
        }
        return output;
    }

    private string Serialize(bool includeRuby)
    {
        StringBuilder builder = new(16 + 32 * Math.Min(2048, Lines.Count));
        foreach ((string key, string value) in Metadata)
            builder.Append('[').Append(key).Append(':').Append(value).Append("]\n");

        foreach (LrcLine line in Lines)
        {
            line.AppendTo(builder);
            builder.Append('\n');
            if (includeRuby && line.Words is { Count: > 0 and <= 256 } words
                && words.Any(static word => !string.IsNullOrWhiteSpace(word.Ruby)))
            {
                using MemoryStream buffer = new();
                using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
                {
                    writer.WriteStartArray();
                    foreach (LrcWord word in words)
                    {
                        if (word.Ruby is null) writer.WriteNullValue();
                        else writer.WriteStringValue(word.Ruby);
                    }
                    writer.WriteEndArray();
                    writer.Flush();
                }
                string marker = Convert.ToBase64String(buffer.ToArray());
                builder.Append("[ml-ruby:").Append(marker).Append("]\n");
            }
            if (includeRuby && !string.IsNullOrWhiteSpace(line.Romanization))
            {
                string marker = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(line.Romanization));
                builder.Append("[ml-romaji:").Append(marker).Append("]\n");
            }
        }
        while (builder.Length > 0 && builder[^1] == '\n') builder.Length--;
        return builder.ToString();
    }

    private static (string Text, IReadOnlyList<LrcWord>? Words)
        ParseEnhancedWords(string content)
    {
        if (!content.Contains('<')) return (content, null);
        MatchCollection marks = EnhancedTimestampRegex().Matches(content);
        if (marks.Count == 0)
        {
            return (content, null);
        }

        List<LrcWord> words = [];
        // A closing time marker has no following text. The marker's
        // absolute time still supplies the preceding word's end time.
        for (int i = 0; i < marks.Count; i++)
        {
            Match current = marks[i];
            int contentStart = current.Index + current.Length;
            int contentEnd = i + 1 < marks.Count
                ? marks[i + 1].Index : content.Length;
            string text = content[contentStart..contentEnd];
            if (i == 0 && current.Index > 0)
            {
                text = content[..current.Index] + text;
            }
            if (text.Length == 0)
            {
                continue;
            }

            if (!TryParseClock(current, out TimeSpan start))
                return (EnhancedTimestampRegex().Replace(content, ""), null);
            TimeSpan end = start;
            if (i + 1 < marks.Count && !TryParseClock(marks[i + 1], out end))
                return (EnhancedTimestampRegex().Replace(content, ""), null);
            words.Add(new LrcWord(start, end < start ? start : end, text));
        }

        return words.Count > 0
            ? (string.Concat(words.Select(static word => word.Text)),
                words.ToArray())
            : (EnhancedTimestampRegex().Replace(content, ""), null);
    }

    private static bool TryReadLeadingTime(ReadOnlySpan<char> row, out TimeSpan time, out int start)
    {
        time = default;
        start = 0;
        if (row.Length < 10 || row[0] != '[' || row[1..].Contains('[')) return false;
        int colon = row.IndexOf(':');
        if (colon < 3 || colon > row.Length - 7 || row[colon + 3] != '.') return false;
        int digits = row[colon + 6] == ']' ? 2 : 3;
        int end = colon + 4 + digits;
        if (end >= row.Length || row[end] != ']') return false;
        // int.TryParse accepts trailing NULs. Require the same ASCII digits
        // as the timestamp groups accepted by the invariant integer parser.
        ReadOnlySpan<char> minutes = row[1..colon];
        ReadOnlySpan<char> seconds = row.Slice(colon + 1, 2);
        ReadOnlySpan<char> fraction = row.Slice(colon + 4, digits);
        if (minutes.ContainsAnyExceptInRange('0', '9')
            || seconds.ContainsAnyExceptInRange('0', '9')
            || fraction.ContainsAnyExceptInRange('0', '9')
            || !int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out int m))
            return false;

        int s = (seconds[0] - '0') * 10 + (seconds[1] - '0');
        int ms = (fraction[0] - '0') * 100 + (fraction[1] - '0') * 10
            + (digits == 3 ? fraction[2] - '0' : 0);
        time = TimeSpan.FromTicks((m * 60_000L + s * 1000 + ms) * TimeSpan.TicksPerMillisecond);
        start = end + 1;
        return true;
    }

    private static bool TryParseClock(Match time, out TimeSpan value)
    {
        value = default;
        if (!int.TryParse(time.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
            || !int.TryParse(time.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
            || !int.TryParse(time.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int millis))
            return false;
        if (time.Groups[3].Length == 2) millis *= 10;
        value = TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds)
            + TimeSpan.FromMilliseconds(millis);
        return true;
    }

    [GeneratedRegex(@"\[(\d{2,}):(\d{2})\.(\d{2,3})\]", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"<(\d{2,}):(\d{2})\.(\d{2,3})>", RegexOptions.CultureInvariant)]
    private static partial Regex EnhancedTimestampRegex();

    [GeneratedRegex(@"\[(ti|ar|al|by|offset):(.*?)\]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MetadataRegex();
}

/// <summary>
/// Word timing is optional; the canonical plain line remains in Text.
/// Enhanced LRC serializes each word's absolute start and a final end tag.
/// </summary>
public sealed record LrcWord(TimeSpan Start, TimeSpan End, string Text,
    string? Ruby = null);

public sealed record LrcLine(
    TimeSpan Timestamp,
    string Text,
    IReadOnlyList<LrcWord>? Words = null,
    string? Romanization = null)
{
    public override string ToString()
    {
        StringBuilder builder = new();
        AppendTo(builder);
        return builder.ToString();
    }

    internal void AppendTo(StringBuilder builder)
    {
        AppendTag(builder, Timestamp, '[', ']');
        if (Words is not { Count: > 0 })
        {
            builder.Append(Text);
            return;
        }

        foreach (LrcWord word in Words)
        {
            AppendTag(builder, word.Start, '<', '>');
            builder.Append(word.Text);
        }
        AppendTag(builder, Words[^1].End, '<', '>');
    }

    private static void AppendTag(StringBuilder builder, TimeSpan time, char left, char right)
    {
        long value = Math.Max(0, (long)time.TotalMilliseconds);
        builder.Append(CultureInfo.InvariantCulture,
            $"{left}{value / 60_000:D2}:{value / 1_000 % 60:D2}.{value % 1_000:D3}{right}");
    }
}
