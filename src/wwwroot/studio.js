// Browser-only same-origin client. See INTEGRATION.md for the proposed BFF contract.
import {viewerReason, viewerError} from "/viewer-reasons.js?v=fluent-20261230-1";
import {setupProfiles} from "/profile-ui.js?v=fluent-20261230-1";
import {setupAdmin} from "/admin-ui.js?v=fluent-20261230-1";
import {setupShell, confirmDialog, el, icon, iconButton, sortableHeaders, compare} from "/shell.js?v=fluent-20261230-1";
const $ = (id) => document.getElementById(id);
let shell = null, admin = null;
let themeChoice = 'system';
try { themeChoice = localStorage.getItem('studio.theme') || 'system'; } catch {}
function applyTheme(value) {
  themeChoice = ['system','light','dark'].includes(value) ? value : 'system';
  document.documentElement.dataset.theme = themeChoice;
  $('theme').value = themeChoice;
}
applyTheme(themeChoice);
$('account-button').addEventListener('click', () => {
  $('account-card').hidden = !$('account-card').hidden;
  $('account-button').setAttribute('aria-expanded', String(!$('account-card').hidden));
});
document.addEventListener('click', e => {
  if (!e.target.closest('.identity')) { $('account-card').hidden = true; $('account-button').setAttribute('aria-expanded','false'); }
});
document.addEventListener('keydown', e => { if(e.key==='Escape') { $('account-card').hidden=true; $('account-button').setAttribute('aria-expanded','false'); } });
const state = {
  me: null,
  conversation: null,
  fresh: false,
  sending: false,
  pending: null,
  epoch: 0,
  source: null,
  retry: null,
  retries: 0,
  lastHeartbeat: 0,
};
const busyTurns = new Set(["accepted", "queued", "running", "cancelling"]);
const retiredSessions = new Set();
let booting = false;
let startingSession = false;
let autoStarting = false;
let pollingSession = false;
let sessionStartKey = null;
const clientActivity = [];
let serverActivity = [];
let activityOwner = null;
let localActivitySequence = 0;
let lastStartCheck = null;
function clearActivity() {
  clientActivity.length = 0; serverActivity = []; activityOwner = null; lastStartCheck = null;
  $("diagnostics-fallback").value = ""; $("diagnostics-fallback").hidden = true;
  text("diagnostics-status", ""); renderActivity();
}
function clientStep(label, failed = false) {
  if (!authorized()) return;
  clientActivity.push({sequence:++localActivitySequence, occurredAt:new Date().toISOString(), source:"client", level:failed?"error":"info", text:label,
    nextStep:failed?"Reconnect to read saved status. Do not repeat Start if its outcome is unknown. Copy diagnostics for the operator.":null});
  if (clientActivity.length > 100) clientActivity.shift();
  if (failed) activityAlert();
  renderActivity();
}
function acceptActivity(entries) {
  if (!authorized() || !Array.isArray(entries)) return;
  const valid = entries.filter(e => Number.isSafeInteger(e.sequence) && e.sequence > 0 && typeof e.text === "string" && Number.isFinite(Date.parse(e.occurredAt)));
  // Late snapshots may not replace a more recent activity SSE receipt.
  if ((valid.at(-1)?.sequence ?? 0) < (serverActivity.at(-1)?.sequence ?? 0)) return;
  const oldError = serverActivity.filter(e=>e.level==="error").at(-1)?.sequence ?? 0;
  serverActivity = valid.slice(-200).map(e=>({...e, source:"server"}));
  if (serverActivity.some(e=>e.level==="error" && e.sequence>oldError)) activityAlert();
  renderActivity();
}
function activityEntries() {
  return [...serverActivity,...clientActivity].sort((a,b)=>Date.parse(a.occurredAt)-Date.parse(b.occurredAt) || (a.source===b.source?a.sequence-b.sequence:a.source.localeCompare(b.source)));
}
function activityLine(e) {
  return `${e.occurredAt} · ${e.source} #${e.sequence} · ${e.level.toUpperCase()} · ${e.text}${e.category ? ` · ${e.category}` : ""}${Number.isInteger(e.errorCode)?` · code ${e.errorCode}`:""}${e.detail?` · ${e.detail}`:""}${e.nextStep?` · Next: ${e.nextStep}`:""}`;
}
// Plain-language activity. The server's exact wording stays available under "Technical details" and in diagnostics.
const PLAIN = {SessionRequested:"Session requested", McpConnecting:"Connecting to Windows 365 tools", McpConnected:"Connected to Windows 365 tools",
  StartSent:"Starting a Cloud PC from the pool", SessionStarting:"Cloud PC is starting", SessionLive:"Cloud PC is live", SessionEnded:"Session ended",
  SessionUnknown:"Session outcome couldn't be confirmed", EndRequested:"End requested", EndSent:"Ending the session", ReleaseRead:"Checked whether the Cloud PC was released",
  StatusRead:"Checked session status", ChatAccepted:"Message received", ChatStarted:"Agent started working on your message", ChatMcpConnecting:"Agent connecting to its tools",
  ChatMcpConnected:"Agent connected to its tools", ChatToolCall:"Agent listed its Windows 365 tools", ChatToolDone:"Tool list received", ModelDone:"Agent finished its reply",
  ChatFailed:"The agent couldn't finish this message", DesktopToolCall:"Agent is preparing an action on the Cloud PC", DesktopToolDispatched:"Agent sent an action to the Cloud PC",
  DesktopToolDone:"Cloud PC action finished", DesktopToolFailed:"A Cloud PC action didn't finish", ControlTaken:"You took control; the agent paused",
  ControlReturned:"You returned control to the agent", HumanInput:"Your input reached the Cloud PC", ViewerConnected:"Live video access issued",
  ViewerSdkConnected:"Live video connected", ViewerFallback:"Live video unavailable; showing snapshots", ViewerControlling:"Viewer confirmed you have control",
  ViewerViewOnly:"Viewer back to watch-only"};
function activityArea(e) {
  if (e.source === "client") return "This tab";
  const k = e.kind || "";
  return /^(Chat|Model)/.test(k) ? "Chat" : /^Desktop/.test(k) ? "Cloud PC" : /^(Control|HumanInput)/.test(k) ? "Control" : /^Viewer/.test(k) ? "Viewer" : "Session";
}
const activityView = {tile: "all"};
let unseenErrors = 0;
function activityAlert() {
  if (shell?.current === "activity") return;
  unseenErrors++; $("nav-activity-badge").hidden = false; text("nav-activity-badge", String(unseenErrors));
  $("nav-activity-badge").title = `${unseenErrors} new error${unseenErrors === 1 ? "" : "s"}`;
}
function renderActivity() {
  const entries = activityEntries();
  const q = $("activity-search").value.trim().toLowerCase(), area = $("activity-area").value, level = $("activity-level").value;
  const rows = entries.filter(e => (!area || activityArea(e) === area) && (!level || e.level === level) &&
    (!q || `${PLAIN[e.kind] || ""} ${e.text} ${e.category || ""} ${e.detail || ""}`.toLowerCase().includes(q)));
  if ($("activity-order").value === "desc") rows.reverse();
  $("activity").replaceChildren(...rows.map(e => {
    const error = e.level === "error";
    const when = el("time", {dateTime: e.occurredAt, text: new Date(e.occurredAt).toLocaleTimeString()});
    const tech = el("dl", {}, el("dt", {text: "Source"}), el("dd", {text: `${e.source === "server" ? "Server" : "This tab"} #${e.sequence}`}),
      PLAIN[e.kind] ? [el("dt", {text: "Event"}), el("dd", {text: e.text})] : null,
      e.category ? [el("dt", {text: "Category"}), el("dd", {text: e.category})] : null,
      Number.isInteger(e.errorCode) ? [el("dt", {text: "Code"}), el("dd", {text: String(e.errorCode)})] : null,
      e.detail ? [el("dt", {text: "Detail"}), el("dd", {text: e.detail})] : null);
    const what = el("div", {class: "what"}, el("span", {text: PLAIN[e.kind] || e.text}),
      e.nextStep ? el("small", {text: `What to do: ${e.nextStep}`}) : null,
      el("details", {}, el("summary", {text: "Technical details"}), tech));
    const lvl = el("span", {class: "lvl"}, icon(error ? "error_circle" : "info"), error ? "Error" : "Info");
    return el("li", {class: error ? "activity-error" : null}, when, el("span", {class: "area", text: activityArea(e)}), what, lvl);
  }));
  $("activity-empty").hidden = entries.length > 0;
  $("copy-diagnostics").disabled = !authorized() || entries.length === 0;
  const errors = entries.filter(e => e.level === "error").length;
  text("activity-count", entries.length ? `${entries.length} events${errors ? " · errors reported" : ""}.` : "");
  text("tile-all", String(entries.length)); text("tile-error", String(errors));
  text("tile-pc", String(entries.filter(e => activityArea(e) === "Cloud PC").length));
  text("tile-control", String(entries.filter(e => activityArea(e) === "Control").length));
  text("activity-shown", `${rows.length} of ${entries.length} events`);
  for (const t of document.querySelectorAll(".tile")) t.setAttribute("aria-pressed", String(t.dataset.tile === activityView.tile));
}
for (const t of document.querySelectorAll(".tile")) t.addEventListener("click", () => {
  activityView.tile = t.dataset.tile;
  $("activity-level").value = t.dataset.tile === "error" ? "error" : "";
  $("activity-area").value = ["Cloud PC", "Control"].includes(t.dataset.tile) ? t.dataset.tile : "";
  renderActivity();
});
for (const id of ["activity-search", "activity-area", "activity-level", "activity-order"])
  $(id).addEventListener(id === "activity-search" ? "input" : "change", () => { if (id !== "activity-order" && id !== "activity-search") activityView.tile = ""; renderActivity(); });
