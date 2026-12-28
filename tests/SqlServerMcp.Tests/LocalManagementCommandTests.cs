using System.Diagnostics;
using SqlServerMcp.Configuration;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Management;

namespace SqlServerMcp.Tests;

// No file paths, network clients or platform readers are needed by these tests.
internal sealed class LocalManagementStub
{
    internal int Reads { get; private set; }
    internal (V4Config Config, string Revision)? Saved { get; private set; }
    internal (string Id, string UserName, string Password)? Credential { get; private set; }
    internal (string Revision, string VaultRevision, CredentialMode Mode)? WebWrite { get; private set; }
    internal string? Removed { get; private set; }
    internal (string Connection, string Database, string Revision, CancellationToken Cancellation)? Tested { get; private set; }

    internal LocalManagementActions Actions => new(
        () =>
        {
            Reads++;
            return new ManagementState(V4Config.Empty(), PermissionProfile.Builtins(), ["sample"], "r1", "v1", "activation");
        },
        (config, revision) => Saved = (config, revision),
        (id, userName, password) => Credential = (id, userName, password),
        (id, mode, value, revision, vaultRevision) =>
        {
            if (value is null) Removed = id;
            else Credential = (id, value.UserName, value.Password);
            WebWrite = (revision, vaultRevision, mode);
        },
        id => Removed = id,
        (connection, database, revision, cancellation) =>
        {
            Tested = (connection, database, revision, cancellation);
            return Task.CompletedTask;
        });
}

public sealed class LocalManagementCommandTests
{
    private readonly LocalManagementStub _stub = new();
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private int _serviceCreations;
    private int _prompts;
    private string? _imported;

    private Task<int> RunAsync(string[] args, LocalManagementActions? actions = null,
        CancellationToken cancellation = default) =>
        LocalCommands.ExecuteAsync(args, () =>
        {
            _serviceCreations++;
            return actions ?? _stub.Actions;
        }, _output, _error, _ =>
        {
            _prompts++;
            return new WindowsCredential("sample-user", "  synthetic-value  ");
        }, target =>
        {
            _imported = target;
            return new WindowsCredential("import-user", "import-value");
        }, cancellation);

    [Fact]
    public async Task ListAndRemoveUseOnlyIdsAndHonorConfigInAnyPosition()
    {
        Assert.Equal(0, await RunAsync(["cred", "--config", "sample.json", "list"]));
        Assert.Equal("sample" + Environment.NewLine, _output.ToString());
        Assert.Equal(0, await RunAsync(["--config", "sample.json", "cred", "list"]));
        Assert.Equal(2, _stub.Reads);
        Assert.Equal(0, await RunAsync(["cred", "remove", "sample", "--config", "sample.json"]));
        Assert.Equal("sample", _stub.Removed);
        Assert.Equal(0, _prompts);
        Assert.Null(_imported);
        Assert.Empty(_error.ToString());
    }

    [Fact]
    public async Task SetUsesPromptOrExplicitOneTimeImportAndNeverPrintsEitherValue()
    {
        Assert.Equal(0, await RunAsync(["cred", "set", "example"]));
        Assert.Null(_stub.WebWrite);
        Assert.Equal(1, _prompts);
        Assert.Null(_imported);
        Assert.Equal(("example", "sample-user", "  synthetic-value  "), _stub.Credential);

        Assert.Equal(0, await RunAsync(["cred", "set", "copy", "--import", "sample target"]));
        Assert.Equal(1, _prompts);
        Assert.Equal("sample target", _imported);
        Assert.Equal(("copy", "import-user", "import-value"), _stub.Credential);
        Assert.Empty(_error.ToString());
        Assert.DoesNotContain("sample", _output.ToString());
        Assert.DoesNotContain("import", _output.ToString());
        Assert.DoesNotContain("value", _output.ToString());
    }

