import { hasDeployment, limits, logging, restartMessage } from "./settings.mjs";
import { equal, get, impacts, policyChanges, union, validate } from "./model.mjs";
import { $, banner, code, div, el, icon, note, strong } from "./forms.mjs";

export function diffBlock(diff) {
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
export function riskNote(input) {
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

function configurationChanges(base, draft) {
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

export function reviewChanges(session, dialogs, showErrors, write) {
  const { saved, draft, busy, refreshPending, conflict, dirty, profiles, needsRestart } = session;
  const { modal, closeDialog } = dialogs;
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
  body.append(el("h3", "", "配置变更"), dirty() ? configurationChanges(saved.config, draft) : note("使用默认设置创建配置，暂不开放任何数据库。"));
  if (!restart) body.append(banner(saved.activation));
  if (conflict) return modal("核对草稿", body, "返回", closeDialog);
  modal("保存前确认", body, risky.length ? "确认变更并保存" : "保存配置",
    () => write("config", { config: draft, revision: saved.revision }, "配置已保存。"), risky.length > 0);
}
