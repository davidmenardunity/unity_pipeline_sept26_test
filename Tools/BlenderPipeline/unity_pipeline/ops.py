"""Operators: connect; pick, create, update and delete workbenches; browse the tree; open an asset (or a read-only
glTF preview of one Blender can't open); push it back; publish to git."""

import json
import os
import tempfile
import time
import webbrowser

import bpy
import bpy.utils.previews
from bpy.props import BoolProperty, EnumProperty, StringProperty

from . import client, formats
from .state import S, SESSION_KEY, api, prefs, redraw, run, say

# ── connecting and picking a workbench ──────────────────────────────────────


def connect():
    def work(job):
        c = api()
        job.step = "reading the configuration"
        cfg = c.config()
        if "UNITY_JWT" in cfg.get("missing", []) or (cfg.get("token") or {}).get("isExpired"):
            raise client.PipelineError("Pipeline Explorer has no usable bearer token. Paste one in its page (Bearer token…), then connect again.")
        if cfg.get("missing"):
            raise client.PipelineError("Pick an org and project in Pipeline Explorer first, then connect again.")
        job.step = "listing branches and workbenches"
        branches, wbs = c.branches(), c.workbenches()
        try:
            vcs = c.vcs_connections()
        except client.PipelineError:
            vcs = []   # only offered when making a workbench
        return cfg, branches, wbs, vcs

    def done(result):
        cfg, (branches, heads), workbenches, vcs = result
        S.config, S.branches, S.heads, S.workbenches, S.vcs = cfg, branches, heads, workbenches, vcs
        branch = S.branch if S.branch in branches else cfg.get("branch")
        say("OK", f"Connected to project {cfg.get('projectId', '')[:8]} in org {cfg.get('organizationId')}")
        pick_branch(branch)

    run("Connect to Pipeline", work, done)


def remembered():
    try:
        return json.loads(prefs().picked or "{}")
    except ValueError:
        return {}


def pick_branch(branch):
    S.branch = branch
    wbs = S.workbenches_on(branch)
    # The one picked last time on this branch, else an up-to-date one (they come first).
    last = remembered().get(branch)
    keep = next((w for w in wbs if w["workbenchId"] in (S.wb, last)), None)
    pick_workbench((keep or (wbs[0] if wbs else {})).get("workbenchId"))


def pick_workbench(wb):
    S.wb, S.rev = wb, None
    S.tree.clear()
    S.expanded = {"Assets"}
    S.loading.clear()
    S.selected = S.selected_info = S.refs = None
    S.pending = S.history = S.problems = None
    if not wb:
        S.wb_status = f"No workbench on {S.branch}. Make one with New."
        redraw()
        return
    S.wb_status = "checking…"

    def work(job):
        c = api()
        # A new workbench takes 10 minutes or more to start and import the project.
        deadline = time.time() + 45 * 60
        while True:
            rev, where = c.readiness(wb)
            if rev:
                return rev
            job.step = where   # e.g. starting, settling, validation running
            if time.time() > deadline:
                raise client.PipelineError(f"The workbench isn't ready after 45 minutes ({where}).")
            time.sleep(5)

    def done(rev):
        if S.wb != wb:
            return
        S.rev = rev
        S.wb_status = f"ready at revision {rev}"
        S.tree[""] = [(root, True) for root in ("Assets", "Packages", "ProjectSettings")]
        load_folder("Assets")
        load_changes()

    def failed(e):
        if S.wb == wb:
            S.wb_status = str(e)
        say("ERROR", f"Workbench {wb[:8]}: {e}")

    run(f"Open workbench {wb[:8]}", work, done, failed)


def load_changes():
    """The picked workbench's pending changes and recent revisions (the Changes panel and the Publish dialog)."""
    wb = S.wb
    if not wb:
        return

    def work(job):
        c = api()
        return c.pending_changes(wb), c.revisions(wb, 10)

    def done(result):
        if S.wb == wb:
            S.pending, S.history = result[0], result[1].get("revisions") or []

    run(f"Changes on {wb[:8]}", work, done, lambda e: say("ERROR", f"Couldn't read workbench {wb[:8]}'s changes: {e}"))


def reload_workbenches(then=None):
    """List the workbenches again (after one is made, updated or deleted), then call then()."""
    def work(job):
        c = api()
        return c.branches(), c.workbenches()

    def done(result):
        (S.branches, S.heads), S.workbenches = result
        if then:
            then()

    run("List workbenches", work, done)


