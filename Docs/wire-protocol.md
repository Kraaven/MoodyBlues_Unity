# Wire protocol

Protocol version **4** (`Serializer.ProtocolVersion`). Version 4 changed only quantization and
change detection; event ids, sizes, field layouts and the `BeginSession` layout are unchanged.
Every signed field is now quantized symmetrically so zero is exactly representable (Section 9);
a property counts as changed only if the encoding that would carry it can see the change
(Section 9.1); a single-axis rotation delta is chosen by accuracy rather than by an alignment
tolerance (Section 6.5); and the default `DeltaRotationComponentRange` is 0.25. Version 3 shrank
`BeginSession` to 19 bytes (16-bit float ranges, Section 6.1) and `Log` to 32 bytes (Section
6.7), and spawns now cover the clone's whole subtree (Section 6.2). Version 2 added the `Log`
event. The backend accepts version 4 only and refuses older clients.

This document describes the binary protocol streamed by the Unity client over a WebSocket
connection, plus the HTTP handshake and scene export that precede it (Section 13). It is intended
to be sufficient, on its own, to write an independent decoder for every byte the client sends.

Implementing files:

- `Runtime/Wire/`: `Serializer` (event layouts and sizes), `Quantization` (the quantizers and
  the change gate, Section 9), `SerializerDecode` (the sender-side decode that keeps baselines in
  step with the receiver), `TransformEventDispatcher` (event selection), `RingBufferAccumulator`
  and `EventSendBuffer` (the outgoing buffer, Section 8.3 and 8.4), `MoodyBluesStreamer` (the
  socket).
- `CodeGen/` (`ObjectHooksPostProcessor`, `ObjectHooksRewriter`): the compile-time rewrite of
  Section 1.
- Receiver (separate repository, `MoodyBlues.Backend`): `Protocol/` (`WireDecoder`, `Quantize`,
  `ProtocolConstants`, `WireRanges`, `EventType`) decodes this format, and
  `Ingest/StreamServer` runs the connection (Section 2).
- `Runtime/Recording/`: `MoodyBluesSessionManager` (and its `.Recording.cs` and `.Spawns.cs`
  halves), `MoodyBluesTickDriver`, `MoodyBluesMaintenanceSystem`, `MoodyBluesRuntimeManager`,
  `MoodyBluesPrefabLibrary`, `PrefabTemplate`, `MoodyBluesObjects` and `ObjectEvents` (the object
  hooks), `MoodyBluesLog`, `SceneWalk`, `TransformDiffJob`, `TransformTracking`.
- `Runtime/Handshake/` (`MoodyBluesHttpClient`, `HandshakeContracts`, `SessionMetadata`,
  `SceneHasher`, `SceneContentHash`, `SceneIdentity`), `Runtime/Config/`
  (`MoodyBluesClientConfig`, `MoodyBluesProjectSettings`, `MoodyBluesEnvFile`) and, Editor only,
  `Editor/` (`MoodyBluesUploadClient`, `MoodyBluesUploadKey`, `MoodyBluesSceneExport`,
  `MoodyBluesBuildExport`, `SceneContentHashEditor`), `Editor/Core/` (`MoodyBluesBuildKey`) and
  `Editor/SceneExport/` (`SceneGltfExporter`, `ObjectIdExportPlugin`, `SceneLookExporter`,
  `SceneLookMath`, `PostExporter`, `LightmapDecoder`) for Section 13.

**If you change the wire format, update this page in the same change.** The constants in
Section 12 are copied from the source; if they disagree with the code, the code is right and
this document is stale.

(This file is plain ASCII on purpose -- an earlier version of one of the source files had its doc
comments corrupted by a non-UTF-8 save, so special characters are spelled out below: "+/-" instead
of the plus-minus symbol, "deg" instead of the degree symbol.)


## 1. The governing model

Everything else in this document follows from two rules:

> **Transform state is polled.** Every tracked object's local position/rotation/scale is sampled
> once per capture tick, and an event is emitted only for what actually changed.
>
> **Everything else is injected.** Spawns, deletes, reparents, visibility changes and session
> boundaries are written the moment they happen, each carrying its own `TimeStamp`.

The second rule is why there is no runtime watching for those things. At compile time the client
rewrites calls to `Object.Instantiate` and `InstantiateAsync` (the clones of an async
instantiate are registered when the operation completes), `Object.Destroy` and
`DestroyImmediate`, `GameObject.SetActive` and `SetGameObjectsActive`, `Transform.SetParent`, the
`Transform.parent` setter and `DetachChildren`, and `new GameObject` / `GameObject.CreatePrimitive`
(and their overloads) into hooks (`MoodyBluesObjects`) that perform the Unity operation *and*
emit the matching event, so no per-frame scanning is needed to notice that they happened.
`InstantiateGameObjects` is hooked only to report that it cannot be recorded.

The practical consequence for a decoder: a `TimeStamp` applies to every event after it until the
next `TimeStamp`. A tick with transform changes emits one `TimeStamp` followed by that tick's
transform events. An injected event emits its own `TimeStamp` immediately before itself, so it is
correctly placed in time even though it did not happen on a tick boundary.


## 2. Transport

- WebSocket, binary messages only (`WebSocketMessageType.Binary`).
- The client connects to whatever `webSocketUrl` the handshake returns (Section 13.1). It is
  opaque to the client, not a fixed URL. The upgrade request carries the handshake's
  `streamToken` in the `X-MoodyBlues-Stream-Token` header (not in the URL, so it stays out of
  proxy logs). A reconnect within the same recording sends the same token.
- The event stream is **client-to-server only**. The server's only traffic back is a one-byte
  `KeepAlive` message (type 30) every 10 s, which exists because a proxy in front of the server
  (Cloudflare) resets connections whose server side stays silent, after about 60 s. The client keeps
  a receive loop pending, so `ClientWebSocket` can answer server PINGs (the server sends WebSocket
  pings every 15 s) and drain those keepalives, and discards anything that arrives.
- The server closes a connection that delivers no accepted message for 30 s (the client's own
  `KeepAlive` is every 5 s, Section 6.1), and refuses a message over 160 KB (close code 1009; the
  largest client message is 128 KB). It decodes each message whole or not at all (Section 10.3):
  a malformed message is dropped, not partly applied, and does not re-arm the 30 s timer. A
  message that fails before the connection's first `BeginSession` is a refusal (close 1002); after
  it, more than 100 rejected messages on one connection close it with 1002 as well.
- Each message is a self-contained run of zero or more back-to-back **events**. There is no outer
  header or length field: WebSocket framing delimits messages, and **a message boundary always
  falls between two whole events**, never inside one.


## 3. Byte order and alignment

All multi-byte fields are **little-endian**. The client asserts this at startup (`Serializer`'s
static constructor throws if `BitConverter.IsLittleEndian` is ever false), so a big-endian target
fails loudly rather than silently emitting an incompatible stream.

Fields are packed with no padding. Every event's size is exactly the sum of its field sizes.


## 4. Event envelope

Every event **except** those in Section 6.1 starts with a 3-byte envelope:

| Offset | Size | Field     | Type   |
|-------:|-----:|-----------|--------|
| 0      | 1    | EventType | byte   |
| 1      | 2    | ObjectID  | ushort |

`EventType` selects the payload that follows immediately. Section 6 lists every type, its id, and
its total size.

There is no length field and no reserved bits. A decoder that meets an unknown type byte cannot
skip the event, because it cannot know its length -- see Section 10.3.


## 5. Object IDs

- `ObjectID` is a `ushort`, assigned from a single sequence starting at **1**.
- **0 is never a valid ObjectID.** It is reserved as the ring buffer's internal padding marker
  (Section 8.3) and will never appear in an envelope on the wire. (`ParentObjectID` 0 means the
  scene root, Section 6.2.)
- **IDs are permanent and never reused** within a session, even after the object is destroyed. A
  decoder can treat an ObjectID as a stable key for the session's lifetime.
- The client refuses to allocate past 65535 rather than wrapping. Objects spawned after exhaustion
  are not recorded; the session continues. (A ushort wrap would land on 0, the padding marker, and
  corrupt the stream.)
- Every object the client creates for the recorder -- a spawn, an object made with `new GameObject`
  or `CreatePrimitive`, and a parent the client has to register (Section 6.2) -- takes one of the
  65,535 IDs of the run, and the ID is never reused after the object is destroyed. A game that
  creates objects continuously should pool them.

IDs are assigned two ways:

1. **Initial scene walk**, once, in the `Awake` of `MoodyBluesSessionManager` (`SceneWalk`), which
   runs before every other script's `Awake` (Section 13.1). The client depth-first-walks every
   root GameObject of the session manager's own scene (not necessarily the active one) and assigns the next ID to **every** Transform it visits,
   static or not. This includes the prefab templates (Section 6.6), which are reserved IDs with
   no live object behind them. A scene whose walk holds more than 65535 nodes is not recorded at
   all (and its export is refused). Two subtrees are skipped because they exist in only one of Editor
   and Player, and would shift every later ID: the build-time scene-identity holder (Player
   only), and objects tagged `EditorOnly` (stripped from Players).
2. **Runtime spawn** (`InstantiateObject`, Section 6.2), which assigns the clone's root and each of its
   descendants the next IDs, as one consecutive block in walk order (Section 6.2).

**The event stream never carries geometry.** A decoder is expected to hold a separate static
export of the scene (Section 13.3) that assigns the *same* IDs to the *same* objects by walking in
the same deterministic order. The stream only carries transform changes and lifecycle events for
IDs the decoder already knows.

### 5.1 A session is bound to one scene revision

IDs are **positional**: they follow walk order. Inserting, deleting, or reordering one GameObject
renumbers everything after it. A session recorded before such an edit is therefore not replayable
against the scene after it -- the IDs still decode, they simply refer to different objects now.

**This is by design, not a limitation to be worked around.** A recording describes what happened
in one specific revision of one specific scene. Pairing it with a later export is not a goal: the
protocol gains its compactness precisely from IDs being a dense positional index rather than a
durable identity, and a translation layer between revisions would be both a cost and a new source
of silently-wrong playback.

What the protocol provides instead is **detection**, not reconciliation: `sceneHash`
(Section 13.2) changes whenever the tracked object set, hierarchy, or transforms change, so a
receiver can tell that a stored export no longer matches the scene and act accordingly -- by
retaining the export each session was recorded against, or by declining to replay. What it must
not do is replay an old session against a new export and present the result as accurate.

The scene-identity holder object that the build pipeline injects into Player builds is
deliberately **excluded** from the walk and the export, so Editor and Player builds of the same
scene produce identical IDs. That is a different concern: it makes one revision self-consistent
across launch modes, rather than making two revisions interchangeable.


## 6. Event catalog

Every size below is the **total** event size including the envelope, unless stated otherwise.
Quantization is defined in Section 9.

### 6.1 Session maintenance events (no envelope)

These describe the stream rather than an object, so they carry no ObjectID.

#### TimeStamp -- id 24, 9 bytes

| Offset | Size | Field          | Type   |
|-------:|-----:|----------------|--------|
| 0      | 1    | EventType (24) | byte   |
| 1      | 8    | Seconds        | double |

