using System.Data;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Sql.ModuleSlices;

namespace SqlServerMcp.Sql;

internal static class ModuleDiff
{
    internal const string DiffModeHint = "Use diffMode 'summary', 'compact', or 'full'.";

    private const int MaxDiffSyncLookahead = 200;

    private const int DefaultCompactDiffHunks = 8;

    private const int DefaultCompactDiffLinesPerSide = 120;

    private const int MaxConfiguredDiffHunks = 50;

    private const int MaxConfiguredDiffLinesPerSide = 1000;

    internal static DiffOutputOptions BuildDiffOutputOptions(
        int? contextLines,
        string? diffMode,
        int? maxHunks,
        int? maxDiffLinesPerSide)
    {
        var mode = string.IsNullOrWhiteSpace(diffMode)
            ? "compact"
            : diffMode.Trim().ToLowerInvariant();
        if (mode is not ("summary" or "compact" or "full"))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid diffMode.",
                diffMode,
                DiffModeHint);
        }

        var defaultMaxHunks = mode == "full" ? MaxConfiguredDiffHunks : DefaultCompactDiffHunks;
        var defaultMaxLines = mode == "full" ? MaxConfiguredDiffLinesPerSide : DefaultCompactDiffLinesPerSide;
        var effectiveMaxHunks = Math.Clamp(maxHunks ?? defaultMaxHunks, 1, MaxConfiguredDiffHunks);
        var effectiveMaxLines = Math.Clamp(maxDiffLinesPerSide ?? defaultMaxLines, 0, MaxConfiguredDiffLinesPerSide);
        var includeLines = mode != "summary" && effectiveMaxLines > 0;

        return new DiffOutputOptions(
            mode,
            Math.Clamp(contextLines ?? 5, 0, MaxModuleContextLines),
            effectiveMaxHunks,
            effectiveMaxLines,
            includeLines);
    }

    internal static ModuleChangedLineSummary BuildChangedLineSummary(ModuleFileDiff diff)
    {
        return new ModuleChangedLineSummary(
            diff.DatabaseChangedLineCount,
            diff.FileChangedLineCount,
            diff.Hunks.Sum(hunk => hunk.DatabaseLines.Length + hunk.FileLines.Length));
    }

    internal static ModuleFileDiff BuildLineDiff(string databaseDefinition, string fileText, int contextLines)
    {
        return BuildLineDiff(
            databaseDefinition,
            fileText,
            new DiffOutputOptions(
                "compact",
                Math.Clamp(contextLines, 0, MaxModuleContextLines),
                DefaultCompactDiffHunks,
                DefaultCompactDiffLinesPerSide,
                true));
    }

    internal static ModuleFileDiff BuildLineDiff(string databaseDefinition, string fileText, DiffOutputOptions options)
    {
        var databaseLines = SplitDefinitionLines(databaseDefinition);
        var fileLines = SplitDefinitionLines(fileText);
        var segments = BuildDiffChangeSegments(databaseLines, fileLines);
        if (segments.Count == 0)
        {
            return new ModuleFileDiff(true, null, 0, 0, options.Mode, false, 0, 0, 0, []);
        }

        var hunks = segments
            .Select(segment => BuildDiffHunk(databaseLines, fileLines, segment, options))
            .ToArray();
        var visibleHunks = hunks.Take(options.MaxHunks).ToArray();
        var omittedHunkCount = Math.Max(0, hunks.Length - visibleHunks.Length);
        var linesTruncated = visibleHunks.Any(hunk => hunk.DatabaseLinesTruncated || hunk.FileLinesTruncated);

        return new ModuleFileDiff(
            false,
            segments.Min(segment => Math.Min(segment.DatabaseDisplayLine, segment.FileDisplayLine)),
            segments.Sum(segment => segment.DatabaseChangedLineCount),
            segments.Sum(segment => segment.FileChangedLineCount),
            options.Mode,
            omittedHunkCount > 0 || linesTruncated,
            hunks.Length,
            visibleHunks.Length,
            omittedHunkCount,
            visibleHunks);
    }

    internal static ModuleFileDiff BuildLineDiff(
        string databaseDefinition,
        string fileText,
        int? contextLines,
        string? diffMode,
        int? maxHunks,
        int? maxDiffLinesPerSide)
    {
        return BuildLineDiff(
            databaseDefinition,
            fileText,
            BuildDiffOutputOptions(contextLines, diffMode, maxHunks, maxDiffLinesPerSide));
    }

    internal static List<DiffChangeSegment> BuildDiffChangeSegments(string[] databaseLines, string[] fileLines)
    {
        var segments = new List<DiffChangeSegment>();
        var databaseIndex = 0;
        var fileIndex = 0;

        while (databaseIndex < databaseLines.Length || fileIndex < fileLines.Length)
        {
            if (databaseIndex < databaseLines.Length
                && fileIndex < fileLines.Length
                && string.Equals(databaseLines[databaseIndex], fileLines[fileIndex], StringComparison.Ordinal))
            {
                databaseIndex++;
                fileIndex++;
                continue;
            }

            var databaseStart = databaseIndex;
            var fileStart = fileIndex;
            var sync = FindNextDiffSync(databaseLines, fileLines, databaseIndex, fileIndex);
            if (sync is null)
            {
                segments.Add(new DiffChangeSegment(databaseStart, databaseLines.Length - 1, fileStart, fileLines.Length - 1));
                break;
            }

            segments.Add(new DiffChangeSegment(databaseStart, sync.Value.DatabaseIndex - 1, fileStart, sync.Value.FileIndex - 1));
            databaseIndex = sync.Value.DatabaseIndex;
            fileIndex = sync.Value.FileIndex;
        }

        return segments
            .Where(segment => segment.DatabaseChangedLineCount > 0 || segment.FileChangedLineCount > 0)
            .ToList();
    }

    private static (int DatabaseIndex, int FileIndex)? FindNextDiffSync(
        string[] databaseLines,
        string[] fileLines,
        int databaseIndex,
        int fileIndex)
    {
        var maxDatabaseIndex = Math.Min(databaseLines.Length - 1, databaseIndex + MaxDiffSyncLookahead);
        var maxFileIndex = Math.Min(fileLines.Length - 1, fileIndex + MaxDiffSyncLookahead);
        for (var offset = 1; offset <= MaxDiffSyncLookahead; offset++)
        {
            var candidateDatabaseIndex = databaseIndex + offset;
            if (candidateDatabaseIndex <= maxDatabaseIndex
                && fileIndex < fileLines.Length
                && IsDiffSyncLine(databaseLines[candidateDatabaseIndex])
                && string.Equals(databaseLines[candidateDatabaseIndex], fileLines[fileIndex], StringComparison.Ordinal))
            {
                return (candidateDatabaseIndex, fileIndex);
            }

            var candidateFileIndex = fileIndex + offset;
            if (candidateFileIndex <= maxFileIndex
                && databaseIndex < databaseLines.Length
                && IsDiffSyncLine(fileLines[candidateFileIndex])
                && string.Equals(databaseLines[databaseIndex], fileLines[candidateFileIndex], StringComparison.Ordinal))
            {
                return (databaseIndex, candidateFileIndex);
            }
        }

        (int DatabaseIndex, int FileIndex)? best = null;
        var bestDistance = int.MaxValue;
        for (var i = databaseIndex + 1; i <= maxDatabaseIndex; i++)
        {
            if (!IsDiffSyncLine(databaseLines[i]))
            {
                continue;
            }

            for (var j = fileIndex + 1; j <= maxFileIndex; j++)
            {
                if (!string.Equals(databaseLines[i], fileLines[j], StringComparison.Ordinal))
                {
                    continue;
                }

                var distance = (i - databaseIndex) + (j - fileIndex);
                if (distance < bestDistance)
                {
                    best = (i, j);
                    bestDistance = distance;
                }
            }
        }

        return best;
    }

    private static bool IsDiffSyncLine(string line)
    {
        return line.Trim().Length > 2;
    }

    private static ModuleFileDiffHunk BuildDiffHunk(
        string[] databaseLines,
        string[] fileLines,
        DiffChangeSegment segment,
        DiffOutputOptions options)
    {
        var databaseRange = BuildHunkRange(databaseLines.Length, segment.DatabaseStartLine, segment.DatabaseEndLine, options.ContextLines);
        var fileRange = BuildHunkRange(fileLines.Length, segment.FileStartLine, segment.FileEndLine, options.ContextLines);

        var databaseDiffLines = BuildDiffLines(
            databaseLines,
            databaseRange.Start,
            databaseRange.End,
            segment.DatabaseStartLine,
            segment.DatabaseEndLine,
            options.IncludeLines,
            options.MaxDiffLinesPerSide,
            out var databaseLinesTruncated);
        var fileDiffLines = BuildDiffLines(
            fileLines,
            fileRange.Start,
            fileRange.End,
            segment.FileStartLine,
            segment.FileEndLine,
            options.IncludeLines,
            options.MaxDiffLinesPerSide,
            out var fileLinesTruncated);

        return new ModuleFileDiffHunk(
            databaseRange.Start,
            databaseRange.End,
            fileRange.Start,
            fileRange.End,
            databaseLinesTruncated,
            fileLinesTruncated,
            databaseDiffLines,
            fileDiffLines);
    }

    private static (int Start, int End) BuildHunkRange(int lineCount, int changedStart, int changedEnd, int contextLines)
    {
        if (lineCount == 0)
        {
            return (1, 0);
        }

        if (changedStart <= changedEnd)
        {
            return (
                Math.Max(1, changedStart - contextLines),
                Math.Min(lineCount, changedEnd + contextLines));
        }

        var anchor = Math.Clamp(changedStart, 1, lineCount);
        return (
            Math.Max(1, anchor - contextLines),
            Math.Min(lineCount, anchor + contextLines));
    }

    private static ModuleFileDiffLine[] BuildDiffLines(
        string[] lines,
        int startLine,
        int endLine,
        int changedStart,
        int changedEnd,
        bool includeLines,
        int maxDiffLinesPerSide,
        out bool truncated)
    {
        truncated = false;
        if (!includeLines)
        {
            return [];
        }

        if (lines.Length == 0 || startLine > endLine)
        {
            return [];
        }

        var result = new List<ModuleFileDiffLine>();
        for (var lineNumber = startLine; lineNumber <= endLine; lineNumber++)
        {
            if (result.Count >= maxDiffLinesPerSide)
            {
                truncated = true;
                break;
            }

            result.Add(new ModuleFileDiffLine(
                lineNumber,
                lines[lineNumber - 1],
                lineNumber >= changedStart && lineNumber <= changedEnd));
        }

        return result.ToArray();
    }
}
