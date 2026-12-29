# SQL Server MCP v4

[简体中文](README.zh-CN.md) · [Sample configuration](docs/examples/v4.sample.json) · [Review and acceptance](docs/v4-acceptance.md) · [Security](SECURITY.md) · [Development](CONTRIBUTING.md) · [Changelog](CHANGELOG.md) · [MIT](LICENSE)

Explore SQL Server schemas, compare deployed modules and run guarded diagnostics from a Model Context Protocol (MCP) client over standard input/output (stdio). For isolated development databases, you can separately enable data changes, procedure calls and schema deployment.

**4.0.0 is in development** for Windows and macOS on .NET 10 (`net10.0`). Each database call names a logical connection and a physical database. There is no default target or automatic fallback. A tool appearing in the client does not grant permission to run it.

## Try the catalog offline

1. From the repository root, use the .NET 10 SDK to produce a framework-dependent build. The runtime host needs both the .NET and ASP.NET Core 10 shared frameworks.

   ```sh
   dotnet publish src/SqlServerMcp/SqlServerMcp.csproj -c Release --no-self-contained -o artifacts/v4
   ```

2. Copy the **contents** of `artifacts/v4` and [v4.sample.json](docs/examples/v4.sample.json) into a new private, writable directory outside the checkout. Run the following commands from that directory. Logs go beside the configuration. Keep the original sample in `docs` untouched.
3. Configure a stdio client to launch the following command. If launching it manually, expect it to wait silently for JSON-RPC input. Stop the manual process before launching it from the client.

   ```sh
   dotnet sqlserver_mcp.dll --config v4.sample.json
   ```

4. Call `list_connections` with `{}`. Expect `lab / SampleDb` with `readonly`, `mirror / SampleDb` with `metadata-only` and an empty `nonReadOnly` list. The sample uses reserved `.invalid` hosts. This check needs no SQL login or network. Skip connection tests and SQL calls until you have configured a real target.

## Set up a database

Start the local management interface in a separate process with a fresh configuration.

```sh
dotnet sqlserver_mcp.dll manage --config local.json
```

Open the one-time link in a local browser within five minutes. The loopback session lasts 30 minutes. Keep the link private and press Ctrl+C to stop the listener. The interface is in Simplified Chinese.

1. In **凭据管理** (Credentials), add a least-privilege SQL login under an ID such as `lab-reader`. Credential changes take effect independently of the configuration draft. All connections sharing that ID use the updated login.
2. In **连接与数据库** (Connections and databases), add a connection, enter the server address, select the ID and list the physical databases. Start with `readonly`. Check encryption and certificate validation.
3. In **权限模板** (Permission profiles), copy a built-in profile if you need a custom one. In **基础设置** (Settings), review tool groups, timeouts, result limits, response format and logging.
4. Choose **预览并保存** (Preview and save). Review each database and check whether procedure calls cover an entire schema. **测试连接** (Test connection) contacts the saved target and checks that database only.

Check the affected connections before adding a missing login or updating a shared one. The page tracks separate versions for the configuration and the credential vault. A stale page cannot overwrite a newer configuration or test a changed server. A change to any vault entry also blocks stale credential writes. The page refreshes after a conflict and keeps configuration edits. If the conflict persists, use **核对草稿** (Review draft) to note your changes, then discard the draft and reapply them to the current configuration.

For a terminal, use `dotnet sqlserver_mcp.dll cred set lab-reader --config local.json` with hidden, interactive input. `cred list` lists IDs and `cred remove lab-reader` removes an unreferenced ID. Use the same `--config` for every command. The encrypted file is `local.json.vault`. Windows Credential Manager or macOS Keychain holds its unlock key. Keep secrets out of JSON and command arguments.

Register the **stdio** command with your MCP client. This example assumes its working directory is the private directory above. Otherwise supply absolute local paths for both files.

```json
{
  "mcpServers": {
    "sqlserver": {
      "command": "dotnet",
      "args": ["sqlserver_mcp.dll", "--config", "local.json"]
    }
  }
}
```

