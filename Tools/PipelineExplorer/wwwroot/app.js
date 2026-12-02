// Pipeline Explorer: the shared frame. The top configuration (org, project, token, project service,
// branch, workbench, environment), the example tabs, operations with the status bar and activity drawer,
// and pieces the examples share (API calls, dialogs, the file tree). Talks only to the local server
// (/api/...), which holds the token and calls the pipeline.
"use strict";

const $ = (id) => document.getElementById(id);
const ROOTS = ["Assets", "Packages", "ProjectSettings"];

// ── helpers ─────────────────────────────────────────────────────────────────

function h(tag, props = {}, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (v === undefined || v === null || v === false) continue;
    if (k === "class") el.className = v;
    else if (k.startsWith("on") && typeof v === "function") el.addEventListener(k.slice(2), v);
    else if (k === "value") el.value = v;
    else el.setAttribute(k, v === true ? "" : v);
  }
  for (const c of children.flat(Infinity)) if (c !== null && c !== undefined && c !== false) el.append(c);
  return el;
}
// replaceChildren would print null/false as text: drop them.
const put = (el, ...kids) => el.replaceChildren(...kids.flat(Infinity).filter((k) => k !== null && k !== undefined && k !== false));

class ApiError extends Error {
  constructor(status, body) {
    super(body?.error || `HTTP ${status}`);
    this.status = status;
    this.body = body || {};
  }
}

// Every request names the operation it belongs to (X-Op), so the server can group the pipeline calls.
async function call(method, url, body, op) {
  const res = await fetch(url, {
    method,
    headers: { "X-Pipeline-Explorer": "1", ...(op ? { "X-Op": op.id } : {}), ...(body ? { "Content-Type": "application/json" } : {}) },
    body: body ? JSON.stringify(body) : undefined,
  });
  if (!res.ok) {
    let parsed = null;
    try { parsed = await res.json(); } catch { /* not JSON */ }
    throw new ApiError(res.status, parsed);
  }
  return res;
}
const getJson = async (url, op) => (await call("GET", url, null, op)).json();
const postJson = async (url, body, op) => (await call("POST", url, body ?? {}, op)).json();
const enc = encodeURIComponent;
const short = (id) => (id ? String(id).slice(0, 8) : "");
const fmtBytes = (n) => n < 1024 ? `${n} B` : n < 1048576 ? `${(n / 1024).toFixed(1)} KB` : `${(n / 1048576).toFixed(1)} MB`;
const secs = (ms) => ms < 10_000 ? `${(ms / 1000).toFixed(1)} s` : ms < 120_000 ? `${Math.round(ms / 1000)} s` : `${Math.floor(ms / 60000)} min ${Math.round(ms / 1000) % 60} s`;
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const fileName = (path) => path.split("/").pop();
const folderOf = (path) => path.split("/").slice(0, -1).join("/");
const ext = (path) => (/\.([^./]+)$/.exec(path)?.[1] ?? "").toLowerCase();
const KINDS = { prefab: "PRE", unity: "SCN", asset: "AST", mat: "MAT", fbx: "FBX", obj: "OBJ", png: "PNG", psd: "PSD", tga: "TGA", jpg: "JPG",
  cs: "CS", shader: "SHD", shadergraph: "SG", asmdef: "ASM", json: "JSN", txt: "TXT", meta: "META", anim: "ANI", controller: "CTL", xml: "XML" };
const kindOf = (path, isFolder) => isFolder ? "DIR" : KINDS[ext(path)] ?? (ext(path).slice(0, 3).toUpperCase() || "FILE");

function describeError(e) {
  const b = e?.body || {};
  const lines = [e?.message ?? String(e)];
  if (b.requestId && !lines[0].includes(b.requestId)) lines.push(`requestId: ${b.requestId}`);
  if (b.code === "revision_not_validated") lines.push("The project service is still producing this (common right after a cold start). Retry in a minute.");
  if (b.code === "editor_unavailable") lines.push("The project service has no Unity Editor to run this on right now. Retrying won't help until it has one.");
  if (b.code === "invalid_revision") lines.push("The project service doesn't know this revision. Pick another revision or refresh the workbench.");
  if (b.code === "no_preview" || b.causeCode === "no_preview") lines.push("This asset type has no preview.");
  if (b.causeCode === "import_failed" && /Type not found for scriptedImporterTypeName/.test(b.causeDetail ?? ""))
    lines.push("The project doesn't have the importer the service asked for: update the com.unity.pipeline package in the project (and push it to the workbench's branch), then retry.");
  else if (b.terminal) lines.push("The project service says sending this again won't help as things are: something in the project has to change first.");
  if (b.vpn) lines.push("Connect to the corporate VPN and retry.");
  return lines.join("\n");
}

// In-page stand-in for confirm()/prompt(), which the app's browser pane doesn't support.
// Resolves to true/false (confirm), or (when `value` is given) the trimmed text, "" for an empty OK, null when cancelled.
function ask({ title, message, value, placeholder, ok = "OK", danger = false, secret = false }) {
  return new Promise((resolve) => {
    const input = value !== undefined
      ? h("input", { value, placeholder: placeholder ?? "", spellcheck: "false",
          ...(secret ? { type: "password", autocomplete: "off", "data-1p-ignore": true, "data-lpignore": "true" } : {}) })
      : null;
    const cancel = () => done(input ? null : false);
    const done = (v) => { overlay.remove(); resolve(v); };
    const okBtn = h("button", { class: "btn primary" + (danger ? " danger" : ""), onclick: () => done(input ? input.value.trim() : true) }, ok);
    const overlay = h("div", { class: "overlay", onclick: (e) => e.target === overlay && cancel() },
      h("div", { class: "dialog", role: "dialog", "aria-modal": "true", "aria-label": title },
        h("h3", {}, title), message ? h("p", {}, message) : null, input,
        h("div", { class: "row-end" }, h("button", { class: "btn", onclick: cancel }, "Cancel"), okBtn)));
    overlay.addEventListener("keydown", (e) => {
      if (e.key === "Escape") cancel();
      else if (e.key === "Enter" && input) okBtn.click();
    });
    document.body.append(overlay);
    (input ?? okBtn).focus();
    input?.select();
  });
}

// Like ask(), with several fields ({ id, label, value, placeholder, hint }). Resolves to { id: value } or null.
function askFields({ title, message, fields, ok = "OK", error = null }) {
  return new Promise((resolve) => {
    const inputs = fields.map((f) => h("input", { value: f.value ?? "", placeholder: f.placeholder ?? "", spellcheck: "false", "aria-label": f.label,
      ...(f.secret ? { type: "password", autocomplete: "off" } : {}) }));
    const done = (v) => { overlay.remove(); resolve(v); };
    const okBtn = h("button", { class: "btn primary", onclick: () => done(Object.fromEntries(fields.map((f, i) => [f.id, inputs[i].value.trim()]))) }, ok);
    const overlay = h("div", { class: "overlay", onclick: (e) => e.target === overlay && done(null) },
      h("div", { class: "dialog", role: "dialog", "aria-modal": "true", "aria-label": title },
        h("h3", {}, title), message ? h("p", {}, message) : null,
        error ? h("div", { class: "callout bad dialog-error" }, h("span", { class: "dot bad" }), h("div", {}, h("p", {}, error))) : null,
        fields.map((f, i) => h("label", { class: "dialog-field" }, h("span", {}, f.label), inputs[i], f.hint ? h("small", { class: "muted" }, f.hint) : null)),
        h("div", { class: "row-end" }, h("button", { class: "btn", onclick: () => done(null) }, "Cancel"), okBtn)));
    overlay.addEventListener("keydown", (e) => { if (e.key === "Escape") done(null); else if (e.key === "Enter") okBtn.click(); });
    document.body.append(overlay);
    inputs[0]?.focus();
    inputs[0]?.select();
  });
}

// Errors and notices go to the problems panel above the status bar instead of over the page.
// banner(text, "error" | "info", { label, onclick }) adds one (the same text again bumps its count);
// banner(null) clears notices and the ones that offer an action (sign in, start the service…), which
// describe a state that has just been fixed. Plain errors stay until dismissed. Notices fade out.
const Problems = { list: [], seq: 0, open: readPref("problems.open") ?? false };

function banner(text, kind = "error", action = null) {
  if (!text) {
    Problems.list = Problems.list.filter((p) => p.kind === "error" && !p.action && !p.op);
    renderProblems();
    return;
  }
  addProblem({ text, kind, action });
}

function addProblem({ text, kind = "error", action = null, op = null }) {
  let p = Problems.list.find((x) => x.text === text && x.kind === kind);
  if (p) { p.times++; p.at = Date.now(); p.action = action ?? p.action; Problems.list = [p, ...Problems.list.filter((x) => x !== p)]; }
  else { p = { id: ++Problems.seq, text, kind, action, op, at: Date.now(), times: 1 }; Problems.list.unshift(p); }
  if (Problems.list.length > 50) Problems.list.length = 50;
  clearTimeout(p.fade);
  if (kind === "info") p.fade = setTimeout(() => dismissProblem(p.id), 10_000);
  renderProblems();
}

function dismissProblem(id) {
  Problems.list = Problems.list.filter((p) => p.id !== id);
  renderProblems();
}

function renderProblems() {
  const panel = $("problems");
  if (!panel) return;
  const list = Problems.list;
  panel.hidden = !list.length;
  if (!list.length) return;
  const errors = list.filter((p) => p.kind === "error").length;
  const latest = list[0];
  panel.classList.toggle("info", !errors);
  const toggle = $("problemsToggle");
  toggle.setAttribute("aria-expanded", String(Problems.open));
  toggle.title = Problems.open ? "Collapse" : "Show all";
  put(toggle,
    h("i", { class: `ph ${errors ? "ph-warning-circle" : "ph-info"}` }),
    h("span", { class: "count" }, errors ? `${errors} error${errors === 1 ? "" : "s"}` : "Notice"),
    h("span", { class: "latest" }, latest.text.split("\n")[0]),
    h("i", { class: `ph chev ${Problems.open ? "ph-caret-down" : "ph-caret-up"}` }));
  const act = (p) => p.action ? h("button", { class: "btn small", type: "button", onclick: () => p.action.onclick() }, p.action.label) : null;
  put($("problemsAction"), Problems.open ? null : act(latest));
  $("problemsList").hidden = !Problems.open;
  if (Problems.open) put($("problemsList"), list.map((p) => h("li", { class: `problem ${p.kind}` },
    h("i", { class: `ph ${p.kind === "error" ? "ph-warning-circle" : "ph-info"}` }),
    h("time", { title: new Date(p.at).toLocaleString() }, new Date(p.at).toLocaleTimeString()),
    h("span", { class: "msg" }, p.text, p.times > 1 ? h("span", { class: "times" }, `×${p.times}`) : null),
    h("span", { class: "acts" }, act(p)),
    h("button", { class: "dismiss", type: "button", title: "Dismiss", "aria-label": "Dismiss", onclick: () => dismissProblem(p.id) }, h("i", { class: "ph ph-x" })))));
}

