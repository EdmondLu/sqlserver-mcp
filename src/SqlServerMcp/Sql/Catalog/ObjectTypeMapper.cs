using System.Data;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Sql;

internal static class ObjectTypeMapper
{
    private static readonly Dictionary<string, string[]> PublicToSqlType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["table"] = ["U"],
        ["view"] = ["V"],
        ["procedure"] = ["P", "PC"],
        ["function"] = ["FN", "IF", "TF", "FS", "FT"],
        ["trigger"] = ["TR"]
    };

    public static string[] MapObjectTypes(string[]? objectTypes)
    {
        return MapTypes(objectTypes, modulesOnly: false);
    }

    public static string[] MapModuleTypes(string[]? objectTypes)
    {
        return MapTypes(objectTypes, modulesOnly: true);
    }

    public static string[] MapAllTypes(string[]? objectTypes)
    {
        return MapTypes(objectTypes, modulesOnly: false);
    }

    public static string ToPublicType(string sqlType)
    {
        var normalized = sqlType.Trim();
        return normalized switch
        {
            "U" => "table",
            "V" => "view",
            "P" or "PC" => "procedure",
            "FN" or "IF" or "TF" or "FS" or "FT" => "function",
            "TR" => "trigger",
            _ => normalized
        };
    }

    public static string ToTypeDescription(string sqlType)
    {
        return sqlType.Trim() switch
        {
            "U" => "USER_TABLE",
            "V" => "VIEW",
            "P" => "SQL_STORED_PROCEDURE",
            "PC" => "CLR_STORED_PROCEDURE",
            "FN" => "SQL_SCALAR_FUNCTION",
            "IF" => "SQL_INLINE_TABLE_VALUED_FUNCTION",
            "TF" => "SQL_TABLE_VALUED_FUNCTION",
            "FS" => "CLR_SCALAR_FUNCTION",
            "FT" => "CLR_TABLE_VALUED_FUNCTION",
            "TR" => "SQL_TRIGGER",
            var normalized => normalized
        };
    }

    private static string[] MapTypes(string[]? objectTypes, bool modulesOnly)
    {
        bool Allowed(string type) => !modulesOnly || !type.Equals("table", StringComparison.OrdinalIgnoreCase);
        if (objectTypes is not { Length: > 0 })
            return PublicToSqlType.Where(p => Allowed(p.Key)).SelectMany(p => p.Value).ToArray();

        // An unknown filter used to look like a successful empty or partial search.
        if (objectTypes.Any(t => string.IsNullOrWhiteSpace(t) || !PublicToSqlType.ContainsKey(t) || !Allowed(t)))
            throw V4Config.Invalid("Invalid objectTypes entry. Use " +
                string.Join(", ", PublicToSqlType.Keys.Where(Allowed)) + " or omit the filter.");
        return objectTypes
            .SelectMany(type => PublicToSqlType[type])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
