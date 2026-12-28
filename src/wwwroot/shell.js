// Left navigation and page switching. Pages are plain sections; the hash is the address (#recordings, #settings...).
// Switching pages never starts work: each page asks studio.js for its data only when it is shown.
export const pages = ["session", "recordings", "prompts", "activity", "presenters", "settings"];
export function setupShell({ onPage }) {
  const $ = (id) => document.getElementById(id);
  let current = null;
  function show(name) {
    if (!pages.includes(name)) return;
    const changed = current !== name;
    current = name;
    for (const page of document.querySelectorAll(".page")) page.hidden = page.dataset.page !== name;
    for (const link of document.querySelectorAll("[data-nav]")) {
      if (link.dataset.nav === name) link.setAttribute("aria-current", "page");
      else link.removeAttribute("aria-current");
    }
    closeNav();
    if (changed) onPage(name);
  }
  function closeNav() { document.body.classList.remove("nav-open"); $("nav-toggle").setAttribute("aria-expanded", "false"); }
  function fromHash() { const name = location.hash.slice(1); show(pages.includes(name) ? name : current || "session"); }
  $("nav-toggle").addEventListener("click", () => {
    const open = !document.body.classList.contains("nav-open");
    document.body.classList.toggle("nav-open", open);
    $("nav-toggle").setAttribute("aria-expanded", String(open));
  });
  document.addEventListener("keydown", (e) => { if (e.key === "Escape") closeNav(); });
  document.addEventListener("click", (e) => { if (document.body.classList.contains("nav-open") && !e.target.closest(".sidenav,#nav-toggle")) closeNav(); });
  window.addEventListener("hashchange", fromHash);
  return {
    start: fromHash,
    get current() { return current; },
    go(name) { if (location.hash !== "#" + name) location.hash = name; else show(name); },
  };
}

// Shared confirm dialog (replaces window.confirm, which blurs the page and stops live state).
export function confirmDialog({ title, detail, ok = "Delete" }) {
  const $ = (id) => document.getElementById(id);
  const dialog = $("confirm-dialog");
  $("confirm-title").textContent = title;
  $("confirm-detail").textContent = detail;
  $("confirm-ok").textContent = ok;
  return new Promise((resolve) => {
    const done = (value) => { $("confirm-ok").onclick = $("confirm-cancel").onclick = null; dialog.onclose = null; if (dialog.open) dialog.close(); resolve(value); };
    $("confirm-ok").onclick = () => done(true);
    $("confirm-cancel").onclick = () => done(false);
    dialog.onclose = () => done(false);
    dialog.showModal();
  });
}

// Small DOM helpers shared by the page modules. Text always goes through textContent.
export function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (value === undefined || value === null || value === false) continue;
    if (key === "class") node.className = value;
    else if (key === "text") node.textContent = value;
    else if (key.startsWith("on")) node.addEventListener(key.slice(2), value);
    else if (key === "dataset") Object.assign(node.dataset, value);
    else node.setAttribute(key, value === true ? "" : value);
  }
  for (const child of children.flat()) if (child !== null && child !== undefined && child !== false) node.append(child);
  return node;
}
export function icon(name, cls = "i") {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  svg.setAttribute("class", cls); svg.setAttribute("aria-hidden", "true");
  const use = document.createElementNS("http://www.w3.org/2000/svg", "use");
  use.setAttribute("href", "#i-" + name); svg.append(use); return svg;
}
export function iconButton(name, label, onclick, disabled = false) {
  const b = el("button", { type: "button", class: "icon-button", "aria-label": label, title: label, onclick, disabled });
  b.append(icon(name)); return b;
}
export function initials(name) { return (name || "?").split(/\s+/).filter(Boolean).map((s) => s[0]).slice(0, 2).join("").toUpperCase() || "?"; }
// Sortable table headers: buttons with data-sort inside th; aria-sort is the state.
export function sortableHeaders(table, state, redraw) {
  for (const button of table.querySelectorAll("th .sort")) {
    button.addEventListener("click", () => {
      const key = button.dataset.sort;
      state.dir = state.key === key ? -state.dir : 1; state.key = key;
      for (const th of table.querySelectorAll("th[aria-sort]")) th.setAttribute("aria-sort", "none");
      button.closest("th").setAttribute("aria-sort", state.dir > 0 ? "ascending" : "descending");
      redraw();
    });
  }
}
export function compare(a, b, key, dir) {
  const x = a[key] ?? "", y = b[key] ?? "";
  return (typeof x === "number" && typeof y === "number" ? x - y : String(x).localeCompare(String(y), undefined, { sensitivity: "base" })) * dir;
}
