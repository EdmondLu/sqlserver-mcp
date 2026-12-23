using SqlServerMcp.Infrastructure;

namespace SqlServerMcp.Tests;

public sealed class MacOsKeychainCredentialReaderTests
{
    [Fact]
    public void PlatformCredentialReader_SelectsImplementationByOs()
    {
        Assert.IsType<MacOsKeychainCredentialReader>(PlatformCredentialReader.Create(isMacOs: true));
        Assert.IsType<WindowsCredentialReader>(PlatformCredentialReader.Create(isMacOs: false));
    }

    [Fact]
    public void ReadGenericCredential_ParsesPlainQuotedAccountAndPassword()
    {
        const string stdout = """
            keychain: "/Users/test/Library/Keychains/login.keychain-db"
            class: "genp"
            attributes:
                "acct"<blob>="sa_user"
                "svce"<blob>="sql-mcp/TDSCM"
            """;
        const string stderr = "password: \"P@ss!#$%^&*()\"\n";

        string? capturedTarget = null;
        var reader = new MacOsKeychainCredentialReader(
            target =>
            {
                capturedTarget = target;
                return new SecurityCommandResult(0, stdout, stderr);
            },
            isMacOs: () => true);

        var credential = reader.ReadGenericCredential("sql-mcp/TDSCM");

        Assert.Equal("sql-mcp/TDSCM", capturedTarget);
        Assert.Equal("sa_user", credential.UserName);
        Assert.Equal("P@ss!#$%^&*()", credential.Password);
    }

    [Fact]
    public void ReadGenericCredential_ParsesHexEncodedUtf8AndSpecialCharacters()
    {
        // "domain\user" -> 646F6D61696E5C75736572; "密码123" -> E5AF86E7A081313233
        const string stdout = "    \"acct\"<blob>=0x646F6D61696E5C75736572  \"domain\\134user\"\n";
        const string stderr = "password: 0xE5AF86E7A081313233  \"\\345\\257\\206\\347\\240\\201123\"\n";

        var reader = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(0, stdout, stderr),
            isMacOs: () => true);

        var credential = reader.ReadGenericCredential("sql-mcp/prod");

        Assert.Equal(@"domain\user", credential.UserName);
        Assert.Equal("密码123", credential.Password);
    }

    [Fact]
    public void ReadGenericCredential_ParsesHexAccountWithoutPreviewAndMultilinePassword()
    {
        // "中文用户" -> E4B8ADE69687E794A8E688B7; "line1\nline2" -> 6C696E65310A6C696E6532
        const string stdout = "    \"acct\"<blob>=0xE4B8ADE69687E794A8E688B7 \n";
        const string stderr = "password: 0x6C696E65310A6C696E6532  \"line1\\012line2\"\n";

        var reader = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(0, stdout, stderr),
            isMacOs: () => true);

        var credential = reader.ReadGenericCredential("sql-mcp/multiline");

        Assert.Equal("中文用户", credential.UserName);
        Assert.Equal("line1\nline2", credential.Password);
    }

    [Fact]
    public void ReadGenericCredential_PreservesLiteral0xQuotesAndSpacesInQuotedValues()
    {
        const string stdout = "    \"acct\"<blob>=\"a\"b\"\n";
        const string stderr = "password: \" 0x1234 \"b \"\n";

        var reader = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(0, stdout, stderr),
            isMacOs: () => true);

        var credential = reader.ReadGenericCredential("sql-mcp/quoted");

        Assert.Equal("a\"b", credential.UserName);
        Assert.Equal(" 0x1234 \"b ", credential.Password);
    }

    [Fact]
    public void ReadGenericCredential_ReturnsCredentialNotFound_WhenExitCode44()
    {
        var reader = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(
                44,
                string.Empty,
                "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.\n"),
            isMacOs: () => true);

        var ex = Assert.Throws<SqlMcpException>(() => reader.ReadGenericCredential("sql-mcp/TDSCM"));

        Assert.Equal(ErrorCodes.CredentialNotFound, ex.ErrorCode);
        Assert.Contains("security add-generic-password -U -s \"sql-mcp/TDSCM\" -a <login> -w", ex.Hint);
    }

    [Fact]
    public void ReadGenericCredential_FailsAndNeverLeaksPasswordLine_OnNonZeroExit()
    {
        var reader = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(
                36,
                string.Empty,
                "security: SecKeychainItemCopyContent: User interaction is not allowed.\npassword: \"super-secret\"\n"),
            isMacOs: () => true);

        var ex = Assert.Throws<SqlMcpException>(() => reader.ReadGenericCredential("sql-mcp/TDSCM"));

        Assert.Equal(ErrorCodes.CredentialReadFailed, ex.ErrorCode);
        Assert.Contains("User interaction is not allowed", ex.Detail);
        Assert.DoesNotContain("super-secret", ex.Detail ?? string.Empty);
        Assert.DoesNotContain("super-secret", ex.Message);
    }

    [Fact]
    public void ReadGenericCredential_FailsWithoutLeakingSecret_OnMalformedHexPassword()
    {
        var reader = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(0, "    \"acct\"<blob>=\"sa_user\"\n", "password: 0xZZZZ  \"raw-secret\"\n"),
            isMacOs: () => true);

        var ex = Assert.Throws<SqlMcpException>(() => reader.ReadGenericCredential("sql-mcp/TDSCM"));

        Assert.Equal(ErrorCodes.CredentialReadFailed, ex.ErrorCode);
        Assert.DoesNotContain("raw-secret", ex.Detail ?? string.Empty);
        Assert.DoesNotContain("raw-secret", ex.Message);
        Assert.DoesNotContain("0xZZZZ", ex.Message);
    }

    [Fact]
    public void ReadGenericCredential_FailsWhenAccountOrPasswordMissing()
    {
        var missingAccount = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(0, "    \"acct\"<blob>=<NULL>\n", "password: \"secret\"\n"),
            isMacOs: () => true);
        var ex1 = Assert.Throws<SqlMcpException>(() => missingAccount.ReadGenericCredential("sql-mcp/TDSCM"));
        Assert.Equal(ErrorCodes.CredentialReadFailed, ex1.ErrorCode);

        var emptyPassword = new MacOsKeychainCredentialReader(
            _ => new SecurityCommandResult(0, "    \"acct\"<blob>=\"sa_user\"\n", "password: \n"),
            isMacOs: () => true);
        var ex2 = Assert.Throws<SqlMcpException>(() => emptyPassword.ReadGenericCredential("sql-mcp/TDSCM"));
        Assert.Equal(ErrorCodes.CredentialReadFailed, ex2.ErrorCode);
    }

    [Fact]
    public void ReadGenericCredential_RejectsNonMacOsPlatform()
    {
        var reader = new MacOsKeychainCredentialReader(
            _ => throw new InvalidOperationException("Should not invoke security on non-macOS."),
            isMacOs: () => false);

        var ex = Assert.Throws<SqlMcpException>(() => reader.ReadGenericCredential("sql-mcp/TDSCM"));

        Assert.Equal(ErrorCodes.CredentialReadFailed, ex.ErrorCode);
        Assert.Contains("macOS", ex.Message);
    }
}
