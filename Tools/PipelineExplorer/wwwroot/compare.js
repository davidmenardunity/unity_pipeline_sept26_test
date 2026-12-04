// Compare branches: two sides, each with its own branch and workbench (picked over its viewer, not from
// the bar the other examples share). Pick an asset in the left side's files to see it on both: two Scene
// Preview players, its facts, and a text diff when the file is text.
"use strict";

(() => {
  const TEXTY = /\.(prefab|unity|asset|mat|meta|cs|shader|json|txt|xml|asmdef|pipetxt|uss|uxml|inputactions|controller|anim|physicMaterial|lighting|shadergraph)$/i;
  const KEYS = ["A", "B"];
  const LABEL = { A: "Left", B: "Right" };
  const CM = {
    path: null,
    sides: { A: null, B: null },            // { key, branch, wb, rev, guid, info, state, error, op }
    picks: readPref("compare.sides") ?? {},  // { A: { branch, wb }, B: { branch, wb } }
    diff: null,                             // { op, lines, error, same }
    viewers: null,
  };

  const tree = fileTree($("cmTree"), { show: (e) => !e.path.endsWith(".meta"), onFile: (path) => select(path) });

  App.register({ id: "compare", name: "Compare branches", desc: "One asset on two branches: two viewers side by side, its facts, and a diff.",
    shown: () => { build(); ensureSides(); } });

  App.on("workbenches", () => { ensureSides(); renderPickers(); });
  App.on("branches", renderPickers);
  App.on("ops", () => { if (CM.viewers) { renderPickers(); renderStages(); renderBody(); } });

  // ── the layout, built once so the players aren't reloaded ────────────────

  function build() {
    if (CM.viewers) return;
    const stage = (key) => h("div", { class: "stage-wrap" },
      h("div", { class: "side-pick", id: `cm${key}Pick` }),
      h("div", { class: "side-title", id: `cm${key}Title` }),
      h("div", { class: "stage" }, h("iframe", { id: `cm${key}Player`, title: `Scene Preview player, ${LABEL[key].toLowerCase()} side`, allow: "fullscreen" }),
        h("div", { class: "stage-overlay center", id: `cm${key}Overlay` })));
    put($("cmMain"),
      h("div", { class: "cmp-head", id: "cmHead" }),
      h("div", { class: "pair" }, stage("A"), stage("B")),
      h("div", { class: "cmp-body", id: "cmBody" }));
    CM.viewers = { A: new Viewer($("cmAPlayer"), "compare, left"), B: new Viewer($("cmBPlayer"), "compare, right") };
    renderAll();
  }

  // ── the two sides ────────────────────────────────────────────────────────

  const exists = (wb) => App.workbenches.some((w) => w.workbenchId === wb);

  // First time (or after a workbench went away): the remembered pick, else a sensible default. The left
  // side starts on the workbench the other examples use; the right on another branch that has a workbench.
  function ensureSides() {
    const keys = allBranchKeys();
    if (!CM.viewers || !App.workbenches.length || !keys.length) return;
    for (const key of KEYS) {
      const side = CM.sides[key];
      if (side && (!side.wb || exists(side.wb))) continue;
      const pick = CM.picks[key];
      if (pick?.wb && exists(pick.wb)) { openSide(key, pick.branch, pick.wb); continue; }
      if (key === "A") {
        const branch = branchKeyOf(App.workbenches.find((w) => w.workbenchId === App.wb)) ?? App.branch ?? keys[0];
        openSide("A", branch, App.wb && exists(App.wb) ? App.wb : workbenchesOnKey(branch)[0]?.workbenchId ?? null);
      } else {
        const a = CM.sides.A?.branch;
        const branch = keys.find((b) => b !== a && workbenchesOnKey(b).length) ?? keys.find((b) => b !== a) ?? a;
        openSide("B", branch, workbenchesOnKey(branch).find((w) => w.workbenchId !== CM.sides.A?.wb)?.workbenchId ?? null);
      }
    }
  }

  // Point a side at a branch and workbench: wait until the workbench is ready to read, then read the asset there.
  async function openSide(key, branch, wb) {
    const before = CM.sides[key];
    if (before?.branch === branch && before?.wb === wb && before.state !== "error") return;
    before?.op?.running && before.op.stop("You picked another workbench for this side.");
    const side = CM.sides[key] = { key, branch, wb, state: wb ? "settling" : "no-workbench" };
    CM.picks[key] = { branch, wb };
    writePref("compare.sides", CM.picks);
    CM.diff = null;
    CM.viewers?.[key].clear();
    if (key === "A") { $("cmRev").textContent = ""; tree.open(wb, null); }
    renderAll();
    if (!wb) return;
    const op = side.op = Ops.start({ title: `Open ${branchLabel(branch)} for comparison (${LABEL[key].toLowerCase()})`, kind: "compare-read", example: "compare",
      steps: [{ id: "validating", label: `Workbench ${short(wb)} on ${branchLabel(branch)}` }, { id: "settled", label: "Ready to read" }] });
    op.quiet = true;
    try {
      side.rev = await waitUntilSettled(wb, op);
      if (!side.rev) return;   // stopped
      op.done(`revision ${side.rev}`);
    } catch (e) {
      op.fail(e);
      if (CM.sides[key] === side) { side.state = "error"; side.error = describeError(e); renderAll(); }
      return;
    }
    if (CM.sides[key] !== side) return;
    side.state = "idle";
    if (key === "A") { $("cmRev").textContent = `rev ${side.rev}`; await tree.open(wb, side.rev); if (CM.path) tree.select(CM.path); }
    renderAll();
    if (CM.path) readSide(side, CM.path);
  }

  function pickBranch(key, branch) {
    const others = workbenchesOnKey(branch).filter((w) => w.workbenchId !== CM.sides[key === "A" ? "B" : "A"]?.wb);
    openSide(key, branch, (others[0] ?? workbenchesOnKey(branch)[0])?.workbenchId ?? null);
  }

  async function createFor(key) {
    const branch = CM.sides[key]?.branch;
    if (!branch) return;
    renderPickers();
    const id = await createWorkbenchOn(branch, { select: false, example: "compare" });
    if (id && CM.sides[key]?.branch === branch) openSide(key, branch, id);
  }

  // ── selection ────────────────────────────────────────────────────────────

  function select(path) {
    if (path === CM.path) return;
    for (const o of Ops.running()) if (o.kind === "compare-read" && o.asset && o.asset !== path) o.stop(`You picked ${fileName(path)}.`);
    tree.select(path);
    CM.path = path;
    CM.diff = null;
    for (const key of KEYS) {
      const side = CM.sides[key];
      if (!side) continue;
      Object.assign(side, { guid: null, info: null, error: null });
      if (side.rev) readSide(side, path);
    }
    renderAll();
  }

  async function readSide(side, path) {
    side.state = "reading";
    renderAll();
    const op = Ops.start({ title: `Read ${fileName(path)} on ${branchLabel(side.branch)}`, kind: "compare-read", asset: path, example: "compare",
      steps: [{ id: "guid", label: "Find the asset" }] });
    op.quiet = true;
    const current = () => CM.path === path && CM.sides[side.key] === side;
    try {
      op.step("guid", "active");
      const r = await getJson(`${App.revUrl(side.wb, side.rev)}/asset?path=${enc(path)}`, op);
      if (!current()) { op.done("not needed any more"); return; }
      Object.assign(side, { guid: r.guid, info: r.info, state: r.guid || r.info ? "ready" : "missing" });
      op.step("guid", "done", r.guid ? short(r.guid) : "not there").done();
    } catch (e) {
      if (!current()) return;
      const missing = e.status === 404 || e.body?.code === "not_found";
      Object.assign(side, { state: missing ? "missing" : "error", error: describeError(e) });
      if (missing) op.done("not on this branch"); else op.fail(e);
    }
    renderAll();
    maybeContinue(path);
  }

  // Once both sides are read: preview both, and diff the text.
  function maybeContinue(path) {
    const { A: a, B: b } = CM.sides;
    const done = (s) => s && ["ready", "missing"].includes(s.state);
    if (CM.path !== path || !done(a) || !done(b)) return;
    if (canPreviewObject(path)) for (const key of KEYS) { const side = CM.sides[key]; if (side.state === "ready" && side.guid) preview(key, side, path); }
    if (TEXTY.test(path) && a.state === "ready" && b.state === "ready") diff(path);
  }

  async function preview(key, side, path) {
    const viewer = CM.viewers[key];
    const k = Archives.key(side.wb, side.rev, side.guid);
    if (viewer.shown?.key === k) return;
    if (Ops.running().find((o) => o.kind === "compare-preview" && o.archiveKey === k)) return;
    viewer.ensure("compare");
    const op = Ops.start({ title: `Preview ${fileName(path)} on ${branchLabel(side.branch)}`, kind: "compare-preview", asset: path, example: "compare",
      steps: [{ id: "archive", label: "Pipeline builds the WebGL content archive" }, { id: "load", label: "Load it in the viewer" }] });
    op.archiveKey = k;
    op.retry = { label: "Retry the preview", run: () => preview(key, side, path) };
    try {
      const r = await Archives.build(side.wb, side.rev, side.guid, op);
      if (CM.path !== path || CM.sides[key] !== side) { op.done("Archive ready (you picked something else)"); return; }
      op.step("load", "active");
      viewer.load(r.url, fileName(path), k, "compare");
      op.step("load", "done").done(`${r.artifact} in the viewer`);
    } catch (e) { op.fail(e); }
  }

  async function diff(path) {
    const { A: a, B: b } = CM.sides;
    if (a.info?.fileHash && a.info.fileHash === b.info?.fileHash) { CM.diff = { same: true }; renderBody(); return; }
    const op = Ops.start({ title: `Diff ${fileName(path)}`, kind: "compare-read", asset: path, example: "compare",
      steps: [{ id: "a", label: `Download from ${branchLabel(a.branch)}` }, { id: "b", label: `Download from ${branchLabel(b.branch)}` }, { id: "diff", label: "Compare lines" }] });
    CM.diff = { op };
    renderBody();
    try {
      const text = async (side, id) => {
        op.step(id, "active");
        const t = await (await call("GET", `${App.revUrl(side.wb, side.rev)}/file?path=${enc(path)}`, null, op)).text();
        op.step(id, "done", fmtBytes(t.length));
        return t;
      };
      const [ta, tb] = [await text(a, "a"), await text(b, "b")];
      op.step("diff", "active");
      const lines = lineDiff(ta, tb);
      op.step("diff", "done");
      op.done(lines ? `${lines.filter(([t]) => t === "+").length} added, ${lines.filter(([t]) => t === "-").length} removed` : "too big to diff");
      if (CM.path === path) CM.diff = { lines, tooBig: !lines, same: ta === tb };
    } catch (e) {
      op.fail(e);
      if (CM.path === path) CM.diff = { error: describeError(e) };
    }
    renderBody();
  }

  // Either side's workbench can get new revisions (a push from Blender): follow them.
  setInterval(async () => {
    if (document.hidden) return;
    for (const key of KEYS) {
      const s = CM.sides[key];
      if (!s?.wb || !s.rev || !["idle", "ready", "missing"].includes(s.state)) continue;
      try {
        const res = await fetch(`/api/workbenches/${s.wb}`, { headers: { "X-Pipeline-Explorer": "1", "X-Poll": "1" } });
        if (!res.ok || CM.sides[key] !== s) continue;
        const latest = (await res.json()).readiness;
        if (latest?.readiness !== "settled" || !latest.settledRevision || latest.settledRevision === s.rev) continue;
        if (/^\d+$/.test(latest.settledRevision) && Number(latest.settledRevision) < Number(s.rev)) continue;
        const was = s.rev;
        Ops.start({ title: `${branchLabel(s.branch)}: workbench ${short(s.wb)} moved to revision ${latest.settledRevision}`, kind: "revision", example: "compare" })
          .note(`A change was pushed to it. Was revision ${was}.`).done(`Comparing with revision ${latest.settledRevision} (was ${was})`);
        s.rev = latest.settledRevision;
        CM.diff = null;
        CM.viewers?.[key].clear();
        if (key === "A") { $("cmRev").textContent = `rev ${s.rev}`; tree.open(s.wb, s.rev); }
        if (CM.path) readSide(s, CM.path); else renderAll();
      } catch { /* try again later */ }
    }
  }, 10_000);

  // ── rendering ────────────────────────────────────────────────────────────

  function renderAll() { renderHead(); renderPickers(); renderStages(); renderBody(); }

  function renderHead() {
    if (!CM.viewers) return;
    put($("cmHead"), CM.path
      ? h("div", { class: "side", style: "flex:2" }, h("small", {}, "Asset"), h("span", { class: "b mono", style: "overflow-wrap:anywhere" }, CM.path))
      : h("div", { class: "muted small", style: "align-self:center" }, "Pick a branch and workbench over each viewer, then an asset in the files on the left."));
  }

  // The branch and workbench pickers over each viewer. Rebuilt only when what they list or pick changes,
  // so an open list isn't closed under you.
  const pickerState = {};
  function renderPickers() {
    if (!CM.viewers) return;
    for (const key of KEYS) {
      const side = CM.sides[key];
      const creating = side && Ops.running().find((o) => o.kind === "workbench" && o.creating && o.branch === parseBranchKey(side.branch).branch);
      const sig = JSON.stringify([allBranchKeys(), App.workbenches.map((w) => [w.workbenchId, w.upstream?.behind]), side?.branch, side?.wb, side?.state, !!creating]);
      if (pickerState[key] === sig) continue;
      pickerState[key] = sig;
      const branchSel = h("select", { "aria-label": `${LABEL[key]} side: branch`, onchange: (e) => pickBranch(key, e.target.value) },
        side ? null : h("option", { value: "" }, "…"),
        allBranchKeys().map((b) => h("option", { value: b, selected: b === side?.branch ? true : null }, `${branchLabel(b)}${workbenchesOnKey(b).length ? "" : " (no workbench)"}`)));
      const wbSel = h("select", { "aria-label": `${LABEL[key]} side: workbench`, onchange: (e) => openSide(key, side.branch, e.target.value || null) },
        side ? workbenchOptionsFor(side.branch) : h("option", { value: "" }, "…"));
      if (side) wbSel.value = side.wb ?? "";
      put($(`cm${key}Pick`),
        h("span", { class: "side-label" }, LABEL[key]),
        h("label", { class: "field-inline" }, h("span", {}, "Branch"), branchSel),
        h("label", { class: "field-inline grow" }, h("span", {}, "Workbench"), wbSel),
        creating ? h("span", { class: "muted small" }, h("span", { class: "spin" }), " creating…")
          : side && !side.wb ? h("button", { class: "btn small primary", type: "button", onclick: () => createFor(key) }, `Create on ${branchLabel(side.branch)}`)
          : side ? h("button", { class: "btn small ghost", type: "button", title: `Create another workbench on ${branchLabel(side.branch)}`, "aria-label": `Create another workbench on ${branchLabel(side.branch)}`,
              onclick: () => createFor(key) }, h("i", { class: "ph ph-plus" })) : null);
    }
  }

  function renderStages() {
    if (!CM.viewers) return;
    for (const key of KEYS) {
      const side = CM.sides[key];
      const v = CM.viewers[key];
      const title = $(`cm${key}Title`), overlay = $(`cm${key}Overlay`);
      const k = side?.guid ? Archives.key(side.wb, side.rev, side.guid) : null;
      const showing = k && v.shown?.key === k;
      const run = k && Ops.running().find((o) => o.kind === "compare-preview" && o.archiveKey === k);
      const failed = k && !run && Ops.list.find((o) => o.kind === "compare-preview" && o.archiveKey === k)?.state === "failed" ? Ops.list.find((o) => o.archiveKey === k) : null;
      put(title,
        side?.wb ? h("span", { class: "muted mono" }, side.rev ? `workbench ${short(side.wb)} · rev ${side.rev}` : `workbench ${short(side.wb)}`) : h("span", { class: "muted" }, "no workbench"),
        h("span", { class: "grow" }),
        showing ? h("span", { class: "chip" }, "showing") : null);
      let over = null, progressBox = false;
      if (!side) over = h("div", { class: "loading-line", style: "color:inherit;justify-content:center" }, h("span", { class: "spin" }), "Listing the workbenches…");
      else if (side.state === "no-workbench") over = h("div", {}, h("b", {}, `No workbench on ${branchLabel(side.branch)}.`), h("div", {}, "Pick another, or create one, above."));
      else if (side.state === "settling") over = h("div", { class: "loading-line", style: "color:inherit;justify-content:center" }, h("span", { class: "spin" }), "Waiting for the workbench to be ready…");
      else if (side.state === "error") over = h("div", {}, h("b", {}, "Couldn't read this side."), h("div", {}, side.error),
        h("button", { class: "btn small", style: "margin-top:6px", onclick: () => { const { branch, wb } = side; CM.sides[key] = null; openSide(key, branch, wb); } }, "Try again"));
      else if (!CM.path) over = h("div", {}, key === "A" ? "Pick an asset in the files on the left." : "Pick an asset in the left side's files to see it here.");
      else if (side.state === "reading") over = h("div", { class: "loading-line", style: "color:inherit;justify-content:center" }, h("span", { class: "spin" }), "Finding the asset…");
      else if (side.state === "missing") over = h("div", {}, h("b", {}, "Not on this branch."), h("div", {}, `${fileName(CM.path)} isn't in this workbench at revision ${side.rev}.`));
      else if (!canPreviewObject(CM.path)) over = h("div", {}, h("b", {}, "No 3D preview for this file type."), h("div", {}, "The facts and the diff below compare it."));
      else if (run) { over = h("div", { style: "text-align:left" }, playerStartingEl(v), stepsEl(run)); progressBox = true; }
      else if (failed) over = h("div", {}, h("b", {}, "The preview failed."), h("div", { style: "margin:6px 0" }, failed.error?.split("\n")[0]),
        h("button", { class: "btn small primary", onclick: () => preview(key, side, CM.path) }, "Retry"));
      else if (!showing && side.state === "ready") {
        // No button: it builds (or loads the ready archive) by itself.
        over = h("div", { class: "loading-line", style: "color:inherit;justify-content:center" }, h("span", { class: "spin" }), "Starting the preview…");
        const path = CM.path;
        queueMicrotask(() => { if (CM.path === path && CM.sides[key] === side) preview(key, side, path); });
      }
      if (!over && playerStartingEl(v)) { over = playerStartingEl(v); progressBox = true; }
      if (v.failed) { over = h("div", {}, v.failed); progressBox = false; }
      // Progress sits at the bottom, out of the model's way; prompts with nothing behind them stay centered.
      overlay.className = "stage-overlay" + (progressBox ? "" : " center");
      overlay.hidden = !over;
      put(overlay, over);
    }
  }

  function renderBody() {
    if (!CM.viewers) return;
    const { A: a, B: b } = CM.sides;
    if (!CM.path || !a || !b) { put($("cmBody")); return; }
    const rows = [
      ["Workbench", short(a.wb ?? "") || null, short(b.wb ?? "") || null],
      ["Revision", a.rev, b.rev],
      ["GUID", a.guid, b.guid],
      ["Size", a.info?.size != null ? fmtBytes(a.info.size) : null, b.info?.size != null ? fmtBytes(b.info.size) : null],
      ["File hash", a.info?.fileHash, b.info?.fileHash],
      ["Meta hash", a.info?.metafileHash, b.info?.metafileHash],
    ];
    const ready = a.state === "ready" && b.state === "ready";
    const sameFile = ready && a.info?.fileHash && a.info.fileHash === b.info?.fileHash;
    const sameMeta = ready && a.info?.metafileHash && a.info.metafileHash === b.info?.metafileHash;
    // The archives hold everything the asset uses (meshes, materials, textures): an unchanged prefab can
    // still look different. Compare them once both are built.
    const arch = (side) => side?.guid ? Archives.get(side.wb, side.rev, side.guid)?.contentHash : null;
    const ha = arch(a), hb = arch(b);
    const previewable = canPreviewObject(CM.path);
    const previewsKnown = previewable && ha && hb;
    const samePreview = previewsKnown && ha === hb;
    rows.push(["Preview archive", ha ?? (previewable ? "building…" : "—"), hb ?? (previewable ? "building…" : "—")]);
    const name = (side) => side.branch === (side === a ? b : a).branch ? `${branchLabel(side.branch)} (${short(side.wb ?? "")})` : branchLabel(side.branch);
    let summary = null;
    if (ready) {
      const same = sameFile && sameMeta && (!previewable || samePreview);
      const pending = sameFile && sameMeta && previewable && !previewsKnown;
      const text = same ? "Identical on both sides, including what it uses."
        : pending ? "The file is the same on both sides. Waiting for both previews to compare what it uses…"
        : sameFile && sameMeta ? "The file is the same, but what it uses differs (a mesh, material or texture changed): see the viewers."
        : sameFile ? "Same content; the .meta differs." : "The file differs between the two sides.";
      summary = h("div", { class: "callout " + (same ? "ok" : pending ? "" : "warn") }, h("span", { class: "dot " + (same ? "ok" : pending ? "" : "warn") }),
        h("div", {}, h("p", {}, h("b", {}, text)),
          a.guid !== b.guid ? h("p", {}, "The GUIDs differ: references to this asset won't carry over between the two.") : null));
    }
    else if (b.state === "missing" && a.state === "ready") summary = h("div", { class: "callout warn" }, h("span", { class: "dot warn" }), h("div", {}, h("p", {}, h("b", {}, `Only on ${name(a)}. `), `${name(b)} doesn't have ${fileName(CM.path)}.`)));
    else if (a.state === "missing" && b.state === "ready") summary = h("div", { class: "callout warn" }, h("span", { class: "dot warn" }), h("div", {}, h("p", {}, h("b", {}, `Only on ${name(b)}. `), `${name(a)} doesn't have ${fileName(CM.path)}.`)));
    const d = CM.diff;
    let diffBody = null;
    if (TEXTY.test(CM.path)) {
      if (!d) diffBody = ready ? h("button", { class: "btn small", onclick: () => diff(CM.path) }, "Compare the text") : h("div", { class: "muted small" }, "Waiting for both sides…");
      else if (d.op?.running) diffBody = h("div", { class: "loading-line" }, h("span", { class: "spin" }), `${d.op.activeStep?.label ?? "Comparing"}…`);
      else if (d.error) diffBody = h("div", { class: "callout bad" }, h("span", { class: "dot bad" }), h("div", {}, h("p", {}, d.error), h("div", { class: "actions" }, h("button", { class: "btn small", onclick: () => diff(CM.path) }, "Retry"))));
      else if (d.same) diffBody = h("div", { class: "muted small" }, "The text is the same on both sides.");
      else if (d.tooBig) diffBody = h("div", { class: "muted small" }, "The files are too big to diff here.");
      else diffBody = diffEl(d.lines);
    }
    put($("cmBody"), summary,
      h("div", { class: "section" }, h("h2", {}, "Facts"),
        h("table", { class: "cmp-facts" }, h("thead", {}, h("tr", {}, h("th", {}), h("th", {}, name(a)), h("th", {}, name(b)))),
          h("tbody", {}, rows.map(([k, x, y]) => h("tr", { class: ready && x !== y ? "differs" : "" }, h("th", {}, k), h("td", {}, x ?? "—"), h("td", {}, y ?? (b.state === "missing" ? "not there" : "…"))))))),
      diffBody ? h("div", { class: "section" }, h("h2", {}, `Text changes from ${name(a)} to ${name(b)}`), diffBody) : null);
  }
})();