`Seconds` is Unity's `Time.timeAsDouble`: seconds of **game** time since startup. It is affected
by `Time.timeScale` and does not advance while the game is paused, which is intentional -- a
replay should show a pause as a pause. Repeated identical timestamps therefore mean time is not
advancing, not that the stream is broken.

Applies to every following event until the next `TimeStamp`.

#### BeginSession -- id 29, 19 bytes

**The first event on every connection, including after a reconnect.** It declares the protocol
version and every tunable quantization range, so a decoder never has to assume them.

| Offset | Size | Field                       | Type    |
|-------:|-----:|-----------------------------|---------|
| 0      | 1    | EventType (29)              | byte    |
| 1      | 2    | ProtocolVersion             | ushort  |
| 3      | 2    | CaptureHz                   | float16 |
| 5      | 2    | PositionRange               | float16 |
| 7      | 2    | ScaleMin                    | float16 |
| 9      | 2    | ScaleMax                    | float16 |
| 11     | 2    | DeltaPositionRange          | float16 |
| 13     | 2    | DeltaRotationComponentRange | float16 |
| 15     | 2    | DeltaSingleAxisAngleRange   | float16 |
| 17     | 2    | DeltaScaleRange             | float16 |

`float16` is IEEE-754 half precision (`Mathf.FloatToHalf`), little-endian. It keeps about 3
significant digits and tops out at 65504, which the config inspector enforces (it also caps
`DeltaRotationComponentRange` at 1 and `DeltaSingleAxisAngleRange` at 180, and keeps every range
above 0 and `ScaleMax` above `ScaleMin`). `CaptureHz` is the session manager's capture rate,
1..120, default 40. A receiver rejects a `BeginSession` whose ranges are not finite and positive
(or whose `ScaleMax` is not above `ScaleMin`). The client applies
the **decoded** half values to its own serializer before encoding anything, so sender and receiver
quantize with bit-identical ranges.

Versions 1 and 2 sent the same fields as 4-byte floats (35 bytes total).

A decoder **MUST** reject a stream whose `ProtocolVersion` it does not implement, and **MUST** read
the version before trusting the event's length (the reference decoder checks it first, so a
client on another version, whose `BeginSession` may be a different size, is refused cleanly).

It is sent directly on the socket ahead of any buffered data, so it cannot be reordered behind
transform events that were produced while the connection was still being established.

#### KeepAlive -- id 30, 1 byte

A single type byte, preceded by its own `TimeStamp`. Emitted every
`KeepAliveIntervalSeconds` of **real** time (unscaled), whether or not there is data to send.

This exists because a decoder's inactivity timeout can only be re-armed by a fully decoded
message; WebSocket protocol-level pings do not reset it. Real time rather than game time, because
a paused game still has to hold its connection open.

#### EndSession -- id 31, 18 bytes

Preceded by its own `TimeStamp`.

| Offset | Size | Field             | Type   |
|-------:|-----:|-------------------|--------|
| 0      | 1    | EventType (31)    | byte   |
| 1      | 1    | Reason            | byte   |
| 2      | 4    | DeltaPromotions   | uint32 |
| 6      | 4    | RotationWidenings | uint32 |
| 10     | 4    | HardClamps        | uint32 |
| 14     | 4    | DroppedEvents     | uint32 |

`Reason`: 0 = StoppedByHost, 1 = ApplicationQuit, 2 = SceneUnloaded, 3 = ClientError.

**Its absence is meaningful.** A stream that stops without `EndSession` was truncated -- crash,
process kill, or dropped connection -- and a decoder should record it as such rather than treating
it as a clean finish.

The counters are facts only the client can know (each saturates at 4294967295, and counts over the
whole session, across reconnects):

- `DeltaPromotions` -- times a delta exceeded its range and an absolute event was sent instead.
  Non-zero means the configured delta ranges are tighter than the game's motion. Costs bytes, not
  correctness.
- `RotationWidenings` -- times an axis-aligned rotation was too large for the 2-byte single-axis
  encoding and used the 3-byte form.
- `HardClamps` -- times a value exceeded even the widest encoding. **Non-zero means some recorded
  transforms are wrong**; no promotion can fix it, and the absolute ranges need raising.
- `DroppedEvents` -- events lost because the socket could not keep up: dropped from the buffer
  or refused when it was full (Section 8.4).

### 6.2 Lifecycle events

**Objects without a prefab.** The library always holds one built-in template, `MoodyBlues.Empty`
(Section 6.6): a bare, active node with an identity pose. The client records as spawns of it:
`new GameObject` (all constructors; a constructor's components run `Awake` inside it, so it is
bracketed like `Instantiate` and the object is announced before anything spawned in that `Awake`),
`GameObject.CreatePrimitive` (recorded, but the primitive's mesh is not in the scene export, so the
replay shows nothing), a copy of such an object (the copy and each descendant are separate empty
spawns, each under its real parent), and **on-demand parents**: whenever a tracked object is spawned
or reparented under a parent that has no ObjectID (made by code the hooks cannot see, an unrecorded
prefab clone, a clone whose structure did not match), that parent and each untracked ancestor above
it are first registered as empty spawns, topmost first, with their real pose, parent and active
state. A spawn or reparent therefore always names its real parent and carries a local pose. Only
when that is impossible (no library host, an `EditorOnly` ancestor, exhausted IDs) is the object
sent at the scene root with its **world** pose, and its delta baseline stays its local pose. The
start-of-recording snapshot registers the same parents, so a live recording and one started later
describe the same scene. An empty spawn that gets a `RectTransform` keeps its ObjectID (the
GameObject is remembered, the Transform is rebound).

#### ShowObject -- id 25, 3 bytes  /  HideObject -- id 26, 3 bytes

Envelope only. The object was set active / inactive.

**These are subtree operations.** See Section 10.1.

#### InstantiateObject -- id 27, 23 bytes

The envelope's ObjectID is the **newly assigned** ID of the spawned instance.

| Offset | Size | Field            | Type                                        |
|-------:|-----:|------------------|---------------------------------------------|
| 0-2    | 3    | Envelope         | Section 4                                    |
| 3      | 2    | TemplateObjectID | ushort                                       |
| 5      | 2    | ParentObjectID   | ushort (0 = scene root)                      |
| 7      | 6    | Position         | Vector3, 3x16-bit (Section 9.3), PositionRange |
| 13     | 4    | Rotation         | Quaternion, smallest-three (Section 9.5)     |
| 17     | 6    | Scale            | Vector3, 3x16-bit, ScaleMin..ScaleMax        |

Position / Rotation / Scale use byte-identical encoding to `TrueTransform`, and are **local** to
`ParentObjectID`. This transform becomes the new object's baseline for subsequent deltas.

`TemplateObjectID` identifies the prefab template (Section 6.6) this instance was cloned from, so
the event can say "new object N is a clone of already-known template M" without re-sending
geometry.

**The event creates the whole subtree (version 3).** Let the template's subtree, walked depth
first exactly as in Section 5, be `T0` (the template itself), `T1`, ..., `Tk`. The client
registers the clone's matching nodes as ObjectIDs `N`, `N+1`, ..., `N+k`, so a decoder creates a
copy of the template's subtree and gives node `Ti` ObjectID `N+i`. Each child starts with its
template node's local transform and active state; the event itself carries only the root's.

- A child whose pose or active state already differs from its template node at spawn (a script
  changed it while the clone was created) gets a `TrueTransform` and/or `ShowObject` /
  `HideObject` straight after the `InstantiateObject`, under the same `TimeStamp`.
- If the clone's hierarchy differs from the template's (a script added or removed children in
  `Awake`), the client registers the root only, logs an error, and the next ID after `N` goes to
  whatever is registered next. A decoder cannot tell this case from the wire, which is why the
  client refuses rather than registering a block that does not line up.

The block is always consecutive: if the ID space cannot hold all `k+1` IDs, nothing is
registered and the spawn is not recorded. Only clones of a prefab in the scene's prefab library
(Section 6.6), or of a live spawn that still has its template's shape, are recorded; a clone of
any other object, or of a prefab outside the library, is not. When a clone's `Awake` spawns
again, the outer clone is registered first and gets the lower IDs.

#### DeleteObject -- id 28, 3 bytes

Envelope only. **This is a subtree operation** -- see Section 10.1. The ID is never reused.

#### ReparentObject -- id 32, 21 bytes

| Offset | Size | Field             | Type                     |
|-------:|-----:|-------------------|--------------------------|
| 0-2    | 3    | Envelope          | Section 4                 |
| 3      | 2    | NewParentObjectID | ushort (0 = scene root)   |
| 5      | 6    | Position          | as InstantiateObject      |
| 11     | 4    | Rotation          | as InstantiateObject      |
| 15     | 6    | Scale             | as InstantiateObject      |

Carries the full new **local** transform, not just the parent id. Unity's `SetParent` recomputes
local position/rotation/scale to preserve world placement, so the instant the parent changes a
decoder's accumulated local transform becomes meaningless -- it was relative to the old parent.
This event therefore **re-baselines** the object rather than merely announcing a hierarchy change.

A decoder **MUST** apply the transform, not only the parentage.

### 6.3 Single-property transform events

| Event | Id | Total | Encoding | Range |
|---|---|---|---|---|
| TruePosition | 1 | 9 | 3x16-bit (9.3) | +/-PositionRange |
| TrueRotation | 2 | 7 | smallest-three (9.5) | component +/-0.70711 |
| TrueRotationSingleAxis | 3 | 5 | axis+14-bit angle (9.6) | 0..360 deg |
| TrueScale | 4 | 9 | 3x16-bit (9.3) | ScaleMin..ScaleMax |
| TrueUniformScale | 5 | 5 | 1x16-bit (9.2) | ScaleMin..ScaleMax |
| DeltaPosition | 6 | 7 | packed 11/10/11 (9.7) | +/-DeltaPositionRange |
| DeltaRotation | 7 | 6 | drop-W, 3x8-bit (9.8) | component +/-DeltaRotationComponentRange |
| DeltaRotationSingleAxis | 8 | 5 | axis+14-bit angle (9.6) | +/-DeltaSingleAxisAngleRange |
| DeltaScale | 9 | 6 | 3x8-bit (9.4) | +/-DeltaScaleRange |
| DeltaUniformScale | 10 | 4 | 1x8-bit (9.4) | +/-DeltaScaleRange |

### 6.4 Combined transform events

These bundle properties that changed together so the envelope is paid once.

