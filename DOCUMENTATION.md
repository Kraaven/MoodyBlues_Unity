# MoodyBlues Unity Client

The Unity client is the capture side of MoodyBlues. A developer adds it to a scene, pastes the
project's record connection string once, and plays. Recordings are streamed to the backend, and can later be scrubbed
through as a 3D replay in the browser, with no video, no game build and no Unity installed.

The running game sends one thing: **a compact binary event stream** while recording: quantized transform changes for every
   tracked object, lifecycle events (spawn, delete, show, hide, reparent), and developer logs
   written with `MoodyBluesLog`. It never uploads the scene. The scene, as a GLB, is exported and
uploaded from the Unity Editor (in builds and from the MoodyBlues menu), with a second key that
never ships in a build (Section 3).

Companion documents: `Spec.md` (the byte-level wire protocol, which is authoritative),
`MoodyBlues_Backend/README.md` (what receives it) and
`MoodyBlues_FrontEnd/DOCUMENTATION.md` (what plays it back). If this file and the code disagree,
the code is right.

---

## 1. Where it sits

```
 This client                                Backend                              Browser
 -----------                                -------                              -------
 Awake: walk scene, assign ObjectIDs
 Start: hash scene (no export needed)
 [Editor: build / MoodyBlues menu] export GLB ▶ POST /scenes/check, POST /scenes/{id} (upload key)
 StartRecording: POST /handshake ─────────▶ creates the session (record key)
                    ◀── webSocketUrl, streamToken, sceneMissing
 connect WebSocket, BeginSession ─────────▶ appends to the session's raw log
 snapshot of changes since Start ─────────▶       "
 40 Hz: transform deltas ─────────────────▶       "
 spawn/delete/hide/show/reparent, logs ───▶       "
 StopRecording: EndSession ───────────────▶ compiles curves, events, logs ─────▶ replay viewer
```

The client never talks to the browser. Everything the viewer shows comes from the GLB this client
exported plus the events it streamed, which the backend compiles into a replay file.

## 2. The core idea: shared ObjectIDs

Geometry is sent once, out of band. The stream carries only small transform deltas keyed by a
16-bit **ObjectID**. Both sides agree on what each ID means because of three things:

- **Assignment.** At `Awake`, `MoodyBluesSessionManager` walks the scene depth-first
  (`SceneWalk`) and gives every Transform the next ID, starting at 1, static or not. Objects
  tagged `EditorOnly` are skipped, because Player builds strip them.
- **Export.** The GLB exporter writes that same ID into each node's `extras.objectId`. The backend
  and the viewer find nodes only by this ID, never by name or index. Editor exports use the same
  walk, so they produce the same IDs as the running game.
