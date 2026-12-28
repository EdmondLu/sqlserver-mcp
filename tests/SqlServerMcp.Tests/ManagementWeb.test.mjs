// Run with node --test tests/SqlServerMcp.Tests/ManagementWeb.test.mjs (Node 22.7+).
import assert from "node:assert/strict";
import test from "node:test";
import {
  canTest, connectionTestEligibility, credentialReferences, impacts, keyError, reconcile, renameProfile,
  requiresRestart, validate
} from "../../src/SqlServerMcp/Management/Web/app.js";

function sample() {
  const readonly = {
    name: "只读", permissions: ["SELECT"], allowedSchemas: ["dbo"], procedureSchemas: [],
    allowedProcedures: [], linkedReadServers: [], maxAffectedRows: 1000, requireWhere: true,
    allowDmvQueries: false, allowServerLevelDmv: false, allowCrossDatabase: false, allowTempBatch: true
  };
  const builtins = { readonly, "data-test": { ...readonly, permissions: ["SELECT", "INSERT"] } };
  const credentials = ["example"];
  function connection(database) {
    return {
      server: "sample.invalid", credentialId: "example", tags: [], description: "",
      driver: { encrypt: true, trustServerCertificate: false, applicationIntent: "ReadOnly" },
      databases: { [database]: { profile: "shared", extensions: [] } }
    };
  }
  const config = {
    configVersion: 1, toolGroups: ["core"], logging: { logSql: false, maxFileSizeMb: 10, maxRetainedFiles: 7 },
    response: { format: "content_json" },
    limits: {
      defaultLimit: 50, maxRows: 500, maxResultMb: 5, maxTextLength: 1000, maxLobMb: 50,
      maxLobChunkSize: 262144, lockTimeoutMs: 5000, commandTimeoutSeconds: 60,
      maxCommandTimeoutSeconds: 300, connectTimeoutSeconds: 10
    },
    profiles: { shared: structuredClone(readonly) },
    connections: { one: connection("Sample"), two: connection("Other") }
  };
  const original = structuredClone(config);
  return {
    config, original, builtins, profile: config.profiles.shared, credentials,
    errors: () => validate(config, builtins, credentials).map(e => e.field),
    diff: () => impacts(original, config, builtins)
  };
}

test("initial setup accepts no credentials or connections", () => {
  const { config, credentials, errors } = sample();
  assert.deepEqual(errors(), []);
  credentials.length = 0;
  assert.deepEqual(errors(), ["credentialId", "credentialId"]);
  config.connections = {};
  assert.deepEqual(errors(), []);
});

test("a missing local credential can already affect saved connections, including ones removed in the draft", () => {
  const { original, config } = sample();
  delete config.connections.one;
  config.connections.new = structuredClone(config.connections.two);
  config.connections.new.credentialId = "EXAMPLE";
  assert.deepEqual(credentialReferences(original, config, "Example"), {
    saved: ["one", "two"], draftOnly: ["new"]
  });
  assert.deepEqual(credentialReferences(original, config, ""), { saved: [], draftOnly: [] });
});

test("re-reading credentials preserves a draft binding and a conflicting configuration keeps its original revision", () => {
  const { original, config } = sample();
  const saved = { config: original, revision: "r1", credentials: ["example"], vaultRevision: "v1" };
  const updated = { ...saved, credentials: ["example", "fresh"], vaultRevision: "v2" };
  config.connections.one.credentialId = "fresh";
  const refresh = reconcile(saved, config, updated);
  assert.equal(refresh.conflict, false);
  assert.equal(refresh.draft.connections.one.credentialId, "fresh");
  assert.equal(refresh.saved.config.connections.one.credentialId, "example");
  assert.equal(refresh.saved.vaultRevision, "v2");

  const external = { ...updated, config: structuredClone(original), revision: "r2", vaultRevision: "v3" };
  external.config.connections.one.server = "other.invalid";
  const conflict = reconcile(refresh.saved, refresh.draft, external);
  assert.equal(conflict.conflict, true);
  assert.equal(conflict.saved.revision, "r1");
  assert.equal(conflict.saved.vaultRevision, "v3");
  assert.deepEqual(conflict.draft, config);
  const discard = reconcile(conflict.saved, conflict.draft, external, true);
  assert.equal(discard.conflict, false);
  assert.equal(discard.saved.revision, "r2");
  assert.deepEqual(discard.draft, external.config);
  assert.notEqual(discard.draft, discard.saved.config);
  assert.deepEqual(reconcile(saved, structuredClone(original), external), discard);
});

