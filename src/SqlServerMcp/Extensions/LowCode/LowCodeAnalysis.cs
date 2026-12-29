using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Extensions.LowCode;

internal sealed class LowCodePage(PageType type, string id, Dictionary<string, string> labels)
{
    public string Framework => type.Framework;
    public string Kind => type.Kind;
    public string PageRef => type.Reference(id);
    public string Id => id;
    public Dictionary<string, string> Labels => labels;
    public List<PageMenu> Menus { get; } = [];
    public List<LowCodeEvidence> Evidence { get; } = [];
}

internal sealed record LowCodeEvidence(string Table, string Column, string KeyColumn, string? SourceId,
    Dictionary<string, string> Labels, string Relationship, string Path,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Via? Via,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MatchedTerm,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MatchStart,
    int SnippetStart, int TextLengthUtf16, string Snippet, bool SnippetTruncated,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? JsonStatus,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Binding[]? Bindings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalAnalysis? Approval)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SnippetOmitted { get; init; }
    public string Source => $"dbo.{Table}.{Column}";
}

internal sealed class SourceCoverage(string source)
{
    public string Source => source;
    public string[] Columns { get; set; } = [];
    public List<string> Missing { get; } = [];
    public List<string> Issues { get; } = [];
    public bool Searched { get; set; }
    public int Rows { get; set; }
    public bool Truncated { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? BindingStatus { get; set; }
    internal HashSet<string> AmbiguousEditorFields { get; } = new(StringComparer.Ordinal);
    public string Status => !Searched ? "unavailable" : Truncated ? "truncated" :
        Missing.Count > 0 || Issues.Count > 0 ? "partial" : "searched";
}

internal sealed record LowCodeResult(string Status, string? PageRef, string? Keyword, int Limit,
    LowCodePage[] Pages, List<SourceCoverage> Coverage, bool Truncated, MenuCandidate[]? MenuCandidates = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DetailLevel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FullPageHint => DetailLevel == "focused"
        ? "For all page evidence, retry inspect_lowcode_page with the same pageRef, detailLevel='full' and no fields."
        : null;
    public bool Incomplete => Truncated || Coverage.Any(c => c.Status != "searched");
    public bool SnippetsTruncated => Pages.Any(p => p.Evidence.Any(e => e.SnippetTruncated));
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BindingHint => Coverage.Any(c => c.Issues.Contains("bindings_clipped"))
        ? "Retry inspect_lowcode_page with fields set to a short list of exact, case-sensitive field names. " +
          $"Each JSON configuration returns at most {DyncUiAdapter.BindingLimit} matching bindings."
        : null;
    public string Scope => DetailLevel == "focused"
        ? "Exact DyncUI field bindings and script candidates. Layout text and SQL events omitted. Expressions are not executed."
        : Keyword == null
        ? "Page configuration and explicit links. Expressions are not executed."
        : "Literal configuration matches, explicit bill type links and one visible local SQL dependency hop. " +
          "Text matches do not prove execution. Dynamic and cross-database SQL dependencies are not resolved.";
}

// A new analysis is allocated for each call. It never caches a database layout,
// a permission decision, or an incomplete result across bound connections.
internal sealed class LowCodeAnalysis(ExecutionLimits limits, bool canReadDependencies,
    Func<LowCodeCommand, CancellationToken, Task<List<LowCodeRow>>> read)
{
    private const string OverviewHint = "For an overview, omit fields and detailLevel.";
    private const string UnsupportedFocusHint =
        "Only DyncUI pages support focused inspection. For DEP, omit fields and detailLevel or use detailLevel='full'.";

    private readonly List<SourceCoverage> _coverage = [];
    private readonly Dictionary<string, LowCodePage> _pages = new(StringComparer.Ordinal);
    private MenuCandidate[]? _menuCandidates;

    internal async Task<LowCodeResult> RunAsync(PageSelection selection, string? keyword, int limit, CancellationToken token,
        string[]? fields = null, string? detailLevel = null)
    {
        token.ThrowIfCancellationRequested();
        var bindingFields = DyncUiAdapter.BindingFields(fields);
        var types = selection.Types;
        var detail = detailLevel?.Trim().ToLowerInvariant() ?? "auto";
        if (detail is not ("auto" or "full" or "focused"))
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Use detailLevel 'auto', 'full' or 'focused'.",
                hint: OverviewHint + " The default 'auto' focuses on supplied DyncUI fields.");
        if (detail == "focused")
        {
            var canFocus = keyword == null && types.Any(t => t.Framework == "dyncui");
            if (!canFocus || bindingFields == null)
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Focused inspection requires fields and a DyncUI page.",
                    hint: canFocus
                        ? "Supply exact, case-sensitive DyncUI field names in fields. " + OverviewHint
                        : UnsupportedFocusHint);
        }

