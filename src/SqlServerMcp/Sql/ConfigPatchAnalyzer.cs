using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal static class ConfigPatchAnalyzer
{
    public static ConfigPatchAnalysis Analyze(string script)
    {
        using var reader = new StringReader(script);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(reader, out var parseErrors);
        var diagnostics = parseErrors
            .Select(error => new ConfigPatchDiagnostic(
                "syntax_error",
                "error",
                error.Message,
                error.Line,
                error.Column))
            .ToList();
        if (parseErrors.Count > 0)
        {
            return new ConfigPatchAnalysis(false, [], diagnostics.ToArray());
        }

        var visitor = new PatchVisitor(diagnostics);
        fragment.Accept(visitor);
        if (visitor.Patches.Count == 0)
        {
            diagnostics.Add(new ConfigPatchDiagnostic(
                "supported_update_missing",
                "warning",
                "No statically verifiable UPDATE assignment was found.",
                null,
                null));
        }

        return new ConfigPatchAnalysis(
            true,
            visitor.Patches.OrderBy(patch => patch.Line).ThenBy(patch => patch.Column).ToArray(),
            diagnostics
                .OrderBy(diagnostic => diagnostic.Line ?? int.MaxValue)
                .ThenBy(diagnostic => diagnostic.Column ?? int.MaxValue)
                .ToArray());
    }

    public static string EvaluateState(ConfigPatchExpectation patch, string? currentValue)
    {
        return patch.Operation switch
        {
            "set_literal" => string.Equals(currentValue, patch.ExpectedValue, StringComparison.Ordinal)
                ? "deployed"
                : "not_deployed",
            "replace" => EvaluateReplaceState(currentValue, patch.OldValue, patch.NewValue),
            _ => "inconclusive"
        };
    }

    private static string EvaluateReplaceState(string? currentValue, string? oldValue, string? newValue)
    {
        if (currentValue is null || oldValue is null || newValue is null)
        {
            return "inconclusive";
        }

        if (oldValue == newValue)
        {
            return "deployed";
        }

        var hasOld = currentValue.Contains(oldValue, StringComparison.Ordinal);
        var hasNew = currentValue.Contains(newValue, StringComparison.Ordinal);
        return (hasOld, hasNew) switch
        {
            (false, true) => "deployed",
            (true, false) => "not_deployed",
            (true, true) => "partially_deployed",
            _ => "inconclusive"
        };
    }

    private sealed class PatchVisitor : TSqlFragmentVisitor
    {
        private const int MaxFoldedLength = 2 * 1024 * 1024;
        private const int MaxDepth = 64;
        // Also bound cumulative work across repeated SETs and variable reuse.
        private int _remainingChars = 64 * 1024 * 1024;
        private readonly ICollection<ConfigPatchDiagnostic> _diagnostics;
        private readonly Dictionary<string, ConfigScalarValue> _variables = new(StringComparer.OrdinalIgnoreCase);

        public PatchVisitor(ICollection<ConfigPatchDiagnostic> diagnostics)
        {
            _diagnostics = diagnostics;
        }

        public List<ConfigPatchExpectation> Patches { get; } = [];

        public override void ExplicitVisit(TSqlBatch node)
        {
            _variables.Clear();
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeclareVariableStatement node)
        {
            foreach (var declaration in node.Declarations)
            {
                Assign(declaration.VariableName.Value, declaration.Value, AssignmentKind.Equals);
            }
        }

        public override void ExplicitVisit(SetVariableStatement node)
        {
            if (node.Variable is not null)
            {
                Assign(node.Variable.Name, node.Expression, node.AssignmentKind);
            }
        }

        public override void ExplicitVisit(SelectSetVariable node)
        {
            _variables.Remove(node.Variable.Name);
        }

        private void Assign(string name, ScalarExpression? expression, AssignmentKind kind)
        {
            if (TryReadConstant(expression, out var value)
                && (kind == AssignmentKind.Equals
                    || (kind == AssignmentKind.AddEquals
                        && _variables.TryGetValue(name, out var previous)
                        && TryAdd(previous, value, out value))))
            {
                _variables[name] = value;
            }
            else
            {
                // An unsupported reassignment invalidates any earlier constant.
                _variables.Remove(name);
            }
        }

        public override void ExplicitVisit(UpdateStatement node)
        {
            var specification = node.UpdateSpecification;
            var target = ResolveTarget(specification);
            if (target is null)
            {
                _diagnostics.Add(new ConfigPatchDiagnostic(
                    "update_target_unresolved",
                    "warning",
                    "UPDATE target could not be resolved to one table.",
                    node.StartLine,
                    node.StartColumn));
                base.ExplicitVisit(node);
                return;
            }

            var predicates = ReadPredicates(specification.WhereClause?.SearchCondition).ToArray();
            foreach (var assignment in specification.SetClauses.OfType<AssignmentSetClause>())
            {
                if (assignment.Variable is not null)
                {
                    _variables.Remove(assignment.Variable.Name);
                }

                var column = ReadColumnName(assignment.Column);
                if (string.IsNullOrWhiteSpace(column))
                {
                    continue;
                }

                if (assignment.AssignmentKind == AssignmentKind.Equals && TryReadConstant(assignment.NewValue, out var literal))
                {
                    Patches.Add(new ConfigPatchExpectation(
                        target.Value.Schema,
                        target.Value.Table,
                        column,
                        predicates,
                        "set_literal",
                        literal.Value,
                        null,
                        null,
                        assignment.StartLine,
                        assignment.StartColumn));
                    continue;
                }

                if (assignment.AssignmentKind == AssignmentKind.Equals
                    && TryReadReplace(assignment.NewValue, column, out var oldValue, out var newValue))
                {
                    Patches.Add(new ConfigPatchExpectation(
                        target.Value.Schema,
                        target.Value.Table,
                        column,
                        predicates,
                        "replace",
                        null,
                        oldValue,
                        newValue,
                        assignment.StartLine,
                        assignment.StartColumn));
                    continue;
                }

                _diagnostics.Add(new ConfigPatchDiagnostic(
                    "assignment_expression_unsupported",
                    "warning",
                    $"Assignment to '{column}' could not be resolved to a constant or REPLACE(column, old, new) expression.",
                    assignment.StartLine,
                    assignment.StartColumn));
            }
        }

        private (string Schema, string Table)? ResolveTarget(UpdateSpecification specification)
        {
            if (specification.Target is not NamedTableReference namedTarget)
            {
                return null;
            }

            var targetName = namedTarget.SchemaObject.BaseIdentifier?.Value;
            var targetSchema = namedTarget.SchemaObject.SchemaIdentifier?.Value;
            var fromCollector = new NamedTableCollector();
            specification.FromClause?.Accept(fromCollector);
            if (targetSchema is null && targetName is not null)
            {
                var aliasMatches = fromCollector.Tables
                    .Where(table => table.Alias?.Value.Equals(targetName, StringComparison.OrdinalIgnoreCase) == true)
                    .ToArray();
                if (aliasMatches.Length == 1)
                {
                    return ReadTarget(aliasMatches[0].SchemaObject);
                }
            }

            return string.IsNullOrWhiteSpace(targetName)
                ? null
                : (targetSchema ?? "dbo", targetName);
        }

        private IEnumerable<ConfigPatchPredicate> ReadPredicates(BooleanExpression? expression)
        {
            if (expression is null)
            {
                yield break;
            }

            if (expression is BooleanParenthesisExpression parenthesis)
            {
                foreach (var predicate in ReadPredicates(parenthesis.Expression))
                {
                    yield return predicate;
                }

                yield break;
            }

            if (expression is BooleanBinaryExpression
                {
                    BinaryExpressionType: BooleanBinaryExpressionType.And
                } binary)
            {
                foreach (var predicate in ReadPredicates(binary.FirstExpression))
                {
                    yield return predicate;
                }

                foreach (var predicate in ReadPredicates(binary.SecondExpression))
                {
                    yield return predicate;
                }

                yield break;
            }

            if (expression is BooleanComparisonExpression
                {
                    ComparisonType: BooleanComparisonType.Equals
                } comparison)
            {
                if (TryReadColumnAndConstant(comparison.FirstExpression, comparison.SecondExpression, out var predicate)
                    || TryReadColumnAndConstant(comparison.SecondExpression, comparison.FirstExpression, out predicate))
                {
                    yield return predicate;
                }
            }
        }

        private bool TryReadColumnAndConstant(
            ScalarExpression columnExpression,
            ScalarExpression valueExpression,
            out ConfigPatchPredicate predicate)
        {
            predicate = default!;
            if (columnExpression is not ColumnReferenceExpression column
                || !TryReadConstant(valueExpression, out var value))
            {
                return false;
            }

            var name = ReadColumnName(column);
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            predicate = new ConfigPatchPredicate(name, value.Value);
            return true;
        }

        private bool TryReadReplace(
            ScalarExpression expression,
            string targetColumn,
            out string? oldValue,
            out string? newValue)
        {
            oldValue = null;
            newValue = null;
            if (expression is not FunctionCall { CallTarget: null } function
                || !function.FunctionName.Value.Equals("REPLACE", StringComparison.OrdinalIgnoreCase)
                || function.Parameters.Count != 3
                || function.Parameters[0] is not ColumnReferenceExpression sourceColumn
                || !ReadColumnName(sourceColumn).Equals(targetColumn, StringComparison.OrdinalIgnoreCase)
                || !TryReadConstant(function.Parameters[1], out var oldScalar)
                || !TryReadConstant(function.Parameters[2], out var newScalar))
            {
                return false;
            }

            oldValue = oldScalar.Value;
            newValue = newScalar.Value;
            return true;
        }

        private bool TryReadConstant(ScalarExpression? expression, out ConfigScalarValue value, int depth = 0)
        {
            value = default;
            if (depth >= MaxDepth)
            {
                return false;
            }

            switch (expression)
            {
                case NullLiteral:
                    return true;
                case Literal literal when literal.Value is { Length: <= MaxFoldedLength }:
                    value = new ConfigScalarValue(literal.Value, literal is StringLiteral);
                    return true;
                case VariableReference variable:
                    return _variables.TryGetValue(variable.Name, out value);
                case ParenthesisExpression parenthesis:
                    return TryReadConstant(parenthesis.Expression, out value, depth + 1);
                case UnaryExpression { Expression: Literal number } unary
                    when unary.UnaryExpressionType is UnaryExpressionType.Positive or UnaryExpressionType.Negative
                         && number is IntegerLiteral or NumericLiteral && number.Value.Length < MaxFoldedLength:
                    var sign = unary.UnaryExpressionType == UnaryExpressionType.Negative ? "-" : "";
                    value = new ConfigScalarValue(sign + number.Value, false);
                    return true;
                case BinaryExpression { BinaryExpressionType: BinaryExpressionType.Add } add:
                    return TryReadConstant(add.FirstExpression, out var left, depth + 1)
                           && TryReadConstant(add.SecondExpression, out var right, depth + 1)
                           && TryAdd(left, right, out value);
                case CastCall cast:
                    return TryCast(cast.DataType, cast.Parameter, depth + 1, out value);
                case ConvertCall { Style: null } convert:
                    return TryCast(convert.DataType, convert.Parameter, depth + 1, out value);
                case FunctionCall { CallTarget: null } function:
                    var args = function.Parameters;
                    var name = function.FunctionName.Value;
                    var unicode = name.Equals("NCHAR", StringComparison.OrdinalIgnoreCase);
                    if ((unicode || name.Equals("CHAR", StringComparison.OrdinalIgnoreCase))
                        && args.Count == 1 && TryReadConstant(args[0], out var code, depth + 1)
                        && !code.IsString && decimal.TryParse(code.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var point))
                    {
                        value = new ConfigScalarValue(point >= 0 && point <= (unicode ? 65535 : 255)
                            ? ((char)(int)point).ToString()
                            : null);
                        return true;
                    }

                    return name.Equals("REPLACE", StringComparison.OrdinalIgnoreCase)
                           && args.Count == 3
                           && TryReadConstant(args[0], out var source, depth + 1)
                           && TryReadConstant(args[1], out var oldValue, depth + 1)
                           && TryReadConstant(args[2], out var newValue, depth + 1)
                           && TryReplace(source.Value, oldValue.Value, newValue.Value, out value);
                default:
                    return false;
            }
        }

        private bool TryCast(DataTypeReference type, ScalarExpression expression, int depth, out ConfigScalarValue value)
        {
            value = default;
            if (type is not SqlDataTypeReference text
                || text.SqlDataTypeOption is not (SqlDataTypeOption.NVarChar or SqlDataTypeOption.VarChar
                    or SqlDataTypeOption.NChar or SqlDataTypeOption.Char)
                || !TryReadConstant(expression, out var inner, depth))
            {
                return false;
            }

            if (inner.Value is null || text.Parameters.FirstOrDefault() is MaxLiteral)
            {
                value = new ConfigScalarValue(inner.Value);
                return true;
            }

            // CAST and CONVERT default to length 30 when no length is specified.
            var length = 30;
            if (text.Parameters.Count > 0
                && (!int.TryParse(text.Parameters[0].Value, out length) || length is < 1 or > 8000))
            {
                return false;
            }

            if (!Reserve(length))
            {
                return false;
            }

            var result = inner.Value;
            if (result.Length > length)
            {
                result = result[..length];
            }
            else if (text.SqlDataTypeOption is SqlDataTypeOption.Char or SqlDataTypeOption.NChar)
            {
                result = result.PadRight(length);
            }

            value = new ConfigScalarValue(result);
            return true;
        }

        private bool TryAdd(ConfigScalarValue left, ConfigScalarValue right, out ConfigScalarValue value)
        {
            value = default;
            if (left.Value is null || right.Value is null)
            {
                return true;
            }

            if (!left.IsString || !right.IsString || !Reserve(left.Value.Length + right.Value.Length))
            {
                return false;
            }

            value = new ConfigScalarValue(left.Value + right.Value);
            return true;
        }

        private bool TryReplace(string? source, string? oldValue, string? newValue, out ConfigScalarValue value)
        {
            value = default;
            if (source is null || oldValue is null || newValue is null)
            {
                return true;
            }

            if (!Reserve(source.Length))
            {
                return false;
            }

            if (oldValue.Length == 0)
            {
                value = new ConfigScalarValue(source);
                return true;
            }

            // Check growth before allocating the replacement, counting non-overlapping matches.
            var growth = newValue.Length - oldValue.Length;
            if (growth > 0)
            {
                var length = source.Length;
                var offset = 0;
                while ((offset = source.IndexOf(oldValue, offset, StringComparison.Ordinal)) >= 0)
                {
                    length += growth;
                    if (length > MaxFoldedLength || !Reserve(growth))
                    {
                        return false;
                    }

                    offset += oldValue.Length;
                }
            }

            value = new ConfigScalarValue(source.Replace(oldValue, newValue, StringComparison.Ordinal));
            return true;
        }

        private bool Reserve(int length)
        {
            if (length > MaxFoldedLength || length > _remainingChars)
            {
                return false;
            }

            _remainingChars -= length;
            return true;
        }

        private static (string Schema, string Table) ReadTarget(SchemaObjectName objectName) => (
            objectName.SchemaIdentifier?.Value ?? "dbo",
            objectName.BaseIdentifier?.Value ?? string.Empty);

        private static string ReadColumnName(ColumnReferenceExpression? expression) =>
            expression?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value ?? string.Empty;
    }

    private sealed class NamedTableCollector : TSqlFragmentVisitor
    {
        public List<NamedTableReference> Tables { get; } = [];

        public override void ExplicitVisit(NamedTableReference node)
        {
            Tables.Add(node);
            base.ExplicitVisit(node);
        }
    }

    private readonly record struct ConfigScalarValue(string? Value, bool IsString = true);
}

internal sealed record ConfigPatchAnalysis(
    bool SyntaxValid,
    ConfigPatchExpectation[] Patches,
    ConfigPatchDiagnostic[] Diagnostics);

internal sealed record ConfigPatchExpectation(
    string Schema,
    string Table,
    string Column,
    ConfigPatchPredicate[] Predicates,
    string Operation,
    string? ExpectedValue,
    string? OldValue,
    string? NewValue,
    int Line,
    int ColumnPosition);

internal sealed record ConfigPatchPredicate(string Column, string? Value);

internal sealed record ConfigPatchDiagnostic(
    string Category,
    string Severity,
    string Message,
    int? Line,
    int? Column);
