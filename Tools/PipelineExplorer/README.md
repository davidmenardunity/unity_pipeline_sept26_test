# Pipeline Explorer

A small local web app for trying the Unity Asset Pipeline Client API 1.0
(`https://services.api.unity.com/api/asset-pipeline/v1`; the spec is in
[`../openapi/asset-pipeline-client-1.0.yaml`](../openapi/asset-pipeline-client-1.0.yaml), from
<https://docs.unity.com/en-us/oas-asset-pipeline-client/1.0.0>). Production by default; set
`PIPELINE_ENV=staging` in `Tools/.env` for staging. Browse a project, switch branches, start
workbenches, and request a file's artifacts (`.meta`, source, 2D image, import content files, content
archives).

It runs as a user or as a **service account**: give it the account's key id and secret (Configuration,
or `UNITY_SA_KEY_ID`/`UNITY_SA_SECRET` in `.env`) and it trades them at
`POST /auth/v1/token-exchange?projectId=…` for a one-hour project token, renewed as needed. The account
needs a role on the project (`automation.project_jobs.read` to read, `automation.project_pipelines.update`
to change a workbench, `automation.project_pipelines.delete` to delete one). It sees only the workbenches
it created, and gets `401` on repository connections.

It's an ASP.NET Core server (`Program.cs`) that holds the bearer token and
calls the pipeline through the typed client in
`../Pipeline.Client` (a copy of the asset browser's client from the pipeline
playground repo, with import, project-list and `.env` support added), plus one page
(`wwwroot/`). The server listens on `127.0.0.1:5280` only, and `/api` calls
must carry an `X-Pipeline-Explorer: 1` header, so other websites can't use
your token through it.

## Run

The app reads `Tools/.env`, the same file `Tools/pipeline.http` uses (copy
`Tools/.env.example`; `.env` is git-ignored). If that's missing it falls back to
a `pipeline-main/pipeline-onboard.config` in a folder above, and `PIPELINE_ONBOARD_CONFIG`
overrides both. You need the .NET 10 SDK (and the VPN for staging).

```bash
dotnet run --project Tools/PipelineExplorer
```

Then open <http://127.0.0.1:5280>. After you put a fresh token in `.env`,
press **Reload config**. A pasted token and the last org/project you picked are kept for your Windows
account (`%LOCALAPPDATA%\PipelineExplorer`), so other clients, like the
[Blender add-on](../BlenderPipeline), work as soon as the app starts.

Stop the app before rebuilding: while it runs it locks
`bin/Debug/net10.0/Pipeline.Client.dll`, and the build fails with MSB3027.

The viewers embed the Scene Preview WebGL player from `Builds/ScenePreview_WebGL` (build the
`ScenePreview_WebGL` profile there as a release build, then restart the app). The level editor embeds
`Builds/LevelEditor_WebGL` (the `LevelEditor_WebGL` profile; **Tools > Level Editor > Create Scene and
Build Profile** recreates its scene and profile).

## Layout

- **Top configuration**: org, project, token, project service, branch, workbench, environment.
  Every example works on these.