def load_folder(folder):
    if folder in S.loading:
        return
    S.loading.add(folder)
    wb, rev = S.wb, S.rev

    def done(entries):
        S.loading.discard(folder)
        if (S.wb, S.rev) == (wb, rev):
            S.tree[folder] = entries

    def failed(e):
        S.loading.discard(folder)
        say("ERROR", f"Couldn't list {folder}: {e}")

    run(f"List {folder}", lambda job: api().tree(wb, rev, folder), done, failed)


def refresh_tree():
    """Reload the open folders (after a push, the tree is read at the new revision)."""
    S.tree = {"": [(r, True) for r in ("Assets", "Packages", "ProjectSettings")]}
    for folder in sorted(S.expanded, key=len):
        load_folder(folder)


class UNITY_PIPELINE_OT_connect(bpy.types.Operator):
    bl_idname = "unity_pipeline.connect"
    bl_label = "Connect"
    bl_description = "Connect to Pipeline Explorer (which holds your token) and list the branches and workbenches"

    def execute(self, context):
        connect()
        return {"FINISHED"}


class UNITY_PIPELINE_OT_pick_branch(bpy.types.Operator):
    bl_idname = "unity_pipeline.pick_branch"
    bl_label = "Branch"
    bl_description = "Work on this branch (through its newest workbench)"
    branch: StringProperty()

    def execute(self, context):
        pick_branch(self.branch)
        return {"FINISHED"}


class UNITY_PIPELINE_OT_pick_workbench(bpy.types.Operator):
    bl_idname = "unity_pipeline.pick_workbench"
    bl_label = "Workbench"
    bl_description = "Read the project through this workbench"
    workbench: StringProperty()

    def execute(self, context):
        picks = remembered()
        picks[S.branch] = self.workbench
        prefs().picked = json.dumps(picks)
        pick_workbench(self.workbench)
        return {"FINISHED"}


class UNITY_PIPELINE_OT_open_explorer(bpy.types.Operator):
    bl_idname = "unity_pipeline.open_explorer"
    bl_label = "Open Pipeline Explorer"
    bl_description = "Open Pipeline Explorer in your browser (to paste a token, create a workbench, or see every call)"

    def execute(self, context):
        webbrowser.open(prefs().server)
        return {"FINISHED"}


# ── the tree ────────────────────────────────────────────────────────────────


class UNITY_PIPELINE_OT_toggle(bpy.types.Operator):
    bl_idname = "unity_pipeline.toggle"
    bl_label = "Open or close the folder"
    bl_description = "Open or close this folder"
    path: StringProperty()

    def execute(self, context):
        if self.path in S.expanded:
            S.expanded.discard(self.path)
        else:
            S.expanded.add(self.path)
            if self.path not in S.tree:
                load_folder(self.path)
        redraw()
        return {"FINISHED"}


class UNITY_PIPELINE_OT_select(bpy.types.Operator):
    bl_idname = "unity_pipeline.select"
    bl_label = "Select"
    bl_description = "Select this file. Double-click, or press Open in Blender below, to open it"
    path: StringProperty()

    def invoke(self, context, event):
        # A second click on the selected file opens it.
        if S.selected == self.path and formats.can_open(self.path):
            bpy.ops.unity_pipeline.open("INVOKE_DEFAULT", path=self.path)
            return {"FINISHED"}
        return self.execute(context)

    def execute(self, context):
        path, wb, rev = self.path, S.wb, S.rev
        S.selected, S.selected_info, S.refs = path, None, None

        def work(job):
            c = api()
            info = c.asset(wb, rev, path)
            refs = []
            if info.get("guid"):
                job.step = "reading its references"
                try:
                    refs = c.references(wb, info["guid"])
                except client.PipelineError:
                    refs = None   # shown as unknown; the asset itself still reads
            return info, refs

        def done(result):
            if S.selected == path:
                S.selected_info, S.refs = result

        run(f"Read {os.path.basename(path)}", work, done,
            lambda e: say("ERROR", f"Couldn't read {os.path.basename(path)}: {e}"))
        return {"FINISHED"}


# ── opening an asset ────────────────────────────────────────────────────────


def ui_context():
    """A window with a 3D view, for running import operators from a timer."""
    for win in bpy.context.window_manager.windows:
        for area in win.screen.areas:
            if area.type == "VIEW_3D":
                region = next((r for r in area.regions if r.type == "WINDOW"), None)
                return win, dict(window=win, area=area, region=region)
    win = bpy.context.window_manager.windows[0]
    return win, dict(window=win)


def session(scene):
    s = scene.get(SESSION_KEY)
    return dict(s) if s else None


def find_scene(path, wb):
    return next((sc for sc in bpy.data.scenes if (s := session(sc)) and s["path"] == path and s["wb"] == wb), None)


