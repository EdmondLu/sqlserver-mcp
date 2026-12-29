using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal static class TsqlCatchAnalysis
{
    private static readonly Regex DoomedTransactionPredicateRegex = new(
        @"(?:\bXACT_STATE\s*\(\s*\)\s*=\s*-\s*1\b|\b-\s*1\s*=\s*XACT_STATE\s*\(\s*\))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static IEnumerable<TsqlValidationDiagnostic> FindDoomedTransactionCatchWrites(TSqlFragment? fragment)
    {
        if (fragment is null)
        {
            return [];
        }

        var visitor = new CatchTransactionSafetyVisitor();
        fragment.Accept(visitor);
        return visitor.Diagnostics;
    }

    private static string ReadFragmentText(TSqlFragment fragment)
    {
        if (fragment.ScriptTokenStream is null
            || fragment.FirstTokenIndex < 0
            || fragment.LastTokenIndex < fragment.FirstTokenIndex)
        {
            return string.Empty;
        }

        return string.Concat(
            fragment.ScriptTokenStream
                .Skip(fragment.FirstTokenIndex)
                .Take(fragment.LastTokenIndex - fragment.FirstTokenIndex + 1)
                .Select(token => token.Text));
    }

    private sealed class CatchTransactionSafetyVisitor : TSqlFragmentVisitor
    {
        public List<TsqlValidationDiagnostic> Diagnostics { get; } = [];

        public override void ExplicitVisit(TryCatchStatement node)
        {
            var bodyVisitor = new CatchBodySafetyVisitor();
            node.CatchStatements.Accept(bodyVisitor);
            var firstGuardOffset = bodyVisitor.DoomedTransactionGuardOffsets
                .DefaultIfEmpty(int.MaxValue)
                .Min();
            var operationsBeforeGuard = bodyVisitor.DangerousOperations
                .Where(operation => operation.StartOffset < firstGuardOffset)
                .OrderBy(operation => operation.StartOffset)
                .ToArray();
            if (firstGuardOffset == int.MaxValue && bodyVisitor.DangerousOperations.Count > 0)
            {
                var operationsWithoutGuard = bodyVisitor.DangerousOperations
                    .OrderBy(operation => operation.StartOffset)
                    .ToArray();
                var first = operationsWithoutGuard[0];
                var operationKinds = operationsWithoutGuard
                    .Select(operation => operation.Kind)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Diagnostics.Add(new TsqlValidationDiagnostic(
                    "doomed_transaction_write_without_guard",
                    "warning",
                    $"CATCH executes {operationsWithoutGuard.Length} potential write operation{(operationsWithoutGuard.Length == 1 ? string.Empty : "s")} without first checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.",
                    first.Line,
                    first.Column,
                    string.Join(", ", operationKinds),
                    "Add `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."));
            }
            else if (operationsBeforeGuard.Length > 0)
            {
                var first = operationsBeforeGuard[0];
                var operationKinds = operationsBeforeGuard
                    .Select(operation => operation.Kind)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Diagnostics.Add(new TsqlValidationDiagnostic(
                    "doomed_transaction_write_before_guard",
                    "warning",
                    $"CATCH executes {operationsBeforeGuard.Length} potential write operation{(operationsBeforeGuard.Length == 1 ? string.Empty : "s")} before checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.",
                    first.Line,
                    first.Column,
                    string.Join(", ", operationKinds),
                    "Move `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."));
            }

            base.ExplicitVisit(node);
        }
    }

    private sealed class CatchBodySafetyVisitor : TSqlFragmentVisitor
    {
        public List<int> DoomedTransactionGuardOffsets { get; } = [];

        public List<TsqlCatchWriteOperation> DangerousOperations { get; } = [];

        public override void ExplicitVisit(TryCatchStatement node)
        {
            // A nested TRY/CATCH is analyzed independently by CatchTransactionSafetyVisitor.
        }

        public override void ExplicitVisit(IfStatement node)
        {
            if (DoomedTransactionPredicateRegex.IsMatch(ReadFragmentText(node.Predicate)))
            {
                var terminalVisitor = new CatchGuardTerminalVisitor();
                node.ThenStatement.Accept(terminalVisitor);
                if (terminalVisitor.FirstThrowOffset is int throwOffset)
                {
                    DoomedTransactionGuardOffsets.Add(throwOffset);
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DropTableStatement node)
        {
            AddOperation("DROP TABLE", node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CreateTableStatement node)
        {
            AddOperation("CREATE TABLE", node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectStatement node)
        {
            if (node.Into is not null)
            {
                AddOperation("SELECT INTO", node);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            AddOperation("INSERT", node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UpdateStatement node)
        {
            AddOperation("UPDATE", node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeleteStatement node)
        {
            AddOperation("DELETE", node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(MergeStatement node)
        {
            AddOperation("MERGE", node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(TruncateTableStatement node)
        {
            AddOperation("TRUNCATE TABLE", node);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecuteStatement node)
        {
            AddOperation("EXECUTE", node);
            base.ExplicitVisit(node);
        }

        private void AddOperation(string kind, TSqlFragment node)
        {
            DangerousOperations.Add(new TsqlCatchWriteOperation(
                kind,
                node.StartOffset,
                node.StartLine,
                node.StartColumn));
        }
    }

    private sealed class CatchGuardTerminalVisitor : TSqlFragmentVisitor
    {
        public int? FirstThrowOffset { get; private set; }

        public override void ExplicitVisit(ThrowStatement node)
        {
            FirstThrowOffset = FirstThrowOffset is null
                ? node.StartOffset
                : Math.Min(FirstThrowOffset.Value, node.StartOffset);
            base.ExplicitVisit(node);
        }
    }
}

internal sealed record TsqlCatchWriteOperation(
    string Kind,
    int StartOffset,
    int Line,
    int Column);