function wireProblems() {
  $("problemsToggle").addEventListener("click", () => { Problems.open = !Problems.open; writePref("problems.open", Problems.open); renderProblems(); });
  $("problemsClear").addEventListener("click", () => { Problems.list = []; renderProblems(); });
  // A failed operation is a problem too, with a way to its details (or its retry, when it has one).
  const reported = new Set();
  Ops.onChange(() => {
    for (const op of Ops.list) {
      if (op.state !== "failed" || op.quiet || reported.has(op.id)) continue;
      reported.add(op.id);
      addProblem({ text: `${op.title} failed: ${op.error ?? ""}`.trim(), op: op.id,
        action: op.retry ? { label: op.retry.label ?? "Retry", onclick: op.retry.run }
          : { label: "Details", onclick: () => { showView(op.example ?? App.view); op.onShow?.(); openDrawer(true, op); } } });
    }
  });
}

// Line diff (LCS) for small texts: [[" "|"+"|"-", line]].
function lineDiff(a, b, maxLines = 4000) {
  const x = a.split(/\r?\n/), y = b.split(/\r?\n/);
  if (x.length > maxLines || y.length > maxLines || x.length * y.length > 4e6) return null;
  const n = x.length, m = y.length, L = Array.from({ length: n + 1 }, () => new Uint32Array(m + 1));
  for (let i = n - 1; i >= 0; i--) for (let j = m - 1; j >= 0; j--) L[i][j] = x[i] === y[j] ? L[i + 1][j + 1] + 1 : Math.max(L[i + 1][j], L[i][j + 1]);
  const out = [];
  let i = 0, j = 0;
  while (i < n || j < m) {
    if (i < n && j < m && x[i] === y[j]) { out.push([" ", x[i]]); i++; j++; }
    else if (i < n && (j >= m || L[i + 1][j] >= L[i][j + 1])) out.push(["-", x[i++]]);
    else out.push(["+", y[j++]]);
  }
  return out;
}
// Changed lines with a few lines of context around each.
function diffEl(lines, context = 3) {
  const keep = new Set();
  lines.forEach(([t], i) => { if (t !== " ") for (let k = i - context; k <= i + context; k++) keep.add(k); });
  const rows = [];
  let gap = false;
  lines.forEach(([t, s], i) => {
    if (!keep.has(i)) { gap = true; return; }
    if (gap && rows.length) rows.push(h("div", { class: "hunk" }, "…"));
    gap = false;
    rows.push(h("div", { class: t === "+" ? "add" : t === "-" ? "del" : "" }, `${t} ${s}`));
  });
  return h("pre", { class: "diff" }, rows.length ? rows : h("div", { class: "hunk" }, "No differences."));
}

// ── operations: every action is one, with steps, notes and the pipeline calls it made ─────

const Ops = (() => {
  let seq = 0;
  const list = [];
  const listeners = new Set();
  let scheduled = false;
  const changed = () => {
    if (scheduled) return;
    scheduled = true;
    // A timer, not requestAnimationFrame: that one stalls while the tab isn't painting.
    setTimeout(() => { scheduled = false; listeners.forEach((f) => f()); }, 30);
  };

  class Op {
    constructor({ title, example, asset = null, kind = "", steps = [], background = false }) {
      this.id = `op${Date.now().toString(36)}${++seq}`;
      this.title = title;
      this.example = example ?? App.view;
      this.asset = asset;
      this.kind = kind;
      this.background = background;
      this.state = "running";
      this.started = Date.now();
      this.ended = null;
      this.notes = [];
      this.error = null;
      this.steps = steps.map((s) => ({ id: s.id, label: s.label, state: "pending", sub: "" }));
      list.unshift(this);
      if (list.length > 200) list.length = 200;
      changed();
    }
    get running() { return this.state === "running"; }
    step(id, state, sub) {
      let s = this.steps.find((x) => x.id === id);
      if (!s) { s = { id, label: id, state: "pending", sub: "" }; this.steps.push(s); }
      if (state === "active" && s.state !== "active") s.t0 = Date.now();
      if ((state === "done" || state === "failed") && !s.t1) { s.t0 ??= Date.now(); s.t1 = Date.now(); }
      s.state = state;
      if (sub !== undefined) s.sub = sub;
      changed();
      return this;
    }
    note(text) {
      if (this.notes[this.notes.length - 1] !== text) this.notes.push(text);
      if (this.notes.length > 30) this.notes.shift();
      changed();
      return this;
    }
    done(text) {
      if (!this.running) return this;
      this.state = "done";
      this.ended = Date.now();
      this.steps.forEach((s) => { if (s.state === "active") { s.state = "done"; s.t1 = Date.now(); } });
      if (text) this.result = text;
      changed();
      return this;
    }
    fail(e) {
      if (!this.running) return this;
      this.state = "failed";
      this.ended = Date.now();
      this.error = typeof e === "string" ? e : describeError(e);
      this.steps.forEach((s) => { if (s.state === "active") { s.state = "failed"; s.t1 = Date.now(); } });
      changed();
      return this;
    }
    stop(why) {
      if (!this.running) return this;
      this.state = "stopped";
      this.ended = Date.now();
      this.result = why;
      this.steps.forEach((s) => { if (s.state === "active") s.state = "pending"; });
      changed();
      return this;
    }
    get activeStep() { return this.steps.find((s) => s.state === "active") ?? this.steps.find((s) => s.state === "pending") ?? null; }
    get progress() {
      if (!this.steps.length) return null;
      const done = this.steps.filter((s) => s.state === "done").length + (this.steps.some((s) => s.state === "active") ? 0.5 : 0);
      return done / this.steps.length;
    }
    get elapsed() { return (this.ended ?? Date.now()) - this.started; }
    get calls() { return App.calls.filter((c) => c.op === this.id); }
    // Run fn(op) and finish the op with its result: done, or failed with the error (re-thrown).
    async run(fn) {
      try {
        const r = await fn(this);
        if (this.running) this.done();
        return r;
      } catch (e) {
        this.fail(e);
        throw e;
      }
    }
  }

  return {
    start: (opts) => new Op(opts),
    list,
    get: (id) => list.find((o) => o.id === id),
    running: () => list.filter((o) => o.running),
    last: () => list.find((o) => !o.running && !o.quiet),
    onChange: (f) => listeners.add(f),
    changed,
  };
})();

// Steps rendered in a viewer overlay or a panel.
function stepsEl(op) {
  return h("ol", { class: "steps" }, op.steps.map((s) => h("li", { class: s.state },
    h("span", { class: "ic" }, s.state === "done" ? h("i", { class: "ph ph-check" }) : s.state === "failed" ? h("i", { class: "ph ph-x" }) : s.state === "active" ? h("span", { class: "spin", style: "width:10px;height:10px" }) : "·"),
    h("span", {}, s.label, s.sub ? h("span", { class: "sub" }, ` · ${s.sub}`) : null),
    h("span", { class: "t" }, s.t1 && s.t0 ? secs(s.t1 - s.t0) : s.state === "active" && s.t0 ? h("span", { "data-since": s.t0 }, secs(Date.now() - s.t0)) : ""))));
}

// ── the app ─────────────────────────────────────────────────────────────────

const App = {
  view: "explorer",
  config: null,
  branch: null,
  branches: [],
  heads: {},
  repository: null,
  workbenches: [],
  wb: null,           // selected workbench id
  revision: null,     // settled revision every read is pinned to
  env: null,          // selected environment id
  calls: [],          // pipeline calls the server made (from /api/activity)
  lastCall: 0,
  selectedCall: null,
  examples: [],
  pollTimer: null,
  wbOp: null,         // the operation following the selected workbench
  listeners: {},

  on(event, fn) { (this.listeners[event] ??= []).push(fn); },
  emit(event, data) { for (const fn of this.listeners[event] ?? []) { try { fn(data); } catch (e) { console.error(e); } } },

  register(example) { this.examples.push(example); },

  revUrl(wb = this.wb, rev = this.revision) { return `/api/workbenches/${wb}/revisions/${enc(rev)}`; },
  // The git branch a workbench was made from (null when Pipeline and this app can't tell).
  gitBranchOf(wb) { return this.workbenches.find((w) => w.workbenchId === wb)?.gitBranch ?? null; },

  async boot() {
    wireConfig();
    wireStatus();
    wireProblems();
    renderExamples();
    showView(readPref("view") ?? "explorer");
    pollActivity();
    setInterval(tick, 500);
    await start();
  },
};

// Saved per browser: the org/project pick, the open example, custom examples.
function readPref(key) { try { return JSON.parse(localStorage.getItem(`pipeline-explorer.${key}`) || "null"); } catch { return null; } }
function writePref(key, value) { try { localStorage.setItem(`pipeline-explorer.${key}`, JSON.stringify(value)); } catch { /* private window */ } }

// ── config, token, org and project ──────────────────────────────────────────

// "token" when there's no usable token, "pick" when org/project are still to choose, "ok" otherwise.
async function loadConfig() {
  const c = App.config = await getJson("/api/config");
  const t = $("token");
  const from = c.tokenSource === "pasted" ? "saved in the app" : "from .env";
  if (!c.token) { t.textContent = "no token"; t.className = "pill bad"; }
  else if (c.token.isExpired) { t.textContent = `token expired (${from})`; t.className = "pill bad"; }
  else {
    const hours = c.token.expiresAt ? Math.round((new Date(c.token.expiresAt) - Date.now()) / 36e5) : null;
    t.textContent = `${c.token.kind}${hours !== null ? `, ${hours} h left` : ""} · ${from}`;
    t.className = "pill " + (hours !== null && hours < 4 ? "warn" : "ok");
  }
  $("cfgEnv").textContent = c.environment ?? "production";
  $("cfgToken").textContent = !c.token ? "Nothing yet." : `${c.token.kind ?? "token"}${c.token.keyId ? ` ${c.token.keyId}` : ""}, ${from}` +
    (c.token.expiresAt ? `; ${c.token.isExpired ? "expired" : "expires"} ${new Date(c.token.expiresAt).toLocaleString()}` : "");
  $("forgetToken").hidden = c.tokenSource !== "pasted";
  const ct = c.collaborationToken;
  const sa = c.identity === "service_account";
  $("cfgCollabToken").textContent = sa ? "The service account (one identity: no user token for comments)."
    : !ct ? "No token: comments use the sign-in above, which Collaboration may refuse."
    : `${!ct.kind || ct.kind === "unknown" ? "Genesis access token" : ct.kind}, saved in the app` + (ct.expiresAt ? `; ${ct.isExpired ? "expired" : "expires"} ${new Date(ct.expiresAt).toLocaleString()}` : "");
  $("collabToken").textContent = ct ? "Change comments token…" : "Paste a comments token…";
  $("collabToken").hidden = sa;
  $("forgetCollabToken").hidden = sa || !ct;
  renderConfigHealth();
  renderWhere();
  if (c.missing.includes("UNITY_JWT") || c.token?.isExpired) {
    banner(c.token?.isExpired ? "The bearer token has expired. Paste a fresh one, or use a service account, to continue." : "Not signed in yet. Paste a bearer token or use a service account to start.", "error",
      { label: "Paste a token", onclick: pasteToken });
    return "token";
  }
  if (c.missing.length) {
    banner("Enter your org ID and press Load, then pick a project.", "info", { label: "Open Configuration", onclick: () => showView("config") });
    return "pick";
  }
  banner(null);
  return "ok";
}

