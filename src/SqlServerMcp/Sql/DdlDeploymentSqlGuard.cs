using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal enum DdlTargetKind
{
    Procedure,
    Function,
    View,
    Trigger,
    UserTableType,
    Table,
    Index
}

internal sealed record DdlTargetIdentity(
    DdlTargetKind Kind,
    string Schema,
    string Name,
    string? ParentName = null)
{
    public string QualifiedName => ParentName is null
        ? $"{Schema}.{Name}"
        : $"{Schema}.{ParentName}.{Name}";
}

internal sealed record DdlBatchPlan(
    int BatchIndex,
    int StartLine,
    string SqlText,
    string[] StatementKinds,
    DdlTargetIdentity[] TouchedTargets);

internal sealed record DdlDeploymentPlan(
    DdlBatchPlan[] Batches,
    DdlTargetIdentity[] ModulesToSnapshot,
    DdlTargetIdentity[] TableTypesToSnapshot,
    DdlTargetIdentity[] TablesToSnapshot,
    bool HasExplicitAnsiNullsOn,
    bool HasExplicitQuotedIdentifierOn);

public sealed class DdlDeploymentSqlGuard
{
    private const int MaxBatches = 50;
    private const int MaxStatements = 200;

    private static readonly HashSet<string> AllowedExtendedPropertyProcs = new(StringComparer.OrdinalIgnoreCase)
    {
        "sp_addextendedproperty",
        "sp_updateextendedproperty",
        "sp_dropextendedproperty"
    };

