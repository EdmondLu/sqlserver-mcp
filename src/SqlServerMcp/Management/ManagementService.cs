using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Credentials;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Features.Diagnostics;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Management;

public sealed record ManagementState(V4Config Config,
    IReadOnlyDictionary<string, PermissionProfile> Builtins,
    IReadOnlyList<string> Credentials, string Revision, string VaultRevision, string Activation);

internal enum CredentialMode { Create, Update, Delete }

internal static class ManagementConflict
{
    internal const string Code = "MANAGEMENT_CONFLICT";
    internal const string Message = "配置或凭据状态已变化，请刷新后核对并重试。";
    internal static SqlMcpException Create() => new(Code, Message);
}

/// <summary>Host-neutral local administration API. Never register as an MCP tool.</summary>
public sealed class ManagementService
{
    private readonly ConfigStore _store;
    private readonly CredentialVault _vault;

    public ManagementService(string configPath) : this(new ConfigStore(configPath), null) { }

    internal ManagementService(ConfigStore store, CredentialVault? vault)
    {
        _store = store;
        _vault = vault ?? new CredentialVault(store.VaultPath);
    }

    public ManagementState GetState()
    {
        var (config, revision) = _store.Read(allowMissing: true);
        var (ids, vaultRevision) = _vault.ListSnapshot();
        return new(config, PermissionProfile.Builtins(), ids, revision, vaultRevision,
            "连接 ID、工具组或日志设置变更后，请重启 MCP 并刷新工具列表。其他设置和凭据在下次请求时生效。" +
            "连接测试只验证保存的目标。用 list_connections 核对生效版本，换密不改变配置版本。");
    }

    public void SaveConfig(V4Config config, string revision) => _store.Save(config, revision);

    public void SetCredential(string id, string userName, string password)
    {
        if (!V4Config.ValidId(id)) throw V4Config.Invalid("Invalid credential ID.");
        _store.Exclusive(() => _vault.Set(id, userName, password));
    }

    internal void ChangeWebCredential(string id, CredentialMode mode, WindowsCredential? value,
        string revision, string vaultRevision)
    {
        if (!V4Config.ValidId(id)) throw V4Config.Invalid("Invalid credential ID.");
        if ((mode == CredentialMode.Delete) != (value is null)) throw V4Config.Invalid("Invalid credential operation.");
        _store.Exclusive(() =>
        {
            var config = _store.ReadExpected(revision);
            _vault.Update(id, value, (currentRevision, exists) =>
            {
                var requiresExisting = mode != CredentialMode.Create;
                if (currentRevision != vaultRevision || exists != requiresExisting)
                    throw ManagementConflict.Create();
                if (mode == CredentialMode.Delete) EnsureUnreferenced(config, id);
            });
        });
    }

    private static void EnsureUnreferenced(V4Config config, string id)
    {
        if (config.Connections.Values.Any(c => string.Equals(c.CredentialId, id, StringComparison.OrdinalIgnoreCase)))
            throw V4Config.Invalid("This credential is still referenced by a saved connection.");
    }

    public void RemoveCredential(string id)
    {
        if (!V4Config.ValidId(id)) throw V4Config.Invalid("Invalid credential ID.");
        _store.Exclusive(() =>
        {
            EnsureUnreferenced(_store.Read(allowMissing: true).Config, id);
            _vault.Remove(id);
        });
    }

    public Task TestAsync(string connection, string database, CancellationToken cancellationToken) =>
        TestAsync(_store.Read().Config, connection, database, cancellationToken);

    internal Task TestAsync(string connection, string database, string revision, CancellationToken cancellationToken) =>
        TestAsync(_store.ReadExpected(revision), connection, database, cancellationToken);

    private async Task TestAsync(V4Config config, string connection, string database, CancellationToken cancellationToken)
    {
        var id = new TargetId(connection, database);
        var target = ConfigCompiler.Compile(config).SingleOrDefault(t => t.Id == id);
        if (target is null) throw V4Config.Invalid("Select a saved connection and database.");
        // This process owns the probe's resources, independent of any active stdio lease.
        var executor = new TargetSqlExecutor(target.Endpoint, _vault);
        try
        {
            await ConnectionProbeService.ProbeAsync(executor, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (SqlMcpException ex) when (ex.ErrorDetails is SqlConnectionFailure)
        {
            // The executor supplies fixed diagnostics without provider text.
            throw;
        }
        catch (SqlMcpException ex) when (ex.ErrorCode is ErrorCodes.CredentialNotFound or ErrorCodes.CredentialReadFailed)
        {
            throw new SqlMcpException(ex.ErrorCode, ex.ErrorCode == ErrorCodes.CredentialNotFound
                ? "找不到此连接绑定的本地凭据，请核对凭据配置。"
                : "无法读取本地凭据，请检查凭据库是否可用。");
        }
        catch (Exception)
        {
            throw new SqlMcpException(ErrorCodes.SqlConnectionFailed,
                "连接测试失败。请核对目标配置和服务端诊断。");
        }
        finally { executor.Reload(); }
    }
}
