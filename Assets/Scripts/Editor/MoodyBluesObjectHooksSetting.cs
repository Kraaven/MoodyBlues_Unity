using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// Switch for the object-call post-processor. The only state is the scripting define
    /// <see cref="Define"/>, which the post-processor reads to skip an assembly, set on every build
    /// target so that switching platform cannot silently change it.
    /// </summary>
    public static class MoodyBluesObjectHooksSetting
    {
        public const string Define = "MOODYBLUES_NO_OBJECT_HOOKS";

        /// <summary>True when every target records object calls automatically.</summary>
        public static bool Enabled
        {
            get => Targets().All(t => !Has(t));
            set => Apply(value);
        }

        /// <summary>False when some targets have the hooks off and others on.</summary>
        public static bool Consistent
        {
            get
            {
                List<NamedBuildTarget> targets = Targets();
                return targets.All(Has) || targets.All(t => !Has(t));
            }
        }

        /// <summary><paramref name="defines"/> with <see cref="Define"/> absent (hooks on) or present once (hooks off); the others keep their order.</summary>
        public static string[] WithHooks(string[] defines, bool enabled)
        {
            if (enabled) return defines.Where(d => d != Define).ToArray();

            int first = Array.IndexOf(defines, Define);
            if (first < 0) return defines.Append(Define).ToArray();
            return defines.Where((d, i) => d != Define || i == first).ToArray();
        }

        private static void Apply(bool enabled)
        {
            foreach (NamedBuildTarget target in Targets())
            {
                try
                {
                    PlayerSettings.GetScriptingDefineSymbols(target, out string[] defines);
                    string[] updated = WithHooks(defines, enabled);
                    if (!updated.SequenceEqual(defines)) PlayerSettings.SetScriptingDefineSymbols(target, updated);
                }
                catch (Exception)
                {
                    // A target this editor has no support for.
                }
            }
        }

        private static bool Has(NamedBuildTarget target)
        {
            PlayerSettings.GetScriptingDefineSymbols(target, out string[] defines);
            return defines.Contains(Define);
        }

        // Targets that throw when asked for their defines are left out.
        private static List<NamedBuildTarget> Targets()
        {
            var candidates = new List<NamedBuildTarget>
            {
                NamedBuildTarget.Standalone, NamedBuildTarget.Android, NamedBuildTarget.iOS, NamedBuildTarget.WebGL, NamedBuildTarget.Server,
            };
            try
            {
                NamedBuildTarget active = NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup);
                if (!candidates.Contains(active)) candidates.Add(active);
            }
            catch (Exception)
            {
                // No active group to add.
            }

            var usable = new List<NamedBuildTarget>();
            foreach (NamedBuildTarget target in candidates)
            {
                try
                {
                    PlayerSettings.GetScriptingDefineSymbols(target, out _);
                    usable.Add(target);
                }
                catch (Exception)
                {
                }
            }
            return usable;
        }
    }
}
