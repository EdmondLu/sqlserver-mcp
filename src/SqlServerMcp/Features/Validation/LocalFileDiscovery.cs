using System.Text;
using System.Text.RegularExpressions;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Features.Validation;

internal static class LocalFileDiscovery
{
    private const int DefaultCandidateLimit = 10;
    private const int MaxCandidateLimit = 50;
    private const int ScanLimit = 20_000;
    private static readonly HashSet<string> SkippedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", ".vs", "bin", "obj", "node_modules", "packages"
    };

    internal static object Discover(
        string root,
        string schema,
        string name,
        string[]? patterns,
        string[]? excludePatterns,
        int? maxCandidates,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = ResolveRoot(root);
        var includes = NormalizePatterns(patterns, ["**/*.sql"]);
        var excludes = NormalizePatterns(excludePatterns, []);
        var limit = Math.Clamp(maxCandidates ?? DefaultCandidateLimit, 1, MaxCandidateLimit);
        var scan = Scan(directory, schema, name, includes.Select(BuildMatcher).ToArray(),
            excludes.Select(BuildMatcher).ToArray(), cancellationToken);

        // Keep at least two scores until ties have been determined, even for maxCandidates=1.
        var ranked = scan.Candidates
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.RelativePath.Length)
            .ThenBy(candidate => candidate.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.RelativePath, StringComparer.Ordinal)
            .Take(Math.Max(2, limit))
            .ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var ambiguous = ranked.Length > 1 && ranked[0].Score == ranked[1].Score;
        var visible = ranked.Length > limit ? ranked[..limit] : ranked;
        var candidateCount = scan.Candidates.Count;
        var (status, hint) = scan switch
        {
            { SearchTruncated: true } => ("search_incomplete",
                $"Only the first {ScanLimit} SQL files were scanned before filtering. Use a narrower root."),
            { InaccessiblePathCount: > 0 } => ("search_incomplete",
                "Some paths could not be inspected. Check directory access or use a readable root."),
            { SkippedReparsePointCount: > 0 } => ("search_incomplete",
                "Symbolic links and other reparse points were skipped. Use the actual directory as root."),
            _ when candidateCount == 0 => ("no_candidate",
                "No matching SQL file was found. Check root, patterns and excludePatterns."),
            _ when ambiguous => ("ambiguous",
                "Multiple candidates share the highest score. Check the source paths and module declarations."),
            _ => ("candidates",
                "Scores reflect file and directory names only. Verify the source path and module declaration.")
        };

        return new
        {
            schema,
            name,
            status,
            compared = false,
            candidateCount,
            discovery = new
            {
                root = directory.FullName,
                patterns = includes,
                excludePatterns = excludes,
                scanLimit = ScanLimit,
                scan.ScannedFileCount,
                scan.SearchTruncated,
                scan.InaccessiblePathCount,
                scan.SkippedReparsePointCount,
                maxCandidates = limit,
                candidateCount,
                candidateListTruncated = candidateCount > visible.Length,
                candidates = visible,
                ambiguous,
                suggestedPatterns = SuggestPatterns(visible),
                hint
            },
            nextActions = new[]
            {
                "To compare a verified source, call compare_local_to_db with its absolute filePath and omit root and search options."
            }
        };
    }

    private static DirectoryInfo ResolveRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
        {
            throw InvalidRoot(root);
        }

        try
        {
            return new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw InvalidRoot(root);
        }
    }

    private static SqlMcpException InvalidRoot(string root) => new(
        ErrorCodes.ConfigInvalid, "root must be an absolute path to an existing directory.", root,
        "For module discovery, pass an absolute directory on the MCP host as root and omit filePath.");

    private sealed class ScanResult
    {
        internal List<Candidate> Candidates { get; } = [];
        internal int ScannedFileCount;
        internal bool SearchTruncated;
        internal int InaccessiblePathCount;
        internal int SkippedReparsePointCount;
    }

    private static ScanResult Scan(
        DirectoryInfo root,
        string schema,
        string name,
        Regex[] includes,
        Regex[] excludes,
        CancellationToken cancellationToken)
    {
        var scan = new ScanResult();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Check the explicit root too, before enumerating any of its children.
                var attributes = File.GetAttributes(directory.FullName);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    scan.SkippedReparsePointCount++;
                    continue;
                }

                if (directory == root && (attributes & FileAttributes.Directory) == 0)
                {
                    throw InvalidRoot(root.FullName);
                }

                foreach (var entry in directory.EnumerateFileSystemInfos())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo child && !SkippedDirectoryNames.Contains(child.Name))
                    {
                        pending.Push(child);
                    }

                    if (entry is not FileInfo file || !file.Extension.Equals(".sql", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            scan.SkippedReparsePointCount++;
                            continue;
                        }

                        // Look one SQL file ahead so exactly ScanLimit files still constitute a complete scan.
                        if (scan.ScannedFileCount == ScanLimit)
                        {
                            scan.SearchTruncated = true;
                            return scan;
                        }

                        scan.ScannedFileCount++;
                        var relativePath = Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/');
                        if (includes.Any(pattern => pattern.IsMatch(relativePath))
                            && !excludes.Any(pattern => pattern.IsMatch(relativePath))
                            && ScoreCandidate(file, relativePath, schema, name) is { } candidate)
                        {
                            scan.Candidates.Add(candidate);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        scan.InaccessiblePathCount++;
                    }
                }
            }
            catch (Exception ex) when (directory == root && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                throw InvalidRoot(root.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                scan.InaccessiblePathCount++;
            }
        }

        return scan;
    }

    private static string[] NormalizePatterns(string[]? patterns, string[] fallback)
    {
        var normalized = patterns?
            .Select(pattern => pattern?.Trim().Replace('\\', '/'))
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern))
            .Select(pattern => pattern!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return normalized is { Length: > 0 }
            ? normalized
            : fallback;
    }

    private static Regex BuildMatcher(string pattern)
    {
        // A bare file pattern also matches nested names. A leading **/ also matches the root.
        var builder = new StringBuilder("^");
        var recursivePrefix = pattern.StartsWith("**/", StringComparison.Ordinal);
        if (!pattern.Contains('/') || recursivePrefix)
        {
            builder.Append("(?:.*/)?");
        }

        for (var i = recursivePrefix ? 3 : 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                builder.Append(".*");
                i++;
            }
            else
            {
                builder.Append(pattern[i] switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    _ => Regex.Escape(pattern[i].ToString())
                });
            }
        }

        try
        {
            return new Regex(builder.Append('$').ToString(),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "The discovery pattern is too complex.", pattern,
                "Use a shorter glob in patterns or excludePatterns.");
        }
    }

    private static Candidate? ScoreCandidate(
        FileInfo file,
        string relativePath,
        string schema,
        string name)
    {
        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(file.Name);
        var schemaDotName = $"{schema}.{name}";
        var schemaUnderscoreName = $"{schema}_{name}";
        var reasons = new List<string>();
        var score = 0;

        if (fileNameWithoutExtension.Equals(schemaDotName, StringComparison.OrdinalIgnoreCase))
        {
            score += 160;
            reasons.Add("schema-qualified file name");
        }

        if (fileNameWithoutExtension.Equals(schemaUnderscoreName, StringComparison.OrdinalIgnoreCase))
        {
            score += 150;
            reasons.Add("schema-qualified underscore file name");
        }

        if (fileNameWithoutExtension.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            score += 140;
            reasons.Add("exact object file name");
        }

        if (fileNameWithoutExtension.EndsWith($".{name}", StringComparison.OrdinalIgnoreCase)
            || fileNameWithoutExtension.EndsWith($"_{name}", StringComparison.OrdinalIgnoreCase))
        {
            score += 90;
            reasons.Add("file name suffix matches object name");
        }

        if (fileNameWithoutExtension.Contains(name, StringComparison.OrdinalIgnoreCase))
        {
            score += 60;
            reasons.Add("file name contains object name");
        }

        if (relativePath.Contains(schemaDotName, StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
            reasons.Add("relative path contains schema.object");
        }

        var pathParts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pathParts.Any(part => part.Equals(schema, StringComparison.OrdinalIgnoreCase)))
        {
            score += 20;
            reasons.Add("path contains schema folder");
        }

        if (pathParts.Any(part => part.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            score += 20;
            reasons.Add("path contains object folder");
        }

        if (score == 0)
        {
            return null;
        }

        return new Candidate(
            file.FullName,
            relativePath,
            file.Name,
            file.Length,
            file.LastWriteTime,
            score,
            reasons.ToArray());
    }

    private static string[] SuggestPatterns(Candidate[] candidates)
    {
        return candidates
            .Select(candidate => Path.GetDirectoryName(candidate.RelativePath)?.Replace('\\', '/'))
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(directory => $"{directory}/*.sql")
            .ToArray();
    }

    private sealed record Candidate(
        string Path,
        string RelativePath,
        string FileName,
        long LengthBytes,
        DateTime LastWriteTime,
        int Score,
        string[] Reasons);
}
