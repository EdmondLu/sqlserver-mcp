using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SqlServerMcp.Tests;

public sealed class ArchitectureTests
{
    private const string Product = "sqlserver_mcp";

    [Fact]
    public void ProductionAddsNoForbiddenTypeDependencies()
    {
        // --artifacts-path can place test assemblies outside the checkout.
        static DirectoryInfo? Checkout(string path)
        {
            var dir = new DirectoryInfo(path);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SqlServerMcp.sln")))
                dir = dir.Parent;
            return dir;
        }
        static string TestSource([System.Runtime.CompilerServices.CallerFilePath] string path = "") =>
            Path.GetDirectoryName(path)!;
        var root = Checkout(AppContext.BaseDirectory) ?? Checkout(TestSource());
        Assert.NotNull(root);

        var source = Path.Combine(root.FullName, "src", "SqlServerMcp");
        var parseOptions = CSharpParseOptions.Default.WithPreprocessorSymbols(
#if DEBUG
            "DEBUG",
#endif
            "TRACE", "NET", "NET10_0", "NET10_0_OR_GREATER");
        var trees = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(source, file).Split(Path.DirectorySeparatorChar)
                .Any(part => part is "bin" or "obj"))
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), parseOptions, file))
            .ToArray();
        Assert.NotEmpty(trees);
        // Match the console SDK's implicit imports without reading stale obj files from other builds.
        var violations = Violations(trees.Append(CSharpSyntaxTree.ParseText("""
            global using System;
            global using System.Collections.Generic;
            global using System.IO;
            global using System.Linq;
            global using System.Net.Http;
            global using System.Threading;
            global using System.Threading.Tasks;
            """)), OutputKind.ConsoleApplication);

        // d3533fb is a ceiling. Delete obsolete pairs as their callers migrate.
        var baseline = Path.Combine(root.FullName, "tests", "SqlServerMcp.Tests", "ArchitectureBaseline.txt");
        var approved = File.ReadAllLines(baseline);
        var extra = violations.Except(approved).Order(StringComparer.Ordinal).ToArray();
        if (extra.Length > 0) Assert.Fail(string.Join(Environment.NewLine, extra));
        var removed = approved.Except(violations).ToArray();
        if (removed.Length > 0) Assert.Fail("Remove retired dependencies from the baseline:\n" + string.Join("\n", removed));
    }

    [Fact]
    public void BoundSymbolsExposeAliasesSignaturesAndCallsEvenOutsideTheSdkNamespace()
    {
        var sample = CSharpSyntaxTree.ParseText("""
            using Microsoft.Extensions.DependencyInjection;
            using Db = global::Microsoft.Data.SqlClient.SqlConnection;
            using Reply = global::ModelContextProtocol.Protocol.CallToolResult;

            namespace SqlServerMcp.Configuration
            {
                record DatabasePolicy;
                record LowCodeCatalog;
            }
            namespace SqlServerMcp.Infrastructure
            {
                interface IWindowsCredentialReader { }
                record SqlMcpException;
                record JsonResponse;
            }
            namespace SqlServerMcp.Core.Nested
            {
                record Policy(Configuration.DatabasePolicy Value, Infrastructure.SqlMcpException Error);
                record Leak(Infrastructure.JsonResponse Response);
                public record Signature(System.Collections.Generic.List<Reply[]> Items);
                class Body
                {
                    void Run(IServiceCollection services)
                    {
                        global::Microsoft.Data.SqlClient.SqlConnection.ClearAllPools();
                        services.AddMcpServer();
                        Serilog.Log.CloseAndFlush();
                    }
                    record Nested(Microsoft.AspNetCore.Http.HttpContext Web, Configuration.LowCodeCatalog Catalog);
                }
            }
            namespace SqlServerMcp.DataAccess
            {
                record Store(Db Connection, Core.Nested.Policy Policy, Infrastructure.IWindowsCredentialReader Reader);
                record Leak(Reply Result, Sql.SqlMetadataService Metadata, Tools.SqlServerToolService Tools);
            }
            namespace SqlServerMcp.Features.Diagnostics
            {
                record Probe(DataAccess.Store Store, Infrastructure.SqlMcpException Error);
                record Leak(Db Connection, Reply Result, Infrastructure.IWindowsCredentialReader Reader);
            }
            namespace SqlServerMcp.Mcp { record Adapter(Reply Result, Features.Diagnostics.Probe Probe); }
            namespace SqlServerMcp.Tools { record SqlServerToolService; }
            namespace SqlServerMcp.Sql
            {
                record SqlMetadataService(Db Old, Microsoft.Data.SqlClient.SqlBulkCopy New);
                record Query(Tools.SqlServerToolService Legacy);
            }
            """);

        var violations = Violations([sample], OutputKind.DynamicallyLinkedLibrary);
        Assert.True(violations.Remove("SqlServerMcp.Sql.SqlMetadataService -> Microsoft.Data.SqlClient.SqlConnection"));
        Assert.Equal([
            "SqlServerMcp.Core.Nested.Body -> Microsoft.Data.SqlClient.SqlConnection",
            "SqlServerMcp.Core.Nested.Body -> Microsoft.Extensions.DependencyInjection.IMcpServerBuilder",
            "SqlServerMcp.Core.Nested.Body -> Microsoft.Extensions.DependencyInjection.McpServerServiceCollectionExtensions",
            "SqlServerMcp.Core.Nested.Body -> Serilog.Log",
            "SqlServerMcp.Core.Nested.Body.Nested -> Microsoft.AspNetCore.Http.HttpContext",
            "SqlServerMcp.Core.Nested.Body.Nested -> SqlServerMcp.Configuration.LowCodeCatalog",
            "SqlServerMcp.Core.Nested.Leak -> SqlServerMcp.Infrastructure.JsonResponse",
            "SqlServerMcp.Core.Nested.Signature -> ModelContextProtocol.Protocol.CallToolResult",
            "SqlServerMcp.DataAccess.Leak -> ModelContextProtocol.Protocol.CallToolResult",
            "SqlServerMcp.DataAccess.Leak -> SqlServerMcp.Sql.SqlMetadataService",
            "SqlServerMcp.DataAccess.Leak -> SqlServerMcp.Tools.SqlServerToolService",
            "SqlServerMcp.Features.Diagnostics.Leak -> Microsoft.Data.SqlClient.SqlConnection",
            "SqlServerMcp.Features.Diagnostics.Leak -> ModelContextProtocol.Protocol.CallToolResult",
            "SqlServerMcp.Features.Diagnostics.Leak -> SqlServerMcp.Infrastructure.IWindowsCredentialReader",
            "SqlServerMcp.Sql.Query -> SqlServerMcp.Tools.SqlServerToolService",
            "SqlServerMcp.Sql.SqlMetadataService -> Microsoft.Data.SqlClient.SqlBulkCopy"
        ], violations.Order(StringComparer.Ordinal));
    }

    private static HashSet<string> Violations(IEnumerable<SyntaxTree> trees, OutputKind kind)
    {
        // Resolve packages and framework references from this test host. Never let a
        // type missing from the sources silently bind to the already built product.
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileNameWithoutExtension(path) is not (Product or "SqlServerMcp.Tests"))
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(Product, trees, references,
            new CSharpCompilationOptions(kind, nullableContextOptions: NullableContextOptions.Annotations));
        return compilation.SyntaxTrees.AsParallel().WithDegreeOfParallelism(Math.Min(4, Environment.ProcessorCount))
            .SelectMany(tree => Inspect(compilation.GetSemanticModel(tree))).ToHashSet(StringComparer.Ordinal);
    }

    private static HashSet<string> Inspect(SemanticModel model)
    {
        var root = model.SyntaxTree.GetRoot();
        // The regex generator does not run here. Its partial declarations still bind.
        var errors = model.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error &&
            !(d.Id == "CS8795" && root.FindNode(d.Location.SourceSpan) is MethodDeclarationSyntax method &&
              model.GetDeclaredSymbol(method)!.GetAttributes().Any(a =>
                  a.AttributeClass?.ToDisplayString() == "System.Text.RegularExpressions.GeneratedRegexAttribute")));
        Assert.Empty(errors);

        var violations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes().Where(n => IsType(n) || n is GlobalStatementSyntax))
        {
            // Partial declarations share a baseline, nested types get their own.
            var owner = node is GlobalStatementSyntax ? "Program" : model.GetDeclaredSymbol(node)!.ToDisplayString();
            var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var name in node.DescendantNodes(n => n == node || !IsType(n)).OfType<SimpleNameSyntax>())
            {
                var symbol = model.GetSymbolInfo(name).Symbol;
                if (symbol is INamespaceSymbol) continue;
                if (symbol is IMethodSymbol method)
                {
                    Add((method.ReducedFrom ?? method).ContainingType);
                    Add(method.ReturnType);
                }
                else
                {
                    Add(symbol is ITypeSymbol type ? type : symbol?.ContainingType);
                    Add(model.GetTypeInfo(name).Type);
                }
            }

            void Add(ITypeSymbol? type)
            {
                if (type == null || !seen.Add(type)) return;
                if (type is IArrayTypeSymbol array) Add(array.ElementType);
                if (type is IPointerTypeSymbol pointer) Add(pointer.PointedAtType);
                if (type is not INamedTypeSymbol named || named.IsAnonymousType || named.TypeKind == TypeKind.Error) return;
                foreach (var argument in named.TypeArguments) Add(argument);
                var target = named.OriginalDefinition;
                if (IsForbidden(owner, target.ToDisplayString(), target.ContainingAssembly.Name))
                    violations.Add($"{owner} -> {target}");
            }
        }
        return violations;
    }

    private static bool IsType(SyntaxNode node) => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;

    private static bool IsConfigModel(string target) => target is
        "SqlServerMcp.Configuration.V4Config" or "SqlServerMcp.Configuration.ConnectionDefinition" or
        "SqlServerMcp.Configuration.DatabaseBinding" or "SqlServerMcp.Configuration.DatabasePolicy" or
        "SqlServerMcp.Configuration.PermissionProfile" or "SqlServerMcp.Configuration.SqlPermission" or
        "SqlServerMcp.Configuration.LimitOptions" or "SqlServerMcp.Configuration.ConnectionOptions" or
        "SqlServerMcp.Configuration.LoggingOptions" or "SqlServerMcp.Configuration.ResponseOptions" or
        "SqlServerMcp.Configuration.SecurityOptions" or "SqlServerMcp.Configuration.DeploymentOptions" or
        "SqlServerMcp.Configuration.RuntimeOptions" or "SqlServerMcp.Configuration.CompareOptions" or
        "SqlServerMcp.Configuration.TextSearchOptions" or "SqlServerMcp.Configuration.TextSearchTargetOptions";

    private static bool IsForbidden(string owner, string target, string assembly)
    {
        bool From(string module) => owner.StartsWith("SqlServerMcp." + module + ".", StringComparison.Ordinal);
        bool To(string module) => target.StartsWith("SqlServerMcp." + module + ".", StringComparison.Ordinal);
        bool FromAssembly(string name) => assembly == name || assembly.StartsWith(name + ".", StringComparison.Ordinal);

        // SDK extension methods can live in Microsoft.Extensions.DependencyInjection.
        if (FromAssembly("ModelContextProtocol")) return !From("Mcp");
        if (FromAssembly("Microsoft.Data.SqlClient") || FromAssembly("System.Data.SqlClient"))
            return !From("DataAccess");
        if (FromAssembly("Microsoft.AspNetCore") || FromAssembly("System.Web") || FromAssembly("Serilog"))
            return From("Core") || From("DataAccess") || From("Features.Diagnostics");
        if (assembly != Product)
            return From("Features.Diagnostics") && !FromAssembly("System") && assembly is not ("mscorlib" or "netstandard");
        if (target == owner) return false;

        // These shared error facts contain no SDK or driver types.
        var error = target is "SqlServerMcp.Infrastructure.ErrorCodes" or "SqlServerMcp.Infrastructure.SqlMcpException"
            or "SqlServerMcp.Infrastructure.SqlConnectionFailure";
        var credential = target is "SqlServerMcp.Infrastructure.IWindowsCredentialReader"
            or "SqlServerMcp.Infrastructure.WindowsCredential";

        if (From("Core")) return !To("Core") && !IsConfigModel(target) && !error;
        if (From("DataAccess") || From("Features.Diagnostics"))
        {
            if (To("Core") || To("DataAccess") || To("Configuration") || error) return false;
            return From("DataAccess") ? !credential : !To("Features.Diagnostics");
        }

        // Only the composition root and existing protocol adapters may delegate to the new adapter.
        if (owner == "Program" || From("Mcp") || error || target == "SqlServerMcp.Infrastructure.SensitiveDataRedactor")
            return false;
        if (To("Mcp"))
            return owner is not ("SqlServerMcp.Tools.V4Tools" or "SqlServerMcp.Infrastructure.McpToolCallFilter"
                or "SqlServerMcp.Infrastructure.JsonResponse");

        // Freeze reverse references between the existing modules, including the low-code
        // implementation currently declared inside the configuration namespace.
        if (To("Management")) return !From("Management");
        if (From("Management") && target is "SqlServerMcp.Infrastructure.SqlBackend" or
            "SqlServerMcp.Infrastructure.RuntimeCatalog" or "SqlServerMcp.Infrastructure.ConnectionRegistry")
            return true;
        if (To("Tools")) return !From("Tools");
        if (From("Configuration")) return !To("Configuration") || target == "SqlServerMcp.Configuration.LowCodeCatalog";
        if (From("Credentials")) return !To("Credentials") && !credential;
        if (From("Infrastructure") || From("Management")) return To("Sql") || To("Extensions");
        if (From("Sql")) return To("Features") || To("Infrastructure") || To("Extensions");
        return From("Extensions") && (To("Features") || To("Infrastructure") || To("Sql"));
    }
}
