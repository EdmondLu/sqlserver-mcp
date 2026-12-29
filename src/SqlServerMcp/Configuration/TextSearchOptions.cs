using System.Collections.Immutable;

namespace SqlServerMcp.Configuration;

// Derived from the enabled framework descriptors, never deserialized from the editor document.
public sealed class TextSearchOptions
{
    public ImmutableArray<TextSearchTargetOptions> Targets { get; init; } = [];
    public int SnippetLength { get; init => field = Math.Clamp(value, 80, 1000); } = 240;
}

public sealed class TextSearchTargetOptions
{
    public string Profile { get; init; } = "default";

    public string Schema { get; init; } = "dbo";

    public string Table { get; init; } = string.Empty;

    public string TextColumn { get; init; } = string.Empty;

    public string? KeyColumn { get; init; }

    public string? NameColumn { get; init; }

    public ImmutableArray<string> LabelColumns
    {
        get;
        init => field = [.. value.Where(column => !string.IsNullOrWhiteSpace(column))
            .Select(column => column.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(20)];
    } = [];

    public string? CreatedAtColumn { get; init; }

    public string? UpdatedAtColumn { get; init; }

    public string? CreatedByColumn { get; init; }

    public string? UpdatedByColumn { get; init; }

    public string? ContentKind
    {
        get;
        init => field = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public string? ContentKindColumn { get; init; }

    public bool Enabled { get; init; } = true;
}
