using System.Data;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using static SqlServerMcp.Core.SearchPaging;
using static SqlServerMcp.Core.SqlText;
using static SqlServerMcp.Sql.ModuleSlices;

namespace SqlServerMcp.Sql;

internal static class ModuleOutline
{
    private static readonly string[] ModuleDefinitionNextActions =
    [
        "Use compare_local_to_db with an absolute filePath to compare definitions. Use root separately to list module candidates."
    ];

    internal static void ValidateModuleSelection(bool outline, string? keyword, string[]? keywords,
        int? startLine, int? endLine, int? occurrence)
    {
        if (outline && (keyword is not null || keywords is not null || startLine.HasValue || endLine.HasValue))
        {
            throw new SqlMcpException(ErrorCodes.ConfigInvalid,
                "outline=true cannot be combined with keyword/keywords/startLine/endLine.");
        }

        if (occurrence is <= 0)
            throw V4Config.Invalid("occurrence must be a positive 1-based value.");
        if (startLine is < 1 || endLine is < 1 || startLine > endLine)
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Invalid module definition line range.",
                $"startLine={startLine}, endLine={endLine}",
                "Use 1-based line numbers with startLine less than or equal to endLine.");
    }

    internal const string OutlineBudgetHint = "Use startLine/endLine to retrieve a smaller section.";

    internal const string DefinitionBudgetHint =
        "Use keyword/keywords or startLine/endLine to slice large module definitions within maxResultMb.";

    internal static object BuildModuleDefinitionResult(ModuleDefinitionInfo module, ModuleDefinitionSlice slice,
        string? keyword, int? occurrence, bool collapseOverlaps, bool includeLineNumbers, int maxRows)
    {
        var definition = module.Definition;
        var hint = slice.KeywordsTruncated ? "Split searches into groups of at most 20 distinct keywords."
            : slice.MatchesTruncated ? "Use a narrower keyword, a specific occurrence, or a larger maxMatches."
            : slice.Truncated ? "Use a narrower keyword, smaller line range, or lower contextLines."
            : null;
        // Both copies of the hint count toward the response budget. Keep these shorter than the original.
        if (slice.NextRangeStart is int next)
            hint = slice.KeywordsTruncated
                ? $"Next startLine={next}. Limit keywords to 20."
                : $"Continue with startLine={next}. Keep endLine if set.";

        return new
        {
            schema = module.Schema,
            name = module.Name,
            type = module.Type,
            typeDesc = module.TypeDesc,
            createDate = module.CreateDate,
            modifyDate = module.ModifyDate,
            definition = slice.Definition,
            slices = slice.IsPartial ? slice.Slices : null,
            definitionLength = definition.Length,
            definitionSha256 = ComputeSha256Hex(definition),
            lineCount = slice.TotalLines,
            selection = new
            {
                slice.Reason,
                keyword = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim(),
                slice.Keywords,
                slice.KeywordsTruncated,
                slice.ContextLines,
                slice.BeforeLines,
                slice.AfterLines,
                slice.MaxMatches,
                slice.TotalMatchingLines,
                slice.MatchesTruncated,
                occurrence = slice.TotalMatchingLines.HasValue ? occurrence : null,
                collapseOverlaps,
                includeLineNumbers,
                slice.StartLine,
                slice.EndLine,
                slice.SelectedLineCount,
                slice.IsPartial,
                slice.Truncated,
                slice.MatchedLines
            },
            resultInfo = BuildResultInfo(
                slice.SelectedLineCount,
                GetModuleDefinitionEffectiveLimit(slice.Reason, maxRows),
                slice.Truncated,
                hint,
                slice.Reason,
                new
                {
                    totalLines = slice.TotalLines,
                    slice.IsPartial,
                    slice.StartLine,
                    slice.EndLine,
                    matchedLineCount = slice.MatchedLines.Length
                }),
            hint,
            nextActions = ModuleDefinitionNextActions,
            lines = (object?)null
        };
    }

    internal static object BuildModuleOutline(ModuleDefinitionInfo module)
    {
        var definition = module.Definition;
        var lines = SplitDefinitionLines(definition);
        var lineCount = lines.Length;
        var visitor = new ModuleOutlineVisitor(definition);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        var tokens = parser.GetTokenStream(new StringReader(definition), out var lexicalErrors);
        var parseError = lexicalErrors.FirstOrDefault();
        if (parseError is null)
        {
            var fragment = parser.Parse(tokens, out var errors);
            parseError = errors.FirstOrDefault();
            if (parseError is null)
            {
                fragment.Accept(visitor);
            }
        }

        var truncatedSections = new List<string>();
        T[] Limit<T>(string section, IEnumerable<T> items, int limit)
        {
            var result = items.Take(limit + 1).ToArray();
            if (result.Length <= limit)
            {
                return result;
            }

            truncatedSections.Add(section);
            return result[..limit];
        }

        // Scan comments independently so unsupported syntax does not hide navigation hints.
        var commentLines = tokens.Where(t => t.TokenType == TSqlTokenType.SingleLineComment)
            .Select(t => t.Line).ToHashSet();
        var sectionComments = lines
            .Select((line, index) => new { line = index + 1, text = line.Trim() })
            .Where(item => (commentLines.Contains(item.line) || (lexicalErrors.Count > 0 && item.line >= lexicalErrors[0].Line))
                && IsModuleSectionComment(item.text, lines[item.line - 1].StartsWith("--", StringComparison.Ordinal)))
            .Select(item => new { item.line, text = item.text[..Math.Min(120, item.text.Length)] });

        return new
        {
            module.Schema,
            module.Name,
            module.Type,
            module.TypeDesc,
            module.CreateDate,
            module.ModifyDate,
            definition = (string?)null,
            slices = (object?)null,
            lines = (object?)null,
            definitionLength = definition.Length,
            definitionSha256 = ComputeSha256Hex(definition),
            lineCount,
            selection = new { mode = "outline", lineCount, includeLineNumbers = false },
            outline = new
            {
                analysisStatus = parseError is not null ? "parse_failed"
                    : visitor.FirstDynamicSqlLine.HasValue ? "partial_dynamic_sql" : "static_only",
                parseErrorLine = parseError?.Line,
                visitor.FirstDynamicSqlLine,
                parameters = visitor.Parameters,
                tempTables = Limit("tempTables", visitor.TempTables.OrderBy(t => t.Line)
                    .DistinctBy(t => t.Name, StringComparer.OrdinalIgnoreCase), 50),
                tableVariables = Limit("tableVariables", visitor.TableVariables, 50),
                ctes = Limit("ctes", visitor.Ctes, 50),
                calledProcedures = Limit("calledProcedures", visitor.CalledProcedures, 60),
                staticObjectReferences = Limit("staticObjectReferences", visitor.StaticObjectReferences,
                    ModuleOutlineVisitor.ReferenceLimit),
                sectionComments = Limit("sectionComments", sectionComments, 40),
                truncatedSections
            }
        };
    }

    private static bool IsModuleSectionComment(string text, bool topLevel)
    {
        if (!text.StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        return (topLevel && text.Count(char.IsLetterOrDigit) >= 6)
            || Regex.IsMatch(text, @"===|---|###|\d+\.|[一二三四五六七八九十]+、|\bStep",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    private sealed class ModuleOutlineVisitor(string definition) : TSqlFragmentVisitor
    {
        public const int ReferenceLimit = 60;
        private readonly Dictionary<string, int> _firstOffsets = new(StringComparer.Ordinal);
        private readonly SortedList<int, OutlineReference> _references = [];
        private readonly HashSet<string> _cteNames = new(StringComparer.OrdinalIgnoreCase);
        private int _cteEndToken = -1;
        private int _triggerEndToken = -1;
        private NamedTableReference? _aliasTarget;

        public List<object> Parameters { get; } = [];
        public List<OutlineTempTable> TempTables { get; } = [];
        public List<OutlineReference> TableVariables { get; } = [];
        public List<OutlineReference> Ctes { get; } = [];
        public List<OutlineReference> CalledProcedures { get; } = [];
        public IEnumerable<OutlineReference> StaticObjectReferences => _references.Values;
        public int? FirstDynamicSqlLine { get; private set; }

        public override void Visit(ProcedureParameter node)
        {
            Parameters.Add(new
            {
                name = node.VariableName.Value,
                dataType = definition.Substring(node.DataType.StartOffset, node.DataType.FragmentLength),
                hasDefault = node.Value is not null,
                isOutput = node.Modifier == Microsoft.SqlServer.TransactSql.ScriptDom.ParameterModifier.Output,
                line = node.StartLine
            });
        }

        public override void Visit(CreateTableStatement node) =>
            AddTempTable(node.SchemaObjectName, "create_table");

        public override void Visit(SelectStatement node)
        {
            AddTempTable(node.Into, "select_into");
            if (node.Into is { } target)
            {
                AddStaticObject(target);
            }
        }

        private void AddTempTable(SchemaObjectName? target, string kind)
        {
            if (target?.BaseIdentifier.Value is { } name && name.StartsWith('#'))
            {
                TempTables.Add(new(name, kind, target.StartLine));
            }
        }

        public override void Visit(DeclareTableVariableStatement node) =>
            TableVariables.Add(new(node.Body.VariableName.Value, node.StartLine));

        public override void Visit(StatementWithCtesAndXmlNamespaces node)
        {
            if (node.WithCtesAndXmlNamespaces is { } clause)
            {
                _cteNames.Clear();
                _cteNames.UnionWith(clause.CommonTableExpressions.Select(cte => cte.ExpressionName.Value));
                _cteEndToken = node.LastTokenIndex;
            }
        }

        public override void Visit(CommonTableExpression node) =>
            Ctes.Add(new(node.ExpressionName.Value, node.StartLine));

        public override void Visit(TriggerStatementBody node) => _triggerEndToken = node.LastTokenIndex;

        public override void Visit(UpdateDeleteSpecificationBase node)
        {
            if (node.Target is NamedTableReference { SchemaObject.Identifiers.Count: 1 } target
                && node.FromClause?.TableReferences.Any(t => HasAlias(t, target.SchemaObject.BaseIdentifier.Value)) == true)
            {
                _aliasTarget = target;
            }
        }

        // Only the outer FROM can supply the target alias, never a nested query.
        private static bool HasAlias(TableReference source, string name) => source switch
        {
            JoinTableReference join => HasAlias(join.FirstTableReference, name) || HasAlias(join.SecondTableReference, name),
            JoinParenthesisTableReference group => HasAlias(group.Join, name),
            TableReferenceWithAlias table => string.Equals(table.Alias?.Value, name, StringComparison.OrdinalIgnoreCase),
            _ => false
        };

        public override void Visit(NamedTableReference node)
        {
            var name = node.SchemaObject;
            if (node == _aliasTarget) return;
            if (name.Identifiers.Count == 1)
            {
                var id = name.BaseIdentifier.Value;
                if (node.FirstTokenIndex <= _cteEndToken && _cteNames.Contains(id)) return;
                if (node.FirstTokenIndex <= _triggerEndToken &&
                    (id.Equals("inserted", StringComparison.OrdinalIgnoreCase)
                     || id.Equals("deleted", StringComparison.OrdinalIgnoreCase))) return;
            }

            AddStaticObject(name);
        }

        private void AddStaticObject(SchemaObjectName name)
        {
            // ScriptDom can visit the outer query before its CTEs. Keep the earliest
            // offsets in source order, plus one distinct name to signal truncation.
            var offset = name.StartOffset;
            if (name.BaseIdentifier.Value.StartsWith('#')
                || (_references.Count > ReferenceLimit && offset >= _references.Keys[^1]))
            {
                return;
            }

            var display = string.Join(".", name.Identifiers.Select(id =>
                id.Value.Contains('.') ? Identifier.EncodeIdentifier(id.Value) : id.Value));
            if (_firstOffsets.TryGetValue(display, out var previous))
            {
                if (previous <= offset)
                {
                    return;
                }

                _references.Remove(previous);
            }
            else if (_references.Count > ReferenceLimit)
            {
                _firstOffsets.Remove(_references.Values[^1].Name);
                _references.RemoveAt(ReferenceLimit);
            }

            _firstOffsets[display] = offset;
            _references.Add(offset, new(display, name.StartLine));
        }

        private void MarkDynamic(int line) => FirstDynamicSqlLine = Math.Min(FirstDynamicSqlLine ?? line, line);

        public override void Visit(ExecutableStringList node) => MarkDynamic(node.StartLine);

        public override void Visit(OpenQueryTableReference node) => MarkDynamic(node.StartLine);

        public override void Visit(OpenRowsetTableReference node)
        {
            if (node.Query is not null)
            {
                MarkDynamic(node.StartLine);
            }
        }

        public override void Visit(ExecutableProcedureReference node)
        {
            var name = node.ProcedureReference?.ProcedureReference?.Name;
            if (name is not null)
            {
                CalledProcedures.Add(new(string.Join(".", name.Identifiers.Select(id => id.Value)), node.StartLine));
            }

            if (name is null || string.Equals(name.BaseIdentifier.Value, "sp_executesql", StringComparison.OrdinalIgnoreCase))
            {
                MarkDynamic(node.StartLine);
            }
        }
    }

    internal static SqlMcpException BuildModuleDefinitionUnavailableException(
        string schema,
        string name,
        bool? hasViewDefinition,
        bool? isEncrypted)
    {
        var qualifiedName = $"{schema}.{name}";
        if (hasViewDefinition is false)
        {
            return new SqlMcpException(
                ErrorCodes.ViewDefinitionPermissionRequired,
                $"Definition for '{qualifiedName}' is not available because the database user lacks effective VIEW DEFINITION permission.",
                "OBJECT_DEFINITION returned NULL and object-level HAS_PERMS_BY_NAME for VIEW DEFINITION returned 0.",
                "Ask an authorized database administrator to grant VIEW DEFINITION on the target object, schema, or database to the mapped database user. The MCP does not execute GRANT statements.");
        }

        var permissionDetail = hasViewDefinition is true
            ? "object-level HAS_PERMS_BY_NAME for VIEW DEFINITION returned 1"
            : "effective object-level VIEW DEFINITION permission could not be determined";
        var encryptionDetail = isEncrypted switch
        {
            true => "OBJECTPROPERTYEX reports that the module is encrypted",
            false => "OBJECTPROPERTYEX reports that the module is not encrypted",
            _ => "the module encryption state could not be determined"
        };
        var hint = isEncrypted switch
        {
            true => "SQL Server reports that the module is encrypted. Compare it with controlled source control or the approved deployment artifact; granting VIEW DEFINITION will not expose encrypted text.",
            false => "SQL Server reports that the module is not encrypted, but its definition is otherwise unavailable. Compare it with controlled source control or the approved deployment artifact.",
            _ => "The module may be encrypted or otherwise unavailable. Compare it with controlled source control or the approved deployment artifact; do not assume that granting VIEW DEFINITION will expose the text."
        };

        return new SqlMcpException(
            ErrorCodes.ModuleDefinitionNotAvailable,
            $"Definition for '{qualifiedName}' is unavailable; missing VIEW DEFINITION permission was not established.",
            $"OBJECT_DEFINITION returned NULL; {permissionDetail}; {encryptionDetail}.",
            hint);
    }
}

internal sealed record OutlineReference(string Name, int Line);

internal sealed record OutlineTempTable(string Name, string Kind, int Line);