def cache_root():
    return prefs().cache_dir or os.path.join(tempfile.gettempdir(), "unity_pipeline_blender")


def open_asset(path, replace=None):
    wb, rev, branch = S.wb, S.rev, S.branch
    name = os.path.basename(path)
    ext = formats.ext_of(path)

    def work(job):
        c = api()
        job.step = "finding the asset"
        info = c.asset(wb, rev, path)
        size = (info.get("info") or {}).get("size")
        job.step = f"downloading{f' {size / 1048576:.1f} MB' if size else ''}"
        data = c.download(wb, rev, path)
        file = client.cache_path(cache_root(), wb, rev, path)
        os.makedirs(os.path.dirname(file), exist_ok=True)
        with open(file, "wb") as f:
            f.write(data)
        return info, file

    def done(result):
        info, file = result
        win, override = ui_context()
        title = f"{name} · {branch}"
        if ext == ".blend":
            scene = formats.open_blend(file, title)
            win.scene = scene
        else:
            scene = bpy.data.scenes.new(title)
            win.scene = scene
            with bpy.context.temp_override(**override):
                formats.import_file(file, ext)
        scene[SESSION_KEY] = {
            "path": path, "wb": wb, "rev": str(rev), "branch": branch or "", "ext": ext,
            "guid": info.get("guid") or "", "hash": (info.get("info") or {}).get("fileHash") or "", "file": file,
        }
        if replace and replace in bpy.data.scenes and bpy.data.scenes[replace] != scene:
            bpy.data.scenes.remove(bpy.data.scenes[replace])
        count = len(scene.objects)
        say("OK", f"Opened {name} from {branch} (revision {rev}) in scene “{scene.name}”: {count} object{'s' if count != 1 else ''}")

    run(f"Open {name}", work, done, lambda e: say("ERROR", f"Couldn't open {name}: {e}"))


class UNITY_PIPELINE_OT_open(bpy.types.Operator):
    bl_idname = "unity_pipeline.open"
    bl_label = "Open in Blender"
    bl_description = "Download the asset at the workbench's revision and open it in a scene of its own"
    path: StringProperty()

    @classmethod
    def poll(cls, context):
        return S.wb and S.rev

    def execute(self, context):
        path = self.path or S.selected
        if not path or not formats.can_open(path):
            self.report({"ERROR"}, "Pick a file Blender can open (" + ", ".join(sorted(formats.LABELS)) + ")")
            return {"CANCELLED"}
        existing = find_scene(path, S.wb)
        if existing and session(existing)["rev"] == str(S.rev):
            context.window.scene = existing
            say("INFO", f"{os.path.basename(path)} is already open in scene “{existing.name}”. Use Reopen to discard your changes.")
            return {"FINISHED"}
        open_asset(path)
        return {"FINISHED"}


class UNITY_PIPELINE_OT_reopen(bpy.types.Operator):
    bl_idname = "unity_pipeline.reopen"
    bl_label = "Reopen"
    bl_description = "Discard the changes in this scene and open the asset again at the workbench's current revision"

    @classmethod
    def poll(cls, context):
        return session(context.scene) and S.wb == session(context.scene)["wb"] and S.rev

    def invoke(self, context, event):
        return context.window_manager.invoke_confirm(self, event, title="Reopen from Pipeline?",
                                                     message="Your changes in this scene are discarded.", confirm_text="Reopen")

    def execute(self, context):
        s = session(context.scene)
        if s.get("readonly"):
            open_preview(s["path"], s["guid"], replace=context.scene.name)
        else:
            open_asset(s["path"], replace=context.scene.name)
        return {"FINISHED"}


# ── pushing it back ─────────────────────────────────────────────────────────


class Conflict(client.PipelineError):
    pass


class ValidationFailed(client.PipelineError):
    """A pushed revision that didn't validate, with what Pipeline said went wrong."""

    def __init__(self, revision, lines):
        super().__init__(f"Revision {revision} failed validation in Pipeline"
                         + (f": {lines[0]}" if lines else "") + (f" (+{len(lines) - 1} more in Changes)" if len(lines) > 1 else ""))
        self.revision = revision
        self.lines = lines


def why_failed(c, wb, revision):
    """The validation's diagnostics for a revision, else the revision's own error."""
    try:
        lines = client.describe_problems(c.validation(wb, revision) or {})
    except client.PipelineError as e:
        lines = [f"(couldn't read the validation: {e})"]
    if not lines:
        try:
            r = next((r for r in c.revisions(wb, 10).get("revisions") or [] if str(r.get("revision")) == str(revision)), {})
            if r.get("error"):
                lines = client.describe_problems({"error": r["error"]})
        except client.PipelineError:
            pass
    return lines


