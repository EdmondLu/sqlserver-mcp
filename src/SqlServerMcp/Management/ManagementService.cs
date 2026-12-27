using SqlServerMcp.Configuration;
using SqlServerMcp.Credentials;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Management;

public sealed record ManagementState(V4Config Config,
    IReadOnlyDictionary<string, PermissionProfile> Builtins,
    IReadOnlyList<string> Credentials, string Revision, string Activation);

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
        return new(config, PermissionProfile.Builtins(), _vault.ListIds(), revision,
            "策略与凭据支持下次请求生效。连接名、工具组或日志设置变更需重启 MCP 并刷新工具列表。保存后可用 list_connections 核对生效版本。");
    }

    public void SaveConfig(V4Config config, string revision) => _store.Save(config, revision);

    public void SetCredential(string id, string userName, string password)
    {
        if (!V4Config.ValidId(id)) throw V4Config.Invalid("Invalid credential ID.");
        _store.Exclusive(() => _vault.Set(id, userName, password));
    }

    public void RemoveCredential(string id)
    {
        if (!V4Config.ValidId(id)) throw V4Config.Invalid("Invalid credential ID.");
        _store.Exclusive(() =>
        {
            var (config, _) = _store.Read(allowMissing: true);
            if (config.Connections.Values.Any(c => string.Equals(c.CredentialId, id, StringComparison.OrdinalIgnoreCase)))
                throw V4Config.Invalid("This credential is still referenced by a saved connection.");
            _vault.Remove(id);
        });
    }

    public async Task TestAsync(string connection, string database, CancellationToken cancellationToken)
    {
        var (config, _) = _store.Read();
        var target = config.Targets(_store.FilePath).SingleOrDefault(o =>
            o.ConnectionName == connection && o.Database == database);
        if (target is null) throw V4Config.Invalid("Select a saved connection and database.");
        var service = new SqlBackend(target, _vault);
        try
        {
            await service.Metadata.TestConnectionAsync(cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (SqlMcpException ex) when (ex.ErrorDetails is SqlConnectionFailure)
        {
            // The connection factory supplies fixed diagnostics without provider text.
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
        finally { service.Connections.Reload(); }
    }
}