- **Example tabs**: one way to use Pipeline each. **+ New example** adds a placeholder tab
  (saved in this browser) describing how to build one.
  - **Explorer** (`explorer.js`): browse a workbench. The asset panel on the right (drag its edge
    to resize; double-click it for half the window) has **Details** (facts, `.meta`, source, cloud
    preview image, import results), **Viewer** (the player, with **Preview on select**),
    **Comments** and **Calls** (the calls made for that asset). Picking an asset updates the whole
    panel; reads for the previous one stop, and a preview being built finishes in the background.
    The player stands the asset on a small stage (sky, sun, a plaza, trees and street props in a ring
    that makes room for big assets; `Assets/PreviewStage`).
  - **Scenes** (`sceneplayer.html`, Unity side in `Assets/SceneViewer`): selecting a `.unity` file in the
    Explorer has Pipeline build an archive of the whole scene (`PreviewSceneImporter`: the objects it uses as
    one content file, the scene as another, with the scene's own shader features) and plays it in its own
    player (the `SceneViewer_WebGL` build profile, built to `Builds/SceneViewer_WebGL`). Click the view to
    capture the mouse, Esc to release it; mouse looks, WASD moves, Shift runs, Space jumps, F switches
    walking and flying. Scripts the player wasn't built with load as missing components. Set up with
    **Tools > Scene Viewer > Create Scene and Build Profile**.
  - **Comments** (`comments.js`, Unity side in `Assets/PreviewAnnotations`): Unity Cloud
    Collaboration annotations on the asset. In the **Viewer**, **Comment** pins one on the model (or
    the ground) and **Draw** draws strokes that stay in place in the scene; either opens a box for the
    text. The player's `PreviewAnnotations` saves it with the Collaboration SDK (a `spatial-3d` or
    `sketch` attachment, plus the camera), and shows every comment's pin and drawing; numbered bubbles
    over the pins open the thread (replies, **Resolve**). The **Comments** tab lists the asset's threads
    (or every asset's), with replies, notes without a pin, **Resolve**/**Reopen**, **Delete** and
    **Show** (back to the viewpoint it was made from). Typing `@` lists the org's members; mentions
    are saved as `:user[Name]{#id}`.
  - **Inspector** (`edit.js`, a tab of the Explorer's asset panel, next to Viewer and Comments): for a
    `.prefab`, `.unity`, `.asset` or `.mat`, it lists the file's objects; pick one and edit its values.
    Picking another asset with unsaved edits asks first. The server reads the file with the Unity data model (`GET /api/…/model`) and
    the page sends back only what changed: object, property path, new value. Saving
    (`POST /api/…/model/edit`) has the model write those values into the file and commits it as one
    new workbench revision with your message, then follows it until it validates; **Review** asks for
    the same edit with `preview` and shows the diff. Only the characters of changed values are
    replaced; values Unity wraps over several lines are shown but not editable.
  - **Compare branches** (`compare.js`): pick an asset, then a branch to compare with. That branch
    is read through its own workbench (create one from the page if it has none). Two viewers show
    the asset side by side, with its facts and a text diff.
  - **Level editor** (`leveleditor.js`, Unity side in `Assets/LevelEditor`): open a
    `.unity` scene and it's rebuilt in its own WebGL runtime (the `LevelEditor_WebGL` build profile,
    built to `Builds/LevelEditor_WebGL`): each prefab instance and mesh object is placed where the scene
    says (through its parents), from the asset's Pipeline-built content archive; grey boxes show until
    an archive is ready. Drag prefabs from the tree into the view to add them. Left-click selects;
    drag the widget's arrows (or the object) to move; R rotates 15° (Shift+R back), F frames, Delete
    removes an added object; right-drag orbits, middle-drag pans, the wheel zooms. The panel shows the
    objects and the selected one's world position, rotation and scale (editable). The scene is read
    and written by the Unity data model's `LevelScene` on the server (`GET /api/…/level`,
    `…/level/prefab`, `…/level/placeables`); saving (`POST /api/…/level/save`) sends the moved items'
    world poses and the added prefabs, and the model writes only the changed values (existing prefab
    overrides updated, missing ones added, new prefab instances appended with their `SceneRoots`
    entry), committed as one new workbench revision.
    Limits: objects inside a prefab instance are placed at the instance's root; removing saved
    objects, rotating with the widget and prefab variants aren't supported yet.
  - **Animations** (`animations.js`, `animplayer.html`, `AnimationEndpoints.cs`; Unity side in
    `Assets/AnimationViewer`): every clip in the workbench (`GET /api/…/animations` reads each `.anim`
    and each `.fbx`'s `.meta`: `clipAnimations`, `animationType` 3 = Humanoid; an `.anim` is Humanoid
    when it has muscle/root curves), played in the `AnimationViewer_WebGL` runtime (built to
    `Builds/AnimationViewer_WebGL`) from the clip's Pipeline-built content archive. Each clip plays on the
    project's models that can play it (the list says how many; the picker above the view swaps them): the
    server reads every `.fbx`'s node hierarchy (`FbxHierarchy.cs`) once per revision and matches Humanoid
    clips to Humanoid models, other clips to models with the transform paths they animate (at least half,
    also under another root name, which the player renames). With none, a Humanoid clip plays on the
    viewer's own character (generated with Unity AI, `Assets/AnimationViewer/Character`), a generic `.anim`
    on a rig built from the transform paths it animates. For those, **Generate a model for this
    animation** quotes (`POST /api/animations/model-quote`) and, once accepted, runs
    `unity ai generate` (`POST /api/animations/model`); the open Editor imports the model under
    `Assets/AnimationViewer/Generated/<clip>/` and packs it (`AnimationViewerSetup.PackModel`) into an
    archive the player puts on each animated transform. Needs the `unity` CLI, signed in, and the
    Editor open on this project.
  - **Co-authoring** (`coauthor.js`, `CoAuthoringEndpoints.cs`, `ClaudeAssistant.cs`; the engine is
    `../CoAuthoring`, see its README): people and agents edit one scene at the same time with Unity CLI
    commands, through one queue per workbench, against a shared draft. Click a scene to join it. Others show as
    cameras with their name in the view (the `CoAuthoring_WebGL` player, built to `Builds/CoAuthoring_WebGL`;
    the level editor's player until it's built) and in the people list. Moving or dropping things in the view
    sends commands. The **Hierarchy** panel lists the scene's objects (filter; click selects, double-click
    frames; a dot in someone's colour shows who changed an object last). The command box takes any command, and
    failed commands can be resent. **Ask Claude** has Claude make a change with the same commands (headless Claude
    Code, under this machine's Claude Code sign-in). **Demo** adds five pretend people who place the project's prefabs, each in their own
    area. **Save** (in the header, or Ctrl+S) makes one commit of everyone's changes.
- **Unity data model** (`../Unity.DataModel`, endpoints in `DataModelEndpoints.cs`): the C# library
  both editing tabs go through. See its README; tests in `../Unity.DataModel.Tests`
  (`dotnet test Tools/Unity.DataModel.Tests`).
- **Status bar**: what is running (step, progress, elapsed) or the last result; **Activity** opens
  every operation with the calls it made (the page sends `X-Op`, the server tags each call).

## What maps to what

| In the page | API |
| --- | --- |
| **Org ID** / **Project** | `GET staging.services.unity.com/api/unity/legacy/v1/organizations/{org}` (name) and `…/{org}/projects?limit&offset` (internal host; archived projects hidden). The pick is remembered in this browser; `.env` isn't changed. **Enter project ID…** takes any UUID. |
| Status bar / **Activity** | Every action is an operation with steps: project service start-up, workbench creation, validation (head, validation status), uploads, saves, previews. Activity lists them with the calls each made. |
| Drop files on a folder | `PUT …/workbenches/{wb}/uploads/{id}` per file (28 MiB each), then one `POST …/workbenches/{wb}/changes` with a `folder` change for each folder on the way and a `save` per file: one new revision, which the panel follows until it validates. `.meta` files and folders can't be dropped. |
| Project service pill | 1.0 has no project service routes: `GET …/workbenches` reports its state (`not_provisioned`, `starting`, `ready`…), and creating or reading a workbench starts it, so there's nothing to start by hand. |
| **Branch** / ↻ | Branches from `git ls-remote` on `GIT_REPO_URL`, plus the branches of your workbenches. ↻ (or opening the list, when it's over 15 s old) refreshes branches and workbenches. **Other…** takes any name. |
| Workbench's git branch | `upstreamBranch` in `GET …/workbenches`. For older workbenches the server also remembers the branch it created them on (`%LOCALAPPDATA%\PipelineExplorer\workbench-branches.json`). |
| Progress strip | Creating a workbench, a workbench getting ready, a publish or an update: shown under the example tabs on every tab, until it's done or dismissed. |
| **Update from git…** | Shown when the workbench is behind its branch. `POST …/workbenches/{wb}/pulls` (with an `Idempotency-Key`); `409 pull_conflict` when files changed on both sides. |
| **Publish to git…** | `POST …/workbenches/{wb}/publishes {message}`. When the branch moved on (`409 publish_conflict`), it publishes on a new branch (`publishOnBranch: true`) and says "drafted". Needs a workbench made with a connection that can push. `GET …/pending-changes` lists what would go. |
| **Workbench** | `GET …/workbenches`, filtered to the branch. **New workbench**: `POST …/workbenches {type:git, branch, repo, name, vcsConnectionId}` with an `Idempotency-Key`, sent again after each `202` without a body (the project service was starting). The dialog lists the project's connections (`GET …/connections`) and prefills the one for the repo; when there's none it offers to create one (`POST …/connections {providerType: GitHub, providerHost, target: <owner>, credential}`: 1.0 connects an organization, not one repository) with a token that can push, passed on and never stored or logged. **Delete**: `DELETE …/workbenches/{wb}`. |
| Readiness pill | `GET …/workbenches/{wb}` (state, processing outcome) + `GET …/workbenches/{wb}/revisions?limit=1` (head, validated revision, the head's state). Lookups are pinned to the validated revision. |
| **Environment** | 1.0 manages one WebGL environment per workbench itself: the picker shows that one, and imports, images and archives are made there. |
| File tree | `GET …/workbenches/{wb}/assets?path=…&revision=…` (paged; a revision without a snapshot falls back to the newest). |
| Selecting a file | `POST …/revisions/{rev}/asset-guid {paths}`, `POST …/revisions/{rev}/assets {guids}` |
| **.meta file** | `GET …/workbenches/{wb}/assets/{guid}/meta` (newest processed revision, as for every file read in 1.0) |
| **Source** | `GET …/workbenches/{wb}/files/{path}` |
| **Preview** | `GET …/workbenches/{wb}/assets/{guid}/thumbnail?size=large`, else `size=small`; `409 no_preview` means none |
| **Import results** | `GET …/workbenches/{wb}/assets/{guid}/import` (the asset's own importer: `T:` addresses aren't served), then **Fetch**: `…/import/artifact` (primary) or `…/import/artifacts/{name}` |
| **Preview in player** / viewers | `GET …/workbenches/{wb}/assets/{guid}/content-archive`: a `.ca` for WebGL made by com.unity.pipeline's scene preview importer (the first one for an asset can take minutes) |
| **Comments** | `/api/collab/…` passes through to `/collaboration/v1/…` (same host as the pipeline): `POST projects/{p}/annotations-search {target: unity/projects/{p}/assets/{guid}}` (the target form Collaboration accepts and its dashboard shows; older players' targets are rewritten to it), `POST …/annotations/export` (every asset), `GET …/annotations/{id}/replies`, `POST …/annotations` (comments and replies), `PATCH …/resolve` / `…/unresolve`, `DELETE …/annotations/{id}`. The player's Collaboration SDK calls the same route. Collaboration refuses the pipeline's user JWT (issuer `unity-ads`) and takes a Genesis access token: **Use a token for comments…** takes one (kept like the first, in `collab-token.dat`). `@` lists come from `GET …/api/access/legacy/v1/organizations/{org}/members`. |
| Exchange (in **Activity** and the **Calls** tab) | Every call the server made, grouped by operation. Select one for the full exchange (token redacted) or **Copy as curl**. |

"Not yet" in 1.0 is `202` with no body and a `Retry-After`: the client waits it out (up to 15 minutes,
20 for a content archive), so a cold project service or a first import shows as a long call, marked
as polling in Activity.
