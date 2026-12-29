# Changelog

All notable changes to this project are documented here.

## 4.0.0 - Unreleased

- Bind every SQL session to one compiled target. Keep metadata suggestions on that target and identify the bound database when an object qualifier disagrees.
- Compare differently cased schema and module names independently, including on the same connection and database.
- Clear the local management URL fragment before loading native JavaScript modules. Limit module requests separately so page refreshes preserve the existing API budget.
- Bind all 35 tools through a single catalog. Invalidate in-flight metadata refreshes when their target is cleared. A batch now checks the size of the complete response and suggests how to split it when the result exceeds the configured limit.
- Check the local file target in batch comparisons and deployment reviews. Compare the same text used for validation. Preserve specific SQL errors when an identifier contains the word SHOWPLAN.
- Require one explicit absolute path in `compare_local_to_db`. Use `filePath` to compare a module or table. Use `root` for module candidates only, then verify the path and call again. The server no longer searches its working directory, chooses the top-ranked file or advertises a global exclusion list in health diagnostics. Supply project filters per discovery request.
- Route discovery, credential refresh, connection tests, offline report replacement and both comparison tools through request-scoped bindings. Keep the existing tool names and permissions.

- Use a 60-second SQL command timeout and allow up to 300 seconds per supported read or plan request by default. Expose the active timeout settings in `list_connections.limits`. Explicit limits still apply.
- Check configuration and vault revisions in local management. Reject stale credential changes and connection tests, preserve draft bindings through failed refreshes and show shared credential references before saving.
- Show the full procedure and deployment scope when permissions activate a preset. Keep keyboard focus on the selected database and reuse connection checks across its database list.

- Keep `SQL_CONNECTION_FAILED` and report the driver error number and connection failure reason. Distinguish rejected logins, database access, network, TLS and connection timeouts in MCP and local connection tests.

- Focus DyncUI inspections on requested fields and their associated scripts. Use `detailLevel="full"` to retain other page evidence when passing `fields`.

- Combine object overviews, direct catalog dependencies and source excerpts in one metadata batch. Share a module read across selections within the same request.
- Show static object names and line numbers in module outlines. Report dynamic SQL, parse failures and clipped searches. Return bounded context for multiple procedure calls on the same long line.

- Guide tool selection for known pages, procedures and data queries. Include optional DEP field links, button names and modification times. Omit null analysis fields on individual low-code evidence rows.
- Accept `array` for compact rows and `detailed` for full static validation. Invalid object type filters now return an error. Add actionable SQL Server diagnostics for 8120, 8127 and 451.
- Show direct cursor, table variable and procedure argument mappings with original positions and line numbers in DEP approval events.
- Resolve DEP menu parameters from separate tables and recognize DyncUI routes with instance suffixes. Follow same-menu approval links and parse platform parameter slots in a non-executed copy. Support field-focused binding inspection on large dynamic pages.
- On an uncertain data or procedure transaction, retire its write pool before closing the connection so that a replacement transaction cannot sit idle holding locks. The result remains non-retryable.
- Keep available object metadata when SQL Server denies optional storage statistics or dependencies. Inspect `incomplete` and `unavailableSections` to distinguish missing permissions from empty results.
- Recognize mixed-case `sysname` in guarded diagnostics and suggest a qualified XML column expression when syntax is ambiguous. Reject empty name segments in `sp_refreshview` targets and point Query Store errors to the current object lookup tool.
- Incorporate the dependency updates from #18–#22 on .NET 10. Upgrade SqlClient to 8.0.0, ScriptDom to 180.154.0, Hosting and Serilog.Extensions.Hosting to 11.0.1, Serilog to 4.4.2 and the coverage collector to 10.1.1. Pin Microsoft.Bcl.Cryptography to 10.0.16 for GHSA-jhxf-6qff-p2jg.

- Deployment now previews by default. Explicitly set `dryRun: false` to apply an authorized change. DML and procedure rollback modes run real statements and can have external effects.

