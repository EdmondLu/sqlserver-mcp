using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class SqlTemplateValueTests
{
    [Fact]
    public void ApplySqlTemplateValues_ReplacesNumericPlaceholders()
    {
        var application = SqlMetadataService.ApplySqlTemplateValues(
            "SELECT 1 AS id WHERE {0}",
            new Dictionary<string, object?>
            {
                ["0"] = "1=1"
            });

        Assert.Equal("SELECT 1 AS id WHERE 1=1", application.Sql);
        var replacement = Assert.Single(application.Replacements);
        Assert.Equal("{0}", replacement.Placeholder);
        Assert.True(replacement.Applied);
        Assert.Equal(1, replacement.Occurrences);
    }

    [Fact]
    public void ApplySqlTemplateValues_RejectsInvalidPlaceholder()
    {
        var ex = Assert.Throws<SqlMcpException>(() => SqlMetadataService.ApplySqlTemplateValues(
            "SELECT 1 AS id WHERE {where}",
            new Dictionary<string, object?>
            {
                ["where"] = "1=1"
            }));

        Assert.Equal(ErrorCodes.ConfigInvalid, ex.ErrorCode);
    }

    [Fact]
    public void NamedValues_MatchWholeTokensOnlyAndSkipQuotedTextAndComments()
    {
        const string sql = """
            SELECT :Page, :PageIndex, :Page2, :Page中文, :Page$, :Page#, :Page@, :page, :_User1, :User,
              N'公司''s :Page', '13:56:53', ':Page', "a"":Page", [a]]:Page], dbo.fn()::Page,
              /* :Page /* :Page */ :Page */ :Page -- :Page
            WHERE {0} AND userNo = :UserNo;
            """;
        const string expected = """
            SELECT 3, :PageIndex, :Page2, :Page中文, :Page$, :Page#, :Page@, :page, 1, NULL,
              N'公司''s :Page', '13:56:53', ':Page', "a"":Page", [a]]:Page], dbo.fn()::Page,
              /* :Page /* :Page */ :Page */ 3 -- :Page
            WHERE 1=1 AND userNo = N'Alice';
            """;
        var application = SqlMetadataService.ApplySqlTemplateValues(sql, new Dictionary<string, object?>
        {
            [":Page"] = 3, [":_User1"] = true, [":User"] = null, ["{0}"] = "1=1", [":UserNo"] = "N'Alice'"
        });
        Assert.Equal(expected, application.Sql);
        Assert.Equal(2, application.Replacements[0].Occurrences);
        Assert.All(application.Replacements, replacement => Assert.True(replacement.Applied));
    }

    [Fact]
    public void NamedValues_DoNotCascadeOrSplitLongerNames()
    {
        var result = SqlMetadataService.ApplySqlTemplateValues("SELECT :Page, :PageIndex, ':Missing'", new Dictionary<string, object?>
        {
            [":Page"] = ":PageIndex", [":PageIndex"] = 12, [":Missing"] = 42
        });
        Assert.Equal("SELECT :PageIndex, 12, ':Missing'", result.Sql);
        Assert.False(result.Replacements[2].Applied);
    }

    [Theory]
    [InlineData("PageIndex")]
    [InlineData(":1")]
    [InlineData("::Name")]
    [InlineData(":Name.suffix")]
    [InlineData(":名")]
    public void NamedValues_RequireExplicitAsciiNames(string key)
    {
        var ex = Assert.Throws<SqlMcpException>(() => SqlMetadataService.ApplySqlTemplateValues(
            "SELECT 1", new Dictionary<string, object?> { [key] = 1 }));
        Assert.Equal(ErrorCodes.ConfigInvalid, ex.ErrorCode);
    }

    [Fact]
    public void ExpandedSql_CannotExecuteProcedures()
    {
        var application = SqlMetadataService.ApplySqlTemplateValues("SELECT :Value WHERE {0};",
            new Dictionary<string, object?> { [":Value"] = 1, ["0"] = "1=1; EXEC dbo.BusinessProcedure" });
        var guard = new ReadonlySqlGuard(new Configuration.SqlServerMcpOptions
        {
            Server = "offline.invalid", Database = "SampleDb", CredentialTarget = "unused"
        });
        var ex = Assert.Throws<SqlMcpException>(() => guard.ValidateReadonlyBatch(application.Sql));
        Assert.Equal(ErrorCodes.SqlGuardRejected, ex.ErrorCode);
    }
}
