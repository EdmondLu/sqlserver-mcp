using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Configuration;

// Names describe operations requested through this server, not GRANTs on the SQL login.
[Flags]
public enum SqlPermission
{
    None = 0, Select = 1, ViewDefinition = 2, Showplan = 4, Insert = 8, Update = 16,
    Delete = 32, Execute = 64, Procedure = 128, Function = 256, View = 512,
    Trigger = 1024, TableType = 2048, CreateTable = 4096, AlterTable = 8192,
    ManageIndex = 16384, DropIndex = 32768
}

public sealed class PermissionProfile
{
    public string Name { get; init; } = "";
    public string[] Permissions { get; init; } = [];
    public string[] AllowedSchemas { get; init; } = ["dbo"];
    public string[] AllowedProcedures { get; init; } = [];
    public string[] ProcedureSchemas { get; init; } = [];
    public int MaxAffectedRows { get; init; } = 1000;
    public bool RequireWhere { get; init; } = true;
    public string[] LinkedReadServers { get; init; } = [];
    public bool AllowCrossDatabase { get; init; }
    public bool AllowDmvQueries { get; init; }
    public bool AllowServerLevelDmv { get; init; }
    public bool AllowTempBatch { get; init; } = true;

    public static IReadOnlyDictionary<string, PermissionProfile> Builtins()
    {
        string[] read = ["SELECT", "VIEW DEFINITION", "SHOWPLAN"];
        string[] modules = ["PROCEDURE", "FUNCTION", "VIEW", "TYPE"];
        return new Dictionary<string, PermissionProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["readonly"] = new() { Name = "只读", Permissions = read },
            ["metadata-only"] = new() { Name = "仅查看定义", Permissions = ["VIEW DEFINITION"], AllowTempBatch = false },
            ["module-deploy"] = new() { Name = "模块部署", Permissions = [.. read, .. modules] },
            ["guarded-deploy"] = new()
            {
                Name = "受控部署",
                Permissions = [.. read, .. modules,
                "TRIGGER", "CREATE TABLE", "ALTER TABLE", "MANAGE INDEX", "DROP INDEX"]
            },
            ["data-test"] = new() { Name = "数据测试", Permissions = [.. read, "INSERT", "UPDATE", "DELETE"] }
        };
    }
}