class UNITY_PIPELINE_OT_push(bpy.types.Operator):
    bl_idname = "unity_pipeline.push"
    bl_label = "Push to workbench"
    bl_description = ("Export this scene in the asset's format and overwrite the asset in the workbench it came from, "
                      "as a new workbench revision (git isn't changed). Its .meta (and GUID) stay, so references in Unity keep working")

    message: StringProperty(name="Message", description="Describes the new revision")
    overwrite: BoolProperty(name="Overwrite newer changes",
                            description="Push even if the asset changed on the workbench after you opened it")

    @classmethod
    def poll(cls, context):
        s = session(context.scene)
        if not s:
            cls.poll_message_set("This scene wasn't opened from Pipeline")
            return False
        if s.get("readonly"):
            cls.poll_message_set("This is a glTF preview of a Unity asset: it can't be pushed back")
            return False
        if any(j.label.startswith("Push") for j in S.jobs.values()):
            cls.poll_message_set("A push is already running")
            return False
        return True

    def invoke(self, context, event):
        s = session(context.scene)
        self.message = f"Blender: update {os.path.basename(s['path'])}"
        self.overwrite = False
        return context.window_manager.invoke_props_dialog(self, width=460, title=f"Push to workbench {s['wb'][:8]} ({s['branch']})",
                                                          confirm_text="Push")

    def draw(self, context):
        s = session(context.scene)
        col = self.layout.column()
        col.label(text=s["path"], icon="FILE_3D")
        col.label(text=f"Overwrites it in workbench {s['wb'][:8]} (on {s['branch']}) as a new revision.")
        col.label(text=f"Exports {len(context.scene.objects)} objects from this scene as {formats.LABELS[s['ext']]}.")
        col.separator()
        col.prop(self, "message")
        col.prop(self, "overwrite")

    def execute(self, context):
        scene = context.scene
        s = session(scene)
        name = os.path.basename(s["path"])
        out_dir = os.path.join(cache_root(), "push", str(int(time.time() * 1000)))
        os.makedirs(out_dir, exist_ok=True)
        out = os.path.join(out_dir, name)
        try:
            formats.export_scene(scene, out, s["ext"])
            with open(out, "rb") as f:
                data = f.read()
        except Exception as e:
            self.report({"ERROR"}, f"Couldn't export {name}: {e}")
            return {"CANCELLED"}
        message, overwrite = self.message.strip() or None, self.overwrite

        def work(job):
            c = api()
            wb, path = s["wb"], s["path"]
            job.step = "checking the workbench"
            current, where = c.readiness(wb)
            if not current:
                raise client.PipelineError(f"The workbench isn't ready to take changes ({where}). Try again when it is.")
            if current != s["rev"] and not overwrite:
                try:
                    now = c.asset(wb, current, path)
                except client.PipelineError:
                    now = None
                if now and (now.get("info") or {}).get("fileHash") not in (None, s["hash"]):
                    raise Conflict(f"{name} changed on the workbench after you opened it (you have revision {s['rev']}, "
                                   f"it's at {current}). Reopen it, or push again with “Overwrite newer changes”.")
            job.step = f"uploading {len(data) / 1048576:.1f} MB"
            revision = c.upload(wb, current, path, data, message)
            deadline = time.time() + 20 * 60
            while True:
                job.step = f"revision {revision} is validating (about a minute)"
                try:
                    settled, where = c.readiness(wb)
                except client.PipelineError as e:
                    if "Validation failed" in str(e):
                        raise ValidationFailed(revision, why_failed(c, wb, revision)) from None
                    raise
                if settled and client.newer_or_same(settled, revision):
                    break
                if time.time() > deadline:
                    raise client.PipelineError(f"Revision {revision} was committed but hasn't validated after 20 minutes ({where}).")
                time.sleep(4)
            job.step = "reading it back"
            info = c.asset(wb, settled, path)
            return settled, info

        def done(result):
            settled, info = result
            sc = find_scene(s["path"], s["wb"])
            if sc:
                sess = session(sc)
                sess.update(rev=str(settled), hash=(info.get("info") or {}).get("fileHash") or "")
                sc[SESSION_KEY] = sess
            if S.wb == s["wb"]:
                S.rev = settled
                S.wb_status = f"ready at revision {settled}"
                refresh_tree()
            say("OK", f"Pushed {name} to workbench {s['wb'][:8]} ({s['branch']}): revision {settled}")
            if S.wb == s["wb"]:
                S.problems = None
                load_changes()

        def failed(e):
            if isinstance(e, ValidationFailed) and S.wb == s["wb"]:
                S.problems = (e.revision, e.lines)
                load_changes()
            say("ERROR", f"Push {name}: {e}")

        run(f"Push {name}", work, done, failed)
        self.report({"INFO"}, f"Pushing {name} to workbench {s['wb'][:8]} ({s['branch']})…")
        return {"FINISHED"}


