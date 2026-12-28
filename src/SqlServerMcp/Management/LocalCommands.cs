using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Management;

// Bind once to the same service for both entry points. The Web host has no
// access to the platform credential reader or to a user-supplied file path.
internal sealed record LocalManagementActions(
    Func<ManagementState> GetState,
    Action<V4Config, string> SaveConfig,
    Action<string, string, string> SetCredential,
    Action<string, CredentialMode, WindowsCredential?, string, string> ChangeWebCredential,
    Action<string> RemoveCredential,
    Func<string, string, string, CancellationToken, Task> TestAsync)
{
    internal LocalManagementActions(ManagementService service)
        : this(service.GetState, service.SaveConfig, service.SetCredential,
            service.ChangeWebCredential, service.RemoveCredential, service.TestAsync) { }
}

public static class LocalCommands
{
    private const string Usage = """
        用法（均可附加 --config <路径>）
          manage
          cred list
          cred set <ID>
          cred set <ID> --import <本机系统凭据目标>
          cred remove <ID>
        set 在终端隐藏输入。--import 只复制一次，保留原系统凭据。
        """;

    public static Task<int> RunAsync(string[] args, string configPath, CancellationToken cancellationToken)
        => ExecuteAsync(args, () => new LocalManagementActions(new ManagementService(configPath)),
            Console.Out, Console.Error, Prompt, Import, cancellationToken);

    internal static async Task<int> ExecuteAsync(
        string[] args, Func<LocalManagementActions> createService, TextWriter output, TextWriter error,
        Func<CancellationToken, WindowsCredential> prompt, Func<string, WindowsCredential> import,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (CommandLineOptions.WithoutConfig(args, out _))
            {
                case ["manage"]:
                    await LocalWebHost.RunAsync(createService(), output, cancellationToken);
                    break;
                case ["cred", "list"]:
                    foreach (var id in createService().GetState().Credentials)
                    {
                        output.WriteLine(id);
                    }
                    break;
                case ["cred", "set", var id] when V4Config.ValidId(id):
                    Save(createService(), id, prompt(cancellationToken));
                    break;
                case ["cred", "set", var id, "--import", var target] when V4Config.ValidId(id) && CommandLineOptions.IsValue(target):
                    Save(createService(), id, import(target));
                    break;
                case ["cred", "remove", var id] when V4Config.ValidId(id):
                    createService().RemoveCredential(id);
                    output.WriteLine("凭据已移除。");
                    break;
                case ["manage" or "cred", "--help" or "-h"]:
                    output.WriteLine(Usage);
                    break;
                default:
                    error.WriteLine(Usage);
                    return 2;
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (SqlMcpException ex)
        {
            error.WriteLine(ManagementError.Message(ex));
            return 1;
        }
        catch (Exception)
        {
            error.WriteLine("本机管理操作失败。请检查终端、配置路径和本机安全存储。");
            return 1;
        }

        void Save(LocalManagementActions service, string id, WindowsCredential credential)
        {
            cancellationToken.ThrowIfCancellationRequested();
            service.SetCredential(id, credential.UserName, credential.Password);
            output.WriteLine("凭据已保存。");
        }
    }

    private static WindowsCredential Import(string target)
    {
        RequireTerminal();
        try
        {
            return PlatformCredentialReader.Create().ReadGenericCredential(target);
        }
        catch (SqlMcpException)
        {
            // Platform errors can include the target or native command output.
            throw new SqlMcpException(ErrorCodes.CredentialReadFailed,
                "系统凭据读取失败。请检查目标名称和本机安全存储是否已解锁。");
        }
    }

    private static WindowsCredential Prompt(CancellationToken cancellationToken)
    {
        RequireTerminal();
        // CancelKeyPress alone cannot interrupt a blocking ReadKey.
        var previous = Console.TreatControlCAsInput;
        try
        {
            Console.TreatControlCAsInput = true;
            var userName = ReadHidden("用户名（隐藏输入，Esc 或 Ctrl+C 取消）", cancellationToken);
            var password = ReadHidden("密码（隐藏输入，Esc 或 Ctrl+C 取消）", cancellationToken);
            return new WindowsCredential(userName, password);
        }
        finally
        {
            Console.TreatControlCAsInput = previous;
        }
    }

    private static void RequireTerminal()
    {
        if (Console.IsInputRedirected)
        {
            throw new SqlMcpException(ErrorCodes.CredentialReadFailed, "请在交互式终端中运行 cred set。");
        }
    }

    private static string ReadHidden(string label, CancellationToken cancellationToken)
    {
        Console.Error.Write($"{label} > ");
        try
        {
            return ReadHidden(() => Console.ReadKey(intercept: true), cancellationToken);
        }
        finally
        {
            Console.Error.WriteLine();
        }
    }

    internal static string ReadHidden(Func<ConsoleKeyInfo> readKey, CancellationToken cancellationToken)
    {
        Span<char> buffer = stackalloc char[1024];
        var length = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = readKey();
                if (key.Key == ConsoleKey.Enter)
                {
                    return new string(buffer[..length]);
                }
                if (key.Key == ConsoleKey.Escape || key.KeyChar == '\u0003')
                {
                    throw new OperationCanceledException();
                }
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (length > 0)
                    {
                        length--;
                        if (length > 0 && char.IsSurrogatePair(buffer[length - 1], buffer[length]))
                        {
                            length--;
                        }
                    }
                    continue;
                }
                if (key.KeyChar == '\0')
                {
                    continue;
                }
                if (length == buffer.Length || char.IsControl(key.KeyChar))
                {
                    throw new SqlMcpException(ErrorCodes.CredentialReadFailed,
                        "输入过长或包含控制字符，未保存凭据。");
                }
                buffer[length++] = key.KeyChar;
            }
        }
        finally
        {
            buffer.Clear();
        }
    }
}

// Only display fixed diagnostics. Platform credential readers can put
// target names and native diagnostics in Hint.
internal static class ManagementError
{
    internal static string Message(SqlMcpException error)
    {
        if (error.ErrorDetails is SqlConnectionFailure failure)
        {
            var code = error.SqlErrorNumber is int n ? $"（SQL {n}）" : "";
            return $"连接失败{code}。{failure.Advice}";
        }
        return error.ErrorCode == ErrorCodes.CredentialReadFailed && error.Hint is
            "Unlock the local credential store or restore access to the original key." or
            "Check the vault and its original key before restoring from a trusted backup." or
            "Check the vault path, permissions, available space and concurrent writers."
            ? $"{error.Message} {error.Hint}"
            : error.Message;
    }
}
