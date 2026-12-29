using System.Text.RegularExpressions;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Core.SqlText;

namespace SqlServerMcp.Sql;

internal static class ObjectNames
{
    internal static string? MapStructureObjectName(string name)
    {
        string[] prefixes = ["vwpr_", "vwtr_", "vwp_", "vwt_"];
        foreach (var prefix in prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return name[prefix.Length..];
            }
        }

        return null;
    }

    private static (string Schema, string Name) ParseObjectReference(string name, string? schema)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "name is required.");
        }

        var normalized = name.Trim().Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal);
        var parts = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > 2)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Object reference must contain at most schema and object name.",
                name,
                "Use a two-part name such as dbo.ObjectName.");
        }

        var effectiveSchema = parts.Length == 2 ? parts[0] : string.IsNullOrWhiteSpace(schema) ? "dbo" : schema.Trim();
        var effectiveName = parts.Length == 2 ? parts[1] : parts[0];
        if (!IsSafeIdentifier(effectiveSchema) || !IsSafeIdentifier(effectiveName))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Object reference contains an invalid identifier.",
                name);
        }

        return (effectiveSchema, effectiveName);
    }

    internal static ObjectResolutionCandidate BuildObjectResolutionCandidate(
        DbObjectInfo row,
        string requestedSchema,
        string requestedName)
    {
        var score = 0;
        var reasons = new List<string>();
        if (row.Schema.Equals(requestedSchema, StringComparison.OrdinalIgnoreCase))
        {
            score += 50;
            reasons.Add("schema_match");
        }

        if (row.Name.Equals(requestedName, StringComparison.OrdinalIgnoreCase))
        {
            score += 1000;
            reasons.Add("exact_name");
        }

        var normalizedRequested = NormalizeObjectSearchName(requestedName);
        var normalizedCandidate = NormalizeObjectSearchName(row.Name);
        if (normalizedCandidate.Equals(normalizedRequested, StringComparison.OrdinalIgnoreCase))
        {
            score += 800;
            reasons.Add("normalized_name_match");
        }
        else if (row.Name.Contains(requestedName, StringComparison.OrdinalIgnoreCase))
        {
            score += 600;
            reasons.Add("candidate_contains_input");
        }
        else if (requestedName.Contains(row.Name, StringComparison.OrdinalIgnoreCase))
        {
            score += 450;
            reasons.Add("input_contains_candidate");
        }

        var distance = ComputeLevenshteinDistance(
            normalizedRequested.ToUpperInvariant(),
            normalizedCandidate.ToUpperInvariant());
        var maxLength = Math.Max(normalizedRequested.Length, normalizedCandidate.Length);
        var similarity = maxLength == 0 ? 1.0 : 1.0 - (double)distance / maxLength;
        if (similarity >= 0.35)
        {
            score += (int)Math.Round(similarity * 400, MidpointRounding.AwayFromZero);
            reasons.Add($"name_similarity_{similarity:0.00}");
        }

        var physicalName = MapStructureObjectName(row.Name);
        if (physicalName is not null)
        {
            reasons.Add("view_prefix_mapping");
        }

        return new ObjectResolutionCandidate(
            row.Schema,
            row.Name,
            ObjectTypeMapper.ToPublicType(row.Type),
            row.TypeDesc,
            score,
            similarity,
            reasons.ToArray(),
            physicalName,
            physicalName is null ? "object" : "prefixed_view",
            row.Description);
    }

    private static string NormalizeObjectSearchName(string name)
    {
        var mapped = MapStructureObjectName(name) ?? name;
        return Regex.Replace(
            mapped,
            @"(?:Header|Detail|Hdr|Dtl)$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static int ComputeLevenshteinDistance(string left, string right)
    {
        if (left.Length == 0)
        {
            return right.Length;
        }

        if (right.Length == 0)
        {
            return left.Length;
        }

        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    internal static object? BuildResolutionInfo(StructureObjectResolution resolution)
    {
        if (resolution.MappedName is null)
        {
            return null;
        }

        return new
        {
            requestedSchema = resolution.RequestedSchema,
            requestedName = resolution.RequestedName,
            mappedName = resolution.MappedName,
            resolvedSchema = resolution.Object.Schema,
            resolvedName = resolution.Object.Name,
            resolvedFromPrefix = resolution.ResolvedFromPrefix,
            usedFallback = resolution.UsedFallback
        };
    }
}
