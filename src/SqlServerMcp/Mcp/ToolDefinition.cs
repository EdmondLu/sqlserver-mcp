using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using SqlServerMcp.Core;

namespace SqlServerMcp.Mcp;

// The SDK delegate owns parameter types, descriptions, defaults and sync/async execution.
// Target fields are checked by the request filter and supplied through the binding.
internal sealed record ToolDefinition(ToolPolicy Policy, Delegate Handler)
{
    internal McpServerTool Create(string[] connections)
    {
        var tool = McpServerTool.Create(Handler, new McpServerToolCreateOptions
        {
            Name = Policy.Name, Metadata = [Policy, this]
        });
        ToolSchema.Apply(tool, Policy, connections);
        return tool;
    }
}

internal static class ToolSchema
{
    // The original property order drives client hints. Required fields have their own
    // order. Neither should depend on where a C# handler places its target parameters.
    private static readonly string[] PairProperties = ["database", "otherDatabase", "connection", "otherConnection"];
    private static readonly string[] PairRequired = ["connection", "database", "otherConnection", "otherDatabase"];

    internal static void Apply(McpServerTool tool, ToolPolicy policy, string[] connections)
    {
        if (policy.Target == TargetKind.Offline) return;
        var descriptor = tool.ProtocolTool;
        var root = JsonNode.Parse(descriptor.InputSchema.GetRawText())!.AsObject();
        var properties = root["properties"]!.AsObject();
        var required = root["required"] as JsonArray ?? new JsonArray();
        var pair = policy.Target == TargetKind.Pair;
        string[] targetFields = pair ? PairProperties :
            policy.HasDatabase ? ["database", "connection"] : ["connection"];
        string[] targetRequired = pair ? PairRequired :
            policy.HasDatabase ? ["connection", "database"] : ["connection"];

        var migrated = tool.Metadata.Any(m => m is ToolDefinition);
        if (migrated)
        {
            foreach (var key in targetFields) properties.Remove(key);
            for (var i = required.Count - 1; i >= 0; i--)
                if (targetFields.Contains(required[i]!.GetValue<string>())) required.RemoveAt(i);
        }
        else
        {
            // When the old signature has neither target field, both were appended in required order.
            targetFields = targetRequired;
        }
        if (policy.Name is "inspect_lowcode_page" or "trace_lowcode_references")
            targetFields = targetRequired;
        foreach (var key in targetFields)
        {
            var isConnection = key is "connection" or "otherConnection";
            var field = new JsonObject
            {
                ["type"] = "string", ["minLength"] = 1,
                ["description"] = isConnection ? "ID from list_connections." : "Physical database name."
            };
            if (isConnection && connections.Length > 0) field["enum"] = JsonSerializer.SerializeToNode(connections);
            // Some clients display arguments in insertion order. Keep the original
            // database slot independently of C# argument binding.
            var after = policy.Name switch
            {
                "run_readonly_query" => "cursor",
                "run_readonly_batch" => "maxRows",
                "describe_query_result" => "templateValues",
                "get_query_store_summary" => "sortBy",
                "describe_table" => "includeDescriptions",
                _ => null
            };
            if (migrated && key == "database" && after != null)
                properties.Insert(properties.IndexOf(after) + 1, key, field);
            else properties[key] = field;
        }
        foreach (var key in targetRequired)
            if (!required.Any(x => x?.GetValue<string>() == key)) required.Add(key);
        if (root["required"] is null) root["required"] = required;
        root["additionalProperties"] = false;
        if (policy.Name is "run_readonly_query" or "run_readonly_batch")
            properties["rowFormat"]!["enum"] = new JsonArray("objects", "compact", "array", null);
        if (policy.Name == "inspect_lowcode_page")
        {
            properties["detailLevel"]!["enum"] = new JsonArray("auto", "focused", "full", null);
            var fields = properties["fields"]!.AsObject();
            fields["minItems"] = 1;
            fields["maxItems"] = 32;
            fields["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 256 };
        }
        if (policy == ToolPolicy.CompareLocal)
        {
            properties["kind"]!["enum"] = new JsonArray("module", "table");
            properties["filePath"]!["minLength"] = 1;
            properties["root"]!["minLength"] = 1;
        }
        descriptor.InputSchema = JsonSerializer.SerializeToElement(root);
        if (policy.Name == "deploy_tsql_script")
            descriptor.Description = "Deploy a single-database module or controlled schema script. Requires explicit target and per-operation permissions, also for preview. Defaults to dryRun=true. Set false explicitly to apply changes.";
    }
}