        var metadata = await read(LowCodeSql.Metadata(types), token);
        var layout = new Layout(metadata.GroupBy(row => row["tableName"]!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => row["columnName"]!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase));
        var inspect = keyword == null;
        LowCodePage? selected = null;
        if (inspect)
        {
            await LocateAsync(selection, layout, token);
            var ambiguous = _pages.Count > 1 || _coverage.Any(c => c.Truncated);
            if (_pages.Count != 1 || ambiguous || _coverage.Any(c => c.Issues.Count > 0))
            {
                var status = ambiguous ? "ambiguous" :
                    _coverage.Any(c => c.Status != "searched") ? "inconclusive" : "not_found";
                return Result(status, null, keyword, _pages.Values.Take(limits.MaxRows).ToArray(), limits.MaxRows);
            }
            selected = _pages.Values.Single();
            if (detail == "focused" && selected.Framework != "dyncui")
                throw new SqlMcpException(ErrorCodes.ConfigInvalid, "The resolved page is not a DyncUI page. Use detailLevel 'full'.",
                    hint: UnsupportedFocusHint);
            types = types.Where(t => t.Framework == selected.Framework && t.Kind == selected.Kind).ToArray();
        }

        Via[] modules = inspect ? [] : await DependenciesAsync(keyword!, token);
        var hasScriptUsable = layout.Has(DyncUiAdapter.Code, "usable");
        foreach (var type in types)
        foreach (var definition in type.Sources)
        {
            // Optional on legacy layouts. Required labels would mark otherwise
            // complete script evidence as partial and suppress all name links.
            var source = definition.Table == DyncUiAdapter.Code && hasScriptUsable
                ? definition with { Labels = [.. definition.Labels, "usable"] } : definition;
            if (inspect && type.Table == DepAdapter.Form)
                source = DepAdapter.InspectionSource(source, layout);
            var coverage = Add($"{type.Prefix}/{source.Table}");
            coverage.Columns = source.Columns.Where(c => layout.Has(source.Table, c)).ToArray();
            var maximum = inspect ? Math.Min(limits.MaxRows, 1000) : Math.Min(limits.MaxRows, Math.Max(16, limit * 2));
            var width = inspect ? Math.Min(limits.MaxTextLength, 4096) : Math.Min(limits.MaxTextLength, 512);
            var readLength = inspect ? source.Table switch
            {
                DyncUiAdapter.Page => 1_048_576,
                DyncUiAdapter.Chart => Math.Clamp(8_388_608 / maximum, 16_384, 262_144),
                DepAdapter.Bill => 131_072,
                _ => width
            } : width;

            var command = LowCodeSql.Evidence(type, source, layout, coverage.Missing,
                selected?.Id, keyword, modules, maximum, readLength, out var path);
            var rows = await ReadAsync(command, coverage, maximum, token, optional: true);
            var charts = inspect && bindingFields != null && source.Table == DyncUiAdapter.Chart &&
                coverage.Status == "searched" ? DyncUiAdapter.IndexCharts(rows, bindingFields, coverage.AmbiguousEditorFields) : null;
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                var page = Page(type, row, coverage);
                if (page == null)
                    continue;
                page.Evidence.Add(Evidence(row, source, path!, keyword, modules, width, coverage, bindingFields, charts));
            }
        }

        // Give each participating framework a first page before taking more
        // from the same framework. A literal direct hit precedes an indirect hit.
        var pages = _pages.Values.GroupBy(p => p.Framework).SelectMany(group => group
            .OrderByDescending(p => p.Evidence.Any(e => e.Relationship == "direct"))
            .ThenBy(p => p.PageRef, StringComparer.Ordinal)
            .Select((page, rank) => (page, rank)))
            .OrderBy(p => p.rank).ThenByDescending(p => p.page.Evidence.Any(e => e.Relationship == "direct"))
            .Take(limit).Select(p => p.page).ToArray();

        foreach (var batch in pages.Chunk(100))
            await AttachMenusAsync(layout, batch, token);
        var focused = selected?.Framework == "dyncui" && bindingFields != null && detail != "full";
        if (!focused)
            LimitEvidence(pages, bindingFields != null);
        if (selected?.Framework == "dyncui")
            CompleteBindings(selected, hasScriptUsable, bindingFields, focused);
        var result = Result(inspect ? "resolved" : "searched", selected?.PageRef, keyword, pages, limit);
        return focused ? result with { DetailLevel = "focused" } : result;
    }

    private void CompleteBindings(LowCodePage page, bool hasScriptUsable, IReadOnlySet<string>? fields, bool focused)
    {
        SourceCoverage CoverageFor(string table) => _coverage.Single(c => c.Source == $"{page.Framework}:{page.Kind}/{table}");

        // Resolve before the focused projection: removing a duplicate must never prove uniqueness.
        var candidates = focused ? DyncUiAdapter.FocusedScripts(page) : null;
        if (CoverageFor(DyncUiAdapter.Code).Status == "searched")
            DyncUiAdapter.LinkBindings(page, hasScriptUsable, candidates);
        if (fields == null)
            return;

        if (candidates != null)
            foreach (var dropped in DyncUiAdapter.Focus(page, limits.MaxRows, candidates))
                CoverageFor(dropped).Truncated = true;

        foreach (var table in new[] { DyncUiAdapter.Page, DyncUiAdapter.Chart })
        {
            var source = CoverageFor(table);
            if (source.Searched && source.Rows == 0)
                source.Issues.Add("no_json_config");
            var matched = page.Evidence.Where(e => e.Table == table)
                .SelectMany(e => e.Bindings ?? []).Select(b => b.Field).ToHashSet(StringComparer.Ordinal);
            // Editor ambiguity affects only the referenced fields, even when focus drops the editor rows.
            var complete = source.Status == "searched";
            if (source.AmbiguousEditorFields.Count > 0)
                source.Issues.Add("ambiguous_editor");
            source.BindingStatus = fields.ToDictionary(f => f, f => matched.Contains(f) ? "matched" :
                complete && !source.AmbiguousEditorFields.Contains(f) ? "no_matching_binding" : "inconclusive",
                StringComparer.Ordinal);
        }
    }

    // CHARINDEX is only a prefilter. A short number may occur in hundreds
    // of unrelated routes before the first exact formNo/queryNo match.
    private async Task AttachMenusAsync(Layout layout, LowCodePage[] pages, CancellationToken token)
    {
        var coverage = Add(LowCodeSql.Menu);
        const int batchSize = 256;
        const int maxCandidates = 8192;
        for (var skip = 0; skip < maxCandidates; skip += batchSize)
        {
            var command = LowCodeMenus.Query(layout, pages, batchSize, skip == 0 ? coverage.Missing : [], skip: skip);
            var rows = await ReadSourceAsync(command, coverage, token, optional: true);
            foreach (var row in rows.Take(batchSize))
            {
                token.ThrowIfCancellationRequested();
                LowCodeMenus.Attach(row, pages, coverage, limits.MaxRows);
                if (coverage.Truncated)
                    return;
            }
            if (rows.Count <= batchSize)
                return;
        }
        coverage.Truncated = true;
        coverage.Issues.Add("Menu candidate scan limit reached");
    }

    private async Task LocateAsync(PageSelection selection, Layout layout, CancellationToken token)
    {
        var maximum = Math.Min(20, limits.MaxRows);
        if (!selection.ByMenu)
        {
            foreach (var type in selection.Types)
                await Lookup(type, null);
            return;
        }

        var menu = Add($"{LowCodeSql.Menu}/lookup");
        var command = LowCodeMenus.Query(layout, [], maximum, menu.Missing, selection.Key);
        var rows = await ReadAsync(command, menu, maximum, token);
        _menuCandidates = rows.Select(row => LowCodeMenus.Parse(row, menu.Issues)).ToArray();
        if (_menuCandidates.Any(m => m.Targets.Length == 0))
            menu.Issues.Add("Menu has no recognized page target");

        var targets = _menuCandidates.SelectMany(m => m.Targets).Distinct().ToArray();
        if (targets.Length > maximum)
            menu.Truncated = true;
        foreach (var target in targets.Take(maximum))
        {
            var type = selection.Types.SingleOrDefault(t => t.Kind == target.Kind);
            if (type == null)
            {
                menu.Missing.Add($"{target.Kind} outside selected frameworks");
                continue;
            }
            var count = await Lookup(type, target);
            if (count == 0)
                menu.Issues.Add($"Unresolved {target.MatchedBy} target");
        }

        async Task<int> Lookup(PageType type, MenuTarget? target)
        {
            var coverage = Add($"{type.Prefix}/{type.Table}/lookup");
            var query = LowCodeSql.Locate(type, selection, layout, coverage.Missing, maximum, target);
            var matches = await ReadAsync(query, coverage, maximum, token);
            foreach (var row in matches)
            {
                var page = Page(type, row, coverage);
                if (page != null && target != null)
                    foreach (var candidate in _menuCandidates!.Where(m => m.Targets.Contains(target)))
                        candidate.Attach(page, target);
            }
            return matches.Count;
        }
    }

    private LowCodePage? Page(PageType type, LowCodeRow row, SourceCoverage coverage)
    {
        var id = row.Get("pageId");
        if (string.IsNullOrWhiteSpace(id) || id.Length > 256 || id.Contains(':') || id.Any(char.IsControl) || id != id.Trim())
        {
            coverage.Issues.Add("Invalid page identity");
            return null;
        }
        var reference = type.Reference(id);
        if (!_pages.TryGetValue(reference, out var page))
            _pages.Add(reference, page = new LowCodePage(type, id, row.Labels("p_")));
        return page;
    }

    private async Task<Via[]> DependenciesAsync(string keyword, CancellationToken token)
    {
        var coverage = Add("sys.sql_expression_dependencies");
        if (!canReadDependencies)
        {
            coverage.Issues.Add("VIEW DEFINITION not granted");
            return [];
        }
        var rows = await ReadAsync(LowCodeSql.Dependencies(keyword), coverage, LowCodeSql.ModuleLimit, token, optional: true);
        return rows.Select(row => new Via(row["schemaName"]!, row["moduleName"]!, row["targetName"]!)).ToArray();
    }

    private SourceCoverage Add(string source)
    {
        var coverage = new SourceCoverage(source);
        _coverage.Add(coverage);
        return coverage;
    }

    private async Task<List<LowCodeRow>> ReadAsync(LowCodeCommand? command, SourceCoverage coverage,
        int maximum, CancellationToken token, bool optional = false)
    {
        var rows = await ReadSourceAsync(command, coverage, token, optional);
        if (rows.Count > maximum)
        {
            rows.RemoveRange(maximum, rows.Count - maximum);
            coverage.Truncated = true;
        }
        coverage.Rows = rows.Count;
        return rows;
    }

    private async Task<List<LowCodeRow>> ReadSourceAsync(LowCodeCommand? command, SourceCoverage coverage,
        CancellationToken token, bool optional)
    {
        token.ThrowIfCancellationRequested();
        if (command == null)
            return [];
        try
        {
            var rows = await read(command, token);
            token.ThrowIfCancellationRequested();
            coverage.Searched = true;
            return rows;
        }
        // A denied auxiliary table must not discard evidence from authorized sources.
        // A denial while resolving the requested page or menu is a hard failure.
        catch (SqlMcpException ex) when (ex.ErrorCode is ErrorCodes.SqlTimeout or ErrorCodes.SqlLockTimeout ||
            (optional && ex.ErrorCode == ErrorCodes.SqlServerPermissionRequired && ex.SqlErrorNumber is 229 or 297) ||
            (ex.ErrorCode, ex.SqlErrorNumber) is (ErrorCodes.SqlInvalidColumn, 207) or (ErrorCodes.SqlInvalidObject, 208)
                or (ErrorCodes.SqlTypeConversionError or ErrorCodes.UnknownError, 245 or 8169)
                or (ErrorCodes.SqlCollationConflict, 468))
        {
            token.ThrowIfCancellationRequested();
            coverage.Issues.Add(ex.SqlErrorNumber is 229 or 245 or 297 or 468 or 8169
                ? $"{ex.ErrorCode} ({ex.SqlErrorNumber})" : ex.ErrorCode);
            return [];
        }
    }

    private static LowCodeEvidence Evidence(LowCodeRow row, Source source, string path, string? keyword,
        Via[] modules, int width, SourceCoverage coverage, IReadOnlySet<string>? bindingFields, DyncUiAdapter.ControlIndex? charts)
    {
        var column = row["sourceColumn"]!;
        var value = row.Get("snippet") ?? "";
        var units = int.Parse(row["textUnits"]!, CultureInfo.InvariantCulture);
        var via = int.TryParse(row.Get("termIndex"), out var n) && n > 0 ? modules[n - 1] : null;
        var labels = row.Labels("s_");
        ApprovalAnalysis? approval = null;
        if (keyword == null && source.Table == DepAdapter.Bill && column == "sAuditFinishEvent")
        {
            approval = DepAdapter.InspectApproval(value, units > value.Length);
            if (approval.Status != "parsed")
                coverage.Issues.Add($"approval_sql_{approval.Status}");
            if (approval.Status is "clipped" or "calls_clipped")
                coverage.Truncated = true;
            if (approval.Mappings.Truncated)
            {
                coverage.Issues.Add("approval_mappings_clipped");
                coverage.Truncated = true;
            }
        }
        string? jsonStatus = null;
        Binding[]? bindings = null;
        if (keyword == null && column == "json_config")
        {
            if (units > value.Length)
                jsonStatus = "clipped";
            else
            {
                try
                {
                    bindings = DyncUiAdapter.ParseBindings(value, labels.GetValueOrDefault("control_name"),
                        DyncUiAdapter.BindingLimit, out var clipped, bindingFields, charts, coverage.AmbiguousEditorFields);
                    jsonStatus = bindings == null ? "unsupported_json" : clipped ? "bindings_clipped" : "parsed";
                }
                catch (JsonException)
                {
                    jsonStatus = "invalid_json";
                }
            }
            if (jsonStatus != "parsed")
                coverage.Issues.Add(jsonStatus);
            if (jsonStatus is "clipped" or "bindings_clipped")
                coverage.Truncated = true;
        }
        var length = Math.Min(value.Length, width);
        if (length > 0 && char.IsHighSurrogate(value[length - 1]))
            length--;
        return new LowCodeEvidence(source.Table, column, source.Key, row.Get("sourceId"), labels,
            source.Indirect || via != null ? "indirect" : "direct", path, via, via?.Name ?? keyword,
            int.TryParse(row.Get("matchStart"), out var match) ? match : null,
            int.Parse(row["snippetStart"]!, CultureInfo.InvariantCulture), units, value[..length], units > length,
            jsonStatus, bindings, approval);
    }

    private LowCodeResult Result(string status, string? pageRef, string? keyword, LowCodePage[] pages, int limit)
    {
        var truncated = pages.Length < _pages.Count || _coverage.Any(c => c.Truncated);
        foreach (var c in _coverage)
        {
            var unique = c.Issues.Distinct().ToArray();
            c.Issues.Clear();
            c.Issues.AddRange(unique);
        }
        return new(status, pageRef, keyword, limit, pages, _coverage, truncated, _menuCandidates);
    }

    private void LimitEvidence(LowCodePage[] pages, bool focused)
    {
        if (pages.Sum(p => p.Evidence.Count) <= limits.MaxRows)
            return;

        // Keep each returned page represented, then spread its share across
        // source tables. A large grid must not crowd out every script/event.
        var remaining = limits.MaxRows;
        foreach (var (index, page) in pages.OrderBy(p => p.Evidence.Count).Index())
        {
            var evidence = page.Evidence;
            var take = Math.Min(evidence.Count, remaining / (pages.Length - index));
            remaining -= take;
            if (take >= evidence.Count)
                continue;

            var ordered = evidence.GroupBy(e => e.Table)
                .SelectMany(group => (focused && group.Key == DyncUiAdapter.Chart
                    ? group.OrderByDescending(e => e.Bindings?.Length > 0)
                    : group.AsEnumerable()).Select((item, rank) => (item, rank)))
                .OrderBy(e => e.rank).Select(e => e.item).ToArray();
            foreach (var table in ordered.Skip(take).Select(e => e.Table).Distinct())
            {
                var name = $"{page.Framework}:{page.Kind}/{table}";
                _coverage.Single(c => c.Source == name).Truncated = true;
            }
            evidence.Clear();
            evidence.AddRange(ordered.Take(take));
        }
    }
}
