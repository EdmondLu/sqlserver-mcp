using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using SqlServerMcp.Core;

namespace SqlServerMcp.Infrastructure;

internal sealed record SecurityCommandResult(int ExitCode, string StandardOutput, string StandardError);

internal static class PlatformCredentialReader
{
    public static IWindowsCredentialReader Create() => Create(OperatingSystem.IsMacOS());

    internal static IWindowsCredentialReader Create(bool isMacOs)
        => isMacOs ? new MacOsKeychainCredentialReader() : new WindowsCredentialReader();
}

public sealed class MacOsKeychainCredentialReader : IWindowsCredentialReader
{
    private const string SecurityExecutablePath = "/usr/bin/security";
    private const int ErrorItemNotFound = 44;
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<string, SecurityCommandResult> _commandRunner;
    private readonly Func<bool> _isMacOs;

    public MacOsKeychainCredentialReader()
        : this(RunSecurityCommand, OperatingSystem.IsMacOS)
    {
    }

    internal MacOsKeychainCredentialReader(
        Func<string, SecurityCommandResult> commandRunner,
        Func<bool>? isMacOs = null)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _isMacOs = isMacOs ?? OperatingSystem.IsMacOS;
    }

    public WindowsCredential ReadGenericCredential(string target)
    {
        if (!_isMacOs())
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialReadFailed,
                "macOS Keychain is only available on macOS.");
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialReadFailed,
                "Credential target cannot be empty.");
        }

        var result = _commandRunner(target);
        if (result.ExitCode != 0)
        {
            if (result.ExitCode == ErrorItemNotFound ||
                result.StandardError.Contains("could not be found", StringComparison.OrdinalIgnoreCase))
            {
                throw new SqlMcpException(
                    ErrorCodes.CredentialNotFound,
                    $"Credential target '{target}' was not found in macOS Keychain.",
                    null,
                    $"Create it with: security add-generic-password -U -s \"{target}\" -a <login> -w");
            }

            var details = SanitizeErrorOutput(result.StandardError);
            throw new SqlMcpException(
                ErrorCodes.CredentialReadFailed,
                $"Failed to read macOS Keychain target '{target}'.",
                string.IsNullOrWhiteSpace(details) ? $"security exited with code {result.ExitCode}." : details,
                "Ensure the login keychain is unlocked (e.g. security unlock-keychain) and grant access to /usr/bin/security if prompted.");
        }

        var userName = ParseAccountAttribute(result.StandardOutput);
        var password = ParsePasswordOutput(result.StandardError);
        if (string.IsNullOrWhiteSpace(userName) || password.Length == 0)
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialReadFailed,
                $"Credential target '{target}' does not contain both username and password.");
        }

        return new WindowsCredential(userName, password);
    }

    internal static string ParseAccountAttribute(string standardOutput)
    {
        if (string.IsNullOrEmpty(standardOutput))
        {
            return string.Empty;
        }

        const string prefix = "\"acct\"<blob>=";
        foreach (var rawLine in standardOutput.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmedStart = line.TrimStart();
            if (!trimmedStart.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            return DecodeSecurityValue(trimmedStart[prefix.Length..], allowNullLiteral: true, isSecret: false);
        }

        return string.Empty;
    }

    internal static string ParsePasswordOutput(string standardError)
    {
        if (string.IsNullOrEmpty(standardError))
        {
            return string.Empty;
        }

        const string prefix = "password: ";
        foreach (var rawLine in standardError.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Equals("password:", StringComparison.Ordinal) ||
                line.Equals(prefix, StringComparison.Ordinal))
            {
                return string.Empty;
            }

            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            return DecodeSecurityValue(line[prefix.Length..], allowNullLiteral: false, isSecret: true);
        }

        return string.Empty;
    }

    private static string DecodeSecurityValue(string rawValue, bool allowNullLiteral, bool isSecret)
    {
        if (rawValue.Length == 0)
        {
            return string.Empty;
        }

        if (allowNullLiteral && rawValue.Equals("<NULL>", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (rawValue.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var end = 2;
            while (end < rawValue.Length && !char.IsWhiteSpace(rawValue[end]))
            {
                end++;
            }

            var hex = rawValue[2..end];
            if (hex.Length == 0 || (hex.Length & 1) != 0)
            {
                throw new SqlMcpException(
                    ErrorCodes.CredentialReadFailed,
                    isSecret
                        ? "Failed to decode hex-encoded password from macOS Keychain."
                        : "Failed to decode hex-encoded account name from macOS Keychain.");
            }

            try
            {
                var bytes = Convert.FromHexString(hex);
                return Encoding.UTF8.GetString(bytes);
            }
            catch (FormatException)
            {
                throw new SqlMcpException(
                    ErrorCodes.CredentialReadFailed,
                    isSecret
                        ? "Failed to decode hex-encoded password from macOS Keychain."
                        : "Failed to decode hex-encoded account name from macOS Keychain.");
            }
        }

        if (rawValue.Length >= 2 && rawValue[0] == '"' && rawValue[^1] == '"')
        {
            return rawValue[1..^1];
        }

        throw new SqlMcpException(
            ErrorCodes.CredentialReadFailed,
            isSecret
                ? "Unexpected password format returned by macOS Keychain."
                : "Unexpected account format returned by macOS Keychain.");
    }

    private static string SanitizeErrorOutput(string standardError)
    {
        if (string.IsNullOrWhiteSpace(standardError))
        {
            return string.Empty;
        }

        var safeLines = standardError
            .Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => !string.IsNullOrWhiteSpace(line) &&
                           !line.TrimStart().StartsWith("password:", StringComparison.OrdinalIgnoreCase))
            .Select(SensitiveDataRedactor.Redact);

        return string.Join(Environment.NewLine, safeLines);
    }

    private static SecurityCommandResult RunSecurityCommand(string target)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = SecurityExecutablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("find-generic-password");
        startInfo.ArgumentList.Add("-s");
        startInfo.ArgumentList.Add(target);
        startInfo.ArgumentList.Add("-g");

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialReadFailed,
                $"Failed to start '{SecurityExecutablePath}' for macOS Keychain lookup.",
                ex.Message);
        }

        if (process is null)
        {
            throw new SqlMcpException(
                ErrorCodes.CredentialReadFailed,
                $"Failed to start '{SecurityExecutablePath}' for macOS Keychain lookup.");
        }

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)DefaultCommandTimeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best-effort cleanup after timeout.
                }

                throw new SqlMcpException(
                    ErrorCodes.CredentialReadFailed,
                    $"Timed out reading macOS Keychain target '{target}'.",
                    $"Process '{SecurityExecutablePath}' did not exit within {(int)DefaultCommandTimeout.TotalSeconds} seconds.",
                    "Unlock the login keychain and check whether macOS Keychain is waiting for authorization.");
            }

            Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
            return new SecurityCommandResult(process.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
    }
}