The server accepts one UTF-8 JSON file via `--config`. Unknown fields and duplicate keys are rejected. Omitting the option selects `sqlserver_mcp.json` beside the executable. Management and credential commands are separate from MCP. After saving changes, check `list_connections` again.

| Change | When it applies |
| --- | --- |
| Profile, database list, extensions, server, driver, credential, limits or response format | The next tool call checks content hashes of the configuration and encrypted vault. In-flight calls keep their snapshot. |
| Add, remove or rename a connection ID, change `toolGroups` or `logging` | `list_connections` returns `restartRequired: true` and the reasons, withholding the target list. Other tools return `CONFIG_INVALID`. Restart MCP and refresh the client's tool list. |
| `reload_connection` with an existing `connection` | Refreshes the selected connection and others sharing its credential, including cached credentials, pools and metadata. It cannot apply changes that require restart. |

Compare `savedRevision` and `effectiveRevision` (also returned as `revision`) in `list_connections`. These identify the configuration file only. Rotating a credential alone leaves both unchanged.

Stop retrying a failed connection. Connection-open failures keep `SQL_CONNECTION_FAILED` and include `sqlErrorNumber` and `errorDetails.reason` when available. Error 18456 means the server rejected the login. It does not establish that the password was incorrect. If 4060 is also present, check database selection, availability and access first. Check a VPN only for network failures on a private route. Connection timeouts are separate from SQL command timeouts.

## Pick the right tool

Copy exact names from `list_connections`. Pass targets at the top level, even for a single database. Check `connectionContext` in database responses and `left` and `right` in comparisons.

| Tool | Target arguments and use |
| --- | --- |
| `list_connections` and the four optional FastReport tools | No target. Discovery and report processing work offline. |
| `reload_connection` | Only `connection`. |
| `compare_modules` | Supply `connection`, `database`, `name` and `otherConnection`, `otherDatabase`, `otherName`, even on the same target. Both sides require `VIEW DEFINITION`. Reads are sequential. The second read is skipped only for the same target and identical resolved schema and object names, including case. |
| All other database tools | Require `connection` and `database`, including `test_connection`, `health_check`, validation and deployment previews. |

For example, once the target is configured, pass these **arguments** to `run_readonly_query` for a one-row check.

```json
{"connection":"lab","database":"SampleDb","sql":"SELECT @n AS sample_value","parameters":{"n":1}}
```

V4 uses one `limits` section for all connections. SQL commands default to 60 seconds. For a known slow read, set `timeoutSeconds` on the first call to `run_readonly_query`, `run_readonly_batch` or `explain_query_plan`. For example, `180` applies only to that call. The accepted range is 1 through `maxCommandTimeoutSeconds` (300 by default). No automatic retry occurs.

Check the active values in `list_connections.limits`. Explicit settings in existing configurations still apply. A cap below 60 seconds also lowers the default when the command timeout is omitted. Connection timeouts (10 seconds) and lock waits (5,000 ms) have independent defaults. Allow extra time for connection and response handling in gateway and client tool deadlines.

To compare a synthetic module on two connections, pass the following to `compare_modules`.

```json
{
  "connection": "lab", "database": "SampleDb", "name": "SampleView",
  "otherConnection": "mirror", "otherDatabase": "SampleDb", "otherName": "SampleView"
}
```

