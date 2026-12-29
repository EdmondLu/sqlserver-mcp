using SqlServerMcp.Core;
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

internal sealed record DdlRejection(int Line, int Column, string Reason);

public sealed class DdlDeploymentSqlGuard
{
    private const int MaxBatches = 50;
    private const int MaxStatements = 200;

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

        var rejections = new List<DdlRejection>();
        var slicedBatches = DdlBatchSlicer.SliceExecutableBatches(scriptText, script, rejections);
        if (rejections.Count > 0)
        {
            throw BuildRejectedException(rejections, script.Batches.Count);
        }

        if (script.Batches.Count == 0)
        {
            throw BuildRejectedException(
                [new DdlRejection(1, 1, "Script contains no executable T-SQL batches.")],
                0);
        }

        if (script.Batches.Count > MaxBatches)
        {
            throw BuildRejectedException(
                [new DdlRejection(1, 1, $"Batch count {script.Batches.Count} exceeds the allowed limit of {MaxBatches}.")],
                script.Batches.Count);
        }

        var totalStatements = script.Batches.Sum(batch => batch.Statements.Count);
        if (totalStatements == 0 || totalStatements > MaxStatements)
        {
            throw BuildRejectedException(
                [new DdlRejection(1, 1, $"Top-level statement count {totalStatements} is outside the allowed range 1..{MaxStatements}.")],
                script.Batches.Count);
        }

        var policy = new DdlDeploymentPolicy(_options);
        var plan = new DdlPlanBuilder(script.Batches.Count, rejections);
        var validator = new DdlStatementValidator(policy, plan);

        for (var batchIndex = 0; batchIndex < script.Batches.Count; batchIndex++)
        {
            var batch = script.Batches[batchIndex];
            validator.ValidateBatch(batch);

            var slice = batchIndex < slicedBatches.Count
                ? slicedBatches[batchIndex]
                : new DdlBatchSlice(batch.StartLine, scriptText.Substring(batch.StartOffset, batch.FragmentLength));
            plan.FinishBatch(slice);
        }

        plan.ValidateDropPairs();
        if (rejections.Count > 0)
        {
            throw BuildRejectedException(rejections, script.Batches.Count);
        }

        return plan.Build();
    }

    private static SqlMcpException BuildRejectedException(IReadOnlyList<DdlRejection> rejections, int batchCount)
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
}
