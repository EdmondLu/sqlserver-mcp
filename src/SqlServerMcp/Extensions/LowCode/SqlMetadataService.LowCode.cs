using System.Globalization;
using SqlServerMcp.Configuration;
using SqlServerMcp.Extensions.LowCode;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Sql;

public sealed partial class SqlMetadataService
{
    public Task<object> InspectLowcodePageAsync(string pageRef, string? framework, CancellationToken cancellationToken,
        string[]? fields = null, string? detailLevel = null)
    {
        if (string.IsNullOrWhiteSpace(pageRef))
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "pageRef is required.");
        return AnalyzeLowCodeAsync(pageRef, null, framework, 1, cancellationToken, fields, detailLevel);
    }

    public Task<object> TraceLowcodeReferencesAsync(string keyword, string? framework, int limit, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(keyword) || keyword.Length > 256 || keyword.Contains('\0'))
            throw new SqlMcpException(ErrorCodes.ConfigInvalid, "Supply a non-empty keyword of at most 256 characters.");
        return AnalyzeLowCodeAsync(null, keyword.Trim(), framework, _options.Limits.ClampRows(limit), cancellationToken);
    }

    private async Task<object> AnalyzeLowCodeAsync(string? pageRef, string? keyword, string? framework,
        int limit, CancellationToken cancellationToken, string[]? fields = null, string? detailLevel = null)
    {
        var policy = _options.Policy;
        var selection = PageSelection.Resolve(policy?.Extensions ?? [], framework, pageRef);
        var analysis = new LowCodeAnalysis(_options.Limits, policy?.Has(SqlPermission.ViewDefinition) == true, Read);
        var result = await analysis.RunAsync(selection, keyword, limit, cancellationToken, fields, detailLevel);
        EnsureQueryResultBudget(result, keyword == null && result.Pages.Any(p => p.Framework == "dyncui")
            ? "Use fields to narrow the DyncUI bindings returned by inspect_lowcode_page."
            : "Reduce limit or select a single low-code framework.");
        return result;

        Task<List<LowCodeRow>> Read(LowCodeCommand command, CancellationToken token) =>
            QueryAsync($"SET LOCK_TIMEOUT {_options.Limits.LockTimeoutMs};\n{command.Sql}", command.Parameters,
                reader =>
                {
                    var row = new LowCodeRow();
                    for (var i = 0; i < reader.FieldCount; i++)
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null :
                            Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture);
                    return row;
                }, token);
    }
}