- **Explore.** For a known object, go directly to `describe_table` for columns, `get_module_definition` for code, `get_dependencies` for references or `get_object_overview` for a handoff. Use `find_objects` when the name is unclear. Use full type names such as `procedure` in `objectTypes`. Group up to 20 metadata requests by target in `batch_metadata`. Omit `requests[i].database`. Invalid targets fail preflight for the whole batch. Runtime failures can be reported per item.
- **Diagnose.** Use `run_readonly_query` for a single guarded SELECT, optionally with a CTE. Use `run_readonly_batch` for rollback-only diagnostics with temporary tables and `explain_query_plan` for estimates. For long or repeated queries supply an absolute local `sqlFile` instead of `sql`. Check truncation before drawing conclusions.
- **Review.** Use `validate_tsql` with `script` or `filePath`, `compare_local_to_db` for one object and `verify_deployment_set` for a group. Static validation alone cannot establish that deployment will succeed.
- **Low-code pages.** Keep `core`, add `lowcode` to `toolGroups` and enable `dep`, `dyncui` or both in the database's `extensions`. Pass a `pageRef` from `trace_lowcode_references` to `inspect_lowcode_page`. These tools, `search_config_text` and `verify_config_patch_file` require `SELECT` and `VIEW DEFINITION`.
- **FastReport.** Add `fastreport` to `toolGroups` for offline inspection, comparison, fragment replacement and patch generation. Generating a patch neither executes it nor verifies printing.

Use `rowFormat=compact` for arrays of values in column order (`array` is also accepted). For detailed static SQL checks use `detailLevel=full` (`detailed` is also accepted). Defaults remain `objects` and `summary`.

### Compare a local file or find candidates

`compare_local_to_db` requires `connection`, `database`, `name` and `VIEW DEFINITION` on that target. Paths must be absolute on the machine running the MCP server. If you know the file, use just the second call.

```json
{"connection":"lab","database":"SampleDb","name":"SampleView","root":"/work/sql","excludePatterns":["**/archive/**"]}
```

Discovery returns `compared=false` and ranked candidate paths without reading file contents or opening SQL. Check the project and the source before choosing a file. Even a unique match requires a separate comparison. `search_incomplete` means the search hit a limit or skipped inaccessible paths or links. `maxCandidates` limits the displayed list. The scan counts up to 20,000 SQL files before filtering.

```json
{"connection":"lab","database":"SampleDb","name":"SampleView","filePath":"/work/sql/views/SampleView.sql"}
```

Use `kind="table"` with an exact file for table definitions. A conflicting declaration returns `CONFIG_INVALID` with `target_conflict` before querying the target. Use `patterns`, `excludePatterns` and `maxCandidates` only with `root`. Keep exclusions per project. Calls without a path or with both paths are rejected.

### Inspect related objects in one call

The serialized batch response must fit `limits.maxResultMb`. If individual results fit but the whole batch returns `RESULT_TOO_LARGE`, split the requests or narrow the selected fields and line ranges. Local file comparisons check declared targets before comparing. A conflicting file is reported on its own item.

Use `batch_metadata` for independent lookups on one target. Both `get_object_overview` and `get_dependencies` use direct catalog dependencies in a batch. For text matches, call `get_dependencies` separately with `direction="both"` and `includeTextMatches=true`. Use the standalone tool for a graph or call sites.

```json
{
  "connection": "lab", "database": "SampleDb",
  "requests": [
    {"operation":"get_object_overview","name":"dbo.Orders","includeDependencies":false},
    {"operation":"get_dependencies","name":"dbo.SaveOrder","direction":"outgoing"},
    {"operation":"get_module_definition","name":"dbo.SaveOrder","outline":true},
    {"operation":"get_module_definition","name":"dbo.SaveOrder","keywords":["OrderId","Total"],"includeLineNumbers":true}
  ]
}
```

Definition selections for the same resolved module share one read within a batch. A later call reads it again. Use `keywords` to merge overlapping excerpts. Check `selection.keywordsTruncated` and `selection.matchesTruncated` before treating a search as complete. An outline lists the first lines of static references. Check `analysisStatus` and `truncatedSections`, then read the relevant `startLine` and `endLine` to verify the logic. Static references cannot establish execution.

### Verify low-code configuration

For a known page, call `inspect_lowcode_page` directly with a reference such as `dep:form:123`, `dep:query:456`, `menu:CODE` or `dyncui:Page`. To find pages affected by a table, column or procedure, start with `trace_lowcode_references` and a literal keyword. Check each hit's enabled state. Use a targeted query for any missing facts.

