import { hasDeployment, hasWrite } from "./settings.mjs";
import { blankConnection, blankProfile, clone, get, rename, renameProfile, usages } from "./model.mjs";
import { $, actions, badge, button, div, iconButton, note } from "./forms.mjs";

export function summaryBadges(p) {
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

export function focusDatabase(name) {
  const row = [...document.querySelectorAll(".database")].find(node => node.dataset.db === name);
  const picker = row?.querySelector("select");
  picker?.scrollIntoView({ block: "center" });
  picker?.focus({ preventScroll: true });
}

// Connections and profiles share the same ID, copy and reference dialogs.
export function createEntryActions({ session, route, go, dialogs }) {
  const { draft, profiles } = session;
  const { closeDialog, modal, confirmAction, idDialog } = dialogs;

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
  function targetLinks(items) {
    return div("wrap", items.map(({ connection, database }) =>
      button(`${connection} / ${database}`, () => {
        if ($("dialog").open) closeDialog();
        go("connections", connection);
        focusDatabase(database);
      }, "link", "db")));
  }
  return { addEntry, editActions, targetLinks };
}
