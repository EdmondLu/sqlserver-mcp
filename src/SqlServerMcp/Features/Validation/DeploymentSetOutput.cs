using System.Text.Json;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Features.Validation;

internal static class DeploymentSetOutput
{
    internal static List<Dictionary<string, object?>> ProjectDeploymentItems(
        IEnumerable<Dictionary<string, object?>> items,
        string[]? fields)
    {
        var requested = fields?
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => field.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (requested is null || requested.Count == 0)
        {
            return items.Select(item => new Dictionary<string, object?>(item, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        return items.Select(item => item
                .Where(pair => requested.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase))
            .ToList();
    }

    internal static Dictionary<string, object?> BuildDeploymentErrorItem(
        string kind,
        string? schema,
        string? name,
        string? filePath,
        SqlMcpException exception)
    {
        var localMissing = exception.ErrorCode == ErrorCodes.LocalMissing;
        var item = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["kind"] = kind,
            ["schema"] = schema,
            ["name"] = name,
            ["filePath"] = filePath,
            ["status"] = localMissing ? "local_missing" : "error",
            ["deploymentState"] = exception.ErrorCode == ErrorCodes.ObjectNotFound ? "not_deployed" : "inconclusive",
            ["staticValidationState"] = "error",
            ["warnings"] = Array.Empty<string>(),
            ["errorCode"] = exception.ErrorCode,
            ["error"] = exception.Message
        };
        AddConnectionDiagnostic(item, exception);
        return item;
    }

    internal static void AddConnectionDiagnostic(Dictionary<string, object?> item, SqlMcpException error)
    {
        if (error.ErrorDetails is not SqlConnectionFailure failure) return;
        item["sqlErrorNumber"] = error.SqlErrorNumber;
        item["errorDetails"] = failure;
        item["hint"] = error.Hint;
    }

    internal static string? GetJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    internal static object? GetJsonProperty(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) ? property.Clone() : null;
    }

    internal static DeploymentBudgetResult ApplyDeploymentTokenBudget(
        IReadOnlyList<Dictionary<string, object?>> items,
        int? maxTotalTokens)
    {
        var maxCharacters = SqlMetadataService.NormalizeDeploymentTokenBudget(maxTotalTokens) * 4;
        var selected = new List<(int Index, Dictionary<string, object?> Item)>();
        var usedCharacters = 0;
        foreach (var candidate in items
                     .Select((item, index) => new { Item = item, Index = index })
                     .OrderBy(candidate => string.Equals(
                         candidate.Item.GetValueOrDefault("deploymentState")?.ToString(),
                         "equivalent",
                         StringComparison.OrdinalIgnoreCase))
                     .ThenBy(candidate => candidate.Index))
        {
            var item = candidate.Item;
            var length = JsonSerializer.Serialize(item, JsonResponse.Options).Length;
            if (length > maxCharacters - usedCharacters)
            {
                item = MinimizeDeploymentItem(item);
                length = JsonSerializer.Serialize(item, JsonResponse.Options).Length;
            }

            if (length > maxCharacters - usedCharacters)
            {
                continue;
            }

            selected.Add((candidate.Index, item));
            usedCharacters += length;
        }

        return new DeploymentBudgetResult(
            selected.OrderBy(item => item.Index).Select(item => item.Item).ToList(),
            selected.Count != items.Count);
    }

    private static Dictionary<string, object?> MinimizeDeploymentItem(Dictionary<string, object?> item)
    {
        string[] essentialFields =
        [
            "deploymentOrder",
            "kind",
            "schema",
            "name",
            "filePath",
            "status",
            "deploymentState",
            "staticValidationState",
            "warnings",
            "summary",
            "errorCode",
            "error"
        ];
        return item
            .Where(pair => essentialFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    internal sealed record DeploymentBudgetResult(
        List<Dictionary<string, object?>> Items,
        bool Truncated);
}
