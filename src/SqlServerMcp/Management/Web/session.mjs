import { allProfiles, clone, equal, reconcile, requiresRestart } from "./model.mjs";

const restartKey = "sql-mcp.restart-pending";

export function errorText(error) {
  return error instanceof ApiError ? error.message : "无法连接本机管理服务，请检查服务状态后重试。";
}
class ApiError extends Error {}
class StateConflict extends ApiError {}
async function api(path, body, csrf) {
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

// Keep the saved snapshot, editable config and session separate. Only config goes to /api/config.
export function createSession(onWriteSettled = () => {}) {
  let csrf;
  const session = {
    saved: null, draft: null, busy: false, conflict: false, refreshPending: false, restartPending: false,
    get blocked() { return this.conflict || this.refreshPending; },
    dirty: () => session.draft && !equal(session.draft, session.saved.config),
    profiles: () => allProfiles(session.draft, session.saved.builtins),
    open, refresh, write, needsRestart, rememberRestart
  };

  async function open(token) {
    if (token) {
      await api("session", { token });
      rememberRestart(false);
    } else {
      try { session.restartPending = sessionStorage.getItem(restartKey) === "1"; } catch { /* optional */ }
    }
    await readState(true);
  }

  async function readState(replace = false) {
    const { csrf: nextCsrf, ...state } = await api("state");
    if (!nextCsrf || !state.revision || !state.vaultRevision || !state.config || !state.builtins || !Array.isArray(state.credentials))
      throw new ApiError("管理数据不完整，请重新读取。");
    if (state.config.configVersion !== 1) throw new ApiError("配置版本不兼容，请更新管理界面。");
    csrf = nextCsrf;
    const { saved, draft } = session;
    if (saved && saved.revision !== "new" && requiresRestart(saved.config, state.config))
      rememberRestart(true);
    Object.assign(session, reconcile(saved, draft, state, replace));
    session.refreshPending = false;
  }

  function rememberRestart(pending) {
    session.restartPending = pending;
    try {
      if (pending) sessionStorage.setItem(restartKey, "1");
      else sessionStorage.removeItem(restartKey);
    } catch { /* In-memory notice still survives navigation if storage is blocked. */ }
  }

  function needsRestart() {
    const { draft, saved, restartPending } = session;
    return !!draft && saved.revision !== "new" && requiresRestart(saved.config, draft, restartPending);
  }

  async function run(task) {
    if (session.busy) return;
    session.busy = true;
    try {
      return await task();
    } finally {
      session.busy = false;
    }
  }

  function refresh(replace = false) {
    return run(async () => {
      await readState(replace);
      return session.conflict
        ? { message: "配置已在其他位置修改。当前草稿已保留。", kind: "warn" }
        : { message: "已重新读取本机配置。" };
    });
  }

  function write(path, body, message, onSaved) {
    if (session.blocked) return;
    return run(async () => {
      const { saved, draft } = session;
      const restart = path === "config" && needsRestart();
      let result;
      try {
        result = await api(path, body, csrf);
      } catch (error) {
        if (!(error instanceof StateConflict)) throw error;
        onWriteSettled();
        // Refresh the snapshot, never replay the failed operation automatically.
        try {
          await readState();
          return { message: error.message, kind: "warn" };
        } catch (readError) {
          session.conflict = true;
          return { message: `${error.message} ${errorText(readError)}`, kind: "error" };
        }
      }
      onWriteSettled();
      if (path === "config") {
        if (saved.revision !== "new") rememberRestart(restart);
        saved.config = clone(draft);
      }
      // A successful credential save binds the draft even if the subsequent read fails.
      onSaved?.();
      session.refreshPending = true;
      let text = path === "credentials" ? message : result.message || message;
      if (path === "config" && !session.restartPending) text += "可用 list_connections 核对生效版本。";
      if (path === "test") text = `${body.connection} / ${body.database} · ${text}`;
      try {
        await readState();
      } catch (error) {
        return { message: `${text} 刷新失败，暂不能再次提交。${errorText(error)}`, kind: "warn" };
      }
      return { message: text };
    });
  }

  return session;
}
