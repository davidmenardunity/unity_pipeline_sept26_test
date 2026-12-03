"""HTTP calls to Pipeline Explorer's local server, which holds the bearer token and calls Pipeline.

No bpy here: these run on worker threads, and the module can be tried from a plain Python prompt.
"""

import json
import os
import urllib.error
import urllib.parse
import urllib.request
import uuid

DEFAULT_SERVER = "http://127.0.0.1:5280"


class PipelineError(Exception):
    """A failed call, with the server's message (and Pipeline's error code when there is one)."""

    def __init__(self, message, status=None, code=None):
        super().__init__(message)
        self.status = status
        self.code = code


class Client:
    def __init__(self, server=DEFAULT_SERVER, timeout=120):
        self.server = server.rstrip("/")
        self.timeout = timeout

    # ── plumbing ─────────────────────────────────────────────────────────

    def _request(self, method, path, query=None, body=None, headers=None, timeout=None):
        url = self.server + path
        if query:
            url += "?" + urllib.parse.urlencode({k: v for k, v in query.items() if v is not None})
        req = urllib.request.Request(url, data=body, method=method,
                                     headers={"X-Pipeline-Explorer": "1", "X-Op": "blender", **(headers or {})})
        try:
            with urllib.request.urlopen(req, timeout=timeout or self.timeout) as res:
                return res.status, res.headers.get("Content-Type", ""), res.read()
        except urllib.error.HTTPError as e:
            raw = e.read()
            try:
                info = json.loads(raw)
            except ValueError:
                info = {}
            msg = info.get("error") or f"HTTP {e.code}"
            if info.get("vpn"):
                msg += " (connect to the corporate VPN)"
            if info.get("code") == "revision_not_validated":
                msg += " (Pipeline is still producing this; try again in a minute)"
            raise PipelineError(msg, e.code, info.get("code")) from None
        except urllib.error.URLError as e:
            raise PipelineError(
                f"Can't reach Pipeline Explorer at {self.server} ({e.reason}). Start it with: "
                "dotnet run --project Tools/PipelineExplorer") from None
        except TimeoutError:
            raise PipelineError(f"Pipeline Explorer didn't answer within {timeout or self.timeout} s.") from None

    def _json(self, method, path, query=None, payload=None, timeout=None):
        body = json.dumps(payload).encode() if payload is not None else None
        headers = {"Content-Type": "application/json"} if body is not None else None
        _, _, raw = self._request(method, path, query, body, headers, timeout)
        return json.loads(raw) if raw else None

    def _rev(self, wb, rev):
        return f"/api/workbenches/{wb}/revisions/{urllib.parse.quote(str(rev), safe='')}"

    # ── what the add-on uses ─────────────────────────────────────────────

    def config(self):
        """Org, project, branch, and whether there's a usable token."""
        return self._json("GET", "/api/config")

    def branches(self):
        """(branch names, {branch: its latest commit})."""
        r = self._json("GET", "/api/branches")
        return r.get("branches", []), r.get("heads") or {}

    def workbenches(self):
        return self._json("GET", "/api/workbenches")

    def readiness(self, wb):
        """(settled revision or None, a short description of where the workbench stands)."""
        r = self._json("GET", f"/api/workbenches/{wb}")
        v = (r.get("workbench") or {}).get("validation") or {}
        rd = r.get("readiness") or {}
        if (r.get("workbench") or {}).get("state") == "failed":
            raise PipelineError("The workbench failed to start in Pipeline. Delete it and make a new one.")
        if v.get("status") == "failed":
            err = v.get("error") or {}
            raise PipelineError(f"Validation failed: {err.get('category', '')} {err.get('message', '')}".strip())
        if rd.get("readiness") == "settled" and rd.get("settledRevision"):
            return rd["settledRevision"], f"ready at revision {rd['settledRevision']}"
        if rd.get("readiness") == "starting":
            return None, "starting (Pipeline is making the workbench and importing the project)"
        if r.get("readinessError"):
            return None, f"unknown ({r['readinessError']})"
        return None, f"{rd.get('readiness') or 'unknown'}, validation {v.get('status') or '?'}"

    def tree(self, wb, rev, folder):
        """One folder level: [(path, is_folder)], folders first."""
        entries = self._json("GET", self._rev(wb, rev) + "/tree", {"path": folder}).get("entries", [])
        out = [(e["path"].lstrip("/"), bool(e.get("isFolder"))) for e in entries]
        out = [e for e in out if e[0] != folder]
        return sorted(out, key=lambda e: (not e[1], e[0].lower()))

    def asset(self, wb, rev, path):
        """{path, guid, info: {size, fileHash, metafileHash, …}}."""
        return self._json("GET", self._rev(wb, rev) + "/asset", {"path": path})

    def download(self, wb, rev, path):
        _, _, raw = self._request("GET", self._rev(wb, rev) + "/file", {"path": path}, timeout=300)
        return raw

    def upload(self, wb, rev, path, data, message=None):
        """Overwrite (or add) one file as a new revision of the workbench. Returns the new revision."""
        folder, name = path.rsplit("/", 1)
        boundary = uuid.uuid4().hex
        body = b"".join([
            f"--{boundary}\r\n".encode(),
            f'Content-Disposition: form-data; name="files"; filename="{name}"\r\n'.encode(),
            b"Content-Type: application/octet-stream\r\n\r\n",
            data,
            f"\r\n--{boundary}--\r\n".encode(),
        ])
        _, _, raw = self._request("POST", self._rev(wb, rev) + "/files",
                                  {"folder": folder, "message": message}, body,
                                  {"Content-Type": f"multipart/form-data; boundary={boundary}"}, timeout=600)
        return json.loads(raw)["revision"]

    def publish(self, wb, message=None):
        """Push the workbench's changes to the git branch it was made from. Can take minutes.

        Returns {outcome: published|drafted|…, gitBranch, headBefore, headAfter, newBranches, response}.
        """
        return self._json("POST", f"/api/workbenches/{wb}/publish", payload={"message": message}, timeout=20 * 60)

    # ── workbenches ──────────────────────────────────────────────────────

    def service(self, branch=None):
        """The project service's status: {status, isReady, isStarting, summary, …}."""
        return self._json("GET", "/api/service", {"branch": branch})

    def start_service(self, branch=None):
        """Ask the project service to start (doesn't wait); poll service() after."""
        return self._json("POST", "/api/service/start", {"branch": branch, "wait": "false"})

    def vcs_connections(self):
        """[{id, name, …}]: the git connections a new workbench can use to publish."""
        return self._json("GET", "/api/vcs-connections") or []

    def create_workbench(self, branch, name=None, vcs_connection_id=None, repository=None):
        """A new workbench from the branch's latest commit. Returns it (workbenchId, state, gitBranch, …).
        The project service must be running (service(), start_service()). It takes minutes to settle: poll
        readiness(). repository: None for Pipeline Explorer's configured one."""
        return self._json("POST", "/api/workbenches", payload={
            "branch": branch, "name": name or None, "vcsConnectionId": vcs_connection_id or None,
            "repository": repository or None}, timeout=20 * 60)

    def delete_workbench(self, wb):
        self._request("DELETE", f"/api/workbenches/{wb}", timeout=300)

    def sync(self, wb):
        """Update the workbench from its git branch. Returns {status, gitBranch, head, commitBefore, commitAfter,
        validation}: the commit moved when commitAfter differs from commitBefore."""
        return self._json("POST", f"/api/workbenches/{wb}/sync", timeout=20 * 60)

    def pending_changes(self, wb):
        """What a publish would send: [{path, kind (added|modified|removed), …}]."""
        return (self._json("GET", f"/api/workbenches/{wb}/pending-changes") or {}).get("changes") or []

    def revisions(self, wb, limit=20):
        """{head, validatedRevision, revisions: [{revision, author, message, date, state, error}, …]}, newest first."""
        return self._json("GET", f"/api/workbenches/{wb}/revisions", {"limit": limit})

    def validation(self, wb, rev):
        """{revision, state, validatedRevision, …}, with the import diagnostics when there are some."""
        return self._json("GET", self._rev(wb, rev) + "/validation")

    # ── one asset ────────────────────────────────────────────────────────

    def references(self, wb, guid):
        """The assets this one refers to directly: [{guid, status, path}]."""
        return (self._json("GET", f"/api/workbenches/{wb}/assets/{guid}/references") or {}).get("references") or []

    def preview_3d(self, wb, guid):
        """The asset as a binary glTF (GLB), for any asset with geometry, prefabs included. Pipeline makes it on
        demand: the first call for an asset can take many minutes."""
        _, _, raw = self._request("GET", f"/api/workbenches/{wb}/assets/{guid}/preview-3d", timeout=30 * 60)
        return raw

    def environments(self, wb):
        return self._json("GET", f"/api/workbenches/{wb}/environments") or []

    def thumbnail(self, wb, env, rev, guid, size="large"):
        """The asset's 2D image as (bytes, content type), or (None, None) when this kind of asset has none.
        Also made on demand: can take minutes the first time."""
        status, ctype, raw = self._request(
            "GET", f"/api/workbenches/{wb}/environments/{env}/revisions/{urllib.parse.quote(str(rev), safe='')}/preview",
            {"guid": guid, "size": size}, timeout=15 * 60)
        return (raw, ctype) if status == 200 and raw else (None, None)


def describe_problems(v):
    """Lines describing what went wrong in a validation answer (whatever shape its diagnostics take)."""
    lines = []
    err = v.get("error")
    if isinstance(err, dict):
        lines.append(" ".join(str(err.get(k)) for k in ("category", "code", "message") if err.get(k)))
    elif err:
        lines.append(str(err))
    for key in ("diagnostics", "errors", "importErrors", "problems"):
        for d in v.get(key) or []:
            if isinstance(d, dict):
                where = d.get("path") or d.get("assetPath") or d.get("file") or ""
                text = d.get("message") or d.get("text") or d.get("detail") or json.dumps(d)
                sev = d.get("severity") or d.get("level") or ""
                lines.append(" ".join(x for x in (f"[{sev}]" if sev else "", where + ":" if where else "", text) if x))
            else:
                lines.append(str(d))
    return [l for l in lines if l]


def newer_or_same(a, b):
    """Is revision a at or after revision b? (Numeric when both are numbers.)"""
    a, b = str(a), str(b)
    return int(a) >= int(b) if a.isdigit() and b.isdigit() else a == b


def cache_path(root, wb, rev, path):
    return os.path.join(root, wb[:8], f"rev{rev}", *path.split("/"))