async function loadOrg(org, prefer) {
  const sel = $("projectSel");
  $("orgName").textContent = "…";
  put(sel, h("option", { value: "" }, "loading…"));
  // A service account can't read the org (any role) nor, without an org role, its project list: keep going
  // with the remembered project, and "Enter project ID…" for another.
  const sa = /service account/.test(App.config?.token?.kind ?? "");
  try {
    const o = await getJson(`/api/orgs/${enc(org)}`);
    $("orgName").textContent = o.name ?? "";
  } catch (e) {
    $("orgName").textContent = sa ? "a service account can't read the org's name" : e.status === 404 ? "org not found" : "couldn't load org";
    $("orgName").title = describeError(e);
  }
  let projects = [];
  try { projects = await getJson(`/api/orgs/${enc(org)}/projects`); } catch (e) {
    $("orgName").title = describeError(e);
    if (sa) $("orgName").textContent = "a service account can't list the org's projects: use Enter project ID…";
  }
  const known = projects.some((p) => p.id === prefer);
  put(sel,
    prefer && known ? null : h("option", { value: "" }, projects.length ? "(pick a project)" : "(no projects)"),
    prefer && !known ? h("option", { value: prefer }, `${short(prefer)}… (not in the list)`) : null,
    projects.map((p) => h("option", { value: p.id, title: `${p.id}\ncreated ${new Date(p.createdAt).toLocaleString()}` }, `${p.name ?? "(unnamed)"} · ${short(p.id)}`)),
    h("option", { value: "__enter" }, "Enter project ID…"));
  sel.value = prefer ?? "";
  renderWhere();
}

async function onPickProject() {
  const sel = $("projectSel");
  let project = sel.value;
  if (project === "__enter") {
    project = await ask({ title: "Enter a project ID", message: "The Unity Cloud project's UUID.", value: App.config.projectId || "", placeholder: "00000000-0000-0000-0000-000000000000", ok: "Use project" });
    if (!project) { sel.value = App.config.projectId || ""; return; }
    if (![...sel.options].some((o) => o.value === project)) sel.prepend(h("option", { value: project }, `${short(project)}…`));
    sel.value = project;
  }
  if (!project) return;
  const org = $("org").value.trim();
  await postJson("/api/select", { organizationId: org, projectId: project });
  writePref(selectionKey(), { org, project });
  if ((await loadConfig()) === "ok") await openProject();
}

// The remembered org/project is per environment: a staging pick means nothing in production.
function selectionKey() { return `selection.${App.config?.environment ?? "production"}`; }

async function start() {
  const state = await loadConfig();
  const saved = readPref(selectionKey());
  const org = saved?.org || App.config.organizationId;
  const project = saved?.org ? saved.project : App.config.projectId;
  $("org").value = org ?? "";
  if (state === "token") {
    // Nothing can be listed without a token: show what's remembered, and what to do.
    put($("projectSel"), h("option", { value: project ?? "" }, project ? `${short(project)}… (needs a token to list)` : "(needs a token)"));
    $("orgName").textContent = "";
    const pill = $("service");
    pill.textContent = "project service: needs a token";
    pill.className = "pill";
    $("cfgRepo").textContent = "(needs a token)";
    showView("config");
    return;
  }
  if (!org) { showView("config"); return; }
  await loadOrg(org, project);
  if (project && (org !== App.config.organizationId || project !== App.config.projectId)) {
    await postJson("/api/select", { organizationId: org, projectId: project });
    await loadConfig();
  }
  if (App.config.organizationId && App.config.projectId) await openProject();
}

async function openProject() {
  App.branch = viewSelection(App.view)?.branch ?? App.config.branch;
  App.wb = null;
  App.workbenches = [];
  selectWorkbench(null);
  await loadBranches().catch((e) => banner(describeError(e)));
  loadService();
  loadVcsConnections();
  await loadWorkbenches();
}

// The token goes to this app's server, which uses it for every pipeline call and saves it encrypted
// for this Windows user (outside the repo). The page never gets it back.
async function pasteToken() {
  const pasted = App.config?.tokenSource === "pasted";
  const token = await ask({
    title: "Bearer token",
    message: "Open the Unity Cloud dashboard (cloud.unity.com), then devtools > Network, pick a request to " +
      "services.api.unity.com and copy its Authorization header (\"Bearer \" is stripped). " +
      "The app saves it encrypted for your Windows account, outside the repo." +
      (pasted ? " Leave the field empty to forget the saved token and use the one in .env." : ""),
    value: "", placeholder: "eyJ…", ok: "Use token", secret: true,
  });
  if (token === null || (token === "" && !pasted)) return;
  try {
    if (token === "") await call("DELETE", "/api/token");
    else await postJson("/api/token", { token });
  } catch (e) {
    banner(describeError(e), "error", { label: "Try again", onclick: pasteToken });
    return;
  }
  App.wb = null;
  start();
}

// A service account: its key id and secret go to this app's server, which sends them as Basic auth on
// every call and saves them encrypted for this Windows user, like a pasted token. The page never gets them back.
async function signInServiceAccount() {
  const r = await askFields({
    title: "Sign in with a service account",
    message: "In the Unity Cloud dashboard, open Administration > Service accounts, pick (or create) one with access to " +
      "this project, and add a key. Copy its key id and secret key here. The app saves them encrypted for your Windows account, " +
      "outside the repo. Calls then act as the service account, not as you.",
    fields: [
      { id: "keyId", label: "Key id", placeholder: "00000000-0000-0000-0000-000000000000" },
      { id: "secret", label: "Secret key", secret: true, placeholder: "the key's secret" },
    ],
    ok: "Sign in",
  });
  if (!r) return;
  if (!r.keyId?.trim() || !r.secret?.trim()) { banner("A service account needs both its key id and its secret key.", "error", { label: "Try again", onclick: signInServiceAccount }); return; }
  try {
    await postJson("/api/service-account", { keyId: r.keyId.trim(), secret: r.secret.trim() });
  } catch (e) {
    banner(describeError(e), "error", { label: "Try again", onclick: signInServiceAccount });
    return;
  }
  App.wb = null;
  start();
}

// ── project service ─────────────────────────────────────────────────────────

async function loadService() {
  const pill = $("service");
  try {
    const s = await getJson(`/api/service?branch=${enc(App.branch)}`);
    pill.textContent = `project service: ${s.summary}`;
    pill.className = "pill " + (s.isReady ? "ok" : s.isStarting || s.isIdle ? "warn" : "bad");
    pill.title = s.message ?? "";
    // 1.0 has no start call: creating or reading a workbench starts it.
    if (s.isIdle) pill.title = "Not running. It starts by itself when a workbench is created or read.";
    App.service = s;
    renderConfigHealth();
    return s;
  } catch (e) {
    pill.textContent = "project service: ?";
    pill.className = "pill bad";
    pill.title = describeError(e);
    App.service = null;
    renderConfigHealth();
    return null;
  }
}

// Start the project service if needed and wait until it's ready, narrated on `op`'s "service" step.
async function waitForService(op) {
  op.step("service", "active", "checking");
  let s = await getJson(`/api/service?branch=${enc(App.branch)}`, op);
  // The 1.0 API starts an idle project service by itself when a workbench is created or read.
  if (s.isIdle) {
    op.step("service", "done", "idle: it starts with the request");
    return true;
  }
  if (!s.isReady && !s.isStarting) {
    op.note("The project service was stopped: asking it to start.");
    await postJson(`/api/service/start?branch=${enc(App.branch)}&wait=false`, {}, op);
  }
  const deadline = Date.now() + 6 * 60_000;
  while (!s.isReady) {
    if (!op.running) return false;
    if (Date.now() > deadline) throw new Error(`The project service isn't ready after 6 minutes (last: ${s.summary}).`);
    const steps = (s.steps ?? []).map((st) => `${st.name} ${st.status}`).join(", ");
    op.step("service", "active", s.isStarting ? "starting (a cold start takes 1–2 min)" : s.status ?? "");
    op.note(`${s.summary}${steps ? `: ${steps}` : ""}`);
    await sleep(3000);
    s = await getJson(`/api/service?branch=${enc(App.branch)}`, op);
  }
  op.step("service", "done", "ready");
  loadService();
  return true;
}

// ── branches and workbenches ────────────────────────────────────────────────

async function loadBranches() {
  const r = await getJson("/api/branches");
  App.branchesAt = Date.now();
  const same = JSON.stringify(r.branches) === JSON.stringify(App.branches);
  App.branches = r.branches;
  App.heads = r.heads ?? {};
  App.repository = r.repository;
  $("cfgRepo").textContent = r.repository ?? "(unknown until a workbench exists)";
  App.branch ??= App.config.branch;
  const sel = $("branch");
  // Only rebuild the list when it changed: it may be open in front of you.
  if (!same || !sel.options.length) {
    put(sel, r.branches.map((b) => h("option", { value: b }, b)), h("option", { value: "__other" }, "Other…"));
    if (!r.branches.includes(App.branch)) sel.prepend(h("option", { value: App.branch }, App.branch));
    sel.value = App.branch;
  }
  sel.title = r.gitError ? `Couldn't list the repo's branches: ${r.gitError}` : `Branches of ${r.repository ?? "the repo"}`;
  App.emit("branches");
}

async function loadWorkbenches(preferId) {
  try {
    App.workbenches = await getJson("/api/workbenches");
  } catch (e) {
    App.workbenches = [];
    // The project service answers for the workbenches: when it's down, follow its start, then list again.
    const s = e.body?.code === "status_authority_unavailable" || e.status === 503 ? await loadService() : null;
    if (s && !s.isReady) {
      if (s.isStarting) followServiceThenReload(preferId);
      else banner("The project service is stopped, so the workbenches can't be listed.", "error", { label: "Start the project service", onclick: () => { banner(null); followServiceThenReload(preferId); } });
    } else banner(describeError(e));
  }
  App.emit("workbenches");
  renderWorkbenchPicker(preferId);
}

let serviceOp = null;
async function followServiceThenReload(preferId) {
  if (serviceOp?.running) return;
  banner(null);
  readinessPill("waiting for the project service", "busy");
  const op = serviceOp = Ops.start({ title: "Start the project service", kind: "service",
    steps: [{ id: "service", label: "Project service" }, { id: "list", label: "List the workbenches" }] });
  try {
    await op.run(async () => {
      if (!(await waitForService(op))) return;
      op.step("list", "active");
      await loadWorkbenches(preferId);
      op.step("list", "done", `${App.workbenches.length} workbench${App.workbenches.length === 1 ? "" : "es"}`);
    });
  } catch { /* on the op */ }
}

