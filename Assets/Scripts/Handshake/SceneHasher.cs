using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// Computes the sceneHash sent in the handshake request (see Spec.md Section 13.2). It answers
    /// one question: "is the scene export the backend already holds valid for this scene?" It is
    /// built from two parts, combined by <see cref="Combine"/>:
    ///
    /// - The <b>content hash</b> (SceneContentHash): Unity's own dependency hashes of every asset
    ///   the scene uses -- meshes, materials, textures, shaders, prefabs -- computed in the Editor
    ///   and baked into builds. It catches content edits that move nothing.
    /// - The <b>structural hash</b> (this class): the object set, the ID mapping, the hierarchy,
    ///   and every transform, as the scene actually is at Start -- except UI (see below).
    ///
    /// Neither part needs a GLB export, so the hash is cheap enough to compute on every load.
    ///
    /// WHEN the structural hash samples matters as much as what. At runtime the session manager
    /// walks the scene in the earliest Awake (before any game script), so the walk sees the scene
    /// as saved, exactly as the editor export does. Moves, spawns and destroys that scripts make
    /// afterwards are not part of the hash; the start-of-recording snapshot carries them.
    /// The prefab library is part of the walk (virtually at runtime, see SceneWalk).
    ///
    /// UI is left out of the structural hash: every object with a RectTransform, and everything
    /// under one (<see cref="SceneWalk.Node.IsUi"/>). Unity drives a screen-space Canvas's
    /// RectTransform from the screen size, and CanvasScaler and layout groups run at different
    /// moments in the editor and in the running game's first Awake, so the same scene would hash
    /// differently in the two. UI objects are still walked and keep their ObjectIDs (so UI added
    /// before other objects still shifts their IDs and changes the hash); only their path and pose
    /// are not hashed. A saved UI edit still yields a new version through the content hash, which
    /// includes the scene file itself.
    ///
    /// Structural buffer layout:
    ///   [sceneName UTF8] [0x00]
    ///   for each non-UI ObjectID (walk order):
    ///     [hierarchyPath UTF8] [0x00] [ObjectID 2B LE]   (sibling index counts walked siblings only)
    ///     [localPosition 3xfloat32 LE] [localRotation 4xfloat32 LE] [localScale 3xfloat32 LE]
    /// SHA-256 of the whole buffer, lowercase hex.
    /// </summary>
    public static class SceneHasher
    {
        /// <summary>
        /// Version of what the scene export contains. Folded into the scene hash so that a client
        /// whose export gained data (v2: lightmaps, lighting extras, MOODYBLUES_scene; v3: shadow flags, subtractive shadow settings) produces new scene
        /// versions instead of matching the older, poorer GLB the backend holds for an unchanged scene.
        /// Bump it whenever the export's content changes.
        /// </summary>
        public const int ExportFormatVersion = 3;

        private const int TransformByteCount = 40; // 3 + 4 + 3 floats

        /// <summary>
        /// The structural hash of a walk (<see cref="SceneWalk"/>): ObjectID n is the n-th node. The
        /// running game and the editor export both hash their walk with this. UI nodes
        /// (<see cref="SceneWalk.Node.IsUi"/>) are skipped entirely; the others keep their real
        /// ObjectID (index + 1).
        /// </summary>
        public static string ComputeStructuralHash(string sceneName, IReadOnlyList<SceneWalk.Node> walk)
        {
            // Full hierarchy path rather than the bare name. Two same-named siblings that swap
            // order keep the same (name, id) pairs between runs, so a name-only hash would call
            // the scene unchanged; their paths differ by sibling index, so this does not.
            var paths = new string[walk.Count];
            for (int i = 0; i < walk.Count; i++)
            {
                SceneWalk.Node node = walk[i];
                if (node.IsUi) continue;
                string step = node.Name + "[" + node.SiblingIndex + "]";
                paths[i] = node.Parent < 0 ? step : paths[node.Parent] + "/" + step;
            }

            int size = Encoding.UTF8.GetByteCount(sceneName) + 1;
            for (int i = 0; i < walk.Count; i++)
            {
                if (walk[i].IsUi) continue;
                size += Encoding.UTF8.GetByteCount(paths[i]) + 1; // path + \x00
                size += 2;                                        // ObjectID
                size += TransformByteCount;
            }

            byte[] buffer = new byte[size];
            int offset = 0;

            offset += Encoding.UTF8.GetBytes(sceneName, 0, sceneName.Length, buffer, offset);
            buffer[offset++] = 0x00;

            for (int i = 0; i < walk.Count; i++)
            {
                if (walk[i].IsUi) continue;
                string path = paths[i];
                if (path.Length > 0)
                {
                    offset += Encoding.UTF8.GetBytes(path, 0, path.Length, buffer, offset);
                }
                buffer[offset++] = 0x00;

                int id = i + 1;
                buffer[offset++] = (byte)(id & 0xFF);
                buffer[offset++] = (byte)((id >> 8) & 0xFF);

                WriteTransform(walk[i], buffer, offset);
                offset += TransformByteCount;
            }

            using var sha256 = SHA256.Create();
            return ToLowerHex(sha256.ComputeHash(buffer));
        }

        /// <summary>
        /// The full scene hash sent in the handshake: SHA-256 over the content hash (the assets the
        /// scene uses, see SceneContentHash), the structural hash, and <see cref="ExportFormatVersion"/>.
        /// Lowercase hex. The Editor export and the running game compute it the same way.
        /// </summary>
        public static string Combine(string contentHash, string structuralHash)
        {
            return HashText($"format:{ExportFormatVersion}\ncontent:{contentHash ?? ""}\nstructure:{structuralHash}");
        }

        public static string HashBytes(byte[] bytes)
        {
            using var sha256 = SHA256.Create();
            return ToLowerHex(sha256.ComputeHash(bytes));
        }

        public static string HashText(string text) => HashBytes(Encoding.UTF8.GetBytes(text));

        private static void WriteTransform(in SceneWalk.Node node, byte[] buffer, int offset)
        {
            var span = new Span<byte>(buffer, offset, TransformByteCount);
            Span<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(span);
            floats[0] = node.Position.x;
            floats[1] = node.Position.y;
            floats[2] = node.Position.z;
            floats[3] = node.Rotation.x;
            floats[4] = node.Rotation.y;
            floats[5] = node.Rotation.z;
            floats[6] = node.Rotation.w;
            floats[7] = node.Scale.x;
            floats[8] = node.Scale.y;
            floats[9] = node.Scale.z;
        }

        private static string ToLowerHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
            {
                sb.Append(b.ToString("x2"));
            }
            return sb.ToString();
        }
    }
}