- Target .NET 10 on Windows and macOS. Build and run from source using the [v4 guide](README.md) and [synthetic configuration](docs/examples/v4.sample.json).
- **Breaking change.** Use one JSON file with `configVersion: 1` and named peer connections. Replace repeated `--read-only-config` flags and prefixed database routes with explicit `connection` and `database` arguments. Supply both target pairs for `compare_modules` and split metadata batches by target.
- Add offline `list_connections`, per-database profiles for 16 operations, optional low-code and FastReport groups, and separate checks for cross-database reads and deployment statements.
- Add guarded `execute_dml` and `execute_procedure`. Both execute and request rollback by default. Unconfirmed transaction outcomes are marked non-retryable. A failed inspection after a confirmed deployment reports the commit and a warning.
- Add local `manage` and `cred` commands, an encrypted credential vault and one-time import from the local system store. Policy and credential changes can take effect on the next call. Changes to connection IDs, tool groups or logging require a restart and client tool refresh.
- Check nested SQL sources, deployment sub-operations and catalog access. Validate each linked read against its own remote context. Reject conflicting batch arguments before opening a connection.
- Keep in-flight calls on their configuration snapshot. Detect equal-size vault changes and report pending restarts through `list_connections`. Preserve response formats on early errors.
- Restore outgoing table dependencies, retain targets in follow-up requests and flag incomplete low-code results. Build self-contained Windows x64 and macOS ARM64 packages after both platform test jobs.

## 3.1.0 - Unreleased

- Added optional `routePrefix` for same-name catalogs on read-only servers. Explicit prefixed routes work with `database` and `otherDatabase`. Responses identify both physical catalog and route. Query and LOB pagination cannot cross routes.

## 3.0.0 - Unreleased

- Added repeatable `--read-only-config` and explicit database routing across servers. One endpoint exposes the same 47 read-only tools and an optional primary-only deployment tool. Duplicate database names and writable secondary configs block startup.
- Added cross-server `compare_modules` using `otherDatabase`, with source server and database on both sides. Scoped credentials, metadata, database context and pool reloads to the chosen backend.
- Changed `connectionContext.readOnly` to describe operation policy. The separate `applicationIntent` field reports driver intent.

## 2.7.0 - 2026-12-21

- Streamlined agent-driven SQL tuning across `run_readonly_query`, `run_readonly_batch`, `describe_query_result`, `explain_query_plan`, and `explain_query_plan_summary`. Each accepts either inline `sql` or an absolute local `sqlFile` path (up to 4 MiB). Tool guidance and concise server instructions recommend `sqlFile` with small in-place edits for SQL over about 60 lines or 3 KB and for repeated runs. Successful inline executions above 4000 characters still run and include a short `advice` field.
- Extended `templateValues` to all five SQL execution and plan tools. Existing numeric placeholders (`0` or `{0}`) keep textual replacement semantics. Case-sensitive `:Name` keys matching `:[A-Za-z_][A-Za-z0-9_]*` are replaced through a ScriptDom lexical scan that skips strings, quoted or bracketed identifiers, comments, and `::`, and matches whole tokens only. Expanded SQL remains subject to `ReadonlySqlGuard`.
- Added per-call `sessionContext` to all five tools. Up to 20 nonblank keys (128 characters each) accept `null`, boolean, finite numeric, or string values up to 4000 characters. The server uses parameterized `sys.sp_set_session_context` calls inside a transaction, before query execution or `SET SHOWPLAN_XML ON`, rolls back, then resets every key before returning the connection. Cleanup failure clears the affected connection pool. User SQL still cannot execute procedures.
- Added bounded `timeoutSeconds` (capped by `limits.maxCommandTimeoutSeconds`, default `60`), `includeColumnTypes`, and `rowFormat=compact` to supported query and plan tools. Compact results use ordinal column arrays. Column metadata reflects SQL Server facets, including `maxLengthCharacters`, and omits SqlClient's 255 precision/scale sentinels.
- Expanded `run_readonly_batch` to traverse and validate both branches of `IF`/`ELSE` and `BEGIN`/`END`, allow safe session `SET` options and `DROP TABLE #temp`, and permit `TRUNCATE TABLE` only for unqualified local `#temp` tables with exactly one leading `#`. Permanent tables, global `##temp` tables, and qualified temporary-table targets remain rejected. The MCP-owned transaction is always rolled back.
- Expanded Query Store tools. `get_query_store_summary` can rank database-wide or object-scoped statement/plan groups, includes ad-hoc queries by default, filters execution types, bounds snippets, uses version-aware metrics on SQL Server 2016 and 2017+, and optionally returns the top 15 wait categories. `get_query_store_plan` reads a bounded plan by `planId` and checks object ownership only when an object is supplied.
- Expanded metadata discovery with `describe_table(mode=compact)`, case-insensitive `columnPattern` filters, and trigger metadata and events. `find_objects` can filter by `modifiedSince`, sort by relevance, modification date, or name, and include triggers while binding cursors to every effective filter. `get_module_definition(outline=true)` returns bounded static references, declared parameters, temp tables, table variables, CTEs, procedure calls, and section line numbers without sending the full body.
- Strengthened configuration patch verification and static T-SQL validation. `verify_config_patch_file` performs bounded constant folding for supported string expressions and requires verification of every referenced text column on the same table before a metadata-only shortcut is allowed. Static validation isolates module parameters and batch-local variables, keeps session temp tables across `GO`, reports duplicate declarations and duplicate table elements, and validates each module target independently.
- Improved SQL diagnostics. SQL error 207 suggestions prefer the statement covering the reported line across batches and nested branches while excluding CTE aliases. Added targeted classification and recovery guidance for SQL errors 8180, 209, 130, 144, 8124, 8711, 9829, 1205, 297, and 8189.
- Updated README documentation in English and Simplified Chinese with the 2.7 SQL tuning workflow, new configuration defaults, Query Store behavior, metadata discovery options, and validation changes.