// Workbenches are listed under the git branch they were made from (gitBranch, from the server). One whose
// branch can't be told (made elsewhere, from a commit several branches share) shows under each of those
// branches, marked; one made from an older commit shows under "branch unknown" on every branch.
const behindHead = (w, branch) => {
  const head = App.heads?.[branch ?? w.gitBranch];
  return head && w.upstreamRevision && head !== w.upstreamRevision ? head : null;
};
const workbenchName = (w) => (w?.name && !/^wb-[0-9a-f]{32}$/i.test(w.name) ? w.name : null);
const workbenchLabel = (w, branch = App.branch) => `${workbenchName(w) ? `${workbenchName(w)} · ` : ""}${short(w.workbenchId)} · ${w.upstreamRevision ? "@" + w.upstreamRevision.slice(0, 7) : ""}` +
  (w.createdAt ? ` · ${new Date(w.createdAt).toLocaleDateString()}` : "") +
  (!w.gitBranch && w.gitBranchCandidates ? ` · ${w.gitBranchCandidates.join(" or ")}?` : "") +
  (w.gitBranch && behindHead(w, branch) ? ` · behind ${App.heads[branch].slice(0, 7)}` : "");
const byNewest = (a, b) => new Date(b.createdAt ?? 0) - new Date(a.createdAt ?? 0);
const workbenchesOn = (branch) => App.workbenches
  .filter((w) => w.gitBranch === branch || (!w.gitBranch && w.gitBranchCandidates?.includes(branch)))
  .sort(byNewest);
const workbenchesUnknown = () => App.workbenches.filter((w) => !w.gitBranch && !w.gitBranchCandidates?.length).sort(byNewest);
function workbenchOptions(branch) {
  const on = workbenchesOn(branch), unknown = workbenchesUnknown();
  const opt = (w) => h("option", { value: w.workbenchId, title: `${w.upstreamRepository ?? ""}\nmade from ${w.gitBranch ?? "an unknown branch"} @${(w.upstreamRevision ?? "").slice(0, 7)}` }, workbenchLabel(w, branch));
  return [
    on.length ? on.map(opt) : h("option", { value: "" }, `(no workbench on ${branch})`),
    unknown.length ? h("optgroup", { label: "Branch unknown (made elsewhere, from an older commit)" }, unknown.map(opt)) : null,
  ];
}

function renderWorkbenchPicker(preferId) {
  const onBranch = workbenchesOn(App.branch);
  const sel = $("workbench");
  put(sel, workbenchOptions(App.branch));
  const listed = [...onBranch, ...workbenchesUnknown()];
  // The workbench last picked on this branch (it may be one whose branch isn't known).
  const remembered = (readPref("workbenchByBranch") ?? {})[App.branch];
  const forView = viewSelection(App.view);
  const pick = listed.find((w) => w.workbenchId === preferId)
    ?? onBranch.find((w) => w.workbenchId === App.wb)
    ?? (forView?.branch === App.branch ? listed.find((w) => w.workbenchId === forView.wb) : null)
    ?? listed.find((w) => w.workbenchId === remembered)
    ?? onBranch.find((w) => w.workbenchId === App.config.workbenchId)
    ?? onBranch[0];
  sel.value = pick?.workbenchId ?? "";
  selectWorkbench(pick?.workbenchId ?? null);
}

// Branches and workbenches again (new branches pushed, workbenches made elsewhere). The selection stays.
let refreshing = null;
function refreshBranches() {
  if (!App.config?.organizationId || !App.config?.projectId) return null;
  refreshing ??= (async () => {
    const btn = $("refreshBranches");
    btn.classList.add("busy");
    btn.disabled = true;
    try {
      const before = new Set(App.branches);
      await loadBranches();
      const added = App.branches.filter((b) => !before.has(b));
      await loadWorkbenchList();
      if (added.length && before.size) banner(`New branch${added.length > 1 ? "es" : ""}: ${added.join(", ")}`, "info");
    } catch (e) {
      banner(`Couldn't refresh the branches: ${describeError(e)}`);
    } finally {
      btn.classList.remove("busy");
      btn.disabled = false;
      refreshing = null;
    }
  })();
  return refreshing;
}

// The workbench list again, without changing the selected workbench (unless it's gone).
async function loadWorkbenchList() {
  try { App.workbenches = await getJson("/api/workbenches"); } catch { return; }
  App.emit("workbenches");
  if (creatingOn(App.branch)) return;   // the picker says "Creating…" until it's done
  const listed = [...workbenchesOn(App.branch), ...workbenchesUnknown()];
  if (!App.wb || !listed.some((w) => w.workbenchId === App.wb)) { renderWorkbenchPicker(); return; }
  const sel = $("workbench");
  put(sel, workbenchOptions(App.branch));
  sel.value = App.wb;
}
const creatingOn = (branch) => Ops.running().find((o) => o.kind === "workbench" && o.creating && o.branch === branch);

async function changeBranch() {
  let b = $("branch").value;
  if (b === "__other") {
    b = await ask({ title: "Another branch", message: "The branch must exist in the git repo.", value: App.branch, ok: "Switch" });
    if (!b) { $("branch").value = App.branch; return; }
    if (![...$("branch").options].some((o) => o.value === b)) $("branch").prepend(h("option", { value: b }, b));
    $("branch").value = b;
  }
  App.branch = b;
  loadService();
  renderWorkbenchPicker();
}

async function newWorkbench() {
  // The project's VCS connections (only a workbench made with one can publish): offer the one for this repo.
  let connections = null;
  try { connections = await getJson("/api/vcs-connections"); } catch { /* listed below as unknown */ }
  const norm = (u) => (u ?? "").toLowerCase().replace(/\.git$/, "").replace(/\/+$/, "");
  // A new project has no workbenches to learn the repo from: use its only VCS connection's repo.
  if (!App.repository && connections?.length === 1) App.repository = connections[0].url;
  const chosen = readPref("vcsConnectionId");
  let forRepo = connections?.find((c) => c.id === chosen) ?? connections?.find((c) => norm(c.url) === norm(App.repository));
  // No connection for this repo: offer to make one now, so the workbench can publish.
  let connectionError = null;
  if (connections && !forRepo && App.repository) {
    const made = await createVcsConnection(App.repository);
    if (made?.error) connectionError = made.error;
    else if (made) { connections.push(made); forRepo = made; }
  }
  const vcsHint = connections == null ? "Couldn't list this project's connections. Needed to publish (push) back to git."
    : !connections.length ? "This project has no VCS connection yet (Build Automation > Source control in the dashboard). Without one the workbench is read-only: it can't publish."
    : `Needed to publish. This project's: ${connections.map((c) => `${c.name} (${c.gitProvider ?? c.type}) ${c.id}`).join("; ")}`;
  const today = new Date().toLocaleDateString("en", { month: "short", day: "2-digit" }).toLowerCase().replace(/\s+/g, "-");
  const r = await askFields({
    title: `New workbench on ${App.branch}`,
    message: "It starts from the branch's latest commit and doesn't follow later pushes.",
    fields: [
      { id: "name", label: "Name", value: `${App.branch}-${today}`, placeholder: "space-shooter-main", hint: "Empty: Pipeline names it wb-{id}." },
      { id: "repository", label: "Repository", value: App.repository ?? "", placeholder: "https://github.com/owner/repo", hint: "The git repo it tracks." },
      { id: "vcs", label: "VCS connection (optional)", value: forRepo?.id ?? chosen ?? "", placeholder: "00000000-0000-0000-0000-000000000000", hint: vcsHint },
    ],
    ok: "Create",
    error: connectionError && `The VCS connection wasn't created: ${connectionError}
You can still create the workbench without one (it won't be able to publish), or paste a connection id.`,
  });
  if (!r) return;
  if (!r.repository) { banner("A workbench needs the repository it's made from."); return; }
  writePref("vcsConnectionId", r.vcs || null);
  loadVcsConnections();
  await createWorkbench(App.branch, r.repository, { name: r.name || null, vcsConnectionId: r.vcs || null });
}

/**
 * Create a workbench on `branch` and follow it until it's ready to read. Returns its id.
 * select: make it the selected workbench (the Compare example creates one for its other side without).
 */
// A git connection for the repo (Build Automation), with a token that can push: what lets a workbench
// publish. The token goes to Build Automation; this app doesn't keep it. Resolves to the connection, null when
// skipped, or { error } when it failed (the workbench dialog that follows shows it).
async function createVcsConnection(repository) {
  const r = await askFields({
    title: "Let workbenches publish to git?",
    message: `There's no VCS connection for ${repository} in this project, so a new workbench could read the repo but not push to it. ` +
      "A connection holds credentials Pipeline uses to push. Cancel to create the workbench without one.",
    fields: [
      { id: "user", label: "GitHub user name", value: readPref("vcsUser") ?? "", placeholder: "octocat" },
      { id: "token", label: "Personal access token", secret: true, placeholder: "github_pat_…",
        hint: "Fine-grained, for this repo, with Contents: read and write. Sent to Build Automation, not kept here." },
      { id: "name", label: "Connection name", value: repository.replace(/\.git$/, "").split("/").pop(), placeholder: "my-repo" },
    ],
    ok: "Create connection",
  });
  if (!r) return null;
  if (!r.user || !r.token) return { error: "it needs your user name and a token." };
  writePref("vcsUser", r.user);
  const op = Ops.start({ title: `Connect ${repository.split("/").slice(-2).join("/")}`, kind: "workbench", steps: [{ id: "create", label: "Create the VCS connection (Build Automation)" }] });
  try {
    op.step("create", "active");
    const c = await postJson("/api/vcs-connections", { name: r.name, url: repository, user: r.user, token: r.token }, op);
    op.step("create", "done", short(c.id)).done(`Connection ${c.name} created`);
    return c;
  } catch (e) {
    op.fail(e);
    return { error: describeError(e) };
  }
}

async function createWorkbench(branch, repository = App.repository, { select = true, replacing = null, example, name = null, vcsConnectionId = null } = {}) {
  const op = Ops.start({ title: `Create ${name ? `workbench ${name}` : "a workbench"} on ${branch}`, kind: "workbench", example,
    steps: [{ id: "service", label: "Project service" }, { id: "created", label: "Create the workbench" }, { id: "validating", label: "Import and validate" }, { id: "settled", label: "Ready to read" }] });
  Object.assign(op, { creating: true, branch, strip: true });
  op.retry = { label: "Try again", run: () => createWorkbench(branch, repository, { select, example, name, vcsConnectionId }) };
  if (select) {
    $("newWorkbench").disabled = true;
    selectWorkbench(null);
    put($("workbench"), h("option", { value: "" }, `Creating on ${branch}…`));
    readinessPill("creating…", "busy");
  }
  try {
    if (!(await waitForService(op))) return null;
    const before = new Set(App.workbenches.map((w) => w.workbenchId));
    if (replacing) {
      op.step("created", "active", `deleting ${short(replacing)}`);
      await call("DELETE", `/api/workbenches/${replacing}`, null, op);
      before.delete(replacing);
    }
    op.step("created", "active", "creating");
    const wb = await postJson("/api/workbenches", { branch, repository, name, vcsConnectionId }, op);
    if (before.has(wb.workbenchId)) {
      // The pipeline handed back a workbench we already had: nothing new was made.
      const from = wb.upstreamRevision?.slice(0, 7), head = App.heads?.[branch];
      op.step("created", "failed", `got ${short(wb.workbenchId)} back`);
      op.retry = { label: `Delete ${short(wb.workbenchId)} and create a new one`, run: () => createWorkbench(branch, repository, { select, replacing: wb.workbenchId, example, name, vcsConnectionId }) };
      op.fail(`Pipeline handed back the existing workbench ${short(wb.workbenchId)}${from ? `, made from ${from}` : ""}, instead of creating one` +
        `${head && from && !head.startsWith(from) ? `. ${branch} is now at ${head.slice(0, 7)}` : ""}.`);
      await loadWorkbenches(select ? wb.workbenchId : App.wb);
      return wb.workbenchId;
    }
    op.step("created", "done", short(wb.workbenchId));
    op.note(`Workbench ${short(wb.workbenchId)} created from ${wb.upstreamRevision?.slice(0, 7) ?? "?"}. It imports the branch and validates it; the first time takes 2–3 minutes.`);
    op.wb = wb.workbenchId;
    if (select) {
      App.wbOp = op;   // the selected workbench's poll carries on in this op
      await loadWorkbenches(wb.workbenchId);
      // The listing can lag behind the create: keep the new one in it, and selected.
      if (!App.workbenches.some((w) => w.workbenchId === wb.workbenchId)) {
        App.workbenches.push({ ...wb, gitBranch: branch });
        renderWorkbenchPicker(wb.workbenchId);
      }
    } else {
      await loadWorkbenches(App.wb);
      await waitUntilSettled(wb.workbenchId, op);
      op.done();
    }
    return wb.workbenchId;
  } catch (e) {
    op.fail(e);
    return null;
  } finally {
    $("newWorkbench").disabled = false;
    // Nothing was made: put the workbench list back (the strip says what happened).
    if (select && !op.wb) renderWorkbenchPicker();
  }
}

