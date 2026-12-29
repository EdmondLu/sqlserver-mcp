using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal static class SqlParameters
{
    internal static SqlTemplateApplication ApplySqlTemplateValues(
        string sql,
        IReadOnlyDictionary<string, object?>? templateValues)
    {
        if (templateValues is null || templateValues.Count == 0)
        {
            return new SqlTemplateApplication(sql, []);
        }

        if (templateValues.Count > 50)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Too many SQL template values.",
                templateValues.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "Pass at most 50 template placeholder replacements.");
        }

        var result = sql;
        var replacements = new List<SqlTemplateReplacement>();
        var named = new Dictionary<string, (string Value, int Index)>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (rawKey, rawValue) in templateValues)
        {
            var placeholder = NormalizeSqlTemplatePlaceholder(rawKey);
            if (!seen.Add(placeholder))
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Duplicate SQL template placeholder.",
                    placeholder,
                    "Use unique placeholder keys. 0 and {0} refer to the same placeholder.");
            }

            var value = ConvertSqlTemplateValue(rawValue);
            if (placeholder[0] == ':')
            {
                named.Add(placeholder, (value, replacements.Count));
                replacements.Add(new SqlTemplateReplacement(placeholder, false, 0, value.Length));
                continue;
            }

            // Preserve the existing textual, sequential replacement semantics for numeric UI fragments.
            var occurrences = CountOccurrences(result, placeholder);
            if (occurrences > 0)
            {
                result = result.Replace(placeholder, value, StringComparison.Ordinal);
            }

            replacements.Add(new SqlTemplateReplacement(
                placeholder,
                occurrences > 0,
                occurrences,
                value.Length));
        }

        if (named.Count > 0)
        {
            result = ReplaceNamedPlaceholders(result, named, replacements);
        }

        return new SqlTemplateApplication(result, replacements.ToArray());
    }

    private static string ReplaceNamedPlaceholders(
        string sql,
        Dictionary<string, (string Value, int Index)> named,
        List<SqlTemplateReplacement> replacements)
    {
        // ScriptDom tokenizes quoted text, nested comments and :: separately. Match the entire
        // adjacent token (including SQL keywords), never a prefix, and never rescan inserted SQL.
        var tokens = new TSql180Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        var result = new StringBuilder(sql.Length);
        var start = 0;
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            var colon = tokens[i];
            if (colon.TokenType != TSqlTokenType.Colon || (colon.Offset > 0 && sql[colon.Offset - 1] == ':'))
            {
                continue;
            }

            var name = tokens[i + 1];
            if (name.Offset != colon.Offset + 1 || !named.TryGetValue(":" + name.Text, out var match))
            {
                continue;
            }

            result.Append(sql, start, colon.Offset - start).Append(match.Value);
            start = name.Offset + name.Text.Length;
            var info = replacements[match.Index];
            replacements[match.Index] = info with { Applied = true, Occurrences = info.Occurrences + 1 };
        }

        return start == 0 ? sql : result.Append(sql, start, sql.Length - start).ToString();
    }

    private static string NormalizeSqlTemplatePlaceholder(string rawKey)
    {
        var key = rawKey.Trim();
        if (Regex.IsMatch(key, @"^:[A-Za-z_][A-Za-z0-9_]*$"))
        {
            return key;
        }

        var match = Regex.Match(key, @"^(?:\{(?<index>\d{1,3})\}|(?<index>\d{1,3}))$");
        if (!match.Success)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid SQL template placeholder.",
                rawKey,
                "Use 0, {0}, or a case-sensitive name such as :PageIndex (colon required).");
        }

        return $"{{{match.Groups["index"].Value}}}";
    }

    private static string ConvertSqlTemplateValue(object? rawValue)
    {
        var value = NormalizeParameterValue(rawValue);
        var text = value switch
        {
            null => "NULL",
            bool boolean => boolean ? "1" : "0",
            int integer => integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
            long integer => integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
            decimal number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double number => number.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            string sqlFragment => sqlFragment,
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Unsupported SQL template value type.",
                value.GetType().Name,
                "Use JSON string, number, boolean, or null values.")
        };

        if (text.Length > 8000)
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "SQL template value is too long.",
                text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "Use a shorter SQL fragment.");
        }

        return text;
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var start = 0;
        while (start < text.Length)
        {
            var index = text.IndexOf(token, start, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            count++;
            start = index + token.Length;
        }

        return count;
    }

    internal static IReadOnlyList<UserSqlParameterSpec> BuildUserSqlParameters(
        IReadOnlyDictionary<string, object?>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<UserSqlParameterSpec>();
        foreach (var (rawName, rawValue) in parameters)
        {
            var name = NormalizeParameterName(rawName);
            if (!seen.Add(name))
            {
                throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Duplicate SQL parameter name.",
                    name,
                    "Use unique parameter names after removing the optional @ prefix.");
            }

            result.Add(BuildUserSqlParameter(name, rawValue));
        }

        return result;
    }

    private static UserSqlParameterSpec BuildUserSqlParameter(string name, object? rawValue)
    {
        var value = NormalizeParameterValue(rawValue);
        return value switch
        {
            null => new UserSqlParameterSpec(name, null, SqlDbType.NVarChar, 4000, $"{name} nvarchar(4000)"),
            bool boolean => new UserSqlParameterSpec(name, boolean, SqlDbType.Bit, null, $"{name} bit"),
            int integer => new UserSqlParameterSpec(name, integer, SqlDbType.Int, null, $"{name} int"),
            long integer => new UserSqlParameterSpec(name, integer, SqlDbType.BigInt, null, $"{name} bigint"),
            decimal number => new UserSqlParameterSpec(name, number, SqlDbType.Decimal, null, $"{name} decimal(38,10)"),
            double number => new UserSqlParameterSpec(name, number, SqlDbType.Float, null, $"{name} float"),
            DateTime dateTime => new UserSqlParameterSpec(name, dateTime, SqlDbType.DateTime2, null, $"{name} datetime2"),
            DateTimeOffset dateTimeOffset => new UserSqlParameterSpec(name, dateTimeOffset, SqlDbType.DateTimeOffset, null, $"{name} datetimeoffset"),
            Guid guid => new UserSqlParameterSpec(name, guid, SqlDbType.UniqueIdentifier, null, $"{name} uniqueidentifier"),
            string text => new UserSqlParameterSpec(
                name,
                text,
                SqlDbType.NVarChar,
                text.Length > 4000 ? -1 : 4000,
                text.Length > 4000 ? $"{name} nvarchar(max)" : $"{name} nvarchar(4000)"),
            _ => throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Unsupported SQL parameter value type.",
                $"{name}: {value.GetType().Name}",
                "Use JSON string, number, boolean, or null values.")
        };
    }

    private static object? NormalizeParameterValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.Undefined => null,
                JsonValueKind.String => element.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when element.TryGetInt32(out var intValue) => intValue,
                JsonValueKind.Number when element.TryGetInt64(out var longValue) => longValue,
                JsonValueKind.Number when element.TryGetDecimal(out var decimalValue) => decimalValue,
                JsonValueKind.Number when element.TryGetDouble(out var doubleValue) => doubleValue,
                _ => throw new SqlMcpException(
                    ErrorCodes.ConfigInvalid,
                    "Unsupported SQL parameter JSON value.",
                    element.ValueKind.ToString(),
                    "Use JSON string, number, boolean, or null values.")
            };
        }

        return value;
    }

    private static string NormalizeParameterName(string rawName)
    {
        var name = rawName.Trim();
        if (name.StartsWith('@'))
        {
            name = name[1..];
        }

        if (name.Length is < 1 or > 128
            || !(char.IsAsciiLetter(name[0]) || name[0] == '_')
            || name.Any(character => !(char.IsAsciiLetterOrDigit(character) || character == '_')))
        {
            throw new SqlMcpException(
                ErrorCodes.ConfigInvalid,
                "Invalid SQL parameter name.",
                rawName,
                "Use names like id, customer_id, or @customer_id.");
        }

        return $"@{name}";
    }

    internal static string BuildParameterDefinitionList(IReadOnlyList<UserSqlParameterSpec> parameters)
    {
        return string.Join(", ", parameters.Select(parameter => parameter.Definition));
    }

    internal static object ToParameterSummary(UserSqlParameterSpec parameter)
    {
        return new
        {
            name = parameter.Name,
            sqlType = parameter.Definition[(parameter.Name.Length + 1)..]
        };
    }

    internal static IReadOnlyDictionary<string, object?>? ValidateSessionContext(
        IReadOnlyDictionary<string, object?>? values)
    {
        if (values is null || values.Count == 0)
        {
            return null;
        }

        if (values.Count > 20)
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "sessionContext accepts at most 20 entries.");
        }

        var normalized = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, raw) in values)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "sessionContext keys must be nonblank and at most 128 characters.");
            }

            if (raw is JsonElement { ValueKind: JsonValueKind.Undefined })
            {
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Undefined sessionContext value.");
            }

            var value = NormalizeParameterValue(raw);
            normalized[key] = value switch
            {
                null => null,
                string text when text.Length <= 4000 => text,
                bool or byte or short or int or long or decimal => value,
                sbyte or ushort or uint => Convert.ToInt64(value),
                ulong number => (decimal)number,
                float number when float.IsFinite(number) => number,
                double number when double.IsFinite(number) => number,
                _ => throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                    "sessionContext values must be null, boolean, finite numbers or strings of at most 4000 characters.")
            };
        }

        return normalized;
    }
}

internal sealed record SqlTemplateApplication(
    string Sql,
    SqlTemplateReplacement[] Replacements);

internal sealed record SqlTemplateReplacement(
    string Placeholder,
    bool Applied,
    int Occurrences,
    int ValueLength);