## 2.6.0 - 2026-12-05

- Added configurable `response.format` (`content_json` [default], `structured_only`, `dual`) with wire-escaped UTF-8 byte-budget accounting; deduplicated `get_module_definition` range-only `slices[]`/`lines` and enforced `limits.maxResultMb`; and deduplicated `run_readonly_query`/`run_readonly_batch` result sets and `resultInfo.sections` while preserving top-level `truncation` metadata.
- Added single-instance multi-database routing via `allowedDatabases`, optional per-call `database` (and `otherDatabase` on `compare_modules`), and three-part `database.schema.object` qualification across metadata, validation, batch, and comparison tools. `SqlConnectionFactory` reuses one Credential Manager read across allowed databases, while module/dependency snapshots and pagination/LOB cursors are isolated per target database.
- Added optional guarded DDL deployment tool `deploy_tsql_script` (disabled by default with zero protocol registration on read-only instances). When explicitly enabled for whitelisted `deployment.writableDatabases` and `allowedSchemas`, `DdlDeploymentSqlGuard` permits programmable modules, user-defined table types with paired metadata-guarded drops, top-level `SET ANSI_NULLS ON` / `QUOTED_IDENTIFIER ON` / `NOCOUNT ON`, and optional non-destructive additive schema DDL, executing all `GO` batches atomically in one transaction with automatic pre-deployment backup snapshots and `SqlFileTextDecoder` auto-detection (`UTF-8 BOM`, `UTF-8`, `GB18030`, `UTF-16 BOM`).
- Added bounded `get_query_store_summary` and `get_query_store_plan` for object-level Query Store history and local compiled-plan XML analysis, plus `compare_modules` for comparing two deployed definitions directly without temporary files.
- Defaulted `schema = "dbo"` across 15 object tools and `DeploymentModuleInput`/`DeploymentTableInput`, with recursive `AddCallToolFilter` argument validation, optional-`null` stripping, and structured exception metadata forwarding.
- Widened `run_readonly_batch` to 150 statements with `#temp` `CREATE INDEX`, `DECLARE @t TABLE`, and single-layer `#temp`/`@t` CTE `UPDATE`/`DELETE`; hardened `ReadonlySqlGuard` against four-part linked-server references and unauthorized cross-database scalar UDF calls while clarifying dynamic-database qualifier hints.
- Added random-access `offset` to `read_lob` and startup-pinned `mcpInformationalVersion` / `mcpAssemblySha256` build fingerprints to `health_check`.
- Preserved SQL `bigint` values outside JavaScript's safe integer range as decimal strings, preserved duplicate/unnamed query columns with unique `columns[].key` and zero-based `ordinal`, aligned query truncation with text truncation and surrogate-pair safety, scoped SQL error 207 column suggestions strictly to referenced tables (including allowed cross-database three-part names) with inline column lists for compact tables, and added structured classification/guidance for SQL errors 206/241/242/245/529/8114/8115, 468/4191, 557, 7300–7399, 13609, and `SQL_CONNECTION_FAILED`.

## 2.5.1 - 2026-09-27