CHANGE_ICON = {"added": "ADD", "modified": "GREASEPENCIL", "removed": "REMOVE"}


class UNITY_PIPELINE_OT_publish(bpy.types.Operator):
    bl_idname = "unity_pipeline.publish"
    bl_label = "Publish to git"
    bl_description = ("Push the workbench's changes to the git branch it was made from. Pipeline pushes with "
                      "its own git token; if it can't push to the branch, the commit lands on a draft branch")

    message: StringProperty(name="Commit message")

    @classmethod
    def poll(cls, context):
        if not (S.wb and S.rev):
            cls.poll_message_set("Pick a workbench that's ready first")
            return False
        if any(j.label.startswith("Publish") for j in S.jobs.values()):
            cls.poll_message_set("A publish is already running")
            return False
        return True

    def branch(self):
        w = next((w for w in S.workbenches if w["workbenchId"] == S.wb), {})
        return w.get("gitBranch")

    def invoke(self, context, event):
        if not self.branch():
            self.report({"ERROR"}, f"Can't tell which git branch workbench {S.wb[:8]} was made from, so it isn't published from here")
            return {"CANCELLED"}
        self.message = f"Publish from Pipeline workbench {S.wb[:8]}"
        load_changes()   # the dialog lists them; they come in while it's open
        return context.window_manager.invoke_props_dialog(self, width=480, title=f"Publish workbench {S.wb[:8]} to {self.branch()}?",
                                                          confirm_text="Publish")

    def draw(self, context):
        col = self.layout.column()
        col.label(text=f"Pushes this workbench's changes (revision {S.rev}) to {self.branch()} on GitHub.")
        col.label(text="Pipeline pushes with its own git token, not your git identity.")
        col.label(text="If it can't push to the branch, the commit lands on a draft branch.")
        col.label(text="It can take a few minutes.")
        col.separator()
        if S.pending is None:
            col.label(text="Reading the pending changes…", icon="SORTTIME")
        elif not S.pending:
            col.label(text="No pending changes: nothing to publish.", icon="INFO")
        else:
            col.label(text=f"{len(S.pending)} pending change{'s' if len(S.pending) != 1 else ''}:")
            box = col.box().column(align=True)
            for ch in S.pending[:12]:
                box.label(text=f"{ch.get('kind', '?')}  {ch.get('path', '')}", icon=CHANGE_ICON.get(ch.get("kind"), "DOT"))
            if len(S.pending) > 12:
                box.label(text=f"… and {len(S.pending) - 12} more")
        col.separator()
        col.prop(self, "message")

    def execute(self, context):
        wb, branch, message = S.wb, self.branch(), self.message.strip() or None

        def work(job):
            job.step = f"publishing to {branch} (a few minutes)"
            return api().publish(wb, message)

        def done(r):
            before, after = r.get("headBefore"), r.get("headAfter")
            if r.get("publishedRevision") == "":
                say("INFO", f"Nothing to publish: workbench {wb[:8]} has no changes since it was made from {branch}.")
            elif r.get("outcome") == "drafted":
                drafts = ", ".join(r.get("newBranches") or [])
                say("OK", f"Published to a draft branch{f' ({drafts})' if drafts else ''}, not {branch}. Merge it on GitHub.")
            elif after and after != before:
                say("OK", f"Published revision {r.get('publishedRevision') or '?'}: {branch} is now at {after[:7]} (was {(before or '?')[:7]})")
            else:
                say("INFO", f"Published, but {branch} didn't move (still {(before or '?')[:7]}): nothing new to publish?")
            if S.wb == wb:
                load_changes()

        def failed(e):
            text = str(e)
            if any(k in text for k in ("could not read Username", "Authentication failed", "Permission denied")):
                say("ERROR", f"Pipeline couldn't push to {branch}: it has no git credentials for this repository (the "
                             "workbench was made from its public URL, without a VCS connection). Nothing changed on GitHub.")
            else:
                say("ERROR", f"Publish to {branch}: {text}")

        run(f"Publish {wb[:8]}", work, done, failed)
        return {"FINISHED"}


# ── making, updating and deleting workbenches ───────────────────────────────


