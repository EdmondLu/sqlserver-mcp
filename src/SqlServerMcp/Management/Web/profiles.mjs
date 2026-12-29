import { affected, groups, permissions, switches } from "./settings.mjs";
import { equal, get, policyChanges, usages } from "./model.mjs";
import {
  actions, badge, banner, button, code, div, el, heading, icon, iconButton, note, section, strong
} from "./forms.mjs";
import { createEntryActions, summaryBadges } from "./entries.mjs";
import { diffBlock, riskNote } from "./review.mjs";

export function profilesPage(ui) {
  const { session, route, go, onUpdate } = ui;
  const { saved, draft, profiles } = session;
  const { textField, listField, numeric, toggle, choice } = ui.fields;
  const { addEntry, editActions, targetLinks } = createEntryActions(ui);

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
    onUpdate(() => {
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
    });
    return div("stack",
      section(heading(builtin ? p.name || id : "引用范围", editActions(builtin)),
        builtin && note("内置模板不可修改。复制后可单独编辑，并在连接中为数据库指定新模板。"),
        used.length ? div("references", strong(`${used.length} 个库引用此模板`), targetLinks(used)) : note("当前没有数据库引用此模板。"),
        changes, risk),
      fields);
  }

  return route.id ? profileEditor() : profileList();
}
