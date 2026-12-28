// Keep the saved snapshot, editable config and session separate. Only config goes to /api/config.
const groups = [
  ["查询与诊断", [["SELECT", "查询数据"], ["VIEW DEFINITION", "查看对象定义"], ["SHOWPLAN", "查看执行计划"]]],
  ["数据修改", [["INSERT", "插入数据"], ["UPDATE", "更新数据"], ["DELETE", "删除数据"]]],
  ["业务过程", [["EXECUTE", "调用存储过程"]]],
  ["受控部署", [
    ["PROCEDURE", "存储过程"], ["FUNCTION", "函数"], ["VIEW", "视图"],
    ["TRIGGER", "触发器"], ["TYPE", "表类型"], ["CREATE TABLE", "创建表"],
    ["ALTER TABLE", "修改表结构"], ["MANAGE INDEX", "创建或修改索引"], ["DROP INDEX", "删除索引"]
  ]]
];
const permissions = groups.flatMap(([, items]) => items.map(([key]) => key));
const hasDeployment = items => groups[3][1].some(([key]) => items.includes(key));
const hasWrite = items => groups[1][1].some(([key]) => items.includes(key));
const switches = {
  requireWhere: "更新和删除必须带 WHERE",
  allowCrossDatabase: "跨库读取",
  allowDmvQueries: "查询动态管理视图（DMV）",
  allowServerLevelDmv: "服务器级 DMV",
  allowTempBatch: "临时表批处理"
};
const limits = {
  defaultLimit: ["默认返回行数", "行", 1, 500],
  maxRows: ["最多返回行数", "行", 1, 5000],
  maxResultMb: ["结果大小上限", "MB", 1, 100],
  maxTextLength: ["文本长度上限", "字符", 100, 100000],
  maxLobMb: ["大对象上限", "MB", 1, 512],
  maxLobChunkSize: ["大对象分块大小", "字节", 1024, 1048576],
  lockTimeoutMs: ["锁等待超时", "毫秒", 1, 60000],
  connectTimeoutSeconds: ["连接超时", "秒", 1, 60],
  commandTimeoutSeconds: ["命令超时", "秒", 1, 300],
  maxCommandTimeoutSeconds: ["最长命令超时", "秒", 1, 300]
};
const logging = {
  maxFileSizeMb: ["单个文件上限", "MB", 1, 100],
  maxRetainedFiles: ["保留文件数", "份", 1, 100]
};
const affected = ["单次影响行数上限", "行", 1, 1000000];
const tools = [
  ["core", "通用核心", "查询、诊断、比较与受控部署"],
  ["lowcode", "低代码", "按库启用易构云和动态 UI 解析"],
  ["fastreport", "FastReport 报表", "离线检查、替换、对比与补丁"]
];
const formats = [["content_json", "内容中的 JSON"], ["structured_only", "仅结构化结果"], ["dual", "同时返回两种格式"]];
const intents = [["ReadWrite", "读写"], ["ReadOnly", "只读"]];
const extensions = [["dep", "DEP 易构云"], ["dyncui", "DyncUI 动态 UI"]];
const pages = {
  connections: ["连接与数据库", "server"], profiles: ["权限模板", "shield"],
  credentials: ["凭据管理", "key"], settings: ["基础设置", "sliders"]
};
const equal = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const clone = value => structuredClone(value);
const fold = value => value.trim().toLowerCase();
const has = (array, id) => array.some(x => fold(x) === fold(id));
const union = (a, b) => [...new Set([...Object.keys(a), ...Object.keys(b)])];
const get = (map, id) => Object.hasOwn(map, id) ? map[id] : undefined;
const profileId = db => db.profile || "readonly";
const allProfiles = (cfg, builtins) => ({ ...builtins, ...cfg.profiles });
function targets(cfg) {
  return Object.entries(cfg.connections).flatMap(([connection, c]) =>
    Object.entries(c.databases).map(([database, db]) => ({ connection, database, db })));
}
function usages(cfg, id) {
  return targets(cfg).filter(t => fold(profileId(t.db)) === fold(id));
}
function references(cfg, id) {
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
const idHint = "以字母或数字开头，可含英文句点、下划线或短横线，最多 64 位。";
const simple = value => value.length <= 128 && /^[\p{L}_][\p{L}\p{N}_]*$/u.test(value);
export function keyError(id, others, database = false) {
  if (database) {
    if (id.length > 128 || /[\[\]:;]/.test(id)) return "库名最多 128 个字符，不能包含 [ ] : ;。";
    if (["master", "model", "msdb", "tempdb"].includes(fold(id))) return "不能添加系统数据库。";
  } else if (!/^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$/.test(id)) return idHint;
  if (!validId(id)) return "请填写名称，去掉首尾空格和控制字符。";
  if (has(others, id)) return "名称已被使用，请换一个名称（不区分大小写）。";
}
function rename(map, from, to) {
  return Object.fromEntries(Object.entries(map).map(([key, value]) => [key === from ? to : key, value]));
}
export function renameProfile(cfg, from, to) {
  for (const { db } of usages(cfg, from)) db.profile = to;
  cfg.profiles = rename(cfg.profiles, from, to);
}
function blankProfile(id) {
  return {
    name: id, permissions: [], allowedSchemas: ["dbo"], allowedProcedures: [], procedureSchemas: [], linkedReadServers: [],
    maxAffectedRows: 1000, requireWhere: true, allowCrossDatabase: false, allowDmvQueries: false,
    allowServerLevelDmv: false, allowTempBatch: false
  };
}
function blankConnection() {
  return {
    server: "", credentialId: "", description: "", tags: [],
    driver: { encrypt: true, trustServerCertificate: false, applicationIntent: "ReadOnly" },
    databases: {}
  };
}
function numberError(n, [label, , min, max]) {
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

function policyChanges(old, next) {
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

const icons = {
  server: "M5 3h14a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Zm0 10h14a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4a2 2 0 0 1 2-2ZM7 7h.5M7 17h.5",
  shield: "M12 2 3.5 5v6c0 5 4.5 9.2 8.5 11 4-1.8 8.5-6 8.5-11V5L12 2ZM8 11l3 3 5-5",
  key: "M14 14a6.5 6.5 0 1 0-4-4L2 18v4h4v-3h3v-3h3l2-2ZM16.5 7.5h.1",
  sliders: "M3 6h4m4 0h10M3 12h11m4 0h3M3 18h4m4 0h10M7 6a2 2 0 1 0 4 0 2 2 0 1 0-4 0Zm7 6a2 2 0 1 0 4 0 2 2 0 1 0-4 0Zm-7 6a2 2 0 1 0 4 0 2 2 0 1 0-4 0Z",
  db: "M4 6a8 3 0 1 0 16 0A8 3 0 1 0 4 6Zm0 0v12a8 3 0 1 0 16 0V6M4 12a8 3 0 1 0 16 0",
  add: "M5 12h14M12 5v14", close: "m6 6 12 12M6 18 18 6", back: "m14 6-6 6 6 6", right: "m10 6 6 6-6 6",
  copy: "M9 9h12v12H9zM15 5V3H3v12h2", edit: "m4 16 13-13 4 4-13 13-5 1 1-5Zm10-10 4 4",
  remove: "M3 6h18M9 6V3h6v3M5 6l1 15h12l1-15m-9 4v7m4-7v7",
  check: "m4 12 5 5L20 6", refresh: "M20 11a8 8 0 1 0-2 6m2-13v7h-7",
  search: "M17 10a7 7 0 1 0-14 0 7 7 0 1 0 14 0Zm-2 5 6 6",
  warn: "M12 3 2 21h20L12 3Zm0 6v5m0 3v.2",
  info: "M21 12a9 9 0 1 0-18 0 9 9 0 1 0 18 0Zm-9-1v5m0-9v.2",
  auto: "M3 4h18v13H3zM12 17v3m-4 0h8", dark: "M21 15A9 9 0 0 1 9 3a9 9 0 1 0 12 12Z",
  light: "M16 12a4 4 0 1 0-8 0 4 4 0 1 0 8 0ZM12 2v2m0 16v2M2 12h2m16 0h2M5 5l1 1m12 12 1 1M5 19l1-1M18 6l1-1",
  test: "M2 12h5l3-8 4 16 3-8h5"
};
function icon(name) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("aria-hidden", "true");
  svg.setAttribute("class", "icon");
  const path = document.createElementNS(svg.namespaceURI, "path");
  path.setAttribute("d", icons[name]);
  svg.append(path);
  return svg;
}

// Treat names, identifiers and server messages as plain text throughout.
const $ = selector => document.querySelector(selector);
function el(tag, cls, ...children) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  node.append(...children.flat().filter(item => item != null && item !== false));
  return node;
}
const div = (cls, ...items) => el("div", cls, ...items);
const note = text => el("p", "note", text);
const code = text => el("code", "", text);
const strong = text => el("strong", "", text);
const badge = (text, cls = "") => el("span", `badge ${cls}`, text);
const actions = (...items) => div("actions", ...items);
const heading = (title, ...buttons) => div("section-heading", el("h2", "", title), actions(...buttons));
const section = (title, ...children) => el("section", "", typeof title === "string" ? heading(title) : title, ...children);
function button(label, click, cls = "", glyph, iconOnly = false) {
  const node = el("button", cls, glyph && icon(glyph), !iconOnly && label);
  node.type = "button";
  if (iconOnly) {
    node.title = label;
    node.setAttribute("aria-label", label);
  }
  if (click) node.addEventListener("click", click);
  return node;
}
const iconButton = (label, click, glyph, cls = "") => button(label, click, `quiet square ${cls}`, glyph, true);
function banner(text, kind = "info", ...buttons) {
  return div(`banner ${kind}`, icon(kind === "ok" ? "check" : kind === "info" ? "info" : "warn"),
    div("message", text), ...buttons);
}
function mark(node, key) {
  node.dataset.field = key;
  return node;
}
function field(label, control, hint) {
  return el("label", "field", el("span", "caption", label), control, hint && el("span", "note", hint));
}
function input(value, onInput, placeholder = "", type = "text") {
  const node = el(type === "multiline" ? "textarea" : "input");
  if (type !== "multiline") node.type = type;
  node.autocomplete = "off";
  node.spellcheck = false;
  node.placeholder = placeholder;
  node.value = value;
  if (onInput) node.addEventListener("input", () => onInput(node.value));
  return node;
}
function textField(obj, key, title, placeholder, hint, type = "text") {
  const control = input(obj[key], value => {
    obj[key] = value;
    changed();
  }, placeholder, type);
  return field(title, mark(control, key), hint);
}
function listField(obj, key, title, placeholder, hint = "每行一项") {
  const node = input((obj[key] ?? []).join("\n"), value => {
    obj[key] = value.split("\n").filter(Boolean);
    changed();
  }, placeholder, "multiline");
  node.rows = 2;
  return field(title, mark(node, key), hint);
}
function numeric(obj, key, spec) {
  const [name, unit, min, max] = spec;
  const node = input(obj[key], value => {
    obj[key] = /^\d+$/.test(value) ? Number(value) : value;
    const error = numberError(obj[key], spec);
    node.setAttribute("aria-invalid", String(Boolean(error)));
    changed();
  });
  node.inputMode = "numeric";
  node.setAttribute("aria-invalid", String(Boolean(numberError(obj[key], spec))));
  return field(name, div("number", mark(node, key), el("span", "", unit)), `${min} – ${max}`);
}
function select(value, options, onChange, empty = "") {
  const node = el("select");
  const match = options.find(([v]) => fold(value) === fold(v));
  if (empty) node.add(new Option(empty, ""));
  if (value && !match) node.add(new Option(`不可用 · ${value}`, value));
  for (const [key, label] of options) node.add(new Option(label, key));
  node.value = match?.[0] ?? value;
  node.addEventListener("change", () => onChange(node.value));
  return node;
}
function check(value, label, onChange, hint, toggle = false) {
  const node = el("input");
  node.type = "checkbox";
  node.checked = value;
  node.addEventListener("change", () => {
    onChange(node.checked);
    changed();
  });
  return el("label", toggle ? "toggle" : "check", node,
    div("check-copy", label, hint && el("small", "", hint)));
}
function toggle(obj, key, title, hint) {
  return mark(check(obj[key], title, value => { obj[key] = value; }, hint, true), key);
}
function choice(obj, key, item, title, hint, order) {
  return check(obj[key].includes(item), title, enabled => {
    obj[key] = enabled ? [...obj[key], item] : obj[key].filter(x => x !== item);
    if (order) obj[key].sort((a, b) => order.indexOf(a) - order.indexOf(b));
  }, hint);
}

let saved, draft, csrf, busy = false, conflict = false, refreshPending = false;
let restartPending = false;
const restartKey = "sql-mcp.restart-pending";
const restartMessage = "连接 ID、工具组或日志设置与运行中的 MCP 不一致时，只有 list_connections 可用。请重启 MCP 并刷新工具列表，再核对生效版本。";
let route = { page: "connections", id: null };
let updateDetails, activeIssue;
let modalEdited = false;
const dirty = () => draft && !equal(draft, saved.config);
const profiles = () => allProfiles(draft, saved.builtins);
const current = () => get(draft[route.page], route.id);
function feedback(message, kind = "ok") {
  const region = $("#feedback");
  region.replaceChildren();
  if (!message) return;
  const clear = iconButton("关闭消息", () => region.replaceChildren(), "close");
  const item = banner(message, kind, clear);
  if (kind === "error") item.role = "alert";
  region.append(item);
  if (region.getBoundingClientRect().top < $("header").offsetHeight) window.scrollTo(0, 0);
}
function errorText(error) {
  return error instanceof ApiError ? error.message : "无法连接本机管理服务，请检查服务状态后重试。";
}
class ApiError extends Error {}
class StateConflict extends ApiError {}
async function api(path, body) {
  const headers = { Accept: "application/json" };
  if (body) {
    headers["Content-Type"] = "application/json";
    if (path !== "session") headers["X-CSRF-Token"] = csrf;
  }
  const response = await fetch(`/api/${path}`, {
    method: body ? "POST" : "GET", headers, body: body && JSON.stringify(body),
    credentials: "same-origin", mode: "same-origin", referrerPolicy: "same-origin", redirect: "error", cache: "no-store",
    signal: AbortSignal.timeout(path === "test" ? 120000 : 30000)
  });
  const result = await response.json().catch(() => null);
  if (response.status === 401 || response.status === 403)
    throw new ApiError("管理会话无效或已过期，请从本机管理命令重新打开链接。");
  if (!response.ok) {
    if (response.status === 409) {
      if (path === "test") throw new StateConflict("目标配置已变更，本次未连接服务器。请核对目标后重新测试。");
      if (path === "credentials") throw new StateConflict("配置或凭据库已变更，本次未写入凭据。请核对现有凭据和引用。");
      if (path === "credentials/delete") throw new StateConflict("配置或凭据库已变更，本次未删除凭据。请重新核对。");
      throw new StateConflict("配置已在其他位置更新，本次未覆盖。");
    }
    if (response.status === 429) throw new ApiError("操作过于频繁，请稍后再试。");
    // Never relay a credential submission's response text; it could quote a secret.
    if (path === "credentials") throw new ApiError("凭据保存失败，请检查 ID、用户名、密码和本机凭据库状态。");
    if (path === "session") throw new ApiError("登录失败，请使用最新的一次性管理链接。");
    if (path === "test")
      throw new ApiError(`${body.connection} / ${body.database} · ${typeof result?.error === "string" ? result.error : "连接测试失败，请核对目标配置。"}`);
    throw new ApiError(typeof result?.error === "string" ? result.error : `操作失败（HTTP ${response.status}），请重试。`);
  }
  if (!result) throw new ApiError("管理服务未返回有效数据，请刷新并核对保存状态。");
  return result;
}
async function readState() {
  const state = await api("state");
  if (!state.csrf || !state.revision || !state.vaultRevision || !state.config || !state.builtins || !Array.isArray(state.credentials))
    throw new ApiError("管理数据不完整，请重新读取。");
  if (state.config.configVersion !== 1) throw new ApiError("配置版本不兼容，请更新管理界面。");
  csrf = state.csrf;
  return state;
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
function adopt(state, replace = false) {
  if (saved && saved.revision !== "new" && requiresRestart(saved.config, state.config))
    rememberRestart(true);
  ({ saved, draft, conflict } = reconcile(saved, draft, state, replace));
  refreshPending = false;
}
function block(value, text) {
  busy = value;
  $("#app").inert = value;
  const dialog = $("dialog");
  dialog.inert = value;
  const progress = $("#progress");
  progress.hidden = !value;
  progress.textContent = value ? text : "";
  if (dialog.open) {
    dialog.setAttribute("aria-busy", String(value));
    $(".dialog-progress").textContent = value ? text : "";
  }
}
function closeDialog() {
  const dialog = $("dialog");
  dialog.close();
  dialog.replaceChildren();
  modalEdited = false;
}
function modalError(message) {
  const area = $(".dialog-error");
  area.replaceChildren(banner(message, "error"));
  area.scrollIntoView({ block: "nearest" });
}
function modal(title, content, submitLabel, submit, danger = false) {
  const dialog = $("dialog");
  const heading = el("h2", "", title);
  heading.id = "dialog-title";
  const error = div("dialog-error");
  error.role = "alert";
  const progress = div("dialog-progress");
  progress.role = "status";
  const confirm = button(submitLabel, null, danger ? "danger" : "primary");
  confirm.type = "submit";
  const form = el("form", "", div("dialog-head", heading, iconButton("关闭", cancelDialog, "close")),
    div("dialog-body", content, error), div("dialog-foot", progress, submit !== closeDialog && button("取消", cancelDialog), confirm));
  form.autocomplete = "off";
  form.addEventListener("submit", event => {
    event.preventDefault();
    if (!busy && !confirm.disabled) submit();
  });
  form.addEventListener("input", () => {
    modalEdited = true;
    error.replaceChildren();
  });
  dialog.replaceChildren(form);
  dialog.showModal();
  (form.querySelector("input:not([disabled])") ?? (danger ? $("dialog button") : confirm)).focus({ preventScroll: true });
}
function cancelDialog() {
  if (busy) return;
  if (modalEdited && !window.confirm("放弃本窗口中尚未提交的内容？")) return;
  closeDialog();
}
function confirmAction(title, text, label, act) {
  modal(title, el("p", "", text), label, () => { closeDialog(); act(); }, true);
}
async function perform(label, task) {
  if (busy) return;
  block(true, label);
  try {
    await task();
  } catch (error) {
    if (error instanceof StateConflict) {
      if ($("dialog").open) closeDialog();
      // Refresh the snapshot, never replay the failed operation automatically.
      try {
        adopt(await readState());
        render();
        feedback(error.message, "warn");
      } catch (readError) {
        conflict = true;
        feedback(`${error.message} ${errorText(readError)}`, "error");
      }
    } else if ($("dialog").open) modalError(errorText(error));
    else feedback(errorText(error), "error");
  } finally {
    block(false);
    if (saved) changed();
  }
}
async function refresh(replace = false) {
  await perform("正在刷新…", async () => {
    adopt(await readState(), replace);
    render();
    feedback(conflict ? "配置已在其他位置修改。当前草稿已保留。" : "已重新读取本机配置。", conflict ? "warn" : "ok");
  });
}
// The web host does not own the stdio processes. Saving again is not
// evidence that a previously requested restart took place.
export function requiresRestart(before, next, pending = false) {
  return pending || !equal(Object.keys(before.connections).sort(), Object.keys(next.connections).sort())
    || !equal([...before.toolGroups].sort(), [...next.toolGroups].sort())
    || !equal(before.logging, next.logging);
}

function rememberRestart(pending) {
  restartPending = pending;
  try {
    if (pending) sessionStorage.setItem(restartKey, "1");
    else sessionStorage.removeItem(restartKey);
  } catch { /* In-memory notice still survives navigation if storage is blocked. */ }
}

function needsRestart() {
  return !!draft && saved.revision !== "new" && requiresRestart(saved.config, draft, restartPending);
}
async function write(path, body, message, onSaved) {
  if (refreshPending || conflict) return;
  await perform(path === "test" ? "正在测试已保存的目标…" : "正在保存…", async () => {
    const restart = path === "config" && needsRestart();
    const result = await api(path, body);
    if ($("dialog").open) closeDialog();
    if (path === "config") {
      if (saved.revision !== "new") rememberRestart(restart);
      saved.config = clone(draft);
      conflict = false;
    }
    // A successful credential save binds the draft even if the subsequent read fails.
    onSaved?.();
    refreshPending = true;
    let text = path === "credentials" ? message : result.message || message;
    if (path === "config" && !restartPending) text += "可用 list_connections 核对生效版本。";
    if (path === "test") text = `${body.connection} / ${body.database} · ${text}`;
    try {
      adopt(await readState());
    } catch (error) {
      render();
      feedback(`${text} 刷新失败，暂不能再次提交。${errorText(error)}`, "warn");
      return;
    }
    render();
    feedback(text);
  });
}

function theme(mode) {
  const restoreFocus = $("#theme").contains(document.activeElement);
  document.documentElement.dataset.theme = mode;
  $("#theme").replaceChildren(...[["auto", "自动"], ["light", "浅色"], ["dark", "深色"]].map(([key, label]) => {
    const node = button(label, () => theme(key), "", key);
    node.setAttribute("aria-pressed", String(mode === key));
    node.setAttribute("aria-label", label);
    node.title = key === "auto" ? "跟随系统外观" : label;
    return node;
  }));
  if (restoreFocus) $("#theme [aria-pressed=true]").focus({ preventScroll: true });
}
function discard() {
  confirmAction("放弃所有草稿？", "连接、模板和基础设置将恢复为本机保存的版本。已写入的凭据不会回退。",
    "放弃并刷新", () => refresh(true));
}
function status() {
  const pending = dirty();
  const restart = needsRestart();
  const state = conflict ? "版本冲突" : refreshPending ? "待刷新" : pending ? (restart ? "保存后需重启" : "未保存") : saved.revision === "new" ? "尚未创建配置" : "已保存 · " + saved.revision.slice(0,8);
  const submit = button(conflict && pending ? "核对草稿" : "预览并保存", review, "primary");
  submit.disabled = (!pending && (conflict || saved.revision !== "new")) || refreshPending;
  const reload = iconButton("刷新本机状态，保留草稿", () => refresh(), "refresh");
  const area = $("#actions");
  area.replaceChildren(div(`status ${pending || refreshPending ? "pending" : ""}`, state), reload);
  if (pending) area.append(button("放弃修改", discard, "quiet"));
  area.append(submit);
  const warning = $("#conflict");
  warning.replaceChildren();
  if (restartPending) warning.append(banner(restartMessage, "warn", button("已核对版本", () => {
    rememberRestart(false);
    status();
  })));
  if (conflict) warning.append(banner(pending
    ? "本机状态有变化。草稿已保留，请核对修改。若刷新后仍有冲突，请记下改动，放弃草稿后重新编辑。"
    : "请重新读取本机状态，再继续操作。", "warn", button("重新读取", () => refresh())));
  else if (refreshPending) warning.append(banner("上次操作已成功。请刷新本机状态后再继续。", "warn", button("重新读取", () => refresh())));
}
function changed() {
  status();
  updateDetails?.();
  // A related control can resolve the problem, e.g. raising the maximum timeout.
  if (activeIssue) {
    const { err, notice } = activeIssue;
    const stillInvalid = validate(draft, saved.builtins, saved.credentials)
      .some(issue => issue.page === err.page && issue.id === err.id && issue.field === err.field && issue.message === err.message);
    if (!stillInvalid) {
      notice.remove();
      activeIssue = undefined;
    }
  }
}
function go(page, id = null) {
  route = { page, id };
  feedback("");
  render();
  window.scrollTo(0, 0);
  $("h1").focus({ preventScroll: true });
}
function render() {
  const { page, id } = route;
  const [title] = pages[page];
  if (id !== null && !get(page === "profiles" ? profiles() : draft.connections, id)) route.id = null;
  const counts = {
    connections: Object.keys(draft.connections).length,
    profiles: Object.keys(profiles()).length, credentials: saved.credentials.length
  };
  $("nav").replaceChildren(...Object.entries(pages).map(([key, [label, glyph]]) => {
    const node = button(label, () => go(key), "", glyph);
    if (counts[key] != null) node.append(el("span", "count", counts[key]));
    if (key === page) node.setAttribute("aria-current", "page");
    return node;
  }));
  const path = $("#path");
  const name = el("h1", "", route.id ?? title);
  name.tabIndex = -1;
  path.replaceChildren();
  if (route.id !== null) path.append(button(title, () => go(page), "quiet back", "back"));
  path.append(name);
  $("#activation").textContent = saved.activation;
  updateDetails = undefined;
  activeIssue = undefined;
  const views = {
    connections: route.id ? connectionEditor : connectionList,
    profiles: route.id ? profileEditor : profileList,
    settings: settingsPage, credentials: credentialList
  };
  $("#page").replaceChildren(views[page]());
  changed();
}
function showErrors(errors) {
  const list = div("issues");
  for (const err of errors) {
    const source = [pages[err.page][0], err.id].filter(Boolean).join(" / ");
    list.append(button(div("", strong(source), note(err.message)), () => {
      closeDialog();
      go(err.page, err.id);
      const group = $(`[data-field="${err.field}"]`);
      if (group) {
        const field = group.closest(".field") ?? group;
        const notice = banner(err.message, "error");
        notice.role = "alert";
        field.after(notice);
        const control = group.matches("input, select, textarea") ? group : group.querySelector("input, button, select");
        activeIssue = { err, notice };
        field.scrollIntoView({ block: "center" });
        control?.focus({ preventScroll: true });
      } else feedback(err.message, "error");
    }, "issue", "right"));
  }
  modal(`有 ${errors.length} 项需要调整`, list, "返回编辑", closeDialog);
}
function diffBlock(diff) {
  const list = div("changes");
  if (diff.added.length) list.append(div("gained", strong("新增权限　"), diff.added.join("、")));
  if (diff.removed.length) list.append(div("removed", strong("移除权限　"), diff.removed.join("、")));
  for (const detail of diff.details) list.append(div(diff.risks.includes(detail) ? "gained" : "", detail));
  for (const risk of diff.risks) if (!diff.details.includes(risk)) list.append(div("gained", risk));
  return list;
}
function targetDiff(diff) {
  const change = diff.from === diff.to ? diff.to : `${diff.from || "未列入"} → ${diff.to || "移除"}`;
  return div("change-row", div("wrap", icon("db"), strong(`${diff.connection} / ${diff.database}`), code(change)), diffBlock(diff));
}
function riskNote(input) {
  const policies = Array.isArray(input) ? input : [input];
  const execution = policies.some(p => p.permissions.includes("EXECUTE"));
  const deployment = policies.some(p => hasDeployment(p.permissions));
  if (!execution && !deployment) return null;
  const advice = [];
  if (policies.some(p => p.permissions.includes("EXECUTE") && hasDeployment(p.permissions)))
    advice.push("同一模板允许部署和执行，可通过修改过程或其依赖间接写入。");
  if (execution) advice.push("过程内部写入不受直接 DML 的行数上限和 WHERE 要求限制。");
  if (deployment) advice.push("部署变更可能影响已有对象和业务行为，请核对目标架构。");
  if (execution || policies.some(p => p.permissions.includes("TRIGGER")))
    advice.push("事务回滚和数据库备份无法撤回已发送的消息或外部调用。");
  return banner(advice.join(""), "warn");
}
function configurationChanges() {
  const base = saved.config;
  const list = div("summary");
  function row(label, old, value) {
    if (equal(old, value) || (old == null && (value === "" || (Array.isArray(value) && !value.length)))) return;
    const repr = val => typeof val === "boolean" ? (val ? "开启" : "关闭") :
      Array.isArray(val) ? val.join("、") || "空" : String(val || "空");
    list.append(div("kv", strong(label), div("", old == null ? repr(value) : `${repr(old)} → ${repr(value)}`)));
  }
  row("工具组", base.toolGroups, draft.toolGroups);
  row("响应格式", base.response.format, draft.response.format);
  row("记录 SQL", base.logging.logSql, draft.logging.logSql);
  if (!base.logging.logSql && draft.logging.logSql) list.append(banner("SQL 文本可能包含敏感内容，请确认日志访问范围。", "warn"));
  for (const [key, spec] of Object.entries(limits)) row(spec[0], base.limits[key], draft.limits[key]);
  for (const [key, spec] of Object.entries(logging)) row(spec[0], base.logging[key], draft.logging[key]);
  for (const kind of ["connections", "profiles"]) {
    for (const id of union(base[kind], draft[kind])) {
      const old = get(base[kind], id);
      const now = get(draft[kind], id);
      if (equal(old, now)) continue;
      const what = kind === "profiles" ? "模板" : "连接";
      const verb = !now ? "移除" : !old ? "新增" : "修改";
      list.append(div("change-title", strong(`${verb}${what} · ${id}`)));
      if (kind === "profiles") {
        if (now) {
          row("名称", old?.name, now.name);
          list.append(diffBlock(policyChanges(old, now)));
        }
      } else if (now) {
        row("服务器", old?.server, now.server);
        row("凭据", old?.credentialId, now.credentialId);
        row("说明", old?.description, now.description);
        row("标签", old?.tags, now.tags);
        row("连接意图", old?.driver.applicationIntent, now.driver.applicationIntent);
        row("加密", old?.driver.encrypt, now.driver.encrypt);
        row("信任服务器证书", old?.driver.trustServerCertificate, now.driver.trustServerCertificate);
        if (!now.driver.encrypt || now.driver.trustServerCertificate)
          list.append(banner("当前连接未要求加密或跳过了证书验证。", "warn"));
      }
    }
  }
  return list;
}
function review() {
  if (!saved || busy || (!dirty() && saved.revision !== "new") || refreshPending || $("dialog").open) return;
  const errors = validate(draft, saved.builtins, saved.credentials);
  if (errors.length && !conflict) return showErrors(errors);
  const affected = impacts(saved.config, draft, saved.builtins);
  const risky = affected.filter(item => item.risks.length);
  const restart = saved.revision !== "new" && needsRestart();
  const body = div("stack");
  if (conflict) body.append(banner("版本已变更。本次预览以打开时的配置为基准，不能提交。", "warn"));
  if (restart) body.append(banner(restartMessage, "warn"));
  if (risky.length) body.append(banner(`${risky.length} 个库有新增能力、放宽限制或连接目标变化，请逐项核对。`, "warn"));
  if (affected.length) {
    body.append(el("h3", "", `影响 ${affected.length} 个数据库`), div("summary", affected.map(targetDiff)));
    const policies = affected.filter(x => x.to).map(x => get(profiles(), x.to)).filter(Boolean);
    const warning = riskNote(policies);
    if (warning) body.append(warning);
  }
  body.append(el("h3", "", "配置变更"), dirty() ? configurationChanges() : note("使用默认设置创建配置，暂不开放任何数据库。"));
  if (!restart) body.append(banner(saved.activation));
  if (conflict) return modal("核对草稿", body, "返回", closeDialog);
  modal("保存前确认", body, risky.length ? "确认变更并保存" : "保存配置",
    () => write("config", { config: draft, revision: saved.revision }, "配置已保存。"), risky.length > 0);
}
function idDialog(title, existing, accept, { initial = "", database = false, hint = "", fields = [] } = {}) {
  const id = input(initial, null, database ? "数据库名称" : "输入唯一 ID");
  const content = div("stack", field(database ? "数据库名称" : "标识（ID）", id, database ? "按实际库名填写，区分调用时的大小写。" : idHint),
    ...fields, hint && note(hint));
  modal(title, content, "确定", () => {
    const error = keyError(id.value, existing, database);
    if (error) { modalError(error); id.focus(); return; }
    closeDialog();
    accept(id.value);
  });
  id.select();
}
function addEntry(page, source) {
  const isProfile = page === "profiles";
  const title = (source ? "复制" : "新增") + (isProfile ? "权限模板" : "连接");
  const map = isProfile ? profiles() : draft.connections;
  idDialog(title, Object.keys(map), id => {
    const value = source ? clone(get(map, source)) : isProfile ? blankProfile(id) : blankConnection();
    if (source && isProfile) value.name = `${value.name || source} 副本`;
    draft[page] = { ...draft[page], [id]: value };
    go(page, id);
  }, { initial: source ? `${source}-copy` : "", hint: source ? isProfile ?
    "副本可独立编辑，不会自动替换任何数据库的模板。" : "副本会沿用服务器、凭据引用、库清单与模板，请核对后再保存。" : "" });
}
function renameEntry() {
  const { page, id } = route;
  const isProfile = page === "profiles";
  const others = Object.keys(isProfile ? profiles() : draft.connections).filter(x => x !== id);
  idDialog(isProfile ? "修改模板 ID" : "修改连接 ID", others, value => {
    if (isProfile) renameProfile(draft, id, value);
    else draft.connections = rename(draft.connections, id, value);
    go(page, value);
  }, { initial: id, hint: isProfile ? "同步更新所有引用此模板的数据库。" : "外部调用需要改用新的连接 ID。" });
}
function removeEntry(page, id) {
  const isProfile = page === "profiles";
  const used = isProfile ? usages(draft, id) : [];
  if (used.length) {
    modal("模板仍被使用", div("stack", note("请先为以下数据库选择其他模板。"), targetLinks(used)), "返回", closeDialog);
    return;
  }
  confirmAction(`移除${isProfile ? "模板" : "连接"}“${id}”？`,
    isProfile ? "保存后将移除此自定义模板。" : "保存后将从配置中移除此连接及其库清单。数据库和凭据会保留。", "移除", () => {
      delete draft[page][id];
      go(page);
    });
}
function editActions(isBuiltin = false) {
  const { page, id } = route;
  return actions(!isBuiltin && button("改 ID", renameEntry, "quiet", "edit"),
    button(isBuiltin ? "复制为自定义模板" : "复制", () => addEntry(page, id), isBuiltin ? "primary" : "", "copy"),
    !isBuiltin && iconButton("移除", () => removeEntry(page, id), "remove", "red"));
}
function focusDatabase(name) {
  const row = [...document.querySelectorAll(".database")].find(node => node.dataset.db === name);
  const picker = row?.querySelector("select");
  picker?.scrollIntoView({ block: "center" });
  picker?.focus({ preventScroll: true });
}
function targetLinks(items) {
  return div("wrap", items.map(({ connection, database }) =>
    button(`${connection} / ${database}`, () => {
      if ($("dialog").open) closeDialog();
      go("connections", connection);
      focusDatabase(database);
    }, "link", "db")));
}

function credentialForm(id, assignTo) {
  if (refreshPending || conflict) return feedback("请刷新本机状态并解决配置冲突后再管理凭据。", "warn");
  const updating = id !== undefined;
  const connection = assignTo && get(draft.connections, assignTo);
  const missing = connection?.credentialId && !has(saved.credentials, connection.credentialId);
  const key = input(id ?? (missing ? connection.credentialId : ""), null, "凭据 ID");
  key.disabled = updating;
  const user = input("", null, "输入登录名");
  const password = input("", null, "输入密码", "password");
  password.autocomplete = "new-password";
  const impact = div("credential-impact");
  impact.setAttribute("aria-live", "polite");
  const confirm = el("input");
  confirm.type = "checkbox";
  let reviewedId;
  function showReferences() {
    reviewedId = key.value;
    confirm.checked = false;
    impact.replaceChildren();
    if (!updating && keyError(reviewedId, saved.credentials)) return;
    const links = credentialReferences(saved.config, draft, reviewedId);
    if (links.saved.length) {
      const message = `保存凭据后，${links.saved.length} 条已保存的连接会使用新登录信息，无需再保存配置。`;
      impact.append(banner(message + "\n" + links.saved.join("、"), "warn"),
        el("label", "check", confirm, "我已核对受影响的连接"));
    }
    if (links.draftOnly.length) impact.append(note(`另有草稿引用此凭据 · ${links.draftOnly.join("、")}`));
  }
  key.addEventListener("input", showReferences);
  showReferences();
  const body = div("stack",
    field("凭据 ID", key, updating ? "ID 保持不变，请重新填写用户名和密码。" : idHint),
    field("用户名", user), field("密码", password), impact,
    note("凭据单独写入本机加密凭据库，保存后无法在这里查看。放弃配置草稿不会撤销此操作。"));
  modal(updating ? "更新凭据" : "新增凭据", body, updating ? "立即更新" : "保存凭据", () => {
    const value = key.value;
    const error = !updating && keyError(value, saved.credentials);
    if (error) { modalError(error); key.focus(); return; }
    if (!user.value.trim()) { modalError("请输入用户名。"); user.focus(); return; }
    if (!password.value) { modalError("请输入密码。"); password.focus(); return; }
    if (value !== reviewedId) showReferences();
    if (confirm.isConnected && !confirm.checked) {
      modalError("请先核对已保存的连接，再勾选确认。");
      confirm.focus();
      return;
    }
    const body = { id: value, userName: user.value, password: password.value,
      revision: saved.revision, vaultRevision: saved.vaultRevision, mode: updating ? "update" : "create" };
    password.value = "";
    const bind = connection && fold(connection.credentialId) !== fold(value);
    const message = "凭据已保存到本机。" + (bind ? "已在草稿中选中，请保存配置以更新连接。" : "");
    write("credentials", body, message, () => {
      if (!updating) saved.credentials.push(value);
      if (bind) connection.credentialId = value;
    });
  }, updating);
}
function removeCredential(id) {
  if (refreshPending || conflict) return feedback("请刷新本机状态并解决配置冲突后再管理凭据。", "warn");
  const refs = credentialReferences(saved.config, draft, id);
  const linked = [...refs.saved, ...refs.draftOnly];
  if (linked.length) {
    modal("凭据仍被使用", note(`已保存的配置或草稿中仍有连接引用此凭据：${linked.join("、")}。请先更换凭据并保存配置。`), "返回", closeDialog);
    return;
  }
  modal(`移除凭据“${id}”？`, note("这会立即从本机凭据库删除登录信息，无法通过放弃草稿恢复。"),
    "立即移除", () => write("credentials/delete",
      { id, revision: saved.revision, vaultRevision: saved.vaultRevision }, "凭据已移除。"), true);
}
function credentialList() {
  function showConnection(key) {
    go("connections", key);
    const picker = $("[data-field=credentialId]");
    picker.scrollIntoView({ block: "center" });
    picker.focus({ preventScroll: true });
  }
  const add = button("新增凭据", () => credentialForm(), "primary", "add");
  const rows = saved.credentials.map(id => {
    const used = references(draft, id);
    const past = references(saved.config, id).filter(key => !used.includes(key));
    return div("record", div("symbol teal", icon("key")), div("flex",
      el("h3", "", id), used.length ? div("wrap", used.map(key => button(key, () => showConnection(key), "link"))) : note("草稿中未引用"),
      past.length ? note(`保存前仍被引用 · ${past.join("、")}`) : null),
    actions(button("更新", () => credentialForm(id), "", "edit"), iconButton(`移除 ${id}`, () => removeCredential(id), "remove", "red")));
  });
  return div("stack",
    div("lead", note("凭据独立保存。多条连接可以共享同一个 ID，更新后会一起使用新的登录信息。"), add),
    rows.length ? div("records", rows) : empty("key", "还没有凭据", "先添加一个 SQL Server 登录账号，再为连接选择对应的 ID。"),
    banner("列表只显示 ID。凭据操作立即写入本机加密凭据库，不随配置草稿一起撤销。"));
}
function empty(glyph, title, text) {
  return div("empty", div("symbol", icon(glyph)), el("h2", "", title), note(text));
}
function onboarding() {
  const available = saved.credentials.length > 0;
  function step(glyph, title, text, action, done) {
    return div(`step ${done ? "done" : ""}`, div("symbol", icon(done ? "check" : glyph)),
      div("flex", el("h3", "", title), note(text)), action);
  }
  return div("setup",
    div("setup-intro", el("h2", "", "连接第一个数据库"),
      note("每条连接绑定服务器和凭据。只有列出的数据库可用，每个库单独选择权限模板。")),
    div("steps",
      step("key", available ? `已有 ${saved.credentials.length} 个凭据` : "保存登录凭据", "凭据加密保存在本机，配置只引用 ID。",
        available ? button("管理凭据", () => go("credentials"), "quiet") : button("新增凭据", () => credentialForm(), "primary", "add"), available),
      step("server", "设置连接和库清单", "新添加的库默认使用内置只读模板。",
        button("新增连接", () => addEntry("connections"), available ? "primary" : "", "add")),
      step("test", "保存后测试", "确认权限变化并保存，再逐库测试连接。")),
    div("setup-links", button("查看权限模板", () => go("profiles"), "link", "shield"),
      button("配置工具与限额", () => go("settings"), "link", "sliders")));
}
function summaryBadges(p) {
  if (!p) return badge("模板无效", "danger-text");
  const active = p.permissions;
  const write = hasWrite(active);
  const exec = active.includes("EXECUTE");
  const deploy = hasDeployment(active);
  return div("wrap",
    !write && !exec && !deploy && badge(active.length ? "只读" : "未授权", "safe"),
    write && badge("数据修改", "caution"), exec && badge("过程调用", "caution"),
    deploy && badge("受控部署", "caution"), p.linkedReadServers?.length ? badge("链接读取") : null);
}
function connectionList() {
  const entries = Object.entries(draft.connections);
  if (!entries.length) return onboarding();
  const table = div("records");
  const search = input("", filter, "搜索连接、地址、标签或库名", "search");
  search.setAttribute("aria-label", "筛选连接");
  const all = profiles();
  function filter() {
    const query = fold(search.value);
    const rows = [];
    for (const [id, c] of entries) {
      const names = Object.keys(c.databases);
      if (![id, c.server, c.credentialId, c.description, ...c.tags, ...names].some(x => fold(x).includes(query))) continue;
      const bindings = names.map(db => get(all, profileId(c.databases[db])));
      const capabilities = bindings.some(p => !p) ? null : {
        permissions: bindings.flatMap(p => p.permissions), linkedReadServers: bindings.flatMap(p => p.linkedReadServers ?? [])
      };
      const dirtyHere = !equal(get(saved.config.connections, id), c);
      const open = () => go("connections", id);
      rows.push(div("record connection",
        div("symbol", icon("server")),
        div("flex", div("wrap", button(id, open, "name"), dirtyHere && badge("草稿"),
          c.tags.map(t => badge(t))),
        div("meta", code(c.server || "待填写地址"), el("span", "", icon("key"), c.credentialId || "待选凭据"),
          c.credentialId && !has(saved.credentials, c.credentialId) ? badge("本机缺少凭据", "caution") : null),
        c.description && note(c.description)),
        div("scope", strong(`${names.length} 个库`), names.length ? summaryBadges(capabilities) : note("待添加")),
        actions(iconButton(`复制 ${id}`, () => addEntry("connections", id), "copy"),
          iconButton(`编辑 ${id}`, open, "right"))));
    }
    table.replaceChildren(...(rows.length ? rows : [empty("search", "未找到匹配连接", "试试其他名称、标签或服务器地址。")]));
  }
  filter();
  return div("stack", div("lead", div("search", icon("search"), search),
    button("新增连接", () => addEntry("connections"), "primary", "add")),
  div("", heading(`${entries.length} 条连接 · ${targets(draft).length} 个数据库`), table),
  note("选择连接查看库清单与测试入口。每次调用都需要指定连接 ID 和数据库。"));
}
function dbDialog(connection, name, copy = false) {
  const c = draft.connections[connection];
  const from = name && c.databases[name];
  const renaming = Boolean(name && !copy);
  const model = from ? clone(from) : { profile: "readonly", extensions: [] };
  const options = Object.entries(profiles()).map(([id, p]) => [id, profileLabel(id, p)]);
  const fields = renaming ? [] : [field("权限模板", select(profileId(model), options, value => { model.profile = value; }))];
  const title = renaming ? "修改库名" : copy ? "复制数据库配置" : "添加数据库";
  idDialog(title, Object.keys(c.databases).filter(key => !renaming || key !== name), id => {
    c.databases = renaming ? rename(c.databases, name, id) : { ...c.databases, [id]: model };
    render();
    focusDatabase(id);
  }, { initial: name ?? "", database: true, fields, hint: "仅修改允许访问的库清单，不会创建、重命名或复制实际数据库。" });
}
function profileLabel(id, profile) {
  return profile.name && profile.name !== id ? `${profile.name} · ${id}` : id;
}
function databaseRow(id, c, name, db, updaters, all, options) {
  const picker = select(profileId(db), options, value => { db.profile = value; changed(); });
  picker.setAttribute("aria-label", `${name} 的权限模板`);
  const description = div("db-scope");
  const test = button("测试连接", () => {
    if (!canTest(saved.config, draft, saved.builtins, id, name) || conflict || refreshPending) return;
    write("test", { connection: id, database: name, revision: saved.revision }, "连接测试成功。");
  }, "", "test");
  const state = el("span", "note");
  let shownProfile;
  updaters.push(eligible => {
    const key = profileId(db);
    if (shownProfile !== key) {
      shownProfile = key;
      const p = get(all, key);
      description.replaceChildren(summaryBadges(p));
      if (p) description.append(button("查看模板", () => go("profiles", key), "link"));
    }
    const disabled = conflict || refreshPending || !eligible(name);
    const message = disabled ? (conflict || refreshPending ? "刷新后可测试" : "保存后可测试") : "测试已保存目标";
    if (test.disabled !== disabled) test.disabled = disabled;
    if (state.textContent !== message) state.textContent = message;
  });
  const remove = () => confirmAction(`从连接移除“${name}”？`, "保存后，此连接将无法再访问该库。实际数据库不受影响。", "移除", () => {
    delete c.databases[name];
    render();
  });
  const row = div("database", div("db-name", icon("db"), el("h3", "", name),
    actions(iconButton(`修改库名 ${name}`, () => dbDialog(id, name), "edit"),
      iconButton(`复制 ${name} 的配置`, () => dbDialog(id, name, true), "copy"),
      iconButton(`移除 ${name}`, remove, "remove", "red"))),
  div("db-options",
    div("", field("权限模板", picker), description),
    el("fieldset", "extensions", el("legend", "caption", "低代码扩展"),
      extensions.map(([key, label]) => choice(db, "extensions", key, label))),
    div("test", test, state)));
  row.dataset.db = name;
  return row;
}
function connectionEditor() {
  const id = route.id;
  const c = current();
  const updaters = [];
  const all = profiles();
  const options = Object.entries(all).map(([key, p]) => [key, profileLabel(key, p)]);
  const driverWarning = div("");
  const attach = button("新增凭据", () => credentialForm(undefined, id), "quiet", "add");
  const credentials = select(c.credentialId, saved.credentials.map(key => [key, key]),
    value => { c.credentialId = value; changed(); }, "请选择已保存的凭据");
  const intent = select(c.driver.applicationIntent, intents.map(([key, title]) => [key, `${title} · ${key}`]),
    value => { c.driver.applicationIntent = value; changed(); });
  const dbs = Object.entries(c.databases);
  const list = mark(section(heading(`数据库 · ${dbs.length}`, button("添加数据库", () => dbDialog(id), "", "add")),
    !draft.toolGroups.includes("lowcode") && note("基础设置中的低代码工具组未启用。可以预先选择扩展，启用工具组后才可使用。"),
    dbs.length ? div("db-list", dbs.map(([name, db]) => databaseRow(id, c, name, db, updaters, all, options))) :
      banner("请添加至少一个数据库，未列出的库不可访问。新增库默认使用只读模板。")), "databases");
  updateDetails = () => {
    driverWarning.replaceChildren();
    if (!c.driver.encrypt || c.driver.trustServerCertificate)
      driverWarning.append(banner("关闭加密或跳过证书验证可能暴露登录信息，请核对服务器安全设置。", "warn"));
    const eligible = connectionTestEligibility(saved.config, draft, saved.builtins, id);
    updaters.forEach(update => update(eligible));
  };
  return div("stack", section(heading("连接信息", editActions()),
    div("grid two", textField(c, "server", "服务器", "主机名,端口 或 主机名\\实例名", "只填服务器地址，最长 256 个字符。"),
      div("credential-picker", field("凭据 ID", mark(credentials, "credentialId")), attach),
      textField(c, "description", "说明", "可选，描述此连接的用途", null, "multiline"),
      listField(c, "tags", "标签", "每行一个标签", "只用于识别和筛选，不参与授权。"))),
  list,
  section("驱动设置",
    div("grid two", field("连接意图", intent, "用于连接路由，实际操作仍受模板与数据库账号权限限制。"),
      div("switches", toggle(c.driver, "encrypt", "加密连接"),
        toggle(c.driver, "trustServerCertificate", "信任服务器证书", "跳过证书链校验"))), driverWarning));
}

function profileList() {
  function rows(map, builtin) {
    return div("records", Object.entries(map).map(([id, p]) => {
      const count = usages(draft, id).length;
      const open = () => go("profiles", id);
      return div("record profile", div("symbol", icon("shield")),
        div("flex", div("wrap", button(p.name || id, open, "name"),
          !builtin && !equal(p, get(saved.config.profiles, id)) && badge("草稿")),
        div("meta", code(id), `${p.permissions.length} 项权限 · ${count} 个库`)),
        summaryBadges(p),
        actions(iconButton(`复制模板 ${id}`, () => addEntry("profiles", id), "copy"), iconButton(`查看 ${id}`, open, "right")));
    }));
  }
  const custom = Object.keys(draft.profiles);
  return div("stack",
    div("lead", note("模板按库引用。修改共享模板会影响所有引用它的库，保存前可逐库核对。"),
      button("新增模板", () => addEntry("profiles"), "primary", "add")),
    div("", heading("内置模板", note("只读，可复制后编辑")), rows(saved.builtins, true)),
    div("", heading("自定义模板"), custom.length ? rows(draft.profiles, false) :
      note("还没有自定义模板。可以从空模板开始，或复制一个内置模板。")));
}
function profileEditor() {
  const id = route.id;
  const builtin = Object.hasOwn(saved.builtins, id);
  const p = get(profiles(), id);
  const used = usages(draft, id);
  const changes = div("");
  const risk = div("");
  const totals = el("span", "note");
  const permissionsPanel = section(heading("SQL Server 操作权限", totals),
    note("权限仅限制 MCP 可直接发起的操作，不会修改 SQL Server 账号的授权。"));
  for (const [title, entries] of groups) {
    const options = entries.map(([key, name]) => choice(p, "permissions", key, name, code(key), permissions));
    const box = el("fieldset", "permission-group", el("legend", "", title), div("permission-grid", options));
    if (title === "业务过程") {
      box.append(div("grid two", listField(p, "allowedProcedures", "指定过程", "dbo.SampleProcedure", "每行一个架构.过程名，区分大小写。"),
        listField(p, "procedureSchemas", "允许调用的架构", "每行一个架构", "允许调用整个架构的过程。两份清单任一匹配即可。")));
    }
    if (title === "受控部署")
      box.append(note("模块仅支持受控变更。删除表、清空表、删除列不在授权范围内。"));
    permissionsPanel.append(box);
  }
  const fields = el("fieldset", "stack editor-fields",
    builtin ? null : section("基本信息", textField(p, "name", "模板名称", "用于界面展示")),
    permissionsPanel,
    section("MCP 执行保护",
      div("grid two", listField(p, "allowedSchemas", "允许部署的架构", "dbo", "每行一个。允许部署时至少填一个架构。"),
        numeric(p, "maxAffectedRows", affected)),
      div("switches", toggle(p, "requireWhere", switches.requireWhere, "适用于 UPDATE、DELETE，不限制普通 INSERT。"),
        toggle(p, "allowTempBatch", switches.allowTempBatch, "允许受控临时表诊断。"))),
    section("读取范围与诊断",
      div("switches", toggle(p, "allowCrossDatabase", switches.allowCrossDatabase, "读取仍受目标库范围和权限约束。"),
        toggle(p, "allowDmvQueries", switches.allowDmvQueries), toggle(p, "allowServerLevelDmv", switches.allowServerLevelDmv, "需要同时开启 DMV 查询。")),
      listField(p, "linkedReadServers", "允许只读 OPENQUERY 的链接服务器", "每行一个链接服务器名",
        "留空即禁止。名称区分大小写，最多 128 个字符，不支持 *。远端库范围由链接服务器的登录权限决定。")));
  fields.disabled = builtin;
  updateDetails = () => {
    totals.textContent = `已选 ${p.permissions.length} / ${permissions.length}`;
    risk.replaceChildren();
    const warning = riskNote(p);
    if (warning) risk.append(warning);
    if (p.permissions.includes("EXECUTE") && !p.allowedProcedures.length && !p.procedureSchemas.length)
      risk.append(banner("请填写过程清单或过程架构。", "warn"));
    if (p.allowServerLevelDmv && !p.allowDmvQueries) risk.append(banner("服务器级 DMV 需要先开启 DMV 查询。", "warn"));
    changes.replaceChildren();
    if (builtin) return;
    const before = get(saved.config.profiles, id);
    if (!equal(before, p)) {
      const diff = policyChanges(before, p);
      changes.append(diffBlock(diff));
      if (used.length && diff.risks.length)
        changes.prepend(banner(`本次可能扩大 ${used.length} 个库的操作范围。`, "warn"));
    }
  };
  return div("stack",
    section(heading(builtin ? p.name || id : "引用范围", editActions(builtin)),
      builtin && note("内置模板不可修改。复制后可单独编辑，并在连接中为数据库指定新模板。"),
      used.length ? div("references", strong(`${used.length} 个库引用此模板`), targetLinks(used)) : note("当前没有数据库引用此模板。"),
      changes, risk),
    fields);
}
function settingsPage() {
  const cfg = draft;
  const format = select(cfg.response.format, formats.map(([key, text]) => [key, `${text} · ${key}`]),
    value => { cfg.response.format = value; changed(); });
  const entries = tools.map(([id, name, hint]) => {
    const node = choice(cfg, "toolGroups", id, name, hint);
    if (id === "core") node.querySelector("input").disabled = true;
    return node;
  });
  const warning = div("");
  updateDetails = () => {
    warning.replaceChildren();
    if (cfg.logging.logSql) warning.append(banner("日志中的 SQL 文本可能包含敏感信息，请限制日志访问范围。", "warn"));
  };
  const numbers = Object.entries(limits).map(([key, spec]) => numeric(cfg.limits, key, spec));
  return div("stack",
    mark(section(heading("工具组", note(`配置版本 ${cfg.configVersion}`)), div("permission-grid", entries),
      note("通用核心为必选项。开启低代码工具后，还需要在连接中按库选择扩展。")), "toolGroups"),
    section("返回量限制", div("grid three", numbers.slice(0, 6))),
    section("超时", div("grid two", numbers.slice(6))),
    section("日志", div("switches", toggle(cfg.logging, "logSql", "记录 SQL 文本")), warning,
      div("grid two", Object.entries(logging).map(([key, spec]) => numeric(cfg.logging, key, spec)))),
    section("响应", field("结果格式", format)),
    banner(saved.activation));
}
async function start() {
  const startup = $("#startup");
  try {
    const token = new URLSearchParams(location.hash.slice(1)).get("token");
    if (location.hash) history.replaceState(null, "", location.pathname);
    if (token) {
      csrf = (await api("session", { token })).csrf;
      rememberRestart(false);
    } else {
      try { restartPending = sessionStorage.getItem(restartKey) === "1"; } catch { /* optional */ }
    }
    adopt(await readState(), true);
    theme("auto");
    render();
    startup.hidden = true;
    $("#app").hidden = false;
  } catch (error) {
    startup.replaceChildren(div("failure", icon("shield"), el("h1", "", "无法打开本地管理"), note(errorText(error)),
      button("重新读取", start, "primary", "refresh")));
  }
}
if (typeof document !== "undefined") {
  $("#page").addEventListener("input", event => {
    if (event.target.type !== "search") feedback("");
  });
  $("dialog").addEventListener("cancel", event => { event.preventDefault(); cancelDialog(); });
  window.addEventListener("beforeunload", event => {
    if (dirty() || modalEdited || busy) {
      event.preventDefault();
      event.returnValue = true;
    }
  });
  document.addEventListener("keydown", event => {
    if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "s") {
      event.preventDefault();
      review();
    }
  });
  start();
}
