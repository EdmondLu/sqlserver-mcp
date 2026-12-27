// Run with node --test tests/SqlServerMcp.Tests/ManagementWeb.test.mjs (Node 22.7+).
import assert from "node:assert/strict";
import test from "node:test";
import { requiresRestart, canTest, impacts, keyError, renameProfile, validate } from "../../src/SqlServerMcp/Management/Web/app.js";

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
      maxLobChunkSize: 262144, lockTimeoutMs: 5000, commandTimeoutSeconds: 20,
      maxCommandTimeoutSeconds: 60, connectTimeoutSeconds: 10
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

test("invalid limit values and server fields link back to the exact form controls", () => {
  const { config, errors } = sample();
  config.connections.one.server = "sample.invalid;invalid";
  config.limits.commandTimeoutSeconds = 90;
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
