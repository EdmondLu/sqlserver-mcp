using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed class ReadonlySqlGuard
{
    private const int MaxBatchStatements = 150;

    private static readonly HashSet<string> AllowedDatabaseScopedDmvs = new(StringComparer.OrdinalIgnoreCase)
    {
        "sys.dm_db_partition_stats"
    };

    private static readonly HashSet<string> AllowedReadOnlyMetadataFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "sys.dm_exec_describe_first_result_set"
    };

    private readonly SqlServerMcpOptions _options;

    public ReadonlySqlGuard(SqlServerMcpOptions options)
    {
        _options = options;
    }

    public void ValidateReadonlyQuery(string sql, string? currentDatabase = null)
    {
        ValidateReadonlySelect(
            sql,
            "Only one read-only SELECT or WITH CTE query is supported.",
            allowOpenQuery: true,
            currentDatabase);
    }

    public void ValidateShowplanQuery(string sql, string? currentDatabase = null)
    {
        ValidateReadonlySelect(
            sql,
            "Only one read-only SELECT or WITH CTE query can be explained.",
            allowOpenQuery: true,
            currentDatabase, SqlPermission.Select | SqlPermission.Showplan);
    }

    public void ValidateReadonlyBatch(string sql, string? currentDatabase = null)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL batch is required.");
        }

        var parser = new TSql180Parser(initialQuotedIdentifiers: false);
        var fragment = parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count > 0)
        {
            var parseErrors = errors.Select(ToParseErrorDetail).ToArray();
            throw new SqlMcpException(
                ErrorCodes.SqlParseFailed,
                "SQL batch parse failed.",
                string.Join("; ", parseErrors.Select(error => error.Summary)),
                "Use one batch containing only local variables, local #temp state, and read-only SELECT statements.",
                errorDetails: new
                {
                    stage = "parse",
                    reasons = parseErrors.Select(error => new
                    {
                        error.Line,
                        error.Column,
                        error.Message
                    }).ToArray()
                });
        }

        if (fragment is not TSqlScript script)
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL did not parse as a T-SQL script.");
        }

        if (script.Batches.Count != 1)
        {
            throw GuardRejected(
                [$"Batch separator count produced {script.Batches.Count} batches; exactly one executable batch is required."],
                script.Batches.Sum(batch => batch.Statements.Count));
        }

        // ScriptDom traverses both branches, block contents and predicates for each visitor.
        var batchVisitor = new ReadonlyBatchVisitor();
        fragment.Accept(batchVisitor);
        var statementCount = batchVisitor.StatementCount;
        if (statementCount == 0 || statementCount > MaxBatchStatements)
        {
            throw GuardRejected(
                [$"Statement count {statementCount} is outside the allowed range 1..{MaxBatchStatements}."],
                statementCount);
        }

        if (!batchVisitor.HasResultSet)
        {
            batchVisitor.Errors.Add("At least one SELECT result set is required.");
        }

        var effectiveDatabase = string.IsNullOrWhiteSpace(currentDatabase)
            ? _options.Database
            : currentDatabase;
        var scope = TableScopeCollector.Collect(fragment);
        var objectVisitor = new GuardVisitor(
            _options.Security, _options.GetEffectiveAllowedDatabases(),
            allowOpenQuery: false,
            scope,
            currentDatabase: effectiveDatabase);
        fragment.Accept(objectVisitor);
        var allErrors = batchVisitor.Errors.Concat(objectVisitor.Errors).Distinct().ToArray();
        if (allErrors.Length > 0)
        {
            throw GuardRejected(allErrors, statementCount, objectVisitor.HasCrossDatabaseRejection);
        }
    }

    private static SqlMcpException GuardRejected(
        IReadOnlyList<string> reasons,
        int statementCount,
        bool hasCrossDatabaseRejection = false)
    {
        const string baseHint = "Use SELECT result sets, IF/BEGIN..END, DECLARE, SET @local, safe session options such as SET NOCOUNT ON, CREATE/SELECT INTO local #temp, CREATE INDEX ON #temp, DROP TABLE #temp, TRUNCATE TABLE #temp, and INSERT/UPDATE/DELETE on local #temp or @table variables. The MCP-owned transaction is always rolled back. Use schema.object only after confirming the configured database is the intended target.";
        var hint = hasCrossDatabaseRejection
            ? $"当前库请去掉库名前缀（改用 schema.object），切换同实例允许的其他库请传 database 参数。{baseHint}"
            : baseHint;

        return new SqlMcpException(
            ErrorCodes.SqlGuardRejected,
            "SQL batch was rejected by read-only guard.",
            string.Join("; ", reasons),
            hint,
            errorDetails: new
            {
                stage = "ast_validation",
                statementCount,
                reasons,
                permanentWritesAllowed = false,
                dynamicSqlAllowed = false,
                explicitTransactionsAllowed = false
            });
    }

    private void ValidateReadonlySelect(string sql, string parseHint, bool allowOpenQuery,
        string? currentDatabase = null, SqlPermission crossDatabasePermissions = SqlPermission.Select)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL is required.");
        }

        var parser = new TSql180Parser(initialQuotedIdentifiers: false);
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out var errors);

        if (errors.Count > 0)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlParseFailed,
                "SQL parse failed.",
                string.Join("; ", errors.Select(AggregateParseError)),
                parseHint);
        }

        if (fragment is not TSqlScript script)
        {
            throw new SqlMcpException(ErrorCodes.SqlParseFailed, "SQL did not parse as a T-SQL script.");
        }

        var statements = script.Batches.SelectMany(batch => batch.Statements).ToList();
        const string singleSelectHint = "Submit one SELECT query at a time, or use run_readonly_batch for multi-SELECT queries or DECLARE/SET/#temp diagnostic batches.";
        if (statements.Count != 1)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                "Only a single SELECT statement is allowed.",
                singleSelectHint);
        }

        if (statements[0] is not SelectStatement selectStatement)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                $"{statements[0].GetType().Name} statements are not allowed.",
                singleSelectHint);
        }

        if (selectStatement.Into is not null)
        {
            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                "SELECT INTO is not allowed.",
                "Remove INTO and return rows directly.");
        }

        var effectiveDatabase = string.IsNullOrWhiteSpace(currentDatabase)
            ? _options.Database
            : currentDatabase;
        var scope = TableScopeCollector.Collect(selectStatement);
        var visitor = new GuardVisitor(
            _options.Security, _options.GetEffectiveAllowedDatabases(),
            allowOpenQuery,
            scope,
            remoteSql => ValidateReadonlySelect(
                remoteSql,
                "The OPENQUERY text must contain one read-only SELECT or WITH CTE query.",
                allowOpenQuery: false,
                effectiveDatabase, crossDatabasePermissions),
            effectiveDatabase, crossDatabasePermissions);
        selectStatement.Accept(visitor);

        if (visitor.Errors.Count > 0)
        {
            const string defaultHint = "Use only objects inside the configured database and avoid write or server-level operations. Database-qualified names are rejected when cross-database access is disabled, even when the qualifier names the current database. After verifying the configured target, use schema.object; do not remove a qualifier that points to a different database.";
            var hint = visitor.HasCrossDatabaseRejection
                ? $"当前库请去掉库名前缀（改用 schema.object），切换同实例允许的其他库请传 database 参数。{defaultHint}"
                : defaultHint;

            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                string.Join("; ", visitor.Errors),
                hint,
                errorDetails: new { stage = "ast_validation", reasons = visitor.Errors.ToArray() });
        }
    }

    private static string AggregateParseError(ParseError error)
    {
        return ToParseErrorDetail(error).Summary;
    }

    private static ParseErrorDetail ToParseErrorDetail(ParseError error)
    {
        var message = SensitiveDataRedactor.Redact(error.Message);
        return new ParseErrorDetail(
            error.Line,
            error.Column,
            message,
            $"Line {error.Line}, Column {error.Column}: {message}");
    }

    private static bool HasResultSetProjection(SelectStatement selectStatement)
    {
        return selectStatement.Into is null && QueryReturnsRows(selectStatement.QueryExpression);
    }

    private static bool QueryReturnsRows(QueryExpression? expression)
    {
        return expression switch
        {
            QuerySpecification spec => spec.SelectElements.Count > 0
                && spec.SelectElements.Any(element => element is not SelectSetVariable),
            BinaryQueryExpression binary => QueryReturnsRows(binary.FirstQueryExpression)
                || QueryReturnsRows(binary.SecondQueryExpression),
            QueryParenthesisExpression paren => QueryReturnsRows(paren.QueryExpression),
            _ => false
        };
    }

    private sealed class TableScopeCollector : TSqlFragmentVisitor
    {
        public HashSet<string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> BareTableNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> TwoPartTableNames { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static TableScopeCollector Collect(TSqlFragment fragment)
        {
            var collector = new TableScopeCollector();
            fragment.Accept(collector);
            return collector;
        }

        public override void ExplicitVisit(NamedTableReference node)
        {
            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                Aliases.Add(node.Alias.Value);
            }

            var baseName = node.SchemaObject?.BaseIdentifier?.Value;
            if (!string.IsNullOrWhiteSpace(baseName))
            {
                BareTableNames.Add(baseName);
                var schemaName = node.SchemaObject?.SchemaIdentifier?.Value;
                if (!string.IsNullOrWhiteSpace(schemaName))
                {
                    TwoPartTableNames.Add($"{schemaName}.{baseName}");
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(VariableTableReference node)
        {
            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                Aliases.Add(node.Alias.Value);
            }

            if (!string.IsNullOrWhiteSpace(node.Variable?.Name))
            {
                Aliases.Add(node.Variable.Name);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(TableReferenceWithAlias node)
        {
            if (!string.IsNullOrWhiteSpace(node.Alias?.Value))
            {
                Aliases.Add(node.Alias.Value);
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CommonTableExpression node)
        {
            if (!string.IsNullOrWhiteSpace(node.ExpressionName?.Value))
            {
                Aliases.Add(node.ExpressionName.Value);
                BareTableNames.Add(node.ExpressionName.Value);
            }

            base.ExplicitVisit(node);
        }
    }

    private sealed class GuardVisitor : TSqlFragmentVisitor
    {
        private static readonly HashSet<string> ServerLevelDmvPrefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            "sys.dm_exec_",
            "sys.dm_os_",
            "sys.dm_server_",
            "sys.dm_io_",
            "sys.dm_tran_"
        };

        private readonly SecurityOptions _security;
        private readonly IReadOnlyCollection<string> _allowedDatabases;
        private readonly bool _allowOpenQuery;
        private readonly TableScopeCollector _scope;
        private readonly Action<string>? _validateOpenQuery;
        private readonly string? _currentDatabase;
        private readonly SqlPermission _crossDatabasePermissions;

        public GuardVisitor(
            SecurityOptions security, IReadOnlyCollection<string> allowedDatabases,
            bool allowOpenQuery,
            TableScopeCollector scope,
            Action<string>? validateOpenQuery = null,
            string? currentDatabase = null, SqlPermission crossDatabasePermissions = SqlPermission.Select)
        {
            _crossDatabasePermissions = crossDatabasePermissions;
            _security = security;
            _allowedDatabases = allowedDatabases;
            _allowOpenQuery = allowOpenQuery;
            _scope = scope;
            _validateOpenQuery = validateOpenQuery;
            _currentDatabase = currentDatabase;
        }

        public List<string> Errors { get; } = [];

        public bool HasCrossDatabaseRejection { get; private set; }

        public override void ExplicitVisit(NamedTableReference node)
        {
            ValidateSchemaObject(node.SchemaObject);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CreateIndexStatement node)
        {
            ValidateSchemaObject(node.OnName);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
        {
            ValidateSchemaObject(node.SchemaObject);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget multiPart
                && multiPart.MultiPartIdentifier?.Identifiers is { Count: > 0 } ids)
            {
                var fnName = node.FunctionName?.Value ?? string.Empty;
                var isXmlColumnMethod = fnName is "value" or "query" or "exist" or "modify";
                var display = string.Join(".", ids.Select(id => id.Value).Concat([fnName]));

                if (ids.Count >= 4)
                {
                    Errors.Add($"Server-qualified / linked-server object reference '{display}' is not allowed.");
                }
                else if (ids.Count == 3)
                {
                    var p0 = ids[0].Value;
                    var p1 = ids[1].Value;
                    var p2 = ids[2].Value;
                    var isScopedXmlCall = isXmlColumnMethod
                        && !string.IsNullOrWhiteSpace(p0)
                        && !string.IsNullOrWhiteSpace(p1)
                        && !string.IsNullOrWhiteSpace(p2)
                        && _scope.TwoPartTableNames.Contains($"{p0}.{p1}");
                    if (!isScopedXmlCall)
                    {
                        ValidateMultipartReference(p0, p1, p2, fnName, 4, display);
                    }
                }
                else if (ids.Count == 2)
                {
                    var p0 = ids[0].Value;
                    var p1 = ids[1].Value;
                    var isScopedXmlCall = isXmlColumnMethod
                        && !string.IsNullOrWhiteSpace(p0)
                        && !string.IsNullOrWhiteSpace(p1)
                        && (_scope.Aliases.Contains(p0) || _scope.BareTableNames.Contains(p0));
                    if (!isScopedXmlCall)
                    {
                        ValidateMultipartReference(null, p0, p1, fnName, 3, display);
                    }
                }
                else if (ids.Count == 1)
                {
                    ValidateMultipartReference(null, null, ids[0].Value, fnName, 2, display);
                }
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(AdHocTableReference node)
        {
            RejectExternalDataSource("OPENDATASOURCE");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OpenQueryTableReference node)
        {
            if (_security.CrossDatabasePolicies is not null &&
                !_security.LinkedReadServers.Contains(node.LinkedServer?.Value, StringComparer.Ordinal))
            {
                Errors.Add("OPENQUERY server is not in linkedReadServers.");
                return;
            }
            if (!_allowOpenQuery || _validateOpenQuery is null)
            {
                Errors.Add("OPENQUERY is allowed only in a single guarded SELECT or WITH CTE query.");
                base.ExplicitVisit(node);
                return;
            }

            try
            {
                _validateOpenQuery(node.Query.Value);
            }
            catch (SqlMcpException ex)
            {
                var detail = string.IsNullOrWhiteSpace(ex.Detail) ? ex.Message : ex.Detail;
                Errors.Add($"OPENQUERY remote query is not allowed: {detail}");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OpenRowsetTableReference node)
        {
            RejectExternalDataSource("OPENROWSET");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(BulkOpenRowset node)
        {
            RejectExternalDataSource("OPENROWSET(BULK)");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(NextValueForExpression node)
        {
            Errors.Add("NEXT VALUE FOR is not allowed because advancing a sequence has persistent side effects.");
            base.ExplicitVisit(node);
        }

        private void ValidateSchemaObject(SchemaObjectName name)
        {
            if (name.Identifiers.Count == 0)
            {
                return;
            }

            var display = string.Join(".", name.Identifiers.Select(identifier => identifier.Value));
            ValidateMultipartReference(
                name.ServerIdentifier?.Value,
                name.DatabaseIdentifier?.Value,
                name.SchemaIdentifier?.Value,
                name.BaseIdentifier?.Value ?? string.Empty,
                name.Identifiers.Count,
                display);
        }

        private void ValidateMultipartReference(
            string? serverName,
            string? databaseName,
            string? schemaName,
            string baseName,
            int partCount,
            string display)
        {
            if (baseName.StartsWith("##", StringComparison.Ordinal))
            {
                Errors.Add($"Global temporary object '{baseName}' is not allowed; only local #temp state is permitted in guarded SQL.");
                return;
            }

            if (serverName is not null || partCount >= 4)
            {
                Errors.Add($"Server-qualified / linked-server object reference '{display}' is not allowed.");
                return;
            }

            if (databaseName is not null || partCount == 3)
            {
                if (string.IsNullOrWhiteSpace(databaseName))
                {
                    Errors.Add($"Malformed database-qualified object reference '{display}' is not allowed.");
                    return;
                }

                if (!_security.AllowCrossDatabase)
                {
                    HasCrossDatabaseRejection = true;
                    var isSameDb = !string.IsNullOrWhiteSpace(_currentDatabase)
                        && string.Equals(databaseName, _currentDatabase, StringComparison.OrdinalIgnoreCase);
                    var sameDbNote = isSameDb
                        ? $" (matches current database '{_currentDatabase}'; omit database prefix and use schema.object)"
                        : string.Empty;
                    Errors.Add($"Cross-database object reference '{display}' is not allowed{sameDbNote}.");
                    return;
                }

                if (!_security.AllowSystemDatabases && SecurityOptions.SystemDatabases.Contains(databaseName))
                {
                    Errors.Add($"System database reference '{databaseName}' is not allowed.");
                    return;
                }
                var allowed = _security.CrossDatabasePolicies is { } policies
                    ? policies.TryGetValue(databaseName, out var other) && other.Has(_crossDatabasePermissions)
                    : _allowedDatabases.Contains(databaseName, StringComparer.OrdinalIgnoreCase);
                if (!allowed)
                {
                    HasCrossDatabaseRejection = true;
                    Errors.Add($"Database '{databaseName}' lacks required cross-database permissions ({_crossDatabasePermissions}).");
                    return;
                }
            }

            var twoPartName = !string.IsNullOrWhiteSpace(schemaName)
                ? $"{schemaName}.{baseName}"
                : baseName;

            if (twoPartName.StartsWith("sys.dm_", StringComparison.OrdinalIgnoreCase))
            {
                ValidateDmv(twoPartName);
            }
        }

        private void ValidateDmv(string twoPartName)
        {
            if (!_security.AllowDmvQueries)
            {
                Errors.Add($"DMV query '{twoPartName}' is not allowed by config.");
                return;
            }

            if (AllowedDatabaseScopedDmvs.Contains(twoPartName))
            {
                return;
            }

            if (AllowedReadOnlyMetadataFunctions.Contains(twoPartName))
            {
                return;
            }

            if (!_security.AllowServerLevelDmv && ServerLevelDmvPrefixes.Any(twoPartName.StartsWith))
            {
                Errors.Add($"Server-level DMV query '{twoPartName}' is not allowed by config.");
            }
        }

        private void RejectExternalDataSource(string feature)
        {
            Errors.Add($"External data source feature '{feature}' is not allowed.");
        }
    }

    private sealed class ReadonlyBatchVisitor : TSqlFragmentVisitor
    {
        private WithCtesAndXmlNamespaces? _currentWithCtes;

        public List<string> Errors { get; } = [];

        public override void ExplicitVisit(UpdateStatement node)
        {
            var previousCtes = _currentWithCtes;
            _currentWithCtes = node.WithCtesAndXmlNamespaces;
            try
            {
                base.ExplicitVisit(node);
            }
            finally
            {
                _currentWithCtes = previousCtes;
            }
        }

        public override void ExplicitVisit(DeleteStatement node)
        {
            var previousCtes = _currentWithCtes;
            _currentWithCtes = node.WithCtesAndXmlNamespaces;
            try
            {
                base.ExplicitVisit(node);
            }
            finally
            {
                _currentWithCtes = previousCtes;
            }
        }

        public int StatementCount { get; private set; }

        public bool HasResultSet { get; private set; }

        public override void Visit(TSqlStatement node)
        {
            StatementCount++;
            if (node is not (DeclareVariableStatement
                or DeclareTableVariableStatement
                or IfStatement
                or BeginEndBlockStatement
                or DropTableStatement
                or TruncateTableStatement
                or PredicateSetStatement
                or SetVariableStatement
                or CreateTableStatement
                or CreateIndexStatement
                or InsertStatement
                or UpdateStatement
                or DeleteStatement
                or SelectStatement))
            {
                Errors.Add($"{node.GetType().Name} statements are not allowed in a read-only batch.");
            }

            base.Visit(node);
        }

        public override void ExplicitVisit(TruncateTableStatement node)
        {
            if (!IsTempObject(node.TableName))
            {
                Errors.Add("TRUNCATE TABLE is allowed only for local #temp tables.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DropTableStatement node)
        {
            if (node.Objects.Count == 0 || !node.Objects.All(IsTempObject))
            {
                Errors.Add("DROP TABLE is allowed only for local #temp tables.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(PredicateSetStatement node)
        {
            const SetOptions allowed = SetOptions.NoCount | SetOptions.AnsiNulls | SetOptions.QuotedIdentifier
                | SetOptions.ArithAbort | SetOptions.ConcatNullYieldsNull | SetOptions.XactAbort;
            if (node.Options == SetOptions.None || (node.Options & ~allowed) != 0)
            {
                Errors.Add("Only SET NOCOUNT, ANSI_NULLS, QUOTED_IDENTIFIER, ARITHABORT, CONCAT_NULL_YIELDS_NULL and XACT_ABORT are allowed.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CreateTableStatement node)
        {
            if (!IsTempObject(node.SchemaObjectName))
            {
                Errors.Add("CREATE TABLE is allowed only for local #temp tables.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(CreateIndexStatement node)
        {
            if (!IsTempObject(node.OnName))
            {
                Errors.Add("CREATE INDEX is allowed only on local #temp tables.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(InsertSpecification node)
        {
            if (!IsTempOrTableVariableTarget(node.Target))
            {
                Errors.Add("INSERT is allowed only when the target is a local #temp table or @table variable.");
            }

            if (node.InsertSource is not (SelectInsertSource or ValuesInsertSource))
            {
                Errors.Add($"{node.InsertSource.GetType().Name} is not an allowed INSERT source; INSERT EXEC and uncertain sources are rejected.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UpdateSpecification node)
        {
            if (!IsTempWriteTarget(node.Target, node.FromClause, _currentWithCtes))
            {
                Errors.Add("UPDATE is allowed only when the target is a local #temp table or @table variable, directly or through one uniquely resolved top-level alias.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeleteSpecification node)
        {
            if (!IsTempWriteTarget(node.Target, node.FromClause, _currentWithCtes))
            {
                Errors.Add("DELETE is allowed only when the target is a local #temp table or @table variable, directly or through one uniquely resolved top-level alias.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(OutputIntoClause node)
        {
            if (!IsTempOrTableVariableTarget(node.IntoTable))
            {
                Errors.Add("OUTPUT INTO is allowed only when the target is a local #temp table or @table variable.");
            }

            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectStatement node)
        {
            HasResultSet |= HasResultSetProjection(node);
            if (node.Into is not null && !IsTempObject(node.Into))
            {
                Errors.Add("SELECT INTO is allowed only for a local #temp table.");
            }

            base.ExplicitVisit(node);
        }

        private static bool IsTempOrTableVariableTarget(TableReference? target)
        {
            return target switch
            {
                NamedTableReference named => IsTempObject(named.SchemaObject),
                VariableTableReference tableVar => IsLocalTableVariable(tableVar),
                _ => false
            };
        }

        private static bool IsLocalTableVariable(VariableTableReference? tableVar)
        {
            var name = tableVar?.Variable?.Name;
            return name is { Length: > 1 }
                   && name[0] == '@'
                   && name[1] != '@';
        }

        private static bool IsTempObject(SchemaObjectName? name)
        {
            var identifier = name?.BaseIdentifier?.Value;
            return identifier is { Length: > 1 }
                   && identifier[0] == '#'
                   && identifier[1] != '#'
                   && name!.Identifiers.Count == 1;
        }

        private static bool IsTempWriteTarget(
            TableReference? target,
            FromClause? fromClause,
            WithCtesAndXmlNamespaces? ctes)
        {
            if (target is VariableTableReference varTarget)
            {
                return IsLocalTableVariable(varTarget);
            }

            if (target is not NamedTableReference namedTarget)
            {
                return false;
            }

            if (IsTempObject(namedTarget.SchemaObject))
            {
                return true;
            }

            if (namedTarget.SchemaObject.Identifiers.Count != 1)
            {
                return false;
            }

            var targetName = namedTarget.SchemaObject.BaseIdentifier?.Value;
            if (string.IsNullOrWhiteSpace(targetName))
            {
                return false;
            }

            if (fromClause is not null)
            {
                var aliasMatches = fromClause.TableReferences
                    .SelectMany(EnumerateTopLevelTables)
                    .Where(table => GetAlias(table)?.Equals(targetName, StringComparison.OrdinalIgnoreCase) == true)
                    .ToArray();
                if (aliasMatches.Length == 1)
                {
                    return IsTempOrTableVarOrSingleLayerTempCte(aliasMatches[0], ctes);
                }

                if (aliasMatches.Length > 1)
                {
                    return false;
                }
            }

            return IsSingleLayerTempCte(targetName, ctes);
        }

        private static bool IsTempOrTableVarOrSingleLayerTempCte(
            TableReference reference,
            WithCtesAndXmlNamespaces? ctes)
        {
            return reference switch
            {
                NamedTableReference named => IsTempObject(named.SchemaObject)
                    || (named.SchemaObject.Identifiers.Count == 1
                        && IsSingleLayerTempCte(named.SchemaObject.BaseIdentifier?.Value, ctes)),
                VariableTableReference tableVar => IsLocalTableVariable(tableVar),
                _ => false
            };
        }

        private static bool IsSingleLayerTempCte(string? cteName, WithCtesAndXmlNamespaces? ctes)
        {
            if (string.IsNullOrWhiteSpace(cteName) || ctes?.CommonTableExpressions is null)
            {
                return false;
            }

            var matches = ctes.CommonTableExpressions
                .Where(cte => string.Equals(cte.ExpressionName?.Value, cteName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length != 1)
            {
                return false;
            }

            if (matches[0].QueryExpression is not QuerySpecification querySpec
                || querySpec.FromClause is null
                || querySpec.FromClause.TableReferences.Count != 1)
            {
                return false;
            }

            return IsTempOrTableVariableTarget(querySpec.FromClause.TableReferences[0]);
        }

        private static string? GetAlias(TableReference reference)
        {
            return reference switch
            {
                NamedTableReference named => named.Alias?.Value,
                VariableTableReference tableVar => tableVar.Alias?.Value,
                _ => null
            };
        }

        private static IEnumerable<TableReference> EnumerateTopLevelTables(TableReference reference)
        {
            switch (reference)
            {
                case NamedTableReference named:
                    yield return named;
                    break;
                case VariableTableReference tableVar:
                    yield return tableVar;
                    break;
                case JoinTableReference join:
                    foreach (var table in EnumerateTopLevelTables(join.FirstTableReference))
                    {
                        yield return table;
                    }

                    foreach (var table in EnumerateTopLevelTables(join.SecondTableReference))
                    {
                        yield return table;
                    }

                    break;
                case JoinParenthesisTableReference parenthesized:
                    foreach (var table in EnumerateTopLevelTables(parenthesized.Join))
                    {
                        yield return table;
                    }

                    break;
            }
        }
    }

    private sealed record ParseErrorDetail(int Line, int Column, string Message, string Summary);
}