def repository():
    """The git repository the project's workbenches track (None: Pipeline Explorer's configured one)."""
    return next((w["upstreamRepository"] for w in S.workbenches if w.get("upstreamRepository")), None)


def _norm(url):
    return (url or "").lower().removesuffix("/").removesuffix(".git")


_vcs_items = []   # Blender needs the enum's strings kept alive


def vcs_items(self, context):
    _vcs_items[:] = [("NONE", "None (can't publish to git)", "The workbench can't push back to git without a VCS connection")]
    for c in S.vcs:
        cid = c.get("id") or ""
        label = f"{c.get('name') or cid[:8]} ({c.get('gitProvider') or c.get('type') or 'git'})"
        _vcs_items.append((cid, label, f"{c.get('url') or ''} · {cid}"))
    return _vcs_items


class UNITY_PIPELINE_OT_new_workbench(bpy.types.Operator):
    bl_idname = "unity_pipeline.new_workbench"
    bl_label = "New workbench"
    bl_description = ("Make a workbench from the branch's latest commit. It starts the project service if needed, then "
                      "imports and validates the project (10 minutes or more the first time)")

    name: StringProperty(name="Name", description="Empty: Pipeline names it wb-{id}")
    vcs: EnumProperty(name="VCS connection", items=vcs_items,
                      description="The git connection Publish to git pushes with. Without one the workbench can't publish")

    @classmethod
    def poll(cls, context):
        if not (S.connected and S.branch):
            cls.poll_message_set("Connect and pick a branch first")
            return False
        if any(j.label.startswith("New workbench") for j in S.jobs.values()):
            cls.poll_message_set("A workbench is already being made")
            return False
        return True

    def invoke(self, context, event):
        self.name = f"{S.branch}-{time.strftime('%b-%d').lower()}-blender"
        repo = _norm(repository())
        match = next((c for c in S.vcs if repo and _norm(c.get("url")) == repo), None)
        if match:
            self.vcs = match["id"]
        return context.window_manager.invoke_props_dialog(self, width=460, title=f"New workbench on {S.branch}",
                                                          confirm_text="Create")

    def draw(self, context):
        col = self.layout.column()
        col.label(text=f"Starts from {S.branch}'s latest commit ({(S.heads.get(S.branch) or '?')[:7]}).")
        col.label(text="It doesn't follow later pushes: use Update from git for those.")
        col.separator()
        col.prop(self, "name")
        col.prop(self, "vcs")
        if not S.vcs:
            col.label(text="The project has no VCS connection: the workbench won't publish.", icon="INFO")

    def execute(self, context):
        branch, name = S.branch, self.name.strip() or None
        vcs = None if self.vcs == "NONE" else self.vcs
        repo, known = repository(), {w["workbenchId"] for w in S.workbenches}

        def work(job):
            c = api()
            job.step = "checking the project service"
            svc = c.service(branch)
            if not svc.get("isReady"):
                c.start_service(branch)
                deadline = time.time() + 15 * 60
                while not svc.get("isReady"):
                    if time.time() > deadline:
                        raise client.PipelineError(f"The project service didn't start in 15 minutes ({svc.get('summary')}).")
                    job.step = f"starting the project service: {svc.get('summary') or svc.get('status')}"
                    time.sleep(5)
                    svc = c.service(branch)
            job.step = "creating it"
            return c.create_workbench(branch, name, vcs, repo)

        def done(w):
            wb = w["workbenchId"]
            if wb in known:
                say("ERROR", f"Pipeline handed back the existing workbench {wb[:8]} instead of making a new one. "
                             "Delete it, then try again.")
                return
            S.workbenches.append(w)
            if S.branch == branch:
                picks = remembered()
                picks[branch] = wb
                prefs().picked = json.dumps(picks)
                pick_workbench(wb)
            say("OK", f"Made workbench {name or wb[:8]} on {branch} from {(w.get('upstreamRevision') or '?')[:7]}. "
                      "It's importing the project now.")

        run(f"New workbench on {branch}", work, done, lambda e: say("ERROR", f"New workbench on {branch}: {e}"))
        return {"FINISHED"}


def workbench_free(cls):
    if not S.wb:
        cls.poll_message_set("Pick a workbench first")
        return False
    if any(j.label.split(" ")[0] in ("Push", "Publish", "Update", "Delete") for j in S.jobs.values()):
        cls.poll_message_set("Wait for the running push, publish, update or delete")
        return False
    return True


