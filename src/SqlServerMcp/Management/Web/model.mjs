import { affected, hasDeployment, hasWrite, idHint, limits, logging, switches } from "./settings.mjs";

export const equal = (a, b) => JSON.stringify(a) === JSON.stringify(b);
export const clone = value => structuredClone(value);
export const fold = value => value.trim().toLowerCase();
export const has = (array, id) => array.some(x => fold(x) === fold(id));
export const union = (a, b) => [...new Set([...Object.keys(a), ...Object.keys(b)])];
export const get = (map, id) => Object.hasOwn(map, id) ? map[id] : undefined;
export const profileId = db => db.profile || "readonly";
export const allProfiles = (cfg, builtins) => ({ ...builtins, ...cfg.profiles });
export function targets(cfg) {
  return Object.entries(cfg.connections).flatMap(([connection, c]) =>
    Object.entries(c.databases).map(([database, db]) => ({ connection, database, db })));
}
export function usages(cfg, id) {
  return targets(cfg).filter(t => fold(profileId(t.db)) === fold(id));
}
export function references(cfg, id) {
  return Object.keys(cfg.connections).filter(key => fold(cfg.connections[key].credentialId) === fold(id));
}
export function credentialReferences(config, draft, id) {
  const saved = id ? references(config, id) : [];
  const active = new Set(saved);
  const draftOnly = id ? references(draft, id).filter(key => !active.has(key)) : [];
  return { saved, draftOnly };
}
function validId(id) {
  return Boolean(id.trim()) && id === id.trim() && !/\p{Cc}/u.test(id);
}
const simple = value => value.length <= 128 && /^[\p{L}_][\p{L}\p{N}_]*$/u.test(value);
export function keyError(id, others, database = false) {
  if (database) {
    if (id.length > 128 || /[\[\]:;]/.test(id)) return "库名最多 128 个字符，不能包含 [ ] : ;。";
    if (["master", "model", "msdb", "tempdb"].includes(fold(id))) return "不能添加系统数据库。";
  } else if (!/^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$/.test(id)) return idHint;
  if (!validId(id)) return "请填写名称，去掉首尾空格和控制字符。";
  if (has(others, id)) return "名称已被使用，请换一个名称（不区分大小写）。";
}
export function rename(map, from, to) {
  return Object.fromEntries(Object.entries(map).map(([key, value]) => [key === from ? to : key, value]));
}
export function renameProfile(cfg, from, to) {
  for (const { db } of usages(cfg, from)) db.profile = to;
  cfg.profiles = rename(cfg.profiles, from, to);
}
export function blankProfile(id) {
  return {
    name: id, permissions: [], allowedSchemas: ["dbo"], allowedProcedures: [], procedureSchemas: [], linkedReadServers: [],
    maxAffectedRows: 1000, requireWhere: true, allowCrossDatabase: false, allowDmvQueries: false,
    allowServerLevelDmv: false, allowTempBatch: false
  };
}
export function blankConnection() {
  return {
    server: "", credentialId: "", description: "", tags: [],
    driver: { encrypt: true, trustServerCertificate: false, applicationIntent: "ReadOnly" },
    databases: {}
  };
}
export function numberError(n, [label, , min, max]) {
  if (!Number.isInteger(n) || n < min || n > max) return `${label}须为 ${min} 至 ${max} 的整数。`;
}
function listError(items, title) {
  if (items.some(x => !validId(x))) return `${title}含空项、首尾空格或控制字符。`;
  if (new Set(items).size !== items.length) return `${title}中有重复项。`;
}