| Event | Id | Total | Contains |
|---|---|---|---|
| TrueTransform | 11 | 19 | Position(6) + Rotation(4) + Scale(6) |
| TruePositionRotation | 12 | 13 | Position(6) + Rotation(4) |
| TrueRotationScale | 13 | 13 | Rotation(4) + Scale(6) |
| TruePositionScale | 14 | 15 | Position(6) + Scale(6) |
| TruePositionRotationUniformScale | 15 | 15 | Position(6) + Rotation(4) + UniformScale(2) |
| TruePositionRotationSingleAxis | 16 | 11 | Position(6) + RotationSingleAxis(2) |
| DeltaTransform | 17 | 13 | Position(4) + Rotation(3) + Scale(3) |
| DeltaPositionRotation | 18 | 10 | Position(4) + Rotation(3) |
| DeltaRotationScale | 19 | 9 | Rotation(3) + Scale(3) |
| DeltaPositionScale | 20 | 10 | Position(4) + Scale(3) |
| DeltaPositionRotationSingleAxis | 21 | 9 | Position(4) + RotationSingleAxis(2) |
| DeltaPositionUniformScale | 22 | 8 | Position(4) + UniformScale(1) |
| DeltaRotationUniformScale | 23 | 7 | Rotation(3) + UniformScale(1) |

Fields appear in the order listed, back to back after the envelope.

**What the client emits.** `TrueRotationSingleAxis` (3) and `TruePositionRotationSingleAxis` (16)
are defined and decodable (axis id 3 is invalid and a decoder rejects it) but the current client
never sends them: an absolute rotation is always smallest-three. The single-axis delta forms
exist only as `DeltaRotationSingleAxis` (8) and `DeltaPositionRotationSingleAxis` (21); a rotation
that changes together with scale is sent drop-W (`DeltaTransform`, `DeltaRotationScale`,
`DeltaRotationUniformScale`). The uniform-scale forms exist as 5, 15, 10, 22 and 23; there is no
uniform variant of 13, 14 or 17 (13 and 14 are sent with a full 3x16-bit scale, 17 with a full
3x8-bit one). Every other id is emitted.

**Applying them:** `True*` events are absolute -- they replace the named properties. `Delta*`
events are cumulative: position and scale **add**, rotation **post-multiplies**
(`state = state * delta`, Hamilton product). Properties an event does not carry are unchanged.

### 6.5 Which event is chosen

Not "first tick True, every tick after Delta". Because a decoder already has every scene object's
starting transform from the separate export (Section 5), sending a redundant absolute event the
moment polling begins would waste bytes.

**Ordinary case -- Delta, gated on actual change.** Each tracked object's position/rotation/scale
are compared against the last value *sent* for it, using the change gate in Section 9.1 (a
property changed only if its delta quantizes to a non-zero code). If nothing changed, nothing is
emitted for that object this tick. Otherwise the smallest combined `Delta*`
event covering exactly the changed properties is used. The uniform-scale form is used when the
three scale-delta components differ by less than 0.0005 (strictly), and the single-axis rotation
form only where an event for it exists (the list above, 8 and 21).

An ordinary scene object's first poll sends nothing at all unless it is already moving: its
baseline is what the receiver already holds after the start-of-recording snapshot (Section 8.5),
which is the scene export's pose unless the snapshot re-sent it.

**Absolute, in five situations:**

1. **Newly spawned objects** get `InstantiateObject`, which already carries a full transform.
2. **Reactivated objects.** Hidden objects are not polled, so the client cannot know whether one
   moved while hidden and cannot trust its stale baseline. On reactivation it compares the current
   transform against the last sent value (change gate, Section 9.1) and, only if they differ, emits `ShowObject` immediately
   followed by an absolute event in the same batch covering only the properties that changed, so an
   unchanged value outside the range is not clamped. If it did not move, only `ShowObject` is sent.
3. **Range overflow (promotion).** If a delta cannot be represented in its range, the whole event
   is promoted to the `True*` variant covering the same properties, rather than clamped. See
   Section 10.2 -- this is a correctness requirement, not an optimisation.
4. **Recovery from dropped events or a reconnect.** If the client had to drop or refuse events
   (Section 8.4), or the connection was re-established (a completed send is not a delivered one),
   the delta chain is broken for every affected object and lifecycle events may be missing too. So
   every resync re-sends, as absolute values, what this recording has sent or seen change, and the
   session's lifecycle state (Section 8.6), once the socket is healthy again (never while it is
   down: the request waits). A position, rotation or scale never sent in this recording is still as
   the export or the spawn describes it, and is not sent.
5. **Start-of-recording snapshot.** Objects that moved since the scene loaded get one absolute
   event, covering what changed, at the start of each recording (Section 8.5).

**Rotation has a three-rung ladder: single-axis (2 bytes), drop-W (3 bytes), absolute.** For a
changed rotation delta `d` (hemisphere forced to w >= 0), the client takes the axis with the
largest |x|, |y|, |z| (ties go to X, then Y) and the signed angle `2 * atan2(d.axis, d.w)` in degrees. If that angle fits
`DeltaSingleAxisAngleRange`, it encodes both the single-axis and the drop-W form, decodes each
exactly as a receiver would, and sends the single-axis form if its decoded rotation is at least as
close to `d` as the decoded drop-W one (ties go to the 2-byte form); otherwise drop-W. A pure yaw
or pitch is exactly representable as one axis and so always wins; a tilted rotation leaves
off-axis error that drop-W represents better. If single-axis would have been the more accurate
form but its angle exceeds the range, the 3-byte drop-W form is sent (one extra byte, reported in
`RotationWidenings`). If drop-W does not fit either, the event is promoted to absolute (the
widening is still counted). The single-axis range is the tightest in the protocol and axis-aligned
spin is the most common rotation there is, so this rung matters: without it, a cardinal-axis spin
faster than the range would be recorded at the range's ceiling speed.

A promoted event covers exactly the properties that changed, in the smallest absolute form:
`TruePosition`, `TrueRotation`, `TrueUniformScale` / `TrueScale`, or a combined one
(`TrueTransform`; `TruePositionRotationUniformScale` when all three changed and the scale is
uniform within 0.0005, or within one absolute-scale step for a small scale, Section 9.1).

### 6.6 Prefab template library

The scene's prefab library (a `MoodyBluesPrefabLibrary` asset, referenced by the scene's
`MoodyBluesRuntimeManager`) lists the prefabs the scene can spawn, in a fixed order. The initial
scene walk adds it as an inactive `PrefabInstanceLibrary` node, the last child of the first
`MoodyBluesRuntimeManager` (in scene order) that is active in the hierarchy, with one subtree per
prefab, in library order, the root named after the prefab. The **first** child is always the
built-in empty template `MoodyBlues.Empty` (one active node, identity pose, no children, no
components): it is not a library prefab, so it exists whenever there is a host, even with no
library asset or an empty one, and it cannot be collected away. Every node takes an ObjectID like any
other scene object, so each template receives a normal, permanent ID. Templates are never shown,
moved, or otherwise referenced on the wire -- only as the `TemplateObjectID` inside
`InstantiateObject`.

The templates are **virtual** in the running game: nothing is instantiated. The client reserves
the IDs and reads each template's structure (names, child counts, local poses, active states) from
the prefab asset. A scene with no host has no library and no template nodes (so `new GameObject`
is not recorded there). `ExportFormatVersion` is not bumped for the empty template: the walk itself
changes, so every scene hash changes once.

A decoder needs the templates (as geometry) from the scene export precisely so
`InstantiateObject` can reference them. The editor-side export (Section 13.3) builds the same
library for real, in the same order under the same host, so its templates get the same ObjectIDs,
paths and poses as in the running game. Adding or removing a library prefab renumbers every
object after it, like any other scene edit (Section 5.1).

### 6.7 Log -- id 33, 32 bytes (no envelope)

A developer log line, written with `MoodyBluesLog.Info` / `Warning` / `Error`. These are the only
events a replay viewer lists for the user; everything else drives playback. Unity's own
`Debug.Log` output is **not** forwarded.

| Offset | Size | Field          | Type                         |
|-------:|-----:|----------------|------------------------------|
| 0      | 1    | EventType (33) | byte                         |
| 1      | 1    | Style          | byte                         |
| 2      | 30   | Text           | UTF-8, zero-padded           |

Version 2 carried 33 text bytes (35 bytes total).

`Style` packs two fields:

- bits 6-7 (the top two bits): **level**. `00` = continuation of the previous log, `01` = Info,
  `10` = Warning, `11` = Error.
- bits 0-5: **colour** index. 0-15 are defined below; 16-63 are reserved and shown as gray.

| Index | Colour | Index | Colour |
|------:|--------|------:|--------|
| 0     | Gray   | 8     | Cyan   |
| 1     | White  | 9     | Sky    |
| 2     | Red    | 10    | Blue   |
| 3     | Orange | 11    | Indigo |
| 4     | Yellow | 12    | Violet |
| 5     | Lime   | 13    | Pink   |
| 6     | Green  | 14    | Rose   |
| 7     | Teal   | 15    | Brown  |

The client's `LogColor.Default` is never sent: it resolves to Gray for Info, Yellow for Warning
and Red for Error.

`Text` ends at the first zero byte, or after all 30 bytes. The client strips NUL characters from
messages so this is unambiguous.

**Long messages span several events.** The client writes one `TimeStamp`, then the first event
with the level and colour, then as many continuation events (`Style` = 0) as the text needs.
Text is split on UTF-8 character boundaries, so every event's text is valid UTF-8 on its own (an
event may therefore carry fewer than 30 bytes; an empty message is one event with empty text). A
decoder reassembles a log by appending each continuation to the log before it; a non-zero level
starts a new log. A continuation with no log before it (its first event was dropped under
backpressure) should be kept as a new Info log rather than discarded (the reference receiver
keeps it as a gray Info log and caps a reassembled log at 64 KB).

Limits: a single log is truncated at 16 KB of UTF-8. Logs written while nothing is recording are
dropped; logs written while a recording is starting (handshake in flight) are held, at most 256,
and sent right after the start-of-recording snapshot, at the snapshot's time. Logs written off the
main thread are queued (at most 1024) and written on the next frame.


## 7. Packet bytes

A byte-level walkthrough of a real connection, using default configuration. All values
little-endian; `|` separates fields for readability only and is not in the stream.

### 7.1 First message: BeginSession, alone

Sent immediately on connect, before anything buffered.

```
1D | 04 00 | 00 51 | D0 5F | 00 BC | 00 49 | 00 3E | 00 34 | 00 40 | 00 3C

1D      EventType 29 (BeginSession)
04 00   ProtocolVersion = 4
00 51   CaptureHz                   = 40.0   (half 0x5100)
D0 5F   PositionRange               = 500.0  (half 0x5FD0)
00 BC   ScaleMin                    = -1.0   (half 0xBC00)
00 49   ScaleMax                    = 10.0   (half 0x4900)
00 3E   DeltaPositionRange          = 1.5    (half 0x3E00)
00 34   DeltaRotationComponentRange = 0.25   (half 0x3400)
00 40   DeltaSingleAxisAngleRange   = 2.0    (half 0x4000)
00 3C   DeltaScaleRange             = 1.0    (half 0x3C00)
```

19 bytes. Every quantized value later in the stream is interpreted using these ranges.

### 7.2 A typical capture tick

One `TimeStamp` then one event per changed object. Here: game time 12.5 s, object 1 moved,
object 4660 rotated about Y by 1 degree.

