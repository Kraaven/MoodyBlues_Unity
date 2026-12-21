<img src="https://kraaven.github.io/MoodyBlues_Package/favicon.svg" alt="MoodyBlues" width="72">

# MoodyBlues Unity project

[Live site](https://moodyblues.kraaven.net) · [Documentation](https://kraaven.github.io/MoodyBlues_Package/) · [Unity package](https://github.com/Kraaven/MoodyBlues_Package)

The development project for the MoodyBlues Unity package: two sample scenes and the tests. To use MoodyBlues in your own game, install the package instead: [MoodyBlues_Package](https://github.com/Kraaven/MoodyBlues_Package).

## Open it

The package is a git submodule in `Packages/com.kraaven.moodyblues`, so clone with it:

```
git clone --recurse-submodules https://github.com/Kraaven/MoodyBlues_Unity.git
```

In a clone made without it, run `git submodule update --init`. The art needs Git LFS. Open the project with Unity 6000.6. To record, add your two keys in **MoodyBlues > Settings**; without them the recorder does nothing.

## What is here

| Path | Holds |
|---|---|
| `Packages/com.kraaven.moodyblues/` | the package, its own repository |
| `Assets/Scenes/SampleScene.unity`, `Assets/Samples/` | a small scene that shows the recorder end to end |
| `Assets/Scenes/PlaygroundScene.unity`, `Assets/Playground/` | a walkable test scene |
| `Assets/MoodyBlues/PrefabLibraries/` | one prefab library asset per scene |
| `Assets/Resources/` | scene config assets and the UnityGLTF settings |
| `Assets/Tests/EditMode/`, `Assets/Tests/PlayMode/` | the package's tests; run them from **Window > General > Test Runner** |

**SampleScene.** `SampleSceneController` starts recording, runs the moving cubes and the ball spawner (a plain `Instantiate` and `Destroy`, recorded because the ball prefab is in the scene's prefab library), and stops after a set time.

**PlaygroundScene.** A low-poly park and a small house with a locked door, a key, a light switch, 12 pickups and a chest, made from Kenney CC0 packs (`Assets/Playground/CREDITS.md`). WASD moves, the mouse looks, Space jumps, Shift sprints, E interacts, Q or G drops, left click throws, Esc frees the cursor. `PlaygroundSession` starts recording once the scene has loaded, stops when `\` is pressed or the scene is torn down, and writes pickups, drops, throws, doors, switches and deposits to `MoodyBluesLog`.

## Changing the package

Commit inside `Packages/com.kraaven.moodyblues` and push it first, then commit the new submodule version here. If you change the wire format, update `Docs/wire-protocol.md` here and the public `protocol.mdx` and `encoding.mdx` pages in the package's `Documentation~/src/content/docs/reference/` in the same change, and the backend with it.

## License

The code in this repository can be read but not used; see `LICENSE`. The package is MIT licensed.
