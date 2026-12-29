using System.Data;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Sql.ModuleOutline;

namespace SqlServerMcp.Sql;

internal static class ModuleSlices
{
    private const int DefaultModuleContextLines = 3;

    internal const int MaxModuleContextLines = 50;

    internal static int? GetModuleDefinitionEffectiveLimit(string reason, int maxRows)
    {
        return string.Equals(reason, "full", StringComparison.OrdinalIgnoreCase)
            ? null
            : Math.Clamp(maxRows, 1, 5000);
    }

    internal static ModuleDefinitionSlice BuildModuleDefinitionSlice(
        string definition,
        string? keyword,
        int? startLine,
        int? endLine,
        int? contextLines,
        int maxLines,
        bool includeLineNumbers = false)
    {
        return BuildModuleDefinitionSlice(
            definition,
            keyword,
            null,
            startLine,
            endLine,
            contextLines,
            null,
            null,
            null,
            null,
            true,
            maxLines,
            includeLineNumbers);
    }

    internal static ModuleDefinitionSlice BuildModuleDefinitionSlice(
        string definition,
        string? keyword,
        string[]? keywords,
        int? startLine,
        int? endLine,
        int? contextLines,
        int? beforeLines,
        int? afterLines,
        int? maxMatches,
        int? occurrence,
        bool collapseOverlaps,
        int maxLines,
        bool includeLineNumbers = false)
    {
        var lines = SplitDefinitionLines(definition);
        var totalLines = lines.Length;
        const int keywordLimit = 20;
        var searchTerms = new[] { keyword }
            .Concat(keywords ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(keywordLimit + 1)
            .ToArray();
        var keywordsTruncated = searchTerms.Length > keywordLimit;
        if (keywordsTruncated)
            searchTerms = searchTerms[..keywordLimit];
        var hasLineRange = startLine.HasValue || endLine.HasValue;
        var effectiveMaxLines = Math.Clamp(maxLines, 1, 5000);
        var effectiveContextLines = Math.Clamp(contextLines ?? DefaultModuleContextLines, 0, MaxModuleContextLines);
        var effectiveBeforeLines = Math.Clamp(beforeLines ?? effectiveContextLines, 0, MaxModuleContextLines);
        var effectiveAfterLines = Math.Clamp(afterLines ?? effectiveContextLines, 0, MaxModuleContextLines);
        var effectiveMaxMatches = Math.Clamp(maxMatches ?? 100, 1, 1000);
        ValidateModuleSelection(false, keyword, keywords, startLine, endLine, occurrence);

        ModuleDefinitionSlice slice;
        int? totalMatchingLines = null;
        if (hasLineRange)
        {
            var start = startLine ?? 1;
            var end = endLine ?? totalLines;
            if (start > totalLines)
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Module definition line range starts after the final line.",
                    $"lineCount={totalLines}, startLine={start}",
                    "Use a startLine within the returned lineCount.");
            }

            end = Math.Min(end, totalLines);
            slice = BuildSlice(
                lines,
                [(start, end)],
                searchTerms,
                totalLines,
                "line_range",
                effectiveContextLines,
                effectiveMaxLines,
                true,
                includeLineNumbers);
        }
        else if (searchTerms.Length > 0)
        {
            var matchingLines = new List<int>();
            for (var i = 0; i < lines.Length; i++)
            {
                if (searchTerms.Any(term => lines[i].Contains(term, StringComparison.OrdinalIgnoreCase)))
                {
                    matchingLines.Add(i + 1);
                }
            }

            totalMatchingLines = matchingLines.Count;
            var selectedMatches = occurrence.HasValue
                ? matchingLines.Skip(occurrence.Value - 1).Take(1).ToArray()
                : matchingLines.Take(effectiveMaxMatches).ToArray();
            var ranges = selectedMatches
                .Select(lineNumber => (
                    Math.Max(1, lineNumber - effectiveBeforeLines),
                    Math.Min(totalLines, lineNumber + effectiveAfterLines)))
                .ToArray();

            slice = BuildSlice(
                lines,
                ranges,
                searchTerms,
                totalLines,
                searchTerms.Length == 1 ? "keyword" : "keywords",
                effectiveContextLines,
                effectiveMaxLines,
                collapseOverlaps,
                includeLineNumbers);
        }
        else
        {
            slice = BuildSlice(
                lines,
                [(1, totalLines)],
                [],
                totalLines,
                "full",
                effectiveContextLines,
                totalLines,
                true,
                includeLineNumbers);
        }

