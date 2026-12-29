using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Sql.SqlParameters;

namespace SqlServerMcp.Sql;

internal sealed record SqlSourceFile(string Path, string Encoding, long ByteLength);

// Per-call state keeps error suggestions tied to the exact text validated, without logging file contents.
internal sealed class SqlInput(string? sql, string? sqlFile)
{
    internal string? Text { get; private set; }

    internal SqlTemplateReplacement[] Replacements { get; private set; } = [];
    internal string? InlineSql => sql;

    internal object WithAdvice(object result)
    {
        if (!string.IsNullOrWhiteSpace(sqlFile) || sql is not { Length: > 4000 })
        {
            return result;
        }

        var payload = JsonSerializer.SerializeToNode(result, JsonResponse.Options)!.AsObject();
        payload["advice"] = $"Inline SQL was {sql.Length} chars. For iterative tuning or repeated runs, save it to a local .sql file, edit in place, and pass sqlFile.";
        return payload;
    }

    internal async Task<(string Sql, SqlSourceFile? SourceFile)> ResolveAsync(
        CancellationToken cancellationToken, IReadOnlyDictionary<string, object?>? templateValues = null)
    {
        var (text, source) = await ReadAsync(cancellationToken);
        var template = ApplySqlTemplateValues(text, templateValues);
        Text = template.Sql;
        Replacements = template.Replacements;
        return (Text, source);
    }

    private async Task<(string Sql, SqlSourceFile? SourceFile)> ReadAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sqlFile))
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Either 'sql' or 'sqlFile' is required.");
            }

            return (sql, null);
        }

        if (!string.IsNullOrWhiteSpace(sql))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Specify either 'sql' or 'sqlFile', not both.");
        }

        var file = await SqlFileTextDecoder.ReadSqlFileAsync(sqlFile, cancellationToken);
        return (file.Text, new SqlSourceFile(file.FullPath, file.EncodingName, file.ByteLength));
    }
}
