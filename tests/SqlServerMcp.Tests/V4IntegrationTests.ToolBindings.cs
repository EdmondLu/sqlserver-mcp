using System.IO.Compression;
using System.Text.Json;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Mcp;
using SqlServerMcp.Runtime;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed partial class V4IntegrationTests
{
    [Fact]
    public void EveryToolCarriesOneCanonicalPolicyAndOneHandler()
    {
        Assert.Equal(35, _tools.Count);
        Assert.Equal(ToolPolicy.All.Count(), _tools.Count);
        foreach (var (name, tool) in _tools)
        {
            var policy = Assert.Single(tool.Metadata.OfType<ToolPolicy>());
            Assert.Same(ToolPolicy.For(name), policy);
            Assert.Same(policy, Assert.Single(tool.Metadata.OfType<ToolDefinition>()).Policy);
        }
        Assert.Throws<SqlMcpException>(() => ToolPolicy.For("unregistered"));
    }

    [Theory]
    [InlineData("execute_procedure", "{}", true)]
    [InlineData("execute_procedure", """{"rollbackOnly":true}""", true)]
    [InlineData("deploy_tsql_script", "{}", false)]
    [InlineData("deploy_tsql_script", """{"dryRun":true}""", false)]
    [InlineData("deploy_tsql_script", """{"dryRun":false}""", true)]
    [InlineData("compare_local_to_db", "{}", false)]
    public void MetadataInvalidationFollowsTheDeclaredOperation(string name, string args, bool invalidates)
    {
        var policy = Assert.Single(_tools[name].Metadata.OfType<ToolPolicy>());
        Assert.Equal(invalidates, policy.Invalidates(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(args)));
    }

    [Fact]
    public async Task FailedProcedureInvalidatesBothGenerationsEvenWhenRollbackRequested()
    {
        await CheckInvalidationAsync("execute_procedure", dryRun: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeploymentClearsOnlyAppliedTargetsAfterFailure(bool dryRun)
    {
        await CheckInvalidationAsync("deploy_tsql_script", dryRun);
    }

    private async Task CheckInvalidationAsync(string operation, bool dryRun)
    {
        // Keep versions stable so even an expired snapshot reuses the original definition
        // unless the cleanup path really invalidated this target.
        static async Task<string> Read(TargetServices metadata, string definition)
        {
            var modules = await metadata.MetadataCache.GetModulesAsync(
                _ => Task.FromResult<UsageModuleSource[]>(
                    [new("dbo", "Probe", "procedure", "SQL_STORED_PROCEDURE", definition, DateTime.UnixEpoch, 1)]),
                _ => Task.FromResult(new Dictionary<int, DateTime> { [1] = DateTime.UnixEpoch }), default);
            return Assert.Single(modules).Definition;
        }

        static async Task<TargetServices> Prime(ConnectionRegistry registry, string name)
        {
            var metadata = registry.Lookup(name, "Test").Services;
            Assert.Equal("before", await Read(metadata, "before"));
            return metadata;
        }

        var procedure = operation == "execute_procedure";
        if (procedure)
        {
            var state = _management.GetState();
            state.Config.Profiles["rpc"] = new PermissionProfile
            {
                Permissions = ["EXECUTE"], AllowedProcedures = ["dbo.Fixture"]
            };
            state.Config.Connections["dev"].Databases["Test"] = new DatabaseBinding { Profile = "rpc" };
            _management.SaveConfig(state.Config, state.Revision);
            using var updated = _runtime.Acquire();
        }
        var prior = _runtime.Current;
        var targets = new List<TargetServices> { await Prime(prior, "dev"), await Prime(prior, "mirror") };
        var unaffected = await Prime(prior, "live");
        object args = procedure
            ? new { connection = "dev", database = "Test", procedure = "dbo.Fixture", rollbackOnly = true }
            : new { connection = "dev", database = "Test", dryRun };
        var result = await Invoke(operation, args,
            terminal: async (_, _) =>
            {
                var state = _management.GetState();
                state.Config.Limits.DefaultLimit++;
                _management.SaveConfig(state.Config, state.Revision);
                using var next = _runtime.Acquire();
                targets.Add(await Prime(next.Registry, "dev"));
                targets.Add(await Prime(next.Registry, "mirror"));
                throw new SqlMcpException(ErrorCodes.UnknownError, "Simulated failure after the target was bound.");
            });
        Assert.True(result.IsError);
        Assert.NotSame(prior, _runtime.Current);
        Assert.Equal(4, targets.Count);
        foreach (var target in targets)
            Assert.Equal(!procedure && dryRun ? "before" : "after", await Read(target, "after"));
        Assert.Equal("before", await Read(unaffected, "after"));
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task DependencyTextReadsUseTheRuntimeCacheAndObserveAliasInvalidation()
    {
        var registry = _runtime.Current;
        var services = registry.Lookup("mirror", "Test").Services;
        var table = new DbObjectInfo(42, "dbo", "Orders", "U", "USER_TABLE", DateTime.UnixEpoch, DateTime.UnixEpoch, null);

        async Task Warm(string name) => await services.MetadataCache.GetModulesAsync(
            _ => Task.FromResult<UsageModuleSource[]>(
                [new("dbo", name, "procedure", "SQL_STORED_PROCEDURE", "SELECT Id FROM dbo.Orders", DateTime.UnixEpoch, 1)]),
            _ => Task.FromResult(new Dictionary<int, DateTime> { [1] = DateTime.UnixEpoch }), default);

        async Task<object[]> ReadText()
        {
            var reads = services.Dependencies.StartDependencyReads(table, "incoming", true, default);
            // The independent catalog query always stops at the synthetic credential reader.
            var denial = await Assert.ThrowsAsync<SqlMcpException>(() => reads.Incoming!);
            Assert.Equal(ErrorCodes.CredentialNotFound, denial.ErrorCode);
            return await reads.Matches!;
        }

        await Warm("First");
        registry.InvalidateMetadata(registry.Lookup("live", "Test"));
        var first = JsonSerializer.SerializeToElement(Assert.Single(await ReadText()), JsonResponse.Options);
        Assert.Equal("First", first.GetProperty("name").GetString());

        registry.InvalidateMetadata(registry.Lookup("dev", "Test"));
        var reload = await Assert.ThrowsAsync<SqlMcpException>(ReadText);
        Assert.Equal(ErrorCodes.CredentialNotFound, reload.ErrorCode);

        await Warm("Second");
        var second = JsonSerializer.SerializeToElement(Assert.Single(await ReadText()), JsonResponse.Options);
        Assert.Equal("Second", second.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ScopedAndOfflineToolsDoNotConstructMetadataOrReadCredentials()
    {
        var catalog = _runtime.Current;
        var root = _directory.CreateSubdirectory("source");
        var path = Path.Combine(root.FullName, "Audit.sql");
        await File.WriteAllTextAsync(path, "CREATE PROC dbo.Other AS SELECT 1");
        var result = await Call("compare_local_to_db", new
        {
            connection = "dev", database = "Test", name = "[Test].[dbo].[Audit]", root = root.FullName
        });
        Assert.Equal("candidates", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("compared").GetBoolean());
        Assert.Equal(path, Assert.Single(result.GetProperty("discovery").GetProperty("candidates")
            .EnumerateArray()).GetProperty("path").GetString());

        await Call("list_connections", new { });
        await Call("reload_connection", new { connection = "dev" });
        using var gzip = new MemoryStream();
        using (var stream = new GZipStream(gzip, CompressionLevel.SmallestSize, leaveOpen: true))
            stream.Write("<Report><Text Name=\"Caption\">old</Text></Report>"u8);
        var report = await Call("replace_report_payload_fragment", new
        {
            originalReportStringBase64 = Convert.ToBase64String(gzip.ToArray()),
            originalFragmentBase64 = Convert.ToBase64String("old"u8),
            replacementFragmentBase64 = Convert.ToBase64String("new"u8)
        });
        Assert.False(report.GetProperty("toolConnectedToDatabase").GetBoolean());
        Assert.False(report.TryGetProperty("connectionContext", out _));
        var original = Convert.ToBase64String(gzip.ToArray());
        var candidate = report.GetProperty("nextRequest").GetProperty("arguments")
            .GetProperty("candidateReportStringBase64").GetString();
        var inspection = await Call("inspect_report_payload", new { reportStringBase64 = original });
        Assert.True(inspection.GetProperty("safeForBytePreservingStorage").GetBoolean());
        var proof = await Call("compare_report_payloads", new
        {
            originalReportStringBase64 = original, candidateReportStringBase64 = candidate,
            originalFragmentBase64 = Convert.ToBase64String("old"u8),
            replacementFragmentBase64 = Convert.ToBase64String("new"u8)
        });
        Assert.True(proof.GetProperty("safeForGuardedPatch").GetBoolean());
        var patch = await Call("generate_guarded_report_patch", new
        {
            schema = "dbo", table = "ReportSample", keyColumn = "Id", keyValue = "1", keySqlType = "int",
            reportColumn = "ReportData", reportColumnSqlType = "nvarchar",
            originalReportStringBase64 = original, candidateReportStringBase64 = candidate,
            originalFragmentBase64 = Convert.ToBase64String("old"u8),
            replacementFragmentBase64 = Convert.ToBase64String("new"u8)
        });
        Assert.False(patch.GetProperty("toolExecutedDatabaseWrite").GetBoolean());
        Assert.Equal("read_only_preflight", patch.GetProperty("defaultExecutionMode").GetString());
        Assert.Null(catalog.Authorize("inspect_report_payload", null).Target);
        Assert.Null(catalog.Authorize("list_connections", null).Target);
        Assert.Null(catalog.Authorize("reload_connection",
            new Dictionary<string, JsonElement> { ["connection"] = JsonSerializer.SerializeToElement("dev") }).Target);
        Assert.All(catalog.Backends, backend => Assert.False(backend.HasServices));
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task HealthCheckKeepsFailureInTheDiagnosticBody()
    {
        var result = await Call("health_check", new { connection = "dev", database = "Test" });
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.Equal(ErrorCodes.CredentialNotFound, result.GetProperty("error").GetProperty("errorCode").GetString());
        Assert.Equal("dev", result.GetProperty("config").GetProperty("connection").GetString());
        Assert.Equal(1, _reader.Count);
        Assert.False(_runtime.Current.Lookup("dev", "Test").HasServices);
    }

    [Fact]
    public async Task LocalModesRejectMixedOrImplicitOptionsBeforeTouchingFilesOrSql()
    {
        var missing = Path.Combine(_directory.FullName, "missing.sql");
        foreach (var invalid in new object[]
        {
            new { }, new { filePath = "relative.sql" }, new { root = "." }, new { root = " " },
            new { filePath = missing, root = missing }, new { kind = "table", root = missing },
            new { kind = "other", filePath = missing }, new { filePath = missing, patterns = new[] { "*" } },
            new { filePath = missing, excludePatterns = Array.Empty<string>() }, new { filePath = missing, maxCandidates = 1 },
            new { root = missing, diffMode = "summary" }, new { root = missing, includeDetails = false },
            new { filePath = missing, fields = Array.Empty<string>() }, new { filePath = missing, includeDescriptions = false },
            new { kind = "table", filePath = missing, contextLines = 0 }
        })
        {
            var args = JsonSerializer.SerializeToElement(invalid).EnumerateObject()
                .ToDictionary(p => p.Name, p => (object)p.Value);
            args.Add("name", "Audit");
            args.Add("connection", "dev");
            args.Add("database", "Test");
            var failure = await Call("compare_local_to_db", args, true);
            Assert.Equal(ErrorCodes.ConfigInvalid, failure.GetProperty("errorCode").GetString());
        }
        Assert.False(_runtime.Current.Lookup("dev", "Test").HasServices);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task LocalComparisonListsAllConflictsBeforeOpeningAFileOrReadingCredentials()
    {
        const string tool = "compare_local_to_db";
        var file = Path.Combine(_directory.FullName, "sensitive-path.sql");
        var module = await Call(tool, new
        {
            connection = "dev", database = "Test", name = "Audit", filePath = file,
            patterns = new[] { "private-pattern" }, excludePatterns = Array.Empty<string>(), maxCandidates = 0,
            includeDetails = false, includeDescriptions = true, maxTotalTokens = 9000, fields = Array.Empty<string>(),
            diffMode = "unified", maxHunks = 1
        }, true);
        Assert.Equal(ErrorCodes.ConfigInvalid, module.GetProperty("errorCode").GetString());
        Assert.StartsWith("'patterns' requires root", module.GetProperty("message").GetString());
        var hint = module.GetProperty("hint").GetString()!;
        foreach (var key in new[] { "patterns", "excludePatterns", "maxCandidates", "includeDetails",
                     "includeDescriptions", "maxTotalTokens", "fields", "summary", "compact", "full" })
            Assert.Contains(key, hint);
        Assert.DoesNotContain("maxHunks", hint);
        Assert.DoesNotContain("private-pattern", hint);
        Assert.DoesNotContain("sensitive-path", hint);

        var discovery = await Call(tool, new
        {
            connection = "dev", database = "Test", name = "Audit", root = _directory.FullName,
            patterns = new[] { "*.sql" }, includeDetails = false, diffMode = "full", contextLines = 0
        }, true);
        Assert.StartsWith("'contextLines' requires filePath", discovery.GetProperty("message").GetString());
        var discoveryHint = discovery.GetProperty("hint").GetString()!;
        Assert.Contains("includeDetails", discoveryHint);
        Assert.Contains("diffMode", discoveryHint);
        Assert.Contains("contextLines", discoveryHint);
        Assert.DoesNotContain("patterns", discoveryHint);

        var table = await Call(tool, new
        {
            connection = "dev", database = "Test", name = "Audit", filePath = file, kind = "table",
            excludePatterns = Array.Empty<string>(), maxHunks = 2, maxDiffLinesPerSide = 3, includeDetails = true
        }, true);
        var tableHint = table.GetProperty("hint").GetString()!;
        Assert.Contains("excludePatterns", tableHint);
        Assert.Contains("maxHunks", tableHint);
        Assert.Contains("maxDiffLinesPerSide", tableHint);
        Assert.DoesNotContain("includeDetails", tableHint);
        Assert.False(_runtime.Current.Lookup("dev", "Test").HasServices);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task ProcedureKindIsRejectedWithModuleGuidanceAndNullOptionsDoNotSelectAMode()
    {
        var root = _directory.FullName;
        var failure = await Call("compare_local_to_db", new
        {
            connection = "dev", database = "Test", name = "Audit", root, kind = "procedure",
            includeDetails = true, includeDescriptions = true
        }, true);
        Assert.Equal(ErrorCodes.ConfigInvalid, failure.GetProperty("errorCode").GetString());
        Assert.Contains("kind=module", failure.GetProperty("hint").GetString());
        Assert.Contains("includeDetails", failure.GetProperty("hint").GetString());
        Assert.Contains("includeDescriptions", failure.GetProperty("hint").GetString());
        var ok = await Call("compare_local_to_db", new
        {
            connection = "dev", database = "Test", name = "Audit", root,
            filePath = (string?)null, diffMode = (string?)null, includeDetails = (bool?)null
        });
        Assert.False(ok.GetProperty("compared").GetBoolean());
        Assert.False(_runtime.Current.Lookup("dev", "Test").HasServices);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task InvalidLocalKindAlsoExplainsTheOptionsForEachPossibleCorrection()
    {
        var failure = await Call("compare_local_to_db", new
        {
            connection = "dev", database = "Test", name = "Audit",
            filePath = Path.Combine(_directory.FullName, "missing.sql"), kind = "procedure",
            patterns = Array.Empty<string>(), includeDetails = true, includeDescriptions = true, diffMode = "unified"
        }, true);
        Assert.Equal(ErrorCodes.ConfigInvalid, failure.GetProperty("errorCode").GetString());
        Assert.Equal("Use kind=module or kind=table with filePath.", failure.GetProperty("message").GetString());
        var hint = failure.GetProperty("hint").GetString()!;
        Assert.Contains("With filePath, omit patterns", hint);
        Assert.Contains("For kind=module, omit includeDetails, includeDescriptions", hint);
        Assert.Contains("For kind=table, omit diffMode", hint);
        Assert.Contains("'summary', 'compact', or 'full'", hint);
        Assert.DoesNotContain("unified", hint);

        var table = await Call("compare_local_to_db", new
        {
            connection = "dev", database = "Test", name = "Audit", kind = "table", root = _directory.FullName,
            excludePatterns = Array.Empty<string>(), diffMode = "compact", includeDetails = false
        }, true);
        Assert.Equal(ErrorCodes.ConfigInvalid, table.GetProperty("errorCode").GetString());
        Assert.StartsWith("Table comparison requires", table.GetProperty("message").GetString());
        Assert.Contains("omit excludePatterns, diffMode", table.GetProperty("hint").GetString());
        Assert.DoesNotContain("includeDetails", table.GetProperty("hint").GetString());
        Assert.False(_runtime.Current.Lookup("dev", "Test").HasServices);
        Assert.Equal(0, _reader.Count);
    }

    [Fact]
    public async Task FileComparisonChecksDeclaredTargetBeforeReadingTheDatabase()
    {
        var file = Path.Combine(_directory.FullName, "审核.sql");
        var args = new { connection = "dev", database = "Test", name = "Audit", filePath = file };
        var missing = await Call("compare_local_to_db", args, true);
        Assert.Equal(ErrorCodes.LocalMissing, missing.GetProperty("errorCode").GetString());
        await File.WriteAllTextAsync(file, "CREATE PROC other.Audit AS SELECT 1");
        var conflict = await Call("compare_local_to_db", args, true);
        Assert.Contains("target_conflict", conflict.GetProperty("message").GetString());
        Assert.Equal(0, _reader.Count);
        await File.WriteAllTextAsync(file, "CREATE PROC dbo.Audit AS SELECT 1");
        var authorized = await Call("compare_local_to_db", args, true);
        Assert.Equal(ErrorCodes.CredentialNotFound, authorized.GetProperty("errorCode").GetString());
        Assert.Equal(1, _reader.Count);
    }

    [Fact]
    public async Task MissingViewDefinitionDeniesDiscoveryAndEitherSideBeforeAnyRead()
    {
        var state = _management.GetState();
        state.Config.Profiles["limited"] = new PermissionProfile { Permissions = ["SELECT"] };
        state.Config.Connections["mirror"].Databases["Test"] = new DatabaseBinding { Profile = "limited" };
        _management.SaveConfig(state.Config, state.Revision);
        var denied = await Call("compare_local_to_db", new
        {
            connection = "mirror", database = "Test", name = "Audit", root = Path.Combine(_directory.FullName, "absent")
        }, true);
        Assert.Equal(ErrorCodes.SqlGuardRejected, denied.GetProperty("errorCode").GetString());
        foreach (var (left, right) in new[] { ("dev", "mirror"), ("mirror", "dev") })
        {
            var error = await Call("compare_modules", new
            {
                connection = left, database = "Test", name = "Audit",
                otherConnection = right, otherDatabase = "Test", otherName = "Audit"
            }, true);
            Assert.Equal(ErrorCodes.SqlGuardRejected, error.GetProperty("errorCode").GetString());
        }
        Assert.All(_runtime.Current.Backends, backend => Assert.False(backend.HasServices));
        Assert.Equal(0, _reader.Count);
    }
}
