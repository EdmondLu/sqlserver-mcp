using SqlServerMcp.Core;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal static class ReadonlySqlParser
{
    public static TSqlScript ParseBatch(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL batch is required.");
        }

        var parser = new TSql180Parser(initialQuotedIdentifiers: false);
        var fragment = parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count > 0)
        {
            var parseErrors = errors.Select(ToParseErrorDetail).ToArray();
            throw new SqlMcpException(
                ErrorCodes.SqlParseFailed,
                "SQL batch parse failed.",
                string.Join("; ", parseErrors.Select(error => error.Summary)),
                "Use one batch containing only local variables, local #temp state, and read-only SELECT statements.",
                errorDetails: new
                {
                    stage = "parse",
                    reasons = parseErrors.Select(error => new
                    {
                        error.Line,
                        error.Column,
                        error.Message
                    }).ToArray()
                });
        }

        if (fragment is not TSqlScript script)
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL did not parse as a T-SQL script.");
        }

        return script;
    }

    public static TSqlScript ParseSelect(string sql, string parseHint)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL is required.");
        }

        var parser = new TSql180Parser(initialQuotedIdentifiers: false);
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out var errors);

        if (errors.Count > 0)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlParseFailed,
                "SQL parse failed.",
                string.Join("; ", errors.Select(AggregateParseError)),
                parseHint);
        }

        if (fragment is not TSqlScript script)
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL did not parse as a T-SQL script.");
        }

        return script;
    }

    private static string AggregateParseError(ParseError error)
    {
        return ToParseErrorDetail(error).Summary;
    }

    private static ParseErrorDetail ToParseErrorDetail(ParseError error)
    {
        var message = SensitiveDataRedactor.Redact(error.Message);
        return new ParseErrorDetail(
            error.Line,
            error.Column,
            message,
            $"Line {error.Line}, Column {error.Column}: {message}");
    }
}

internal sealed record ParseErrorDetail(int Line, int Column, string Message, string Summary);
