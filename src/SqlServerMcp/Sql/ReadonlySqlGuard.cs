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
            isRemote: false,
            currentDatabase);
    }

    public void ValidateShowplanQuery(string sql, string? currentDatabase = null)
    {
        ValidateReadonlySelect(
            sql,
            "Only one read-only SELECT or WITH CTE query can be explained.",
            isRemote: false,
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
        var objectVisitor = new GuardVisitor(
            _options.Security, _options.GetEffectiveAllowedDatabases(),
            isRemote: false,
            currentDatabase: effectiveDatabase);
        fragment.Accept(objectVisitor);
        var allErrors = batchVisitor.Errors.Concat(objectVisitor.Errors).Distinct().ToArray();
        if (allErrors.Length > 0)
        {
            throw GuardRejected(allErrors, statementCount, objectVisitor);
        }
    }

    private static SqlMcpException GuardRejected(
        IReadOnlyList<string> reasons,
        int statementCount,
        GuardVisitor? visitor = null)
    {
        const string baseHint = "Use SELECT result sets, IF/BEGIN..END, DECLARE, SET @local, safe session options such as SET NOCOUNT ON, CREATE/SELECT INTO local #temp, CREATE INDEX ON #temp, DROP TABLE #temp, TRUNCATE TABLE #temp, and INSERT/UPDATE/DELETE on local #temp or @table variables. The MCP-owned transaction is always rolled back. Use schema.object only after confirming the configured database is the intended target.";

        return new SqlMcpException(
            ErrorCodes.SqlGuardRejected,
            "SQL batch was rejected by read-only guard.",
            string.Join("; ", reasons),
            visitor?.RejectionHint(baseHint) ?? baseHint,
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

    private void ValidateReadonlySelect(string sql, string parseHint, bool isRemote,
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
        var visitor = new GuardVisitor(
            _options.Security, _options.GetEffectiveAllowedDatabases(),
            isRemote,
            remoteSql => ValidateReadonlySelect(
                remoteSql,
                "The OPENQUERY text must contain one read-only SELECT or WITH CTE query.",
                isRemote: true,
                effectiveDatabase, crossDatabasePermissions),
            effectiveDatabase, crossDatabasePermissions);
        selectStatement.Accept(visitor);

        if (visitor.Errors.Count > 0)
        {
            const string defaultHint = "Use only objects inside the configured database and avoid write or server-level operations. Database-qualified names are rejected when cross-database access is disabled, even when the qualifier names the current database. After verifying the configured target, use schema.object; do not remove a qualifier that points to a different database.";

            throw new SqlMcpException(
                ErrorCodes.SqlGuardRejected,
                "SQL was rejected by read-only guard.",
                string.Join("; ", visitor.Errors),
                visitor.RejectionHint(defaultHint),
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

    private static IEnumerable<TableReferenceWithAlias> EnumerateTopLevelTables(TableReference source) => source switch
    {
        JoinTableReference join => EnumerateTopLevelTables(join.FirstTableReference)
            .Concat(EnumerateTopLevelTables(join.SecondTableReference)),
        JoinParenthesisTableReference group => EnumerateTopLevelTables(group.Join),
        TableReferenceWithAlias table => [table],
        _ => []
    };

    private static string? ExposedName(TableReferenceWithAlias source) =>
        source.Alias?.Value ?? (source as NamedTableReference)?.SchemaObject.BaseIdentifier?.Value;

    private sealed class GuardVisitor : TSqlFragmentVisitor
    {
        private static readonly string[] ServerLevelDmvPrefixes =
        [
            "sys.dm_exec_",
            "sys.dm_os_",
            "sys.dm_server_",
            "sys.dm_io_",
            "sys.dm_tran_"
        ];

        private readonly SecurityOptions _security;
        private readonly IReadOnlyCollection<string> _allowedDatabases;
        private readonly bool _isRemote;
        private readonly Action<string>? _validateOpenQuery;
        private readonly string? _currentDatabase;
        private readonly SqlPermission _crossDatabasePermissions;
        private FromClause? _from;
        private bool _hasCrossDatabaseRejection;
        private bool _hasAmbiguousXmlCall;

        public GuardVisitor(
            SecurityOptions security, IReadOnlyCollection<string> allowedDatabases,
            bool isRemote,
            Action<string>? validateOpenQuery = null,
            string? currentDatabase = null, SqlPermission crossDatabasePermissions = SqlPermission.Select)
        {
            _crossDatabasePermissions = crossDatabasePermissions;
            _security = security;
            _allowedDatabases = allowedDatabases;
            _isRemote = isRemote;
            _validateOpenQuery = validateOpenQuery;
            _currentDatabase = currentDatabase;
        }

        public List<string> Errors { get; } = [];

        public string RejectionHint(string defaultHint)
        {
            if (_hasAmbiguousXmlCall)
                return "XML 列方法与带库名的函数调用有歧义。若要读取 XML 列，请给列引用加括号，例如 "
                    + "(i.doc).value('(/x)[1]', 'int')、(n.item).value('.', 'int')、(i.doc).query('/x') 或 (i.doc).exist('/x')。"
                    + "若调用跨库函数，请保留库名并核对目标库权限。";

            return _hasCrossDatabaseRejection
                ? $"当前库请去掉库名前缀（改用 schema.object），切换同实例允许的其他库请传 database 参数。{defaultHint}"
                : defaultHint;
        }

        public override void Visit(TableReference node)
        {
            // Every admitted source must expose its objects as SchemaObjectName children
            // or have a dedicated check below. Never treat an unknown rowset as local.
            switch (node)
            {
                case NamedTableReference or VariableTableReference or SchemaObjectFunctionTableReference
                    or QueryDerivedTable or InlineDerivedTable or QualifiedJoin or UnqualifiedJoin
                    or JoinParenthesisTableReference or OdbcQualifiedJoinTableReference
                    or PivotedTableReference or UnpivotedTableReference
                    or OpenJsonTableReference or OpenXmlTableReference or OpenQueryTableReference
                    or ChangeTableChangesTableReference or ChangeTableVersionTableReference
                    or FullTextTableReference or SemanticTableReference:
                case GlobalFunctionTableReference f when
                    f.Name.Value.Equals("STRING_SPLIT", StringComparison.OrdinalIgnoreCase)
                    || f.Name.Value.Equals("GENERATE_SERIES", StringComparison.OrdinalIgnoreCase):
                case VariableMethodCallTableReference { MethodName.Value: "nodes" }:
                    break;
                case DataModificationTableReference:
                    Errors.Add("Nested data modification is not allowed, including DML with OUTPUT as a table source.");
                    break;
                case AdHocTableReference:
                    RejectExternalDataSource("OPENDATASOURCE");
                    break;
                case OpenRowsetTableReference or BulkOpenRowset or InternalOpenRowset or OpenRowsetCosmos:
                    RejectExternalDataSource("OPENROWSET");
                    break;
                default:
                    Errors.Add($"Unsupported table source: {node.GetType().Name}.");
                    break;
            }
            base.Visit(node);
        }

        public override void ExplicitVisit(SchemaObjectName node)
        {
            ValidateIdentifier(node.Identifiers);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UserDataTypeReference node)
        {
            // ScriptDom also classifies SQL Server's built-in sysname alias as a UDT.
            var ids = node.Name.Identifiers;
            if (ids.Count is not (1 or 2) ||
                !string.Equals(ids[^1].Value, "sysname", StringComparison.OrdinalIgnoreCase) ||
                (ids.Count == 2 && !string.Equals(ids[0].Value, "sys", StringComparison.OrdinalIgnoreCase)))
                Errors.Add("User-defined data types are not allowed.");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UserDefinedTypeCallTarget node) =>
            Errors.Add("User-defined type methods are not allowed.");

        public override void ExplicitVisit(UserDefinedTypePropertyAccess node) =>
            Errors.Add("User-defined type properties are not allowed.");

        public override void ExplicitVisit(PartitionFunctionCall node)
        {
            if (node.DatabaseName is { } database)
                ValidateMultipartReference([database.Value, "$PARTITION", node.FunctionName.Value]);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            // The last component is the column, not part of its object qualifier.
            if (node.MultiPartIdentifier?.Identifiers is { Count: >= 4 } ids)
                ValidateMultipartReference(ids.SkipLast(1).Select(i => i.Value).ToArray());
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SelectStarExpression node)
        {
            if (node.Qualifier?.Identifiers is { Count: >= 3 } ids)
                ValidateIdentifier(ids);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(PivotedTableReference node)
        {
            ValidateIdentifier(node.AggregateFunctionIdentifier.Identifiers);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
            var previous = _from;
            _from = node.FromClause;
            base.ExplicitVisit(node);
            _from = previous;
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget target &&
                target.MultiPartIdentifier.Identifiers is { Count: > 0 } ids)
            {
                // Only the standalone validator exempts scoped XML calls. V4 still checks the qualified name.
                var xmlColumn = !_isRemote && MatchesXmlColumnMethod(node, ids);
                if (_security.CrossDatabasePolicies is not null || !xmlColumn)
                    ValidateMultipartReference([.. ids.Select(i => i.Value), node.FunctionName.Value], xmlColumn);
            }
            else if (node.CallTarget is ExpressionCallTarget &&
                     node.FunctionName.Value is not ("value" or "query" or "exist"))
            {
                Errors.Add("Only read-only XML methods are supported on expressions.");
            }
            base.ExplicitVisit(node);
        }

        private bool MatchesXmlColumnMethod(FunctionCall call, IList<Identifier> ids)
        {
            if (_from is null ||
                call.FunctionName.Value is not ("value" or "query" or "exist") ||
                call.Parameters.Count != (call.FunctionName.Value == "value" ? 2 : 1) ||
                call.Parameters.Any(p => p is not StringLiteral))
                return false;

            return _from.TableReferences.SelectMany(EnumerateTopLevelTables).Any(source => ids.Count switch
            {
                2 => ExposedName(source) == ids[0].Value,
                3 => source is NamedTableReference { Alias: null } table &&
                    table.SchemaObject.SchemaIdentifier?.Value == ids[0].Value &&
                    table.SchemaObject.BaseIdentifier.Value == ids[1].Value,
                _ => false
            });
        }

        public override void ExplicitVisit(OpenQueryTableReference node)
        {
            // Validate each sibling source independently. A remote query cannot open another link.
            if (_isRemote || _validateOpenQuery is null)
            {
                Errors.Add("OPENQUERY is allowed only in a single local SELECT or WITH CTE query.");
                return;
            }
            // V4 always supplies a policy map, even when the link allow-list is empty.
            if ((_security.CrossDatabasePolicies is not null || _security.LinkedReadServers.Length != 0) &&
                !_security.LinkedReadServers.Contains(node.LinkedServer?.Value, StringComparer.Ordinal))
            {
                Errors.Add("OPENQUERY server is not in linkedReadServers.");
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

        public override void ExplicitVisit(NextValueForExpression node)
        {
            Errors.Add("NEXT VALUE FOR is not allowed because advancing a sequence has persistent side effects.");
            base.ExplicitVisit(node);
        }

        private void ValidateIdentifier(IList<Identifier> ids) =>
            ValidateMultipartReference(ids.Select(i => i.Value).ToArray());

        private void NoteCrossDatabaseRejection(string databaseName, bool xmlColumn)
        {
            _hasCrossDatabaseRejection = true;
            // A table alias can also be a real database name. Keep the database hint for known targets.
            if (xmlColumn && databaseName != _currentDatabase &&
                _security.CrossDatabasePolicies is { } policies && !policies.ContainsKey(databaseName))
                _hasAmbiguousXmlCall = true;
        }

        private void ValidateMultipartReference(string[] parts, bool xmlColumn = false)
        {
            if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[^1]))
            {
                Errors.Add("Missing object name.");
                return;
            }

            var display = string.Join(".", parts);
            var baseName = parts[^1];
            var schemaName = parts.Length >= 2 ? parts[^2] : null;
            if (baseName.StartsWith("##", StringComparison.Ordinal))
            {
                Errors.Add($"Global temporary object '{baseName}' is not allowed; only local #temp state is permitted in guarded SQL.");
                return;
            }

            if (parts.Length >= 4)
            {
                Errors.Add($"Server-qualified / linked-server object reference '{display}' is not allowed.");
                return;
            }

            if (parts.Length == 3)
            {
                var databaseName = parts[0];
                if (string.IsNullOrWhiteSpace(databaseName))
                {
                    Errors.Add($"Malformed database-qualified object reference '{display}' is not allowed.");
                    return;
                }

                // An explicitly approved link has its own catalog and login mapping.
                // The local policy dictionary only describes the originating connection.
                var linkedCatalog = _isRemote && _security.LinkedReadServers.Length != 0;
                if ((_isRemote || !_security.AllowSystemDatabases) &&
                    SecurityOptions.SystemDatabases.Contains(databaseName.Trim()))
                {
                    Errors.Add($"System database reference '{databaseName}' is not allowed.");
                    return;
                }
                if (!linkedCatalog && !_security.AllowCrossDatabase)
                {
                    NoteCrossDatabaseRejection(databaseName, xmlColumn);
                    var isSameDb = string.Equals(databaseName, _currentDatabase, StringComparison.Ordinal);
                    var sameDbNote = isSameDb
                        ? $" (matches current database '{_currentDatabase}'; omit database prefix and use schema.object)"
                        : string.Empty;
                    Errors.Add($"Cross-database object reference '{display}' is not allowed{sameDbNote}.");
                    return;
                }

                if (!linkedCatalog && !HasDatabasePermission(databaseName))
                {
                    NoteCrossDatabaseRejection(databaseName, xmlColumn);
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

        private bool HasDatabasePermission(string databaseName) =>
            _security.CrossDatabasePolicies is { } policies
                ? policies.TryGetValue(databaseName, out var other) && other.Has(_crossDatabasePermissions)
                : _allowedDatabases.Contains(databaseName, StringComparer.Ordinal);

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

            if (!_security.AllowServerLevelDmv && ServerLevelDmvPrefixes.Any(prefix =>
                    twoPartName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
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

        public override void Visit(TableReferenceWithAlias node)
        {
            if (node.Alias?.Value.StartsWith('#') == true)
                Errors.Add("Table aliases cannot shadow local #temp targets.");
            base.Visit(node);
        }

        public override void ExplicitVisit(CommonTableExpression node)
        {
            if (node.ExpressionName.Value.StartsWith('#'))
                Errors.Add("CTE names cannot shadow local #temp targets.");
            base.ExplicitVisit(node);
        }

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

            if (fromClause is null)
                return IsSingleLayerTempCte(targetName, ctes);

            // Bind only to a unique source in this FROM. Falling back to a similarly
            // named CTE can authorize a different target under another collation.
            var matches = fromClause.TableReferences.SelectMany(EnumerateTopLevelTables)
                .Where(source => ExposedName(source) == targetName)
                .ToArray();
            return matches is [var match] && IsTempOrTableVarOrSingleLayerTempCte(match, ctes);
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
                .Where(cte => string.Equals(cte.ExpressionName?.Value, cteName, StringComparison.Ordinal))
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
    }

    private sealed record ParseErrorDetail(int Line, int Column, string Message, string Summary);
}
