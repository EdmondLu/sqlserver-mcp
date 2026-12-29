// Clear the one-time fragment before loading any dependencies.
async function boot() {
  try {
    const fragment = location.hash;
    if (fragment) history.replaceState(null, "", location.pathname);
    const token = new URLSearchParams(fragment.slice(1)).get("token");
    const { start } = await import("./management.mjs");
    await start(token);
  } catch {
    const startup = document.querySelector("#startup");
    document.querySelector("#app").hidden = true;
    startup.hidden = false;
    startup.textContent = "无法加载本地管理界面。请重新运行 manage 并打开新的一次性管理链接。";
  }
}

if (typeof document !== "undefined") await boot();