class UNITY_PIPELINE_OT_sync(bpy.types.Operator):
    bl_idname = "unity_pipeline.sync"
    bl_label = "Update from git"
    bl_description = "Bring the branch's latest commit into this workbench. It validates again after (a few minutes)"

    @classmethod
    def poll(cls, context):
        return workbench_free(cls)

    def invoke(self, context, event):
        w = S.current() or {}
        branch = w.get("gitBranch") or S.branch
        return context.window_manager.invoke_confirm(
            self, event, title=f"Update workbench {S.wb[:8]} from {branch}?", confirm_text="Update",
            message=f"It's at {(w.get('upstreamRevision') or '?')[:7]}; {branch} is at {(S.heads.get(branch) or '?')[:7]}.")

    def execute(self, context):
        wb = S.wb

        def work(job):
            job.step = "updating from git (can take minutes)"
            return api().sync(wb)

        def done(r):
            before, after = (r.get("commitBefore") or "")[:7], (r.get("commitAfter") or "")[:7]
            if after and after != before:
                say("OK", f"Updated workbench {wb[:8]} from {r.get('gitBranch') or 'git'}: {before or '?'} → {after}. It validates again now.")
            else:
                say("INFO", f"Workbench {wb[:8]} is already at {r.get('gitBranch') or 'its branch'}'s latest commit ({after or before or '?'}).")
            reload_workbenches(lambda: pick_workbench(wb) if S.wb == wb else None)

        run(f"Update {wb[:8]} from git", work, done, lambda e: say("ERROR", f"Update {wb[:8]} from git: {e}"))
        return {"FINISHED"}


class UNITY_PIPELINE_OT_delete_workbench(bpy.types.Operator):
    bl_idname = "unity_pipeline.delete_workbench"
    bl_label = "Delete workbench"
    bl_description = "Delete this workbench in Pipeline, with its revisions and any changes not published to git"

    @classmethod
    def poll(cls, context):
        return workbench_free(cls)

    def invoke(self, context, event):
        n = len(S.pending or [])
        lost = f" Its {n} pending change{'s' if n != 1 else ''} not published to git are lost." if n else ""
        return context.window_manager.invoke_confirm(
            self, event, title=f"Delete workbench {S.wb[:8]}?", confirm_text="Delete", icon="WARNING",
            message=f"This can't be undone.{lost} Scenes opened from it stay, but can't be pushed.")

    def execute(self, context):
        wb = S.wb

        def done(_):
            S.workbenches = [w for w in S.workbenches if w["workbenchId"] != wb]
            picks = {b: w for b, w in remembered().items() if w != wb}
            prefs().picked = json.dumps(picks)
            if S.wb == wb:
                S.wb = None
                pick_branch(S.branch)
            say("OK", f"Deleted workbench {wb[:8]}.")

        run(f"Delete {wb[:8]}", lambda job: api().delete_workbench(wb), done,
            lambda e: say("ERROR", f"Delete workbench {wb[:8]}: {e}"))
        return {"FINISHED"}


class UNITY_PIPELINE_OT_refresh_changes(bpy.types.Operator):
    bl_idname = "unity_pipeline.refresh_changes"
    bl_label = "Refresh changes"
    bl_description = "Read the workbench's pending changes and recent revisions again"

    @classmethod
    def poll(cls, context):
        return bool(S.wb)

    def execute(self, context):
        load_changes()
        return {"FINISHED"}


class UNITY_PIPELINE_OT_dismiss_problems(bpy.types.Operator):
    bl_idname = "unity_pipeline.dismiss_problems"
    bl_label = "Dismiss"
    bl_description = "Hide the failed validation's diagnostics"

    def execute(self, context):
        S.problems = None
        redraw()
        return {"FINISHED"}


# ── previews of assets Blender can't open ───────────────────────────────────


def open_preview(path, guid, replace=None):
    """Pipeline's glTF of the asset (a prefab, say), in a scene of its own. Read-only: it can't be pushed back."""
    wb, rev, branch = S.wb, S.rev, S.branch
    name = os.path.basename(path)

    def work(job):
        job.step = "Pipeline is making the glTF (minutes the first time)"
        data = api().preview_3d(wb, guid)
        file = client.cache_path(cache_root(), wb, rev, path) + ".preview.glb"
        os.makedirs(os.path.dirname(file), exist_ok=True)
        with open(file, "wb") as f:
            f.write(data)
        return file

    def done(file):
        win, override = ui_context()
        scene = bpy.data.scenes.new(f"{name} (preview) · {branch}")
        win.scene = scene
        with bpy.context.temp_override(**override):
            formats.import_file(file, ".glb")
        scene[SESSION_KEY] = {"path": path, "wb": wb, "rev": str(rev), "branch": branch or "", "ext": ".glb",
                              "guid": guid, "hash": "", "file": file, "readonly": True}
        if replace and replace in bpy.data.scenes and bpy.data.scenes[replace] != scene:
            bpy.data.scenes.remove(bpy.data.scenes[replace])
        count = len(scene.objects)
        say("OK", f"Opened a glTF preview of {name} (read-only) in scene “{scene.name}”: {count} object{'s' if count != 1 else ''}")

    run(f"Preview {name}", work, done, lambda e: say("ERROR", f"Couldn't preview {name}: {e}"))


