import { fold, keyError, numberError } from "./model.mjs";
import { idHint } from "./settings.mjs";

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
export function icon(name) {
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
export const $ = selector => document.querySelector(selector);
export function el(tag, cls, ...children) {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  node.append(...children.flat().filter(item => item != null && item !== false));
  return node;
}
export const div = (cls, ...items) => el("div", cls, ...items);
export const note = text => el("p", "note", text);
export const code = text => el("code", "", text);
export const strong = text => el("strong", "", text);
export const badge = (text, cls = "") => el("span", `badge ${cls}`, text);
export const actions = (...items) => div("actions", ...items);
export const heading = (title, ...buttons) => div("section-heading", el("h2", "", title), actions(...buttons));
export const section = (title, ...children) => el("section", "", typeof title === "string" ? heading(title) : title, ...children);
export function button(label, click, cls = "", glyph, iconOnly = false) {
  const node = el("button", cls, glyph && icon(glyph), !iconOnly && label);
  node.type = "button";
  if (iconOnly) {
    node.title = label;
    node.setAttribute("aria-label", label);
  }
  if (click) node.addEventListener("click", click);
  return node;
}
export const iconButton = (label, click, glyph, cls = "") => button(label, click, `quiet square ${cls}`, glyph, true);
export function banner(text, kind = "info", ...buttons) {
  return div(`banner ${kind}`, icon(kind === "ok" ? "check" : kind === "info" ? "info" : "warn"),
    div("message", text), ...buttons);
}
export function mark(node, key) {
  node.dataset.field = key;
  return node;
}
export function field(label, control, hint) {
  return el("label", "field", el("span", "caption", label), control, hint && el("span", "note", hint));
}
export function input(value, onInput, placeholder = "", type = "text") {
  const node = el(type === "multiline" ? "textarea" : "input");
  if (type !== "multiline") node.type = type;
  node.autocomplete = "off";
  node.spellcheck = false;
  node.placeholder = placeholder;
  node.value = value;
  if (onInput) node.addEventListener("input", () => onInput(node.value));
  return node;
}

export function select(value, options, onChange, empty = "") {
  const node = el("select");
  const match = options.find(([v]) => fold(value) === fold(v));
  if (empty) node.add(new Option(empty, ""));
  if (value && !match) node.add(new Option(`不可用 · ${value}`, value));
  for (const [key, label] of options) node.add(new Option(label, key));
  node.value = match?.[0] ?? value;
  node.addEventListener("change", () => onChange(node.value));
  return node;
}

export function empty(glyph, title, text) {
  return div("empty", div("symbol", icon(glyph)), el("h2", "", title), note(text));
}

export function createFields(changed) {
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
  return { textField, listField, numeric, toggle, choice };
}

export function createDialogs(session) {
  let modalEdited = false;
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
      if (!session.busy && !confirm.disabled) submit();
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
    if (session.busy) return;
    if (modalEdited && !window.confirm("放弃本窗口中尚未提交的内容？")) return;
    closeDialog();
  }
  function confirmAction(title, text, label, act) {
    modal(title, el("p", "", text), label, () => { closeDialog(); act(); }, true);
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

  return {
    get edited() { return modalEdited; },
    closeDialog, cancelDialog, modal, modalError, confirmAction, idDialog
  };
}