// Push the workbench's changes (its revisions since it was made) to the git branch it came from.
async function publishWorkbench() {
  const wb = App.wb;
  if (!wb || !App.revision) { banner("Pick a workbench that's ready to read first.", "info"); return; }
  if (Ops.running().some((o) => o.kind === "publish")) { banner("A publish is already running.", "info"); return; }
  const branch = App.gitBranchOf(wb);
  if (!branch) {
    banner(`Can't tell which git branch workbench ${short(wb)} was made from, so it isn't published from here. Publish from a workbench this app created.`);
    return;
  }
  const message = await ask({
    title: `Publish workbench ${short(wb)} to ${branch}?`,
    message: `Pushes this workbench's changes (revision ${App.revision}) to the git branch ${branch} on GitHub.\n\n` +
      "Pipeline pushes with its own git token, so the commit won't carry your git identity. " +
      "If Pipeline can't push to the branch directly, the commit lands on a draft branch instead. It can take a few minutes.",
    value: `Publish from Pipeline workbench ${short(wb)}`, placeholder: "Commit message", ok: "Publish",
  });
  if (message === null) return;
  const op = Ops.start({ title: `Publish workbench ${short(wb)} to ${branch}`, kind: "publish",
    steps: [{ id: "publish", label: `Publish to ${branch}` }, { id: "check", label: "Check the branch on GitHub" }] });
  Object.assign(op, { strip: true, wb, retry: { label: "Try again", run: () => publishWorkbench() } });
  $("publishWorkbench").disabled = true;
  try {
    op.step("publish", "active", "this can take a few minutes");
    const r = await postJson(`/api/workbenches/${wb}/publish`, { message: message || null }, op);
    op.step("publish", "done", r.outcome);
    op.step("check", "active");
    op.note(`Pipeline answered ${r.status}: ${(r.response || "(no body)").slice(0, 400)}`);
    const moved = r.headAfter && r.headAfter !== r.headBefore;
    op.step("check", "done", moved ? `${branch} @${r.headAfter.slice(0, 7)}` : "no new commit");
    if (r.publishedRevision === "") {
      op.retry = null;
      op.done(`Nothing to publish: workbench ${short(wb)} has no changes since it was made from ${branch}.`);
    } else if (r.outcome === "drafted") {
      op.retry = null;
      op.done(`Landed on a draft branch${r.newBranches?.length ? `: ${r.newBranches.join(", ")}` : ""}, not on ${branch}. Merge it on GitHub.`);
    } else if (moved) {
      op.retry = null;
      op.done(`Published revision ${r.publishedRevision ?? "?"}: ${branch} is now at ${r.headAfter.slice(0, 7)} (was ${r.headBefore?.slice(0, 7) ?? "?"})`);
    } else {
      op.retry = null;
      op.done(`Published, but ${branch} didn't move (still ${r.headBefore?.slice(0, 7) ?? "?"}): nothing new to publish, or it landed elsewhere. See Details.`);
    }
    refreshBranches();
  } catch (e) {
    const text = describeError(e);
    if (/could not read Username|Authentication failed|Permission denied|403/.test(text)) {
      op.retry = null;
      op.fail(`Pipeline couldn't push to ${branch}: it has no git credentials for this repository. ` +
        "This workbench was made from the repo's public URL, without a VCS connection, so Pipeline can read the repo but not push to it. " +
        "A workbench can't get a connection afterwards: create a new one with a VCS connection id (New workbench), then move your changes to it. " +
        "Nothing changed on GitHub.\n\n" + text);
    } else op.fail(e);
  } finally {
    $("publishWorkbench").disabled = false;
  }
}

async function deleteWorkbench() {
  const id = App.wb;
  if (!id) return;
  const ok = await ask({
    title: `Delete workbench ${short(id)}?`,
    message: "Its environments go with it, and so do any changes made through Pipeline that weren't published to git.",
    ok: "Delete", danger: true,
  });
  if (!ok) return;
  const op = Ops.start({ title: `Delete workbench ${short(id)}`, kind: "workbench" });
  try {
    await op.run((o) => call("DELETE", `/api/workbenches/${id}`, null, o));
    App.wb = null;
    await loadWorkbenches();
  } catch { /* on the op */ }
}

function selectWorkbench(id) {
  clearTimeout(App.pollTimer);
  if (id && App.branch) writePref("workbenchByBranch", { ...(readPref("workbenchByBranch") ?? {}), [App.branch]: id });
  if (usesWorkbenchBar(App.view) && App.branch) writePref("selectionByView", { ...(readPref("selectionByView") ?? {}), [App.view]: { branch: App.branch, wb: id } });
  if (id === App.wb && App.revision) return;
  if (App.wbOp && App.wbOp.running && App.wbOp.wb && App.wbOp.wb !== id) App.wbOp.stop("You picked another workbench.");
  App.wb = id;
  App.revision = null;
  App.env = null;
  put($("environment"));
  $("deleteWorkbench").disabled = !id;
  $("cfgEnvWb").textContent = id ? `workbench ${App.workbenches.find((w) => w.workbenchId === id)?.name ?? short(id)}` : "no workbench selected";
  readinessPill(id ? "checking…" : "no workbench", id ? "busy" : "");
  App.emit("revision", { wb: id, revision: null });
  if (id) pollWorkbench(id, true);
}

// "Update from git" shows when the selected workbench was made from an older commit than its branch's latest.
function renderUpdateButton() {
  const btn = $("updateWorkbench");
  const w = App.workbenches.find((x) => x.workbenchId === App.wb);
  const head = w?.gitBranch && App.heads?.[w.gitBranch];
  const behind = !!(head && w.upstreamRevision && head !== w.upstreamRevision);
  btn.hidden = !behind || !App.revision;
  btn.disabled = Ops.running().some((o) => o.kind === "workbench" && o.wb === App.wb);
  if (behind) btn.title = `${w.gitBranch} is at ${head.slice(0, 7)}; this workbench was made from ${w.upstreamRevision.slice(0, 7)}. Bring it up to date.`;
}

// Bring the workbench up to date with its git branch. Pipeline's sync is asked for, then checked: if the
// workbench didn't move to the branch's latest commit, say so and offer a fresh workbench instead.
async function updateWorkbench() {
  const wb = App.wb;
  const w = App.workbenches.find((x) => x.workbenchId === wb);
  const branch = w?.gitBranch, head = App.heads?.[branch];
  if (!branch || !head) return;
  const ok = await ask({
    title: `Update workbench ${short(wb)} from ${branch}?`,
    message: `${branch} is at ${head.slice(0, 7)}; this workbench was made from ${w.upstreamRevision.slice(0, 7)}. ` +
      "Pipeline syncs the workbench with the branch, then validates it again (a minute or two).\n\n" +
      "Changes made in the workbench that weren't published to git may conflict with what comes in.",
    ok: "Update",
  });
  if (!ok) return;
  const op = Ops.start({ title: `Update workbench ${short(wb)} from ${branch}`, kind: "workbench",
    steps: [{ id: "sync", label: `Sync with ${branch} @${head.slice(0, 7)}` }, { id: "validating", label: "Validate" }, { id: "settled", label: "Ready to read" }] });
  Object.assign(op, { strip: true, wb });
  renderUpdateButton();
  try {
    op.step("sync", "active");
    const r = await postJson(`/api/workbenches/${wb}/sync`, {}, op);
    op.note(`Pipeline answered ${r.status}: ${(r.response || "").slice(0, 300)}`);
    const latest = r.head ?? head;
    if (r.commitAfter && r.commitAfter === latest) {
      op.step("sync", "done", `now at ${latest.slice(0, 7)}`);
      const settled = await waitUntilSettled(wb, op);
      await loadWorkbenches(wb);
      if (App.wb === wb) await openRevision(wb, settled);
      op.done(`Up to date with ${branch} @${latest.slice(0, 7)}, revision ${settled}`);
    } else {
      op.step("sync", "failed", `still at ${(r.commitAfter ?? "?").slice(0, 7)}`);
      op.retry = { label: `Create a fresh workbench on ${branch}`, run: () => createWorkbench(branch) };
      op.fail(`Pipeline answered "${r.validation ?? r.status}", but the workbench is still on ${(r.commitAfter ?? "?").slice(0, 7)}, ` +
        `not ${branch}'s ${latest.slice(0, 7)}: its sync doesn't pull new git commits into an existing workbench. ` +
        "A fresh workbench starts from the branch's latest commit (publish this one first if it has changes to keep).");
    }
  } catch (e) {
    op.fail(e);
  }
  renderUpdateButton();
}

function readinessPill(text, cls, title = "") {
  const p = $("readiness");
  p.textContent = text;
  p.className = "pill " + cls;
  p.title = title;
}

