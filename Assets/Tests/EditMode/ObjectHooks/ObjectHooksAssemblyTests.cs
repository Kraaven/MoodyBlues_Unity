using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using NUnit.Framework;

namespace MoodyBlues.Tests.ObjectHooks.EditMode
{
    /// <summary>
    /// Reads the assemblies Unity compiled (after post-processing) and checks which Unity calls are
    /// left in them. Complements the run-time tests: it also covers code paths no test executes.
    /// </summary>
    public class ObjectHooksAssemblyTests
    {
        private static readonly HashSet<string> Owners = new HashSet<string> { "Object", "GameObject", "Transform", "TransformHandle" };

        private static readonly HashSet<string> Members = new HashSet<string>
        {
            "Instantiate", "InstantiateAsync", "Destroy", "DestroyImmediate", "DestroyObject", "SetActive", "SetActiveRecursively",
            "SetGameObjectsActive", "set_active", "SetParent", "set_parent", "DetachChildren", "CreatePrimitive", "InstantiateGameObjects",
        };

        private static AssemblyDefinition Load(string name)
        {
            string path = Path.Combine("Library", "ScriptAssemblies", name + ".dll");
            Assert.IsTrue(File.Exists(path), path + " should have been compiled");
            return AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(path)));
        }

        private static IEnumerable<(MethodDefinition Method, MethodReference Callee)> Calls(AssemblyDefinition assembly)
        {
            foreach (TypeDefinition type in assembly.MainModule.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
                {
                    foreach (Instruction i in method.Body.Instructions)
                    {
                        if (i.Operand is MethodReference callee) yield return (method, callee);
                    }
                }
            }
        }

        private static bool IsUnityObjectCall(MethodReference callee)
        {
            MethodReference element = callee is GenericInstanceMethod g ? g.ElementMethod : callee;
            TypeReference owner = element.DeclaringType;
            if (owner.Namespace != "UnityEngine" || !Owners.Contains(owner.Name)) return false;
            return Members.Contains(element.Name) || (element.Name == ".ctor" && owner.Name == "GameObject");
        }

        private static string[] Residual(AssemblyDefinition assembly) =>
            Calls(assembly).Where(c => IsUnityObjectCall(c.Callee)).Select(c => c.Method.FullName + " -> " + c.Callee.FullName).ToArray();

        private static int HookCalls(AssemblyDefinition assembly) =>
            Calls(assembly).Count(c => c.Callee.DeclaringType.FullName == "MoodyBlues.MoodyBluesObjects" && c.Callee.Name != "RequireDelegateTarget");

        [Test]
        public void HookedFixtureHasNoUnityObjectCallLeftExceptWhereIgnored()
        {
            AssemblyDefinition fixtures = Load("MoodyBlues.Tests.ObjectHooks.Fixtures");
            string[] residual = Residual(fixtures);
            string[] unexpected = residual.Where(r => !r.Contains("IgnoredCalls")).ToArray();
            Assert.IsEmpty(unexpected, "calls that should have been hooked:\n" + string.Join("\n", unexpected));

            // What is ignored stayed raw, and the neighbour that is not ignored was hooked.
            Assert.IsNotEmpty(residual, "the [MoodyBluesIgnoreObjectHooks] fixtures must keep their raw calls");
            Assert.IsTrue(residual.Any(r => r.Contains("WholeClass")));
            Assert.IsTrue(residual.Any(r => r.Contains("NestedInside")));
            Assert.IsTrue(residual.Any(r => r.Contains("MethodLevel")));
            Assert.IsTrue(residual.Any(r => r.Contains("LambdaInIgnoredMethod")), "lambda inside an ignored method");
            Assert.IsTrue(residual.Any(r => r.Contains("IteratorInIgnoredMethod")), "iterator inside an ignored method");
            Assert.IsTrue(residual.Any(r => r.Contains("LocalFunctionInIgnoredMethod")), "local function inside an ignored method");
            Assert.IsTrue(residual.Any(r => r.Contains("set_IgnoredProperty")), "accessor of an ignored property");
            Assert.IsFalse(residual.Any(r => r.Contains("HookedNeighbour")), "an unmarked neighbour is hooked");
            Assert.Greater(HookCalls(fixtures), 10);
        }

        [Test]
        public void TestAssemblyThatOptedInIsFullyHooked()
        {
            AssemblyDefinition tests = Load("MoodyBlues.Tests.ObjectHooks");
            string[] residual = Residual(tests);
            Assert.IsEmpty(residual, "plain calls left in the opted-in test assembly:\n" + string.Join("\n", residual));
            Assert.Greater(HookCalls(tests), 50);
        }

        [TestCase("MoodyBlues.Tests.ObjectHooks.Fixtures.AssemblyIgnored", "assembly-level [MoodyBluesIgnoreObjectHooks]")]
        [TestCase("MoodyBlues.Tests.ObjectHooks.Fixtures.EditorOnly", "editor-only assembly")]
        [TestCase("MoodyBlues.Tests.ObjectHooks.Fixtures.Disabled", "MOODYBLUES_NO_OBJECT_HOOKS defined")]
        [TestCase("MoodyBlues.Tests.ObjectHooks.Fixtures.TestNotOptedIn", "test assembly that did not opt in")]
        public void SkippedAssembliesKeepTheirRawCalls(string assemblyName, string why)
        {
            AssemblyDefinition assembly = Load(assemblyName);
            Assert.AreEqual(1, Residual(assembly).Length, why + ": the raw Object.Destroy must remain");
            Assert.AreEqual(0, HookCalls(assembly), why);
        }

        [Test]
        public void ProcessedAssemblyKeepsLoadablePdbWithSequencePoints()
        {
            string dll = Path.Combine("Library", "ScriptAssemblies", "MoodyBlues.Tests.ObjectHooks.Fixtures.dll");
            var parameters = new ReaderParameters
            {
                ReadSymbols = true,
                SymbolReaderProvider = new PortablePdbReaderProvider(),
                SymbolStream = new MemoryStream(File.ReadAllBytes(Path.ChangeExtension(dll, ".pdb"))),
            };
            AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(dll)), parameters);
            MethodDefinition method = assembly.MainModule.GetType("MoodyBlues.Tests.ObjectHooks.Fixtures.HookedCalls").Methods.First(m => m.Name == "Branchy");
            Assert.IsTrue(method.DebugInformation.HasSequencePoints);
            Assert.IsTrue(method.DebugInformation.SequencePoints.Any(p => p.Document.Url.EndsWith("HookedCalls.cs")));
        }
    }
}
