# Workflow and compatibility guide (2.6.0)

## Historical performance (Query Store)

Use `get_query_store_summary` with one exact object and an explicit offset-bearing time window:

```json
{"schema":"dbo","name":"SampleProcedure","since":"2026-10-10T08:00:00+08:00","until":"2026-10-10T09:00:00+08:00","limit":10,"sortBy":"total_duration"}
```

The default window is 24 hours; the maximum is 31 days. Results contain at most 50 groups (also capped by `limits.maxRows`). `hasMore` indicates a bounded top list, not a paging cursor. Use a narrower window or a different ranking when needed. Every item includes a callable `nextRequest` for `get_query_store_plan`; plan IDs are strings.

Runtime averages are weighted by execution counts. Metrics stay separated by query, plan and execution type; counts represent statements, not procedure calls. Intersecting aggregate intervals can contain executions outside the requested window. SQL duration/CPU units are converted to milliseconds, memory pages to MB; logical reads remain 8-KB pages. Dynamic SQL and nested modules may have other object IDs. Empty history does not establish inactivity. See Microsoft's [runtime statistics contract](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-query-store-runtime-stats-transact-sql).

The result includes Query Store state and interval length. SQL Server 2016–2019 requires database state permission; SQL Server 2022+ accepts database performance-state permission. Denials return `QUERY_STORE_PERMISSION_REQUIRED`; the tool never enables Query Store, grants permissions, forces plans, flushes data or changes timeouts. See [Query Store options and permissions](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-database-query-store-options-transact-sql).

`get_query_store_plan` requires the object and one plan ID. It caps XML at 2 MiB (or the smaller configured result cap), parses locally and returns a compact summary; `includeXml=true` includes raw XML only within the final response budget. This is a stored compiled plan, not a live/actual execution plan. No SQL Server XML conversion or XQuery is used. See [stored plan metadata](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-query-store-plan-transact-sql).

## Comparing two deployed definitions

```json
{"schema":"dbo","name":"SampleProcedure","otherSchema":"dbo","otherName":"SampleProcedureV2","ignoreDeclaredName":true,"diffMode":"compact"}
```

Call `compare_modules` to avoid local file round-trips. When `allowedDatabases` is configured, pass `database` / `otherDatabase` (or three-part names) to compare modules across databases on the same instance. Name normalization replaces only the parsed declaration, never body references, string literals or comments. Match flags and original-source diffs are separate: a name-only difference may still appear in the diff. Token comparison follows existing case-normalization rules; it is not proof of runtime equivalence, especially on case-sensitive databases. Reads are sequential, not an atomic snapshot. Encrypted/unavailable definitions retain the existing conservative errors. No comparison writes to SQL Server or a local file.

## Multi-database routing and optional guarded DDL deployment

- Configure `allowedDatabases` to route a single MCP instance across multiple non-system databases on the same SQL Server instance via optional `database` arguments or three-part `database.schema.object` names. One Credential Manager read is reused across allowed databases, while module snapshots, dependency caches, and pagination/LOB cursors remain isolated per database.
- `deploy_tsql_script` is **disabled by default** (`deployment.allowModuleDeployment = false`, `writableDatabases = []`) and is never registered in MCP `tools/list` on read-only instances.
- When explicitly enabled for non-production databases, `DdlDeploymentSqlGuard` allows only whitelisted programmable modules, user-defined table types (with paired metadata-guarded `DROP`), and optional non-destructive additive schema DDL inside `deployment.allowedSchemas`. Destructive DDL (`DROP TABLE`, `TRUNCATE TABLE`, `DROP COLUMN`), top-level business DML, dynamic SQL, arbitrary `EXEC`, `USE`, permission statements, and cross-database DDL are rejected. All `GO` batches execute inside one transaction with automatic pre-deployment backup snapshots and auto-detected file encodings (`UTF-8 BOM`, `UTF-8`, `GB18030`, `UTF-16 BOM`).

## Result compatibility and diagnostics

- Tool responses default to `response.format = "content_json"` (complete compact JSON inside a single `content` text block without duplicate `structuredContent`), configurable to `"structured_only"` or `"dual"`. Response size budgets account for wire-escaped JSON bytes.
- SQL `bigint` values beyond ±9007199254740991 serialize as decimal strings, preserving identity in JavaScript clients. Smaller integers remain JSON numbers; decimal output is unchanged. Send large ID inputs as strings to avoid rounding before the MCP receives them.
- Query/batch `columns[].name` remains the original SQL label. Use `columns[].key` to read each row and zero-based `ordinal` for column order. Distinct nonempty names keep their keys; duplicate/unnamed columns receive collision-free keys.
- `run_readonly_query.truncated` covers row **or text** truncation. `hasMore` and `nextCursor` refer only to row paging. Use `read_lob` (including optional zero-based `offset`) for complete long values or bounded full-text search. UTF-16 truncation never splits a valid surrogate pair.
- SQL error 207 scopes column suggestions strictly to the tables referenced by the failed query (including cross-database three-part names allowed by policy), deduplicates multiple invalid columns, and inlines real column lists for compact tables (≤60 columns per table, ≤120 total) while directing wider tables to `describe_table`.
- SQL errors 206/241/242/245/529/8114/8115 (`SQL_TYPE_CONVERSION_ERROR`), 468/4191 (`SQL_COLLATION_CONFLICT`), 557 (`SQL_FUNCTION_EXECUTION_RESTRICTED`), 7300–7399 (`SQL_LINKED_SERVER_ERROR`), 13609 (`SQL_INVALID_JSON`), and `SQL_CONNECTION_FAILED` receive structured error codes and targeted recovery guidance.

## 中文速查

- 历史性能先用 `get_query_store_summary`，再按需 `get_query_store_plan`；不能据此判断实时阻塞。传入带 `Z` 或 `+08:00` 的时间，避免本地时区歧义。无数据、权限不足、超时分别处理。
- 两个已部署模块用 `compare_modules`（配置 `allowedDatabases` 后支持同实例跨库比较）；本地文件仍用 `compare_module_to_file`，批量核验仍用 `compare_modules_to_files` / `verify_deployment_set`。
- 受控部署工具 `deploy_tsql_script` 默认完全不注册；仅在测试/开发实例显式开启 `deployment.allowModuleDeployment` 与白名单 `writableDatabases` 时开放，并在单事务内执行及自动落盘部署前备份。
- 长整数可能为字符串；重复列通过 `columns[].key` 取值。`truncated=true` 不一定有下一页，长文本改用 `read_lob`（支持 `offset` 随机跳读）。
- SQL Server 2016–2019、Query Store 关闭/权限拒绝和超大计划等场景请结合目标实例实际权限与配置验收；测试环境通过不代表生产性能已改善。
