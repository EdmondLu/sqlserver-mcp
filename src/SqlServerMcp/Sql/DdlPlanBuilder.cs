using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

// One builder per script. Only the current batch's statements and targets reset at GO.
internal sealed class DdlPlanBuilder(int batchCount, List<DdlRejection> rejections)
{
    private readonly List<DdlBatchPlan> _batches = new(batchCount);
    private readonly List<DdlTargetIdentity> _batchTargets = [];
    private readonly List<DdlTargetIdentity> _modulesToSnapshot = [];
    private readonly List<DdlTargetIdentity> _tableTypesToSnapshot = [];
    private readonly List<DdlTargetIdentity> _tablesToSnapshot = [];
    private readonly List<PendingDropRecord> _pendingDrops = [];
    private readonly List<UnconditionalCreateRecord> _unconditionalCreates = [];
    private int _globalOrder;

    internal List<DdlRejection> Rejections { get; } = rejections;
    internal List<string> StatementKinds { get; } = [];
    internal bool HasExplicitAnsiNullsOn { get; set; }
    internal bool HasExplicitQuotedIdentifierOn { get; set; }

    internal void NextStatement() => _globalOrder++;

    internal void AddModule(string label, DdlTargetIdentity target, bool isCreate = false) =>
        AddModuleOrType(label, target, isCreate, _modulesToSnapshot);

    internal void AddTableType(string label, DdlTargetIdentity target, bool isCreate) =>
        AddModuleOrType(label, target, isCreate, _tableTypesToSnapshot);

    private void AddModuleOrType(
        string label,
        DdlTargetIdentity target,
        bool isCreate,
        List<DdlTargetIdentity> snapshots)
    {
        StatementKinds.Add(label);
        _batchTargets.Add(target);
        snapshots.Add(target);
        if (isCreate)
        {
            _unconditionalCreates.Add(new UnconditionalCreateRecord(_globalOrder, _batches.Count, target));
        }
    }

    internal void RecordDrop(DdlTargetIdentity target, TSqlStatement statement) =>
        _pendingDrops.Add(new PendingDropRecord(_globalOrder, _batches.Count, target, statement.StartLine, statement.StartColumn));

    internal void AddTable(DdlTargetIdentity target)
    {
        _batchTargets.Add(target);
        _tablesToSnapshot.Add(target);
    }

    internal void AddIndex(DdlTargetIdentity table, string indexName)
    {
        _batchTargets.Add(new DdlTargetIdentity(DdlTargetKind.Index, table.Schema, indexName, table.Name));
        _tablesToSnapshot.Add(table);
    }

    internal void FinishBatch(DdlBatchSlice slice)
    {
        _batches.Add(new DdlBatchPlan(
            _batches.Count + 1,
            slice.StartLine,
            slice.SqlText,
            StatementKinds.ToArray(),
            DistinctTargets(_batchTargets)));
        StatementKinds.Clear();
        _batchTargets.Clear();
    }

    internal void ValidateDropPairs()
    {
        // Pair by statement order, including IF children. Report these after all statement diagnostics.
        foreach (var drop in _pendingDrops)
        {
            var hasSubsequentRecreate = _unconditionalCreates.Any(create =>
                create.GlobalOrder > drop.GlobalOrder
                && create.Target.Kind == drop.Target.Kind
                && create.Target.Schema.Equals(drop.Target.Schema, StringComparison.OrdinalIgnoreCase)
                && create.Target.Name.Equals(drop.Target.Name, StringComparison.OrdinalIgnoreCase));
            if (!hasSubsequentRecreate)
            {
                Rejections.Add(new DdlRejection(
                    drop.Line,
                    drop.Column,
                    $"Unpaired DROP {FormatKind(drop.Target.Kind)} '{drop.Target.QualifiedName}' is not allowed; a DROP is permitted only when the exact same {FormatKind(drop.Target.Kind)} is recreated unconditionally in a subsequent batch of the same script."));
            }
        }
    }

    internal DdlDeploymentPlan Build()
    {
        return new DdlDeploymentPlan(
            _batches.ToArray(),
            DistinctTargets(_modulesToSnapshot),
            DistinctTargets(_tableTypesToSnapshot),
            DistinctTargets(_tablesToSnapshot),
            HasExplicitAnsiNullsOn,
            HasExplicitQuotedIdentifierOn);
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