test("ID and database validators reject case collisions, system databases and reserved characters", () => {
  assert.ok(keyError("ReadOnly", ["readonly"]));
  assert.ok(keyError("a".repeat(65), []));
  assert.ok(keyError("bad/name", []));
  assert.ok(keyError("TempDB", [], true));
  assert.ok(keyError("db;other", [], true));
  assert.ok(keyError("DB", ["db"], true));
  assert.equal(keyError("样例 库", [], true), undefined);
  assert.equal(keyError("dev-1.copy_2", []), undefined);
});

test("template rename updates every referencing database, never modifies builtins", () => {
  const { config, builtins, diff, errors } = sample();
  config.connections.one.databases.Third = { profile: "readonly", extensions: [] };
  renameProfile(config, "shared", "renamed");
  assert.equal(config.connections.one.databases.Sample.profile, "renamed");
  assert.equal(config.connections.two.databases.Other.profile, "renamed");
  assert.equal(config.connections.one.databases.Third.profile, "readonly");
  assert.equal(Object.hasOwn(config.profiles, "shared"), false);
  assert.deepEqual(builtins.readonly.permissions, ["SELECT"]);
  assert.deepEqual(diff().filter(x => x.to === "renamed").map(x => x.added), [[], []]);
  assert.deepEqual(errors(), []);
});

test("shared template changes highlight direct and indirect writes and relaxed limits for each database", () => {
  const { profile, diff, errors } = sample();
  profile.permissions.push("UPDATE", "EXECUTE", "PROCEDURE");
  profile.procedureSchemas.push("sample");
  profile.requireWhere = false;
  profile.maxAffectedRows = 2000;
  assert.deepEqual(errors(), []);
  const rows = diff();
  assert.deepEqual(rows.map(x => x.database), ["Sample", "Other"]);
  for (const row of rows) {
    assert.deepEqual(row.added, ["UPDATE", "EXECUTE", "PROCEDURE"]);
    assert.match(row.risks.join(" "), /WHERE/);
    assert.match(row.risks.join(" "), /2000/);
    assert.match(row.risks.join(" "), /间接写入/);
  }
});

test("adding a read-only database shows dbo only as an inactive preset", () => {
  const { original, config, diff } = sample();
  original.connections = {};
  delete config.connections.two;
  config.connections.one.databases.Sample.profile = "readonly";
  const [row] = diff();
  assert.deepEqual(row.risks, []);
  assert.ok(row.details.includes("部署架构 dbo（仅预设，未启用）"));
  assert.doesNotMatch(row.details.join(" "), /新增部署架构/);
});

test("enabling EXECUTE shows existing procedures and whole schemas on each target", () => {
  const { original, profile, diff, errors } = sample();
  for (const p of [original.profiles.shared, profile]) {
    p.allowedProcedures = ["sales.CloseDay"];
    p.procedureSchemas = ["dbo"];
  }
  profile.permissions.push("EXECUTE");
  profile.maxAffectedRows = 1;
  assert.deepEqual(errors(), []);
  const rows = diff();
  assert.equal(rows.length, 2);
  for (const row of rows) {
    assert.match(row.risks.join(" "), /指定过程 sales\.CloseDay/);
    assert.match(row.risks.join(" "), /全部过程的架构 dbo/);
    assert.ok(row.details.includes("直接 DML 行数上限 1000 → 1（仅预设，未启用）"));
  }
  profile.procedureSchemas = ["app"];
  assert.ok(diff()[0].details.some(line => line.startsWith("移除预设") && line.includes("dbo")));
});

