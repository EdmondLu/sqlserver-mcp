using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

internal sealed record GuardedDataStatement(string Sql, int Line, SqlPermission Operation, string Target);
internal sealed record GuardedDataPlan(GuardedDataStatement[] Statements, SqlPermission Required);

internal static class GuardedDataSql
{
    private const int MaxStatements = 150;
    private const int MaxSqlCharacters = 1_048_576;

    internal static GuardedDataPlan Authorize(string sql, DatabasePolicy? policy)
    {
        if (policy is null)
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, "DML requires an explicit database policy.");
        }

        if (string.IsNullOrWhiteSpace(sql) || sql.Contains('\0'))
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "A nonempty DML batch without NUL characters is required.");
        }

        if (sql.Length > MaxSqlCharacters)
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected, $"DML input exceeds {MaxSqlCharacters} characters.");
        }

        var parser = new TSql180Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count != 0 || fragment is not TSqlScript script)
        {
            var error = errors.FirstOrDefault();
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "DML batch could not be parsed.",
                detail: $"Line {error?.Line}, column {error?.Column}, parser error {error?.Number}.",
                lineNumber: error?.Line);
        }

        if (script.Batches.Count != 1 || script.ScriptTokenStream.Any(t => t.TokenType == TSqlTokenType.Go)
            || script.Batches[0].Statements.Count is < 1 or > MaxStatements)
        {
            throw Reject(script, $"Supply a single batch of 1..{MaxStatements} DML statements without GO.");
        }

        var statements = script.Batches[0].Statements;
        var plan = new GuardedDataStatement[statements.Count];
        var required = SqlPermission.None;
        for (var i = 0; i < statements.Count; i++)
        {
            var statement = statements[i];
            (DataModificationSpecification Write, SqlPermission Operation) command = statement switch
            {
                InsertStatement insert => (insert.InsertSpecification, SqlPermission.Insert),
                UpdateStatement update => (update.UpdateSpecification, SqlPermission.Update),
                DeleteStatement delete => (delete.DeleteSpecification, SqlPermission.Delete),
                _ => throw Reject(statement, "Only INSERT, UPDATE and DELETE are supported.")
            };

            ValidateWrite(command.Write, policy.RequireWhere);
            var visitor = new SourceVisitor(command.Write);
            statement.Accept(visitor);
            required |= command.Operation | visitor.Required;
            var target = ResolveTarget((DataModificationStatement)statement, command.Write);
            // Execute exactly one validated statement per command, preserving literals and comments.
            plan[i] = new GuardedDataStatement(sql.Substring(statement.StartOffset, statement.FragmentLength),
                statement.StartLine, command.Operation, target);
        }

        if (!policy.Has(required))
        {
            throw new SqlMcpException(ErrorCodes.SqlGuardRejected,
                $"DML batch lacks required permissions: {required & ~policy.Permissions}.");
        }

        return new GuardedDataPlan(plan, required);
    }

    private static string ResolveTarget(DataModificationStatement statement, DataModificationSpecification write)
    {
        var name = ((NamedTableReference)write.Target).SchemaObject;
        if (name.Identifiers.Count == 1 && write is UpdateDeleteSpecificationBase { FromClause: { } from })
        {
            // Look only at aliases in the outer FROM. A nested subquery can reuse an alias.
            var matches = from.TableReferences.SelectMany(OuterSources)
                .Where(source => source.Alias?.Value == name.BaseIdentifier.Value).ToArray();
            if (matches is not [NamedTableReference table])
            {
                throw Reject(write, "A joined write needs schema.table or a unique alias of a local table.");
            }
            name = table.SchemaObject;
        }

        if ((name.Identifiers.Count == 1 && statement.WithCtesAndXmlNamespaces != null)
            || string.Equals(name.SchemaIdentifier?.Value, "sys", StringComparison.OrdinalIgnoreCase))
        {
            throw Reject(write, "Write to a local user table. With a CTE, qualify the target table with its schema.");
        }

        return string.Join(".", name.Identifiers.Select(part => Identifier.EncodeIdentifier(part.Value)));
    }

    private static IEnumerable<TableReferenceWithAlias> OuterSources(TableReference source) => source switch
    {
        JoinTableReference join => OuterSources(join.FirstTableReference).Concat(OuterSources(join.SecondTableReference)),
        JoinParenthesisTableReference group => OuterSources(group.Join),
        TableReferenceWithAlias table => [table],
        _ => []
    };

    private static void ValidateWrite(DataModificationSpecification write, bool requireWhere)
    {
        if (write.Target is not NamedTableReference || write.OutputClause != null || write.OutputIntoClause != null)
        {
            throw Reject(write, "A single local named target without OUTPUT or OUTPUT INTO is required.");
        }

        if (write is InsertSpecification { InsertSource: not (ValuesInsertSource or SelectInsertSource) })
        {
            throw Reject(write, "INSERT accepts VALUES, DEFAULT VALUES or a local SELECT only.");
        }

        if (write is UpdateDeleteSpecificationBase change)
        {
            if (change.WhereClause?.Cursor != null || (requireWhere && !HasFilter(change.WhereClause?.SearchCondition)))
            {
                throw Reject(write, "UPDATE and DELETE require a column filter in the outer WHERE clause.");
            }

            if (write is UpdateSpecification update
                && update.SetClauses.Any(c => c is not AssignmentSetClause { Variable: null, Column: not null }))
            {
                throw Reject(write, "UPDATE supports column assignments only.");
            }
        }
    }

    // Catch accidental WHERE 1=1 and unfiltered OR branches. This is a syntactic safeguard;
    // actual selectivity is enforced separately by the transaction's affected-row limit.
    private static bool HasFilter(BooleanExpression? predicate, bool negated = false)
    {
        switch (predicate)
        {
            case null:
                return false;
            case BooleanParenthesisExpression group:
                return HasFilter(group.Expression, negated);
            case BooleanNotExpression not:
                return HasFilter(not.Expression, !negated);
            case BooleanBinaryExpression binary:
                var requireBoth = (binary.BinaryExpressionType == BooleanBinaryExpressionType.Or) != negated;
                return requireBoth
                    ? HasFilter(binary.FirstExpression, negated) && HasFilter(binary.SecondExpression, negated)
                    : HasFilter(binary.FirstExpression, negated) || HasFilter(binary.SecondExpression, negated);
            case BooleanComparisonExpression
                {
                    FirstExpression: ColumnReferenceExpression { MultiPartIdentifier: { } left },
                    SecondExpression: ColumnReferenceExpression { MultiPartIdentifier: { } right }
                }:
                // A comparison such as Id = [Id] is not a meaningful filter.
                return !left.Identifiers.Select(i => i.Value).SequenceEqual(
                    right.Identifiers.Select(i => i.Value), StringComparer.OrdinalIgnoreCase);
            default:
                var columns = new FilterColumnVisitor();
                predicate.Accept(columns);
                return columns.Found;
        }
    }

    private sealed class FilterColumnVisitor : TSqlFragmentVisitor
    {
        internal bool Found { get; private set; }

        public override void Visit(ColumnReferenceExpression node)
            => Found |= node.ColumnType == ColumnType.Regular;
    }

    private static SqlMcpException Reject(TSqlFragment node, string reason)
        => new(ErrorCodes.SqlGuardRejected, reason, lineNumber: node.StartLine);

    private sealed class SourceVisitor(DataModificationSpecification write) : TSqlFragmentVisitor
    {
        private static readonly HashSet<string> AllowedFunctions = new(StringComparer.OrdinalIgnoreCase)
        {
            "ABS", "AVG", "CEILING", "CHECKSUM", "CONCAT", "CONCAT_WS", "COUNT", "COUNT_BIG",
            "DATALENGTH", "DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEFROMPARTS", "DATENAME",
            "DATEPART", "DAY", "DENSE_RANK", "EOMONTH", "FLOOR", "GETDATE", "GETUTCDATE", "ISNULL",
            "ISJSON", "JSON_QUERY", "JSON_VALUE", "LEN", "LOWER", "LTRIM", "MAX", "MIN", "MONTH",
            "NEWID", "RAND", "RANK", "REPLACE", "REPLICATE", "ROUND", "ROW_NUMBER", "RTRIM",
            "STRING_AGG", "SUBSTRING", "SUM", "SYSDATETIME", "SYSDATETIMEOFFSET", "SYSUTCDATETIME",
            "TRIM", "UPPER", "YEAR"
        };

        internal SqlPermission Required { get; private set; }

        public override void Visit(TSqlFragment node)
        {
            switch (node)
            {
                case DataModificationSpecification nested when nested != write:
                    throw Reject(node, "Nested writes are not supported.");
                case QuerySpecification or FromClause:
                    // Includes CTEs, scalar subqueries, EXISTS and UPDATE/DELETE ... FROM joins.
                    Required |= SqlPermission.Select;
                    break;
                case NamedTableReference table:
                    ValidateTable(table);
                    break;
                case QueryDerivedTable or InlineDerivedTable or QualifiedJoin or UnqualifiedJoin
                    or JoinParenthesisTableReference or OpenJsonTableReference:
                case GlobalFunctionTableReference f when f.Name.Value.Equals("GENERATE_SERIES", StringComparison.OrdinalIgnoreCase)
                    || f.Name.Value.Equals("STRING_SPLIT", StringComparison.OrdinalIgnoreCase):
                    break;
                case TableReference:
                    throw Reject(node, "Use local tables, joins, derived tables, GENERATE_SERIES, STRING_SPLIT or OPENJSON.");
                case FunctionCall call when call.CallTarget != null || !AllowedFunctions.Contains(call.FunctionName.Value):
                    throw Reject(node, "Only supported built-in scalar and aggregate functions are allowed.");
                case ColumnReferenceExpression { MultiPartIdentifier.Identifiers.Count: > 3 }:
                case SelectStarExpression { Qualifier.Identifiers.Count: > 2 }:
                    throw Reject(node, "Database-qualified references are not supported in DML.");
                case ParameterlessCall { ParameterlessCallType: not (ParameterlessCallType.CurrentTimestamp
                    or ParameterlessCallType.CurrentDate) }:
                    throw Reject(node, "Unsupported session expression.");
                case ScalarExpression and not (Literal or ColumnReferenceExpression or UnaryExpression or BinaryExpression
                    or ParenthesisExpression or CaseExpression or CoalesceExpression or NullIfExpression or IIfCall
                    or CastCall or ConvertCall or TryCastCall or TryConvertCall or ScalarSubquery or FunctionCall
                    or LeftFunctionCall or RightFunctionCall or ParameterlessCall):
                case UserDataTypeReference or SelectSetVariable or VariableReference:
                case OptimizerHint { HintKind: not OptimizerHintKind.MaxRecursion }:
                case WithCtesAndXmlNamespaces { ChangeTrackingContext: not null }:
                    throw Reject(node, $"Unsupported DML construct: {node.GetType().Name}.");
            }
        }

        private void ValidateTable(NamedTableReference table)
        {
            var name = table.SchemaObject;
            var systemSchema = string.Equals(name.SchemaIdentifier?.Value, "sys", StringComparison.OrdinalIgnoreCase);
            var catalogSource = table != write.Target &&
                (string.Equals(name.BaseIdentifier?.Value, "all_objects", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name.BaseIdentifier?.Value, "objects", StringComparison.OrdinalIgnoreCase));
            if (name.Identifiers.Count is < 1 or > 2
                || name.Identifiers.Any(i => string.IsNullOrWhiteSpace(i.Value) || i.Value.Length > 128
                    || i.Value.StartsWith('#') || i.Value.Trim() != i.Value)
                || (systemSchema && !catalogSource)
                || string.Equals(name.SchemaIdentifier?.Value, "INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase)
                || table.TableHints.Count != 0)
            {
                throw Reject(table, "Use local user tables or aliases without database prefixes or table hints.");
            }
        }
    }
}
