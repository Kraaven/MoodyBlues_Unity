# MoodyBlues Unity Client

The Unity client is the capture side of MoodyBlues. A developer adds it to a scene, pastes the
project's record key once, and plays. Recordings are streamed to the backend, and can later be scrubbed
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
 Awake (first in the scene): walk scene, assign ObjectIDs, hash scene (no export needed)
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

- **Assignment.** In its `Awake`, which runs before every other script's (Section 3),
  `MoodyBluesSessionManager` walks the scene depth-first (`SceneWalk`) and gives every Transform
  the next ID, starting at 1, static or not. Objects tagged `EditorOnly` are skipped, because
  Player builds strip them. The scene's prefab templates (Section 4.3) get IDs in the same walk, as
  the last children of the `MoodyBluesRuntimeManager`.
- **Export.** The GLB exporter writes that same ID into each node's `extras.objectId`. The backend
  and the viewer find nodes only by this ID, never by name or index. Editor exports use the same
  walk, so they produce the same IDs as the running game.
- **Detection.** The scene hash changes whenever the scene's content or layout does. It combines
  a content hash (Unity's dependency hashes of every asset the scene uses, scripts excluded) with
  a structural hash (hierarchy paths, IDs and local transforms of the scene as saved, sampled in
  that first `Awake`; UI objects, i.e. with a RectTransform or under one, are not hashed, since their layout depends on screen size, and UI edits are caught by the content hash). Neither needs an export, and the build bakes the content half into each scene. A new hash means a new revision is uploaded from the Editor, and old sessions keep replaying against
  the revision they were recorded in.

IDs are positional and never reused within a session. A recording belongs to one scene revision
by design (Spec 5.1).

## 3. Components and runtime flow

Add to the scene:

| Component | Role |
|---|---|
| `MoodyBluesSessionManager` | Scene walk, capture loop, the tracked set, the recording API, handshake and connection. Runs at `[DefaultExecutionOrder(-32000)]`, so its `Awake` is the first in the scene: it walks the scene, captures its load state and hashes it before any other script runs. |
| `MoodyBluesRuntimeManager` | Holds the scene's prefab library (the prefabs the scene can spawn) and the methods an Inspector UnityEvent can call (Sections 4.2 and 4.3). A scene that spawns prefabs needs one. |

The session manager adds a hidden `MoodyBluesTickDriver` to its own GameObject. The driver runs at
`[DefaultExecutionOrder(1000)]`: its `LateUpdate` runs the capture tick after the game's scripts'
`LateUpdate`, and its `Start` runs the automatic start and any `StartRecording` calls made earlier.

**Connect the project once.** Open *MoodyBlues > Settings* (the same page as Project Settings >
MoodyBlues) and paste the record key and the upload key from the project's page in the dashboard, then click
*Test Connection*. It tests both and says, for each, which project it belongs to or what is wrong.

Each project has two keys, the record key and the upload key (the dashboard and this settings page call them that and nothing else):

| Key | Looks like | Stored | Can do |
|---|---|---|---|
| **Record** | `https://mbr_...@your-domain` | `Assets/Resources/MoodyBluesProjectSettings.asset` (field `recordConnectionString`), which builds include automatically. Commit it, so everyone on the team records to the same project. | Start recordings. Nothing else. |
| **Upload** | `https://mbu_...@your-domain` | Editor only: the `MOODYBLUES_UPLOAD_KEY` environment variable if set, otherwise `UserSettings/MoodyBluesUploadKey.txt` (the settings page writes it). `UserSettings/` is in the project's `.gitignore`. Never under `Assets/`, never in a build. **Do not commit it.** | Check and upload scenes. |

- Each key is set for the whole Unity project, not per scene. Pasting the wrong
  kind into a field is reported, with which kind it is.
- Plain `http://` is accepted only for `localhost`, `127.0.0.1` and `::1`; anything else needs
  `https://`. The client sends a key, or the stream token, only to the key's own
  host and port, over the matching secure scheme (`wss` for `https`). A `webSocketUrl` or
  `sceneUploadUrl` that points elsewhere is refused, with a log saying so.
- The record key ships inside builds, so anyone with a build can extract it and start junk
  recordings. It cannot read or change anything else. Rotate it in the dashboard if a build
  leaks; rotating locks out every build that has the old key, so paste the new key and
  rebuild. The upload key can replace the scenes the replays use, which is why it stays on
  developer machines and CI.
- Without a record key nothing is recorded, and the scene config inspector, the
  build and *Validate Scenes* say so. A build made without one warns. Without an upload key,
  scenes cannot be uploaded: a build with *Export Scene on Build* on still succeeds, saves the
  exports and warns; set the key and use *Upload Pending Exports*.

**Per-scene settings are optional.** A scene that needs different settings gets a config asset
(Assets > Create > MoodyBlues > Scene Config, `MoodyBluesClientConfig`) in the `Config` field of
its `MoodyBluesSessionManager`. Without one the defaults are used. It holds:

- `recordingEnabled`, a master switch that makes everything inert
- `recordingMode`: *Start Recording on Load* or *Custom Recording Control* (Section 4.5)
- `messageSize`: the largest WebSocket message, 8, 32 or 128 KB
- *Export Scene on Build* (default on, Section 5); turning it off shows a dialog: the scene then
  has to be exported by hand
- the tunable quantization ranges, hidden behind a "Quantization Ranges" foldout with a
  "Reset to defaults" button. They are sent as 16-bit floats, so they are rounded to about 3
  significant digits and capped at 65504.

What happens when the game runs:

1. **Prefab templates.** The scene's prefab library (Section 4.3) is virtual in the running game:
   nothing is instantiated. The walk reserves ObjectIDs for each listed prefab's template and
   reads its structure from the prefab asset, as if the templates sat inactive under
   `RuntimeManager/PrefabInstanceLibrary`. These are what spawns are matched against, in the game
   and in the viewer.
2. **Scene walk** (`SessionManager.Awake`) assigns IDs, templates included.
3. **Load state** (same `Awake`). Before any other script's `Awake`, the client records every
   tracked object's pose, parent and active state, and computes the scene hash. A script that
   randomises positions or spawns and destroys objects in `Awake` or `Start` therefore does not
   change the hash or the IDs: those changes reach the recording through its snapshot (step 6).
   Nothing is exported or uploaded: the running game never does either.
4. **Recording start** (`StartRecording`, automatic in *Start Recording on Load*, run by the tick
   driver's `Start`, after every other script's `Start`). Sends
   `POST /handshake` with `{sceneId (scene asset GUID), sceneHash, sessionId}` and
   the `X-MoodyBlues-Ingest-Key` header (the record key), retrying network errors and 5xx
   answers with 1, 2, 4 and 8 s backoff. Answers that cannot change on a retry are final and
   logged with a fix: 401 (wrong or rotated key), 403 (recording paused for the project, or the
   wrong kind of key), 429 (recording quota reached: too many recordings at once or today) and
   507 (the project's storage is full). The handshake and the WebSocket connect together have
   60 s; past that the start fails. The response is `{ webSocketUrl, streamToken, sceneMissing }`.
5. **Missing scene.** If `sceneMissing` is true the server has no copy of this scene version.
   The client logs one warning per recording (upload it from the Editor: *MoodyBlues > Upload
   Pending Exports*, or build with the upload key set) and keeps recording; the recording
   replays once the scene arrives.
6. **Snapshot.** The first events of each recording describe every change since the scene loaded: deleted
   objects, live spawns, reparents, moved objects and visibility changes. That makes a recording
   started late, or a second recording in the same scene, replay correctly (Spec 8.5).
7. **Streaming** (`Wire/MoodyBluesStreamer`, `Runtime/MoodyBluesMaintenanceSystem`).
   - **Connect.** The upgrade request carries the handshake's stream token in the
     `X-MoodyBlues-Stream-Token` header. `BeginSession` (19 bytes) goes first, carrying the
     protocol version, capture rate and every quantization range.
   - **Capture.** At 40 Hz in the tick driver's `LateUpdate`, after the game's own `LateUpdate` calls, a Burst job (`TransformDiffJob`, the only diff path)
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

While nothing is recording, the capture tick only maintains the tracked set. Spawns, destroys,
activations and reparents are still registered, and reach the next recording through its
snapshot.

## 4. Recording objects and the developer API

Transform changes are polled and need nothing from the game. Everything that changes the
hierarchy (spawning, destroying, switching objects on and off, changing parent) is reported to the
recorder by **object hooks**, so game code uses plain `Instantiate`, `Destroy`, `SetActive` and
`SetParent`.

### 4.1 Object hooks

At compile time an IL post-processor (`Assets/Scripts/CodeGen`, assembly
`Unity.MoodyBlues.CodeGen`) rewrites calls to Unity's object lifetime API in your assemblies into
calls to `MoodyBluesObjects`. Each hook runs the real Unity call exactly once, keeps its result and
exceptions, and then tells the recorder. Outside Play mode, or without a recorder, a hook is the
Unity call and nothing more.

| Unity call | Hook reports |
|---|---|
| `Object.Instantiate` (13 overloads), `Object.InstantiateAsync` (17) | the clone with its original (`InstantiateObject`); async clones when the operation completes |
| `Object.Destroy`, `DestroyImmediate`, `DestroyObject` | the destroyed GameObject (`DeleteObject` for the topmost tracked objects; the backend deletes their subtrees) |
| `GameObject.SetActive`, `SetGameObjectsActive` | each object whose `activeSelf` really changed (`ShowObject` / `HideObject`, plus an absolute transform if it moved while hidden) |
| `Transform.SetParent` (2 overloads), `parent =`, `DetachChildren` | each transform whose parent really changed (`ReparentObject` with the new local transform) |
| `new GameObject` (3 overloads), `GameObject.CreatePrimitive` | a spawn of the library's built-in empty template: position, hierarchy and visibility are recorded, components and meshes are not (a primitive is invisible in the replay; the Runtime Profiler notes it). Needs a `MoodyBluesRuntimeManager` in the scene |
| `GameObject.InstantiateGameObjects` | nothing recorded; reported to the Runtime Profiler only (Section 4.4) |
| `TransformHandle.SetParent`, `parent =`, `DetachChildren` | nothing: the call is forwarded to Unity unchanged, so the parent change is neither recorded nor reported (the Runtime Profiler's parent poll can catch it) |

Method group conversions (`Action<bool> a = go.SetActive;`) are rewritten too.

**Spawns.** A spawn is recorded when the original is a prefab in the scene's prefab library
(Section 4.3), or a live spawn that still has its prefab's shape. The clone's root and all its
children are tracked as consecutive IDs and the viewer builds the children from the template. If
something added or removed children while the clone was created, only its root is tracked and an
error is logged. A prefab that is not in the library is not recorded (an error in the profiler),
and neither is a clone of an ordinary scene object (a warning). A clone whose `Awake` spawns again
nests: the outer clone is registered first. A spawn made while nothing is recording is still
registered and reaches the next recording through its snapshot.

**Destroys.** Only a target that is a scene GameObject counts: destroying a component, a Transform
(Unity refuses), an asset or null reports nothing. `Destroy(go)` is recorded just before Unity runs
it, so a destroy Unity then refuses still shows as deleted. `Destroy(go, t)` with `t > 0` is
recorded when the object actually dies, at the capture tick that notices it.

**What is not rewritten:**

- The runtime (`MoodyBlues`), `MoodyBlues.EditorTools` and any `*.CodeGen` assembly.
- Editor-only assemblies (editor folders, asmdefs limited to the Editor platform).
- Test assemblies, unless they add `[assembly: MoodyBluesIncludeObjectHooks]`.
- Assemblies that do not reference `MoodyBlues` (Assembly-CSharp references it automatically), which
  includes Unity packages and plugins.
- Anything marked `[MoodyBluesIgnoreObjectHooks]` (assembly, class, struct, method, property, with
  the lambdas, local functions and iterators inside it), and Burst-compiled code.
- Everything, when the scripting define `MOODYBLUES_NO_OBJECT_HOOKS` is set (below).

A call to an overload that has no hook (for example one added by a Unity upgrade) is left alone and
the build prints a warning `MoodyBlues object hooks: no MoodyBlues hook for ...` with the file and
line. The post-processor never fails a compile.

**Switching it off.** *Project Settings > MoodyBlues > Object recording > Record object calls
automatically* is on by default. Turning it off sets `MOODYBLUES_NO_OBJECT_HOOKS` on every build
target and recompiles; nothing is rewritten then, and only the calls in Section 4.2 are recorded.

### 4.2 Calling the recorder directly, and from UnityEvents

`MoodyBluesObjects` is public and has a method for every hook, with Unity's own parameters (for an
instance member, the instance comes first: `MoodyBluesObjects.SetActive(go, true)`,
`MoodyBluesObjects.SetParent(transform, parent)`). Code the post-processor skips can call it
directly: `MoodyBluesObjects.Instantiate(...)`, `Destroy(...)`, `DestroyImmediate(...)`,
`InstantiateAsync(...)` and the rest.

An Inspector UnityEvent that targets `GameObject.SetActive` or `Object.Destroy` is not a call in
code, so nothing rewrites it and the change goes unrecorded. Point the event at these
`MoodyBluesRuntimeManager.Instance` methods instead; each does the real Unity call and reports it:

| Method | Does |
|---|---|
| `Show(GameObject)` / `Hide(GameObject)` | Activates / deactivates the object. |
| `Delete(GameObject)` | Destroys the object and everything under it. |
| `Spawn(GameObject prefab)` | Spawns a library prefab where the prefab itself sits. |
| `SpawnByName(string, Vector3, Quaternion, Transform parent = null)` | Spawns a library prefab by name and returns it, or null if no library prefab has that name. Not callable from an Inspector event (several arguments). Prefer it to a list index. |

### 4.3 Prefab library

The prefabs a scene can spawn are listed in a `MoodyBluesPrefabLibrary` asset, one per scene, in
`Assets/MoodyBlues/PrefabLibraries/`, referenced by the scene's `MoodyBluesRuntimeManager`. It has
two lists:

- **Collected**, read-only in the Inspector, filled by *Collect Prefabs*.
- **Always include**, editable, for prefabs nothing references directly (loaded by name or from a
  bundle). Entries here are left out of Collected.

Each prefab in the library gets template ObjectIDs, so adding or removing one renumbers the
objects after it, like any other scene edit: the scene then has a new version and needs export.

**What Collect Prefabs finds.** Prefab assets that a component in the scene refers to through a
serialized field: `GameObject` or `Component` typed, in arrays, nested serializable classes,
`[SerializeReference]` objects and UnityEvent arguments. It follows those references into the found
prefabs' own components and into referenced ScriptableObjects, so a spawner that picks from a
ScriptableObject list is found too. A reference to a prefab's child or component yields the prefab's
root, and a referenced model asset (`.fbx`) counts as a prefab. It does not find a prefab that is
only placed in the scene, prefabs in an `Editor` folder or whose root is tagged `EditorOnly`,
anything referenced only from an `EditorOnly` object, or the library and MoodyBlues config assets
themselves. The result is ordered by asset GUID, so the same project always gives the same list.

**When it runs.**

| Trigger | Notes |
|---|---|
| The *Collect Prefabs* button on the `MoodyBluesRuntimeManager` or library Inspector, or *MoodyBlues > Collect Prefabs* | Creates a library asset and links it if the scene has none (Undo-able; marks the scene dirty, does not save it: save the scene to keep the link). Not available in Play mode. |
| Entering Play | Automatic. |
| Saving a scene | Automatic. |
| Before a build | Automatic, for every recorder scene in the build; unopened scenes are read in a preview scene. Runs before the scene export, so the export includes the result. |

Automatic runs only update a library that is already linked. They never create one, never edit or
save a scene, and only write the asset when its list changed. A scene without a library gets one
warning that names the fix. A failure only warns, so Play and builds are never blocked. Two scenes
that share one library asset get a warning, because each would collect into the other's list.

### 4.4 Runtime Profiler

*MoodyBlues > Runtime Profiler* opens an Editor-only window that audits Play sessions for what the
recording does not capture (`Assets/Scripts/Editor/RuntimeProfiler/`, with the recorder's audit
hooks in `MoodyBluesAudit.cs`). It is on by default; the *Auditing* toggle in the window turns it
off, and then nothing is polled. It does not exist in builds: its assembly is Editor-only and the
recorder's audit calls are compiled out.

It runs once per rendered frame, after the capture tick, and compares the live scene with what the
recorder believes:

- **Hierarchy.** New objects the recorder does not know, tracked objects destroyed or reparented
  behind the hooks, and Transforms replaced by a RectTransform (adding a UI component does this:
  the replay then deletes the object and everything under it, except for objects made with
  `new GameObject`, which keep their ID).
- **Active state.** Each tracked object's `activeSelf` against the last state the hooks reported.
- **Movement.** Each tracked object's real pose against the recorder's baseline (the pose the
  receiver holds), out-of-range values, and untracked renderers that move.

It only reports and never repairs, because repairing would make an Editor recording look right
while builds are wrong. Findings are grouped into rows by category (Created, Destroyed, Replaced,
Parent, Active, Movement, Tracking, Setup) and severity (info, warning, error). For example, an
untracked object that renders is an error and one without a renderer a warning, an unhooked
parent or active change is an error while recording, a spawn of a prefab that is not in the
library is an error, a clone of an ordinary scene object is a warning, and an assembly that does
not reference MoodyBlues is an info row under Setup. Each row carries advice and can ping the
object. The toolbar filters by severity and category, and has *Clear*, *Clear on Play*, *Pause on
Error* and an export menu.

The baseline depends on when auditing starts. With the toggle on when Play starts, the baseline is
the recorder's scene walk, so everything scripts do in `Awake`, `OnEnable` and `Start` is audited.
Switched on in the middle of Play, the baseline is that moment and nothing earlier is reported.

Known miss: an unhooked create that is cancelled by an unhooked destroy under the same scene root
within one frame leaves that root's object count unchanged, so neither is seen.

### 4.5 Recording control, metadata and logs

**Recording control** (`MoodyBluesSessionManager.Instance`). In *Start Recording on Load* mode
none of this is needed. In *Custom Recording Control* mode, which Quest and mobile builds should
use:

| Call | Does | Callback |
|---|---|---|
| `StartRecording(onStarted)` | Starts a new backend session. | `true` once connected; `false` if the backend was not reached within 60 s, the start was cancelled, or a recording is already running |
| `StopRecording(onDone)` | Writes `EndSession`, sends the rest, closes. Never blocks. | `StopResult`: `Completed` (the server stored everything), `Incomplete`, `NotRecording` |
| `IsRecording` | True from `StartRecording` until the recording stops or fails to start. | |

**Recording metadata.** Optional, shown by the backend next to the recording. Set it before
`StartRecording`; values set after the handshake apply to the *next* recording.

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
recording still ends cleanly. A lost connection is retried for 60 s (1, 2, 4, 8 s, then every
8 s); after a reconnect, or after events were dropped, the transforms and the session's spawns,
parents, deletes and visibility are sent again. A server close with 1008 or 1002 (limit, storage, pause, suspension) ends the recording
with one warning and no reconnect. On pause the tail is flushed (0.5 s at most); on resume the
connection is checked at once, and in Start Recording on Load mode a failed reconnect starts one
new recording. Scales below 0.25 are sent as absolute scales. Spec.md Sections 8.5 and 8.6.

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

The backend can only replay a recording once it has the GLB of the scene revision it was recorded
in. That GLB is made and uploaded by the Editor, never by the running game:

- **On build.** With *Export Scene on Build* on (the default), every Player build first exports
  each recorded scene in it and uploads the ones the backend lacks, using the upload key. A
  failed export or upload, or a missing upload key, only logs a
  warning; it never fails the build.
- **By hand.** *MoodyBlues > Export This Scene* / *Export All Scenes* export and upload;
  *Upload Pending Exports* retries saved exports.

The editor export opens the scene as saved, builds the prefab templates for real (the GLB needs
them; the running game reserves the same IDs without instantiating anything), exports, removes the
templates and reopens the scenes you had. The GLB is saved to
`Library/MoodyBlues/Exports/` until the backend confirms it has that revision. The scene hash is
computed in the Editor exactly as the running game computes it (content hash plus structural
hash), so the upload matches the handshake.

**What the GLB carries for the look of the scene.** Besides geometry and materials, the export holds
the scene's lighting so a viewer can reproduce the game's look (Spec.md Section 13.3): per node,
`static`, `lightmap` (lightmap index and a UV scale/offset already converted to
glTF UV space), `lightBake`, and `shadowCasting` / `receiveShadows` (only when not Unity's defaults); and a `MOODYBLUES_scene` root extension with the ambient light as a
six-face cube, fog, sky, the sun's ObjectID, the mixed lighting mode, URP post-processing
(tone mapping, exposure, bloom; only in URP projects) and every baked lightmap as an RGBM-encoded
lossless PNG. Lightmaps are decoded from whatever Unity stored on the current platform (BC6H, RGBM
or double-LDR), so the result does not depend on it. Directional lightmaps and shadowmasks are not
exported. The scene hash includes an export format version (`SceneHasher.ExportFormatVersion`), so
a client that exports more data creates new scene versions rather than reusing an older GLB.

**The MoodyBlues menu** (the same tools are buttons in *MoodyBlues > Settings*):

| Item | Does |
|---|---|
| Settings... | Opens Project Settings > MoodyBlues: the record key and the upload key, Test Connection, and these tools as buttons. |
| Test Connection | Asks the server which project each key belongs to and what kind it is (`GET /connection` returns `{ projectName, keyKind }`), and shows both answers. |
| Export This Scene | Exports the active scene and uploads it with the upload key. |
| Export All Scenes | Every scene under `Assets/` with a `MoodyBluesSessionManager`. |
| Upload Pending Exports | Uploads saved exports the backend does not have yet (needs the upload key). |
| Collect Prefabs | Updates (or creates and links) the prefab library of every open scene with a recorder (Section 4.3). |
| Runtime Profiler | Opens the Editor-only profiler window (Section 4.4). |
| Validate Scenes | Lists a missing or invalid record key, a `MoodyBluesRuntimeManager` without a prefab library or with an empty, stale or shared one, models imported with *Optimize Game Objects* (their bones are not recorded), renderers whose material count differs from their submesh count (UnityGLTF then maps materials differently from Unity), and scenes with export switched off. |

**When the hash at runtime differs from the editor export.** The structural hash is sampled in the
session manager's `Awake`, before any other script's, so it describes the scene as saved, which is
what the Editor exports. Scripts that randomise positions or spawn and destroy objects in `Awake`
or `Start` do not change it, and their changes reach the recording through the snapshot. A script
with an even earlier execution order than the session manager (`-32000`) can still change the scene
before it is hashed; then the handshake reports `sceneMissing` and the replay waits. The hash
covers hierarchy paths, IDs and local transforms of non-UI objects, not active state. A path step is the name plus
the object's index among its *walked* siblings: `EditorOnly` objects, which a Player strips, are
not counted.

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
  Config/MoodyBluesProjectSettings.cs     project-wide record key (Resources asset), the key parser and URL checks
  Handshake/
    MoodyBluesHttpClient.cs               the handshake call (record key), retries, error messages
    HandshakeContracts.cs                 request and response DTOs
    SceneHasher.cs, SceneContentHash.cs   the scene hash (structural, content) and SHA-256 helpers
    SceneIdentity.cs                      scene GUID, the baked identity holder in Player builds
  Runtime/
    MoodyBluesSessionManager.cs           scene walk and hash (order -32000), 40 Hz capture, tracked set, subtree registration
    MoodyBluesSessionManager.Recording.cs recording API, load state, start snapshot
    MoodyBluesSessionManager.Spawns.cs    virtual prefab templates, spawn bookkeeping
    MoodyBluesTickDriver.cs               hidden component (order 1000): capture tick, auto start
    SceneWalk.cs                          the one ObjectID walk (real or virtual prefab library), shared with the editor export
    PrefabTemplate.cs                     a library prefab's template ID and structure
    MoodyBluesPrefabLibrary.cs            the per-scene prefab library asset (Collected, Always include)
    MoodyBluesObjects*.cs                 the public hooks the post-processor rewrites calls into (Instantiate, Destroy, SetActive, SetParent, ...)
    ObjectEvents.cs                       turns hooked operations into spawn, delete, show, hide and reparent events
    MoodyBluesObjectHookAttributes.cs     [MoodyBluesIgnoreObjectHooks], [MoodyBluesIncludeObjectHooks]
    MoodyBluesAudit.cs                    Editor-only audit trail the Runtime Profiler listens to
    MoodyBluesLog.cs                      developer log API (LogLevel, LogColor)
    MoodyBluesRuntimeManager.cs           the scene's prefab library, UnityEvent methods (Show / Hide / Delete / Spawn / SpawnByName)
    MoodyBluesMaintenanceSystem.cs        connect, KeepAlive, reconnect, EndSession
    TransformDiffJob.cs, TransformTracking.cs   Burst diff job and tracked-state structs
  Wire/
    Serializer.cs, SerializerDecode.cs    33 event types; the decode that keeps sender baselines equal to the receiver's
    TransformEventDispatcher.cs           event selection and "did it change" checks
    RingBufferAccumulator.cs              the ring buffer and its skip marker
    EventSendBuffer.cs                    the streamer's outgoing buffer: event sizes, the in-flight send, drop / refuse on overflow
    MoodyBluesStreamer.cs                 the WebSocket, the send pump, log splitting
  CodeGen/                                assembly Unity.MoodyBlues.CodeGen: the IL post-processor that rewrites object calls into hooks
  Editor/                                 assembly MoodyBlues.EditorTools (UnityGLTF lives only here, never in builds)
    PrefabLibrary/                        Collect Prefabs: collector, library service, automatic triggers, Inspectors
    RuntimeProfiler/                      the Runtime Profiler: auditor, log, window
    MoodyBluesObjectHooksSetting.cs       the Object recording switch (MOODYBLUES_NO_OBJECT_HOOKS)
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
Assets/MoodyBlues/PrefabLibraries/        one prefab library asset per scene
Assets/Tests/EditMode/                    drift, serializer round-trip, event-selection, ring-buffer, send-buffer, prefab collector, scene walk, profiler and object hook tests
Assets/Tests/PlayMode/                    object hook, spawn event and runtime profiler tests
Assets/Resources/                         MoodyBluesProjectSettings.asset (the record key), a scene config asset, UnityGLTFSettings.asset
Spec.md                                   the wire protocol
```

**Samples.** `Assets/Samples/` is kept out of the runtime assembly on purpose: nothing in
`Assets/Scripts/` depends on it. `SampleScene` shows the recorder end to end. Its
`SampleSceneController` uses Custom Recording Control: it starts recording, runs
the moving cubes and the ball spawner (a plain `Instantiate` and `Destroy`, recorded by the hooks
because the ball prefab is in the scene's prefab library), and stops after a set time. Connect a project first (Section 3), or the recorder stays inert.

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
- **Snapshot size.** The snapshot is buffered before the socket opens. The 1 MB buffer holds
  roughly 55,000 changed objects; beyond that the oldest events are dropped (and counted in
  `DroppedEvents`).
- **Tests.** They live in `Assets/Tests/EditMode/` and `Assets/Tests/PlayMode/`. Run them from
  Window > General > Test Runner.
- **Hooked assemblies only.** The post-processor rewrites only assemblies that reference
  MoodyBlues (or Assembly-CSharp). Object calls made by Unity packages or plugins are not hooked
  and are not recorded.
- **Objects made from nothing.** `new GameObject` and `GameObject.CreatePrimitive` are recorded as
  empty objects: they move and carry children, but their components and meshes are not part of the
  scene export, so a primitive is invisible in the replay. `InstantiateGameObjects` and clones of
  ordinary scene objects (not library prefabs) are not recorded; the Runtime Profiler lists them.
  A scene without a `MoodyBluesRuntimeManager` has no empty template, so none of this applies.
- **Every created object uses an ObjectID.** A run has 65,535 IDs, and an ID is never reused, even
  after the object is destroyed. Pool objects that are created and destroyed continuously.
- **Untracked parents.** Spawning or reparenting a tracked object under an object the recorder
  does not know (made by an unhooked assembly, an unrecorded prefab clone) registers that parent,
  and its untracked ancestors, as empty objects first, so the replay keeps the real hierarchy
  and the object follows its parent. Only an `EditorOnly` parent, or running out of IDs, puts it at
  the scene root.
- **Replaced Transforms.** An object made with `new GameObject` survives getting a RectTransform
  (adding a UI component). Scene objects and prefab clones do not: the replay deletes them and
  everything under them.
- **Refused destroys.** `Destroy` is recorded just before Unity runs it, so a destroy Unity then
  refuses still shows as deleted in the replay.
- **`TransformHandle` parenting** is not recorded.
- **Optimized rigs.** Models imported with *Optimize Game Objects* have no bone Transforms, so
  they replay in bind pose. Other skinned meshes are recorded through their bones, which are
  ordinary tracked Transforms (every bone at 40 Hz; only moving bones cost bytes).
- **The record key is in every build.** Anyone with a build can extract it and start junk
  recordings in the project (bounded by the project's session quotas). It cannot read anything or
  upload scenes. Rotate it from the dashboard if that happens.
