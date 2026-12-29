using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal static class TableSchemaNormalization
{
    public static string BuildDatabaseTypeSignature(
        string typeSchema,
        string typeName,
        bool isUserDefined,
        int maxLengthBytes,
        byte precision,
        byte scale)
    {
        if (isUserDefined)
        {
            return $"{typeSchema.ToLowerInvariant()}.{typeName.ToLowerInvariant()}";
        }

        var normalized = NormalizeTypeName(typeName);
        return normalized switch
        {
            "nvarchar" or "nchar" => $"{normalized}({(maxLengthBytes < 0 ? "max" : (maxLengthBytes / 2).ToString())})",
            "varchar" or "char" or "varbinary" or "binary" => $"{normalized}({(maxLengthBytes < 0 ? "max" : maxLengthBytes.ToString())})",
            "decimal" => $"decimal({precision},{scale})",
            "float" => precision == 53 ? "float" : $"float({precision})",
            "datetime2" or "datetimeoffset" or "time" => $"{normalized}({scale})",
            _ => normalized
        };
    }

    public static string NormalizeExpression(string? value)
        => SqlExpressionNormalizer.Normalize(value);

    internal static string FragmentText(TSqlFragment? fragment, string script)
    {
        if (fragment is null || fragment.StartOffset < 0 || fragment.FragmentLength <= 0)
        {
            return string.Empty;
        }

        var length = Math.Min(fragment.FragmentLength, script.Length - fragment.StartOffset);
        return length <= 0 ? string.Empty : script.Substring(fragment.StartOffset, length);
    }

    internal static string BuildTypeSignature(DataTypeReference? dataType, string script)
    {
        if (dataType is null)
        {
            return string.Empty;
        }

        if (dataType is UserDataTypeReference userType)
        {
            return string.Join('.', userType.Name.Identifiers.Select(identifier => identifier.Value.ToLowerInvariant()));
        }

        if (dataType is not SqlDataTypeReference sqlType)
        {
            return Regex.Replace(FragmentText(dataType, script), @"\s+", string.Empty).ToLowerInvariant();
        }

        var typeName = NormalizeTypeName(sqlType.SqlDataTypeOption.ToString());
        var parameters = sqlType.Parameters
            .Select(parameter => FragmentText(parameter, script).Trim().ToLowerInvariant())
            .ToArray();
        if (typeName == "decimal" && parameters.Length == 0)
        {
            parameters = ["18", "0"];
        }

        if (typeName is "varchar" or "char" or "nvarchar" or "nchar" or "varbinary" or "binary"
            && parameters.Length == 0)
        {
            parameters = ["1"];
        }

        if (typeName == "float" && parameters is ["53"])
        {
            parameters = [];
        }

        if (typeName is "datetime2" or "datetimeoffset" or "time" && parameters.Length == 0)
        {
            parameters = ["7"];
        }

        return parameters.Length == 0 ? typeName : $"{typeName}({string.Join(',', parameters)})";
    }

    private static string NormalizeTypeName(string name)
    {
        var normalized = name.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        return normalized switch
        {
            "numeric" => "decimal",
            "timestamp" => "rowversion",
            "sqlvariant" => "sql_variant",
            _ => normalized
        };
    }
}