        // occurrence selects one hit from the entire scan, independently of maxMatches.
        var matchesTruncated = !occurrence.HasValue && totalMatchingLines > effectiveMaxMatches;
        return slice with
        {
            // Capture the line budget before keyword and match limits also set Truncated.
            NextRangeStart = hasLineRange && slice.Truncated ? slice.EndLine + 1 : null,
            Keywords = searchTerms,
            KeywordsTruncated = keywordsTruncated,
            BeforeLines = effectiveBeforeLines,
            AfterLines = effectiveAfterLines,
            MaxMatches = totalMatchingLines.HasValue && !occurrence.HasValue ? effectiveMaxMatches : null,
            TotalMatchingLines = totalMatchingLines,
            MatchesTruncated = matchesTruncated,
            Truncated = slice.Truncated || keywordsTruncated || matchesTruncated
        };
    }

    private static ModuleDefinitionSlice BuildSlice(
        string[] allLines,
        IReadOnlyList<(int Start, int End)> ranges,
        IReadOnlyList<string> keywords,
        int totalLines,
        string reason,
        int contextLines,
        int maxLines,
        bool collapseOverlaps,
        bool includeLineNumbers)
    {
        var effectiveRanges = collapseOverlaps
            ? MergeLineRanges(ranges)
            : ranges.OrderBy(range => range.Start).ThenBy(range => range.End).ToArray();
        var slices = new List<ModuleDefinitionSliceSegment>();
        var matchedLines = new List<int>();
        var outputParts = new List<string>();
        var selectedLineCount = 0;
        int? firstLine = null;
        int? lastLine = null;
        var truncated = false;
        ModuleDefinitionSliceSegment? previousSlice = null;

        foreach (var range in effectiveRanges)
        {
            var segmentLines = new List<string>();
            int? segStart = null;
            int? segEnd = null;
            for (var lineNumber = range.Start; lineNumber <= range.End; lineNumber++)
            {
                if (selectedLineCount >= maxLines)
                {
                    truncated = true;
                    break;
                }

                var text = allLines[lineNumber - 1];
                selectedLineCount++;
                firstLine = firstLine.HasValue ? Math.Min(firstLine.Value, lineNumber) : lineNumber;
                lastLine = lastLine.HasValue ? Math.Max(lastLine.Value, lineNumber) : lineNumber;
                segStart ??= lineNumber;
                segEnd = lineNumber;
                segmentLines.Add(includeLineNumbers ? $"{lineNumber}: {text}" : text);

                if (keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                {
                    matchedLines.Add(lineNumber);
                }
            }

            if (segmentLines.Count > 0)
            {
                var segment = new ModuleDefinitionSliceSegment(segStart!.Value, segEnd!.Value, segmentLines.Count);
                if (previousSlice is not null)
                {
                    var separator = segment.StartLine > previousSlice.EndLine + 1
                        ? $"-- ... omitted lines {previousSlice.EndLine + 1}-{segment.StartLine - 1} ..."
                        : $"-- ... next selected slice starts at line {segment.StartLine} ...";
                    outputParts.Add(separator);
                }

                outputParts.Add(string.Join(Environment.NewLine, segmentLines));
                slices.Add(segment);
                previousSlice = segment;
            }

            if (truncated)
            {
                break;
            }
        }

        var isPartial = reason != "full" || truncated;
        var returnedDefinition = outputParts.Count == 0
            ? string.Empty
            : string.Join(Environment.NewLine, outputParts);
        return new ModuleDefinitionSlice(
            returnedDefinition,
            totalLines,
            firstLine,
            lastLine,
            selectedLineCount,
            isPartial,
            truncated,
            reason,
            contextLines,
            matchedLines.Distinct().ToArray(),
            isPartial ? slices.ToArray() : []);
    }

    private static IReadOnlyList<(int Start, int End)> MergeLineRanges(IReadOnlyList<(int Start, int End)> ranges)
    {
        if (ranges.Count == 0)
        {
            return [];
        }

        var ordered = ranges
            .OrderBy(range => range.Start)
            .ThenBy(range => range.End)
            .ToArray();
        var merged = new List<(int Start, int End)> { ordered[0] };

        foreach (var range in ordered.Skip(1))
        {
            var previous = merged[^1];
            if (range.Start <= previous.End + 1)
            {
                merged[^1] = (previous.Start, Math.Max(previous.End, range.End));
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    internal static string[] SplitDefinitionLines(string definition)
    {
        var normalized = definition.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        return normalized.Length == 0
            ? [string.Empty]
            : normalized.Split('\n');
    }
}
