import { idHint } from "./settings.mjs";
import { credentialReferences, fold, get, has, keyError, references } from "./model.mjs";
import { $, actions, banner, button, div, el, empty, field, icon, iconButton, input, note } from "./forms.mjs";

export function credentialForm({ session, dialogs, feedback, write }, id, assignTo) {
  const { saved, draft } = session;
  const { modal, modalError } = dialogs;
  if (session.blocked) return feedback("请刷新本机状态并解决配置冲突后再管理凭据。", "warn");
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

function removeCredential({ session, dialogs, feedback, write }, id) {
  const { saved, draft } = session;
  const { modal, closeDialog } = dialogs;
  if (session.blocked) return feedback("请刷新本机状态并解决配置冲突后再管理凭据。", "warn");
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

export function credentialsPage(ui) {
  const { session: { saved, draft }, go } = ui;
  function showConnection(key) {
    go("connections", key);
    const picker = $("[data-field=credentialId]");
    picker.scrollIntoView({ block: "center" });
    picker.focus({ preventScroll: true });
  }
  const add = button("新增凭据", () => credentialForm(ui), "primary", "add");
  const rows = saved.credentials.map(id => {
    const used = references(draft, id);
    const past = references(saved.config, id).filter(key => !used.includes(key));
    return div("record", div("symbol teal", icon("key")), div("flex",
      el("h3", "", id), used.length ? div("wrap", used.map(key => button(key, () => showConnection(key), "link"))) : note("草稿中未引用"),
      past.length ? note(`保存前仍被引用 · ${past.join("、")}`) : null),
    actions(button("更新", () => credentialForm(ui, id), "", "edit"), iconButton(`移除 ${id}`, () => removeCredential(ui, id), "remove", "red")));
  });
  return div("stack",
    div("lead", note("凭据独立保存。多条连接可以共享同一个 ID，更新后会一起使用新的登录信息。"), add),
    rows.length ? div("records", rows) : empty("key", "还没有凭据", "先添加一个 SQL Server 登录账号，再为连接选择对应的 ID。"),
    banner("列表只显示 ID。凭据操作立即写入本机加密凭据库，不随配置草稿一起撤销。"));
}