    [Theory]
    [InlineData("cred set sample forbidden-value")]
    [InlineData("cred set sample --password forbidden-value")]
    [InlineData("cred set sample --import target forbidden-value")]
    [InlineData("cred set sample --import")]
    [InlineData("cred set --import target")]
    [InlineData("cred set sample --config")]
    [InlineData("cred set sample --config --import target")]
    [InlineData("cred remove sample --config first --config second")]
    [InlineData("cred list --config sample.json forbidden-value")]
    [InlineData("manage --urls forbidden-value")]
    [InlineData("cred")]
    public async Task UnsupportedArgumentsAreRejectedBeforeReadingOrWriting(string command)
    {
        Assert.Equal(2, await RunAsync(command.Split(' ')));
        Assert.Equal(0, _serviceCreations);
        Assert.DoesNotContain("forbidden-value", _error.ToString());
        Assert.Empty(_output.ToString());
        Assert.Equal(0, _prompts);
        Assert.Null(_imported);
        Assert.Equal(0, _stub.Reads);
        Assert.Null(_stub.Credential);
        Assert.Null(_stub.Removed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sample\n.json")]
    [InlineData("--config")]
    public async Task InvalidPathsFailBeforeOpeningConfigurationOrPrompting(string path)
    {
        Assert.Throws<SqlMcpException>(() => CommandLineOptions.GetConfigPath(["--config", path]));
        Assert.Equal(2, await RunAsync(["cred", "set", "example", "--config", path]));
        Assert.Equal(0, _serviceCreations);
        Assert.Equal(0, _prompts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessReadsTheSelectedFileAndReportsCorruptionWithoutEchoingInput(bool prefix)
    {
        var directory = Directory.CreateTempSubdirectory("local-command-");
        try
        {
            const string file = "sample config.json";
            const string content = "{\"private-field\":";
            var path = Path.Combine(directory.FullName, file);
            File.WriteAllText(path, content);
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory.FullName, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { typeof(V4Config).Assembly.Location }
            };
            string[] args = prefix ? ["--config", file, "cred", "list"] : ["cred", "list", "--config", file];
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(1, process.ExitCode);
            Assert.Empty(await process.StandardOutput.ReadToEndAsync());
            var error = await process.StandardError.ReadToEndAsync();
            Assert.Contains("Invalid v4 JSON", error);
            Assert.DoesNotContain("private-field", error);
            Assert.Equal(content, File.ReadAllText(path));
            Assert.Single(directory.EnumerateFileSystemInfos());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task HelpDoesNotRequireConfigurationOrCredentialStorage()
    {
        Assert.Equal(0, await RunAsync(["cred", "--help"]));
        Assert.Contains("cred set <ID> --import", _output.ToString());
        Assert.Equal(0, _serviceCreations);
    }

    [Fact]
    public async Task CancellationAndFailuresDoNotExposeArgumentsOrExceptionDetails()
    {
        string[] args = ["cred", "set", "example"];
        Assert.Equal(130, await RunAsync(args, cancellation: new CancellationToken(canceled: true)));
        Assert.Equal(0, _prompts);
        Assert.Equal(1, await RunAsync(args, _stub.Actions with
        {
            SetCredential = (_, _, password) => throw new SqlMcpException("TEST", "safe message", password)
        }));
        Assert.Contains("safe message", _error.ToString());
        Assert.Equal(1, await RunAsync(args, _stub.Actions with
        {
            SetCredential = (_, _, password) => throw new InvalidOperationException(password)
        }));
        Assert.DoesNotContain("synthetic-value", _error.ToString());
        Assert.Empty(_output.ToString());
    }

    [Fact]
    public async Task OnlyKnownVaultRecoveryHintsArePrinted()
    {
        const string hint = "Unlock the local credential store or restore access to the original key.";
        foreach (var advice in new[] { hint, "private hint" })
        {
            Assert.Equal(1, await RunAsync(["cred", "list"], _stub.Actions with
            {
                GetState = () => throw new SqlMcpException(ErrorCodes.CredentialReadFailed,
                    "The vault key is missing or unavailable.", "private detail", advice)
            }));
        }
        Assert.Contains(hint, _error.ToString());
        Assert.DoesNotContain("private", _error.ToString());
    }

    [Fact]
    public void HiddenInputHandlesEditingAndCancellationWithoutTrimming()
    {
        static ConsoleKeyInfo Key(char c) => new(c, c switch
        {
            '\r' => ConsoleKey.Enter,
            '\b' => ConsoleKey.Backspace,
            '\u001b' => ConsoleKey.Escape,
            _ => ConsoleKey.A
        }, false, false, false);
        var keys = new Queue<char>("\b 例😀\bX\b字 \r");
        Assert.Equal(" 例字 ", LocalCommands.ReadHidden(() => Key(keys.Dequeue()), default));
        Assert.Throws<OperationCanceledException>(() => LocalCommands.ReadHidden(() => Key('\u001b'), default));
        Assert.Throws<OperationCanceledException>(() => LocalCommands.ReadHidden(() => Key('\u0003'), default));
        Assert.Throws<SqlMcpException>(() => LocalCommands.ReadHidden(() => Key('a'), default));
    }
}
