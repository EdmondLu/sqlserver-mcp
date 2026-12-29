using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ModuleComparisonTests
{
    [Theory]
    [InlineData("CREATE PROC dbo.A AS SELECT 1;", "ALTER PROCEDURE other.B AS SELECT 1;")]
    [InlineData("CREATE VIEW dbo.A AS SELECT 1 AS id;", "CREATE OR ALTER VIEW dbo.B AS SELECT 1 AS id;")]
    [InlineData("CREATE FUNCTION dbo.A() RETURNS INT AS BEGIN RETURN 1; END", "CREATE FUNCTION dbo.B() RETURNS INT AS BEGIN RETURN 1; END")]
    [InlineData("CREATE TRIGGER dbo.A ON dbo.Items AFTER INSERT AS SELECT 1;", "CREATE TRIGGER dbo.B ON dbo.Items AFTER INSERT AS SELECT 1;")]
    public void Comparison_IgnoresOnlyDeclaredName(string left, string right)
    {
        var match = ModuleCompareService.CompareModuleDefinitionTexts(left, right, true);
        Assert.True(match.TokenMatch);
        Assert.True(match.DeclaredNameIgnored);
        Assert.False(match.ExactMatch);
        Assert.False(ModuleCompareService.CompareModuleDefinitionTexts(left, right, false).TokenMatch);
    }

    [Theory]
    [InlineData("SELECT N'dbo.A';", "SELECT N'dbo.B';")]
    [InlineData("SELECT * FROM dbo.A;", "SELECT * FROM dbo.B;")]
    [InlineData("EXEC dbo.A;", "EXEC dbo.B;")]
    [InlineData("SELECT N'UPPER';", "SELECT N'upper';")]
    public void Comparison_DoesNotHideBodyReferencesOrLiteralChanges(string leftBody, string rightBody)
    {
        Assert.False(ModuleCompareService.CompareModuleDefinitionTexts(
            "CREATE PROC dbo.A AS " + leftBody, "CREATE PROC dbo.B AS " + rightBody, true).TokenMatch);
    }

    [Fact]
    public void Comparison_RejectsAmbiguousDeclarationInsteadOfClaimingMatch()
    {
        var error = Assert.Throws<SqlMcpException>(() => ModuleCompareService.CompareModuleDefinitionTexts("SELECT 1", "SELECT 1", true));
        Assert.Equal(ErrorCodes.SqlParseFailed, error.ErrorCode);
        Assert.True(ModuleCompareService.CompareModuleDefinitionTexts("SELECT 1", "SELECT 1", false).ExactMatch);
    }

    [Fact]
    public void Comparison_IgnoresLeadingSetNocountWrapperOnSqlFiles()
    {
        const string dbDefinition = "CREATE PROC dbo.A\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT 1;\nEND";
        const string fileText = "SET ANSI_NULLS ON;\nSET QUOTED_IDENTIFIER ON;\nSET NOCOUNT ON;\nGO\nCREATE OR ALTER PROC dbo.A\nAS\nBEGIN\n    SET NOCOUNT ON;\n    SELECT 1;\nEND\nGO";

        Assert.Equal(
            SqlMetadataService.NormalizeSqlModuleTextForComparison(dbDefinition),
            SqlMetadataService.NormalizeSqlModuleTextForComparison(fileText));
        Assert.Equal(
            SqlMetadataService.NormalizeSqlModuleTokens(dbDefinition, includeComments: false),
            SqlMetadataService.NormalizeSqlModuleTokens(fileText, includeComments: false));
        Assert.Null(SqlMetadataService.FindFirstBodyDifference(dbDefinition, fileText));
    }
}