// Follow the selected workbench until it settles (validated), then read at that revision.
async function pollWorkbench(id, first) {
  if (App.wb !== id) return;
  let again = true;
  let op = App.wbOp?.running && (App.wbOp.wb === id || !App.wbOp.wb) ? App.wbOp : null;
  try {
    const { workbench, readiness, readinessError } = await getJson(`/api/workbenches/${id}`, op);
    if (App.wb !== id) return;
    const v = workbench.validation, r = readiness?.readiness;
    const settled = r === "settled" && readiness.settledRevision;
    if (!settled && !op && v?.status !== "failed") {
      // Picked while settling: follow it in an operation.
      op = App.wbOp = Ops.start({ title: `Workbench ${short(id)} is settling`, kind: "workbench",
        steps: [{ id: "validating", label: "Import and validate" }, { id: "settled", label: "Ready to read" }] });
    }
    if (op) op.wb = id;
    readinessPill(settled ? `ready · revision ${readiness.settledRevision}` : v?.status === "failed" ? "validation failed" : `${r ?? "unknown"}${v?.status ? ` · ${v.status}` : ""}`,
      settled ? "ok" : v?.status === "failed" ? "bad" : "warn", readinessError ?? "");
    if (op) {
      op.step("validating", settled ? "done" : "active", [v?.status, readiness?.head ? `revision ${readiness.head}` : null].filter(Boolean).join(", "));
      if (!settled) op.note(!readiness?.settledRevision ? "The first validation of a workbench takes 2–3 minutes." : "A change validates in about 40 seconds.");
      if (readinessError) op.note(`Readiness isn't answering: ${readinessError}`);
    }
    if (v?.status === "failed") {
      again = false;
      const msg = `${v.error?.category ?? "validation failed"}: ${v.error?.message ?? ""}` +
        (v.error?.detail ? `\nDetail: ${v.error.detail}` : "") +
        (v.error?.detail?.includes("BinaryFormatter") ? "\nKnown cause: the project's Unity version is no longer supported. Use Unity 6.7 or newer." : "");
      if (op) op.fail(msg); else banner(`Workbench ${short(id)} failed validation. ${msg}`);
    } else if (settled) {
      again = false;
      if (op) { op.step("settled", "done", `revision ${readiness.settledRevision}`); op.done(`Ready at revision ${readiness.settledRevision}`); }
      await openRevision(id, readiness.settledRevision);
    } else if (r === "gone") {
      again = false;
      op?.fail("The project service no longer has this workbench. Start the service, or create a new workbench.");
    }
  } catch (e) {
    readinessPill("error", "bad", describeError(e));
    op?.note(`error: ${e.body?.code ?? e.message}`);
    if (e.body?.code === "status_authority_unavailable") await loadService();
  }
  if (again && App.wb === id) App.pollTimer = setTimeout(() => pollWorkbench(id, false), 5000);
}

/** Wait until `wb` has settled (at or after `atLeast`, if given), narrating on `op`. Returns the settled revision. */
async function waitUntilSettled(wb, op, atLeast = null) {
  const newer = (a, b) => (/^\d+$/.test(a) && /^\d+$/.test(b) ? Number(a) >= Number(b) : a === b);
  const deadline = Date.now() + 20 * 60_000;
  while (op.running) {
    const { workbench, readiness, readinessError } = await getJson(`/api/workbenches/${wb}`, op);
    const v = workbench.validation, r = readiness?.readiness;
    if (v?.status === "failed") throw new Error(`Validation failed: ${v.error?.category ?? ""} ${v.error?.message ?? ""}`.trim());
    if (r === "settled" && readiness.settledRevision && (!atLeast || newer(readiness.settledRevision, atLeast))) {
      op.step("validating", "done", v?.status ?? "");
      op.step("settled", "done", `revision ${readiness.settledRevision}`);
      return readiness.settledRevision;
    }
    if (r === "gone") throw new Error("The project service no longer has this workbench.");
    op.step("validating", "active", [v?.status, readiness?.head ? `revision ${readiness.head}` : null].filter(Boolean).join(", "));
    if (readinessError) op.note(`Readiness isn't answering: ${readinessError}`);
    if (Date.now() > deadline) throw new Error("The workbench didn't settle within 20 minutes.");
    await sleep(4000);
  }
  return null;
}

async function openRevision(wb, revision) {
  App.revision = revision;
  App.emit("revision", { wb, revision });
  await loadEnvironments(App.env);
}

async function loadEnvironments(preferId) {
  const sel = $("environment");
  try {
    const envs = await getJson(`/api/workbenches/${App.wb}/environments`);
    App.environments = envs;
    put(sel,
      envs.length ? null : h("option", { value: "" }, "(none yet)"),
      envs.map((e) => h("option", { value: e.environmentId }, `${e.platform ?? "?"} · ${short(e.environmentId)}`)));
    const pick = envs.find((e) => e.environmentId === preferId)
      ?? envs.find((e) => e.environmentId === App.config.environmentId)
      ?? envs.find((e) => e.platform === App.config.platform)
      ?? envs[0];
    sel.value = pick?.environmentId ?? "";
    App.env = pick?.environmentId ?? null;
  } catch (e) {
    put(sel, h("option", { value: "" }, "(couldn't list)"));
    sel.title = describeError(e);
  }
}

async function addEnvironment() {
  if (!App.wb) return;
  const platform = $("platform").value;
  const op = Ops.start({ title: `Add a ${platform} environment`, kind: "environment" });
  try {
    const env = await op.run((o) => postJson(`/api/workbenches/${App.wb}/environments`, { platform }, o));
    await loadEnvironments(env.environmentId);
  } catch { /* on the op */ }
}

function wireConfig() {
  $("loadOrg").addEventListener("click", () => { const org = $("org").value.trim(); if (org) loadOrg(org, org === App.config?.organizationId ? App.config.projectId : null); });
  $("org").addEventListener("keydown", (e) => e.key === "Enter" && $("loadOrg").click());
  $("projectSel").addEventListener("change", onPickProject);
  $("branch").addEventListener("change", changeBranch);
  $("workbench").addEventListener("change", (e) => selectWorkbench(e.target.value || null));
  $("environment").addEventListener("change", (e) => (App.env = e.target.value || null));
  $("newWorkbench").addEventListener("click", newWorkbench);
  $("deleteWorkbench").addEventListener("click", deleteWorkbench);
  $("publishWorkbench").addEventListener("click", publishWorkbench);
  $("updateWorkbench").addEventListener("click", updateWorkbench);
  App.on("revision", renderUpdateButton);
  App.on("workbenches", renderUpdateButton);
  App.on("branches", renderUpdateButton);
  $("addEnvironment").addEventListener("click", addEnvironment);
  $("service").addEventListener("click", loadService);
  $("token").addEventListener("click", pasteToken);
  $("changeToken").addEventListener("click", pasteToken);
  $("serviceAccount").addEventListener("click", signInServiceAccount);
  $("collabToken").addEventListener("click", async () => { if (await useCollaborationToken()) loadConfig(); });
  $("forgetCollabToken").addEventListener("click", async () => {
    if (!(await ask({ title: "Forget the comments token?", message: "Comments go back to using the sign-in token.", ok: "Forget" }))) return;
    try { await call("DELETE", "/api/collab-token"); Collab.changed++; } catch (e) { banner(describeError(e)); return; }
    loadConfig();
  });
  $("forgetToken").addEventListener("click", async () => {
    if (!(await ask({ title: "Forget the saved sign-in?", message: "The app goes back to the token or service account in .env.", ok: "Forget" }))) return;
    try { await call("DELETE", "/api/token"); } catch (e) { banner(describeError(e)); return; }
    App.wb = null;
    start();
  });
  $("where").addEventListener("click", () => showView("config"));
  // the ⋯ workbench menu
  const menu = $("wbMenu"), more = $("wbMore");
  const closeMenu = () => { menu.hidden = true; more.setAttribute("aria-expanded", "false"); };
  more.addEventListener("click", (e) => { e.stopPropagation(); menu.hidden = !menu.hidden; more.setAttribute("aria-expanded", String(!menu.hidden)); });
  menu.addEventListener("click", closeMenu);
  document.addEventListener("click", (e) => { if (!e.target.closest(".menu-wrap")) closeMenu(); });
  document.addEventListener("keydown", (e) => { if (e.key === "Escape" && !menu.hidden) { closeMenu(); more.focus(); } });
  // version control
  $("addVcs").addEventListener("click", async () => {
    const repo = App.repository ?? await ask({ title: "Repository", message: "The git repo the connection is for.", value: "", placeholder: "https://github.com/owner/repo", ok: "Next" });
    if (!repo) return;
    const made = await createVcsConnection(repo);
    if (made?.error) banner(`The VCS connection wasn't created: ${made.error}`);
    else if (made) { writePref("vcsConnectionId", made.id); loadVcsConnections(); }
  });
  $("cfgVcs").addEventListener("change", async (e) => {
    let id = e.target.value;
    if (id === "__enter") {
      id = await ask({ title: "Connection id", message: "A VCS connection id, for example an Integrations Manager organization connection.",
        value: readPref("vcsConnectionId") ?? "", placeholder: "00000000-0000-0000-0000-000000000000", ok: "Use connection" });
      if (id === null) { loadVcsConnections(); return; }
    }
    writePref("vcsConnectionId", id.trim() || null);
    loadVcsConnections();
  });
  // you
  $("cfgName").value = readPref("coauthor.name") ?? "";
  $("cfgName").addEventListener("change", (e) => {
    const name = e.target.value.trim().slice(0, 40) || null;
    writePref("coauthor.name", name);
    App.emit("name", name);
  });
  const theme = readPref("theme") ?? "dark";
  $("cfgTheme").value = theme;
  document.documentElement.dataset.theme = theme;
  $("cfgTheme").addEventListener("change", (e) => { writePref("theme", e.target.value); document.documentElement.dataset.theme = e.target.value; });
  $("reload").addEventListener("click", async () => { await call("POST", "/api/config/reload"); App.wb = null; start(); });
}

// The project's VCS connections, with the one New workbench uses selected. An id that isn't in the
// list (an Integrations Manager connection, say) is kept and shown as entered.
async function loadVcsConnections() {
  const sel = $("cfgVcs");
  const chosen = readPref("vcsConnectionId");
  let list = null;
  try { list = await getJson("/api/vcs-connections"); sel.title = ""; } catch (e) { sel.title = describeError(e); }
  App.vcsConnections = list;
  const known = list?.some((c) => c.id === chosen);
  put(sel,
    h("option", { value: "" }, list == null ? "None (couldn't list this project's)" : list.length ? "None (workbenches can't publish)" : "None yet"),
    (list ?? []).map((c) => h("option", { value: c.id, title: `${c.url ?? ""}\n${c.id}` }, `${c.name} · ${c.gitProvider ?? c.type ?? "git"} · ${short(c.id)}`)),
    chosen && !known ? h("option", { value: chosen }, `${short(chosen)}… (entered)`) : null,
    h("option", { value: "__enter" }, "Enter a connection id…"));
  sel.value = chosen ?? "";
}

// What needs attention before the examples can work: marks the Configuration cards and its tab.
function renderConfigHealth() {
  const c = App.config;
  const signin = !c ? null : !c.token || c.token.isExpired ? "bad" : null;
  const project = !c || signin ? null : !c.organizationId || !c.projectId ? "bad" : null;
  const s = App.service;
  const service = !c || signin || project || s === undefined ? null : !s ? "bad" : s.isReady ? null : "warn";
  for (const [id, st] of [["cardSignin", signin], ["cardProject", project], ["cardService", service]]) {
    $(id).classList.toggle("bad", st === "bad");
    $(id).classList.toggle("warn", st === "warn");
  }
  const level = [signin, project, service].includes("bad") ? "bad" : service === "warn" ? "warn" : null;
  App.configHealth = { level,
    text: signin ? (c.token ? "token expired" : "no token") : project ? "pick a project" : service === "bad" ? "service unknown" : service === "warn" ? `service ${s.isStarting ? "starting" : "stopped"}` : "" };
  renderExamples();
}

