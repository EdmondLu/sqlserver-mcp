namespace SqlServerMcp.Sql;

internal static class QueryResultShape
{
    // Preserve existing distinct names; generated keys must not steal a later original name.
    internal static string[] BuildColumnKeys(IReadOnlyList<string> names)
    {
        var reserved = names.Where(name => !string.IsNullOrEmpty(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new string[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            if (!string.IsNullOrEmpty(name) && used.Add(name))
            {
                keys[i] = name;
                continue;
            }
            var prefix = string.IsNullOrEmpty(name) ? $"column{i + 1}" : name;
            var key = prefix;
            var suffix = 2;
            while (reserved.Contains(key) || !used.Add(key))
            {
                key = $"{prefix}_{suffix++}";
            }
            keys[i] = key;
        }
        return keys;
    }

    internal static string TruncateText(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }
        var length = maxLength;
        if (length > 0 && char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length]))
        {
            length--;
        }
        return string.Concat(text.AsSpan(0, length), "...<truncated>");
    }
}
