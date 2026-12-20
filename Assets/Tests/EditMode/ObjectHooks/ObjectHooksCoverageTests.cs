using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MoodyBlues.CodeGen;
using Mono.Cecil;
using NUnit.Framework;
using UnityEngine;

namespace MoodyBlues.Tests.ObjectHooks.EditMode
{
    /// <summary>
    /// Fails, naming the signature, when the Unity version in use has an object lifetime overload that
    /// MoodyBluesObjects does not hook. A Unity upgrade that adds an overload shows up here first.
    /// </summary>
    public class ObjectHooksCoverageTests
    {
        // Error-level [Obsolete] in this Unity version: a C# compiler refuses any call to them, so no source
        // assembly can contain one and there is nothing for a hook to catch. If Unity ever downgrades one
        // to a warning this list stops matching and the coverage test below demands a hook.
        private static readonly string[] UncallableOverloads =
        {
            "GameObject.InstantiateGameObjects(Int32,Int32,NativeArray<Int32>,NativeArray<Int32>,Scene)",
            "GameObject.SetActiveRecursively(Boolean)",
            "GameObject.SetGameObjectsActive(NativeArray<Int32>,Boolean)",
            "GameObject.SetGameObjectsActive(ReadOnlySpan<Int32>,Boolean)",
            "GameObject.set_active(Boolean)",
        };

        private static bool IsUncallable(MethodBase method)
        {
            if (method.GetCustomAttribute<ObsoleteAttribute>()?.IsError == true) return true;
            if (!method.IsSpecialName) return false;

            // The `active` property is obsolete as a whole; its setter carries no attribute of its own.
            PropertyInfo property = method.DeclaringType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .FirstOrDefault(p => p.SetMethod == method || p.GetMethod == method);
            return property?.GetCustomAttribute<ObsoleteAttribute>()?.IsError == true;
        }

        [Test]
        public void EveryCallableUnityOverloadHasAHook()
        {
            var hooks = new HashSet<string>(ObjectHooksSignatures.Hooks());
            string[] missing = ObjectHooksSignatures.UnityOverloads()
                .Where(u => !hooks.Contains(u.Signature) && !IsUncallable(u.Method))
                .Select(u => u.Signature).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Assert.IsEmpty(missing, "Unity has overloads with no MoodyBluesObjects hook:\n" + string.Join("\n", missing));
        }

        [Test]
        public void EveryHookReplacesARealUnityOverload()
        {
            var unity = new HashSet<string>(ObjectHooksSignatures.UnityOverloads().Select(u => u.Signature));
            string[] stale = ObjectHooksSignatures.Hooks().Where(h => !unity.Contains(h)).ToArray();
            Assert.IsEmpty(stale, "hooks for overloads Unity no longer has (or that were mistyped):\n" + string.Join("\n", stale));
        }

        [Test]
        public void TheUncallableOverloadsAreExactlyTheKnownOnes()
        {
            string[] uncallable = ObjectHooksSignatures.UnityOverloads().Where(u => IsUncallable(u.Method))
                .Select(u => u.Signature).OrderBy(s => s, StringComparer.Ordinal).ToArray();
            Assert.AreEqual(UncallableOverloads, uncallable);

            var hooks = new HashSet<string>(ObjectHooksSignatures.Hooks());
            Assert.IsEmpty(UncallableOverloads.Where(hooks.Contains), "an uncallable overload must not have a hook (it could not be compiled)");
        }

        [Test]
        public void FamilyCountsAreAsEnumeratedFromUnity()
        {
            string[] all = ObjectHooksSignatures.Hooks();
            int Count(string prefix) => all.Count(s => s.StartsWith(prefix, StringComparison.Ordinal));

            Assert.AreEqual(13, Count("Object.Instantiate(") + Count("Object.Instantiate<T>("), "Object.Instantiate");
            Assert.AreEqual(6, Count("Object.Instantiate("), "non-generic Instantiate");
            Assert.AreEqual(7, Count("Object.Instantiate<T>("), "generic Instantiate");
            Assert.AreEqual(17, Count("Object.InstantiateAsync<T>("), "InstantiateAsync");
            Assert.AreEqual(2, Count("Object.Destroy("), "Destroy");
            Assert.AreEqual(2, Count("Object.DestroyImmediate("), "DestroyImmediate");
            Assert.AreEqual(2, Count("Object.DestroyObject("), "DestroyObject");
            Assert.AreEqual(1, Count("GameObject.SetActive("), "SetActive");
            Assert.AreEqual(2, Count("GameObject.SetGameObjectsActive("), "callable SetGameObjectsActive");
            Assert.AreEqual(3, Count("GameObject..ctor("), "GameObject constructors");
            Assert.AreEqual(1, Count("GameObject.CreatePrimitive("), "CreatePrimitive");
            Assert.AreEqual(1, Count("GameObject.InstantiateGameObjects("), "callable InstantiateGameObjects");
            Assert.AreEqual(4, Count("Transform.") , "Transform: SetParent x2, set_parent, DetachChildren");
            Assert.AreEqual(4, Count("TransformHandle."), "TransformHandle: SetParent x2, set_parent, DetachChildren");
        }