// Each validation result links back to an editable field, even on another page.
export function validate(cfg, builtins, credentials) {
  const errors = [];
  function report(page, id, field, message) {
    if (message) errors.push({ page, id, field, message });
  }
  const profiles = allProfiles(cfg, builtins);
  for (const [id, c] of Object.entries(cfg.connections)) {
    const issue = (field, msg) => report("connections", id, field, msg);
    if (!c.server.trim() || c.server.length > 256 || /[;=\p{Cc}]/u.test(c.server))
      issue("server", "请填写服务器地址，可附端口或实例名。请勿填写连接串或密码。");
    if (!c.credentialId || !has(credentials, c.credentialId)) issue("credentialId", "请选择已保存的凭据。");
    issue("tags", listError(c.tags, "标签"));
    if (!Object.keys(c.databases).length) issue("databases", "请添加至少一个目标数据库。");
    for (const [name, db] of Object.entries(c.databases)) {
      if (!get(profiles, profileId(db))) issue("databases", `请为 ${name} 选择有效模板。`);
    }
  }
  for (const [id, p] of Object.entries(cfg.profiles)) {
    const issue = (field, msg) => report("profiles", id, field, msg);
    if (p.allowServerLevelDmv && !p.allowDmvQueries) issue("allowDmvQueries", "启用服务器级 DMV 前需开启 DMV 查询。");
    if (hasDeployment(p.permissions) && !p.allowedSchemas.length)
      issue("allowedSchemas", "受控部署需要至少一个允许的架构。");
    for (const key of ["allowedSchemas", "procedureSchemas"]) {
      if (!p[key].every(simple)) issue(key, "架构名须以字母或下划线开头，只可含字母、数字和下划线，最长 128 个字符。");
    }
    issue("linkedReadServers", listError(p.linkedReadServers ?? [], "链接服务器清单"));
    if (p.linkedReadServers?.some(x => x.length > 128 || x.includes("*")))
      issue("linkedReadServers", "链接服务器名最多 128 个字符，不能含 *。");
    issue("maxAffectedRows", numberError(p.maxAffectedRows, affected));
    issue("allowedSchemas", listError(p.allowedSchemas, "允许的架构"));
    issue("allowedProcedures", listError(p.allowedProcedures, "过程清单"));
    issue("procedureSchemas", listError(p.procedureSchemas, "过程架构"));
    if (p.permissions.includes("EXECUTE") && !p.allowedProcedures.length && !p.procedureSchemas.length)
      issue("allowedProcedures", "启用 EXECUTE 时，请指定过程清单或允许调用的架构。");
    if (p.allowedProcedures.some(x => x.split(".").length !== 2 || !x.split(".").every(simple)))
      issue("allowedProcedures", "过程请按“架构.过程名”填写，每行一个。");
  }
  const setting = (field, msg) => report("settings", null, field, msg);
  for (const [key, spec] of Object.entries(limits)) setting(key, numberError(cfg.limits[key], spec));
  for (const [key, spec] of Object.entries(logging)) setting(key, numberError(cfg.logging[key], spec));
  if (cfg.limits.commandTimeoutSeconds > cfg.limits.maxCommandTimeoutSeconds)
    setting("commandTimeoutSeconds", "命令超时不能超过最长命令超时。");
  if (!cfg.toolGroups.includes("core")) setting("toolGroups", "请保留通用核心。");
  return errors;
}

export function policyChanges(old, next) {
  const before = old?.permissions ?? [];
  const after = next?.permissions ?? [];
  const added = after.filter(key => !before.includes(key));
  const removed = before.filter(key => !after.includes(key));
  const risks = [];
  const details = [];
  if (next) {
    for (const [key, name] of Object.entries(switches)) {
      if (key === "requireWhere" || next[key] === (old?.[key] ?? false)) continue;
      const detail = `${next[key] ? "开启" : "关闭"}${name}`;
      details.push(detail);
      if (next[key] && (old || key !== "allowTempBatch")) risks.push(detail);
    }
    const preset = "（仅预设，未启用）";
    const filtered = after.filter(key => key === "UPDATE" || key === "DELETE");
    if (filtered.some(key => added.includes(key)) || (old && old.requireWhere !== next.requireWhere)) {
      const detail = `${filtered.join(" / ") || "UPDATE / DELETE"} ${next.requireWhere ? "要求" : "不要求"} WHERE${filtered.length ? "" : preset}`;
      details.push(detail);
      if (filtered.length && !next.requireWhere) risks.push(detail);
    }
    const limitChanged = old && old.maxAffectedRows !== next.maxAffectedRows;
    if (hasWrite(added) || limitChanged) {
      const limit = limitChanged ? `${old.maxAffectedRows} → ${next.maxAffectedRows}` : next.maxAffectedRows;
      const detail = `直接 DML 行数上限 ${limit}${hasWrite(after) ? "" : preset}`;
      details.push(detail);
      if (hasWrite(after) && limitChanged && next.maxAffectedRows > old.maxAffectedRows) risks.push(detail);
    }
    // A newly granted operation also activates entries already present in the profile.
    const canExecute = items => items.includes("EXECUTE");
    for (const [key, name, enabled] of [
      ["allowedSchemas", "部署架构", hasDeployment],
      ["allowedProcedures", "指定过程", canExecute],
      ["procedureSchemas", "可调用全部过程的架构", canExecute],
      ["linkedReadServers", "只读 OPENQUERY 链接服务器", null]
    ]) {
      const active = !enabled || enabled(after);
      const granted = enabled && enabled(added);
      const prior = old?.[key] ?? [];
      const values = next[key] ?? [];
      const plus = granted ? values : values.filter(x => !prior.includes(x));
      const minus = prior.filter(x => !values.includes(x));
      if (plus.length) {
        const scope = `${name} ${plus.join("、")}`;
        const summary = !active ? scope + preset : granted ? scope : "新增" + scope;
        details.push(summary);
        if (active) risks.push(summary);
      }
      if (minus.length) details.push(`移除${enabled && !enabled(before) ? "预设" : ""}${name} ${minus.join("、")}`);
    }
  }
  if (hasWrite(added)) risks.push("新增直接写入权限");
  if (added.includes("EXECUTE")) risks.push("新增过程调用权限，可能间接写入");
  if (hasDeployment(added)) risks.push("新增受控部署权限");
  return { added, removed, risks, details };
}

