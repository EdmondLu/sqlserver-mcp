import { pages, restartMessage } from "./settings.mjs";
import { get, validate } from "./model.mjs";
import { createSession, errorText } from "./session.mjs";
import { $, banner, button, createDialogs, createFields, div, el, icon, iconButton, note, strong } from "./forms.mjs";
import { connectionsPage } from "./connections.mjs";
import { profilesPage } from "./profiles.mjs";
import { credentialsPage } from "./credentials.mjs";
import { settingsPage } from "./preferences.mjs";
import { reviewChanges } from "./review.mjs";

const views = { connections: connectionsPage, profiles: profilesPage, credentials: credentialsPage, settings: settingsPage };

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

function block(value, text) {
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

export function start(token) {
  const open = mount();
  return open(token);
}

function mount() {
  const session = createSession(() => {
    if ($("dialog").open) closeDialog();
  });
  const dialogs = createDialogs(session);
  const { closeDialog, cancelDialog, modal, modalError, confirmAction } = dialogs;
  const route = { page: "connections", id: null };
  let updateDetails, activeIssue;
  const ui = {
    session, route, dialogs, fields: createFields(changed),
    go, render, changed, feedback, write,
    onUpdate(callback) { updateDetails = callback; }
  };

  async function perform(label, task) {
    if (session.busy) return;
    block(true, label);
    try {
      const result = await task();
      if (!result) return;
      render();
      feedback(result.message, result.kind);
    } catch (error) {
      if ($("dialog").open) modalError(errorText(error));
      else feedback(errorText(error), "error");
    } finally {
      block(false);
      if (session.saved) changed();
    }
  }

  function refresh(replace = false) {
    return perform("正在刷新…", () => session.refresh(replace));
  }

  function write(path, body, message, onSaved) {
    if (session.blocked) return;
    return perform(path === "test" ? "正在测试已保存的目标…" : "正在保存…",
      () => session.write(path, body, message, onSaved));
  }

  function review() {
    reviewChanges(session, dialogs, showErrors, write);
  }

  function discard() {
    confirmAction("放弃所有草稿？", "连接、模板和基础设置将恢复为本机保存的版本。已写入的凭据不会回退。",
      "放弃并刷新", () => refresh(true));
  }
  function status() {
    const { saved, conflict, refreshPending, restartPending, dirty, needsRestart, rememberRestart } = session;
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
    const { saved, draft } = session;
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
    Object.assign(route, { page, id });
    feedback("");
    render();
    window.scrollTo(0, 0);
    $("h1").focus({ preventScroll: true });
  }
  function render() {
    const { draft, saved, profiles } = session;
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
    $("#page").replaceChildren(views[page](ui));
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

  async function open(token) {
    const startup = $("#startup");
    try {
      await session.open(token);
      theme("auto");
      render();
      startup.hidden = true;
      $("#app").hidden = false;
    } catch (error) {
      startup.replaceChildren(div("failure", icon("shield"), el("h1", "", "无法打开本地管理"), note(errorText(error)),
        button("重新读取", () => open(), "primary", "refresh")));
    }
  }

  $("#page").addEventListener("input", event => {
    if (event.target.type !== "search") feedback("");
  });
  $("dialog").addEventListener("cancel", event => { event.preventDefault(); cancelDialog(); });
  window.addEventListener("beforeunload", event => {
    if (session.dirty() || dialogs.edited || session.busy) {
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
  return open;
}