- Disabled unused default Host file configuration providers and pinned the content root to the executable directory. Starting an MCP instance from a user home directory no longer activates recursive configuration watching that can interfere with Windows atomic file replacement in other applications. SQL options still load once from `--config`; restart the MCP after changing them. Environment and command-line host configuration remain available, but cannot re-enable the omitted file providers.

## 2.5.0 - 2026-09-22

- Search uses a bounded rolling window during the hash scan, without full-text capture. Serialized snippet budgets preserve exact counts; the complete LOB response enforces maxResultMb. Literal whitespace, non-overlapping counts, null results and cursor behavior are documented and covered by regression tests.

- Made `describe_table(columns=[...])` tolerant of mixed valid and stale/guessed names. It now returns every matched column plus a structured `columnSelection` summary with requested, matched, and missing names instead of failing the entire call on the first missing column.
- Added bounded full-value text search to `read_lob` through `searchTerms`, `searchContextCharacters`, and `maxMatchesPerTerm`. One sequential scan still computes the complete hashes and cursor identity, while exact total match counts and bounded case-insensitive context snippets avoid repeated manual chunk reads of large JSON/XML/configuration LOBs. Binary LOB search remains rejected.
- Refined tool descriptions so multi-file validation/comparison routes to `compare_modules_to_files` or `verify_deployment_set`, and uncertain module names route through `find_objects` before `get_module_definition`.

## 2.4.1 - 2026-09-11

- Allowed one-level `OPENQUERY` table sources in single guarded `SELECT`/`WITH` queries and estimated-plan requests. The pass-through text must be a string literal that independently parses as one query under the same read-only, cross-database, DMV, and side-effect restrictions; nested external sources remain blocked. `OPENROWSET`, `OPENDATASOURCE`, and `OPENQUERY` inside controlled multi-statement batches remain rejected.

## 2.4.0 - 2026-08-30

- Expanded `run_readonly_batch` through ScriptDom-only proof rules to allow `SET @local`, direct local `#temp` `UPDATE`/`DELETE`, and multiple SELECT result sets while continuing to reject permanent writes, global `##temp` objects, uncertain aliases, dynamic SQL, procedure execution, explicit transactions, unsupported DDL, external sources, cross-database access, and sequence advancement. Every accepted batch still runs inside an MCP-owned transaction that is always rolled back.
- Added `read_lob` for exactly-one-row/one-column text and binary LOB reads. A single sequential scan incrementally hashes and measures the complete byte-bounded value while retaining only the requested chunk (unless bounded report inspection is explicit). Text keeps a cross-system UTF-8 content hash while resumption cursors separately bind the exact UTF-16LE code-unit identity; binary identity uses raw bytes. Cursors also bind SQL/parameters, kind, and lengths, and fail with `LOB_CURSOR_EXPIRED` instead of mixing changed source versions, including malformed UTF-16 sequences that share a replacement-fallback UTF-8 hash.
- Added offline `inspect_report_payload` and `compare_report_payloads` with SHA-256, Base64/GZip integrity, UTF-8 BOM, XML declaration, exact CRLF/LF/CR counts, Base64 canonical/whitespace properties, root, optional unique-node, and compressed/decompressed byte-diff metadata. Optional raw-fragment inputs prove an exact single byte replacement; these tools never reserialize XML and explicitly do not claim FastReport loading or rendering validation.
- Added offline `replace_report_payload_fragment` to build the candidate through one unique direct replacement in the original decompressed bytes, then emit a new canonical Base64/GZip value, all layer hashes, invariants, exact proof, output-policy metadata, and guarded-patch payload arguments. An optional complete `patchTarget` makes the returned `nextRequest.arguments` directly callable as `generate_guarded_report_patch`; otherwise the response explicitly lists missing target fields. It never connects to SQL Server or reserializes XML, and distinguishes decompressed-byte preservation from non-guaranteed compressed-stream/GZip-header preservation.
- Added `generate_guarded_report_patch`, which only returns SQL text and never opens a database connection. Generation requires an exact single raw-byte replacement proof plus preserved invariants and produces an embedded preimage and hash/structure guards. `@Apply=0` is a read-only preflight that returns before transactions, `UPDLOCK`/`HOLDLOCK`, or `UPDATE`; only `@Apply=1` locks, revalidates, updates, verifies, and commits. No writable MCP tool was introduced.
- Added structured read-only Guard rejection details and common password/token redaction for returned and logged errors. Added bounded `limits.maxLobMb` and `limits.maxLobChunkSize` defaults.