// Compare effective policies, including changes that only rebind a database to another template.
export function impacts(before, next, builtins) {
  const a = allProfiles(before, builtins);
  const b = allProfiles(next, builtins);
  const result = [];
  for (const connection of union(before.connections, next.connections)) {
    const prev = get(before.connections, connection);
    const curr = get(next.connections, connection);
    for (const database of union(prev?.databases ?? {}, curr?.databases ?? {})) {
      const old = prev && get(prev.databases, database);
      const db = curr && get(curr.databases, database);
      const from = old && profileId(old);
      const to = db && profileId(db);
      const prior = old && get(a, from);
      const current = db && get(b, to);
      const endpointChanged = old && db && (prev.server !== curr.server ||
        prev.credentialId !== curr.credentialId || !equal(prev.driver, curr.driver));
      if (!endpointChanged && equal(old, db) && equal(prior, current)) continue;
      const diff = policyChanges(prior, current);
      if (endpointChanged) diff.risks.push("服务器、凭据或驱动变更，请核对实际目标与账号权限");
      if (db && !equal(old?.extensions ?? [], db.extensions))
        diff.details.push(`扩展 ${old?.extensions.join("、") || "无"} → ${db.extensions.join("、") || "无"}`);
      result.push({ connection, database, from, to, ...diff });
    }
  }
  return result;
}
// Rebuild this predicate on each update: the draft is edited in place.
export function connectionTestEligibility(before, next, builtins, connection) {
  const a = get(before.connections, connection);
  const b = get(next.connections, connection);
  if (!a || !b || !equal(a, b) || !equal(before.limits, next.limits)) return () => false;
  const previous = allProfiles(before, builtins);
  const current = allProfiles(next, builtins);
  const unchanged = new Map();
  return database => {
    if (!Object.hasOwn(a.databases, database) || !Object.hasOwn(b.databases, database)) return false;
    const id = profileId(b.databases[database]);
    if (!unchanged.has(id)) unchanged.set(id, equal(get(previous, id), get(current, id)));
    return unchanged.get(id);
  };
}
export function canTest(before, next, builtins, connection, database) {
  return connectionTestEligibility(before, next, builtins, connection)(database);
}

export function reconcile(saved, draft, state, replace = false) {
  // A credential write or connection test must not rebase local edits onto someone else's revision.
  const keep = !replace && saved && !equal(draft, saved.config);
  if (keep && !equal(state.config, saved.config)) {
    const snapshot = { ...saved, credentials: state.credentials, vaultRevision: state.vaultRevision, activation: state.activation };
    return { saved: snapshot, draft, conflict: true };
  }
  return { saved: state, draft: keep ? draft : clone(state.config), conflict: false };
}

// The web host does not own the stdio processes. Saving again is not
// evidence that a previously requested restart took place.
export function requiresRestart(before, next, pending = false) {
  return pending || !equal(Object.keys(before.connections).sort(), Object.keys(next.connections).sort())
    || !equal([...before.toolGroups].sort(), [...next.toolGroups].sort())
    || !equal(before.logging, next.logging);
}