        // The post-processor matches on the metadata of a call site. Rebuild that metadata from Unity's own
        // assembly for every overload and require the table to find it by exact signature.
        [Test]
        public void EveryCallableOverloadIsFoundByItsRealCallSiteSignature()
        {
            AssemblyDefinition runtime = AssemblyDefinition.ReadAssembly(typeof(MoodyBluesObjects).Assembly.GetLoadedAssemblyPath());
            ObjectHookTable table = ObjectHookTable.Read(runtime);
            Assert.IsEmpty(table.Problems, string.Join("\n", table.Problems));
            Assert.AreEqual(ObjectHooksSignatures.Hooks().Length, table.Count);

            AssemblyDefinition unity = AssemblyDefinition.ReadAssembly(typeof(GameObject).Assembly.GetLoadedAssemblyPath());
            string[] wanted = { "UnityEngine.Object", "UnityEngine.GameObject", "UnityEngine.Transform", "UnityEngine.TransformHandle" };
            var notFound = new List<string>();
            int found = 0;
            foreach (TypeDefinition type in unity.MainModule.Types.Where(t => wanted.Contains(t.FullName)))
            {
                foreach (MethodDefinition method in type.Methods.Where(m => m.IsPublic))
                {
                    string name = method.Name;
                    bool family = name == "Instantiate" || name == "InstantiateAsync" || name == "Destroy" || name == "DestroyImmediate" ||
                                  name == "DestroyObject" || name == "SetActive" || name == "SetGameObjectsActive" || name == "SetParent" ||
                                  name == "set_parent" || name == "DetachChildren" || name == "CreatePrimitive" || name == "InstantiateGameObjects" ||
                                  (name == ".ctor" && type.Name == "GameObject");
                    if (!family) continue;

                    bool obsoleteError = method.CustomAttributes.Any(a => a.AttributeType.Name == "ObsoleteAttribute" &&
                                                                          a.ConstructorArguments.Count == 2 && (bool)a.ConstructorArguments[1].Value);
                    if (obsoleteError) continue;

                    if (table.Find(Signatures.Of(method)) == null) notFound.Add(method.FullName);
                    else found++;
                }
            }

            Assert.IsEmpty(notFound, "call-site signatures the table cannot find:\n" + string.Join("\n", notFound));
            Assert.AreEqual(table.Count, found, "every hook should be reachable from exactly one real Unity method");
        }

        [Test]
        public void WillProcessRules()
        {
            string[] withRuntime = { "/x/MoodyBlues.dll", "/x/UnityEngine.CoreModule.dll" };
            string[] without = { "/x/UnityEngine.CoreModule.dll" };
            Assert.IsTrue(ObjectHooksRewriter.ShouldProcess("Assembly-CSharp", new string[0], withRuntime));
            Assert.IsTrue(ObjectHooksRewriter.ShouldProcess("MoodyBlues.Samples", new string[0], withRuntime));
            Assert.IsFalse(ObjectHooksRewriter.ShouldProcess("MoodyBlues", new string[0], withRuntime), "the runtime itself");
            Assert.IsFalse(ObjectHooksRewriter.ShouldProcess("MoodyBlues.EditorTools", new string[0], withRuntime));
            Assert.IsFalse(ObjectHooksRewriter.ShouldProcess("Unity.MoodyBlues.CodeGen", new string[0], withRuntime));
            Assert.IsFalse(ObjectHooksRewriter.ShouldProcess("Other.CodeGen", new string[0], withRuntime));
            Assert.IsFalse(ObjectHooksRewriter.ShouldProcess("Assembly-CSharp", new[] { "MOODYBLUES_NO_OBJECT_HOOKS" }, withRuntime));
            Assert.IsFalse(ObjectHooksRewriter.ShouldProcess("Assembly-CSharp-Editor", new[] { "UNITY_EDITOR", "UNITY_EDITOR_ONLY_COMPILATION" }, withRuntime));
            Assert.IsFalse(ObjectHooksRewriter.ShouldProcess("Unrelated", new string[0], without), "does not reference MoodyBlues");
        }
    }
}
