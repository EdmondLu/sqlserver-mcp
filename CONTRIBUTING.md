# Contributing to SQL Server MCP

Use a focused branch and synthetic fixtures. Read the [v4 usage guide](README.md) and [security policy](SECURITY.md) before changing authorization, SQL execution or local administration. Report suspected vulnerabilities privately.

## Build and test

Use the .NET 10 SDK and Node.js 24 on Windows or macOS. Both projects target `net10.0`. Run these commands from the repository root.

```sh
dotnet restore SqlServerMcp.sln
dotnet build SqlServerMcp.sln --no-restore
dotnet test SqlServerMcp.sln --no-build
node --test tests/SqlServerMcp.Tests/ManagementWeb.test.mjs
```

For a focused pass after building, use `dotnet test SqlServerMcp.sln --no-build --filter FullyQualifiedName~V4IntegrationTests`. For parallel builds, pass the same dedicated `--artifacts-path` to restore, build and test. Adjust the DLL path below if you change the output layout.

## Check the stdio contract offline

Use a fresh temporary directory and a copy of the [synthetic sample](docs/examples/v4.sample.json). The process creates logs beside its configuration. Leave the sample's placeholder addresses and credential IDs unchanged.

**macOS**

```sh
demo=$(mktemp -d)
cp docs/examples/v4.sample.json "$demo/demo.json"
dotnet src/SqlServerMcp/bin/Debug/net10.0/sqlserver_mcp.dll --config "$demo/demo.json"
```

**Windows (PowerShell 7.4 or later)**

```powershell
$demo = [System.IO.Directory]::CreateTempSubdirectory()
$config = Join-Path $demo.FullName 'demo.json'
Copy-Item docs/examples/v4.sample.json -Destination $config
dotnet src/SqlServerMcp/bin/Debug/net10.0/sqlserver_mcp.dll --config $config
```

Enter each request as a single line. Wait for the initialization response before sending the notification. The notification itself has no reply. Wait for each subsequent response before continuing.

```jsonl
{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"docs-check","version":"1.0"}}}
{"jsonrpc":"2.0","method":"notifications/initialized"}
{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_connections","arguments":{}}}
```

Check that stdout contains only JSON-RPC. In the tool schemas, `reload_connection` requires only `connection` and `compare_modules` requires both target pairs. In the default `content_json` response, parse `result.content[0].text` as JSON. Expect two connections (`lab` and `mirror`), one `SampleDb` each, an empty `nonReadOnly` list and no credentials. Stop the process with Ctrl+C and discard the temporary copy and logs.

This exercises startup, discovery and argument schemas without a database or OS credentials. A successful check covers neither SQL execution nor client or gateway compatibility.

## Test changes at their boundaries

Add regression tests under `tests/SqlServerMcp.Tests/`. Use temporary directories, fake credential readers and in-memory key stores. Keep ordinary tests independent of installed credentials, real servers and network services.

### Refactoring checks

```sh
dotnet test SqlServerMcp.sln --no-build --filter "FullyQualifiedName~StdioContractTests|FullyQualifiedName~ArchitectureTests|FullyQualifiedName~CompiledTargetTests|FullyQualifiedName~CredentialLeaseTests"
```

- `StdioContractTests` launches the built executable with an empty or two-connection fixture. The reference in `Contracts/StdioBaseline.cs` comes from the `d3533fb` process with the documented S2 change to the local comparison descriptor. Each digest covers a complete tool descriptor or an invalid-argument response. On a mismatch, inspect the reported JSON against the reference process. Only update a digest after reviewing the intended protocol change.
- `ArchitectureTests` uses the SDK compiler to inspect source dependencies. The set of forbidden dependencies must be empty. The tests also reject retired entry points and ambient database switches. Resolve violations at the module boundary. The detector does not follow runtime reflection.
- `Runtime/TargetRuntime.cs` owns one executor for a compiled target. `Runtime/TargetServices.cs` builds its readers and use cases lazily. Pass only the required dependencies into each feature. Keep driver types in `DataAccess/` and SDK types in `Mcp/`.
- The four `*CorpusTests` suites preserve SQL inputs and expected outcomes. For a guard change, compare both decisions and diagnostics against the reference executable using equivalent V4 profiles. Review any changed expectation independently.
- The local management page clears the URL fragment in `Management/Web/app.js` before importing the application. Keep imports local. Embed each new module and add its exact path to the asset allowlist. Test a delayed or failed import in addition to normal startup.
- `CompiledTargetTests`, `CredentialLeaseTests`, `TargetMetadataCacheTests` and `V4IntegrationTests` cover target identity, connection reuse, rotation, in-flight invalidation, response sizing and the connection probe. The probe consumes synthetic rows in the success test. A live database check remains separate.
- `WriteServiceTests` uses recording database objects to verify call order, rollback and commit outcomes. Keep each operation on a single execution path. Never replay a production write to compare versions.

### Regression coverage

| Change | Useful checks |
| --- | --- |
| Tool, target or profile | Exercise registration, the request filter and policy checks together. Prove missing, conflicting or unauthorized targets fail before credential lookup. Cover both sides of comparisons and whole-batch preflight. |
| SQL guard or transaction | Pair accepted and rejected syntax. Cover the exact permission, preview mode, cancellation, direct row limits, rollback failures and ambiguous outcomes as applicable. |
| Configuration or credentials | Check malformed files, conflicting revisions, shared IDs, key unavailability and preservation of the original vault. Test hot updates and restart-required changes separately. |
| Management UI or extensions | Check local session boundaries, affected targets, group visibility, per-database enablement and operation permissions. Keep management outside the tool catalog. |

Use only synthetic identifiers, reserved example hosts and invented SQL in documentation, tests and issue reports. Exclude live configuration, vaults, credentials, access links, logs, snapshots and database output from commits.

## Pull requests

Describe the user-visible change, permission impact, migration or rollback steps and commands actually run. Update both READMEs and the changelog when the public contract changes. Distinguish automated checks from any separately authorized validation on Windows and macOS, a disposable SQL Server database and an actual MCP client or gateway. Explicitly list untested scenarios.