- **Detection.** The scene hash changes whenever the scene's content or layout does. It combines
  a content hash (Unity's dependency hashes of every asset the scene uses, scripts excluded) with
  a structural hash (hierarchy paths, IDs and local transforms at `Start`). Neither needs an
  export, and the build bakes the content half into each scene. A new hash means a new revision is uploaded from the Editor, and old sessions keep replaying against
  the revision they were recorded in.

IDs are positional and never reused within a session. A recording belongs to one scene revision
by design (Spec 5.1).

## 3. Components and runtime flow

Add to the scene:

| Component | Role |
|---|---|
| `MoodyBluesSessionManager` | Scene walk, capture loop, the tracked set, the recording API, handshake and connection. Runs at `[DefaultExecutionOrder(1000)]`, so it sees the scene after every other `Awake`/`Start`. |
| `MoodyBluesRuntimeManager` | The sanctioned API for anything that changes the hierarchy at runtime. Holds the prefab template list. |

**Connect the project once.** Open *MoodyBlues > Settings* (the same page as Project Settings >
MoodyBlues) and paste two connection strings from the project's page in the dashboard, then click
*Test Connection*. It tests both and says, for each, which project it belongs to or what is wrong.

Each project has two keys:

| Key | Looks like | Stored | Can do |
|---|---|---|---|
| **Record** | `https://mbr_...@your-domain` | `Assets/Resources/MoodyBluesProjectSettings.asset` (field `recordConnectionString`), which builds include automatically. Commit it, so everyone on the team records to the same project. | Start recordings. Nothing else. |
| **Upload** | `https://mbu_...@your-domain` | Editor only: the `MOODYBLUES_UPLOAD_KEY` environment variable if set, otherwise `UserSettings/MoodyBluesUploadKey.txt` (the settings page writes it). `UserSettings/` is in the project's `.gitignore`. Never under `Assets/`, never in a build. **Do not commit it.** | Check and upload scenes. |

- Each connection string is set for the whole Unity project, not per scene. Pasting the wrong
  kind into a field is reported, with which kind it is.
- Plain `http://` is accepted only for `localhost`, `127.0.0.1` and `::1`; anything else needs
  `https://`. The client sends a key, or the stream token, only to the connection string's own
  host and port, over the matching secure scheme (`wss` for `https`). A `webSocketUrl` or
  `sceneUploadUrl` that points elsewhere is refused, with a log saying so.
- The record key ships inside builds, so anyone with a build can extract it and start junk
  recordings. It cannot read or change anything else. Rotate it in the dashboard if a build
  leaks; rotating locks out every build that has the old key, so paste the new string and
  rebuild. The upload key can replace the scenes the replays use, which is why it stays on
  developer machines and CI.
- Without a record connection string nothing is recorded, and the scene config inspector, the
  build and *Validate Scenes* say so. A build made without one warns. Without an upload key,
  scenes cannot be uploaded: a build with *Export Scene on Build* on still succeeds, saves the
  exports and warns; set the key and use *Upload Pending Exports*.

**Per-scene settings are optional.** A scene that needs different settings gets a config asset
(Assets > Create > MoodyBlues > Scene Config, `MoodyBluesClientConfig`) in the `Config` field of
its `MoodyBluesSessionManager`. Without one the defaults are used. It holds:

- `recordingEnabled`, a master switch that makes everything inert
- `recordingMode`: *Start Recording on Load* or *Custom Recording Control* (Section 4)
- `messageSize`: the largest WebSocket message, 8, 32 or 128 KB
- *Export Scene on Build* (default on, Section 5); turning it off shows a dialog: the scene then
  has to be exported by hand
- the tunable quantization ranges, hidden behind a "Quantization Ranges" foldout with a
  "Reset to defaults" button. They are sent as 16-bit floats, so they are rounded to about 3
  significant digits and capped at 65504.

What happens when the game runs:

1. **Prefab library.** `RuntimeManager.Awake` instantiates one inactive copy of every listed prefab
   under `PrefabInstanceLibrary`, so each template gets a normal ObjectID. These are what
   spawns are cloned from, in the game and in the viewer.
2. **Scene walk** (`SessionManager.Awake`) assigns IDs.
3. **Load state** (`Start`). In one frame the client records every tracked object's pose, parent
   and active state, and computes the scene hash. Nothing is exported or uploaded: the running
   game never does either.
4. **Recording start** (`StartRecording`, automatic in *Start Recording on Load*). Sends
   `POST /handshake` with `{sceneId (scene asset GUID), sceneHash, sessionId}` and
   the `X-MoodyBlues-Ingest-Key` header (the record key), retrying network errors and 5xx
   answers with 1, 2, 4 and 8 s backoff. Answers that cannot change on a retry are final and
   logged with a fix: 401 (wrong or rotated key), 403 (recording paused for the project, or the
   wrong kind of key), 429 (session quota reached: too many recordings at once or today) and
   507 (the project's storage is full). The handshake and the WebSocket connect together have
   60 s; past that the start fails. The response is `{ webSocketUrl, streamToken, sceneMissing }`.
5. **Missing scene.** If `sceneMissing` is true the server has no copy of this scene version.
   The client logs one warning per session (upload it from the Editor: *MoodyBlues > Upload
   Pending Exports*, or build with the upload key set) and keeps recording; the recording
   replays once the scene arrives.
6. **Snapshot.** The first events of each recording describe every change since `Start`: deleted
   objects, live spawns, reparents, moved objects and visibility changes. That makes a recording
   started late, or a second recording in the same scene, replay correctly (Spec 8.5).
7. **Streaming** (`Wire/MoodyBluesStreamer`, `Runtime/MoodyBluesMaintenanceSystem`).
   - **Connect.** The upgrade request carries the handshake's stream token in the
     `X-MoodyBlues-Stream-Token` header. `BeginSession` (19 bytes) goes first, carrying the
     protocol version, capture rate and every quantization range.
   - **Capture.** At 40 Hz in `LateUpdate`, a Burst job (`TransformDiffJob`, the only diff path)
     compares every tracked transform against the last value *sent* and the smallest event that
     covers the change is emitted.
   - **Lifecycle.** Lifecycle events and logs are written the moment they happen, each with its
     own timestamp.
   - **Buffering.** Events are serialized straight into a ring buffer (`EventSendBuffer`) and sent
     in whole-event messages of up to the configured message size. If the socket cannot keep up,
     the buffer drops its oldest unsent events; while a send is in flight it refuses new events
     instead, because the in-flight bytes cannot be touched. Both count in `DroppedEvents`, and
     the client re-sends absolute transforms for everything afterwards (Spec 8.4).
   - **Keepalive.** A `KeepAlive` goes out every 5 s of real time.
   - **Reconnect.** Backoff of 1, 2, 4 and 8 s, reusing the same URL and token. The backend
     appends to the same session.
   - **End.** `EndSession` reports the reason and four counters: promotions, rotation widenings,
     hard clamps and dropped events.

While nothing is recording, the capture tick only maintains the tracked set, and the runtime
wrappers below still work but emit nothing.

## 4. What developers must call

Transform changes are picked up automatically. Hierarchy changes are not, because the client
does not scan for them. Use `MoodyBluesRuntimeManager.Instance`:

| Call | Instead of | Emits |
|---|---|---|
| `InstantiateObject("PrefabName", pos, rot, scale, parent, startActive)` | `Instantiate` | `InstantiateObject` (template id, parent, full local transform). The clone's root and all its children are tracked, as consecutive IDs; the viewer builds the children from the template. |
| `DeleteObject(go)` | `Destroy` | `DeleteObject` for the topmost tracked objects. The backend deletes their subtrees. |
| `ObjectSetActive(go, active)` | `SetActive` | `ShowObject` / `HideObject`, plus an absolute transform if it moved while hidden |
| `SetObjectParent(go, parent, worldPositionStays)` | `SetParent` | `ReparentObject` with the new local transform |

In the Editor, a parent change that bypasses `SetObjectParent` logs a warning, because it would
otherwise replay wrong with no visible symptom.

**Recording control** (`MoodyBluesSessionManager.Instance`). In *Start Recording on Load* mode
none of this is needed. In *Custom Recording Control* mode, which Quest and mobile builds should
use:

| Call | Does | Callback |
|---|---|---|
| `StartRecording(onStarted)` | Starts a new backend session. | `true` once connected; `false` if the backend was not reached within 60 s, the start was cancelled, or a recording is already running |
| `StopRecording(onDone)` | Writes `EndSession`, sends the rest, closes. Never blocks. | `StopResult`: `Completed` (the server stored everything), `Incomplete`, `NotRecording` |
| `IsRecording` | True from `StartRecording` until the recording stops or fails to start. | |

**Session metadata.** Optional, shown by the backend next to the session. Set it before
`StartRecording`; values set after the handshake apply to the *next* session.

| Call | Does |
|---|---|
| `SetLabel(string)` | Free-form label, max 100 characters |
| `AddTag(string)` / `ClearTags()` | Up to 20 tags of at most 40 characters (the server lowercases and dedupes) |

The client enforces these limits itself (truncates, drops extra tags, logs one warning), because the
server answers 400 and creates no session for over-limit values. `buildVersion`
(`Application.version`), `platform` and `unityVersion` are sent automatically.

On Quest, call `StopRecording` from `OnApplicationPause(true)`: the OS can kill a backgrounded app
without `OnApplicationQuit` running. In both modes a recording also ends when the component is
disabled or destroyed and on quit; those paths stop synchronously, blocking for at most 2 s.
`StopRecording` during a reconnect waits for the connection to come back (up to 10 s) so the
recording still ends cleanly.

**Logs** (`MoodyBluesLog`). These are the only events the replay viewer lists for the user:

```csharp
MoodyBluesLog.Info("Checkpoint reached");
MoodyBluesLog.Warning("Low health");                     // yellow by default
MoodyBluesLog.Error("Fell out of the world", LogColor.Violet);
```

Info defaults to gray, Warning to yellow, Error to red; the optional `LogColor` overrides it
(16 colours: Gray, White, Red, Orange, Yellow, Lime, Green, Teal, Cyan, Sky, Blue, Indigo, Violet,
Pink, Rose, Brown). Safe from any thread. Logs are dropped while nothing is recording; a log is
capped at 16 KB. `Debug.Log` output is not forwarded.

## 5. Scene export

The backend can only replay a session once it has the GLB of the scene revision it was recorded
in. That GLB is made and uploaded by the Editor, never by the running game:

- **On build.** With *Export Scene on Build* on (the default), every Player build first exports
  each recorded scene in it and uploads the ones the backend lacks, using the upload key. A
  failed export or upload, or a missing upload key, only logs a
  warning; it never fails the build.
- **By hand.** *MoodyBlues > Export This Scene* / *Export All Scenes* export and upload;
  *Upload Pending Exports* retries saved exports.

The editor export opens the scene as saved, builds the prefab template library the same way the
game does, exports, removes the templates and reopens the scenes you had. The GLB is saved to
`Library/MoodyBlues/Exports/` until the backend confirms it has that revision. The scene hash is
computed in the Editor exactly as the running game computes it (content hash plus structural
hash), so the upload matches the handshake.

**What the GLB carries for the look of the scene.** Besides geometry and materials, the export holds
the scene's lighting so a viewer can reproduce the game's look (Spec.md Section 13.3): per node,
`static`, `lightmap` (lightmap index and a UV scale/offset already converted to
glTF UV space) and `lightBake`; and a `MOODYBLUES_scene` root extension with the ambient light as a
six-face cube, fog, sky, the sun's ObjectID, the mixed lighting mode, URP post-processing
(tone mapping, exposure, bloom; only in URP projects) and every baked lightmap as an RGBM-encoded
lossless PNG. Lightmaps are decoded from whatever Unity stored on the current platform (BC6H, RGBM
or double-LDR), so the result does not depend on it. Directional lightmaps and shadowmasks are not
exported. The scene hash includes an export format version (`SceneHasher.ExportFormatVersion`), so
a client that exports more data creates new scene versions rather than reusing an older GLB.

**The MoodyBlues menu** (the same tools are buttons in *MoodyBlues > Settings*):

| Item | Does |
|---|---|
| Settings... | Opens Project Settings > MoodyBlues: the record and upload connection strings, Test Connection, and these tools as buttons. |
| Test Connection | Asks the server which project each key belongs to and what kind it is (`GET /connection` returns `{ projectName, keyKind }`), and shows both answers. |
| Export This Scene | Exports the active scene and uploads it with the upload key. |
| Export All Scenes | Every scene under `Assets/` with a `MoodyBluesSessionManager`. |
| Upload Pending Exports | Uploads saved exports the backend does not have yet (needs the upload key). |
| Validate Scenes | Lists a missing or invalid connection string, models imported with *Optimize Game Objects* (their bones are not recorded), renderers whose material count differs from their submesh count (UnityGLTF then maps materials differently from Unity), and scenes with export switched off. |

**When the hash at runtime differs from the editor export.** The structural hash is sampled after
every `Awake` and `Start`. A script that creates, destroys or moves objects there makes the
running scene differ from the saved scene the Editor exported, so the handshake reports
`sceneMissing` and the replay waits. Keep such changes out of load-time scene setup, or export
the scene in the state the game reaches.

## 6. Accuracy guarantees the backend relies on

- **No drift.** Each delta is encoded against the value the client last *transmitted*, decoded
  back out of its own bytes (`SerializerDecode.TryApplyTransformEvent`). The backend uses the same
  arithmetic, so error stays within one quantization step however long the session runs
  (Spec 11).
- **Zero is exact, and a stopped object is silent (protocol v4).** Signed fields are quantized
  symmetrically (`(float)q * (R / (float)L)`, Spec 9), so a still component decodes to exactly 0.
  A property counts as changed only if its delta quantizes to a non-zero code (Spec 9.1), and a
  pure single-axis rotation is sent as the 2-byte single-axis event because it is the more
  accurate encoding (Spec 6.5). The default per-tick rotation range is +/-0.25 per component
  (about 29 degrees per tick).
- **No silent clipping.** A delta that does not fit its range is promoted to an absolute event
  instead of being clamped. Only a value beyond the absolute range is clamped; that is counted in
  `HardClamps`, and the dashboard shows a warning.
- **Coordinate spaces.** The stream carries Unity local transforms (left-handed); the GLB is glTF
  (right-handed). The backend converts the same way UnityGLTF does: X position and the Y/Z
  rotation components are negated, and nodes flagged `invertLook` first get UnityGLTF's 180° turn
  about Y. That flag exists because UnityGLTF flips any GameObject with a Camera or Light
  component, and the receiver cannot reliably infer that from the GLB alone (Spec 13.4).

## 7. Code layout

```
Assets/Scripts/                           assembly MoodyBlues (MoodyBlues.asmdef)
  Config/MoodyBluesClientConfig.cs        optional per-scene config: mode, message size, export settings, ranges
  Config/MoodyBluesProjectSettings.cs     project-wide record connection string (Resources asset), the connection parser and URL checks
  Handshake/
    MoodyBluesHttpClient.cs               the handshake call (record key), retries, error messages
    HandshakeContracts.cs                 request and response DTOs
    SceneHasher.cs, SceneContentHash.cs   the scene hash (structural, content) and SHA-256 helpers
    SceneIdentity.cs                      scene GUID, the baked identity holder in Player builds
  Runtime/
    MoodyBluesSessionManager.cs           scene walk, 40 Hz capture, tracked set, subtree registration
    MoodyBluesSessionManager.Recording.cs recording API, start snapshot
    SceneWalk.cs                          the one ObjectID walk, shared with the editor export
    MoodyBluesLog.cs                      developer log API (LogLevel, LogColor)
    MoodyBluesRuntimeManager.cs           Instantiate / Delete / SetActive / SetParent wrappers, template library
    MoodyBluesMaintenanceSystem.cs        connect, KeepAlive, reconnect, EndSession
    TransformDiffJob.cs, TransformTracking.cs   Burst diff job and tracked-state structs
  Wire/
    Serializer.cs, SerializerDecode.cs    33 event types; the decode that keeps sender baselines equal to the receiver's
    TransformEventDispatcher.cs           event selection and "did it change" checks
    RingBufferAccumulator.cs              the ring buffer and its skip marker
    EventSendBuffer.cs                    the streamer's outgoing buffer: event sizes, the in-flight send, drop / refuse on overflow
    MoodyBluesStreamer.cs                 the WebSocket, the send pump, log splitting
  Editor/                                 assembly MoodyBlues.EditorTools (UnityGLTF lives only here, never in builds)
    SceneExport/
      SceneGltfExporter.cs                UnityGLTF export; writes node extras (objectId, isHidden, invertLook, camera, lighting)
      ObjectIdExportPlugin.cs             the UnityGLTF hook that calls it
      SceneLookExporter.cs                MOODYBLUES_scene extension (ambient, fog, sky, sun, lightmaps) and lighting node extras
      SceneLookMath.cs                    lightmap UV conversion, RGBM encode/decode, ambient cube
      LightmapDecoder.cs                  decodes Unity lightmaps (HDR / RGBM / dLDR) to RGBM textures
      PostExporter.cs                     URP volume tone mapping, exposure, bloom (MOODYBLUES_URP only)
      MoodyBluesSceneExtension.cs         the extension's UnityGLTF carrier
      Resources/MoodyBluesLightmapDecode.shader   the decode blit shader
    MoodyBluesUploadKey.cs                finds the upload key: env var, else UserSettings file
    MoodyBluesUploadClient.cs             scene check, gzipped scene upload, connection test (upload / either key)
    SceneIdentityBuildProcessor.cs        bakes the scene GUID and content hash into Player builds
    SceneContentHashEditor.cs             content hash; registered for Play mode
    MoodyBluesSceneExport.cs              editor export, saved exports, upload
    MoodyBluesBuildExport.cs              pre-build: export, upload
    MoodyBluesMenu.cs                     the MoodyBlues menu
    MoodyBluesSettingsProvider.cs         Project Settings > MoodyBlues: record and upload keys, Test Connection, tool buttons
    MoodyBluesClientConfigEditor.cs       config inspector
Assets/Samples/                           assembly MoodyBlues.Samples (MoodyBlues.Samples.asmdef, references MoodyBlues)
  BallsSpawner.cs, CubeMovement.cs, SampleSceneController.cs, Prefabs/Ball.prefab
Assets/Scenes/SampleScene.unity           uses the samples
Assets/Playground/                        assembly MoodyBlues.Playground: a first-person park-and-house test scene
  Scripts/                                player, interaction, HUD and PlaygroundSession (recording control)
  Art/, CREDITS.md                        Kenney CC0 packs, each with its License.txt
Assets/Scenes/PlaygroundScene.unity       the playground scene
Assets/Tests/EditMode/                    drift, serializer round-trip, event-selection, ring-buffer and send-buffer tests
Assets/Resources/                         MoodyBluesProjectSettings.asset (the record connection string), a scene config asset, UnityGLTFSettings.asset
Spec.md                                   the wire protocol
```

**Samples.** `Assets/Samples/` is kept out of the runtime assembly on purpose: nothing in
`Assets/Scripts/` depends on it. `SampleScene` shows the recorder end to end. Its
`SampleSceneController` uses Custom Recording Control: it starts recording, runs
the moving cubes and the ball spawner (which uses `MoodyBluesRuntimeManager.InstantiateObject`),
and stops after a set time. Connect a project first (Section 3), or the recorder stays inert.

**Playground.** `Assets/Scenes/PlaygroundScene.unity` is a walkable 3D test scene (a low-poly park
and a small house with a locked door, a key, a light switch, 12 pickups and a chest), made from
Kenney CC0 packs. Controls: WASD move, mouse look, Space jump, Shift sprint, E interact, Q or G
drop, left click throw, Esc free the cursor. It uses its own config
(`Assets/Resources/MoodyBluesClientConfig  Playground.asset`) with Custom Recording Control.
`PlaygroundSession` starts recording once the scene has loaded and stops it when `\` is pressed (or
the scene is torn down), and forwards pickups, drops, throws, doors, switches and deposits to
`MoodyBluesLog`.

## 8. Known gaps

- **Reconnects.** These work across short network drops, within the 15 s backoff. If the client
  gives up, the rest of that recording is lost; a new `StartRecording` starts a fresh one.
- **Spawned children reparented out of a clone** whose root is then destroyed are missing from
  the snapshot of a later recording, because the receiver could only create them through the
  root.
- **Snapshot size.** The snapshot is buffered before the socket opens. The 256 KB buffer holds
  roughly 13,000 changed objects; beyond that the oldest events are dropped (and counted in
  `DroppedEvents`).
- **EditMode tests.** They live in `Assets/Tests/EditMode/` (drift, serializer round trip, event
  selection, ring buffer, send buffer). Run them from Window > General > Test Runner > EditMode.
- **Optimized rigs.** Models imported with *Optimize Game Objects* have no bone Transforms, so
  they replay in bind pose. Other skinned meshes are recorded through their bones, which are
  ordinary tracked Transforms (every bone at 40 Hz; only moving bones cost bytes).
- **The record key is in every build.** Anyone with a build can extract it and start junk
  recordings in the project (bounded by the project's session quotas). It cannot read anything or
  upload scenes. Rotate it from the dashboard if that happens.