## 2.3.0 - 2026-08-23

- Split `health_check` server-level DMV diagnostics into SQL Server effective permissions, MCP policy, effective access, and explicit blocker codes; added `mcpServerVersion`, `sqlServerProductVersion`, `sqlServerProductLevel`, and `sqlServerEdition` while retaining `serverVersion` as a documented compatibility alias. Permission guidance now separates explanations from never-executed administrator SQL, safely escapes identifiers, and uses database users for database grants and logins for server grants.
- Classified SQL Server error 300 as `SQL_SERVER_PERMISSION_REQUIRED`, with guidance that this is the SQL Server permission layer's final blocker even when the MCP policy permits the query.
- Made `validate_tsql_script` and `validate_tsql_file` summary-first through `detailLevel=summary|full`; static validity is exposed as `staticValidationPassed`. Their existing `readyToDeploy` field, and the one on `compare_modules_to_files`, remains a deprecated legacy alias of that static result, while the new conservative `deploymentReady` field remains false for an existing un-compared or drifted target.
- Added read-only `validate_deployment` to combine local file validation, target module comparison, drift detection, and deployment risk without executing the script or writing to SQL Server. Recognized metadata-permission failures now preserve static validation and return a conservative structured `targetComparison=inconclusive`; cancellation, connectivity, and unknown errors still propagate normally.
- Disambiguated `OBJECT_DEFINITION=NULL` by also checking effective object-level `VIEW DEFINITION` and `IsEncrypted`: confirmed permission failures still receive database-user grant guidance, while encrypted or otherwise unavailable definitions return `MODULE_DEFINITION_NOT_AVAILABLE` without an incorrect `requiredPermission` and direct deployment validation to controlled source or approved artifacts.
- Made module comparison report total, returned, and omitted hunk counts plus target/local affected identifiers and a high-severity production-regression risk even when compact diff line text is truncated.
- Added ScriptDom transaction-safety diagnostics for DROP/DML/SELECT INTO/CREATE TABLE/EXECUTE operations in CATCH before `IF XACT_STATE() = -1 THROW;` or when that guard is missing entirely, where SQL error 3930 could hide the original exception; nested CATCH blocks are assessed independently.

## 2.2.2 - 2026-08-13

- Bound complete CTE, derived-table, and APPLY projections, including repeated CTE names scoped to their nearest definition; genuinely unresolved derived references are collapsed into one non-blocking `analysis_inconclusive` warning with counts and the first location.
- Changed table comparison token budgeting to retain as many leading difference entries as fit, prioritize differences over full local/target models, and report the remaining `omittedDifferenceCount` precisely.

## 2.2.1 - 2026-08-10

- Normalized table expressions through ScriptDom so comments, redundant parentheses, quoted identifiers, numeric formats, reordered Boolean terms, and SQL Server's `IN`-to-`OR` check-constraint expansion compare semantically.
- Fixed `DELETE alias FROM schema.table alias` validation so the modification target alias is not reported as a missing `schema.alias` object.
- Made any locally inconclusive deployment item keep the aggregate state `inconclusive`; missing local files now use `local_missing`/`LOCAL_MISSING` instead of `CONFIG_INVALID` or a false `not_deployed` conclusion.
- Made `compare_table_to_file` summary-first and bounded with `includeDetails`, `fields`, and `maxTotalTokens`; optional `includeDescriptions` compares table and column `MS_Description` values.

## 2.2.0 - 2026-08-10

- Added `verify_deployment_set` to verify table scripts, SQL module files, and allow-listed UI/configuration patch files in one call with `deployed`, `not_deployed`, `partially_deployed`, `definition_mismatch`, and `inconclusive` states; differences-only output is the default.
- Added `compare_table_to_file`, which parses effective `CREATE TABLE`/`ALTER TABLE`/index structure and compares columns, indexes, key/default/check constraints, and outgoing foreign keys without executing the file.
- Added `verify_config_patch_file` for parameterized read-only verification of allow-listed literal and `REPLACE(column, old, new)` configuration UPDATE patches.
- Made `compare_modules_to_files` summary-first and bounded through `onlyMismatches`, `includeDiff`, `maxTotalTokens`, and `fields`; deployment equivalence and static validation are now separate states.
- Classified caller-provided temporary tables as non-blocking `external_temp_table_contract` references with explicit warnings.
- Forwarded operation-specific parameters through `batch_metadata`, including full `describe_table` presets/include overrides and definition/compare controls.

