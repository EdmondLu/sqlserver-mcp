using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using System.Text.Json;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal sealed record GuardedDataProcedure(string Schema, string Name, ProcedureInput[] Parameters)
{
    internal static GuardedDataProcedure Authorize(string procedure, JsonElement? parameters, DatabasePolicy? policy)
    {
        if (policy is null || !policy.Has(SqlPermission.Execute))
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "EXECUTE permission is required.");
        }

        if (string.IsNullOrWhiteSpace(procedure) || procedure.Length > 261)
        {
            throw InvalidName();
        }

        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        var target = parser.ParseSchemaObjectName(new StringReader(procedure), out var errors);
        if (errors.Count != 0 || target?.Identifiers.Count != 2
            || !V4Config.SimpleIdentifier(target.SchemaIdentifier?.Value)
            || !V4Config.SimpleIdentifier(target.BaseIdentifier?.Value)
            || procedure != $"{Spelling(target.SchemaIdentifier!)}.{Spelling(target.BaseIdentifier!)}")
        {
            throw InvalidName();
        }

        var schema = target.SchemaIdentifier!.Value;
        var name = target.BaseIdentifier!.Value;
        if (schema.Equals("sys", StringComparison.OrdinalIgnoreCase)
            || schema.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)
            || !policy.AllowsProcedure(schema, name))
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "This procedure is outside the permitted business procedures.");
        }

        return new GuardedDataProcedure(schema, name, ParseInputs(parameters));

        static string Spelling(Identifier part) => part.QuoteType == QuoteType.SquareBracket ? $"[{part.Value}]" : part.Value;
        static SqlMcpException InvalidName() => new(ErrorCodes.SqlGuardRejected,
            "Use exactly schema.procedure with simple identifiers, optionally enclosed in square brackets.");
    }

    private static ProcedureInput[] ParseInputs(JsonElement? parameters)
    {
        if (parameters is null or { ValueKind: JsonValueKind.Null })
        {
            return [];
        }

        if (parameters.Value.ValueKind != JsonValueKind.Object || parameters.Value.GetPropertyCount() > 2100)
        {
            throw InvalidParameter("Pass parameters as a JSON object with up to 2100 named inputs.");
        }

        var result = new List<ProcedureInput>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ProcedureInput.ReturnCodeName };
        foreach (var entry in parameters.Value.EnumerateObject())
        {
            var name = entry.Name.StartsWith('@') ? entry.Name : $"@{entry.Name}";
            if (name.Length > 128 || !V4Config.SimpleIdentifier(name[1..]) || !seen.Add(name))
            {
                throw InvalidParameter($"Use distinct simple parameter names with an optional @ prefix. {ProcedureInput.ReturnCodeName} is reserved.");
            }

            result.Add(ParseInput(name, entry.Value));
        }

        return result.ToArray();
    }

    // A scalar is shorthand for an inferred input. Typed inputs also support SQL NULL.
    private static ProcedureInput ParseInput(string name, JsonElement input)
    {
        var value = input;
        string? type = null;
        if (input.ValueKind == JsonValueKind.Object)
        {
            if (input.GetPropertyCount() != 2 || !input.TryGetProperty("type", out var typeName)
                || typeName.ValueKind != JsonValueKind.String || !input.TryGetProperty("value", out value))
            {
                throw InvalidParameter("A typed input needs exactly 'type' and 'value'.");
            }
            type = typeName.GetString()!.ToLowerInvariant();
        }

        var kind = value.ValueKind;
        var dbType = type switch
        {
            null => kind switch
            {
                JsonValueKind.String or JsonValueKind.Null => SqlDbType.NVarChar,
                JsonValueKind.True or JsonValueKind.False => SqlDbType.Bit,
                JsonValueKind.Number when value.TryGetInt32(out _) => SqlDbType.Int,
                JsonValueKind.Number when value.TryGetInt64(out _) => SqlDbType.BigInt,
                JsonValueKind.Number => SqlDbType.Decimal,
                _ => throw InvalidParameter("Use a scalar or a typed input.")
            },
            "nvarchar" => SqlDbType.NVarChar,
            "bit" => SqlDbType.Bit,
            "int" => SqlDbType.Int,
            "bigint" => SqlDbType.BigInt,
            "decimal" => SqlDbType.Decimal,
            "float" => SqlDbType.Float,
            "date" => SqlDbType.Date,
            "datetime2" => SqlDbType.DateTime2,
            "datetimeoffset" => SqlDbType.DateTimeOffset,
            "uniqueidentifier" => SqlDbType.UniqueIdentifier,
            "varbinary" => SqlDbType.VarBinary,
            _ => throw InvalidParameter("Unsupported procedure parameter type.")
        };

        int? size = dbType is SqlDbType.NVarChar or SqlDbType.VarBinary ? -1 : null;
        byte? scale = null;
        if (dbType is SqlDbType.DateTime2 or SqlDbType.DateTimeOffset)
        {
            scale = 7;
            // System.Text.Json otherwise drops fractional digits beyond SQL's scale.
            if (kind == JsonValueKind.String && FractionDigits(value.GetString()!) > scale)
            {
                throw InvalidParameter($"Value for {name} exceeds the SQL time precision of 7 fractional digits.");
            }
        }

        object? converted = (dbType, kind) switch
        {
            (_, JsonValueKind.Null) => null,
            (SqlDbType.NVarChar, JsonValueKind.String) => value.GetString(),
            (SqlDbType.Bit, JsonValueKind.True or JsonValueKind.False) => value.GetBoolean(),
            (SqlDbType.Int, JsonValueKind.Number) when value.TryGetInt32(out var i) => i,
            (SqlDbType.BigInt, JsonValueKind.Number) when value.TryGetInt64(out var l) => l,
            (SqlDbType.Decimal, JsonValueKind.Number) => ExactDecimal(value),
            (SqlDbType.Float, JsonValueKind.Number) when value.TryGetDouble(out var d) && double.IsFinite(d) => d,
            (SqlDbType.Date, JsonValueKind.String) when DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) => date.ToDateTime(TimeOnly.MinValue),
            (SqlDbType.DateTime2, JsonValueKind.String) when value.TryGetDateTime(out var time)
                && time.Kind == DateTimeKind.Unspecified => time,
            // Require the caller's explicit offset instead of inferring the host time zone.
            (SqlDbType.DateTimeOffset, JsonValueKind.String) when value.TryGetDateTimeOffset(out var instant)
                && value.GetString()!.AsSpan(10).ContainsAny('+', '-', 'Z') => instant,
            (SqlDbType.UniqueIdentifier, JsonValueKind.String) when value.TryGetGuid(out var guid) => guid,
            (SqlDbType.VarBinary, JsonValueKind.String) when value.TryGetBytesFromBase64(out var bytes) => bytes,
            _ => throw InvalidParameter($"Value for {name} is incompatible with {dbType}.")
        };
        return converted is SqlDecimal number
            ? new ProcedureInput(name, dbType, converted, Precision: number.Precision, Scale: number.Scale)
            : new ProcedureInput(name, dbType, converted, size, Scale: scale);
    }

    private static int FractionDigits(string timestamp)
    {
        var point = timestamp.IndexOf('.');
        if (point < 0)
        {
            return 0;
        }
        var fraction = timestamp.AsSpan(point + 1);
        var zone = fraction.IndexOfAny('+', '-', 'Z');
        return zone < 0 ? fraction.Length : zone;
    }

    private static SqlDecimal ExactDecimal(JsonElement value)
    {
        var text = value.GetRawText();
        if (text.Length <= 41 && !text.AsSpan().ContainsAny('e', 'E'))
        {
            try
            {
                return SqlDecimal.Parse(text);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException or SqlTypeException)
            {
                // Never fall back to an approximate type for business inputs.
            }
        }

        throw InvalidParameter("Use a decimal with at most 38 digits and no exponent, or explicitly request float.");
    }

    private static SqlMcpException InvalidParameter(string message) => new(ErrorCodes.SqlParameterMismatch, message);
}
