# Pipeline feedback

Notes for the Pipeline team, collected while building the Pipeline Explorer demos.

## Previews need a build profile

The first roadblock was generating previews: I had to create a build profile (called "ScenePreview")
just for them. I shouldn't need a build profile to create a preview, especially since my previews might
be very different from one another, or I might have custom importers.

Related, seen on 2026-12-01 after moving to `com.unity.pipeline` 1.1:

- The profile is also not enough on its own: 1.1 reads it from
  `Assets/Settings/ScenePreview/ScenePreviewSettings.asset`. Without that file, the import on the project
  service finds no build profile and writes no archive. The API then answers
  `404 "Artifact 'ca' not found for this import"`, which doesn't say why. The importer's own error
  ("No preview build profile: set one in Project Settings > Pipeline > Editor > Scene Preview") never
  reaches the caller.
- Locally the importer falls back to the active build profile, so previews work in the Editor and fail
  only on the project service.

## A scene preview goes over the job limit of 128

Fetching the preview (content archive) of a scene goes over the Accelerator's limit of 128 jobs, and
the request fails with a 500:

```
GET …/workbenches/432e5b44-9b17-4ecb-8d92-425abfa010e6/assets/d6cda6cdccb84b3439d791e01c71339a/content-archive
HTTP 500: Accelerator error resolving artifact: PipelineSaturated { Limit = 128 } (cause: backend_bad_gateway)
requestId 577a0b13-5637-4ca9-b7f5-904f70ee5da1 · 2026-12-02
```

- The preview importer fetches the import result of the asset and of everything it references. A
  scene references a lot: `Assets/Toon Gas Station/Scenes/Demo_Scene_1.unity` pulls in 142 assets
  (58 models, 48 prefabs, 11 textures, 11 materials, controllers, animations). A prefab is 6–9.
- The failure lands on whichever request is waiting at the time. Here it was a small prefab
  (`Barrel_1F`, 6 assets) built at the same time as the scene, so the error points at the wrong asset.
- A full level is a normal thing to preview. The fetches could be queued instead of failing, and
  saturation should come back as "busy, retry later" (`503` or `202` with `Retry-After`), not a `500`.

## Long requests need a progress report

The first preview on a new workbench takes many minutes, and all the API says the whole time is
`202` with `Retry-After: 1`: no stage, no estimate. From the outside, a request that's slowly working
looks the same as one that's stuck, so there's nothing to show the user but a spinner, and no way to
decide whether to keep waiting.

- Seen on `432e5b44-9b17-4ecb-8d92-425abfa010e6` (2026-12-02), building the archives of three small
  prefabs. The API exposes an `X-Editor-Host-Stage` header, but it's never set on these answers.
- Even an approximation would help: which step it's on (starting the project service, preparing the web
  environment, importing the asset, building the archive), how many steps are left, a rough percentage
  or time estimate, or how many assets of the import are done.
- The same goes for creating a workbench: it takes about 8 minutes, and its only signal is
  `state: starting`, `processing: running`.

## The web environment is created silently on the first import

The first preview (or import) on a workbench also creates its web environment, which is probably a full
import of the project for WebGL. Nothing says it's happening: the API manages that environment itself and
only answers `202` for the asset you asked for, so it looks like one small prefab taking many minutes.

- It's a one-time cost that's invisible: there's no call to create the environment, no state for it, and
  no way to know it exists or is ready. The environment list is fixed in 1.0, so it can't even be checked.
- It surprises in the worst place: the first preview a user tries, on a fresh workbench, is the slowest
  one, with no explanation.
- It would help to see it as its own step: an environment state on the workbench (`none`, `preparing`,
  `ready`), a way to start it ahead of time (for example when the workbench is created), and a mention in
  the first preview's answer that it's waiting on the environment.

## The workbench's editor fails to start, and the client only hears about it once

On a new workbench, previews never arrive. Every `GET …/assets/{guid}/content-archive` answers `202`, except
once, when it answered `409` with this cause:

```json
{
  "code": "editor_start_failed_repeatedly",
  "detail": "The editor of this workbench failed to start 24 times in a row, with no successful start in between. The next request starts another.",
  "disposition": "terminal",
  "status": 422,
  "title": "artifact resolution failed"
}
```

- Seen on `f8bf4cc6-5e94-4424-a173-1a950a6fee4d` (2026-12-03, at `b0f4d7d`), for Barrel_1F.prefab. The
  requestId is `304d309d-2ac7-4e52-a2db-1f9f52ed53d5`. Barrel_1G.prefab on the same workbench answered
  only `202`, more than 80 times.
- The same prefabs built fine the day before, on a workbench at `fc50cea`. The Unity project is the
  same in both commits, so the project is unlikely to be the cause. The workbench before this one
  (`6533d292-053b-4bf6-a42c-fa5a25aa5abf`, also at `b0f4d7d`) never finished its previews either.
- The answer says nothing about why the editor fails to start: no log excerpt, no failure category. Other
  failures, like `infra_failed`, include one.
- The failure is reported once and then hidden. The `409` says `disposition: terminal` and
  `retryable: false`. But the next request starts another editor and goes back to `202`, so a client that
  keeps polling never hears about it again. The poll before it didn't say anything was failing either.
- The outer `409 conflict` doesn't fit: the workbench isn't in a conflicting state, its editor is broken.
  The `409` isn't in the spec for this endpoint either.
- It would help to report the failure on every answer while the editor is failing. The workbench itself
  could also show it (for example `editorState: failing`, with the count and the last error). And the answer
  should include the reason it failed to start.

## Other roadblocks on the same day

- **Workbenches that never finish their first start can't be deleted.** They stay listed as
  `starting`, `GET` works, but `DELETE` answers `404 workbench_not_found` (from `broker`). Seen on
  `6c175b0e-15b9-4819-abcd-98a7a8682c62` and `75d30654-55bc-4070-841d-1242f10a50ce`, for example
  requestId `a3ed1839-79dc-4414-b958-0a6d026d78a6`.
- **A starting workbench answers 404 for its revisions** (`workbench_not_found`), while the list shows it.
  A clearer "not ready yet" answer would help clients poll.
- **A package from a private git URL makes the Editor quit on startup**, reported as `infra_failed`
  ("not caused by your changes") and retried with backoff up to 6 h. The real cause (git couldn't
  authenticate) is only in the log excerpt. It's a project problem, so it shouldn't be retried as
  infrastructure.
