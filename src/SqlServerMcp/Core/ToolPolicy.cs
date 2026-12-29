using System.Collections.Frozen;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Core;

internal enum TargetKind { Offline, Connection, Database, Pair }
internal enum Preflight { None, Batch, DeploymentSet, Deployment, DataChange }
internal enum MetadataInvalidation { None, Always, AppliedDeployment }

// Shared by the SDK catalog, request authorization, execution and cleanup.
// Statement guards and per-item checks still run inside the authorized operation.
internal sealed record ToolPolicy(
    string Name, TargetKind Target, SqlPermission Required, string Group = "core",
    Preflight Check = Preflight.None, MetadataInvalidation Invalidation = MetadataInvalidation.None,
    string? WriteOperation = null)
{
    internal static readonly ToolPolicy List = new("list_connections", TargetKind.Offline, SqlPermission.None);
    internal static readonly ToolPolicy Reload = new("reload_connection", TargetKind.Connection, SqlPermission.None);
    internal static readonly ToolPolicy Probe = Read("test_connection", SqlPermission.None);
    internal static readonly ToolPolicy ReplaceReport = Report("replace_report_payload_fragment");
    internal static readonly ToolPolicy CompareModules = new("compare_modules", TargetKind.Pair, SqlPermission.ViewDefinition);
    internal static readonly ToolPolicy CompareLocal = Read("compare_local_to_db", SqlPermission.ViewDefinition);

    private const SqlPermission Metadata = SqlPermission.ViewDefinition;
    private const SqlPermission Plan = SqlPermission.Showplan | SqlPermission.Select;
    private static readonly FrozenDictionary<string, ToolPolicy> Policies = new ToolPolicy[]
    {
        List, Reload, Probe, ReplaceReport, CompareModules, CompareLocal,
        Read("health_check", SqlPermission.None),
        Read("run_readonly_query", SqlPermission.Select), Read("read_lob", SqlPermission.Select),
        Read("profile_column", SqlPermission.Select), Read("describe_query_result", SqlPermission.Select),
        Read("run_readonly_batch", SqlPermission.Select, Preflight.Batch),
        Read("get_query_store_plan", Plan), Read("get_query_store_summary", Plan), Read("explain_query_plan", Plan),
        Read("find_objects", Metadata), Read("describe_table", Metadata), Read("get_object_overview", Metadata),
        Read("search_sql_modules", Metadata), Read("get_module_definition", Metadata),
        Read("get_dependencies", Metadata), Read("find_usage", Metadata),
        Read("validate_tsql", Metadata), Read("batch_metadata", Metadata),
        Read("verify_deployment_set", Metadata, Preflight.DeploymentSet),
        LowCode("search_config_text"), LowCode("verify_config_patch_file"),
        LowCode("inspect_lowcode_page"), LowCode("trace_lowcode_references"),
        Report("inspect_report_payload"), Report("compare_report_payloads"), Report("generate_guarded_report_patch"),
        new("deploy_tsql_script", TargetKind.Database, SqlPermission.None,
            Check: Preflight.Deployment, Invalidation: MetadataInvalidation.AppliedDeployment, WriteOperation: "DDL"),
        new("execute_dml", TargetKind.Database, SqlPermission.None, Check: Preflight.DataChange, WriteOperation: "DML"),
        new("execute_procedure", TargetKind.Database, SqlPermission.Execute, Invalidation: MetadataInvalidation.Always, WriteOperation: "EXECUTE")
    }.ToFrozenDictionary(item => item.Name, StringComparer.Ordinal);

    private static ToolPolicy Read(string name, SqlPermission required, Preflight check = Preflight.None) =>
        new(name, TargetKind.Database, required, Check: check);
    private static ToolPolicy LowCode(string name) =>
        new(name, TargetKind.Database, SqlPermission.Select | Metadata, "lowcode");
    private static ToolPolicy Report(string name) =>
        new(name, TargetKind.Offline, SqlPermission.None, "fastreport");

    internal static IEnumerable<ToolPolicy> All => Policies.Values;
    internal static ToolPolicy For(string name) => Policies.TryGetValue(name, out var operation)
        ? operation : throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "Unregistered operation.");

    internal bool HasDatabase => Target is TargetKind.Database or TargetKind.Pair;

    // A procedure can commit before throwing and an applied deployment can fail post-verification.
    internal bool Invalidates(IDictionary<string, JsonElement>? args) =>
        Invalidation == MetadataInvalidation.Always ||
        (Invalidation == MetadataInvalidation.AppliedDeployment &&
         args != null && args.TryGetValue("dryRun", out var dryRun) && dryRun.ValueKind == JsonValueKind.False);
}