```
18 | 00 00 00 00 00 00 29 40 | 06 | 01 00 | 21 C4 6F 88 | 08 | 34 12 | FD BF

18                        EventType 24 (TimeStamp)
00 00 00 00 00 00 29 40   Seconds = 12.5  (IEEE-754 double)

06                        EventType 6 (DeltaPosition)
01 00                     ObjectID 1
21 C4 6F 88               packed uint32 0x886FC421, for a move of (+0.05, -0.02, +0.1001):
                            x: q = round(0.05   / (1.5/1023)) = +34, u = 1023 + 34 = 1057
                               -> decodes to 34 * (1.5/1023) = +0.04985
                            y: q = round(-0.02  / (1.5/511))  =  -7, u =  511 -  7 =  504
                               -> decodes to -7 * (1.5/511)   = -0.02055
                            z: q = round(0.1001 / (1.5/1023)) = +68, u = 1023 + 68 = 1091
                               -> decodes to 68 * (1.5/1023)  = +0.09971
                            bits  0-10 = 1057, bits 11-20 = 504, bits 21-31 = 1091:
                            1057 | (504 << 11) | (1091 << 21) = 0x886FC421

08                        EventType 8 (DeltaRotationSingleAxis)
34 12                     ObjectID 4660
FD BF                     uint16 0xBFFD: bits 0-1 = axis = 1 (Y), bits 2-15 = 12287:
                            q = round(1.0 / (2/8191)) = 4096, u = 8191 + 4096 = 12287
                            -> decodes to 4096 * (2/8191) = +1.00012 deg
                            (1 | (12287 << 2) = 0xBFFD, little-endian FD BF)
```

The rotation is a pure rotation about Y, so the single-axis form wins on accuracy (Section 6.5).
Total 9 + 7 + 5 = 21 bytes for that tick. A tick in which nothing moved emits **nothing at all**,
not even a `TimeStamp`.

### 7.3 An injected event mid-tick

A spawn does not wait for a tick boundary; it stamps its own time and follows immediately:

```
18 | <8 bytes: Seconds> | 1B | <2: new ObjectID> | <2: TemplateObjectID> |
     <2: ParentObjectID> | <6: Position> | <4: Rotation> | <6: Scale>
```

9 + 23 = 32 bytes. The `TimeStamp` is what places it correctly between two ticks.

### 7.4 Message framing

A WebSocket message is simply a run of such events concatenated. The client cuts messages at up to
`PacketSize` bytes and **only ever on an event boundary**, so a decoder can always parse a message
start to finish without buffering across messages. `PacketSize` is the config's *Message Size*:
8, 32 or 128 KB (default 8 KB).

Note that one message may contain several ticks' worth of events (the buffer coalesces), and one
very busy tick may span several messages. So "first event of a message is a `TimeStamp`" is the
common case but **not** guaranteed -- a decoder must carry its time cursor across messages.


## 8. Session flow, batching and flushing

### 8.1 Two independent systems

Connection upkeep and bulk data movement are separate, because "is the connection alive" and "is
there data worth sending" are different questions.

- **Maintenance** owns the connection's lifetime: connect, `BeginSession`, a `KeepAlive` every
  `KeepAliveIntervalSeconds`, reconnect with backoff, and finally `EndSession`.
- **Flush** moves buffered bytes out, and only fires once a full packet has accumulated.

Conflating them is a trap worth naming: with flushing gated solely on a full packet, a quiet scene
takes longer to fill one than a decoder's inactivity timeout, so a perfectly healthy session gets
closed as idle. The fixed-interval keepalive is what decouples the two.

### 8.2 Flush triggers

- **Buffer full** -- once `PacketSize` bytes have accumulated, drained in `PacketSize`-capped,
  event-boundary-aligned chunks, one WebSocket message per chunk.
- **Maintenance tick** -- also pushes whatever tail is pending, however small. This bounds what a
  crash or force-quit can lose to one keepalive interval rather than everything still sitting
  below the packet threshold.

All sends funnel through a single pump, because `ClientWebSocket` does not permit concurrent sends
and there are now two independent triggers.

### 8.3 The ring buffer

Events are serialized directly into a circular buffer of `max(1 MB, 4 x PacketSize)` bytes
(`RingBufferAccumulator`). An event is never allowed to straddle the end of the buffer: when one
would, the leftover tail is stamped with a **skip marker** (byte `0`) and the write cursor wraps.
The reader steps over that padding.

`EventSendBuffer` wraps the ring and records the size of every event in it, which is how a send
is cut at an event boundary. It also tracks the bytes of the send currently on the socket (the
**in-flight chunk**), which sit at the front of the ring.

The reader locates the padding by position (where the writer wrapped), not by scanning for the
marker; the marker byte only keeps a raw dump of the buffer readable, and is safe precisely because
**no event type is 0** (they start at 1). Padding never reaches the wire. A message is cut from
the longest run of whole events that fits `PacketSize` *and* is contiguous in the ring, so a
message that would cross the wrap point is sent in two.

### 8.4 Backpressure

A write needs the event's size plus `Serializer.MaxEventSize` bytes of headroom to be free. If it
is not, the client first tries to drain synchronously (only when connected and no send is
running; at most 1 s in total, after which the stalled socket is aborted so it reconnects and
nothing unsent is released), and otherwise makes room as follows. It never throws.

- **No send in flight** (socket down, or between sends): the **oldest** buffered events are
  dropped from the front until the new event fits, and each is counted in `DroppedEvents`.
- **A send in flight:** nothing is dropped. The in-flight bytes are the oldest data in the ring and
  the socket may still be reading them, so they can be neither discarded nor overwritten, and a
  ring can only be trimmed from its front. The **new** event is refused instead and counted in
  `DroppedEvents`. A refused event is lost whole; buffered events are never cut in half. When the
  send completes its bytes are released, and writes succeed again.
- An event larger than the whole ring is refused and counted the same way.

Either way the loss breaks the `Delta*` chain for every affected object (a dropped event may have
been any object's delta, and a refused one leaves the sender's baseline ahead of what the receiver
holds). The client therefore re-sends the absolute values of everything the recording has sent or
seen change once the socket
recovers (Section 6.5, case 4), which re-anchors everything the gap desynchronised. The first loss
in a session is logged once.

### 8.5 Recording lifecycle and the start-of-recording snapshot

The scene's ObjectIDs, capture set and scene export live for the whole time the scene is loaded.
A **recording** is one backend session on top of them, and a scene can hold several in a row.
Each recording gets a fresh handshake (new `sessionId`), a fresh connection, and its own
`BeginSession` ... `EndSession`.

**Modes** (`MoodyBluesClientConfig.RecordingMode`):

