import { formats, limits, logging, tools } from "./settings.mjs";
import { banner, div, field, heading, mark, note, section, select } from "./forms.mjs";

export function settingsPage({ session, fields, changed, onUpdate }) {
  const { saved, draft } = session;
  const { choice, numeric, toggle } = fields;
  const cfg = draft;
  const format = select(cfg.response.format, formats.map(([key, text]) => [key, `${text} · ${key}`]),
    value => { cfg.response.format = value; changed(); });
  const entries = tools.map(([id, name, hint]) => {
    const node = choice(cfg, "toolGroups", id, name, hint);
    if (id === "core") node.querySelector("input").disabled = true;
    return node;
  });
  const warning = div("");
  onUpdate(() => {
    warning.replaceChildren();
    if (cfg.logging.logSql) warning.append(banner("日志中的 SQL 文本可能包含敏感信息，请限制日志访问范围。", "warn"));
  });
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
