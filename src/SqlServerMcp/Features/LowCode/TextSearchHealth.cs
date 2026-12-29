using System.Data;
using SqlServerMcp.Configuration;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Sql;
using static SqlServerMcp.Sql.TextSearchTargets;

namespace SqlServerMcp.Features.LowCode;

internal sealed class TextSearchHealth(LowCodeTarget target, ILowCodeReader reader)
{
    internal async Task<object> ValidateTextSearchTargetsAsync(bool hasViewDefinition, CancellationToken cancellationToken)
    {
        if (!hasViewDefinition || !target.Policy.Has(SqlPermission.ViewDefinition))
            return new { skipped = true, checkedTargetCount = 0, reason = "VIEW DEFINITION is required for column validation." };

        var enabledTargets = target.TextSearch.Targets
            .Where(target => target.Enabled)
            .ToArray();

        if (enabledTargets.Length == 0)
        {
            return new
            {
                ok = true,
                checkedTargetCount = 0,
                invalidTargetCount = 0,
                targets = Array.Empty<object>()
            };
        }

        var validNameTargets = enabledTargets
            .Where(target => IsValidTextSearchTarget(target))
            .ToArray();
        var columnLookup = await LoadTextSearchTargetColumnsAsync(reader, validNameTargets, cancellationToken);

        var targetResults = enabledTargets
            .Select(target => BuildTextSearchTargetValidation(target, columnLookup))
            .ToArray();

        return new
        {
            ok = targetResults.All(target => target.Ok),
            checkedTargetCount = targetResults.Length,
            invalidTargetCount = targetResults.Count(target => !target.Ok),
            targets = targetResults.Select(target => new
            {
                target.Profile,
                target.Schema,
                target.Table,
                target.TextColumn,
                target.Ok,
                target.TableExists,
                target.IdentifierConfigOk,
                target.ConfiguredColumns,
                target.MissingColumns,
                target.Hint
            }).ToArray()
        };
    }
}