- *Start Recording on Load* -- a recording starts in the `Start` of `MoodyBluesTickDriver`
  (after every other script's `Start`) and ends when the component is disabled or destroyed.
  A `StartRecording` call made earlier waits for the same moment.
- *Custom Recording Control* -- nothing records until game code calls
  `MoodyBluesSessionManager.StartRecording`, and it ends at `StopRecording`. Recommended on Quest
  and mobile, calling `StopRecording` from `OnApplicationPause(true)`, because the OS may kill a
  backgrounded app without `OnApplicationQuit` running.

In both modes a recording also ends on `OnDisable`, `OnDestroy` and `OnApplicationQuit`; those
paths stop synchronously because Unity will not wait for anything asynchronous.

**Starting.** `StartRecording` handshakes, then creates the transport and writes the snapshot
below into its buffer, then connects. It has `StartTimeout` (60 s) to complete the handshake and
open the WebSocket; past that, the start fails and nothing is recorded.

**Stopping.** `StopRecording` writes `EndSession`, sends everything still buffered, and performs
the WebSocket close handshake, all without blocking. If the connection is down and reconnecting
at that moment, it waits for the reconnect (starting one if none is running) and writes
`EndSession` once connected, all within the 10 s stop timeout. Its callback reports `Completed`
only once the server has acknowledged the close; the server acknowledges only after storing every
earlier message.

**Snapshot order.** Spawns, then reparents (spawns waiting for a later spawn, then every
surviving load-time object whose parent changed), then deletes (topmost dead load-time objects,
spawn children destroyed while idle), then moves, then visibility. The receiver's `DeleteObject`
cascades through its own parent links, so a survivor detached from a folder before the folder was
destroyed (`DetachChildren(); Destroy(folder)`) must be reparented first or it dies with the
folder; a spawn must exist before something is reparented under it. A dead object needs no
reparent: nothing changes a dead object's parent on the receiver, so its topmost dead ancestor's
delete reaches it. (The numbered list below is this same order.) Spawn baselines are the pose the receiver
decoded from the `InstantiateObject` (a position or scale outside the range counts as a hard clamp), not the true float.

**While not recording,** the capture tick only maintains the capture set: no diffing, no events.
The object hooks still register spawns and destroys; they simply emit nothing, and the next
snapshot describes them.

**The snapshot.** Every session's receiver starts from the scene export, which describes the
scene as saved, which is the state the client captures at load (the session manager's `Awake`). The snapshot is what takes it from there to the scene as it is when
the recording starts. It is a single `TimeStamp` (which becomes the session's time 0) followed
by, in this order:

1. `InstantiateObject` for every live spawn root, in ascending ObjectID order, each followed by
   its children's corrections as in Section 6.2 (children are created by their root's event and
   never get one of their own). Before this step, every untracked parent of a tracked object is
   registered as an empty spawn (Section 6.2), so those events carry real parents. A spawn whose
   parent is a later spawn is created at the scene root with its world transform, and reparented
   in step 2.
2. `ReparentObject` for those deferred spawns, for spawn children whose parent is no longer their
   template parent, and for objects tracked at load whose parent has changed.
3. `DeleteObject` for every object tracked at load that no longer exists -- topmost only, as in
   Section 10.1 -- and for spawn children destroyed since they spawned. Template IDs (Section
   6.6) are not objects and are never deleted.
4. An absolute event, covering only the properties that changed (all three are `TrueTransform`, or
   `TruePositionRotationUniformScale` for a uniform scale), for objects tracked at load whose local
   transform has changed, by the change gate of Section
   9.1 (objects reparented in step 2 already carried theirs).
5. `ShowObject` / `HideObject` for objects tracked at load whose active state changed, and
   `HideObject` for inactive spawn roots.

After the snapshot each object's delta baseline is what the receiver now holds: the encoded value
for objects the snapshot sent, the export pose for the rest. A recording started before anything
changed the scene therefore has an empty snapshot apart from its `TimeStamp`.

The snapshot is written before the socket is open, so the ring buffer has to hold it (Section
12); a scene with more changed objects than fit falls back to the backpressure rules of Section
8.4.


### 8.6 Connection loss, reconnect and pause

A lost connection is retried for 60 s of real time, waiting 1, 2, 4, 8 s and then 8 s between
attempts; after a connection drops without `EndSession` the backend waits 60 s for the client to
come back before sealing the session. Each attempt is bounded (15 s), and a send stuck for 15 s
aborts the socket. Every reconnect sends `BeginSession` first
and then asks for a resync, taken by the next capture tick once connected. Dropped events
(Section 8.4) ask for the same resync, since they can lose lifecycle events too:

- the absolute values of every position, rotation and scale this recording has sent or seen change
  (including one that is back where it started; nothing for an object it never sent), and
- the session's lifecycle state again, in snapshot order: `InstantiateObject` for every live spawn
  (the backend ignores a repeat of a known id and template whole, and creates one it never got),
  `ReparentObject` for every spawn and every object reparented this session (absolute pose and
  parent), `DeleteObject` for every object deleted this session (spawns that died during the
  outage included), and explicit `ShowObject`/`HideObject` for every spawn and every object whose
  visibility changed this session. Repeats are no-ops or restatements on the backend.

Unrecoverable: events lost to overflow before the reconnect (counted in `DroppedEvents`), a spawn
that was created and destroyed entirely while its events were lost, spawn children detached from
a root that has since been destroyed, and a delete that reached the backend before a lost
reparent of one of the deleted object's descendants.

**Terminal closes.** A server close with 1008 (PolicyViolation: session limit, storage full,
paused, suspended) or 1002 (ProtocolError) ends the recording: one warning with the server's
reason, state `Failed`, no reconnect. 1013 and everything else reconnect. A refused upgrade is
not a close code: where the runtime exposes the HTTP status (`ClientWebSocket.HttpStatusCode`,
read by reflection; absent on some runtimes, where the 60 s window bounds it), 401 (session
already ended) and 403 (paused or suspended) are terminal.

**Pause (mobile, headset).** `OnApplicationPause(true)` sends the buffered tail, blocking for at
most 0.5 s. On resume the connection is checked at once (keepalive and, if it is known to be
down, reconnect) and a running retry gets a fresh 60 s window. In *Start Recording on Load* mode,
if the reconnection after a resume fails, or the server says the session has ended (401), one
new recording is started; it is never started after a 1008/1002 close or the 403 refusal.

## 9. Quantization reference

Ranges marked *tunable* are declared per session in `BeginSession` -- the values shown are the
defaults. Quantization is lossy but deterministic and bounded. There are two forms.

**Signed fields (`+/-R`) use symmetric quantization, so zero is exact.** For an `n`-bit field:

```
L    = 2^(n-1) - 1                       8 bit: 127, 10 bit: 511, 11 bit: 1023,
                                         14 bit: 8191, 16 bit: 32767
float step = (float)(R / (float)L);      normative form: round the quotient to float32
encode: q = clamp(round(v / step), -L, +L);   stored unsigned u = q + L      (u in [0, 2L])
decode: q = (int)u - L;   float v = (float)((float)q * step)
```

`u = 2^n - 1` is never emitted; a decoder **MUST** treat it as a protocol error (invalid message).
Decode must use exactly this float32 arithmetic, with the explicit `(float)` casts as written
(`step` rounded to float32 first, then the product rounded to float32), because the client
baselines its deltas on its own decoded values (Section 11). The casts are normative: a runtime
that keeps extended-precision intermediates (some Mono and JIT configurations do) disagrees in
the last bit, and the decoder's reconstruction then slowly leaves the client's. Rounding at encode time is not
normative: any encoder that produces a valid `u` is decodable (the client uses
`Mathf.RoundToInt`, round-half-to-even).

Why symmetric: an even number of levels over `[-R, R]` (the former `[0, 2^n - 1]` remap) has no
code for zero, so a still component of a delta was sent as plus or minus half a step, alternating
every tick. With `L` levels each side, zero is code `L` and a still component decodes to exactly 0.

Signed fields: absolute position (3x16-bit, `+/-PositionRange`), smallest-three quaternion
components (10-bit, `+/-0.70711`), delta position (11/10/11-bit), delta rotation drop-W components
(8-bit), delta scale and delta uniform scale (8-bit), and the delta single-axis angle (14-bit).

**Unsigned fields** use a linear remap of `[min, max]` onto `[0, 2^n - 1]` with round-to-nearest
and clamp, and the exact inverse remap to decode: absolute scale and absolute uniform scale
(`ScaleMin..ScaleMax`, 16-bit) and the absolute single-axis angle (`0..360`, 14-bit). Every code
`0..2^n - 1` is valid.

### 9.1 The change gate

A property counts as changed only if the encoding that would carry it can see the change: its
delta against the last-sent (decoded) baseline must quantize to a non-zero code, or fall outside
the delta range (which is promoted, Section 10.2).

- *Position:* delta = current - baseline; changed if any of the 11/10/11-bit codes is non-zero
  (that is, a component moved by more than half a step: 1.5/1023/2 in x and z, 1.5/511/2 in y).
- *Rotation:* delta = inverse(baseline) * current with the hemisphere forced to w >= 0; changed
  if any drop-W code `q` is non-zero (a delta outside the drop-W range also counts, and is
  promoted). A delta that drop-W rounds to all zero is not a change, whatever a single-axis
  candidate would encode; Section 6.5 only chooses the encoding for a rotation that did change.
- *Scale:* changed if any 8-bit delta code is non-zero.

Motion below half a step therefore accumulates against the unchanged baseline until it crosses
half a step, then one step is emitted; reconstruction error stays bounded by half a step, and an
object that has stopped emits nothing. (After an absolute event, whose steps are coarser than the
delta steps, the decoded baseline can sit a little off the true value; up to a few small delta
events refine it and then the object is strictly silent.) The same gate is used wherever the client
compares a current transform against a last-sent one: the per-tick diff, the reactivation check
(Section 6.5) and the start-of-recording snapshot (Section 8.5). Uniform-scale detection compares
the three delta components with a tolerance of 0.0005.

**Small scales.** The delta-scale step (range / 127, about 0.0079) is a large relative error on a
small scale, and a delta can integrate to a negative one. When any component of the current
scale has a magnitude below `DeltaChangeGate.SmallScaleThreshold` (0.25, where half a delta step
is already 1.6%), the scale is never sent as a delta: the gate reports a change when the 16-bit
absolute scale code differs from the baseline's, and the event is the absolute scale event
(whole event promoted as in Section 10.2, but not counted as a promotion). At that scale the
uniform tolerance shrinks to one absolute step. A resting small scale re-quantizes to the code it
was sent with, so it emits nothing. No format change.

The gate affects *when* the client sends, not how to decode.

### 9.2 Scalar, 16-bit (unsigned)

`ushort`, remap `[min,max]` -> `[0, 65535]`. Used for scale.

### 9.3 Vector3, 3x16-bit

Each component independently, written x then y then z: per 9.2 for scale, symmetric over
`+/-PositionRange` (`L` = 32767) for position.

### 9.4 Scalar / Vector3, 8-bit

`byte` per component, symmetric over `+/-DeltaScaleRange` (`L` = 127), for delta scale and delta
uniform scale.

### 9.5 Quaternion, smallest-three (4 bytes, absolute rotations)

1. Find the component (x/y/z/w) with the largest absolute value -- the "dropped index". If it is
   negative, negate all four components first (q and -q are the same rotation, so this forces a
   canonical hemisphere). On a tie in magnitude the lowest index wins.
2. Pack a `uint32`: bits 0-1 = dropped index (0=x, 1=y, 2=z, 3=w); then the other three
   components in ascending index order, 10 bits each, symmetric over +/-0.70711 (`L` = 511).
3. To decode: read the three stored components, dequantize, then reconstruct the dropped one as
   `sqrt(max(0, 1 - sumOfSquares))` -- always non-negative, consistent with step 1.

0.70711 is `1/sqrt(2)`, the largest a non-largest component of a unit quaternion can be, so it is
already the tightest correct bound. Not tunable.

### 9.6 Rotation, single axis (2 bytes)

`ushort`: bits 0-1 = axis (0=X, 1=Y, 2=Z; 3 is invalid and a decoder rejects it), bits 2-15 =
14-bit angle in degrees. Range 0..360 for
absolute rotations (unsigned remap, 9), and symmetric over +/-`DeltaSingleAxisAngleRange`
(*tunable*, default 2.0, `L` = 8191) for deltas.

### 9.7 Delta position, packed 11/10/11 (4 bytes)

A `uint32`: x in bits 0-10 (11 bits), y in bits 11-20 (10 bits), z in bits 21-31 (11 bits), each
symmetric over +/-`DeltaPositionRange` (*tunable*, default 1.5): x and z with `L` = 1023, y with
`L` = 511.

Y gets one bit fewer because the three fields have to fit 32 bits; vertical motion is usually the
least precision-critical of the three.

### 9.8 Quaternion, drop-W (3 bytes, delta rotations)

Like 9.5 but always drops W specifically -- forcing W's hemisphere non-negative rather than the
largest component's -- and stores only x/y/z as 8-bit values, symmetric over
+/-`DeltaRotationComponentRange` (*tunable*, default 0.25, `L` = 127).

Decode: dequantize x/y/z, then `w = sqrt(max(0, 1 - x*x - y*y - z*z))`.


## 10. Decoder requirements

### 10.1 Show, Hide and Delete are subtree operations

In Unity, deactivating or destroying a GameObject affects its entire subtree. The protocol follows
that, and emits **one event for the topmost affected object only**. A decoder **MUST** cascade the
effect to that object's descendants.

- `DeleteObject` deletes the identified object and its whole subtree at the time of the event.
- `HideObject` hides the subtree.
- `ShowObject` shows the subtree, except descendants that are individually hidden -- which matches
  both Unity's `activeInHierarchy` and glTF/three.js visibility propagation, so the natural
  implementation is also the correct one.

Where a destroyed subtree's root is itself untracked (a spawned clone whose hierarchy did not
match its template, Section 6.2, or an object created by code the hooks cannot see, with
tracked objects under it -- normally registered as an empty spawn first, Section 6.2), the client emits one `DeleteObject` for each **topmost tracked**
object in that subtree.

**This requires the decoder to maintain a live hierarchy**, which is derivable from what it
already has:

- initial parentage from the scene export's node hierarchy (Section 13.3),
- `InstantiateObject.ParentObjectID` for runtime spawns, plus the template's own hierarchy for
  the spawned children,
- `ReparentObject` for every change thereafter.

The export can contain nodes without an `objectId` (UnityGLTF inserts one between a Camera or
Light node and its children, see 13.3), so a decoder should walk up from a tracked node to its nearest tracked
ancestor rather than assume the direct parent is tracked. A flat `objectId -> transform` map is
**not** sufficient; parentage must be retained.

### 10.2 Clamping versus promotion

Quantization ranges are deliberately tight, so precision is concentrated where motion actually
lives. Out-of-range values are **promoted to a wider encoding**, not clamped.

The asymmetry that forces this: clamping an *absolute* value is self-healing -- the object is
wrong for one frame and recovers. Clamping a *delta* is integrated by the decoder and never
recovered, so the object is permanently displaced. A projectile whose delta clipped for twenty
ticks ends up metres behind where it should be, forever.

`EndSession`'s `HardClamps` counter reports the one case promotion cannot fix: a value outside
even the widest absolute range.

### 10.3 Unknown event types

A decoder that meets an unrecognised type byte **cannot** skip the event: events have no length
field, so their size is only knowable from a type table. The only safe responses are to reject the
message or to abort the stream.

The reference decoder therefore validates a whole message before delivering any event from it
(every type known, no truncated event, the connection's first event a `BeginSession`, no reserved
quantized code, no axis id 3) and rejects it entirely otherwise, so a consumer never sees half a
message.

This is why `BeginSession` carries `ProtocolVersion` and why a decoder must check it up front:
version negotiation is the only defence available. Adding an event type is a breaking change.

### 10.4 Quaternion composition

`Delta*` rotations post-multiply using the Hamilton product: `state = state * delta`. Unity and
`System.Numerics` agree on this convention, so a .NET decoder needs no adjustment. A decoder in
another language must verify its quaternion multiply matches, and should re-normalize periodically
to shed accumulated magnitude error.


## 11. Precision guarantee

The reconstruction error for any property is **bounded by one quantization step of whichever
encoding carried it, independent of how long the session runs** (and by half a step for a
property that has stopped moving, by the change gate of Section 9.1).

This holds because the client encodes deltas against *the value it last actually transmitted* --
decoded back out of the bytes it wrote -- rather than against the true float. The sender therefore
tracks exactly what the decoder reconstructs, and per-tick rounding error cannot compound.

| Quantity | Encoding | Step size | Max per-tick change |
|---|---|---|---|
| Absolute position | 16 bits over +/-500 (L = 32767) | 500/32767 = 0.015259 units | n/a |
| Absolute scale | 16 bits over -1..10 (unsigned) | 0.00016785 units | n/a |
| Absolute rotation | 10 bits/component over +/-0.70711 (L = 511) | 0.70711/511 = 0.0013838 | n/a |
| Absolute single-axis angle | 14 bits over 0..360 (unsigned) | 0.021974 deg | n/a |
| Delta position x,z | 11 bits over +/-1.5 (L = 1023) | 1.5/1023 = 0.0014663 units | 1.5 units |
| Delta position y | 10 bits over +/-1.5 (L = 511) | 1.5/511 = 0.0029354 units | 1.5 units |
| Delta rotation component | 8 bits over +/-0.25 (L = 127) | 0.25/127 = 0.0019685 | about 29 deg (2 asin 0.25 = 28.96) |
| Delta single-axis angle | 14 bits over +/-2 (L = 8191) | 2/8191 = 0.00024417 deg | 2 deg |
| Delta scale | 8 bits over +/-1 (L = 127) | 1/127 = 0.0078740 units | 1.0 units |

At the default 40 Hz capture rate, the per-tick limits correspond to roughly 60 units/s of
translation, 1160 deg/s of rotation via drop-W (a component of 0.25 on one axis), 80 deg/s via the
single-axis form, and 40 units/s of scale change. Exceeding any of them triggers promotion
(Section 10.2) rather than error.

Absolute position is the one hard ceiling: nothing is wider than +/-`PositionRange`, so objects
outside it cannot be recorded correctly and are reported in `HardClamps`.


## 12. Constants summary

| Constant | Value | Source |
|---|---|---|
| Protocol version | 4 (the backend refuses any other) | `Serializer.ProtocolVersion` |
| Ring buffer capacity | max(1 MB, 4 x message size) | `MoodyBluesStreamer.MinRingBufferCapacity`, `RingBufferMessages` (private) |
| Ring buffer headroom per write | `Serializer.MaxEventSize` | `MoodyBluesStreamer.WriteToAccumulator` |
| Max packet (message) size | 8, 32 or 128 KB (config Message Size; default 8 KB) | `MoodyBluesClientConfig.MessageSizeBytes` |
| Max single event size | 32 bytes (`Log`) | `Serializer.MaxEventSize` |
| BeginSession size | 19 bytes | `Serializer.BeginSessionSize` |
| Log text per event | 30 bytes | `Serializer.LogTextBytes` |
| Max log length | 16 KB UTF-8 | `MoodyBluesLog.MaxMessageBytes` |
| Capture rate | 40 Hz default, 1..120 | `MoodyBluesSessionManager.DefaultCaptureHz` |
| Keepalive interval | 5 s real time | `MoodyBluesMaintenanceSystem.KeepAliveIntervalSeconds` |
| Server keepalive (server to client, 1 byte) | 10 s | `ServerConfig.StreamHeartbeatInterval` (backend) |
| Server inactivity timeout | 30 s without an accepted message | `ServerConfig.StreamInactivityTimeout` (backend) |
| Server reconnect grace | 60 s after a drop without `EndSession` | `ServerConfig.ReconnectGracePeriod` (backend) |
| Server max message | 160 KB (close 1009) | `ServerConfig.MaxStreamMessageBytes` (backend) |
| Server max rejected messages per connection | 100 (then close 1002) | `StreamServer.MaxRejectedMessagesPerConnection` (backend) |
| Capture rate range | 1..120 Hz | `MoodyBluesSessionManager.captureHz` |
| Start timeout (handshake + connect) | 60 s | `MoodyBluesSessionManager.StartTimeout` |
| Handshake retry backoff | 1s / 2s / 4s / 8s, then 8s, until the deadline | `MoodyBluesHttpClient.BackoffMillis` (private) |
| Reconnect backoff | 1s / 2s / 4s / 8s, then every 8s, for 60 s of real time | `MoodyBluesMaintenanceSystem.BackoffMillis`, `ReconnectWindow` |
| Overflow flush / pause flush bound | 1 s / 0.5 s | `MoodyBluesStreamer.OverflowFlushTimeout`, `PauseFlushTimeout` |
| Send stall limit (abort and reconnect) | 15 s | `MoodyBluesMaintenanceSystem.SendStallLimit` (private) |
| Close handshake timeout (synchronous stop) | 2 s | `MoodyBluesMaintenanceSystem.CloseTimeout` (private) |
| Stop timeout (`StopRecording`) | 10 s | `MoodyBluesMaintenanceSystem.AsyncStopTimeout` (private) |
| Connection test timeout | 15 s | `MoodyBluesHttpClient.TestConnectionAsync` |
| Session manager execution order | -32000 (scene walk, load state and hash in `Awake`) | `MoodyBluesSessionManager` |
| Tick driver execution order | 1000 (capture tick, automatic start) | `MoodyBluesTickDriver` |
| First ObjectID | 1 (0 reserved) | `MoodyBluesSessionManager._nextObjectId` (private) |
| Max ObjectID | 65535, then refused | `MoodyBluesSessionManager.RegisterTransform` |
| Ring buffer skip marker | byte 0 | `RingBufferAccumulator.SkipMarker` (private) |

Capture rate is sampled in the `LateUpdate` of `MoodyBluesTickDriver` (execution order 1000, so
after the game's other `LateUpdate` calls) on an accumulator of scaled game time
(`Time.deltaTime`: nothing is captured at `timeScale` 0), at most once per frame, with the
leftover clamped to one interval so a hitch builds no backlog. It runs after
animation and all `Update` calls, so it observes the transforms the frame actually rendered,
including physics interpolation. Below the configured rate the effective rate degrades to the
frame rate.


## 13. Handshake and scene export

Each recording (Section 8.5) starts with an HTTP handshake, made with the project's **record key**,
that returns its WebSocket URL and says whether the backend lacks this scene version. The running
game never exports or uploads a scene: that is done from the Unity Editor with the **upload key**
(Sections 13.3 and 13.5).

### 13.1 Handshake

Sequence: `MoodyBluesSessionManager.Awake` walks the scene, assigns ObjectIDs, records every
tracked object's load-time state and computes the scene hash (Section 13.2), all in the same
instant and without network access. It does not export the scene. Each `StartRecording` then
sends the request below.

The component runs at `[DefaultExecutionOrder(-32000)]`, so its `Awake` runs before every other
script's `Awake`: the walk, the load state and the hash all see the scene as saved, and a script
that randomises positions or spawns and destroys in `Awake` or `Start` cannot change the hash.
(A script ordered even earlier still can.) The automatic start and any `StartRecording` call made
before it run in the `Start` of `MoodyBluesTickDriver`, a component the manager adds to its own
GameObject, ordered at 1000 so it runs after every other script's `Start`.

Only one recorder is active at a time. A session manager that wakes while another is active walks
its own scene the same way but records nothing and sends no handshake; it takes over when the
active one is destroyed, so a scene change in which the new scene's `Awake` runs before the old
scene's `OnDestroy` still records the new scene.

```
POST {BackendBaseUrl}/handshake
Content-Type: application/json
X-MoodyBlues-Ingest-Key: mbr_...

{
  "sceneId":     "string",   // Unity's scene-asset GUID, 32 lowercase hex chars
  "sceneHash":   "string",   // 64 lowercase hex chars, SHA-256 -- Section 13.2
  "sessionId":   "string",   // fresh GUID per recording, not persisted
  "buildVersion": "string",  // optional metadata, the rest of this block: Application.version,
  "platform":     "string",  //   Application.platform, Application.unityVersion
  "unityVersion": "string",
  "label":        "string",  // SetLabel(...), max 100 chars
  "tags":         ["string"] // AddTag(...), max 20 tags of 40 chars
}
```

```
200 OK
{
  "webSocketUrl": "wss://host:port/stream",  // must match the record key's host and port
  "streamToken":  "string",                  // sent as a header on the upgrade (Section 2)
  "sceneMissing": false                      // true: the server has no copy of this scene version
}
```

`sceneMissing: true` does not stop the recording. The client logs one warning per recording (upload
the scene from the Editor with *MoodyBlues > Upload Pending Exports*, or build with the upload key
configured), keeps recording, and the session replays once the version arrives.

The optional metadata is cleaned by the server (control characters dropped, text trimmed, blank
becomes absent, tags lowercased and de-duplicated). The client truncates to the limits first,
because the server answers `400` and creates no session for an over-limit value. `sceneId` and
`sessionId` may only contain letters, digits, `-` and `_`, and `sceneHash` must be 64 lowercase
hex characters, or the answer is `400`. A handshake repeated with the same `sessionId` reuses its
session and issues a fresh `streamToken` (the old one stops working); once that session has ended
the answer is `409`.

Refusals, none of which the client retries: `401` (key missing, unknown or rotated), `403`
(recording is paused for the project, the account is suspended, or the key is not a record key),
`429` (the project's concurrent-recording
or per-day recording quota is reached), `507` (the project's storage is full). Each is logged with
what to do about it.

**Connection.** The base URL and the key itself come from one string, the **record key** as the dashboard
shows it, set once for the whole Unity project in *MoodyBlues > Settings* (Project Settings > MoodyBlues),
stored as `MOODYBLUES_RECORD_KEY` in the project's `.env` file (an environment variable of the same name wins). The Editor
reads the `.env` directly (the nearest one searching upward from the project folder, never one
in the home folder); before a Player build a generated asset holds the record key and is deleted after the
build, so builds carry it. A WebGL build gets none, nor does a build in which no built scene (and no
prefab under `Resources`) has a recorder with recording switched on. WebGL players do not record at
all. It is copied from the project's page in the
dashboard and has the form

```
https://mbr_<key>@host[:port][/path]
```

The client splits it: `https://host[:port][/path]` is the base URL, and the user part
(`mbr_...`) is the record key. The URL with the key in it is never requested. Without a valid
record key the recorder stays inert (no scene walk, no backend calls) and logs one
warning. The upload key (`mbu_`) pasted in its place is rejected with a message
saying so. *Test Connection* checks it (Section 13.6).

**Transport safety.** An `http://` key is refused unless the host is `localhost`,
`127.0.0.1` or `::1`. The key and the stream token are only ever sent to the key's
own scheme, host and port: a `webSocketUrl` or `sceneUploadUrl` returned by the server is checked
first (host and port equal to the base URL's; `wss` for an `https` base, `ws` only for the allowed
local `http` case; no credentials in the URL) and refused, with a log, if it does not match.

**Keys.** Each project has two keys, both `prefix + 256 random bits (base64url)`, both sent in the
`X-MoodyBlues-Ingest-Key` header; the header name is shared, the endpoint decides which kind it
accepts, and a valid key of the wrong kind gets 403 naming the kind it needs. The backend stores
SHA-256 of each (indexed, unique) for the lookup and an encrypted copy so the dashboard can show
the keys.

| Key | Prefix | Lives in | Allows |
|---|---|---|---|
| Record | `mbr_` | `MOODYBLUES_RECORD_KEY` in the project's `.env` (or the environment variable); ships in builds through a generated asset deleted after the build; never commit the `.env` | `POST /handshake`, the stream, `GET /connection` |
| Upload | `mbu_` | Editor only: env `MOODYBLUES_UPLOAD_KEY` if set, else `MOODYBLUES_UPLOAD_KEY` in the project's `.env` (outside `Assets/`, kept out of version control); never in a build | `POST /scenes/check`, `POST /scenes/{sceneId}`, `GET /connection` |

The record key ships inside builds, so anyone holding a build can extract it and start recordings
(within the project's quotas); it cannot read anything or upload scenes. Rotating it in the
dashboard locks out every build that has the old key. The upload key can replace the scenes
replays use, which is why it never leaves developer machines and CI. A wrong or missing key gets
401, which the client does not retry.

**Scene config.** The scene's `MoodyBluesClientConfig` asset, on its `MoodyBluesSessionManager`,
is optional. It carries the recording mode, scene export settings, the tunable quantization
ranges and a master `recordingEnabled` switch; without one the defaults apply. `sceneId` is
resolved via `AssetDatabase` in the Editor, or read from the build-time scene-identity holder in a
Player.

On network failure, 408 or 5xx (except 507) the client retries with 1s/2s/4s/8s backoff (then every
8s) until the 60 s start timeout. Every other 4xx, and 507, is final and is not retried: the
request is wrong, or the server has said no.

### 13.2 Scene hash

The hash answers one question: "is the export the backend holds valid for this scene?" It is
computed without exporting anything, and combines two parts plus the export format version
(`SceneHasher.Combine`):

```
sceneHash = SHA-256( "format:" + ExportFormatVersion + "\n" +
                     "content:" + contentHash + "\n" +
                     "structure:" + structuralHash )     lowercase hex
```

**Export format version** (`SceneHasher.ExportFormatVersion`, now 4). A constant describing what the
export contains. It is bumped whenever the export gains or changes data (v2: lightmaps, per-node
lighting extras and the `MOODYBLUES_scene` extension, Section 13.3; v3: per-renderer shadow flags and the subtractive shadow colour and distance; v4: the meshes of disabled renderers and of lower LOD levels are left out), so a client that exports more
produces new scene versions instead of matching the older, poorer `.glb` the backend already holds
for an unchanged scene.

**Content hash** (`SceneContentHashEditor` in the Editor; a Player reads the value the build baked
in, through `SceneContentHash`). SHA-256 over, for every asset in
`AssetDatabase.GetDependencies(scenePath, recursive: true)` sorted by path (ordinal), the path and
`AssetDatabase.GetAssetDependencyHash(path)`, each followed by `\n`. Scripts (`.cs`, `.dll`,
`.asmdef`, `.asmref`) are left out, so a code change alone is not a new version. This catches
mesh, material, texture, shader and prefab edits that move nothing. Only the Editor can compute
it: Play mode does so live, and a build bakes it into the scene-identity holder of each scene. A
Player without a baked value logs a warning and uses an empty string.

**Structural hash** (`SceneHasher.ComputeStructuralHash`), over the same object set and order as
the initial walk, so both sides agree on ordering without communicating it:

1. UTF-8 of the name of the session manager's scene, then one `0x00`.
2. For every ObjectID in walk order, **except UI**: an object with a `RectTransform`, or anywhere
   under one, is skipped entirely (path, ID and pose). It is still walked, keeps its ObjectID and
   counts for sibling indices, so UI placed before other objects still shifts their IDs. UI is left
   out because its layout depends on the screen size and on when `CanvasScaler` and layout groups
   run, which differs between the Editor and the running game's first `Awake`; a saved UI edit
   still produces a new version through the content hash (the scene file is one of its
   dependencies).
   a. UTF-8 of the object's **hierarchy path** -- `"Root[0]/Child[2]/Leaf[0]"`, each step's name
      followed by its sibling index, counted among the *walked* siblings only (skipped objects
      such as `EditorOnly` ones take no index, so Editor and Player agree) -- then one `0x00`.
   b. ObjectID, 2 bytes.
   c. `localPosition` 3x float32, `localRotation` 4x float32, `localScale` 3x float32.
3. SHA-256 of the buffer, lowercase hex.

The hierarchy path rather than the bare name matters: two identically named siblings that swap
order keep the same (name, id) pairs, so a name-only hash would call the scene unchanged. Active state
is not part of the hash. At runtime it is sampled in the session manager's `Awake`, before any
other script's (Section 13.1), over the walk that includes the virtual template library
(Section 6.6); the editor export samples the scene as saved, with the template library built for
real, and gets the same walk. A script that creates, destroys or moves objects in `Awake` or
`Start` therefore does not change the hash; those changes reach the receiver through the
start-of-recording snapshot (Section 8.5). Only a script ordered before the session manager can
make the running scene hash differ from the editor export, and the handshake then reports
`sceneMissing`.

The Editor export computes the hash from the saved scene the same way (the content hash from
`SceneContentHashEditor`, the structural hash from the same walk), so an uploaded export is the one
a build's handshake asks for.

### 13.3 Scene export (glTF)

`SceneGltfExporter` writes the scene as a self-contained `.glb`. It runs only in the Unity Editor
(it lives in the `MoodyBlues.EditorTools` assembly, which is not part of builds; UnityGLTF's own
runtime assemblies are included in builds like those of any installed package), in two
ways:

- **Export Scene on Build** (default on, per scene config). Before a Player build, the Editor opens
  each recorded scene in the build (after the prefab library of each has been brought up to date
  from the scene's references), builds the prefab templates for real, the empty template first
  (`MoodyBluesRuntimeManager.BuildTemplateLibrary`; the empty one is an inactive-by-parent leaf
  node with its `objectId` and no mesh; the running game walks the prefab assets
  instead and reserves the same IDs), assigns IDs with the same walk, exports, deletes the
  templates and restores the scenes that were open. The export is saved under
  `Library/MoodyBlues/Exports/` and uploaded, with the upload key, if the backend lacks that
  version (the upload runs in the background and finishes after the build returns; in batch mode
  the build waits for it, for at most 10 minutes; the scene check has a 30 s deadline). Each saved export is `Library/MoodyBlues/Exports/{sceneId}_{first 16 hash
  chars}.glb` plus a `.json` with the scene id, hash, path, name and time, and is deleted once the
  backend holds that version. The export refuses to run (a warning, nothing exported) while any
  open scene has unsaved changes, and skips a scene with more than 65535 nodes. A failure only
  warns, and the build always continues. If the upload key is not set the
  exports are saved and a warning says how to set it; *MoodyBlues > Upload Pending Exports* sends
  them once it is. A build made without a record key also warns.
- **By hand**, *MoodyBlues > Export This Scene / Export All Scenes*, same steps as the build.

If the backend lacks the version, **recording carries on**: the backend keeps those sessions
waiting until that version is uploaded, then compiles them.

Export rules:

- Exactly the transforms that have an ObjectID are exported, with `ExportDisabledGameObjects =
  true` (inactive objects and the template library are part of the scene), camera-based layer
  culling off and animation export off. EditorOnly objects and the scene-identity holder are not
  exported.
- A disabled `MeshRenderer` or `SkinnedMeshRenderer` contributes no mesh, and of an enabled
  `LODGroup` only LOD0's renderers do. Their nodes are still exported, with their `objectId`, extras
  and children; `shadowCasting`, `receiveShadows` and `lightmap` are left off them. Inactive objects
  keep their meshes, because they can be shown later.
- `SceneGltfExporter` writes `node.extras` on every exported node (through `ObjectIdExportPlugin`,
  the UnityGLTF hook that calls it):
  - `objectId` (ushort) -- **a decoder MUST key off this, never node index or name**;
  - `isHidden` (bool, only when true) -- startup visibility, which the stream deliberately never
    carries because it is static scene state;
  - `invertLook` (bool, only when true) -- the GameObject has a Camera or Light component, so
    UnityGLTF multiplied the exported node rotation by a 180 deg turn about Y (its
    `InvertDirection`). A receiver converting streamed rotations into the GLB's space must apply
    the same turn for these nodes (see 13.4);
  - `camera` (object, only on nodes whose GameObject has a Camera component) -- `index` (int) is
    the camera's 0-based, dense position across all exported cameras: cameras tagged `MainCamera`
    first, then by `Camera.depth` ascending, then by ObjectID ascending (several `MainCamera`s are
    ordered among themselves the same way); `tag` (string) is the GameObject's tag (`MainCamera`,
    `Untagged`, ...).
  - `static` (bool, only when true) -- the GameObject has the Contribute GI static flag;
  - `lightmap` (object, only on nodes whose `MeshRenderer` is lightmapped) -- `index` (int) is the
    index into `MOODYBLUES_scene.lightmaps` (equal to Unity's lightmap index); `scaleOffset`
    `[sx, sy, ox, oy]` is in **glTF UV space**: `lightmapUV = TEXCOORD_1 * (sx, sy) + (ox, oy)`.
    UnityGLTF writes `mesh.uv2` as `TEXCOORD_1` with V flipped (`v' = 1 - v`), so from Unity's
    `renderer.lightmapScaleOffset = (x, y, z, w)`: `sx = x, sy = y, ox = z, oy = 1 - y - w`. The
    lightmap image is stored top row first like every glTF image and is not flipped;
  - `lightBake` (`"realtime"`, `"mixed"` or `"baked"`, only on nodes with a Light) -- from
    `Light.bakingOutput.lightmapBakeType` (`"realtime"` when unknown).
  - `shadowCasting` (`"off"`, `"shadowsOnly"` or `"twoSided"`, only on nodes with a Renderer whose
    `shadowCastingMode` is not On) and `receiveShadows` (`false`, only when the renderer does not receive
    shadows). Absent means Unity's defaults (casts, receives). `shadowsOnly` is a renderer Unity does not draw;
    a viewer that cannot cast without drawing treats it as `twoSided`.
- **Root extension `MOODYBLUES_scene`** (listed in `extensionsUsed`, never in `extensionsRequired`, so
  other glTF viewers ignore it). It describes the scene's lighting for a viewer that wants to look
  like the game. All colours are **linear** RGB `[r, g, b]`.

  ```
  { "version": 1,
    "ambient":  { "cube": [[r,g,b] x 6] },
    "fog":      { "mode": "linear"|"exp"|"exp2", "color": [r,g,b], "density": f, "start": f, "end": f } | null,
    "sky":      { "type": "procedural", "skyTint": [r,g,b], "groundColor": [r,g,b], "exposure": f,
                  "sunSize": f, "sunSizeConvergence": f, "atmosphereThickness": f }
              | { "type": "color", "color": [r,g,b] } | { "type": "other" },
    "sun":      <ObjectID of RenderSettings.sun> | null,
    "lighting": { "mixedMode": "subtractive"|"shadowmask"|"indirect" | null,
                  "subtractiveShadowColor": [r,g,b], "shadowDistance": f },   (last two: subtractive only)
    "post":     { "tonemapping": "none"|"neutral"|"aces", "postExposure": f,
                  "bloom": { "intensity": f, "threshold": f, "tint": [r,g,b] } | null },   (URP only)
    "lightmaps": [ { "texture": <glTF texture index>, "encoding": "rgbm", "range": 8 } ] }
  ```

  - `ambient.cube`: the ambient diffuse light Unity adds to a non-lightmapped surface whose normal
    points along +X, -X, +Y, -Y, +Z, -Z **in glTF space** (glTF +X is Unity -X; Y and Z are the same),
    including `RenderSettings.ambientIntensity`. It is `SphericalHarmonicsL2.Evaluate` of
    `RenderSettings.ambientProbe`, which equals the shaders' `ShadeSH9`, times the intensity.
    Because it is irradiance (an order-2 SH of the ambient gradient), +Y is not the raw sky colour: in
    a Trilight scene it is a blend of sky and equator. A viewer evaluates a world normal `n` with
    the Valve ambient cube: `nSq = n*n; c = nSq.x*(n.x>=0 ? cube[0] : cube[1]) + nSq.y*(n.y>=0 ?
    cube[2] : cube[3]) + nSq.z*(n.z>=0 ? cube[4] : cube[5])`.
  - `fog`: `RenderSettings` fog (Unity semantics: exp `1 - exp(-density*d)`, exp2
    `1 - exp(-(density*d)^2)`, linear between `start` and `end`); null when fog is off.
  - `sky`: `RenderSettings.skybox`. `Skybox/Procedural` exports its material properties; no skybox
    exports the main camera's background colour as `color` (`other` when there is no main camera);
    any other skybox is `other`.
  - `sun`: ObjectID of `RenderSettings.sun`, null if none or not exported. Its direction is the
    node's world -Z (the node has `invertLook`, like every light).
  - `lighting.mixedMode`: the mixed lighting mode the scene was baked with, read from the first baked
    Mixed light in the scene (`Light.bakingOutput.mixedLightingMode`). With no such light: null if the
    scene has no lightmaps, else the Editor's `LightingSettings` mode.
  - `lighting.subtractiveShadowColor` / `lighting.shadowDistance`: only when `mixedMode` is `subtractive`.
    `RenderSettings.subtractiveShadowColor` (linear) and the active URP asset's shadow distance in metres
    (omitted when the pipeline is not URP). They are what URP's `SubtractDirectMainLightFromLightmap` and its
    shadow fade need; a file without them has no subtractive shadows in a viewer.
  - `post`: present only in a URP project whose active pipeline is URP. Built from the default
    volume profiles and the scene's enabled, global Volumes (higher priority wins; local volumes
    are ignored): `Tonemapping.mode`, `ColorAdjustments.postExposure` (EV) and `Bloom` (null when
    inactive or zero intensity; `threshold` as authored, `tint` linear). The URP dependency is
    optional: `MoodyBlues.EditorTools.asmdef` defines `MOODYBLUES_URP` when `com.unity.render-pipelines.universal`
    is installed.
  - `lightmaps`: one entry per `LightmapSettings.lightmaps[i]` (array index == Unity lightmap
    index); `texture` is null if Unity has no colour lightmap in that slot. The image is a lossless
    8-bit RGBA PNG, linear (never sRGB), holding the HDR lightmap **RGBM-encoded**:
    decode `color = rgb * a * range` (range 8), encode `m = ceil(clamp(max(r,g,b)/range, 1/255, 1)
    * 255)/255; rgb = clamp(color/(m*range), 0, 1); a = m`. Brighter values clip at 8.
    Unity stores lightmaps per platform as full HDR (BC6H/half/float), RGBM or double-LDR;
    `LightmapDecoder` reads the texture's format, decodes it on the GPU with the matching formula
    (Unity's `unity_Lightmap_HDR` multipliers) and re-encodes it, so the output does not depend on
    the platform. Gamma colour space projects keep their gamma-space lighting numbers.
    Directional lightmaps and shadowmasks are not exported.
- UnityGLTF inserts an extra node (`<name>-flipped`) between a Camera or Light node and its
  children. It has no extras.
- Mesh compression: UnityGLTF's `KHR_draco_mesh_compression` support is import-only, so the `.glb`
  is uncompressed at the mesh level. The upload is gzipped instead.
- Skinned meshes: UnityGLTF writes a glTF skin for a `SkinnedMeshRenderer` when every one of its
  bones is exported, which the walk guarantees (bones are ordinary Transforms with ObjectIDs, and
  are recorded like any other object). Models imported with *Optimize Game Objects* have no bone
  Transforms, so they export and replay in bind pose; *Validate Scenes* warns about them.
- Saved editor exports hold only the scene, its hash and the GLB. Uploading uses the upload key
  at upload time, so exports saved before the key was set or rotated still go through.
- The upload endpoint answers `400` for a body that is not a binary glTF (it must start with the
  `glTF` magic), `413` past the account's scene size limit (measured after decompression), and
  `507` when the scene-version or storage quota is reached. An upload of a version the server
  already holds is accepted and ignored.
- The server rejects a `.glb` whose JSON chunk has any `buffers[].uri` or `images[].uri` that is not
  a `data:` URI (400). The exporter embeds everything in the binary chunk or as data URIs.

```
POST {sceneUploadUrl}
Content-Type: model/gltf-binary
Content-Encoding: gzip
X-MoodyBlues-Ingest-Key: mbu_...

<gzip-compressed .glb bytes>
```

`sceneUploadUrl` comes from the scene check (Section 13.5) and is validated before the key is sent
(Section 13.1, Transport safety).

### 13.4 Coordinate spaces

The wire stream carries **Unity** local transforms (left-handed). The exported GLB is in
**glTF** space (right-handed), converted by UnityGLTF. A receiver that animates GLB nodes with
streamed values must apply the same conversion UnityGLTF applied at export:

- position `(x, y, z)` becomes `(-x, y, z)`;
- rotation `(x, y, z, w)` becomes `(x, -y, -z, w)`, after first post-multiplying by
  `(0, -1, 0, 0)` for nodes flagged `invertLook`;
- scale is unchanged.

The rotation map is conjugation by the X axis, so it preserves quaternion products: a receiver
can keep accumulating deltas in Unity space exactly as Section 6.4 describes and convert the
result. Seeding a receiver's state from the GLB needs the inverse map (the same position and
component flips, then post-multiplying by `(0, 1, 0, 0)` for `invertLook` nodes).

### 13.5 Scene check

The Editor asks whether the backend holds this scene version before uploading, with the upload key
(`MoodyBluesUploadClient.CheckSceneAsync`). Nothing at runtime calls it.

```
POST {BackendBaseUrl}/scenes/check
Content-Type: application/json
X-MoodyBlues-Ingest-Key: mbu_...

{ "sceneId": "string", "sceneHash": "string" }
```

```
200 OK
{
  "sceneUploadRequired": true,
  "sceneUploadUrl":      "https://host:port/path..."  // only when sceneUploadRequired
}
```

The Editor uploads (Section 13.3) only when `sceneUploadRequired` is true, then deletes its saved
copy of the export. Failures keep the saved export for *Upload Pending Exports*.

### 13.6 Connection test

*MoodyBlues > Test Connection* and the button in *MoodyBlues > Settings* test the record key and the
upload key, each with one request, no retries and a 15 s timeout:

```
GET {BackendBaseUrl}/connection
X-MoodyBlues-Ingest-Key: mbr_... or mbu_...
```

```
200 OK
{ "projectName": "string", "keyKind": "record" | "upload" }
```

Both keys are accepted by this endpoint. The Editor reports a `keyKind` that is not the kind it
expected, 401 (missing, wrong or rotated key), 403 (for example a suspended account) and any other
answer (404 from something that is not a MoodyBlues server, a network error) as they are, one
line per key. Nothing else depends on the result.


## 14. Rejected alternatives

Recorded so they are not re-proposed.

**Durable per-object identity (edit-time GUIDs) to survive scene edits.** Rejected on design
grounds, not cost: see Section 5.1. A recording belongs to the scene revision it was made in, and
making old sessions replayable against new exports is explicitly not a goal. A GUID scheme would
have had to be the identity model from the beginning to be coherent; bolted alongside positional
ObjectIDs it buys only a translation layer for a feature nobody wants, and introduces a new way
for playback to be confidently wrong. `sceneHash` already provides the detection that is actually
needed.

**`Transform.hasChanged` as a change filter.** Unity never resets this flag automatically, and it
is set by any operation that *could* change the matrix without comparing old and new values -- so
it yields false positives. Worse, it is shared global state any script can write: a library that
cleared it would silently break the host game's own use of it. Change detection compares values
instead.

**Quantizing signed fields with an even number of levels over `[-R, R]`.** Zero has no code, so a
still component is sent as plus or minus half a step, alternating each tick; measured on real
recordings that was most delta components. Symmetric quantization (Section 9) makes zero exact.

**An epsilon-based change test finer than the quantization step.** A stopped object then never
counts as stopped: its decoded baseline never equals its true value, so it emitted a delta every
tick forever. The change gate (Section 9.1) asks whether the encoding sees the change instead.

**Clamping out-of-range deltas.** See Section 10.2. The error is permanent rather than
single-frame, so the range is widened per-event instead.

**Storing the true float as the delta baseline.** This is what produces unbounded drift: the
sender and decoder disagree a little every tick and never reconverge. The sender stores the value
it actually transmitted instead (Section 11).

**Splitting a partially-overflowing combined event** into a narrow delta plus a separate absolute
event. A single promoted `TrueTransform` is 19 bytes against 17 for the split, and the selection
logic stays something a person can follow.

**WebSocket ping/pong as keepalive.** A decoder's inactivity timer is re-armed by decoded
messages, not protocol frames, so pings would not prevent the idle-timeout failure. Keepalive has
to be an application-level event.

**Emitting `DeleteObject` per descendant.** The hierarchy is already known to the decoder from the
export plus `InstantiateObject`/`ReparentObject`, so the cascade is derivable. One event per
developer action, with the decoder deriving consequences, keeps the stream a log of *what
happened* rather than of its effects.
