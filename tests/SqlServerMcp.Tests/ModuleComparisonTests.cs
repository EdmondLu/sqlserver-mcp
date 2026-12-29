using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using SqlServerMcp.Features.Validation;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ModuleComparisonTests
{
    [Theory]
    [InlineData("en-US", "tr-TR")]
    [InlineData("tr-TR", "en-US")]
    public void ModuleHeadersKeepTheCultureOfTheFirstMetadataPattern(string initial, string later)
    {
        // Run each case with fresh static fields, independent of other tests and their execution order.
        static string NormalizeAfterLookup(string first, string second)
        {
            var original = CultureInfo.CurrentCulture;
            var context = new AssemblyLoadContext(null, isCollectible: true);
            try
            {
                var assembly = context.LoadFromAssemblyPath(typeof(ModuleText).Assembly.Location);
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(first);
                var diagnostics = assembly.GetType(typeof(ErrorReferences).FullName!, throwOnError: true)!;
                diagnostics.GetMethod(nameof(ErrorReferences.ExtractInvalidColumnNames), flags)!
                    .Invoke(null, ["Invalid column name 'Id'."]);

                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(second);
                var text = assembly.GetType(typeof(ModuleText).FullName!, throwOnError: true)!;
                var normalize = text.GetMethod(nameof(ModuleText.NormalizeSqlModuleTextForComparison), flags)!
                    .CreateDelegate<Func<string, string>>();
                return normalize("alter view dbo.T AS SELECT 1 AS Id");
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
                context.Unload();
            }
        }

        Assert.Equal(NormalizeAfterLookup(initial, initial), NormalizeAfterLookup(initial, later));
    }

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
            ModuleText.NormalizeSqlModuleTextForComparison(dbDefinition),
            ModuleText.NormalizeSqlModuleTextForComparison(fileText));
        Assert.Equal(
            ModuleText.NormalizeSqlModuleTokens(dbDefinition, includeComments: false),
            ModuleText.NormalizeSqlModuleTokens(fileText, includeComments: false));
        Assert.Null(ModuleText.FindFirstBodyDifference(dbDefinition, fileText));
    }
}
