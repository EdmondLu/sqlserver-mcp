using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Extensions.LowCode;

internal sealed record FetchMapping(string Cursor, string Column, string Variable, int Ordinal, int Line, int SourceLine);
internal sealed record InsertMapping(string TableVariable, string Column, string Variable, int Ordinal, int Line, int ValueLine);
internal sealed record ArgumentMapping(string Procedure, string? Parameter, string Variable, int Ordinal, int Line);

internal sealed record ApprovalMappings(FetchMapping[] Fetches, InsertMapping[] Inserts, ArgumentMapping[] Arguments,
    bool Truncated)
{
    public string Scope => "Direct variable positions only (1-based). Computed values and ambiguous projections are omitted. " +
        "Matching names across statements do not prove data flow or execution.";
}

// Record syntax at each statement. Do not infer that an earlier assignment survived
// a branch, loop or intervening write. Preserve ordinals even for omitted values.
internal sealed class ApprovalVisitor(IReadOnlySet<int> templateSlots) : TSqlFragmentVisitor
{
    private const int CallLimit = 50;
    private const int MappingLimit = 64;
    private readonly List<ProcedureCall> _calls = [];
    private readonly List<FetchMapping> _fetches = [];
    private readonly List<InsertMapping> _inserts = [];
    private readonly List<ArgumentMapping> _arguments = [];
    private readonly Dictionary<string, DeclareCursorStatement?> _cursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FetchCursorStatement> _reads = [];
    private bool _truncated;

    public static ApprovalAnalysis Analyze(TSqlFragment tree, IReadOnlySet<int> slots)
    {
        var visitor = new ApprovalVisitor(slots);
        tree.Accept(visitor);
        return new ApprovalAnalysis(visitor._calls.Count > CallLimit ? "calls_clipped" : "parsed",
            visitor._calls.Take(CallLimit).ToArray(), slots.Count > 0)
        {
            Mappings = new([.. visitor._fetches], [.. visitor._inserts], [.. visitor._arguments], visitor._truncated)
        };
    }

    private void Add<T>(List<T> items, T item)
    {
        if (items.Count < MappingLimit)
            items.Add(item);
        else
            _truncated = true;
    }

    private bool Original(TSqlFragment node) => !templateSlots.Contains(node.StartOffset);

    public override void Visit(ExecutableProcedureReference node)
    {
        if (node.ProcedureReference?.ProcedureReference?.Name is not { } name)
            return;
        var procedure = string.Join(".", name.Identifiers.Select(id => id.Value));
        _calls.Add(new(procedure, node.StartLine));
        if (_calls.Count > CallLimit)
        {
            _truncated = true;
            return;
        }
        foreach (var (index, argument) in node.Parameters.Index())
        {
            if (argument.ParameterValue is VariableReference variable && Original(variable) &&
                (argument.Variable == null || Original(argument.Variable)))
                Add(_arguments, new(procedure, argument.Variable?.Name, variable.Name, index + 1, node.StartLine));
        }
    }

    public override void Visit(InsertSpecification node)
    {
        if (node.Target is not VariableTableReference { Variable: { } table } || !Original(table) ||
            node.Columns.Count == 0)
            return;
        var names = node.Columns.Select(c => c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value).ToArray();
        if (names.Any(string.IsNullOrEmpty) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            return;

        IList<ScalarExpression>? values = node.InsertSource switch
        {
            SelectInsertSource { Select: QuerySpecification query } => Projection(query, names.Length),
            ValuesInsertSource { RowValues: [var row] } => row.ColumnValues,
            _ => null
        };
        if (values?.Count != names.Length)
            return;
        foreach (var (index, value) in values.Index())
            if (value is VariableReference variable && Original(variable))
                Add(_inserts, new(table.Name, names[index]!, variable.Name, index + 1, node.StartLine, value.StartLine));
    }

    // A star can expand to multiple slots. Never line up the remaining columns by guesswork.
    private static ScalarExpression[]? Projection(QuerySpecification query, int count)
    {
        if (query.ForClause != null || query.SelectElements.Count != count ||
            query.SelectElements.Any(e => e is not SelectScalarExpression))
            return null;
        return query.SelectElements.Cast<SelectScalarExpression>().Select(e => e.Expression).ToArray();
    }

    public override void Visit(DeclareCursorStatement node)
    {
        if (!_cursors.TryAdd(node.Name.Value, node))
            _cursors[node.Name.Value] = null;
    }

    public override void Visit(FetchCursorStatement node) => _reads.Add(node);

    public override void ExplicitVisit(TSqlBatch node)
    {
        base.ExplicitVisit(node);
        // Resolve only after visiting the batch so a later redeclaration also disqualifies the name.
        foreach (var read in _reads)
        {
            if (read.Cursor.IsGlobal || read.Cursor.Name.Identifier?.Value is not { } name ||
                _cursors.GetValueOrDefault(name) is not { } declaration || declaration.Name.Value != name ||
                declaration.StartOffset >= read.StartOffset ||
                declaration.CursorDefinition.Select.QueryExpression is not QuerySpecification query ||
                Projection(query, read.IntoVariables.Count) is not { } projection)
                continue;

            foreach (var (index, variable) in read.IntoVariables.Index())
            {
                if (Original(variable) && projection[index] is ColumnReferenceExpression { ColumnType: ColumnType.Regular } source &&
                    source.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value is { } column)
                    Add(_fetches, new(name, column, variable.Name, index + 1, read.StartLine, source.StartLine));
            }
        }
        _reads.Clear();
        _cursors.Clear();
    }
}