// The status bar says which environment, org and project you're on.
function renderWhere() {
  const c = App.config;
  if (!c) return;
  const name = $("orgName").textContent;
  const org = name && name !== "…" && !name.startsWith("org not") && !name.startsWith("couldn") ? name : c.organizationId;
  const opt = $("projectSel").selectedOptions[0];
  const project = opt && opt.value && !opt.value.startsWith("__") ? opt.textContent.split(" · ")[0] : c.projectId ? short(c.projectId) : null;
  $("where").textContent = [c.environment ?? "production", [org, project].filter(Boolean).join(" / ")].filter(Boolean).join(" · ");
}

// ── the file tree (shared by the examples) ──────────────────────────────────

/**
 * A lazily loaded tree of the selected workbench's revision.
 * opts: { show(entry) → bool, onFile(path, item), onFolder(path, item), onDrop(folder, files), dimFile(path) → bool }
 */
function fileTree(ul, opts = {}) {
  let rev = null, wb = null, current = null;
  const show = opts.show ?? (() => true);

  function node(path, isFolder) {
    const name = fileName(path);
    const isMeta = name.endsWith(".meta");
    // Draggable rows aren't <button>s: browsers don't start a drag from a button (Firefox never does).
    const draggable = !isFolder && !!opts.draggable?.(path);
    const cls = "item" + (isMeta ? " meta" : "") + (!isFolder && opts.dimFile?.(path) ? " dim" : "");
    const item = draggable
      ? h("div", { class: cls, role: "button", tabindex: "0", title: path,
          onkeydown: (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); item.click(); } } },
        h("span", { class: "tw" }, ""), name)
      : h("button", { class: cls, type: "button", title: path }, h("span", { class: "tw" }, isFolder ? h("i", { class: "ph ph-caret-right" }) : ""), name);
    const li = h("li", { "data-path": path, "data-folder": isFolder ? "1" : null }, item);
    if (draggable) {
      item.draggable = true;
      item.addEventListener("dragstart", (e) => {
        e.dataTransfer.setData("application/x-pipeline-asset", JSON.stringify({ path }));
        e.dataTransfer.setData("text/plain", path);
        e.dataTransfer.effectAllowed = "copy";
      });
    }
    let loaded = false;
    li.expand = async () => {
      if (loaded) return;
      loaded = true;
      item.querySelector(".tw").classList.add("open");
      const sub = h("ul", {}, h("li", { class: "note" }, h("span", { class: "spin" }), " loading…"));
      li.append(sub);
      try {
        const entries = await children(path);
        put(sub, entries.length ? entries.map((e) => node(e.path, e.isFolder)) : h("li", { class: "note" }, "(empty)"));
      } catch (e) {
        put(sub, h("li", { class: "note", title: describeError(e) }, `couldn't list: ${e.body?.code ?? e.status ?? e.message}`));
        loaded = false;
      }
    };
    li.collapse = () => { item.querySelector(".tw").classList.remove("open"); li.querySelector("ul")?.remove(); loaded = false; };
    item.addEventListener("click", () => {
      if (isFolder) {
        if (opts.onFolder) { select(path); opts.onFolder(path, item); if (!loaded) li.expand(); }
        else loaded ? li.collapse() : li.expand();
      } else { select(path); opts.onFile?.(path, item); }
    });
    item.querySelector(".tw").addEventListener("click", (e) => { if (isFolder && loaded && opts.onFolder) { e.stopPropagation(); li.collapse(); } });
    if (opts.onDrop) dropTarget(item, isFolder ? path : folderOf(path), opts.onDrop);
    return li;
  }

  async function children(path) {
    const tree = await getJson(`${App.revUrl(wb, rev)}/tree?path=${enc(path)}`);
    return tree.entries
      .map((e) => ({ path: e.path.replace(/^\/+/, ""), isFolder: e.isFolder }))
      .filter((e) => e.path !== path && show(e))
      .sort((a, b) => (a.isFolder !== b.isFolder ? (a.isFolder ? -1 : 1) : a.path.localeCompare(b.path)));
  }

  function select(path) {
    current = path;
    for (const el of ul.querySelectorAll(".item[aria-current]")) el.removeAttribute("aria-current");
    ul.querySelector(`li[data-path="${CSS.escape(path)}"] > .item`)?.setAttribute("aria-current", "true");
  }

  // Open each folder on the way to `path`.
  async function reveal(path) {
    const parts = path.split("/");
    for (let i = 1; i <= parts.length; i++) {
      const li = ul.querySelector(`li[data-path="${CSS.escape(parts.slice(0, i).join("/"))}"]`);
      if (!li) return null;
      if (li.dataset.folder && i < parts.length) await li.expand();
      if (i === parts.length) return li;
    }
    return null;
  }
  const openFolders = () => [...ul.querySelectorAll("li[data-folder] > ul")].map((u) => u.parentElement.dataset.path);

  return {
    async open(workbench, revision) {
      const keep = wb === workbench ? openFolders() : [];
      const sel = wb === workbench ? current : null;
      wb = workbench; rev = revision;
      if (!wb || !rev) {
        const creating = Ops.running().find((o) => o.kind === "workbench");
        put(ul, h("li", { class: "note" }, creating ? [h("span", { class: "spin" }), ` ${creating.title}: see the progress above.`]
          : wb ? "Waiting for the workbench to be ready to read…" : "Pick a workbench above, or create one."));
        return;
      }
      put(ul, ROOTS.map((r) => node(r, true)));
      for (const f of keep) await reveal(f).then((li) => li?.expand?.());
      if (sel) { await reveal(sel); select(sel); }
    },
    reveal, select, children,
    get current() { return current; },
  };
}

// Files dropped on `el` are added to `folder`.
function dropTarget(el, folder, onDrop) {
  el.addEventListener("dragover", (e) => {
    if (!e.dataTransfer.types.includes("Files") || !App.revision) return;
    e.preventDefault();
    e.stopPropagation();
    e.dataTransfer.dropEffect = "copy";
    el.classList.add("drop");
  });
  el.addEventListener("dragleave", () => el.classList.remove("drop"));
  el.addEventListener("drop", (e) => {
    e.preventDefault();
    e.stopPropagation();
    el.classList.remove("drop");
    if ([...(e.dataTransfer.items ?? [])].some((i) => i.webkitGetAsEntry?.()?.isDirectory)) {
      banner("Folders can't be dropped yet: drop the files themselves.", "info");
      return;
    }
    const files = [...e.dataTransfer.files];
    if (files.length) onDrop(typeof folder === "function" ? folder() : folder, files);
  });
}

// Upload files into `folder` as one new revision, then wait until it's readable. Returns the revision.
async function uploadFiles(folder, files, example) {
  const wb = App.wb, base = App.revision;
  if (!wb || !base) return null;
  const total = files.reduce((n, f) => n + f.size, 0);
  const op = Ops.start({ title: `Add ${files.length === 1 ? files[0].name : `${files.length} files`} to ${folder}`, kind: "upload", example,
    steps: [{ id: "upload", label: "Upload and commit" }, { id: "validating", label: "Validate the new revision" }, { id: "settled", label: "Ready to read" }] });
  try {
    return await op.run(async () => {
      op.step("upload", "active", fmtBytes(total));
      const form = new FormData();
      for (const f of files) form.append("files", f, f.name);
      const res = await fetch(`${App.revUrl(wb, base)}/files?folder=${enc(folder)}`,
        { method: "POST", headers: { "X-Pipeline-Explorer": "1", "X-Op": op.id }, body: form });
      const body = await res.json().catch(() => null);
      if (!res.ok) throw new ApiError(res.status, body);
      op.step("upload", "done", `revision ${body.revision}`);
      const settled = await waitUntilSettled(wb, op, body.revision);
      if (App.wb === wb) await openRevision(wb, settled);
      op.done(`Added at revision ${settled}`);
      return { revision: settled, paths: body.paths };
    });
  } catch { return null; }
}

// ── example tabs ────────────────────────────────────────────────────────────

function renderExamples() {
  const all = App.examples;
  const busy = (id) => Ops.running().some((o) => o.example === id);
  const cur = all.find((e) => e.id === App.view) ?? all[0];
  put($("examples"),
    all.map((e) => h("div", { class: "ex", role: "tab", tabindex: "0", "aria-selected": e.id === App.view ? "true" : "false", title: e.desc || e.name,
      onclick: (ev) => { if (!ev.target.closest(".x")) showView(e.id); },
      onkeydown: (ev) => { if (ev.key === "Enter" || ev.key === " ") { ev.preventDefault(); showView(e.id); } } },
      e.name, busy(e.id) ? h("span", { class: "spin", title: "Something is running in this example" }) : null)),
    h("span", { class: "ex-desc" }, App.view === "config" ? "" : cur?.desc ?? ""),
    configTab());
}

function configTab() {
  const health = App.configHealth;
  return h("div", { class: "ex ex-config", role: "tab", tabindex: "0", "aria-selected": App.view === "config" ? "true" : "false",
    title: health?.text ? `Configuration: ${health.text}` : "Token, org and project, project service, version control, environments",
    onclick: () => showView("config"),
    onkeydown: (ev) => { if (ev.key === "Enter" || ev.key === " ") { ev.preventDefault(); showView("config"); } } },
    health?.level ? h("span", { class: `dot ${health.level}`, "aria-hidden": "true" }) : null,
    health?.text ? h("span", { class: "muted small" }, health.text) : null,
    h("i", { class: "ph ph-gear" }), "Configuration");
}

// Each example remembers the branch and workbench it was last on: switching to it brings them back.
// Compare picks its own pair, over its viewers, and Configuration has none: neither shows the bar.
const usesWorkbenchBar = (view) => view !== "compare" && view !== "config";
const viewSelection = (view) => usesWorkbenchBar(view) ? (readPref("selectionByView") ?? {})[view] ?? null : null;

function restoreViewSelection(id) {
  const s = viewSelection(id);
  if (!s && usesWorkbenchBar(id) && App.branch && App.wb) {
    writePref("selectionByView", { ...(readPref("selectionByView") ?? {}), [id]: { branch: App.branch, wb: App.wb } });
    return;
  }
  if (!s || !App.workbenches?.length || (s.branch === App.branch && s.wb === App.wb)) return;
  if (s.branch && s.branch !== App.branch) {
    App.branch = s.branch;
    if (![...$("branch").options].some((o) => o.value === s.branch)) $("branch").prepend(h("option", { value: s.branch }, s.branch));
    $("branch").value = s.branch;
    loadService();
  }
  renderWorkbenchPicker(s.wb);
}

function showView(id) {
  const builtin = App.examples.find((e) => e.id === id);
  if (!builtin && id !== "config") id = "explorer";
  App.view = id;
  writePref("view", id);
  for (const e of App.examples) $(`view-${e.id}`).hidden = e.id !== id;
  $("view-config").hidden = id !== "config";
  $("wbbar").hidden = !usesWorkbenchBar(id);
  restoreViewSelection(id);
  App.examples.find((e) => e.id === id)?.shown?.();
  renderExamples();
  renderStatus();
}

