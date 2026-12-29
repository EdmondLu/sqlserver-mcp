import { extensions, intents } from "./settings.mjs";
import {
  canTest, clone, connectionTestEligibility, equal, fold, get, has, profileId, rename, targets
} from "./model.mjs";
import {
  actions, badge, banner, button, code, div, el, empty, field, heading, icon, iconButton,
  input, mark, note, section, select, strong
} from "./forms.mjs";
import { createEntryActions, focusDatabase, summaryBadges } from "./entries.mjs";
import { credentialForm } from "./credentials.mjs";

export function connectionsPage(ui) {
  const { session, route, go, render, changed, onUpdate, write } = ui;
  const { saved, draft, profiles } = session;
  const { textField, listField, toggle, choice } = ui.fields;
  const { confirmAction, idDialog } = ui.dialogs;
  const { addEntry, editActions } = createEntryActions(ui);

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
          available ? button("管理凭据", () => go("credentials"), "quiet") : button("新增凭据", () => credentialForm(ui), "primary", "add"), available),
        step("server", "设置连接和库清单", "新添加的库默认使用内置只读模板。",
          button("新增连接", () => addEntry("connections"), available ? "primary" : "", "add")),
        step("test", "保存后测试", "确认权限变化并保存，再逐库测试连接。")),
      div("setup-links", button("查看权限模板", () => go("profiles"), "link", "shield"),
        button("配置工具与限额", () => go("settings"), "link", "sliders")));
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
      if (!canTest(saved.config, draft, saved.builtins, id, name) || session.blocked) return;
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
      const disabled = session.blocked || !eligible(name);
      const message = disabled ? (session.blocked ? "刷新后可测试" : "保存后可测试") : "测试已保存目标";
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
    const c = get(draft.connections, id);
    const updaters = [];
    const all = profiles();
    const options = Object.entries(all).map(([key, p]) => [key, profileLabel(key, p)]);
    const driverWarning = div("");
    const attach = button("新增凭据", () => credentialForm(ui, undefined, id), "quiet", "add");
    const credentials = select(c.credentialId, saved.credentials.map(key => [key, key]),
      value => { c.credentialId = value; changed(); }, "请选择已保存的凭据");
    const intent = select(c.driver.applicationIntent, intents.map(([key, title]) => [key, `${title} · ${key}`]),
      value => { c.driver.applicationIntent = value; changed(); });
    const dbs = Object.entries(c.databases);
    const list = mark(section(heading(`数据库 · ${dbs.length}`, button("添加数据库", () => dbDialog(id), "", "add")),
      !draft.toolGroups.includes("lowcode") && note("基础设置中的低代码工具组未启用。可以预先选择扩展，启用工具组后才可使用。"),
      dbs.length ? div("db-list", dbs.map(([name, db]) => databaseRow(id, c, name, db, updaters, all, options))) :
        banner("请添加至少一个数据库，未列出的库不可访问。新增库默认使用只读模板。")), "databases");
    onUpdate(() => {
      driverWarning.replaceChildren();
      if (!c.driver.encrypt || c.driver.trustServerCertificate)
        driverWarning.append(banner("关闭加密或跳过证书验证可能暴露登录信息，请核对服务器安全设置。", "warn"));
      const eligible = connectionTestEligibility(saved.config, draft, saved.builtins, id);
      updaters.forEach(update => update(eligible));
    });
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

  return route.id ? connectionEditor() : connectionList();
}
