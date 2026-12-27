# Security policy

## Report a vulnerability privately

Use **Security → Report a vulnerability** in this repository on GitHub. Keep suspected vulnerabilities out of public issues and pull requests. Include the affected release or commit, OS, minimal synthetic configuration, sanitized tool arguments, expected and observed behavior, and likely impact. Identify whether a database or local file was touched. Never attach credentials, vaults, management URLs, internal identifiers, real SQL, query results, backups or raw logs.

## Trust boundaries in v4

Run the stdio process under a restricted local user and connect only trusted clients. Anyone able to call the endpoint can request operations across its configured targets. Anyone able to change its configuration can change the local policy. Enforce isolation with separate OS identities, database principals and SQL Server permissions wherever the trust levels differ.

- **Discovery and routing.** Tool groups control visibility. Each database has its own profile and enabled extensions. A target's tags, name and `applicationIntent` cannot constrain a login. Read-only intent can affect replica routing. Data operations and actual deployments open read-write connections. Verify where each route goes, including after failover.
- **Read access.** Grant access only to required data and definitions. Definitions, plans, Query Store text, diagnostics and error details can expose sensitive values. Estimated plans and Query Store tools require both `SELECT` and `SHOWPLAN` in the profile. SQL Server can require additional rights. Keep `allowDmvQueries` and `allowServerLevelDmv` off unless needed. Server-level dynamic management views can reveal activity outside the chosen database.
- **Cross-database access.** Guarded SQL rejects three-part object references by default, even if they repeat the current database. With `allowCrossDatabase`, the referenced database must be on the same connection and permit `SELECT`. No connection switch occurs. `compare_modules` explicitly authorizes both targets for `VIEW DEFINITION` and reads them separately. Four-part references are blocked. For `OPENQUERY`, keep `linkedReadServers` empty unless the remote identity, permissions and destination have been reviewed. A linked server has its own security mappings.
- **Indirect effects.** A procedure, trigger, synonym, view, ownership chain or external integration can reach data beyond the direct statement. Restrict SQL grants, review module bodies and dependencies and separate deployment from execution. A profile combining `EXECUTE` with any deployment capability sets `indirectWriteRisk` in `list_connections`. A false flag cannot rule out side effects.

## Execution and recovery

Check the target, permissions, input and mode before each call. Give agents explicit approval boundaries for commits. A successful preview does not lock in the state, login, route or permissions for a later call.

| Operation | Controls and limits |
| --- | --- |
| `run_readonly_query` and `run_readonly_batch` | Use a read-only SQL principal. The batch requires `allowTempBatch`, confines writes to local temporary state and rolls back. It cannot run arbitrary procedures. |
| `execute_dml` | Each statement needs its own `INSERT`, `UPDATE` or `DELETE` permission. Reads such as joins and subqueries also need `SELECT`. Direct targets must be local user tables. Default `requireWhere` checks the outer UPDATE or DELETE filter syntactically. It cannot prove selectivity. `maxAffectedRows` counts direct changes after each statement across one transaction. An unverifiable count or an overrun fails the batch and triggers rollback. |
| `execute_procedure` | Requires `EXECUTE` and a matching `allowedProcedures` or `procedureSchemas` entry. Prefer an exact `schema.procedure` list. Whole-schema permission also covers future procedures. Use named scalar inputs or typed `{"type":"int","value":1}` inputs. The DML limit does not bound internal work, triggers or cascades. |
| `deploy_tsql_script` | **Defaults to preview.** Set `dryRun: false` explicitly to deploy. Keep `dryRun: true` to check the script and read target metadata without applying DDL or writing snapshots. Both modes check deployment rights, target schema and permitted syntax. Execution uses a single transaction across batches. |

**DML and procedure previews run real code.** The defaults `dryRun: true` for DML and `rollbackOnly: true` for procedures request rollback after execution. They can take locks, consume identity values or send external messages. Rollback cannot undo external effects or an internal commit. If a timeout, lost response or changed transaction leaves the outcome uncertain, verify the actual state before retrying.

If commit or rollback cannot be confirmed, the response uses `TRANSACTION_OUTCOME_UNKNOWN` with `errorDetails.retryable: false`. Verify the state before deciding what to do next. A deployment with `transactionCommitted: true` and a post-commit warning has already succeeded. Repeat only the inspection.

Each allowed `OPENQUERY` source is checked independently. The remote catalog is outside the local database list. Restrict it with the linked login's SQL grants. The remote query cannot open a nested link, use a four-part object name or explicitly qualify a system database.

### Deployment permissions

The nine deployment permissions are independent. `PROCEDURE`, `FUNCTION`, `VIEW`, `TRIGGER` and `TYPE` cover their respective module or table-type definitions. A module or table-type drop requires a matching unconditional recreation later in the same script. Review replacement effects on grants and dependencies. `PROCEDURE` does not authorize calling a procedure.

- `CREATE TABLE` and `ALTER TABLE` are separate. Changes to columns or constraints may invalidate existing assumptions. Changing trigger state via `ALTER TABLE` also requires `TRIGGER`.
- `MANAGE INDEX` covers creation and alteration. `DROP INDEX` is separate. Disabling an index or using `DROP_EXISTING = ON` requires both permissions.
- List schema names in `allowedSchemas` and qualify deployment targets as `schema.object`. The guard rejects direct cross-database deployment, top-level data changes, arbitrary execution, permission changes, table drops, truncation and column drops. Checking the deployment statement does not certify the future behavior of a module.

Before execution the service captures available module definitions, table-type scripts and table metadata under `logs/module-backups`, grouped by connection, database and day. These files can survive a database rollback. These snapshots omit table data. Maintain and test an independent database recovery procedure.

## Protect local state

1. Protect the configuration directory, executable and working files with OS permissions. Use encrypted connections with certificate validation. Restrict the files accessible to the service account, including local SQL and report files. Treat text returned from files and databases as untrusted data.
2. Use `manage` locally. Never publish, proxy or share its one-time URL. Stop the listener when finished. Local administration and credential changes are outside MCP. Review affected databases before saving a profile. For urgent revocation, stop active work and revoke access in SQL Server. Updating the configuration does not cancel in-flight requests.
3. Keep only credential IDs in configuration. The encrypted `<config>.vault` depends on a key in the local user's Windows Credential Manager or macOS Keychain. A copied vault alone cannot restore access. If a key is locked or missing, or authentication fails, preserve the original file and recover access to the original key or a trusted backup. Avoid plaintext workarounds.
4. Keep `logging.logSql` disabled unless necessary. Write operations log their category and, when available, the approved procedure name. Their audit records omit SQL text, parameter values and driver error text even when SQL logging is enabled. Protect rolling logs, deployment snapshots, client transcripts and exported results separately. Log rotation does not manage deployment snapshots. Keep private configuration, lock files, vaults and generated data out of version control.