test("each new deployment permission shows its full final scope, including on rebind", () => {
  const { config, original, profile, diff } = sample();
  profile.allowedSchemas.push("sales");
  profile.procedureSchemas.push("dbo");
  assert.deepEqual(diff()[0].risks, []);
  profile.permissions.push("VIEW");
  assert.ok(diff()[0].risks.includes("部署架构 dbo、sales"));
  original.profiles.shared = structuredClone(profile);
  config.profiles.indexer = { ...profile, permissions: [...profile.permissions, "DROP INDEX"] };
  config.connections.one.databases.Sample.profile = "indexer";
  const rows = diff();
  assert.equal(rows.length, 1);
  assert.ok(rows[0].risks.includes("部署架构 dbo、sales"));
  assert.doesNotMatch(rows[0].risks.join(" "), /过程/);
});

test("direct writes show preset limits and only UPDATE or DELETE use WHERE", () => {
  const { profile, original, diff } = sample();
  original.profiles.shared.requireWhere = profile.requireWhere = false;
  profile.permissions.push("INSERT");
  assert.ok(diff()[0].details.includes("直接 DML 行数上限 1000"));
  assert.doesNotMatch(diff()[0].risks.join(" "), /WHERE/);
  profile.permissions.push("DELETE");
  assert.ok(diff()[0].risks.includes("DELETE 不要求 WHERE"));
});

test("linked read allow-list additions, removals and wildcard rejection", () => {
  const { profile, original, errors, diff } = sample();
  assert.deepEqual(diff(), []);
  profile.linkedReadServers.push("sample-link");
  assert.deepEqual(errors(), []);
  assert.ok(diff().every(row => row.risks.some(x => x.includes("OPENQUERY") && x.includes("sample-link"))));
  original.profiles.shared.linkedReadServers = ["sample-link"];
  profile.linkedReadServers = [];
  assert.ok(diff().every(row => !row.risks.length && row.details.some(x => x.includes("移除"))));
  for (const invalid of ["*", "cluster*", "a".repeat(129), " "]) {
    profile.linkedReadServers = [invalid];
    assert.ok(errors().includes("linkedReadServers"));
  }
});

test("switching to a dynamic builtin and deleting a connection produce distinct impacts", () => {
  const { config, diff } = sample();
  config.connections.one.databases.Sample.profile = "data-test";
  delete config.connections.two;
  const [first, second] = diff();
  assert.deepEqual(first.added, ["INSERT"]);
  assert.equal(first.to, "data-test");
  assert.equal(second.to, undefined);
  assert.deepEqual(second.removed, ["SELECT"]);
});

test("EXECUTE lists are qualified and case-sensitive, DMV and deployment prerequisites are enforced", () => {
  const { profile, original, errors, diff } = sample();
  profile.permissions.push("EXECUTE", "VIEW");
  profile.allowedSchemas = [];
  profile.allowServerLevelDmv = true;
  assert.deepEqual(errors().sort(), ["allowDmvQueries", "allowedProcedures", "allowedSchemas"]);
  profile.allowedProcedures = ["unqualified"];
  assert.ok(errors().includes("allowedProcedures"));
  profile.allowedSchemas = ["dbo"];
  profile.allowedProcedures = ["dbo.Example"];
  profile.allowDmvQueries = true;
  assert.deepEqual(errors(), []);
  original.profiles.shared = structuredClone(profile);
  profile.allowedProcedures = ["dbo.example"];
  assert.match(diff()[0].risks.join(" "), /dbo\.example/);
});

test("test connection requires the saved target and policy", () => {
  const { config, original, builtins, profile } = sample();
  const allowed = (db = "Sample") => canTest(original, config, builtins, "one", db);
  assert.ok(allowed());
  assert.equal(allowed("missing"), false);
  config.connections.two.description = "unrelated";
  assert.ok(allowed());
  config.connections.one.server = "changed.invalid";
  assert.equal(allowed(), false);
  config.connections.one.server = original.connections.one.server;
  profile.permissions.push("UPDATE");
  assert.equal(allowed(), false);
  profile.permissions.pop();
  config.limits.connectTimeoutSeconds++;
  assert.equal(allowed(), false);
});