On DEP forms, inspect field links, auto-fill lists, button names and modification times where available. Review `usable`, revision and original text before proposing changes. In individual evidence rows, unused optional properties such as `bindings` or `approval` may be absent. Check coverage and truncation separately.

Check a menu's resolved `pageRef` against the application and page. DEP supports inline parameters and separate menu parameter tables. If a form lacks a direct bill type key, the adapter can pair `FormNo` and `BillTypeNo` on the same menu. Review the evidence path and enabled flags. Static procedure calls do not establish which branch runs.

For an approval event, use `approval.mappings.fetches` to check cursor columns against variables, `inserts` to check target columns in table variables, and `arguments` to check procedure arguments. Lines and positions start at 1. Each group lists at most 64 direct variable mappings and reports overflow through `mappings.truncated`. Computed expressions and ambiguous projections are omitted. Check intervening statements for reassignments before inferring data flow.

For specific DyncUI columns, call `inspect_lowcode_page` with `"fields": ["amount", "quantity"]`. The default `detailLevel="auto"` returns their bindings, related scripts and coverage, omitting raw layout JSON and unrelated evidence. Explicit `focused` requires DyncUI and field names. Use `full` to keep other page evidence. Supplying `fields` still filters the bindings in full mode. Omit `fields` for all available bindings. Auto mode leaves DEP pages and reference searches unchanged.

Supply 1–32 exact, case-sensitive names. Each JSON document is filtered before the 100-binding limit. Narrow the field list for `bindings_clipped`. Check `coverage[].bindingStatus` for both the page and individual controls, along with script truncation and duplicate names. Unique `control_name` references identify separate column editors. The response filter leaves source limits and permissions intact. Static bindings cannot establish runtime editability. Page scripts are never executed.

## Permissions and transactions

The v4 JSON format uses **`configVersion: 1`**. Unlisted databases are unavailable. A listed database with `{}` uses `readonly`. Built-in profiles are reserved. Use the exact uppercase strings below in a custom profile's `permissions` array under `profiles`. Tags, descriptions and driver `applicationIntent` have no authorization effect. SQL Server checks the actual login independently.

| Built-in profile | Direct operations |
| --- | --- |
| `metadata-only` | `VIEW DEFINITION` |
| `readonly` | `SELECT`, `VIEW DEFINITION`, `SHOWPLAN` |
| `module-deploy` | Read permissions plus `PROCEDURE`, `FUNCTION`, `VIEW`, `TYPE` (table types) |
| `guarded-deploy` | Module deployment plus `TRIGGER`, `CREATE TABLE`, `ALTER TABLE`, `MANAGE INDEX` (create/alter), `DROP INDEX` |
| `data-test` | Read permissions plus `INSERT`, `UPDATE`, `DELETE` |

No built-in profile grants `EXECUTE`. To allow procedure calls, add `EXECUTE` to a custom profile and list individual procedures such as `dbo.SampleProcedure` in `allowedProcedures` or entire schemas in `procedureSchemas`. Prefer named procedures. Deployment uses `allowedSchemas` (default `dbo`). Restrict actual SQL grants to the necessary objects and operations.

**Cross-database reads** are opt-in. In guarded SQL use `schema.object` by default. A three-part reference requires `allowCrossDatabase` on the starting profile and a database listed with `SELECT` on that same connection. Four-part references are rejected. `OPENQUERY` has a separate `linkedReadServers` allow-list. SQL text cannot select another MCP connection. Direct writes, procedure calls and deployment stay on the explicitly selected database.

Use the exact case of database and linked server names. Each approved `OPENQUERY` source accepts a single read-only query. Remote database access depends on the linked login mapping. For ambiguous XML column methods use `(t.doc).value(...)` or an explicit XML cast.

**Set the mode explicitly.** Only use the following tools on approved targets. All three require authorization even in preview or rollback mode. Transaction checks use `CURRENT_TRANSACTION_ID()` on SQL Server 2016 or later.