    private static readonly HashSet<string> AllowedMetadataPredicateTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "sysobjects",
        "systypes",
        "syscolumns",
        "sysindexes",
        "syscomments"
    };

    private static readonly HashSet<string> AllowedMetadataFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "OBJECT_ID",
        "TYPE_ID",
        "SCHEMA_ID",
        "DATABASE_PRINCIPAL_ID",
        "COL_LENGTH",
        "COLUMNPROPERTY",
        "OBJECTPROPERTY",
        "OBJECTPROPERTYEX",
        "TYPEPROPERTY",
        "INDEXPROPERTY",
        "SERVERPROPERTY",
        "DATABASEPROPERTYEX",
        "ISNULL",
        "COALESCE",
        "NULLIF",
        "LEN",
        "DATALENGTH",
        "UPPER",
        "LOWER",
        "LTRIM",
        "RTRIM",
        "TRIM",
        "LEFT",
        "RIGHT",
        "SUBSTRING",
        "CHARINDEX",
        "COUNT",
        "COUNT_BIG",
        "MAX",
        "MIN",
        "CAST",
        "CONVERT",
        "TRY_CAST",
        "TRY_CONVERT",
        "IIF"
    };

    private readonly SqlServerMcpOptions _options;

    public DdlDeploymentSqlGuard(SqlServerMcpOptions options)
    {
        _options = options;
    }

    internal DdlDeploymentPlan ValidateAndBuildPlan(string scriptText)
    {
        if (string.IsNullOrWhiteSpace(scriptText))
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "T-SQL deployment script is required.");
        }

        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(scriptText), out var parseErrors);
        if (parseErrors.Count > 0)
        {
            var formattedErrors = parseErrors
                .Select(err => new
                {
                    err.Line,
                    err.Column,
                    Message = SensitiveDataRedactor.Redact(err.Message),
                    Summary = $"Line {err.Line}, Column {err.Column}: {SensitiveDataRedactor.Redact(err.Message)}"
                })
                .ToArray();
            throw new SqlMcpException(
                ErrorCodes.SqlParseFailed,
                "T-SQL deployment script failed syntax parsing.",
                string.Join("; ", formattedErrors.Select(item => item.Summary)),
                "Fix syntax errors or verify file encoding before deploying.",
                errorDetails: new
                {
                    stage = "parse",
                    reasons = formattedErrors.Select(item => new { item.Line, item.Column, item.Message }).ToArray()
                });
        }

        if (fragment is not TSqlScript script)
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "Input did not parse as a T-SQL script.");
        }

        var rejections = new List<GuardRejection>();
        var slicedBatches = SliceExecutableBatches(scriptText, script, rejections);
        if (rejections.Count > 0)
        {
            throw BuildRejectedException(rejections, script.Batches.Count);
        }

        if (script.Batches.Count == 0)
        {
            throw BuildRejectedException(
                [new GuardRejection(1, 1, "Script contains no executable T-SQL batches.")],
                0);
        }

        if (script.Batches.Count > MaxBatches)
        {
            throw BuildRejectedException(
                [new GuardRejection(1, 1, $"Batch count {script.Batches.Count} exceeds the allowed limit of {MaxBatches}.")],
                script.Batches.Count);
        }

        var totalStatements = script.Batches.Sum(batch => batch.Statements.Count);
        if (totalStatements == 0 || totalStatements > MaxStatements)
        {
            throw BuildRejectedException(
                [new GuardRejection(1, 1, $"Top-level statement count {totalStatements} is outside the allowed range 1..{MaxStatements}.")],
                script.Batches.Count);
        }

        var defaultSchema = ResolveDefaultSchema();
        var pendingDrops = new List<PendingDropRecord>();
        var unconditionalCreates = new List<UnconditionalCreateRecord>();
        var batchPlans = new List<DdlBatchPlan>(script.Batches.Count);
        var modulesToSnapshot = new List<DdlTargetIdentity>();
        var tableTypesToSnapshot = new List<DdlTargetIdentity>();
        var tablesToSnapshot = new List<DdlTargetIdentity>();
        var hasExplicitAnsiNullsOn = false;
        var hasExplicitQuotedIdentifierOn = false;
        var globalOrder = 0;

        for (var batchIndex = 0; batchIndex < script.Batches.Count; batchIndex++)
        {
            var batch = script.Batches[batchIndex];
            var batchStatementKinds = new List<string>(batch.Statements.Count);
            var batchTargets = new List<DdlTargetIdentity>();

            var hasModuleDdlInBatch = batch.Statements.Any(IsSingleBatchModuleStatement);
            if (hasModuleDdlInBatch && batch.Statements.Count > 1)
            {
                var moduleStmt = batch.Statements.First(IsSingleBatchModuleStatement);
                rejections.Add(new GuardRejection(
                    moduleStmt.StartLine,
                    moduleStmt.StartColumn,
                    $"{moduleStmt.GetType().Name} must be the only statement in its batch; add a GO separator line around module definitions."));
            }

            foreach (var statement in batch.Statements)
            {
                globalOrder++;
                ValidateTopLevelStatement(
                    statement,
                    insideConditionalIf: false,
                    batchIndex,
                    ref globalOrder,
                    defaultSchema,
                    batchStatementKinds,
                    batchTargets,
                    pendingDrops,
                    unconditionalCreates,
                    modulesToSnapshot,
                    tableTypesToSnapshot,
                    tablesToSnapshot,
                    ref hasExplicitAnsiNullsOn,
                    ref hasExplicitQuotedIdentifierOn,
                    rejections);
            }

            var slice = batchIndex < slicedBatches.Count
                ? slicedBatches[batchIndex]
                : new BatchSlice(batch.StartLine, scriptText.Substring(batch.StartOffset, batch.FragmentLength));
            batchPlans.Add(new DdlBatchPlan(
                batchIndex + 1,
                slice.StartLine,
                slice.SqlText,
                batchStatementKinds.ToArray(),
                DistinctTargets(batchTargets)));
        }

        foreach (var drop in pendingDrops)
        {
            var hasSubsequentRecreate = unconditionalCreates.Any(create =>
                create.GlobalOrder > drop.GlobalOrder
                && create.Target.Kind == drop.Target.Kind
                && create.Target.Schema.Equals(drop.Target.Schema, StringComparison.OrdinalIgnoreCase)
                && create.Target.Name.Equals(drop.Target.Name, StringComparison.OrdinalIgnoreCase));
            if (!hasSubsequentRecreate)
            {
                rejections.Add(new GuardRejection(
                    drop.Line,
                    drop.Column,
                    $"Unpaired DROP {FormatKind(drop.Target.Kind)} '{drop.Target.QualifiedName}' is not allowed; a DROP is permitted only when the exact same {FormatKind(drop.Target.Kind)} is recreated unconditionally in a subsequent batch of the same script."));
            }
        }

        if (rejections.Count > 0)
        {
            throw BuildRejectedException(rejections, script.Batches.Count);
        }

        return new DdlDeploymentPlan(
            batchPlans.ToArray(),
            DistinctTargets(modulesToSnapshot),
            DistinctTargets(tableTypesToSnapshot),
            DistinctTargets(tablesToSnapshot),
            hasExplicitAnsiNullsOn,
            hasExplicitQuotedIdentifierOn);
    }

    // Deployment syntax and database permissions are separate checks. Never descend
    // into a module body to infer authority to call it. IF children re-enter this check.
    private bool Authorized(TSqlStatement statement, SqlPermission required, List<GuardRejection> rejections)
    {
        if (_options.Policy is not { } policy || policy.Has(required)) return true;
        var missing = DatabasePolicy.Names.Where(pair => (pair.Value & required) != 0 && !policy.Has(pair.Value))
            .Select(pair => pair.Key);
        rejections.Add(new GuardRejection(statement.StartLine, statement.StartColumn,
            $"Deployment profile lacks {string.Join(", ", missing)}."));
        return false;
    }

    private static SqlPermission RequiredOperation(TSqlStatement statement) => statement switch
    {
        ProcedureStatementBody or DropProcedureStatement => SqlPermission.Procedure,
        FunctionStatementBody or DropFunctionStatement => SqlPermission.Function,
        ViewStatementBody or DropViewStatement => SqlPermission.View,
        TriggerStatementBody or DropTriggerStatement => SqlPermission.Trigger,
        CreateTypeTableStatement or DropTypeStatement => SqlPermission.TableType,
        CreateTableStatement => SqlPermission.CreateTable,
        AlterTableTriggerModificationStatement => SqlPermission.AlterTable | SqlPermission.Trigger,
        AlterTableStatement => SqlPermission.AlterTable,
        DropIndexStatement => SqlPermission.DropIndex,
        AlterIndexStatement { AlterIndexType: AlterIndexType.Disable } => SqlPermission.ManageIndex | SqlPermission.DropIndex,
        CreateIndexStatement create when create.IndexOptions.OfType<IndexStateOption>().Any(option =>
            option.OptionKind == IndexOptionKind.DropExisting && option.OptionState == OptionState.On)
            => SqlPermission.ManageIndex | SqlPermission.DropIndex,
        CreateIndexStatement or AlterIndexStatement => SqlPermission.ManageIndex,
        // SET, conditional guards and the allowed metadata procedures are checked below.
        _ => SqlPermission.None
    };

    private void ValidateTopLevelStatement(
        TSqlStatement statement,
        bool insideConditionalIf,
        int batchIndex,
        ref int globalOrder,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<PendingDropRecord> pendingDrops,
        List<UnconditionalCreateRecord> unconditionalCreates,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<DdlTargetIdentity> tableTypesToSnapshot,
        List<DdlTargetIdentity> tablesToSnapshot,
        ref bool hasExplicitAnsiNullsOn,
        ref bool hasExplicitQuotedIdentifierOn,
        List<GuardRejection> rejections)
    {
        if (!Authorized(statement, RequiredOperation(statement), rejections)) return;
        switch (statement)
        {
            case PredicateSetStatement setStmt when !insideConditionalIf:
                ValidateSetStatement(setStmt, ref hasExplicitAnsiNullsOn, ref hasExplicitQuotedIdentifierOn, batchStatementKinds, rejections);
                break;

            case CreateProcedureStatement createProc when !insideConditionalIf:
                ValidateProcedureStatement(createProc, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE PROCEDURE", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case AlterProcedureStatement alterProc when !insideConditionalIf:
                ValidateProcedureStatement(alterProc, isCreate: false, globalOrder, batchIndex, defaultSchema, "ALTER PROCEDURE", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateOrAlterProcedureStatement createOrAlterProc when !insideConditionalIf:
                ValidateProcedureStatement(createOrAlterProc, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE OR ALTER PROCEDURE", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateFunctionStatement createFunc when !insideConditionalIf:
                ValidateFunctionStatement(createFunc, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE FUNCTION", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case AlterFunctionStatement alterFunc when !insideConditionalIf:
                ValidateFunctionStatement(alterFunc, isCreate: false, globalOrder, batchIndex, defaultSchema, "ALTER FUNCTION", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateOrAlterFunctionStatement createOrAlterFunc when !insideConditionalIf:
                ValidateFunctionStatement(createOrAlterFunc, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE OR ALTER FUNCTION", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateViewStatement createView when !insideConditionalIf:
                ValidateViewStatement(createView, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE VIEW", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case AlterViewStatement alterView when !insideConditionalIf:
                ValidateViewStatement(alterView, isCreate: false, globalOrder, batchIndex, defaultSchema, "ALTER VIEW", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateOrAlterViewStatement createOrAlterView when !insideConditionalIf:
                ValidateViewStatement(createOrAlterView, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE OR ALTER VIEW", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateTriggerStatement createTrig when !insideConditionalIf:
                ValidateTriggerStatement(createTrig, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE TRIGGER", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case AlterTriggerStatement alterTrig when !insideConditionalIf:
                ValidateTriggerStatement(alterTrig, isCreate: false, globalOrder, batchIndex, defaultSchema, "ALTER TRIGGER", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateOrAlterTriggerStatement createOrAlterTrig when !insideConditionalIf:
                ValidateTriggerStatement(createOrAlterTrig, isCreate: true, globalOrder, batchIndex, defaultSchema, "CREATE OR ALTER TRIGGER", batchStatementKinds, batchTargets, unconditionalCreates, modulesToSnapshot, rejections);
                break;

            case CreateTypeTableStatement createTypeTable when !insideConditionalIf:
                ValidateCreateTableTypeStatement(createTypeTable, globalOrder, batchIndex, defaultSchema, batchStatementKinds, batchTargets, unconditionalCreates, tableTypesToSnapshot, rejections);
                break;

            case DropProcedureStatement dropProc:
                ValidatePairedDropObjects(dropProc, DdlTargetKind.Procedure, insideConditionalIf, globalOrder, batchIndex, defaultSchema, "DROP PROCEDURE", batchStatementKinds, batchTargets, pendingDrops, modulesToSnapshot, rejections);
                break;

            case DropFunctionStatement dropFunc:
                ValidatePairedDropObjects(dropFunc, DdlTargetKind.Function, insideConditionalIf, globalOrder, batchIndex, defaultSchema, "DROP FUNCTION", batchStatementKinds, batchTargets, pendingDrops, modulesToSnapshot, rejections);
                break;

            case DropViewStatement dropView:
                ValidatePairedDropObjects(dropView, DdlTargetKind.View, insideConditionalIf, globalOrder, batchIndex, defaultSchema, "DROP VIEW", batchStatementKinds, batchTargets, pendingDrops, modulesToSnapshot, rejections);
                break;

            case DropTriggerStatement dropTrig:
                if (dropTrig.TriggerScope != TriggerScope.Normal)
                {
                    rejections.Add(new GuardRejection(
                        dropTrig.StartLine,
                        dropTrig.StartColumn,
                        "Database-level or server-level DDL triggers are not allowed."));
                    break;
                }

                ValidatePairedDropObjects(dropTrig, DdlTargetKind.Trigger, insideConditionalIf, globalOrder, batchIndex, defaultSchema, "DROP TRIGGER", batchStatementKinds, batchTargets, pendingDrops, modulesToSnapshot, rejections);
                break;

            case DropTypeStatement dropType:
                ValidatePairedDropType(dropType, insideConditionalIf, globalOrder, batchIndex, defaultSchema, batchStatementKinds, batchTargets, pendingDrops, tableTypesToSnapshot, rejections);
                break;

            case CreateTableStatement createTable:
                ValidateCreateTableStatement(createTable, defaultSchema, batchStatementKinds, batchTargets, tablesToSnapshot, rejections);
                break;

            case AlterTableStatement alterTable:
                ValidateAlterTableStatement(alterTable, defaultSchema, batchStatementKinds, batchTargets, tablesToSnapshot, rejections);
                break;

            case CreateIndexStatement createIndex:
                ValidateCreateIndexStatement(createIndex, defaultSchema, batchStatementKinds, batchTargets, tablesToSnapshot, rejections);
                break;

            case AlterIndexStatement alterIndex:
                ValidateAlterIndexStatement(alterIndex, defaultSchema, batchStatementKinds, batchTargets, tablesToSnapshot, rejections);
                break;

            case DropIndexStatement dropIndex:
                ValidateDropIndexStatement(dropIndex, defaultSchema, batchStatementKinds, batchTargets, tablesToSnapshot, rejections);
                break;

            case ExecuteStatement execStmt:
                ValidateWhitelistedExecuteStatement(execStmt, defaultSchema, batchStatementKinds, batchTargets, modulesToSnapshot, rejections);
                break;

            case IfStatement ifStmt when !insideConditionalIf:
                ValidateConditionalIfStatement(
                    ifStmt,
                    batchIndex,
                    ref globalOrder,
                    defaultSchema,
                    batchStatementKinds,
                    batchTargets,
                    pendingDrops,
                    unconditionalCreates,
                    modulesToSnapshot,
                    tableTypesToSnapshot,
                    tablesToSnapshot,
                    ref hasExplicitAnsiNullsOn,
                    ref hasExplicitQuotedIdentifierOn,
                    rejections);
                break;

            case DropTableStatement dropTable:
                rejections.Add(new GuardRejection(
                    dropTable.StartLine,
                    dropTable.StartColumn,
                    "Top-level DROP TABLE is strictly forbidden to prevent persistent table data loss."));
                break;

            case TruncateTableStatement truncateTable:
                rejections.Add(new GuardRejection(
                    truncateTable.StartLine,
                    truncateTable.StartColumn,
                    "Top-level TRUNCATE TABLE is strictly forbidden."));
                break;

            default:
                rejections.Add(new GuardRejection(
                    statement.StartLine,
                    statement.StartColumn,
                    $"Top-level {statement.GetType().Name} is not allowed in controlled DDL deployment."));
                break;
        }
    }

    private static void ValidateSetStatement(
        PredicateSetStatement setStmt,
        ref bool hasExplicitAnsiNullsOn,
        ref bool hasExplicitQuotedIdentifierOn,
        List<string> batchStatementKinds,
        List<GuardRejection> rejections)
    {
        const SetOptions allowedMask = SetOptions.AnsiNulls | SetOptions.QuotedIdentifier | SetOptions.NoCount;
        if (setStmt.Options == SetOptions.None || (setStmt.Options & ~allowedMask) != 0)
        {
            rejections.Add(new GuardRejection(
                setStmt.StartLine,
                setStmt.StartColumn,
                $"Top-level SET option '{setStmt.Options}' is not allowed; only SET ANSI_NULLS ON, SET QUOTED_IDENTIFIER ON, and SET NOCOUNT ON are permitted."));
            return;
        }

        if (!setStmt.IsOn)
        {
            var reason = (setStmt.Options & (SetOptions.AnsiNulls | SetOptions.QuotedIdentifier)) != 0
                ? $"SET {setStmt.Options} OFF is rejected because modules compiled with OFF fail at runtime (SQL Error 1934) on tables with filtered indexes, indexed views, or computed columns."
                : $"SET {setStmt.Options} OFF is not allowed; only SET NOCOUNT ON is permitted.";
            rejections.Add(new GuardRejection(
                setStmt.StartLine,
                setStmtStmtColumn(setStmt),
                reason));
            return;
        }

        if ((setStmt.Options & SetOptions.AnsiNulls) != 0)
        {
            hasExplicitAnsiNullsOn = true;
        }

        if ((setStmt.Options & SetOptions.QuotedIdentifier) != 0)
        {
            hasExplicitQuotedIdentifierOn = true;
        }

        batchStatementKinds.Add($"SET {setStmt.Options} ON");
    }

    private static int setStmtStmtColumn(TSqlFragment fragment) => fragment.StartColumn;

    private void ValidateProcedureStatement(
        ProcedureStatementBody statement,
        bool isCreate,
        int globalOrder,
        int batchIndex,
        string defaultSchema,
        string label,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<UnconditionalCreateRecord> unconditionalCreates,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (statement.MethodSpecifier is not null)
        {
            rejections.Add(new GuardRejection(statement.StartLine, statement.StartColumn, "CLR EXTERNAL NAME procedures are not allowed."));
            return;
        }

        if (statement.ProcedureReference?.Number is not null)
        {
            rejections.Add(new GuardRejection(statement.StartLine, statement.StartColumn, "Numbered stored procedures are not allowed."));
            return;
        }

        if (statement.IsForReplication)
        {
            rejections.Add(new GuardRejection(statement.StartLine, statement.StartColumn, "FOR REPLICATION procedures are not allowed."));
            return;
        }

        var target = ResolveTargetObject(statement.ProcedureReference?.Name, DdlTargetKind.Procedure, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        batchStatementKinds.Add(label);
        batchTargets.Add(target);
        modulesToSnapshot.Add(target);
        if (isCreate)
        {
            unconditionalCreates.Add(new UnconditionalCreateRecord(globalOrder, batchIndex, target));
        }
    }

    private void ValidateFunctionStatement(
        FunctionStatementBody statement,
        bool isCreate,
        int globalOrder,
        int batchIndex,
        string defaultSchema,
        string label,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<UnconditionalCreateRecord> unconditionalCreates,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (statement.MethodSpecifier is not null)
        {
            rejections.Add(new GuardRejection(statement.StartLine, statement.StartColumn, "CLR EXTERNAL NAME functions are not allowed."));
            return;
        }

        var target = ResolveTargetObject(statement.Name, DdlTargetKind.Function, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        batchStatementKinds.Add(label);
        batchTargets.Add(target);
        modulesToSnapshot.Add(target);
        if (isCreate)
        {
            unconditionalCreates.Add(new UnconditionalCreateRecord(globalOrder, batchIndex, target));
        }
    }

    private void ValidateViewStatement(
        ViewStatementBody statement,
        bool isCreate,
        int globalOrder,
        int batchIndex,
        string defaultSchema,
        string label,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<UnconditionalCreateRecord> unconditionalCreates,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<GuardRejection> rejections)
    {
        var target = ResolveTargetObject(statement.SchemaObjectName, DdlTargetKind.View, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        batchStatementKinds.Add(label);
        batchTargets.Add(target);
        modulesToSnapshot.Add(target);
        if (isCreate)
        {
            unconditionalCreates.Add(new UnconditionalCreateRecord(globalOrder, batchIndex, target));
        }
    }

    private void ValidateTriggerStatement(
        TriggerStatementBody statement,
        bool isCreate,
        int globalOrder,
        int batchIndex,
        string defaultSchema,
        string label,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<UnconditionalCreateRecord> unconditionalCreates,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (statement.MethodSpecifier is not null)
        {
            rejections.Add(new GuardRejection(statement.StartLine, statement.StartColumn, "CLR EXTERNAL NAME triggers are not allowed."));
            return;
        }

        if (statement.TriggerObject is null || statement.TriggerObject.TriggerScope != TriggerScope.Normal)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "Database-level or server-level DDL triggers are not allowed; only table/view DML triggers are permitted."));
            return;
        }

        var parentTable = ResolveTargetObject(statement.TriggerObject.Name, DdlTargetKind.Table, defaultSchema, statement.TriggerObject, rejections);
        var target = ResolveTargetObject(statement.Name, DdlTargetKind.Trigger, defaultSchema, statement, rejections);
        if (target is null || parentTable is null)
        {
            return;
        }

        batchStatementKinds.Add(label);
        batchTargets.Add(target);
        modulesToSnapshot.Add(target);
        if (isCreate)
        {
            unconditionalCreates.Add(new UnconditionalCreateRecord(globalOrder, batchIndex, target));
        }
    }

    private void ValidateCreateTableTypeStatement(
        CreateTypeTableStatement statement,
        int globalOrder,
        int batchIndex,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<UnconditionalCreateRecord> unconditionalCreates,
        List<DdlTargetIdentity> tableTypesToSnapshot,
        List<GuardRejection> rejections)
    {
        var target = ResolveTargetObject(statement.Name, DdlTargetKind.UserTableType, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        ValidateTableDefinitionReferences(statement.Definition, rejections);
        batchStatementKinds.Add("CREATE TYPE AS TABLE");
        batchTargets.Add(target);
        tableTypesToSnapshot.Add(target);
        unconditionalCreates.Add(new UnconditionalCreateRecord(globalOrder, batchIndex, target));
    }

    private void ValidatePairedDropObjects(
        DropObjectsStatement statement,
        DdlTargetKind kind,
        bool insideConditionalIf,
        int globalOrder,
        int batchIndex,
        string defaultSchema,
        string label,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<PendingDropRecord> pendingDrops,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (!insideConditionalIf && !statement.IsIfExists)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                $"{label} must use IF EXISTS or an IF OBJECT_ID(...) IS NOT NULL guard so deployment remains idempotent when the target does not yet exist."));
            return;
        }

        if (statement.Objects.Count != 1)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                $"{label} must target exactly one object per statement."));
            return;
        }

        var target = ResolveTargetObject(statement.Objects[0], kind, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        batchStatementKinds.Add(label);
        batchTargets.Add(target);
        modulesToSnapshot.Add(target);
        pendingDrops.Add(new PendingDropRecord(globalOrder, batchIndex, target, statement.StartLine, statement.StartColumn));
    }

    private void ValidatePairedDropType(
        DropTypeStatement statement,
        bool insideConditionalIf,
        int globalOrder,
        int batchIndex,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<PendingDropRecord> pendingDrops,
        List<DdlTargetIdentity> tableTypesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (!insideConditionalIf && !statement.IsIfExists)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "DROP TYPE must use IF EXISTS or an IF EXISTS(SELECT ... FROM sys.types ...) / IF TYPE_ID(...) IS NOT NULL guard."));
            return;
        }

        var target = ResolveTargetObject(statement.Name, DdlTargetKind.UserTableType, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        batchStatementKinds.Add("DROP TYPE");
        batchTargets.Add(target);
        tableTypesToSnapshot.Add(target);
        pendingDrops.Add(new PendingDropRecord(globalOrder, batchIndex, target, statement.StartLine, statement.StartColumn));
    }

    private void ValidateCreateTableStatement(
        CreateTableStatement statement,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<DdlTargetIdentity> tablesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (!_options.Deployment.AllowAdditiveTableDdl)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "CREATE TABLE is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        if (statement.AsFileTable || statement.SelectStatement is not null)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "FILETABLE and CREATE TABLE AS SELECT are not allowed."));
            return;
        }

        var target = ResolveTargetObject(statement.SchemaObjectName, DdlTargetKind.Table, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        ValidateTableDefinitionReferences(statement.Definition, rejections);
        batchStatementKinds.Add("CREATE TABLE");
        batchTargets.Add(target);
        tablesToSnapshot.Add(target);
    }

    private void ValidateAlterTableStatement(
        AlterTableStatement statement,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<DdlTargetIdentity> tablesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (!_options.Deployment.AllowAdditiveTableDdl)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "ALTER TABLE is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        var target = ResolveTargetObject(statement.SchemaObjectName, DdlTargetKind.Table, defaultSchema, statement, rejections);
        if (target is null)
        {
            return;
        }

        switch (statement)
        {
            case AlterTableAddTableElementStatement addElements:
                ValidateTableDefinitionReferences(addElements.Definition, rejections);
                batchStatementKinds.Add("ALTER TABLE ADD");
                break;

            case AlterTableAlterColumnStatement:
                batchStatementKinds.Add("ALTER TABLE ALTER COLUMN");
                break;

            case AlterTableConstraintModificationStatement:
                batchStatementKinds.Add("ALTER TABLE CONSTRAINT");
                break;

            case AlterTableTriggerModificationStatement:
                batchStatementKinds.Add("ALTER TABLE TRIGGER");
                break;

            case AlterTableDropTableElementStatement dropElements:
                foreach (var element in dropElements.AlterTableDropTableElements)
                {
                    if (element.TableElementType != TableElementType.Constraint)
                    {
                        rejections.Add(new GuardRejection(
                            element.StartLine,
                            element.StartColumn,
                            $"ALTER TABLE ... DROP {element.TableElementType.ToString().ToUpperInvariant()} is forbidden to prevent column data loss; only explicit DROP CONSTRAINT is permitted."));
                        return;
                    }
                }

                batchStatementKinds.Add("ALTER TABLE DROP CONSTRAINT");
                break;

            default:
                rejections.Add(new GuardRejection(
                    statement.StartLine,
                    statement.StartColumn,
                    $"{statement.GetType().Name} is not allowed; destructive or partition-switching ALTER TABLE operations are blocked."));
                return;
        }

        batchTargets.Add(target);
        tablesToSnapshot.Add(target);
    }

    private void ValidateCreateIndexStatement(
        CreateIndexStatement statement,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<DdlTargetIdentity> tablesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (!_options.Deployment.AllowAdditiveTableDdl)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "CREATE INDEX is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        var tableTarget = ResolveTargetObject(statement.OnName, DdlTargetKind.Table, defaultSchema, statement, rejections);
        if (tableTarget is null)
        {
            return;
        }

        batchStatementKinds.Add("CREATE INDEX");
        batchTargets.Add(new DdlTargetIdentity(DdlTargetKind.Index, tableTarget.Schema, statement.Name.Value, tableTarget.Name));
        tablesToSnapshot.Add(tableTarget);
    }

    private void ValidateAlterIndexStatement(
        AlterIndexStatement statement,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<DdlTargetIdentity> tablesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (!_options.Deployment.AllowAdditiveTableDdl)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "ALTER INDEX is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        var tableTarget = ResolveTargetObject(statement.OnName, DdlTargetKind.Table, defaultSchema, statement, rejections);
        if (tableTarget is null)
        {
            return;
        }

        batchStatementKinds.Add("ALTER INDEX");
        var indexName = statement.All ? "ALL" : statement.Name?.Value ?? "INDEX";
        batchTargets.Add(new DdlTargetIdentity(DdlTargetKind.Index, tableTarget.Schema, indexName, tableTarget.Name));
        tablesToSnapshot.Add(tableTarget);
    }

    private void ValidateDropIndexStatement(
        DropIndexStatement statement,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<DdlTargetIdentity> tablesToSnapshot,
        List<GuardRejection> rejections)
    {
        if (!_options.Deployment.AllowAdditiveTableDdl)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "DROP INDEX is disabled because deployment.allowAdditiveTableDdl=false."));
            return;
        }

        foreach (var clause in statement.DropIndexClauses)
        {
            if (clause is not DropIndexClause standardClause)
            {
                rejections.Add(new GuardRejection(
                    clause.StartLine,
                    clause.StartColumn,
                    "Use standard DROP INDEX <index_name> ON <schema.table> syntax."));
                continue;
            }

            var tableTarget = ResolveTargetObject(standardClause.Object, DdlTargetKind.Table, defaultSchema, standardClause, rejections);
            if (tableTarget is null)
            {
                continue;
            }

            batchTargets.Add(new DdlTargetIdentity(DdlTargetKind.Index, tableTarget.Schema, standardClause.Index.Value, tableTarget.Name));
            tablesToSnapshot.Add(tableTarget);
        }

        batchStatementKinds.Add("DROP INDEX");
    }

    private void ValidateWhitelistedExecuteStatement(
        ExecuteStatement statement,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<GuardRejection> rejections)
    {
        var spec = statement.ExecuteSpecification;
        var procNameObj = (spec?.ExecutableEntity as ExecutableProcedureReference)
            ?.ProcedureReference?.ProcedureReference?.Name;
        if (spec is null
            || spec.LinkedServer is not null
            || spec.ExecuteContext is not null
            || spec.ExecutableEntity is not ExecutableProcedureReference procRef
            || procRef.AdHocDataSource is not null
            || procRef.ProcedureReference?.ProcedureVariable is not null
            || procRef.ProcedureReference?.ProcedureReference?.Number is not null
            || procNameObj is null)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "Top-level EXEC / dynamic SQL is forbidden; only literal calls to sys.sp_refreshview and sys.sp_addextendedproperty / sp_updateextendedproperty / sp_dropextendedproperty are permitted."));
            return;
        }

        if (procNameObj.ServerIdentifier is not null || procNameObj.DatabaseIdentifier is not null)
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                "Cross-database or server-qualified EXEC is forbidden."));
            return;
        }

        var procSchema = procNameObj.SchemaIdentifier?.Value;
        var procBaseName = procNameObj.BaseIdentifier?.Value ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(procSchema)
            && !procSchema.Equals("sys", StringComparison.OrdinalIgnoreCase))
        {
            rejections.Add(new GuardRejection(
                statement.StartLine,
                statement.StartColumn,
                $"Top-level EXEC '{procSchema}.{procBaseName}' is forbidden; business stored procedures cannot be executed by the deployment tool."));
            return;
        }

        foreach (var parameter in procRef.Parameters)
        {
            if (parameter.IsOutput
                || parameter.ParameterValue is not (StringLiteral or IntegerLiteral or NullLiteral or DefaultLiteral))
            {
                rejections.Add(new GuardRejection(
                    parameter.StartLine,
                    parameter.StartColumn,
                    $"Parameters to '{procBaseName}' must be compile-time literals without OUTPUT."));
                return;
            }
        }

        if (procBaseName.Equals("sp_refreshview", StringComparison.OrdinalIgnoreCase))
        {
            if (procRef.Parameters.Count != 1 || procRef.Parameters[0].ParameterValue is not StringLiteral viewLiteral)
            {
                rejections.Add(new GuardRejection(
                    statement.StartLine,
                    statement.StartColumn,
                    "sp_refreshview requires exactly one string literal view name."));
                return;
            }

            var parsedView = ParseOneOrTwoPartLiteral(viewLiteral.Value, defaultSchema, statement, rejections);
            if (parsedView is null)
            {
                return;
            }

            if (!Authorized(statement, SqlPermission.View, rejections)) return;
            var viewTarget = new DdlTargetIdentity(DdlTargetKind.View, parsedView.Value.Schema, parsedView.Value.Name);
            batchStatementKinds.Add("EXEC sp_refreshview");
            batchTargets.Add(viewTarget);
            modulesToSnapshot.Add(viewTarget);
            return;
        }

        if (AllowedExtendedPropertyProcs.Contains(procBaseName))
        {
            if (_options.Policy != null)
            {
                string? Literal(string name, int positional)
                {
                    var arg = procRef.Parameters.FirstOrDefault(v =>
                        string.Equals(v.Variable?.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (arg == null && procRef.Parameters.Count > positional && procRef.Parameters[positional].Variable == null)
                        arg = procRef.Parameters[positional];
                    return (arg?.ParameterValue as StringLiteral)?.Value;
                }

                var offset = procBaseName.Equals("sp_dropextendedproperty", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                var schema = Literal("@level0name", offset + 1);
                var objectType = Literal("@level1type", offset + 2)?.ToUpperInvariant();
                var objectName = Literal("@level1name", offset + 3);
                var kind = objectType switch
                {
                    "TABLE" => SqlPermission.AlterTable, "VIEW" => SqlPermission.View,
                    "PROCEDURE" => SqlPermission.Procedure, "FUNCTION" => SqlPermission.Function,
                    "TYPE" => SqlPermission.TableType, _ => SqlPermission.None
                };
                if (kind == SqlPermission.None || string.IsNullOrWhiteSpace(objectName) ||
                    !string.Equals(Literal("@level0type", offset), "SCHEMA", StringComparison.OrdinalIgnoreCase) ||
                    schema == null || !IsPermittedSchema(schema))
                {
                    rejections.Add(new GuardRejection(statement.StartLine, statement.StartColumn,
                        "Extended properties require an explicitly permitted schema and object."));
                    return;
                }
                kind |= Literal("@level2type", offset + 4)?.ToUpperInvariant() switch
                {
                    "TRIGGER" => SqlPermission.Trigger, "INDEX" => SqlPermission.ManageIndex, _ => SqlPermission.None
                };
                if (!Authorized(statement, kind, rejections)) return;
            }
            ValidateExtendedPropertySchemaParameter(procRef.Parameters, statement, rejections);
            batchStatementKinds.Add($"EXEC {procBaseName}");
            return;
        }

        rejections.Add(new GuardRejection(
            statement.StartLine,
            statement.StartColumn,
            $"Top-level EXEC '{procBaseName}' is forbidden; only sys.sp_refreshview and sys.sp_addextendedproperty / sp_updateextendedproperty / sp_dropextendedproperty are allowed."));
    }

    private void ValidateExtendedPropertySchemaParameter(
        IList<ExecuteParameter> parameters,
        TSqlFragment node,
        List<GuardRejection> rejections)
    {
        string? level0Type = null;
        string? level0Name = null;
        var usesNamed = parameters.Any(param => param.Variable is not null);
        if (usesNamed)
        {
            foreach (var param in parameters)
            {
                var paramName = param.Variable?.Name;
                if (string.Equals(paramName, "@level0type", StringComparison.OrdinalIgnoreCase)
                    && param.ParameterValue is StringLiteral l0Type)
                {
                    level0Type = l0Type.Value;
                }
                else if (string.Equals(paramName, "@level0name", StringComparison.OrdinalIgnoreCase)
                         && param.ParameterValue is StringLiteral l0Name)
                {
                    level0Name = l0Name.Value;
                }
            }
        }
        else
        {
            var offset = parameters.Count > 0 && parameters[0].ParameterValue is StringLiteral ? 0 : -1;
            var typeIndex = parameters.Count >= 4 && parameters.Count <= 8
                ? (parameters.Count is 7 ? 1 : 2)
                : -1;
            if (offset == 0 && typeIndex >= 0 && typeIndex + 1 < parameters.Count)
            {
                level0Type = (parameters[typeIndex].ParameterValue as StringLiteral)?.Value;
                level0Name = (parameters[typeIndex + 1].ParameterValue as StringLiteral)?.Value;
            }
        }

        if (string.Equals(level0Type, "SCHEMA", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(level0Name)
            && !_options.Deployment.IsSchemaAllowed(level0Name))
        {
            rejections.Add(new GuardRejection(
                node.StartLine,
                node.StartColumn,
                $"Extended property target schema '{level0Name}' is not in deployment.allowedSchemas."));
        }
    }

    private void ValidateConditionalIfStatement(
        IfStatement ifStmt,
        int batchIndex,
        ref int globalOrder,
        string defaultSchema,
        List<string> batchStatementKinds,
        List<DdlTargetIdentity> batchTargets,
        List<PendingDropRecord> pendingDrops,
        List<UnconditionalCreateRecord> unconditionalCreates,
        List<DdlTargetIdentity> modulesToSnapshot,
        List<DdlTargetIdentity> tableTypesToSnapshot,
        List<DdlTargetIdentity> tablesToSnapshot,
        ref bool hasExplicitAnsiNullsOn,
        ref bool hasExplicitQuotedIdentifierOn,
        List<GuardRejection> rejections)
    {
        if (ifStmt.ElseStatement is not null)
        {
            rejections.Add(new GuardRejection(
                ifStmt.ElseStatement.StartLine,
                ifStmt.ElseStatement.StartColumn,
                "Top-level IF ... ELSE branching is not allowed; use simple idempotent IF guards without ELSE."));
            return;
        }

        var predicateVisitor = new MetadataOnlyPredicateVisitor();
        ifStmt.Predicate.Accept(predicateVisitor);
        rejections.AddRange(predicateVisitor.Rejections);

        var childStatements = ifStmt.ThenStatement is BeginEndBlockStatement block
            ? block.StatementList.Statements
            : [ifStmt.ThenStatement];
        if (childStatements.Count == 0)
        {
            rejections.Add(new GuardRejection(ifStmt.StartLine, ifStmt.StartColumn, "IF block contains no statements."));
            return;
        }

        foreach (var child in childStatements)
        {
            if (IsSingleBatchModuleStatement(child) || child is CreateTypeTableStatement)
            {
                rejections.Add(new GuardRejection(
                    child.StartLine,
                    child.StartColumn,
                    $"{child.GetType().Name} must be a top-level statement in its own batch, not nested inside IF."));
                continue;
            }

            globalOrder++;
            ValidateTopLevelStatement(
                child,
                insideConditionalIf: true,
                batchIndex,
                ref globalOrder,
                defaultSchema,
                batchStatementKinds,
                batchTargets,
                pendingDrops,
                unconditionalCreates,
                modulesToSnapshot,
                tableTypesToSnapshot,
                tablesToSnapshot,
                ref hasExplicitAnsiNullsOn,
                ref hasExplicitQuotedIdentifierOn,
                rejections);
        }
    }

    private static void ValidateTableDefinitionReferences(
        TableDefinition? definition,
        List<GuardRejection> rejections)
    {
        if (definition is null)
        {
            return;
        }

        foreach (var constraint in definition.TableConstraints.OfType<ForeignKeyConstraintDefinition>())
        {
            if (constraint.ReferenceTableName.ServerIdentifier is not null
                || constraint.ReferenceTableName.DatabaseIdentifier is not null)
            {
                rejections.Add(new GuardRejection(
                    constraint.StartLine,
                    constraint.StartColumn,
                    "Cross-database foreign key references are not allowed."));
            }
        }

        foreach (var column in definition.ColumnDefinitions)
        {
            foreach (var constraint in column.Constraints.OfType<ForeignKeyConstraintDefinition>())
            {
                if (constraint.ReferenceTableName.ServerIdentifier is not null
                    || constraint.ReferenceTableName.DatabaseIdentifier is not null)
                {
                    rejections.Add(new GuardRejection(
                        constraint.StartLine,
                        constraint.StartColumn,
                        "Cross-database foreign key references are not allowed."));
                }
            }
        }
    }

    private bool IsPermittedSchema(string schema) =>
        _options.Policy?.AllowedSchemas.Contains(schema, StringComparer.Ordinal) ?? _options.Deployment.IsSchemaAllowed(schema);

    private DdlTargetIdentity? ResolveTargetObject(
        SchemaObjectName? name,
        DdlTargetKind kind,
        string defaultSchema,
        TSqlFragment node,
        List<GuardRejection> rejections)
    {
        if (name is null || name.Identifiers.Count == 0 || name.BaseIdentifier is null)
        {
            rejections.Add(new GuardRejection(node.StartLine, node.StartColumn, "Target object name is missing."));
            return null;
        }

        if (name.ServerIdentifier is not null || name.DatabaseIdentifier is not null || name.Identifiers.Count > 2)
        {
            var fullText = string.Join(".", name.Identifiers.Select(id => id.Value));
            rejections.Add(new GuardRejection(
                name.StartLine,
                name.StartColumn,
                $"Cross-database or server-qualified target '{fullText}' is not allowed; use schema.object and specify target 'database' explicitly."));
            return null;
        }

        // The login's default schema may differ from the configured schema.
        if (_options.Policy != null && string.IsNullOrWhiteSpace(name.SchemaIdentifier?.Value))
        {
            rejections.Add(new GuardRejection(node.StartLine, node.StartColumn,
                "Use an explicit schema.object deployment target."));
            return null;
        }
        var baseName = name.BaseIdentifier.Value;
        if (baseName.StartsWith("#", StringComparison.Ordinal))
        {
            rejections.Add(new GuardRejection(
                name.StartLine,
                name.StartColumn,
                $"Top-level temporary object '{baseName}' is not allowed in deploy_tsql_script."));
            return null;
        }

        var schema = string.IsNullOrWhiteSpace(name.SchemaIdentifier?.Value)
            ? defaultSchema
            : name.SchemaIdentifier!.Value;
        if (!IsPermittedSchema(schema))
        {
            rejections.Add(new GuardRejection(
                name.StartLine,
                name.StartColumn,
                $"Target schema '{schema}' is not in deployment.allowedSchemas ({string.Join(", ", _options.Deployment.AllowedSchemas)})."));
            return null;
        }

        return new DdlTargetIdentity(kind, schema, baseName);
    }

    private (string Schema, string Name)? ParseOneOrTwoPartLiteral(
        string rawName,
        string defaultSchema,
        TSqlFragment node,
        List<GuardRejection> rejections)
    {
        var parts = rawName
            .Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(SqlServerMcpOptions.NormalizeIdentifier)
            .ToArray();
        if (parts.Length is 0 or > 2 || (_options.Policy != null && parts.Length != 2))
        {
            rejections.Add(new GuardRejection(
                node.StartLine,
                node.StartColumn,
                $"Object literal '{rawName}' must be a one-part or two-part name within the target database."));
            return null;
        }

        var schema = parts.Length == 2 ? parts[0] : defaultSchema;
        var name = parts[^1];
        if (!IsPermittedSchema(schema))
        {
            rejections.Add(new GuardRejection(
                node.StartLine,
                node.StartColumn,
                $"Target schema '{schema}' is not in deployment.allowedSchemas."));
            return null;
        }

        return (schema, name);
    }

    private string ResolveDefaultSchema()
    {
        var schemas = _options.Deployment.AllowedSchemas;
        if (schemas.Any(s => s.Equals("dbo", StringComparison.OrdinalIgnoreCase)))
        {
            return "dbo";
        }

        return schemas.Length > 0 ? schemas[0] : "dbo";
    }

    private static bool IsSingleBatchModuleStatement(TSqlStatement statement)
    {
        return statement is ProcedureStatementBody
            or FunctionStatementBody
            or ViewStatementBody
            or TriggerStatementBody;
    }

    private static DdlTargetIdentity[] DistinctTargets(IEnumerable<DdlTargetIdentity> targets)
    {
        var list = new List<DdlTargetIdentity>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var key = $"{target.Kind}:{target.QualifiedName}";
            if (seen.Add(key))
            {
                list.Add(target);
            }
        }

        return list.ToArray();
    }

    private static string FormatKind(DdlTargetKind kind)
    {
        return kind switch
        {
            DdlTargetKind.Procedure => "PROCEDURE",
            DdlTargetKind.Function => "FUNCTION",
            DdlTargetKind.View => "VIEW",
            DdlTargetKind.Trigger => "TRIGGER",
            DdlTargetKind.UserTableType => "TYPE",
            DdlTargetKind.Table => "TABLE",
            DdlTargetKind.Index => "INDEX",
            _ => kind.ToString().ToUpperInvariant()
        };
    }

    private static List<BatchSlice> SliceExecutableBatches(
        string scriptText,
        TSqlScript script,
        List<GuardRejection> rejections)
    {
        var tokens = script.ScriptTokenStream;
        if (tokens is null || tokens.Count == 0)
        {
            return script.Batches
                .Select(b => new BatchSlice(b.StartLine, scriptText.Substring(b.StartOffset, b.FragmentLength)))
                .ToList();
        }

        var slices = new List<BatchSlice>();
        var segStartTokenIndex = 0;
        var segStartOffset = 0;
        var i = 0;
        while (i < tokens.Count)
        {
            var token = tokens[i];
            if (token.TokenType == TSqlTokenType.EndOfFile)
            {
                AddExecutableSegmentIfAny(scriptText, tokens, segStartTokenIndex, i - 1, segStartOffset, scriptText.Length, slices);
                break;
            }

            if (token.TokenType != TSqlTokenType.Go)
            {
                i++;
                continue;
            }

            var goLine = token.Line;
            var endOffsetBeforeGo = TrimLineBreakBeforeGo(scriptText, segStartOffset, token.Offset);
            AddExecutableSegmentIfAny(scriptText, tokens, segStartTokenIndex, i - 1, segStartOffset, endOffsetBeforeGo, slices);

            var j = i + 1;
            while (j < tokens.Count && tokens[j].TokenType != TSqlTokenType.EndOfFile && tokens[j].Line == goLine)
            {
                if (tokens[j].TokenType is not (TSqlTokenType.WhiteSpace
                    or TSqlTokenType.SingleLineComment
                    or TSqlTokenType.MultilineComment))
                {
                    rejections.Add(new GuardRejection(
                        tokens[j].Line,
                        tokens[j].Column,
                        $"Batch repeat count or trailing token '{tokens[j].Text}' after GO is not allowed."));
                }

                j++;
            }

            var nextOffset = j < tokens.Count && tokens[j].TokenType != TSqlTokenType.EndOfFile
                ? tokens[j].Offset
                : scriptText.Length;
            segStartTokenIndex = j;
            segStartOffset = nextOffset;
            i = j;
        }

        return slices;
    }

    private static int TrimLineBreakBeforeGo(string scriptText, int minOffset, int goOffset)
    {
        var cursor = goOffset;
        while (cursor > minOffset && scriptText[cursor - 1] is ' ' or '\t')
        {
            cursor--;
        }

        if (cursor > minOffset && scriptText[cursor - 1] == '\n')
        {
            cursor--;
            if (cursor > minOffset && scriptText[cursor - 1] == '\r')
            {
                cursor--;
            }
        }

        return cursor;
    }

    private static void AddExecutableSegmentIfAny(
        string scriptText,
        IList<TSqlParserToken> tokens,
        int firstTokenIndex,
        int lastTokenIndex,
        int startOffset,
        int endOffset,
        List<BatchSlice> slices)
    {
        if (firstTokenIndex > lastTokenIndex || endOffset <= startOffset)
        {
            return;
        }

        TSqlParserToken? firstExecutable = null;
        for (var idx = firstTokenIndex; idx <= lastTokenIndex; idx++)
        {
            var tok = tokens[idx];
            if (tok.TokenType is not (TSqlTokenType.WhiteSpace
                or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment
                or TSqlTokenType.Semicolon
                or TSqlTokenType.EndOfFile))
            {
                firstExecutable = tok;
                break;
            }
        }

        if (firstExecutable is null)
        {
            return;
        }

        var startLine = tokens[firstTokenIndex].Line;
        slices.Add(new BatchSlice(startLine, scriptText[startOffset..endOffset]));
    }

    private static SqlMcpException BuildRejectedException(IReadOnlyList<GuardRejection> rejections, int batchCount)
    {
        var first = rejections[0];
        var summaries = rejections
            .Select(item => $"Line {item.Line}, Column {item.Column}: {item.Reason}")
            .ToArray();
        return new SqlMcpException(
            ErrorCodes.DeploymentGuardRejected,
            "T-SQL script was rejected by the controlled DDL deployment guard.",
            string.Join("; ", summaries),
            "Allowed top-level statements: SET ANSI_NULLS/QUOTED_IDENTIFIER/NOCOUNT ON, CREATE/ALTER/CREATE OR ALTER PROCEDURE/FUNCTION/VIEW/TRIGGER (table/view DML), CREATE TYPE AS TABLE, paired IF EXISTS DROP for recreated modules/types, and (when allowAdditiveTableDdl=true) CREATE TABLE, non-destructive ALTER TABLE (no DROP COLUMN), CREATE/ALTER/DROP INDEX, sp_refreshview, and sp_*extendedproperty. Top-level DROP TABLE, TRUNCATE, DML, arbitrary EXEC, USE, GRANT/DENY/REVOKE, and three-part target names are blocked.",
            lineNumber: first.Line,
            errorDetails: new
            {
                stage = "deployment_ast_guard",
                batchCount,
                reasons = rejections.Select(item => new
                {
                    item.Line,
                    item.Column,
                    item.Reason
                }).ToArray()
            });
    }

    private sealed class MetadataOnlyPredicateVisitor : TSqlFragmentVisitor
    {
        public List<GuardRejection> Rejections { get; } = [];

        public override void ExplicitVisit(NamedTableReference node)
        {
            var obj = node.SchemaObject;
            if (obj.ServerIdentifier is not null || obj.DatabaseIdentifier is not null)
            {
                Rejections.Add(new GuardRejection(
                    node.StartLine,
                    node.StartColumn,
                    "Cross-database table references are not allowed inside top-level IF guard predicates."));
                return;
            }

            var schema = obj.SchemaIdentifier?.Value;
            var baseName = obj.BaseIdentifier?.Value ?? string.Empty;
            var isSystemCatalog = (!string.IsNullOrWhiteSpace(schema)
                                   && (schema.Equals("sys", StringComparison.OrdinalIgnoreCase)
                                       || schema.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)))
                                  || (string.IsNullOrWhiteSpace(schema)
                                      && AllowedMetadataPredicateTables.Contains(baseName));
            if (!isSystemCatalog)
            {
                Rejections.Add(new GuardRejection(
                    node.StartLine,
                    node.StartColumn,
                    $"Top-level IF predicate may query only sys.* or INFORMATION_SCHEMA.* metadata views, not '{obj.BaseIdentifier?.Value}'."));
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
        {
            var schema = node.SchemaObject.SchemaIdentifier?.Value;
            if (node.SchemaObject.ServerIdentifier is not null
                || node.SchemaObject.DatabaseIdentifier is not null
                || !string.Equals(schema, "sys", StringComparison.OrdinalIgnoreCase))
            {
                Rejections.Add(new GuardRejection(
                    node.StartLine,
                    node.StartColumn,
                    "User-defined table-valued functions are not allowed inside top-level IF guard predicates."));
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            var fnName = node.FunctionName?.Value ?? string.Empty;
            var parameters = node.Parameters;
            if (node.CallTarget is MultiPartIdentifierCallTarget multiPart)
            {
                var identifiers = multiPart.MultiPartIdentifier?.Identifiers;
                if (identifiers is null || identifiers.Count != 1 || !identifiers[0].Value.Equals("sys", StringComparison.OrdinalIgnoreCase))
                {
                    Rejections.Add(new GuardRejection(
                        node.StartLine,
                        node.StartColumn,
                        $"User-defined scalar function call '{fnName}' is not allowed inside top-level IF guard predicates."));
                }
            }
            else if (node.CallTarget is not null)
            {
                Rejections.Add(new GuardRejection(
                    node.StartLine,
                    node.StartColumn,
                    "Expression call targets are not allowed inside top-level IF guard predicates."));
            }
            else if (!AllowedMetadataFunctions.Contains(fnName))
            {
                Rejections.Add(new GuardRejection(
                    node.StartLine,
                    node.StartColumn,
                    $"Function '{fnName}' is not allowed inside top-level IF guard predicates."));
            }
            else if ((fnName.Equals("OBJECT_ID", StringComparison.OrdinalIgnoreCase)
                      || fnName.Equals("TYPE_ID", StringComparison.OrdinalIgnoreCase))
                     && parameters is { Count: > 0 }
                     && parameters[0] is StringLiteral targetLiteral)
            {
                var text = targetLiteral.Value.Trim();
                var parts = text.Split('.', StringSplitOptions.TrimEntries);
                if (parts.Length >= 3 || text.Contains("..", StringComparison.Ordinal))
                {
                    Rejections.Add(new GuardRejection(
                        targetLiteral.StartLine,
                        targetLiteral.StartColumn,
                        $"Cross-database metadata lookup '{text}' is not allowed inside top-level IF guard predicates."));
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OpenQueryTableReference node)
        {
            Rejections.Add(new GuardRejection(node.StartLine, node.StartColumn, "OPENQUERY is not allowed in top-level IF predicates."));
        }

        public override void ExplicitVisit(OpenRowsetTableReference node)
        {
            Rejections.Add(new GuardRejection(node.StartLine, node.StartColumn, "OPENROWSET is not allowed in top-level IF predicates."));
        }

        public override void ExplicitVisit(BulkOpenRowset node)
        {
            Rejections.Add(new GuardRejection(node.StartLine, node.StartColumn, "OPENROWSET(BULK) is not allowed in top-level IF predicates."));
        }

        public override void ExplicitVisit(AdHocTableReference node)
        {
            Rejections.Add(new GuardRejection(node.StartLine, node.StartColumn, "OPENDATASOURCE is not allowed in top-level IF predicates."));
        }

        public override void ExplicitVisit(NextValueForExpression node)
        {
            Rejections.Add(new GuardRejection(node.StartLine, node.StartColumn, "NEXT VALUE FOR is not allowed in top-level IF predicates."));
        }
    }

    private sealed record BatchSlice(int StartLine, string SqlText);

    private sealed record GuardRejection(int Line, int Column, string Reason);

    private sealed record PendingDropRecord(
        int GlobalOrder,
        int BatchIndex,
        DdlTargetIdentity Target,
        int Line,
        int Column);

    private sealed record UnconditionalCreateRecord(
        int GlobalOrder,
        int BatchIndex,
        DdlTargetIdentity Target);
}