test("eligibility checks all bindings in the connection and only the selected database's policy", () => {
  const { original, config, builtins } = sample();
  for (const cfg of [original, config]) cfg.connections.one.databases.Extra = { profile: "readonly", extensions: [] };
  const check = () => connectionTestEligibility(original, config, builtins, "one");
  config.profiles.shared.permissions.push("UPDATE");
  assert.equal(check()("Extra"), true);
  assert.equal(check()("Sample"), false);
  assert.equal(check()("constructor"), false);
  config.connections.one.databases.Sample.extensions.push("dep");
  assert.equal(check()("Extra"), false);
  delete config.connections.one;
  assert.equal(check()("Extra"), false);
  assert.equal(canTest(config, original, builtins, "one", "Extra"), false);
});

test("500 databases share a single connection and profile comparison per update", () => {
  const { original, config, builtins } = sample();
  const names = Array.from({ length: 500 }, (_, i) => "db" + i);
  let connections = 0, profiles = 0;
  for (const cfg of [original, config]) {
    const main = cfg.connections.one;
    main.databases = Object.fromEntries(names.map(name => [name, { profile: "shared" }]));
    // Count serialization visits independently of timing or machine speed.
    Object.defineProperty(main, "description", { get() { connections++; return ""; } });
    Object.defineProperty(cfg.profiles.shared, "name", { get() { profiles++; return "shared"; } });
  }
  const eligible = connectionTestEligibility(original, config, builtins, "one");
  assert.ok(names.every(eligible));
  assert.equal(connections, 2);
  assert.equal(profiles, 2);
  config.connections.one.databases.db499.profile = "readonly";
  const changed = connectionTestEligibility(original, config, builtins, "one");
  assert.ok(names.every(name => !changed(name)));
  assert.equal(connections, 4);
  assert.equal(profiles, 2);
});

test("invalid limit values and server fields link back to the exact form controls", () => {
  const { config, errors } = sample();
  config.connections.one.server = "sample.invalid;invalid";
  config.limits.maxCommandTimeoutSeconds = 30;
  config.logging.maxRetainedFiles = 0;
  config.limits.maxLobChunkSize = 1;
  config.limits.maxRows = "";
  assert.deepEqual(errors().sort(), ["commandTimeoutSeconds", "maxLobChunkSize", "maxRetainedFiles", "maxRows", "server"]);
});

test("database keys with object property names round-trip without prototype lookups", () => {
  const { config, errors, diff } = sample();
  config.connections.one.databases = Object.fromEntries(["__proto__", "constructor"].map(id =>
    [id, { profile: "readonly", extensions: [] }]));
  assert.deepEqual(errors(), []);
  assert.deepEqual(diff().filter(x => !x.from).map(x => x.database), ["__proto__", "constructor"]);
  config.connections.one.databases.constructor.profile = "toString";
  assert.deepEqual(errors(), ["databases"]);
});

test("startup warning persists across later policy saves until acknowledged", () => {
  const { config } = sample();
  const enabled = structuredClone(config);
  enabled.toolGroups.push("fastreport");
  const pending = requiresRestart(config, enabled);
  assert.equal(pending, true);
  const policyEdit = structuredClone(enabled);
  policyEdit.profiles.shared.permissions.push("DELETE");
  assert.equal(requiresRestart(enabled, policyEdit, pending), true);
  assert.equal(requiresRestart(enabled, policyEdit, false), false);
  assert.equal(requiresRestart(enabled, { ...enabled, toolGroups: [...enabled.toolGroups].reverse() }), false);
  assert.equal(requiresRestart(config, { ...config, connections: {} }), true);
  assert.equal(requiresRestart(config, { ...config, logging: { ...config.logging, logSql: true }}), true);
});

test("logging alone requires restart even with no database diff, target edits do not", () => {
  const { original, config, diff } = sample();
  config.logging.maxRetainedFiles++;
  assert.deepEqual(diff(), []);
  assert.equal(requiresRestart(original, config), true);
  config.logging.maxRetainedFiles--;
  config.connections.one.server = "other.invalid";
  config.connections.one.databases.Extra = { profile: "readonly", extensions: [] };
  assert.equal(requiresRestart(original, config), false);
});
