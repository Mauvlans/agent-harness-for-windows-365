// Presenters (who may use Agent Harness) and Settings > Connections. Data comes from the server; the browser only renders it.
import { el, icon, iconButton, initials, sortableHeaders, compare, confirmDialog } from "/shell.js?v=fluent-20261228-1";

const DIRECTORY_HELP = {
  directory_permission_missing: "People search isn't enabled for this Agent Harness yet. Run the installer's update once (deploy.ps1 -Update or deploy.sh --update) to grant it.",
  directory_unavailable: "People search is unavailable right now. Try again in a minute.",
  owner_required: "Only owners can add or remove presenters.",
};

export function setupAdmin({ state, api, authorized, hasWriteAccess }) {
  const $ = (id) => document.getElementById(id);
  let presenters = [], canManage = false, loading = false;
  const sort = { key: "displayName", dir: 1 };

  // ---------------- Presenters ----------------
  async function readPresenters() {
    if (loading || !authorized()) return;
    loading = true; const epoch = state.epoch;
    try {
      const result = await api("/ui/presenters");
      if (epoch !== state.epoch) return;
      presenters = (result.presenters || []).map((p) => ({ ...p, role: p.owner ? "Owner" : "Presenter", displayName: p.displayName || "", email: p.email || "" }));
      canManage = result.canManage === true;
      renderPresenters();
    } catch (e) { if (epoch === state.epoch) $("presenters-status").textContent = e.status === 403 ? "Presenter access is required." : "Presenters unavailable. Refresh to retry."; }
    finally { loading = false; }
  }
  function renderPresenters() {
    const q = $("presenters-search").value.trim().toLowerCase();
    const rows = presenters.filter((p) => `${p.displayName} ${p.email} ${p.oid}`.toLowerCase().includes(q)).sort((a, b) => compare(a, b, sort.key, sort.dir));
    $("add-presenters").hidden = !canManage || !hasWriteAccess();
    $("presenters").replaceChildren(...rows.map((p) => el("tr", {},
      el("td", {}, el("div", { class: "person" }, el("span", { class: "avatar", "aria-hidden": "true", text: initials(p.displayName || p.email) }),
        el("span", {}, el("b", { text: p.displayName || "Name unavailable" }), " ", p.me ? el("span", { class: "badge brand plain", text: "You" }) : null,
          el("span", { class: "sub mono", text: p.displayName ? "" : p.oid })))),
      el("td", { class: "hide-narrow", text: p.email || "—" }),
      el("td", {}, el("span", { class: p.owner ? "badge brand plain" : "badge plain", title: p.owner ? "Chosen when Agent Harness was installed" : null, text: p.role })),
      el("td", { class: "hide-narrow", text: p.addedAt ? new Date(p.addedAt).toLocaleDateString(undefined, { month: "short", day: "numeric", year: "numeric" }) : "At install" }),
      el("td", {}, el("div", { class: "acts" }, canManage && !p.owner ? removeButton(p) : null)),
    )));
    if (!rows.length) $("presenters").replaceChildren(el("tr", {}, el("td", { colspan: "5", class: "empty", text: presenters.length ? "No presenters match." : "No presenters yet." })));
    $("presenters-status").textContent = `${rows.length} of ${presenters.length} presenters`;
  }
  function removeButton(p) {
    const b = el("button", { type: "button", class: "danger small", disabled: !hasWriteAccess() });
    b.append(icon("delete"), "Remove");
    b.addEventListener("click", async () => {
      if (!(await confirmDialog({ title: `Remove ${p.displayName || "this presenter"}?`, detail: "They can't sign in to Agent Harness after this. Their saved prompts and recordings stay until they expire.", ok: "Remove" }))) return;
      b.disabled = true;
      try { await api(`/ui/presenters/${encodeURIComponent(p.oid)}`, { method: "DELETE" }); await readPresenters(); }
      catch (e) { $("presenters-status").textContent = "Remove not confirmed. Refresh to check the list."; b.disabled = false; }
    });
    return b;
  }
  sortableHeaders($("presenters").closest("table"), sort, renderPresenters);
  $("presenters-search").addEventListener("input", renderPresenters);

  // Add presenters dialog: server-side people search; the server re-reads each person before adding.
  let searchTimer = null, searchSeq = 0;
  const picked = new Map();
  $("add-presenters").addEventListener("click", () => {
    picked.clear(); $("people-search").value = ""; $("people-results").replaceChildren(); $("people-status").textContent = "";
    updatePick(); $("presenter-dialog").showModal(); $("people-search").focus();
  });
  $("cancel-presenters").addEventListener("click", () => $("presenter-dialog").close());
  $("people-search").addEventListener("input", () => {
    clearTimeout(searchTimer);
    const q = $("people-search").value.trim();
    if (!q) { $("people-results").replaceChildren(); $("people-status").textContent = ""; return; }
    searchTimer = setTimeout(() => search(q), 300);
  });
  async function search(q) {
    const seq = ++searchSeq; $("people-status").textContent = "Searching…";
    try {
      const result = await api(`/ui/presenters/search?q=${encodeURIComponent(q)}`);
      if (seq !== searchSeq) return;
      const people = result.people || [];
      $("people-status").textContent = people.length ? "" : "No one matches. Try a name or email address.";
      $("people-results").replaceChildren(...people.map((p) => {
        const box = el("input", { type: "checkbox", checked: p.alreadyPresenter || picked.has(p.oid), disabled: p.alreadyPresenter });
        box.addEventListener("change", () => { box.checked ? picked.set(p.oid, p) : picked.delete(p.oid); updatePick(); });
        return el("li", {}, el("label", {}, box, el("span", { class: "avatar", "aria-hidden": "true", text: initials(p.displayName) }),
          el("span", {}, el("span", { text: p.displayName }), el("small", { text: p.alreadyPresenter ? `${p.email} · already a presenter` : p.email }))));
      }));
    } catch (e) {
      if (seq !== searchSeq) return;
      $("people-results").replaceChildren();
      $("people-status").textContent = DIRECTORY_HELP[e.code] || DIRECTORY_HELP.directory_unavailable;
    }
  }
  function updatePick() {
    $("confirm-presenters").disabled = picked.size === 0 || !hasWriteAccess();
    $("confirm-presenters").lastChild.textContent = picked.size > 1 ? `Add ${picked.size} presenters` : picked.size === 1 ? "Add 1 presenter" : "Add";
  }
  $("confirm-presenters").addEventListener("click", async () => {
    $("confirm-presenters").disabled = true; const failed = [];
    for (const p of picked.values()) {
      try { await api("/ui/presenters", { method: "POST", body: { oid: p.oid } }); }
      catch (e) { failed.push(p.displayName); }
    }
    await readPresenters();
    if (failed.length) { $("people-status").textContent = `Not added: ${failed.join(", ")}. Search again and retry.`; updatePick(); }
    else $("presenter-dialog").close();
  });

  // ---------------- Connections ----------------
  let checking = false;
  function row(ok, title, detail, badge) {
    return el("li", { class: ok === true ? "ok" : ok === false ? "bad" : "" }, icon(ok === false ? "error_circle" : ok === true ? "checkmark_circle" : "info"),
      el("div", {}, el("b", { text: title }), el("small", { text: detail })), badge ? el("span", { class: `badge ${ok === true ? "ok" : ok === false ? "error" : ""}`, text: badge }) : null);
  }
  const CODE = { identity_error: "The agent identity couldn't sign in.", audience_mismatch: "The agent is set up for a different tools service.", token_claim_mismatch: "The agent's permissions don't match.", empty_tools: "Signed in, but no tools were offered.", timeout: "Timed out.", model_configuration: "The model address or name isn't set.", empty_or_incomplete_reply: "The model answered without text." };
  const explain = (code) => CODE[code] || (code?.startsWith("http_") ? `The service answered HTTP ${code.slice(5)}.` : "Check failed.");
  function renderConnections(data) {
    const i = data.install || {}, c = data.lastCheck;
    const checked = !!c;
    const pool = c?.pool;
    const list = [
      row(checked ? c.agent.pass : null, "Agent", checked ? (c.agent.pass ? `${i.agent} signed in to Agent 365.` : explain(c.agent.error)) : i.agent, checked ? (c.agent.pass ? "Connected" : "Problem") : "Not checked"),
      row(checked ? c.tools.pass : null, "Windows 365 tools", checked ? (c.tools.pass ? `${c.tools.count} tools available to the agent.` : "Tools unavailable while the agent can't sign in.") : "Computer-use tools for the Cloud PC.", checked ? (c.tools.pass ? `${c.tools.count} tools` : "Problem") : "Not checked"),
      row(checked ? c.model.pass : null, "Model", `${i.model || "Not set"}${i.modelHost ? " · " + i.modelHost : ""}${checked && !c.model.pass ? " · " + explain(c.model.error) : ""}`, checked ? (c.model.pass ? "Connected" : "Problem") : "Not checked"),
      !i.poolConfigured ? row(null, "Cloud PC pool", "No pool yet. Agent Harness works for chat; sessions start once a pool is added with the installer.", "Not set up")
        : pool?.status === "ok" ? row(true, "Cloud PC pool", `${pool.available} available · ${pool.active} in use.`, `${pool.available} available`)
        : row(null, "Cloud PC pool", checked ? "Set up. Agent Harness can't read how many Cloud PCs are free (optional permission)." : "Set up.", checked ? "Set up" : "Not checked"),
    ];
    $("connections").replaceChildren(...list);
    $("connections-status").textContent = data.checkedAt ? `Last checked ${new Date(data.checkedAt).toLocaleTimeString()}` : "Not checked yet.";
  }
  async function readConnections() {
    if (!authorized()) return;
    try { renderConnections(await api("/ui/connections")); } catch { $("connections-status").textContent = "Connections unavailable. Refresh to retry."; }
  }
  $("check-connections").addEventListener("click", async () => {
    if (checking || !hasWriteAccess()) return;
    checking = true; $("check-connections").disabled = true; $("connections-status").textContent = "Checking… (up to a minute)";
    try { renderConnections(await api("/ui/connections/check", { method: "POST", body: {} })); }
    catch (e) { $("connections-status").textContent = e.status === 429 ? "A check is already running." : "Check couldn't run. Try again in a minute."; }
    finally { checking = false; $("check-connections").disabled = !hasWriteAccess(); }
  });

  return {
    readPresenters, readConnections,
    render() { $("check-connections").disabled = checking || !hasWriteAccess(); renderPresenters(); },
    clear() { presenters = []; canManage = false; $("presenters").replaceChildren(); $("connections").replaceChildren(); $("presenter-dialog").close(); $("presenters-status").textContent = ""; },
  };
}