$("copy-diagnostics").addEventListener("click",async()=>{
  if(!authorized()) return;
  const epoch=state.epoch;
  const block = "Agent Harness diagnostics (redacted)\nLatest retained events only; client times are not server authority.\n" + activityEntries().map(activityLine).join("\n");
  try { await navigator.clipboard.writeText(block); if(epoch===state.epoch) text("diagnostics-status","Redacted diagnostics copied."); }
  catch { if(epoch!==state.epoch || !authorized()) return; $("diagnostics-fallback").value=block; $("diagnostics-fallback").hidden=false; $("diagnostics-fallback").select(); text("diagnostics-status","Clipboard unavailable. Copy the selected redacted text."); }
});
function text(id, value) {
  $(id).textContent = value;
}
function error(message = "") {
  text("error", message);
  $("error").hidden = !message;
  $("error-bar").hidden = !message;
  if (message) clientStep("Client operation needs attention · see workspace notice", true);
}
function banner(title, detail) {
  text("connection-title", title);
  text("connection-detail", detail);
  if (!validSnapshot(state.conversation)) text('session-status',title);
}
function authorized() {
  return state.me?.authorized === true;
}
function hasWriteAccess() {
  return (
    authorized() &&
    typeof state.me.csrfToken === "string" &&
    !!state.me.csrfToken
  );
}
function activeSession() {
  const s = state.conversation?.session;
  return s && !["ended", "none"].includes(s.status) ? s : null;
}
function sessionStartAllowed() {
  return hasWriteAccess() && state.me?.capabilities?.sessionCheckout === true &&
    !booting && !document.hidden && state.fresh && validSnapshot(state.conversation) &&
    Date.now() - state.lastHeartbeat < 15000 && !activeSession();
}
function canSend() {
  const c = state.conversation;
  return (
    hasWriteAccess() &&
    !booting &&
    state.me.chatReady === true &&
    state.fresh &&
    c?.transportReady === true &&
    c?.canSend === true &&
    uncertainViewerSession !== c?.session?.id &&
    !state.sending &&
    !state.pending &&
    !pendingEnd &&
    !busyTurns.has(c?.turn?.status) &&
    !["human", "unknown"].includes(c?.session?.controlOwner) &&
    !["acquiring", "ending", "unknown"].includes(c?.session?.status)
  );
}
async function api(path, { method = "GET", body, key, binary = false, signal: callerSignal } = {}) {
  if (!path.startsWith("/ui/")) throw new Error("Invalid browser API path.");
  const headers = { Accept: "application/json" };
  if (method !== "GET") {
    if (!authorized() || !state.me.csrfToken)
      throw new Error("Presenter authorization is required.");
    headers["Content-Type"] = "application/json";
    headers["X-CSRF-Token"] = state.me.csrfToken;
    if (key) headers["Idempotency-Key"] = key;
  }
  const action = path.endsWith("/checkout") ? "Start" : path.endsWith("/end") ? "End" : path.endsWith("/turns") ? "Chat" : path.endsWith("/frame") ? "Snapshot" : path.includes("/viewer-") ? "Viewer" : "Workspace";
  if (method !== "GET") clientStep(`${action} request sent`);
  const response = await fetch(path, {
    method,
    headers,
    body: body ? JSON.stringify(body) : undefined,
    credentials: "same-origin",
    cache: "no-store",
    redirect: "error",
    keepalive: path.endsWith("/viewer-close"),
    signal: AbortSignal.any([AbortSignal.timeout(15000), ...(callerSignal ? [callerSignal] : [])]),
  });
  if (method !== "GET") clientStep(`${action} response received · HTTP ${response.status}`, !response.ok);
  // A denied identity is not presenter authorization. Only /ui/me may return
  // account-exit metadata on 403; all data/action denials still lock the workspace.
  if (path === "/ui/me" && response.status === 403 && response.headers.get("content-type")?.includes("application/json")) {
    const me = await response.clone().json();
    if (me.authenticated === true && me.authorized === false && me.error === "presenter_denied") return me;
  }
  // Owner-only presenter management is a permission answer, not loss of presenter access.
  if (response.status === 403 && path.startsWith("/ui/presenters") && response.headers.get("content-type")?.includes("application/json")) {
    const body = await response.clone().json().catch(() => ({}));
    if (body.error === "owner_required") { const e = new Error("Only owners can change presenters."); e.status = 403; e.code = body.error; throw e; }
  }
  if (response.status === 401 || response.status === 403) {
    lock();
    $("signin").hidden = response.status !== 401;
    banner(
      response.status === 401
        ? "Sign in to your workspace"
        : "Presenter access denied",
      "Use an authorized Microsoft presenter account. No session outcome can be inferred from loss of access.",
    );
    const denied = new Error(
      response.status === 401
        ? "Sign-in required."
        : "Presenter access denied.",
    );
    denied.status=response.status;throw denied;
  }
  if (!response.ok) {
    const e = new Error(
      response.status === 429
        ? "Rate limit reached. Wait before reconnecting; no action has been replayed."
        : response.status === 404
          ? "The browser integration is not configured."
          : "The browser service could not complete the request.",
    );
    e.status = response.status;
    if (response.headers.get("content-type")?.includes("application/json")) {
      const body = await response.clone().json().catch(() => ({}));
      if (typeof body.error === "string" && /^[a-z_]{1,64}$/.test(body.error)) e.code = body.error;
    }
    throw e;
  }
  if (binary === "recording") return { blob: await response.blob() };
  if (response.status === 204) return null;
  if (binary) {
    if (response.headers.get('content-type')?.split(';')[0] !== 'image/png') throw new Error('Frame unavailable.');
    return { blob: await response.blob(), observedAt: response.headers.get('X-Frame-Captured-At') };
  }
  if (!response.headers.get("content-type")?.includes("application/json"))
    throw new Error("The browser service returned an unsupported response.");
  return response.json();
}
function conversationPath(suffix = "") {
  return `/ui/conversations/${encodeURIComponent(state.conversation.id)}${suffix}`;
}
function disconnectEvents() {
  state.source?.close();
  state.source = null;
  clearTimeout(state.retry);
  state.retry = null;
}
let releaseProof = null, verifyingRelease = false;
function lock() {
  state.epoch++;
  disconnectEvents();
  stopViewing();
  profiles.clear();
  state.me = null;
  state.conversation = null;
  state.fresh = false;
  state.pending = null;
  pendingEnd = null;
  sessionStartKey = null;
  retiredSessions.clear();
  $("message").value = "";
  $("end-dialog").close();
  releaseProof = null;
  $("release-dialog").close();
  text("release-evidence", "");
  $("messages").replaceChildren();
  clearActivity();
  unseenErrors = 0; $("nav-activity-badge").hidden = true;
  recordings = []; recordingSelection.clear(); closeRecording(); renderRecordings();
  text("recording-warning", ""); $("recording-warning").hidden = true;
  admin?.clear();
  // Losing access always returns to the Session page, where the sign-in state is shown.
  if (shell && shell.current !== "session") shell.go("session");
  text("presenter", "Not signed in");
  text("session-status", "Session status unknown");
  render();
}
function snapshotControls(session = activeSession()) {
  return uncertainViewerSession !== session?.id && (session?.viewerKind === "png" || (observationMode === "fallback" && session?.nativeViewerBound === false));
}
function render() {
  const accountReady = (state.me?.authenticated === true || authorized()) && typeof state.me?.csrfToken === "string" && !!state.me.csrfToken;
  $("account-actions").hidden = !accountReady;
  if(accountReady && !$('account-name').textContent) {
    const name=state.me.displayName || 'Signed-in account';text('account-name',name);
    const initials=name.split(/\s+/).map(x=>x[0]).slice(0,2).join('').toUpperCase();
    text('account-avatar',initials);text('card-avatar',initials);
  }
  $("account-csrf").value = accountReady ? state.me.csrfToken : "";
  const denied = state.me?.authenticated === true && state.me?.authorized === false;
  $("denied-switch").hidden = !denied || !accountReady;
  $("refresh").hidden = denied;
  text("title", state.me?.agent || "Harness agent");
  document.querySelector('label[for="message"]').textContent = `Message ${state.me?.agent || "Harness agent"}`;
  $("message").placeholder = `Ask ${state.me?.agent || "Harness agent"} or add direction…`;
  const c = validSnapshot(state.conversation) ? state.conversation : null,
    s = c?.session,
    active = activeSession();
  $("recording-toggle").hidden = !authorized() || !s?.recordingId || !active;
  $("recording-toggle").disabled = !hasWriteAccess() || !state.fresh || s?.canWatch !== true || state.me?.capabilities?.sessionCheckout !== true || recordingBusy;
  text("recording-toggle", recordingBusy ? "Updating recording…" : s?.recordingOn === true ? "● Recording" : "Recording off");
  $("recording-toggle").setAttribute("aria-busy", String(recordingBusy));
  $("recording-toggle").setAttribute("aria-pressed", String(s?.recordingOn === true));
  $("recording-toggle").title = "Server-side screenshots saved on this host. Pause before entering credentials. Open Recordings to download MP4 and timeline.";
  const turnBusy = busyTurns.has(c?.turn?.status);
  const recovering = uncertainViewerSession === active?.id;
  const recoveryAvailable = viewer?.kind === "native" && viewer.recoveryReady;
  const controllable = hasWriteAccess() && state.fresh && active?.status === "ready" && (snapshotControls(active) || (viewing === "live" && viewer?.kind === "native" && viewer.controlReady));
  $("take-control").hidden = !(controllable || recovering && recoveryAvailable) || !recovering && active.controlOwner === "human";
  text("take-control", recovering ? "Retry take control" : "Take control");
  $("return-control").hidden = !(controllable || recovering && recoveryAvailable) || !recovering && active.controlOwner !== "human";
  text("return-control", recovering ? "Hand back (release)" : "Return control");
  $("reconnect-viewer").hidden = !active || active.viewerKind !== "native" || !(recovering || active.controlOwner === "human");
  $("reconnect-viewer").disabled = !hasWriteAccess() || !state.fresh || active?.status !== "ready" || controlChanging;
  $("take-control").disabled = !hasWriteAccess() || !state.fresh || !(controllable || recovering && recoveryAvailable) || controlChanging;
  $("return-control").disabled = !hasWriteAccess() || !state.fresh || !(controllable || recovering && recoveryAvailable) || controlChanging || !recovering && active.controlReady !== true;
  const human = controllable && !recovering && active.controlOwner === "human" && active.controlReady === true;
  $("human-input").hidden = !human || !snapshotControls(active);
  $("human-type").disabled = !human || humanSending;
  $("human-enter").disabled = !human || humanSending;
  text("ownership", pauseProgress !== null ? `Pausing agent — waiting for the current action to finish (${pauseProgress} s)` : recovering ? "Control unconfirmed · agent paused · no input" : active?.controlOwner === "human" ? active.controlReady === true ? "You have control · Agent paused" : "Pausing agent · waiting for tool completion" : active?.controlOwner === "agent" ? "Agent in control" : "View only");
  // Live 2026-11-07: help text was static ("requires ... viewer integration") even while viewing/controlling.
  text("viewer-help", !active ? "Start a Cloud PC session to watch and direct the agent."
    : active.viewerKind === "native" ? observationMode === "fallback" ? snapshotControls(active) ? "Snapshots · native video unavailable. Take control pauses the agent; click the fresh image, type below, then Return control and send a new instruction." : "Snapshots · native video unavailable. Control remains blocked while native cleanup or a human outcome is unverified. Reconnect viewer, then Retry take control or Hand back (release). End is the last resort." : active.controlOwner === "human" ? (active.controlReady === true && viewer?.controlReady ? "You have control. Return control, then send a new instruction to continue." : "Wait for control confirmation before clicking or typing.") : "Watch the agent work. Take control pauses the agent before you can click or type."
    : active.controlOwner === "human" ? "You control the Cloud PC: click the live image, type below, then Return control to let the agent continue with a new instruction."
    : viewing !== "off" ? "Watching live snapshots (refresh every few seconds). Take control to pause the agent and interact."
    : "Session is ready. Watch live to see the Cloud PC.");
  if (viewing === "live" && recovering) text("view-status", "Native control unconfirmed · agent paused · no input");
  else if (viewing === "live" && observationMode === "fallback") text("view-status", `Snapshots · native video unavailable · ${observationReason} · ${active?.controlOwner === "human" ? "agent paused" : "refresh every 3 seconds"}`);
  else if (viewing === "live" && active?.controlOwner === "human") text("view-status", viewer?.kind === "native" ? viewer.controlReady && !controlChanging ? "Native video · you have control" : "Native video · control pending or ambiguous · no input" : "Live · snapshots · you have control");
  else if (viewing === "live" && viewer?.kind === "native") text("view-status", "Live video");
  // Live 2026-11-27: disabling the textarea while any readiness check was pending left presenters unable
  // to type. Typing is always allowed for authorized presenters; only Send is gated.
  { const c = state.conversation;
    $("message").disabled = !hasWriteAccess() || booting || c?.transportReady !== true ||
      uncertainViewerSession === c?.session?.id || ["human", "unknown"].includes(c?.session?.controlOwner) ||
      ["acquiring", "ending", "unknown"].includes(c?.session?.status) || !!pendingEnd; }
  $("send").disabled = !canSend() || !$("message").value.trim();
  text(
    "turn-status",
    autoStarting ? "Starting your Cloud PC… (~30 s)" : state.sending
      ? "Sending…"
      : state.pending
        ? state.pending.accepted
          ? "Accepted · waiting for agent"
          : "Delivery unknown"
        : turnBusy
          ? "Agent working"
          : canSend()
            ? "Ready"
            : s?.controlOwner === 'human' ? 'Paused for you' : recovering ? "Agent paused · recover control" : "Unavailable",
  );
  text(
    "composer-context",
    denied
      ? "This signed-in account is not authorized. Switch account to an allowed presenter or sign out."
      : !state.me
        ? "Sign in with Microsoft using an authorized presenter account to use browser chat."
        : state.pending
      ? "Checking message delivery. Do not resend yet."
      : recovering ? "Agent paused. Retry take control or Hand back (release); reconnect the viewer if acknowledgement is unavailable. No task will replay."
      : turnBusy ? "The agent is working. Take control to pause it."
      : s?.controlOwner === "human"
        ? "Human control is active. Return control before sending agent actions."
        : canSend()
          ? "Send a message to begin. Your Cloud PC can start automatically."
          : "Browser chat is not ready. Reconnect to verify the current state.",
  );
  $("start-session").hidden = !hasWriteAccess() || state.me?.capabilities?.sessionCheckout !== true || !!active;
  $("start-session").disabled = !sessionStartAllowed() || startingSession;
  if (hasWriteAccess() && typeof state.me?.capabilities?.sessionCheckout === "boolean") {
    const blockers = startBlockers();
    const check = startingSession ? "Start request in progress" : blockers.length ? `Start unavailable · ${blockers.join(", ")}` : "Start available · checks passed";
    if (check !== lastStartCheck) { lastStartCheck = check; clientStep(check); }
  }
  $("verify-release").hidden = !hasWriteAccess() || active?.canVerifyRelease !== true;
  $("verify-release").disabled = !hasWriteAccess() || !state.fresh || active?.canVerifyRelease !== true || verifyingRelease;
  if (releaseProof && (releaseProof.sessionKey !== active?.sessionKey || !hasWriteAccess())) {
    releaseProof = null; $("release-dialog").close(); text("release-evidence", "");
  }
  $("stop").hidden = !active || !hasWriteAccess();
  $("watch").hidden = !active || !hasWriteAccess() || viewing !== 'off';
  $("stop-viewing").hidden = viewing === "off";
  $("stop").disabled =
    !hasWriteAccess() || !active || active.canEnd !== true || ending;
  $("watch").disabled =
    !hasWriteAccess() ||
    !state.fresh ||
    !active ||
    active.canWatch !== true ||
    c?.viewerReady !== true ||
    viewing !== "off" ||
    s.status !== "ready";
  const tone = !state.fresh ? "warn" : !s ? null : s.status === "ready" ? (s.controlOwner === "human" ? "warn" : turnBusy ? "live" : "ok")
    : s.status === "acquiring" || s.status === "ending" ? "live" : s.status === "unknown" ? "error" : null;
  if (tone) $("session-status").dataset.tone = tone; else delete $("session-status").dataset.tone;
  document.body.classList.toggle("control", s?.status === "ready" && s?.controlOwner === "human");
  if (c)
    text(
      "session-status",
      s
        ? {
            acquiring: "Starting your Cloud PC…",
            ready: "Cloud PC ready",
            ending: "Ending · awaiting confirmation",
            ended: "Session ended",
            unknown: "Session status unknown",
          }[s.status] || "Session status unknown"
        : "No Cloud PC session",
    );
  else text("session-status", $('connection-title').textContent || 'Checking your workspace…');
  if (state.fresh && c && s?.status === 'ready') text('connection-detail',s.controlOwner === 'human' ? 'You have control · Agent paused.' : turnBusy ? 'The agent is working.' : 'Your Cloud PC is active.');
  if (!state.fresh) text('session-status',$('connection-title').textContent || 'Connection interrupted');
  for(const id of ['take-control','return-control','watch']) $(id).classList.toggle('primary',!$(id).hidden && !$(id).disabled);
  if (viewing === "off") {
    text(
      "stage-title",
      !c
        ? "No live connection"
        : !s
          ? "No Cloud PC session"
          : s.status === "acquiring"
            ? "Starting your Cloud PC…"
            : s.status === "ended"
              ? "Cloud PC session ended"
              : s.status === "unknown"
                ? "Session status unknown"
                : "Live view not connected",
    );
    text(
      "stage-detail",
      !c
        ? denied
          ? "This signed-in account is not authorized. Switch account to an allowed presenter or sign out. No desktop is being streamed."
          : state.me
            ? "Signed in. Browser conversation and live viewing are not configured. Session status is unavailable; no desktop is being streamed."
            : "Sign in with Microsoft using an authorized presenter account to see session status. No desktop is being streamed."
        : !active
          ? state.me?.capabilities?.sessionCheckout === false
            ? "Chat is connected. Cloud PC checkout is disabled pending approval. No desktop session has been started."
            : "Send your first message or choose Start Cloud PC. Opening Agent Harness never starts a paid session."
          : c.viewerReady !== true
            ? "Your Cloud PC is connected, but live viewing is unavailable."
            : "Choose Watch live to connect. The Cloud PC session continues even when you stop viewing.",
    );
  }
}
function renderMessages() {
  const host = $("messages"),
    atBottom = host.scrollHeight - host.scrollTop - host.clientHeight < 80;
  const messages = state.conversation.messages;
  host.replaceChildren();
  if (!messages.length) {
    const empty = document.createElement("p");
    empty.className = "chat-empty muted";
    empty.textContent =
      "What would you like to do? Choose a saved prompt or write a message.";
    host.append(empty);
  }
  for (const m of messages) {
    const row = document.createElement("div");
    row.className = `message ${m.role === "user" ? "user" : ""}`;
    const who = document.createElement("div");
    who.className = "who";
    who.textContent =
      m.role === "user"
        ? "You"
        : m.role === "assistant"
          ? state.me?.agent || "Harness agent"
          : "Service";
    const p = document.createElement("p");
    p.textContent = m.text;
    row.append(who, p);
    host.append(row);
  }
  if (atBottom) host.scrollTop = host.scrollHeight;
}
function validSnapshot(c) {
  return !!(
    c &&
    typeof c.id === "string" &&
    c.id &&
    Number.isSafeInteger(c.sequence) &&
    c.sequence >= 0 &&
    Number.isFinite(Date.parse(c.occurredAt)) &&
    typeof c.transportReady === "boolean" &&
    typeof c.canSend === "boolean" &&
    Array.isArray(c.messages) &&
    c.messages.every(
      (m) =>
        m &&
        typeof m.id === "string" &&
        ["user", "assistant", "service"].includes(m.role) &&
        typeof m.text === "string",
    ) &&
    (c.session === null ||
      (c.session &&
        typeof c.session.id === "string" &&
        ["acquiring", "ready", "ending", "ended", "unknown"].includes(
          c.session.status,
        ))) &&
    (c.turn === null ||
      (c.turn &&
        typeof c.turn.id === "string" &&
        [
          "accepted",
          "queued",
          "running",
          "cancelling",
          "completed",
          "failed",
          "cancelled",
        ].includes(c.turn.status)))
  );
}
function applySnapshot(c) {
  if (!validSnapshot(c))
    throw new Error("The service returned an invalid conversation state.");
  const old = state.conversation;
  if (old && c.id !== old.id)
    throw new Error("The service returned a different conversation.");
  if (old && c.sequence < old.sequence) return false;
  if (
    c.session &&
    c.session.id !== old?.session?.id &&
    retiredSessions.has(c.session.id)
  )
    return false;
  if (
    old?.session &&
    c.session?.id === old.session.id &&
    old.session.status === "ended" &&
    c.session.status !== "ended"
  )
    return false;
  if (
    old?.session &&
    (old.session.status === "ended" || old.session.id !== c.session?.id)
  )
    retiredSessions.add(old.session.id);
  const changed = !old || old.sequence !== c.sequence;
  state.conversation = c;
  if (c.session?.status === "ended") sessionStartKey = null;
  state.fresh = true;
  state.lastHeartbeat = Date.now();
  if (
    pendingEnd &&
    c.session?.id === pendingEnd.sessionId &&
    c.session.status === "ended"
  )
    pendingEnd = null;
  if (
    viewerSession &&
    (c.session?.id !== viewerSession || c.session?.status !== "ready" || c.session?.canWatch !== true || c.viewerReady !== true)
  )
    stopViewing();
  if (state.pending) {
    const result = c.submissions?.find(
      (x) => x.clientRequestId === state.pending.key,
    );
    if (result?.status === "accepted") state.pending = null;
    // An accepted receipt whose turn has already finished must not keep the composer blocked.
    else if (state.pending?.accepted && c.turn && !busyTurns.has(c.turn.status)) state.pending = null;
    if (result?.status === "rejected") {
      if (!$("message").value) $("message").value = state.pending.text;
      state.pending = null;
      error(
        "The server confirms that the last message was not accepted. You may send it again.",
      );
    }
  }
  if (changed) {
    renderMessages();
    text(
      "last-event",
      `Server state · ${new Date(c.occurredAt).toLocaleTimeString()}`,
    );
    acceptActivity(c.activity);
  }
  banner(
    c.transportReady === true
      ? "Workspace connected"
      : "Browser transport not configured",
    c.transportReady === true
      ? "Ready for your next instruction."
      : "Presenter access is verified, but the agent conversation transport is not ready.",
  );
  render();
  return true;
}
async function readSnapshot(epoch = state.epoch) {
  const c = await api(conversationPath());
  if (epoch === state.epoch) {
    applySnapshot(c);
    // Diagnostics are independent of the authoritative click-path snapshot.
    if (shell?.current === "activity") void readActivity();
  }
}
let readingActivity = false;
async function readActivity() {
  if (readingActivity || !authorized() || shell?.current !== "activity" || document.hidden) return;
  const epoch = state.epoch; readingActivity = true;
  try { const log = await api("/ui/activity"); if (epoch === state.epoch) acceptActivity(log.entries); }
  catch { /* Optional diagnostics never gate clicks or change session freshness. */ }
  finally { readingActivity = false; }
}
setInterval(() => { if (!state.source || state.source.readyState !== EventSource.OPEN) void readActivity(); }, 10000);
function stale(message) {
  state.fresh = false;
  if (viewing !== "off") stopViewing();
  banner("Connection interrupted", message);
  render();
}
function reconnectEvents(epoch) {
  if (epoch !== state.epoch || !authorized()) return;
  disconnectEvents();
  stale(
    "New messages are paused. Reconnecting safely; no task or session action will be replayed.",
  );
  const delay = Math.min(30000, 1500 * 2 ** Math.min(state.retries++, 5));
  state.retry = setTimeout(async () => {
    try {
      await readSnapshot(epoch);
      if (epoch === state.epoch && authorized()) openEvents(epoch);
    } catch (e) {
      if (epoch === state.epoch && authorized()) {
        error(e.message);
        reconnectEvents(epoch);
      }
    }
  }, delay);
}
function openEvents(epoch) {
  if (epoch !== state.epoch) return;
  state.source?.close();
  const source = new EventSource(
    `${conversationPath("/events")}?after=${state.conversation.sequence}`,
    { withCredentials: true },
  );
  state.source = source;
  source.addEventListener("open", () => {
    if (source === state.source) {
      state.retries = 0;
      state.lastHeartbeat = Date.now();
    }
  });
  source.addEventListener("heartbeat", () => {
    if (source === state.source) state.lastHeartbeat = Date.now();
  });
  source.addEventListener("session", (event) => {
    if (epoch !== state.epoch || source !== state.source) return;
    try { applySnapshot(JSON.parse(event.data)); } catch { reconnectEvents(epoch); }
  });
  source.addEventListener("activity", (event) => {
    if (epoch !== state.epoch || source !== state.source) return;
    try { acceptActivity(JSON.parse(event.data).entries); } catch { /* Invalid activity is not a state receipt. */ }
  });
  source.addEventListener("state", (event) => {
    if (epoch !== state.epoch || source !== state.source) return;
    try {
      const e = JSON.parse(event.data);
      if (
        e.conversationId !== state.conversation.id ||
        !Number.isSafeInteger(e.sequence) ||
        e.sequence <= state.conversation.sequence ||
        e.snapshot?.sequence !== e.sequence ||
        e.sessionId !== (e.snapshot?.session?.id ?? null)
      )
        return;
      applySnapshot(e.snapshot);
    } catch {
      reconnectEvents(epoch);
    }
  });
  source.onerror = () => {
    if (source === state.source && epoch === state.epoch)
      reconnectEvents(epoch);
  };
}
async function boot() {
  if (booting) return;
  booting = true;
  $("refresh").disabled = true;
  disconnectEvents();
  stopViewing();
  state.fresh = false;
  render();
  error();
  const epoch = ++state.epoch;
  banner(
    "Checking browser connection…",
    "Verifying your presenter access. No Cloud PC starts when this page opens.",
  );
  try {
    const me = await api("/ui/me");
    if (epoch !== state.epoch) return;
    if (me.authenticated === true && me.authorized === false && me.error === "presenter_denied") {
      lock(); // Clear any previous presenter's messages, session and viewer first.
      state.me = me; // Account exit only; authorized()/hasWriteAccess() remain false.
      text("presenter", typeof me.displayName === "string" ? me.displayName : "Signed-in account");
      $("signin").hidden = true;
      banner("Presenter access denied", "You are signed in, but this account is not an allowed presenter. Switch account or sign out to continue.");
      return;
    }
    // The host's current F0-gated route is identity-only. This compatibility
    // shape may display a name, but can NEVER authorize chat/session/view writes.
    if (
      !Object.hasOwn(me, "authorized") &&
      me.authenticated === true &&
      me.capabilities?.chat === false &&
      me.capabilities?.stream === false
    ) {
      lock();
      state.me = me; // Identity only: authorized()/CSRF/write gates remain false.
      text(
        "presenter",
        typeof me.presenter === "string" ? me.presenter : "Signed-in presenter",
      );
      $("signin").hidden = true;
      banner(
        "Browser transport not configured",
        "Presenter sign-in is verified. Browser conversation and same-page live viewing are not configured. No Cloud PC has been started.",
      );
      return;
    }
    if (me.authorized !== true)
      throw new Error("Presenter access is not authorized.");
    state.me = me;
    $("signin").hidden = true;
    text("presenter", me.displayName || "Authorized presenter");
    let id = me.conversationId;
    if (activityOwner && activityOwner !== id) clearActivity();
    activityOwner = id;
    if (!id && (me.chatReady !== true || !hasWriteAccess())) {
      banner(
        "Browser transport not configured",
        "Presenter access is verified, but a usable conversation channel has not been confirmed.",
      );
      render();
      return;
    }
    if (!id)
      id = (
        await api("/ui/conversations", {
          method: "POST",
          body: {},
          key: crypto.randomUUID(),
        })
      ).id;
    if (epoch !== state.epoch) return;
    if (typeof id !== "string" || !id)
      throw new Error("The server did not provide a conversation.");
    if (state.pending && state.conversation?.id !== id)
      throw new Error(
        "The previous message outcome is unknown. Do not start another task until it is reconciled.",
      );
    if (state.conversation?.id !== id) {
      retiredSessions.clear();
      state.conversation = { id };
    }
    await readSnapshot(epoch);
    if (epoch === state.epoch) { openEvents(epoch); void profiles.read(); loadPage(shell.current); }
  } catch (e) {
    if (epoch === state.epoch) {
      state.fresh = false;
      banner(
        "Browser connection unavailable",
        `${e.message} Reconnect after the same-origin /ui integration is configured. No task has been replayed.`,
      );
      // A denied 200 response must never leave the previous identity/data visible.
      if (!state.me || e.message.includes("not authorized")) {
        lock();
        banner(
          "Browser connection unavailable",
          "The same-origin /ui service is unavailable or presenter access is not authorized.",
        );
      }
    }
  } finally {
    booting = false;
    $("refresh").disabled = false;
    render();
  }
}
$("composer").addEventListener("submit", async (event) => {
  event.preventDefault();
  const value = $("message").value.trim();
  clientStep("Chat submitted · checking readiness");
  if (!canSend() || !value) { clientStep("Chat blocked · readiness checks did not pass", true); return; }
  clientStep("Chat checks passed");
  const epoch = state.epoch,
    key = crypto.randomUUID();
  state.sending = true;
  error();
  render();
  try {
    if (profiles.autoStart && !activeSession() && state.me?.capabilities?.sessionCheckout === true) {
      autoStarting = true; render();
      await startCloudPC();
      const deadline = Date.now() + 120000;
      while (epoch === state.epoch && activeSession()?.status === 'acquiring' && Date.now() < deadline) {
        await new Promise(r=>setTimeout(r,500));
        await readSnapshot(epoch);
      }
      if (epoch !== state.epoch || !hasWriteAccess() || activeSession()?.status !== 'ready' || activeSession()?.controlOwner === 'human') {
        error('Cloud PC start is not confirmed. Your message was not sent. Reconnect to check status; do not start another PC.');
        return;
      }
      autoStarting = false;
    }
    if (epoch !== state.epoch || !hasWriteAccess()) return;
    state.pending = { key, text: value, accepted: false };
    const result = await api(conversationPath("/turns"), {
      method: "POST",
      key,
      body: { text: value, clientRequestId: key },
    });
    if (epoch !== state.epoch) return;
    if (!result.turnId || result.clientRequestId !== key)
      throw new Error("No valid acceptance receipt was returned.");
    if (state.pending?.key === key) state.pending.accepted = true;
    $("message").value = "";
  } catch (e) {
    if (epoch !== state.epoch) return;
    error(
      `${e.message} Delivery is unknown until the server reconciles this request. Do not resend.`,
    );
    // Even HTTP errors may have followed a partial write: never infer rejection.
  } finally {
    autoStarting = false;
    state.sending = false;
    render();
  }
});
$("message").addEventListener("input", render);
$("message").addEventListener("keydown", (event) => {
  if (!$('prompt-picker').hidden && !event.isComposing) {
    if(event.key==='Enter' && !event.shiftKey) { event.preventDefault(); $('prompt-picker').querySelector('button')?.click(); return; }
    if(event.key==='ArrowDown') { event.preventDefault(); $('prompt-picker').querySelector('button')?.focus(); return; }
    if(event.key==='Escape') { $('prompt-picker').hidden=true; return; }
  }
  if (event.key === "Enter" && !event.shiftKey && !event.isComposing) {
    event.preventDefault();
    $("composer").requestSubmit();
  }
});
$("account-actions").addEventListener("submit", () => {
  // Native same-origin form navigation carries CSRF/Origin and follows OIDC redirects.
  // Stop local observation; signing out does NOT assert Cloud PC release or replay work.
  state.epoch++;
  disconnectEvents();
  stopViewing();
  state.fresh = false;
});
let recordingBusy = false;
let readingRecordings = false;
let recordings = [], recordingRetention = 7;
const recordingSelection = new Set(), recordingSort = {key: "startedAt", dir: -1};
const RECORDING_STATUS = {recording: ["live", "Recording now"], paused: ["warn", "Paused"], preparing: ["warn", "Preparing video"], ready: ["ok", "Ready"], novideo: ["", "No video"]};
function recordingStatus(r) { return r.on ? "recording" : !r.ended ? "paused" : r.assembling ? "preparing" : r.mp4Ready ? "ready" : "novideo"; }
const minutes = s => `${Math.floor(s / 60)}:${String(Math.round(s % 60)).padStart(2, "0")}`;
const megabytes = b => `${(Number(b || 0) / 1048576).toFixed(1)} MB`;
async function readRecordings() {
  if (readingRecordings || !authorized() || shell?.current !== "recordings" || document.hidden) return;
  readingRecordings = true;
  const epoch = state.epoch;
  try {
    const result = await api("/ui/recordings");
    if (epoch !== state.epoch) return;
    if (!Array.isArray(result.recordings)) throw new Error("Recording list unavailable.");
    text("recording-warning", result.warning || ""); $("recording-warning").hidden = !result.warning;
    if (Number.isInteger(result.retentionDays)) { recordingRetention = result.retentionDays; text("recordings-intro", `Screenshot recordings of your Cloud PC sessions. Kept ${recordingRetention} day${recordingRetention === 1 ? "" : "s"}. No audio is recorded.`); }
    recordings = result.recordings.filter(r => typeof r.id === "string" && /^[a-f0-9-]{36}$/i.test(r.id))
      .map(r => ({...r, startedAt: Date.parse(r.startedAt) || 0, durationSeconds: Number(r.durationSeconds) || 0, frameCount: Number(r.frameCount) || 0, sizeBytes: Number(r.sizeBytes) || 0}));
    for (const id of [...recordingSelection]) if (!recordings.some(r => r.id === id && r.ended)) recordingSelection.delete(id);
    renderRecordings();
  } catch { if (epoch === state.epoch) text("recording-list-status", "Recordings unavailable. Refresh to retry."); }
  finally { readingRecordings = false; }
}
function renderRecordings() {
  if (!authorized()) { $("recordings").replaceChildren(); text("recording-list-status", ""); $("nav-recordings-count").hidden = true; $("recordings-delete").disabled = true; return; }
  const q = $("recordings-search").value.trim().toLowerCase(), f = $("recordings-filter").value;
  const rows = recordings.filter(r => (!f || recordingStatus(r) === f) && (!q || new Date(r.startedAt).toLocaleString().toLowerCase().includes(q)))
    .sort((a, b) => compare(a, b, recordingSort.key, recordingSort.dir));
  const write = hasWriteAccess();
  $("recordings").replaceChildren(...rows.map(r => {
    const status = recordingStatus(r), [tone, label] = RECORDING_STATUS[status];
    const box = el("input", {type: "checkbox", "aria-label": `Select recording from ${new Date(r.startedAt).toLocaleString()}`, checked: recordingSelection.has(r.id), disabled: !r.ended || !write});
    box.addEventListener("change", () => { box.checked ? recordingSelection.add(r.id) : recordingSelection.delete(r.id); renderRecordings(); });
    return el("tr", {class: recordingSelection.has(r.id) ? "selected" : null},
      el("td", {class: "cb"}, box),
      el("td", {}, el("b", {text: new Date(r.startedAt).toLocaleString(undefined, {month: "short", day: "numeric", hour: "numeric", minute: "2-digit"})}), el("span", {class: "sub", text: `${r.ended ? "Harness agent session" : "Current session"} · ${minutes(r.durationSeconds)}`})),
      el("td", {class: "num hide-phone", text: minutes(r.durationSeconds)}),
      el("td", {class: "num hide-narrow", text: String(r.frameCount)}),
      el("td", {class: "num hide-narrow", text: megabytes(r.sizeBytes)}),
      el("td", {}, el("span", {class: `badge ${tone}`, text: label})),
      el("td", {}, el("div", {class: "acts"},
        iconButton("play_circle", "Play", () => openRecording(r), r.mp4Ready !== true),
        iconButton("arrow_download", "Download MP4", () => downloadRecording(r, "mp4"), r.mp4Ready !== true || !write),
        iconButton("document_copy", "Download timeline", () => downloadRecording(r, "timeline"), !write),
        iconButton("delete", "Delete", () => deleteRecordings([r]), r.ended !== true || !write))));
  }));
  if (!rows.length) $("recordings").replaceChildren(el("tr", {}, el("td", {colspan: "7", class: "empty", text: recordings.length ? "No recordings match." : "No recordings yet. Turn on Recording during a session to save one."})));
  const total = recordings.reduce((a, r) => a + r.sizeBytes, 0);
  text("recording-list-status", recordings.length ? `${rows.length} of ${recordings.length} recordings · ${megabytes(total)}` : "No recordings yet.");
  $("nav-recordings-count").hidden = !recordings.length; text("nav-recordings-count", String(recordings.length));
  $("recordings-delete").disabled = !recordingSelection.size || !write;
  $("recordings-delete").lastChild.textContent = recordingSelection.size ? `Delete ${recordingSelection.size} selected` : "Delete selected";
  const finished = rows.filter(r => r.ended);
  $("recordings-all").checked = finished.length > 0 && finished.every(r => recordingSelection.has(r.id));
  $("recordings-all").disabled = !finished.length || !write;
}
async function fetchRecording(r, format) {
  return (await api(`/ui/recordings/${encodeURIComponent(r.id)}/${format}`, {method: "POST", binary: "recording"})).blob;
}
async function downloadRecording(r, format) {
  const epoch = state.epoch;
  try {
    const blob = await fetchRecording(r, format);
    if (epoch !== state.epoch) return;
    const url = URL.createObjectURL(blob), anchor = document.createElement("a");
    anchor.href = url; anchor.download = `studio-recording.${format === "mp4" ? "mp4" : "json"}`; anchor.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  } catch { text("recording-list-status", "Download unavailable; refresh recordings and retry."); }
}
async function deleteRecordings(rows) {
  if (!hasWriteAccess() || !rows.length) return;
  const one = rows.length === 1;
  if (!(await confirmDialog({title: one ? "Delete this recording?" : `Delete ${rows.length} recordings?`,
    detail: `${one ? "The video and its timeline are" : "The videos and their timelines are"} deleted now instead of after ${recordingRetention} days. This can't be undone.`}))) return;
  let failed = 0;
  for (const r of rows) {
    try { await api(`/ui/recordings/${encodeURIComponent(r.id)}`, {method: "DELETE"}); recordingSelection.delete(r.id); } catch { failed++; }
  }
  if (openRecordingId && rows.some(r => r.id === openRecordingId)) closeRecording();
  await readRecordings();
  if (failed) text("recording-list-status", "Some recordings were not deleted; active session recordings cannot be deleted.");
}
// Player panel: the MP4 and the timeline are fetched with the same POST routes as downloads, then shown locally.
let openRecordingId = null, recordingUrl = null;
function closeRecording() {
  openRecordingId = null;
  // The <video> exists only while a recording is open, so live sessions never carry a media element.
  document.querySelector("#recording-player video")?.remove();
  if (recordingUrl) { URL.revokeObjectURL(recordingUrl); recordingUrl = null; }
  if ($("recording-dialog").open) $("recording-dialog").close();
}
async function openRecording(r) {
  closeRecording(); openRecordingId = r.id; const epoch = state.epoch;
  text("recording-dialog-title", new Date(r.startedAt).toLocaleString(undefined, {weekday: "short", month: "short", day: "numeric", hour: "numeric", minute: "2-digit"}));
  $("recording-facts").replaceChildren(
    el("div", {}, el("b", {text: minutes(r.durationSeconds)}), "Length"),
    el("div", {}, el("b", {text: String(r.frameCount)}), "Screenshots"),
    el("div", {}, el("b", {text: megabytes(r.sizeBytes)}), "Size"));
  $("recording-events").replaceChildren(); text("recording-player-status", "Loading video…");
  $("recording-download-video").onclick = () => downloadRecording(r, "mp4"); $("recording-download-video").disabled = r.mp4Ready !== true || !hasWriteAccess();
  $("recording-download-events").onclick = () => downloadRecording(r, "timeline");
  $("recording-delete").onclick = () => deleteRecordings([r]); $("recording-delete").disabled = !r.ended || !hasWriteAccess();
  $("recording-dialog").showModal();
  try {
    const video = await fetchRecording(r, "mp4");
    if (epoch !== state.epoch || openRecordingId !== r.id) return;
    recordingUrl = URL.createObjectURL(video);
    $("recording-player").prepend(el("video", {controls: true, playsinline: true, preload: "metadata", src: recordingUrl, "aria-label": "Recording video"}));
    text("recording-player-status", "");
  } catch { if (openRecordingId === r.id) { text("recording-player-status", "Video unavailable. Download the events instead."); $("recording-download-video").disabled = true; } }
  try {
    const timeline = JSON.parse(await (await fetchRecording(r, "timeline")).text());
    if (epoch !== state.epoch || openRecordingId !== r.id || !Array.isArray(timeline.events)) return;
    const start = Date.parse(timeline.startedAt) || r.startedAt;
    $("recording-events").replaceChildren(...timeline.events.filter(e => typeof e?.caption === "string").map(e => {
      const kind = String(e.kind || ""), at = Date.parse(e.at) || start;
      const who = /^(Control|HumanInput)/.test(kind) ? "you" : /gap|off/.test(kind) ? "gap" : /^(Desktop|Chat|Model)/.test(kind) ? "agent" : "";
      return el("li", {class: who || null}, el("time", {text: minutes(Math.max(0, (at - start) / 1000)), title: new Date(at).toLocaleTimeString()}), el("span", {class: "dot", "aria-hidden": "true"}),
        el("span", {text: PLAIN[kind] || e.caption}));
    }));
  } catch { /* The video still plays without its event list. */ }
}
$("close-recording").addEventListener("click", closeRecording);
$("recording-dialog").addEventListener("close", () => { if (openRecordingId) closeRecording(); });
$("recordings-search").addEventListener("input", renderRecordings);
$("recordings-filter").addEventListener("change", renderRecordings);
$("recordings-delete").addEventListener("click", () => deleteRecordings(recordings.filter(r => recordingSelection.has(r.id))));
$("recordings-all").addEventListener("change", () => {
  const visible = [...$("recordings").querySelectorAll("input[type=checkbox]:not(:disabled)")].length;
  if (!visible) return;
  const q = $("recordings-search").value.trim().toLowerCase(), f = $("recordings-filter").value;
  for (const r of recordings) if (r.ended && (!f || recordingStatus(r) === f) && (!q || new Date(r.startedAt).toLocaleString().toLowerCase().includes(q)))
    $("recordings-all").checked ? recordingSelection.add(r.id) : recordingSelection.delete(r.id);
  renderRecordings();
});
sortableHeaders($("recordings").closest("table"), recordingSort, renderRecordings);
setInterval(() => { if (authorized() && document.visibilityState === "visible") readRecordings(); }, 30000);
$("refresh-recordings").addEventListener("click", readRecordings);
$("recording-toggle").addEventListener("click", async () => {
  const session = activeSession();
  if (!hasWriteAccess() || !state.fresh || !session?.recordingId || recordingBusy) return;
  recordingBusy=true; render();
  try {
    await api(`/ui/recordings/${encodeURIComponent(session.recordingId)}/toggle`, {method:"POST", body:{on:session.recordingOn !== true}});
    await readSnapshot(state.epoch); await readRecordings();
  } catch { error("Recording change not confirmed. Refresh session state before trying again."); }
  finally { recordingBusy=false; render(); }
});
$("refresh").addEventListener("click", boot);
for (const name of ["chat", "live"]) {
  $(`tab-${name}`).addEventListener("click", () => selectTab(name));
  $(`tab-${name}`).addEventListener("keydown", (event) => {
    if (["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) {
      event.preventDefault();
      const next =
        event.key === "Home"
          ? "chat"
          : event.key === "End"
            ? "live"
            : name === "chat"
              ? "live"
              : "chat";
      selectTab(next);
      $(`tab-${next}`).focus();
    }
  });
}
function selectTab(name) {
  document.querySelector(".cockpit").dataset.mobileView = name;
  for (const tab of ["chat", "live"]) {
    $(`tab-${tab}`).setAttribute("aria-selected", String(tab === name));
    $(`tab-${tab}`).tabIndex = tab === name ? 0 : -1;
  }
}
// Viewer and end-session integrations are defined below. No speculative SDK is loaded.
let ending = false,
  pendingEnd = null,
  viewing = "off",
  viewerSession = null,
  viewer = null,
  viewController = null,
  viewGeneration = 0,
  viewTimeout = null;
let observationMode = "off", observationReason = "native_unavailable", uncertainViewerSession = null;
function disposeViewer(instance) {
  try {
    Promise.resolve(instance?.disconnect()).catch(() => {});
  } catch {
    /* Never report successful remote cleanup from a local disconnect. */
  }
}
function stopViewing() {
  viewGeneration++;
  clearTimeout(viewTimeout);
  viewController?.abort();
  viewController = null;
  const old = viewer;
  viewer = null;
  disposeViewer(old);
  viewing = "off";
  observationMode = "off";
  viewerSession = null;
  $("viewer-host").replaceChildren();
  $("viewer-host").hidden = true;
  $("empty-stage").hidden = false;
  $("stage").classList.remove("stale");
  $("stop-viewing").disabled = true;
  text("view-status", "Not connected");
}
$("stop-viewing").addEventListener("click", () => {
  stopViewing();
  render();
});
$("watch").addEventListener("click", () => startViewing());
$("reconnect-viewer").addEventListener("click", () => startViewing(true));
async function startViewing(reconnect = false) {
  if ((!reconnect && $("watch").disabled) || (reconnect && $("reconnect-viewer").disabled) || !state.fresh || !activeSession()) return;
  if (reconnect) uncertainViewerSession = activeSession().id;
  const epoch = state.epoch, sessionId = activeSession().id;
  const native = activeSession().viewerKind === "native";
  stopViewing();
  const generation = viewGeneration;
  viewing = "connecting"; viewerSession = sessionId;
  viewController = new AbortController(); const signal = viewController.signal;
  const path = conversationPath();
  const nativeAbort = new AbortController();
  const nativeSignal = AbortSignal.any([signal, nativeAbort.signal]);
  const current = () => generation === viewGeneration && epoch === state.epoch &&
    activeSession()?.id === sessionId && activeSession()?.status === "ready" && !signal.aborted;
  const host = $("viewer-host");
  host.inert = false; host.style.pointerEvents = "auto";
  text("view-status", "Connecting · not live");
  text("stage-title", "Connecting to Cloud PC");
  text("stage-detail", "Waiting for native video. SDK Connected is not proof of visible pixels.");
  $("stop-viewing").disabled = false; error(); render();
  let fallingBack = false, fallbackReason = "native_unavailable", phase = "native_module_failed";
  const notice = mode => {
    if (!current()) return;
    clearTimeout(viewTimeout); viewing = "live"; observationMode = mode;
    host.hidden = false; $("empty-stage").hidden = true;
    text("view-status", mode === "native" ? "Live video"
      : mode === "fallback" ? `Snapshots · native video unavailable · ${fallbackReason} · refresh every 3 seconds` : "Live · snapshots · view only");
    render();
  };
  const fallback = async (reason = "sdk_connect_timeout") => {
    if (!current() || fallingBack) return; fallingBack = true; fallbackReason=viewerReason(reason);observationReason=fallbackReason;
    clearTimeout(viewTimeout); nativeAbort.abort(); disposeViewer(viewer); viewer = null;
    observationMode = native ? "fallback" : "snapshots";
    clientStep(native ? `Snapshots · native video unavailable · ${fallbackReason}` : "Snapshot viewer connecting", native);
    if(native) api(path+"/viewer-event", {method:"POST",body:{sessionId,state:"fallback",reason:fallbackReason}}).catch(()=>{});
    host.inert=false;host.style.pointerEvents="auto";host.hidden=false;
    try {
      const adapter=await import("/snapshot-viewer.js");
      if(!current())return;
      const instance=await adapter.connect({element:host,sessionId,signal,
        capture:requestSignal=>api(path+"/frame",{method:"POST",body:{sessionId},binary:true,signal:requestSignal}),
        onStatus(status){
          if(!current())return;
          if(status.state==="connected" && status.frameObserved)notice(native?"fallback":"snapshots");
          else if(status.state==="disconnected") {stopViewing();error("Snapshots unavailable. The Cloud PC may still be allocated.");render();}
          else {host.hidden=true;viewing="connecting";text("view-status",native?`Snapshots · native video unavailable · ${fallbackReason} · waiting for fresh snapshot`:"Connecting · not live");render();}
        }});
      if(!current()){disposeViewer(instance);return;} viewer=instance;render();
    }catch{if(current()){stopViewing();error("Native video and snapshots unavailable. The session may still be allocated; End remains available.");render();}}
  };
  if(!native){await fallback();return;}
  viewTimeout=setTimeout(fallback,20000);
  try {
    const adapter=await import("/native-viewer.js");
    if(!current())return;
    phase="viewer_ticket_network";
    let ticket=await api(path+(reconnect ? "/viewer-reconnect" : "/viewer-ticket"),{method:"POST",body:{sessionId},signal});
    if(ticket.sessionId!==sessionId || typeof ticket.ticket!=="string" || !ticket.ticket || !(Date.parse(ticket.expiresAt)>Date.now()))throw viewerError("viewer_ticket_invalid");
    if(!current())return;
    const routes={redeem:"viewer-redeem",prepare:"viewer-control",status:"viewer-control-status",ack:"viewer-ack",close:"viewer-close"};
    phase="sdk_connect_failed";
    const instance=await adapter.connect({element:host,ticket:ticket.ticket,sessionId,signal:nativeSignal,
      api:async(action,body)=>{try{return await api(path+"/"+routes[action],{method:"POST",body,...(action==="close"?{}:{signal:nativeSignal})});}catch(e){if(action==="redeem")throw viewerError(e.status?`viewer_redeem_${e.status}`:"viewer_redeem_network");throw e;}},
      onStatus(status){
        if(!current() || fallingBack)return;
        if(status.state==="connected") {
          notice("native");clientStep("Native viewer SDK connected · verify visible video");
          api(path+"/viewer-event",{method:"POST",body:{sessionId,state:"connected"}}).catch(()=>{});
        }else if(status.state === "control-ambiguous") {
          uncertainViewerSession=sessionId;render();
        }else if(status.state === "pausing") {
          pauseProgress=status.elapsedSeconds;render();
        }else if(status.state === "connecting") {
          viewing="connecting";host.hidden=true;$("empty-stage").hidden=false;text("view-status","Connecting · not live");
          clearTimeout(viewTimeout);viewTimeout=setTimeout(fallback,20000);render();
        }else if(["error","disconnected","expired"].includes(status.state)) {
          if(status.uncertain || activeSession()?.controlOwner==="human") {uncertainViewerSession=sessionId;error("Native control outcome ambiguous. Agent remains paused. Reconnect viewer, then Retry take control or Hand back (release). Do not type until acknowledged; End is the last resort.");}
          fallback(status.reason || "sdk_error");
        }
      }});
    ticket=null;
    if(!current() || fallingBack){disposeViewer(instance);return;}
    viewer=instance;render();
  }catch(e){const reason=e.status?`viewer_ticket_${e.status}`:viewerReason(e,phase);if(current())await fallback(reason);else if(e.status===401||e.status===403)error(`Native video unavailable · ${viewerReason(reason)}. Sign in with an authorized presenter.`);}
}
let confirmingStart = false;
async function startCloudPC() {
  clientStep("Start clicked");
  if ($("start-session").disabled || $("start-session").hidden || startingSession) { clientStep("Start blocked · checks did not pass", true); return; }
  if (!sessionStartAllowed()) { clientStep(`Start blocked · checks did not pass: ${startBlockers().join(", ")}`, true); error(`Start is not available yet (${startBlockers().join(", ")}). Nothing was started.`); return; }
  // No confirm pop-up (Adam 2026-11-05): window.confirm blurred the page and silently cancelled Start twice.
  // The button label states the cost; one click sends one idempotent request.
  startingSession = true; render(); error();
  try {
    clientStep("Start checks · refreshing presenter access and session state");
    const me = await api("/ui/me"); // Capabilities can change while a tab is open.
    state.me = me;
    const epoch = state.epoch;
    await readSnapshot(epoch);
    const blockers = startBlockers({ afterConfirm: true });
    if (epoch !== state.epoch) blockers.push("page reconnected");
    if (blockers.length) { clientStep(`Start blocked after refresh: ${blockers.join(", ")}`, true); error(`Session state changed before Start was sent (${blockers.join(", ")}). Nothing was started; click Start again.`); return; }
    clientStep("Start checks passed");
    sessionStartKey ??= crypto.randomUUID();
    await api(conversationPath("/checkout"), { method:"POST", key:sessionStartKey, body:{clientRequestId:sessionStartKey} });
    await readSnapshot(state.epoch);
  } catch (e) {
    error(`${e.message} Start outcome is unknown. Refresh only reads saved status; do not start a second request.`);
  } finally { startingSession = false; render(); }
}
$("start-session").addEventListener("click", startCloudPC);
function startBlockers(opts = {}) {
  const r = [];
  if (!hasWriteAccess()) r.push("no presenter access");
  if (state.me?.capabilities?.sessionCheckout !== true) r.push("sessions disabled");
  if (booting) r.push("still connecting");
  if (document.hidden) r.push("page hidden");
  if (!state.fresh) r.push("status needs a refresh");
  if (!validSnapshot(state.conversation)) r.push("status unavailable");
  if (!opts.afterConfirm && Date.now() - state.lastHeartbeat >= 15000) r.push("live updates stalled");
  if (activeSession()) r.push("a session is already active");
  return r;
}
$("cancel-release").addEventListener("click", () => { releaseProof = null; $("release-dialog").close(); });
$("verify-release").addEventListener("click", async () => {
  if ($("verify-release").disabled) return;
  const epoch = state.epoch, sessionKey = activeSession()?.sessionKey;
  releaseProof = null; verifyingRelease = true; $("confirm-release").disabled = true;
  text("release-evidence", "Checking Agent Harness authority…"); $("release-dialog").showModal(); render();
  try {
    const result = await api(conversationPath("/verify-release"), { method:"POST", body:{sessionKey} });
    if (epoch !== state.epoch || activeSession()?.sessionKey !== sessionKey || !hasWriteAccess()) return;
    text("release-evidence", JSON.stringify({source:result.source, outcome:result.outcome, observedAt:result.observedAt, active:result.active, available:result.available, remoteStatus:result.remoteStatus, note:result.note}, null, 2));
    if (result.canConfirm === true && ["Released","Not allocated"].includes(result.outcome)) {
      releaseProof = {...result,sessionKey,epoch};
      text("confirm-release", `Mark ${result.outcome}`); $("confirm-release").disabled = false;
    }
  } catch(e) { if(epoch === state.epoch) text("release-evidence", `${e.message} No outcome has been marked.`); }
  finally { verifyingRelease = false; render(); }
});
$("confirm-release").addEventListener("click", async () => {
  const p = releaseProof;
  if (!p || $("confirm-release").disabled || !hasWriteAccess() || p.epoch !== state.epoch || p.sessionKey !== activeSession()?.sessionKey) return;
  $("confirm-release").disabled = true; releaseProof = null;
  try {
    const result = await api(conversationPath("/confirm-release"), {method:"POST",body:{sessionKey:p.sessionKey,proof:p.proof,outcome:p.outcome}});
    if (p.epoch !== state.epoch) return;
    if (result.accepted !== true) throw new Error("No recovery receipt.");
    $("release-dialog").close(); await readSnapshot(p.epoch);
  } catch(e) { if(p.epoch === state.epoch) text("release-evidence", `${e.message} Verify again for fresh evidence. No action will replay.`); }
});
$("stop").addEventListener("click", () => {
  if (!$("stop").disabled) {
    $("end-dialog").dataset.sessionId = activeSession().id;
    $("end-dialog").showModal();
  }
});
$("keep-session").addEventListener("click", () => {
  $("end-dialog").close();
  $("stop").focus();
});
$("confirm-end").addEventListener("click", async () => {
  clientStep("End clicked · checking session ownership");
  const sessionId = $("end-dialog").dataset.sessionId;
  if (
    ending ||
    !authorized() ||
    activeSession()?.id !== sessionId ||
    activeSession().canEnd !== true
  ) {
    $("end-dialog").close();
    return;
  }
  const epoch = state.epoch;
  if (pendingEnd?.sessionId !== sessionId)
    pendingEnd = { sessionId, key: crypto.randomUUID() };
  const key = pendingEnd.key;
  ending = true;
  $("end-dialog").close();
  stopViewing();
  error();
  render();
  try {
    const receipt = await api(conversationPath("/end"), {
      method: "POST",
      key,
      body: { sessionId, clientRequestId: key },
    });
    if (epoch !== state.epoch) return;
    if (receipt.accepted !== true)
      throw new Error("No end-session acceptance receipt.");
    await readSnapshot(epoch);
    if (epoch === state.epoch && activeSession())
      error(
        "End requested. Release is not yet confirmed. Reconnect reads status without replaying the end request.",
      );
  } catch (e) {
    if (epoch === state.epoch)
      error(
        `${e.message} End outcome is unknown. Reconnect to check status, or explicitly retry STOP using the same request key.`,
      );
  } finally {
    ending = false;
    render();
    if (!$("stop").disabled) $("stop").focus();
  }
});
setInterval(() => {
  const s=activeSession(); const seconds=Math.ceil((Date.parse(s?.idleEndsAt)-Date.now())/1000);
  const warning=s?.status==='ready' && !busyTurns.has(state.conversation?.turn?.status) && seconds<=120;
  $('idle-warning').hidden=!warning;
  if(warning) text('idle-warning',seconds>0 ? `Cloud PC ends after inactivity in ${Math.floor(seconds/60)}:${String(seconds%60).padStart(2,'0')}. Watch live or send a message to keep working.` : 'Ending your idle Cloud PC…');
},1000);
setInterval(async () => {
  const s=activeSession();
  if(viewing==='live' && !document.hidden && hasWriteAccess() && s?.status==='ready') {
    try { await api(conversationPath('/viewer-activity'),{method:'POST',body:{sessionId:s.id}}); } catch { /* No replay; server idle policy remains authoritative. */ }
  }
},30000);
let nextSessionPoll = 0, sessionPollDelay = 10000;
setInterval(async () => {
  // Healthy SSE carries both chat and session state. Poll only as bounded fallback.
  if (document.hidden || pollingSession || startingSession || !authorized() || !state.conversation || Date.now() < nextSessionPoll ||
      (state.source?.readyState === EventSource.OPEN && Date.now() - state.lastHeartbeat < 45000)) return;
  pollingSession = true;
  try { await readSnapshot(state.epoch); sessionPollDelay = activeSession() ? 10000 : 30000; }
  catch { sessionPollDelay = Math.min(60000, sessionPollDelay * 2); stale("Session status could not be refreshed. No Start or End action was replayed."); }
  finally { nextSessionPoll = Date.now() + sessionPollDelay; pollingSession = false; }
}, 10000);
setInterval(() => {
  if (state.source && Date.now() - state.lastHeartbeat > 45000)
    reconnectEvents(state.epoch);
}, 5000);
window.addEventListener("pagehide", () => {
  state.epoch++;
  disconnectEvents();
  stopViewing();
  state.fresh = false;
  render();
});
// Live 2026-11-06: clicking outside the browser ended the Cloud PC view (blur -> stale -> stopViewing,
// focus -> boot -> stopViewing). Blur still marks state stale so Start cannot dispatch, but an active
// live view keeps running; on focus a viewing page re-reads state without tearing the viewer down.
window.addEventListener("blur", () => {
  if (confirmingStart) return;
  if (viewing !== "off") { state.fresh = false; render(); return; }
  stale("Focus the workspace to verify current state.");
});
window.addEventListener("focus", async () => {
  if (confirmingStart) return;
  if (viewing === "off") { boot(); return; }
  try { state.me = await api("/ui/me"); await readSnapshot(state.epoch); } catch { boot(); }
});
document.addEventListener("visibilitychange", () => {
  if (document.hidden) stale("Workspace paused. No session action is replayed.");
  else boot();
});
let controlChanging = false, humanSending = false, pauseProgress = null;
async function changeControl(controlOwner) {
  const session = activeSession();
  if (!hasWriteAccess() || !state.fresh || !session || session.status !== 'ready' || controlChanging) return;
  const uiEpoch = state.epoch, instance = viewer;
  controlChanging = true; render();
  try {
    if (session.viewerKind === "native" && !snapshotControls(session)) {
      if (viewer?.kind !== "native" || !(viewer.controlReady || viewer.recoveryReady)) throw new Error("Native control unavailable. End the session if human control is active.");
      await viewer.changeControl(controlOwner);
      await readSnapshot(uiEpoch);
      if (uiEpoch !== state.epoch || viewer !== instance || !hasWriteAccess() || !state.fresh || activeSession()?.id !== session.id || activeSession()?.controlOwner !== controlOwner) throw new Error("Control state changed. Reconnect viewer to verify it; no task was replayed.");
      uncertainViewerSession = null; error();
      return;
    }
    const result = await api(conversationPath('/control'), {method:'POST',body:{sessionId:session.id,controlOwner}});
    if (result.accepted !== true || result.session?.id !== session.id || result.session?.controlOwner !== controlOwner || result.session?.controlReady !== true) throw new Error('Control not acknowledged; refresh to inspect it.');
    await readSnapshot(state.epoch);
  } catch (e) { if(session.viewerKind === "native" && !snapshotControls(session)) uncertainViewerSession = session.id; error(e.message); }
  finally { controlChanging = false; pauseProgress = null; render(); }
}
async function humanInput(tool, args) {
  const session = activeSession();
  if (!snapshotControls(session) || !hasWriteAccess() || !state.fresh || session?.controlOwner !== 'human' || session.controlReady !== true || humanSending) return;
  humanSending = true; render();
  try {
    await api(conversationPath('/input'), {method:'POST',key:crypto.randomUUID(),body:{sessionId:session.id,tool,arguments:args}});
    $('human-text').value = '';
  } catch (e) { error(`${e.message} Input may have occurred. Inspect the desktop before another input; it was not retried.`); }
  finally { humanSending = false; render(); }
}
$('take-control').addEventListener('click',()=>changeControl('human'));
$('return-control').addEventListener('click',()=>changeControl('agent'));
$('human-input').addEventListener('submit',e=>{e.preventDefault();if($('human-text').value) humanInput('type_text',{text:$('human-text').value});});
$('human-enter').addEventListener('click',()=>humanInput('press_keys',{keys:['Enter']}));
$('viewer-host').addEventListener('click',e=>{
  if (viewing !== 'live' || !snapshotControls() || e.target.tagName !== 'IMG') return;
  const image=e.target, r=image.getBoundingClientRect();
  if (!image.naturalWidth || !image.naturalHeight || !r.width || !r.height) return;
  const scale=Math.min(r.width/image.naturalWidth,r.height/image.naturalHeight);
  const left=r.left+(r.width-image.naturalWidth*scale)/2, top=r.top+(r.height-image.naturalHeight*scale)/2;
  const x=Math.floor((e.clientX-left)/scale), y=Math.floor((e.clientY-top)/scale);
  if (x<0 || y<0 || x>=image.naturalWidth || y>=image.naturalHeight || Date.now()-Number(image.dataset.observedAt)>15000) return;
  humanInput('click',{x,y});
});
window.addEventListener("pagehide", () => stopViewing());
window.addEventListener("pageshow", (event) => {
  if (event.persisted) boot();
});
const profiles = setupProfiles({state,api,authorized,hasWriteAccess,text,render,applyTheme,go:name=>shell.go(name)});
admin = setupAdmin({state,api,authorized,hasWriteAccess});
// Each page reads its own data only while it is shown; opening Agent Harness never starts work.
function loadPage(name) {
  if (name === "activity") { unseenErrors = 0; $("nav-activity-badge").hidden = true; renderActivity(); void readActivity(); }
  else if (name === "recordings") { renderRecordings(); void readRecordings(); }
  else if (name === "presenters") void admin.readPresenters();
  else if (name === "settings") void admin.readConnections();
  else if (name === "prompts") profiles.renderPrompts();
}
shell = setupShell({onPage: loadPage});
shell.start();
boot();