public sealed class DatabasePolicy
{
    public static FrozenSet<string> SystemDatabases { get; } =
        new[] { "master", "model", "msdb", "tempdb" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public const SqlPermission DeploymentMask = SqlPermission.Procedure | SqlPermission.Function |
        SqlPermission.View | SqlPermission.Trigger | SqlPermission.TableType | TableMask;
    public const SqlPermission TableMask = SqlPermission.CreateTable | SqlPermission.AlterTable |
        SqlPermission.ManageIndex | SqlPermission.DropIndex;
    public const SqlPermission DataMask = SqlPermission.Insert | SqlPermission.Update |
        SqlPermission.Delete | SqlPermission.Execute;
    public static IReadOnlyDictionary<string, SqlPermission> Names { get; } =
        new ReadOnlyDictionary<string, SqlPermission>(new Dictionary<string, SqlPermission>(StringComparer.Ordinal)
        {
            ["SELECT"] = SqlPermission.Select,
            ["VIEW DEFINITION"] = SqlPermission.ViewDefinition,
            ["SHOWPLAN"] = SqlPermission.Showplan,
            ["INSERT"] = SqlPermission.Insert,
            ["UPDATE"] = SqlPermission.Update,
            ["DELETE"] = SqlPermission.Delete,
            ["EXECUTE"] = SqlPermission.Execute,
            ["PROCEDURE"] = SqlPermission.Procedure,
            ["FUNCTION"] = SqlPermission.Function,
            ["VIEW"] = SqlPermission.View,
            ["TRIGGER"] = SqlPermission.Trigger,
            ["TYPE"] = SqlPermission.TableType,
            ["CREATE TABLE"] = SqlPermission.CreateTable,
            ["ALTER TABLE"] = SqlPermission.AlterTable,
            ["MANAGE INDEX"] = SqlPermission.ManageIndex,
            ["DROP INDEX"] = SqlPermission.DropIndex
        });

    public string ProfileId { get; }
    public SqlPermission Permissions { get; }
    public bool Has(SqlPermission required) => (Permissions & required) == required;
    public bool HasAnyDeployment => (Permissions & DeploymentMask) != 0;
    public bool ReadOnly => (Permissions & (DeploymentMask | DataMask)) == 0;
    public bool IndirectWriteRisk => Has(SqlPermission.Execute) && HasAnyDeployment;
    public int MaxAffectedRows { get; }
    public bool RequireWhere { get; }
    public bool AllowTempBatch { get; }
    public bool AllowDmvQueries { get; }
    public bool AllowServerLevelDmv { get; }
    public bool AllowCrossDatabase { get; }
    public bool HasTableDeployment => (Permissions & TableMask) != 0;
    public ImmutableArray<string> LinkedReadServers { get; }
    public ImmutableArray<string> AllowedSchemas { get; }
    public ImmutableArray<string> Extensions { get; }
    public ImmutableArray<string> AllowedProcedures { get; }
    public ImmutableArray<string> ProcedureSchemas { get; }

    public DatabasePolicy(string id, PermissionProfile profile, string[] extensions)
    {
        ProfileId = id;
        if (profile.Permissions is null || profile.Name is null ||
            profile.MaxAffectedRows is < 1 or > 1000000 ||
            (profile.AllowServerLevelDmv && !profile.AllowDmvQueries))
            throw V4Config.Invalid($"Invalid permissions, limits or DMV policy in profile '{id}'.");
        foreach (var name in profile.Permissions)
        {
            if (name is null || !Names.TryGetValue(name, out var permission) || Has(permission))
                throw V4Config.Invalid($"Unknown or repeated permission in profile '{id}'.");
            Permissions |= permission;
        }
        AllowedSchemas = Identifiers(profile.AllowedSchemas, false);
        ProcedureSchemas = Identifiers(profile.ProcedureSchemas, false);
        AllowedProcedures = Identifiers(profile.AllowedProcedures, true);
        if (HasAnyDeployment && AllowedSchemas.Length == 0)
            throw V4Config.Invalid($"Deployment profile '{id}' needs allowedSchemas.");
        if (Has(SqlPermission.Execute) && AllowedProcedures.Length + ProcedureSchemas.Length == 0)
            throw V4Config.Invalid($"EXECUTE in '{id}' requires a procedure allow-list or explicit procedureSchemas.");
        if (profile.LinkedReadServers.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 128 || x.Contains('*')))
            throw V4Config.Invalid("Enter explicit linked server names.");
        MaxAffectedRows = profile.MaxAffectedRows;
        RequireWhere = profile.RequireWhere;
        AllowTempBatch = profile.AllowTempBatch;
        AllowDmvQueries = profile.AllowDmvQueries;
        AllowServerLevelDmv = profile.AllowServerLevelDmv;
        AllowCrossDatabase = profile.AllowCrossDatabase;
        LinkedReadServers = [.. profile.LinkedReadServers];
        Extensions = [.. extensions];
    }

    internal void RequireLowCode()
    {
        if (Extensions.Length == 0 || !Has(SqlPermission.Select | SqlPermission.ViewDefinition))
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                "Low-code access requires an enabled framework, SELECT and VIEW DEFINITION.");
    }

    public bool AllowsProcedure(string schema, string name) =>
        Has(SqlPermission.Execute) &&
        (ProcedureSchemas.Contains(schema, StringComparer.Ordinal) ||
         AllowedProcedures.Contains($"{schema}.{name}", StringComparer.Ordinal));

    private static ImmutableArray<string> Identifiers(string[] values, bool qualified)
    {
        if (values is null || values.Any(s => s is null || s.Split('.').Length != (qualified ? 2 : 1) ||
                s.Split('.').Any(part => !V4Config.SimpleIdentifier(part))))
            throw V4Config.Invalid(qualified ? "Use schema.procedure in allowedProcedures." : "Invalid schema identifier.");
        return [.. values.Distinct(StringComparer.Ordinal)];
    }
}
