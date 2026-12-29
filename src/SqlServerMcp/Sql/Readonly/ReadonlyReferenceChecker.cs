using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlServerMcp.Configuration;

namespace SqlServerMcp.Sql;

internal sealed class ReadonlyReferenceChecker
{
    private static readonly HashSet<string> AllowedDatabaseScopedDmvs = new(StringComparer.OrdinalIgnoreCase)
    {
        "sys.dm_db_partition_stats"
    };

    private static readonly HashSet<string> AllowedReadOnlyMetadataFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "sys.dm_exec_describe_first_result_set"
    };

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
    private readonly string? _currentDatabase;
    private readonly SqlPermission _crossDatabasePermissions;
    private bool _hasCrossDatabaseRejection;
    private bool _hasAmbiguousXmlCall;

    public ReadonlyReferenceChecker(
        SecurityOptions security, IReadOnlyCollection<string> allowedDatabases, bool isRemote,
        string? currentDatabase, SqlPermission crossDatabasePermissions, List<string> errors)
    {
        _crossDatabasePermissions = crossDatabasePermissions;
        _security = security;
        _allowedDatabases = allowedDatabases;
        _isRemote = isRemote;
        _currentDatabase = currentDatabase;
        Errors = errors;
    }

    private List<string> Errors { get; }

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

    public void ValidateIdentifier(IList<Identifier> ids) =>
        ValidateMultipartReference(ids.Select(i => i.Value).ToArray());

    private void NoteCrossDatabaseRejection(string databaseName, bool xmlColumn)
    {
        _hasCrossDatabaseRejection = true;
        // A table alias can also be a real database name. Keep the database hint for known targets.
        if (xmlColumn && databaseName != _currentDatabase &&
            _security.CrossDatabasePolicies is { } policies && !policies.ContainsKey(databaseName))
            _hasAmbiguousXmlCall = true;
    }

    public void ValidateMultipartReference(string[] parts, bool xmlColumn = false)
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
}
