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
