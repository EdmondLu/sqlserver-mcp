using SqlServerMcp.Sql;
using static SqlServerMcp.Sql.SqlMetadataService;

namespace SqlServerMcp.Features.Catalog;

internal static class DependencyGraph
{
    internal static object Build(
        DbObjectInfo root, IReadOnlyList<DependencyEdge> allEdges, string normalizedDirection,
        int effectiveDepth, int effectiveLimit)
    {
        var selectedEdges = new List<DependencyEdge>();
        var selectedKeys = new HashSet<(int From, int To)>();
        var visitedDepth = new Dictionary<int, int> { [root.ObjectId] = 0 };
        var queue = new Queue<(int ObjectId, int Depth)>();
        queue.Enqueue((root.ObjectId, 0));
        var truncated = false;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current.Depth >= effectiveDepth)
            {
                continue;
            }

            var adjacent = allEdges.Where(edge =>
                (normalizedDirection is "callees" or "both" && edge.FromObjectId == current.ObjectId)
                || (normalizedDirection is "callers" or "both" && edge.ToObjectId == current.ObjectId));
            foreach (var edge in adjacent)
            {
                if (selectedKeys.Add((edge.FromObjectId, edge.ToObjectId)))
                {
                    if (selectedEdges.Count >= effectiveLimit)
                    {
                        truncated = true;
                        break;
                    }

                    selectedEdges.Add(edge);
                }

                var nextObjectId = edge.FromObjectId == current.ObjectId
                    ? edge.ToObjectId
                    : edge.FromObjectId;
                if (!visitedDepth.TryGetValue(nextObjectId, out var knownDepth)
                    || knownDepth > current.Depth + 1)
                {
                    visitedDepth[nextObjectId] = current.Depth + 1;
                    queue.Enqueue((nextObjectId, current.Depth + 1));
                }
            }

            if (truncated)
            {
                break;
            }
        }

        var nodes = selectedEdges
            .SelectMany(edge => new[]
            {
                new DependencyGraphNode(
                    edge.FromObjectId,
                    edge.FromSchema,
                    edge.FromName,
                    ObjectTypeMapper.ToPublicType(edge.FromType),
                    visitedDepth.GetValueOrDefault(edge.FromObjectId)),
                new DependencyGraphNode(
                    edge.ToObjectId,
                    edge.ToSchema,
                    edge.ToName,
                    ObjectTypeMapper.ToPublicType(edge.ToType),
                    visitedDepth.GetValueOrDefault(edge.ToObjectId))
            })
            .Append(new DependencyGraphNode(
                root.ObjectId,
                root.Schema,
                root.Name,
                ObjectTypeMapper.ToPublicType(root.Type),
                0))
            .GroupBy(node => node.ObjectId)
            .Select(group => group.OrderBy(node => node.Depth).First())
            .OrderBy(node => node.Depth)
            .ThenBy(node => node.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new
        {
            root = new { root.Schema, root.Name, type = ObjectTypeMapper.ToPublicType(root.Type) },
            direction = normalizedDirection,
            maxDepth = effectiveDepth,
            nodes,
            edges = selectedEdges.Select(edge => new
            {
                from = new { schema = edge.FromSchema, name = edge.FromName, type = ObjectTypeMapper.ToPublicType(edge.FromType) },
                to = new { schema = edge.ToSchema, name = edge.ToName, type = ObjectTypeMapper.ToPublicType(edge.ToType) },
                source = "sys.sql_expression_dependencies",
                confidence = 1.0
            }).ToArray(),
            nodeCount = nodes.Length,
            edgeCount = selectedEdges.Count,
            truncated,
            limit = effectiveLimit
        };
    }

    private sealed record DependencyGraphNode(
        int ObjectId,
        string Schema,
        string Name,
        string Type,
        int Depth);
}