## 2.1.0 - 2026-07-30

- Made `maxLengthCharacters` null for numeric, binary, date/time, GUID, and other non-character types while preserving `maxLengthBytes`.
- Added explicit `slices[]` to `get_module_definition`; discontinuous keyword windows now include omitted-line separators instead of silently concatenating unrelated code.
- Refined implicit-conversion plan risk: only column-side conversions or `PlanAffectingConvert` signals are high risk, while constant-side conversions that retain an index seek are informational.
- Added an in-memory SQL module catalog keyed by `object_id + modify_date`, cached line offsets, and cached confirmed dependency edges for hot `find_usage` and caller analysis.
- Changed `get_callers` and `get_callees` to use object-targeted dependency queries when no fresh dependency snapshot exists; `reload_connection` now also clears metadata caches.

## 2.0.1 - 2026-07-30

- Fixed static T-SQL validation alias binding by resolving table sources within nested query, subquery, APPLY, and update scopes instead of using one global alias dictionary.
- Added `DECLARE @table TABLE (...)` symbol and column support; named EXEC argument labels and update target aliases are no longer reported as undeclared variables or missing objects.
- Downgraded derived/CTE row sources that cannot be bound uniquely to non-blocking `analysis_inconclusive` warnings instead of false `unresolved_column` errors.
- Fixed module comparison normalization when deployment comments precede `CREATE OR ALTER`; preamble, `GO`, CREATE/ALTER form, and CREATE keyword whitespace are normalized before body and semantic hashes.

## 2.0.0 - 2026-07-30

- Replaced JSON-in-text tool payloads with native MCP `structuredContent`, short compatibility text, MCP error signaling, and a uniform connection context.
- Fixed `find_usage` underscore wildcard false positives by using literal search plus identifier-boundary analysis; added ranked match kinds, source locations, context, confidence, regex mode, and stable cursors.
- Added no-execute/no-write `validate_tsql_script` and `validate_tsql_file` checks for syntax, variables, INSERT shapes, temp tables, object/column/type resolution, wrapper status, and dynamic SQL.
- Added `get_callers`, `get_callees`, and `get_dependency_graph`, including confirmed dependency edges, static call locations, dynamic-SQL warnings, and caller transaction signals.
- Added actionable SQL error codes/numbers/lines/suggestions for invalid objects, columns, types, parameters, and syntax.
- Added three-level module comparison (`exactMatch`, `bodyMatch`, `semanticMatch`) and `exact_match` / `wrapper_only` / `format_only` / `comment_only` / `body_changed` classifications.
- Added stable cursor metadata and executable `nextRequest` payloads to bounded searches and read-only query paging.
- Added compact `describe_table` presets, multi-keyword definition slicing controls, summary-first SHOWPLAN output, and `resolve_object`.
- Added ordered `compare_modules_to_files` deployment checks, including `target_missing` local-script validation.
- Added `profile_column`, configured page/field consumer tools, rollback-only `run_readonly_batch`, parallel `batch_metadata`, and explicit byte/character length fields.

## 1.15.1 - 2026-06-30

- Added top-level `serverVersion` to `health_check` so operators can confirm the published service version without a separate `initialize` probe.

## 1.15.0 - 2026-06-29

- Added `changedLineSummary` to module/file comparison results so callers do not need to parse summary text for changed and returned line counts.
- Added first-body-difference next actions that point directly to the database and local file lines to inspect.
- Added `compare.repoExcludePatterns` config defaults, merged with per-call `excludePatterns`, for routinely ignoring historical or backup SQL folders during repository module discovery.

## 1.14.0 - 2026-06-29

- Added `firstBodyDifference` to module/file comparison results, mapping the first SQL-normalized body difference back to database and file line numbers.
- Included first body-difference location in compare summaries so callers can quickly jump past script wrapper noise to the real changed line.

## 1.13.0 - 2026-06-29

- Added readable comparison summaries, `differenceKind`, `ignoredWrapperDifferences`, and `diff.mode` to module/file comparison results.
- Added `diffMode`, `maxHunks`, and `maxDiffLinesPerSide` to `compare_module_to_file` and `compare_module_to_repo` so callers can choose summary, compact, or fuller diff output.
- Added `excludePatterns` and `suggestedPatterns` to repository module comparison discovery for easier narrowing when old or backup SQL files share the same object name.