class UNITY_PIPELINE_OT_open_preview(bpy.types.Operator):
    bl_idname = "unity_pipeline.open_preview"
    bl_label = "Open preview (glTF)"
    bl_description = ("Open Pipeline's glTF of this asset (prefabs and other assets Blender can't open) in a scene of "
                      "its own, to look at. Read-only: it can't be pushed back. The first time can take minutes")

    @classmethod
    def poll(cls, context):
        a = S.selected_info
        if not (S.wb and S.rev and a and a.get("guid")):
            cls.poll_message_set("Pick an asset (with a GUID) first")
            return False
        if any(j.label == f"Preview {os.path.basename(S.selected)}" for j in S.jobs.values()):
            cls.poll_message_set("Its preview is already being made")
            return False
        return True

    def execute(self, context):
        open_preview(S.selected, S.selected_info["guid"])
        return {"FINISHED"}


_thumbs = None   # bpy.utils.previews collection, made on first use


def free_thumbs():
    """On unregister: release the loaded thumbnails."""
    global _thumbs
    if _thumbs is not None:
        bpy.utils.previews.remove(_thumbs)
        _thumbs = None
    S.thumbs.clear()


class UNITY_PIPELINE_OT_thumbnail(bpy.types.Operator):
    bl_idname = "unity_pipeline.thumbnail"
    bl_label = "Show thumbnail"
    bl_description = "Show Pipeline's image of this asset. Pipeline makes it on demand: the first time can take minutes"

    @classmethod
    def poll(cls, context):
        a = S.selected_info
        if not (S.wb and S.rev and a and a.get("guid")):
            cls.poll_message_set("Pick an asset (with a GUID) first")
            return False
        if any(j.label.startswith("Thumbnail ") for j in S.jobs.values()):
            cls.poll_message_set("A thumbnail is already being made")
            return False
        return True

    def execute(self, context):
        wb, rev, path, guid = S.wb, S.rev, S.selected, S.selected_info["guid"]
        key = (wb, str(rev), guid)

        def work(job):
            c = api()
            env = next((e.get("environmentId") for e in c.environments(wb)), None) or "webgl"
            job.step = "Pipeline is making it (minutes the first time)"
            data, ctype = c.thumbnail(wb, env, rev, guid)
            if not data:
                return None
            ext = ".jpg" if "jpeg" in (ctype or "") else ".png"
            file = client.cache_path(cache_root(), wb, rev, path) + ".thumb" + ext
            os.makedirs(os.path.dirname(file), exist_ok=True)
            with open(file, "wb") as f:
                f.write(data)
            return file

        def done(file):
            global _thumbs
            if not file:
                S.thumbs[key] = 0
                say("INFO", f"Pipeline has no image for {os.path.basename(path)}.")
                return
            if _thumbs is None:
                _thumbs = bpy.utils.previews.new()
            name = "|".join(key)
            icon = _thumbs[name] if name in _thumbs else _thumbs.load(name, file, "IMAGE")
            _ = icon.icon_size[:]   # loads it now, not on first draw
            S.thumbs[key] = icon.icon_id

        run(f"Thumbnail {os.path.basename(path)}", work, done,
            lambda e: say("ERROR", f"Thumbnail of {os.path.basename(path)}: {e}"))
        return {"FINISHED"}


classes = (
    UNITY_PIPELINE_OT_connect, UNITY_PIPELINE_OT_pick_branch, UNITY_PIPELINE_OT_pick_workbench,
    UNITY_PIPELINE_OT_open_explorer, UNITY_PIPELINE_OT_toggle, UNITY_PIPELINE_OT_select,
    UNITY_PIPELINE_OT_open, UNITY_PIPELINE_OT_reopen, UNITY_PIPELINE_OT_push, UNITY_PIPELINE_OT_publish,
    UNITY_PIPELINE_OT_new_workbench, UNITY_PIPELINE_OT_sync, UNITY_PIPELINE_OT_delete_workbench,
    UNITY_PIPELINE_OT_refresh_changes, UNITY_PIPELINE_OT_dismiss_problems, UNITY_PIPELINE_OT_open_preview,
    UNITY_PIPELINE_OT_thumbnail,
)