| Tool | Default behavior | Scope |
| --- | --- | --- |
| `execute_dml` | `dryRun: true` executes and rolls back. Set to `false` to commit. | One batch without `GO`. Each operation needs its permission. By default `requireWhere` requires a column filter for UPDATE and DELETE. `maxAffectedRows` defaults to 1,000 direct changes across the batch. |
| `execute_procedure` | `rollbackOnly: true` calls the procedure and requests rollback. Set to `false` to commit. | A local `schema.procedure` with named inputs. Procedure effects fall outside the direct DML cap. |
| `deploy_tsql_script` | **Preview by default.** Set `dryRun: false` explicitly to apply changes. Keep `dryRun: true` to inspect the target without executing DDL or writing backups. | Provide exactly one of `script` or `filePath`. Execution captures available before-images and runs the `GO` batches in one transaction. |

Deployment rejects standalone module/type drops, `DROP TABLE`, `TRUNCATE TABLE`, `DROP COLUMN`, top-level data changes and arbitrary `EXEC`. Review even paired replacements and permitted column, constraint, trigger and index changes. Procedures, triggers and ownership chains can cause indirect writes. Rollback cannot recall external messages, restore allocated identity values or undo work already committed by a procedure. See [Security](SECURITY.md) before enabling writes.

**Avoid automatic retries.** For `TRANSACTION_OUTCOME_UNKNOWN`, check database state and external effects first. If deployment returns `transactionCommitted: true` with a post-commit warning, the change was committed. Run the verification separately.

For data changes supply either `sql` or an absolute `sqlFile` ending in .sql. Target a local user table in the selected database. Call procedures with a schema-qualified name and named parameters. Check indirect effects in an isolated environment before committing changes.

Use explicit `schema.object` targets in deployments. Enabling or disabling a trigger via ALTER TABLE needs both permissions. Index replacement and disabling require both index grants. For bidirectional dependencies the default uses catalog edges, with `includeTextMatches: true` available for source scanning. Use `menu:<code, route or name>` or a returned `pageRef` for page inspection. Compare the first eight characters of the active `revision` in `list_connections` with the saved revision in the management UI.

## Migrate from v3

1. Keep the old executable, configuration, credential references and client launch settings for rollback. Create a separate v4 directory. Start from the v4 sample or `manage`. v4 rejects the old configuration format and the `--read-only-config` flag.
2. Assign a separate connection ID to each server or role. Replace prefixed routes such as `replica:SampleDb` with a connection ID and the physical `SampleDb`. Rebuild each `databases` list explicitly. Begin read-only and compare each profile with the old permissions before enabling changes.
3. Re-enter credentials or run `dotnet sqlserver_mcp.dll cred set lab-reader --import SampleLegacyTarget --config local.json` in an interactive terminal. This copies one local system credential once and leaves the source intact.
4. Refresh discovery, update callers and split metadata batches by target. Verify denied operations as well as allowed ones in isolation. Test the OS credential store, SQL Server and the actual MCP client or gateway separately before switching. To roll back the client, restore its previous launch settings. Database changes require their own recovery plan.

Use the current `tools/list` schemas when updating v3 clients. Common top-level tool changes include the following.

| v3 tool | v4 call |
| --- | --- |
| `find_column`, `resolve_object` | `find_objects` with `column` or `resolve` |
| `get_indexes`, `get_constraints`, `get_foreign_keys` | `describe_table` with `includeIndexes`, `includeConstraints` or `includeForeignKeys` |
| `get_callers`, `get_callees`, `get_dependency_graph` | `get_dependencies` with `direction` set to `callers`, `callees` or `both`. Set `maxDepth` for a graph. |
| `analyze_module_temp_tables` | `get_module_definition` with `analyzeTempTables: true` |
| `validate_tsql_script`, `validate_tsql_file`, `validate_deployment` | `validate_tsql` with `script` or `filePath`. For a target check use `filePath` and `targetCheck: true`. |
| `explain_query_plan_summary` | `explain_query_plan` returns a summary by default. Use `includeXml: true` for XML. |
