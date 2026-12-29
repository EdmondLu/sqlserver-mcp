using System.Data;
using SqlServerMcp.DataAccess;

namespace SqlServerMcp.Features.Metadata;

internal static class CatalogPredicates
{
    internal static string BuildLikeAny(string expression, int termCount)
    {
        return string.Join(" OR ", Enumerable.Range(0, termCount).Select(i => $"{expression} LIKE @term{i}"));
    }

    internal static string BuildInPredicate(
        string expression,
        string parameterPrefix,
        IReadOnlyList<string> values,
        List<QueryArgument> parameters)
    {
        if (values.Count == 0)
        {
            return "1=0";
        }

        var parameterNames = new List<string>();
        for (var i = 0; i < values.Count; i++)
        {
            var parameterName = $"@{parameterPrefix}{i}";
            parameterNames.Add(parameterName);
            parameters.Add(new QueryArgument(parameterName, SqlDbType.NVarChar, values[i], 2));
        }

        return $"{expression} IN ({string.Join(", ", parameterNames)})";
    }
}