// ── status bar and activity ─────────────────────────────────────────────────

function renderStatus() {
  const running = Ops.running();
  const status = $("status"), now = $("now");
  const last = Ops.last();
  status.classList.toggle("failed", !running.length && last?.state === "failed");
  if (running.length) {
    const op = running.find((o) => o.example === App.view) ?? running[0];
    const st = op.activeStep;
    const pct = op.progress;
    put(now, h("span", { class: "spin" }),
      h("span", { class: "txt" }, h("b", {}, op.title), st ? ` · ${st.label}${st.sub ? ` (${st.sub})` : ""}` : op.notes.length ? ` · ${op.notes[op.notes.length - 1]}` : "",
        running.length > 1 ? h("span", { class: "muted" }, ` · +${running.length - 1} more`) : null),
      pct !== null ? h("span", { class: "meter", title: `${Math.round(pct * 100)}%` }, h("i", { style: `width:${Math.round(pct * 100)}%` })) : null,
      h("span", { class: "muted num", "data-op": op.id }, secs(op.elapsed)));
  } else if (last) {
    const ok = last.state === "done";
    put(now, h("span", { class: "dot " + (ok ? "ok" : last.state === "failed" ? "bad" : "") }),
      h("span", { class: "txt", title: last.error ?? last.result ?? "" },
        ok ? "Idle · " : last.state === "failed" ? "Failed · " : "Stopped · ", h("b", {}, last.title),
        ok ? ` · ${last.result ? `${last.result} · ` : ""}${secs(last.elapsed)}` : ` · ${(last.error ?? last.result ?? "").split("\n")[0]}`),
      last.state === "failed" ? h("button", { class: "btn small", type: "button", onclick: () => { showView(last.example ?? "explorer"); last.onShow?.(); openDrawer(true, last); } }, "Show") : null,
      last.state === "failed" && last.retry ? h("button", { class: "btn small", type: "button", onclick: last.retry.run }, last.retry.label ?? "Retry") : null);
  } else {
    put(now, h("span", { class: "dot ok" }), h("span", { class: "txt" }, App.wb ? `Idle · workbench ${short(App.wb)}${App.revision ? ` ready at revision ${App.revision}` : ""}` : "Idle"));
  }
  const calls = App.calls.filter((c) => !c.isPoll).length;
  const errs = App.calls.filter((c) => c.status >= 400 || c.status === 0).length;
  put($("counts"), h("span", { class: "num" }, `${running.length} running`), h("span", { class: "num" }, `${calls} calls`),
    h("span", { class: "num" + (errs ? " s5" : "") }, `${errs} error${errs === 1 ? "" : "s"}`));
}

// The workbench being created, or getting ready to read: shown under the example tabs until it's
// ready (then briefly), or until a failure is dismissed. Switching tabs doesn't hide it.
function renderWbStrip() {
  const strip = $("wbStrip");
  const op = Ops.list.find((o) => (o.kind === "workbench" || o.kind === "publish") && !o.dismissed && (o.running || o.strip || o === App.wbOp));
  const fresh = op && (op.running || op.state !== "done" || op.kind === "publish" || Date.now() - op.ended < 8000);
  if (!op || !fresh) {
    strip.hidden = true;
    if (op?.state === "done" && !op.hideTimer) op.hideTimer = true;
    return;
  }
  if (op.state === "done" && op.kind !== "publish" && !op.hideTimer) op.hideTimer = setTimeout(renderWbStrip, 8200);
  strip.hidden = false;
  strip.className = "wbstrip " + (op.running ? "" : op.state);
  const icon = op.running ? h("span", { class: "spin" }) : h("span", { class: "dot " + (op.state === "done" ? "ok" : op.state === "failed" ? "bad" : "") });
  const title = op.running ? op.title : op.state === "done" ? `${op.title}: ${op.result ?? "ready"}` : op.state === "failed" ? `${op.title} failed` : `${op.title}: stopped`;
  const lastNote = op.notes[op.notes.length - 1];
  put(strip,
    h("span", { class: "title" }, icon, title, h("span", { class: "muted num", "data-op": op.running ? op.id : null }, secs(op.elapsed))),
    op.steps.length ? h("ol", { class: "msteps" }, op.steps.map((s) => h("li", { class: s.state },
      s.state === "active" ? h("span", { class: "spin" }) : s.state === "done" ? h("i", { class: "ph ph-check" }) : s.state === "failed" ? h("i", { class: "ph ph-x" }) : "·",
      s.label, s.sub ? h("span", { class: "muted" }, `(${s.sub})`) : null))) : null,
    h("span", { class: "grow" }),
    h("button", { class: "btn small ghost", type: "button", onclick: () => openDrawer(true, op) }, "Details"),
    !op.running && op.retry ? h("button", { class: "btn small primary", type: "button", onclick: () => { op.dismissed = true; op.retry.run(); } }, op.retry.label ?? "Try again") : null,
    !op.running ? h("button", { class: "btn small ghost", type: "button", onclick: () => { op.dismissed = true; renderWbStrip(); } }, "Dismiss") : null,
    op.state === "failed" ? h("div", { class: "detail" }, op.error) : op.state === "stopped" ? h("div", { class: "detail" }, op.result) : lastNote ? h("div", { class: "detail" }, lastNote) : null);
}

function callRow(c) {
  return h("li", { class: c.isPoll ? "poll" : "", "aria-current": App.selectedCall === c ? "true" : null, title: c.errorDetail ?? "",
    onclick: () => showExchange(c) },
    h("span", {}, c.method), h("span", { class: "s" + String(c.status)[0] }, String(c.status || "ERR")), h("span", { class: "p" }, c.path),
    h("span", { class: "muted" }, `${c.ms} ms`));
}

function showExchange(c) {
  App.selectedCall = c;
  $("exchange").textContent = c.exchange ?? "(no details)";
  $("copyCurl").disabled = !c.curl;
  if (!$("drawer").hidden) renderOps();
  App.emit("call-selected", c);
}

function renderOps() {
  const showPolls = $("showPolls").checked;
  const visible = (c) => showPolls || !c.isPoll;
  const items = Ops.list.map((op) => {
    const calls = op.calls.filter(visible);
    return h("li", { class: `op ${op.state}`, id: `drawer-${op.id}` },
      h("div", { class: "op-head" },
        op.running ? h("span", { class: "spin" }) : h("span", { class: "dot " + (op.state === "done" ? "ok" : op.state === "failed" ? "bad" : "") }),
        h("span", { class: "t", title: op.title }, op.title), h("span", { class: "d num", "data-op": op.running ? op.id : null }, secs(op.elapsed))),
      op.error ? h("div", { class: "note bad" }, op.error) : op.result ? h("div", { class: "note" }, op.result) : null,
      op.running && op.notes.length ? h("div", { class: "note" }, op.notes[op.notes.length - 1]) : null,
      calls.length ? h("ol", { class: "calls" }, calls.map(callRow)) : null);
  });
  const loose = App.calls.filter((c) => !c.op || !Ops.get(c.op)).filter(visible).slice(-60);
  if (loose.length) items.push(h("li", { class: "op" }, h("div", { class: "op-head" }, h("span", { class: "dot" }), h("span", { class: "t muted" }, "Other calls (page loads, lists)")),
    h("ol", { class: "calls" }, loose.reverse().map(callRow))));
  put($("ops"), items.length ? items : h("li", { class: "op muted" }, "Nothing yet."));
}

function openDrawer(open, focusOp) {
  $("drawer").hidden = !open;
  $("activityBtn").setAttribute("aria-expanded", String(open));
  if (open) {
    renderOps();
    if (focusOp) $(`drawer-${focusOp.id}`)?.scrollIntoView({ block: "nearest" });
  }
}

function wireStatus() {
  $("activityBtn").addEventListener("click", () => openDrawer($("drawer").hidden));
  $("showPolls").addEventListener("change", renderOps);
  $("copyCurl").addEventListener("click", () => {
    const curl = App.selectedCall?.curl;
    if (curl) navigator.clipboard?.writeText(curl).catch(() => getSelection().selectAllChildren($("exchange")));
  });
  Ops.onChange(() => { renderStatus(); renderExamples(); renderWbStrip(); if (!$("drawer").hidden) renderOps(); App.emit("ops"); });
  $("refreshBranches").addEventListener("click", refreshBranches);
  // Opening the branch list refreshes it when it's more than a few seconds old.
  for (const ev of ["mousedown", "focus"]) $("branch").addEventListener(ev, () => { if (Date.now() - (App.branchesAt ?? 0) > 15_000) refreshBranches(); });
  document.addEventListener("visibilitychange", () => { if (!document.hidden && Date.now() - (App.branchesAt ?? 0) > 60_000) refreshBranches(); });
}

async function pollActivity() {
  try {
    const r = await getJson(`/api/activity?after=${App.lastCall}`);
    if (r.items.length) {
      App.calls.push(...r.items);
      if (App.calls.length > 600) App.calls = App.calls.slice(-600);
      App.lastCall = r.last;
      Ops.changed();
      App.emit("calls");
    }
  } catch { /* the server is restarting; try again */ }
  setTimeout(pollActivity, 1200);
}

// Changes pushed to a workbench from elsewhere (the Blender add-on, another page) make new revisions. Check
// every 10 s and move to the new one, so the files and viewers show what's there now.
async function watchRevision() {
  const wb = App.wb, rev = App.revision;
  if (!wb || !rev || document.hidden || Ops.running().some((o) => o.kind === "workbench" || o.kind === "edit-save" || o.kind === "upload")) return;
  try {
    const res = await fetch(`/api/workbenches/${wb}`, { headers: { "X-Pipeline-Explorer": "1", "X-Poll": "1" } });
    if (!res.ok || App.wb !== wb || App.revision !== rev) return;
    const { readiness } = await res.json();
    const latest = readiness?.settledRevision;
    if (readiness?.readiness === "settling" && readiness.head && readiness.head !== rev)
      readinessPill(`revision ${readiness.head} is validating`, "busy", "A change was pushed to this workbench; it shows once it validates.");
    if (readiness?.readiness === "settled" && latest && latest !== rev && /^\d+$/.test(latest) && Number(latest) > Number(rev)) {
      const op = Ops.start({ title: `Workbench ${short(wb)} moved to revision ${latest}`, kind: "revision", steps: [{ id: "open", label: `Read revision ${latest}` }] });
      op.step("open", "active");
      op.note(`A change was pushed to the workbench (from Blender, or another page). Was revision ${rev}.`);
      readinessPill(`ready · revision ${latest}`, "ok");
      await openRevision(wb, latest);
      op.step("open", "done").done(`Now showing revision ${latest} (was ${rev})`);
    }
  } catch { /* the server is restarting; check again later */ }
}
setInterval(watchRevision, 10_000);

// Elapsed times tick without re-rendering everything.
function tick() {
  for (const el of document.querySelectorAll("[data-op]")) {
    const op = Ops.get(el.dataset.op);
    if (op?.running) el.textContent = secs(op.elapsed);
  }
  for (const el of document.querySelectorAll("[data-since]")) el.textContent = secs(Date.now() - Number(el.dataset.since));
}