## 1.12.0 - 2026-06-29

- Improved module/file diff output to resynchronize after matching lines, return multiple compact hunks, and cap hunk/line output with truncation metadata.
- Added SQL module script normalization hashes and `sqlNormalizedMatch` for common deployment-script noise such as `CREATE OR ALTER`, leading `SET ANSI_NULLS` / `SET QUOTED_IDENTIFIER`, and trailing `GO`.
- Added top-level `status` and `candidateCount` to `compare_module_to_repo` responses for faster reading.

## 1.11.0 - 2026-06-29

- Added `compare_module_to_repo` to auto-discover matching local repository `.sql` files and compare the best unambiguous candidate with a database module definition.
- Strengthened `compare_module_to_file`, `search_sql_modules`, and `get_module_definition` discoverability for local SQL file vs target database deployment checks.
- Added module compare next-action hints and candidate discovery metadata for ambiguous repository matches.

## 1.10.0 - 2026-06-29

- Added `search_config_text.usableOnly` for filtering to usable/enabled/active rows when a target table has a matching status column.
- Prioritized usable/enabled/active rows in `search_config_text` ordering while preserving disabled rows by default.
- Added per-result `usable` metadata and target `usableColumn` summaries when a status column is detected.

## 1.9.0 - 2026-06-29

- Enhanced `search_config_text` to search configured metadata columns such as key, name, and labels in addition to the text column, and to return match column, match kind, matched term, and 1-based match position.
- Made full `search_config_text` target metadata optional through `includeTargets=false` by default for shorter day-to-day responses.
- Added explicit `templateValues` support to `describe_query_result` for UI SQL placeholders such as `{0}`, with final SQL still validated by the read-only guard.

## 1.8.0 - 2026-06-29

- Added a unified `resultInfo` block to bounded or truncation-prone tool responses while preserving existing `count`, `limit`, `truncated`, and `hint` fields.
- Allowed the read-only metadata function `sys.dm_exec_describe_first_result_set` through the SQL guard without allowing broader server-level DMVs.

## 1.7.0 - 2026-06-29

- Enhanced `explain_query_plan` summaries with statement cards, memory grant aggregation, warning counters, spill/no-join/optimizer-early-abort risks, and large-memory-grant hints.

## 1.6.0 - 2026-06-29

- Enhanced `analyze_module_temp_tables` with statement-window analysis, multiline INSERT/SELECT INTO/UPDATE detection, extracted target/projection/update columns, and per-temp-table column flow summaries.

## 1.5.0 - 2026-06-29

- Enhanced `search_config_text` with locator labels, audit fields, configured/detected content kind, and richer target metadata.
- Added `health_check` validation for configured `textSearch.targets`, including table existence and missing configured columns.

## 1.4.0 - 2026-06-29

- Added structured `explain_query_plan` summaries for SHOWPLAN XML, including scan, lookup, sort, hash, parallelism, missing-index, implicit-conversion, warning, and expensive-operator signals.

## 1.3.0 - 2026-06-29

- Added `analyze_module_temp_tables` to statically inspect local temp table creation, writes, reads, joins, and CREATE TABLE column definitions inside SQL modules.

## 1.2.0 - 2026-06-28

- Added `compare_module_to_file` to compare a database module definition with a local file, returning hashes, modify times, match flags, and compact line diff context.

## 1.1.0 - 2026-06-28

- Added `describe_query_result` for guarded query result-shape inspection without executing the target query.
- Added configured `search_config_text` profiles for allow-listed application/configuration text columns.
- Added keyword and line-range slicing, line numbers, and definition hashes to `get_module_definition`.
- Added named parameters and richer truncation metadata to `run_readonly_query`.
- Added trigger metadata to `get_object_overview` and clearer routing hints in tool descriptions.

## 1.0.0 - 2026-06-13

- Initial public release.
- Added 16 fixed MCP tools for SQL Server discovery, metadata inspection, usage analysis, guarded read-only queries, and estimated plans.
- Added lazy Windows Credential Manager authentication and file-only application logging.
- Added ScriptDom validation for single-statement read-only SQL, including rejection of cross-database, server-level DMV, linked-server, and external rowset access.
