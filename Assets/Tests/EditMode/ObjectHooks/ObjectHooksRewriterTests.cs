using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MoodyBlues.CodeGen;
using Mono.Cecil;
using Mono.Cecil.Cil;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks.EditMode
{
    /// <summary>
    /// Drives the post-processor on hand-built IL: shapes a C# compiler does not normally emit
    /// (prefixes, virtual function pointers, branches at the edge of their range) plus its failure
    /// handling. Rewritten assemblies are loaded and run, not just inspected.
    /// </summary>
    public class ObjectHooksRewriterTests
    {
        private static readonly string[] References =
        {
            typeof(MoodyBluesObjects).Assembly.GetLoadedAssemblyPath(),
            typeof(GameObject).Assembly.GetLoadedAssemblyPath(),
            typeof(object).Assembly.GetLoadedAssemblyPath(),
        };

        private sealed class Synth
        {
            public readonly AssemblyDefinition Assembly;
            public readonly ModuleDefinition Module;
            public readonly TypeDefinition Type;

            public Synth()
            {
                Assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Synth" + Guid.NewGuid().ToString("N"), new Version(1, 0)), "Synth", ModuleKind.Dll);
                Module = Assembly.MainModule;
                Type = new TypeDefinition("Synth", "Cases", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, Module.TypeSystem.Object);
                Module.Types.Add(Type);
            }

            public MethodDefinition Method(string name, TypeReference returnType, params TypeReference[] parameters)
            {
                var method = new MethodDefinition(name, Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, returnType);
                foreach (TypeReference p in parameters) method.Parameters.Add(new ParameterDefinition(p));
                Type.Methods.Add(method);
                return method;
            }

            public MethodReference Import(MethodBase method) => Module.ImportReference(method);

            public TypeReference Import(Type type) => Module.ImportReference(type);

            public byte[] Pe(out byte[] pdb, bool symbols = false)
            {
                var pe = new MemoryStream();
                var pdbStream = new MemoryStream();
                Assembly.Write(pe, new WriterParameters
                {
                    WriteSymbols = symbols,
                    SymbolStream = symbols ? pdbStream : null,
                    SymbolWriterProvider = symbols ? new PortablePdbWriterProvider() : null,
                });
                pdb = symbols ? pdbStream.ToArray() : null;
                return pe.ToArray();
            }
        }

        private static MethodInfo Method(Type type, string name, int genericArity = 0) =>
            type.GetMethods().Single(m => m.Name == name && m.GetGenericArguments().Length == genericArity);

        private static MethodInfo Destroy => typeof(Object).GetMethod("Destroy", new[] { typeof(Object) });

        private static MethodInfo SetActive => typeof(GameObject).GetMethod("SetActive");

        private static ObjectHooksResult Run(Synth synth, bool symbols = false)
        {
            byte[] pe = synth.Pe(out byte[] pdb, symbols);
            return ObjectHooksRewriter.Run(synth.Assembly.Name.Name, pe, pdb, References);
        }

        private static MethodInfo Load(ObjectHooksResult result, string method)
        {
            Assert.IsNotNull(result.Pe, "expected the assembly to be rewritten; warnings: " + string.Join("; ", result.Warnings.Select(w => w.Message)));
            return UnityEngine.Assemblies.CurrentAssemblies.LoadFromBytes(result.Pe, result.Pdb).GetType("Synth.Cases").GetMethod(method);
        }

        private static string[] Warnings(ObjectHooksResult result) => result.Warnings.Select(w => w.Message).ToArray();

        [Test]
        public void TailPrefixIsDroppedAndTheCallRewritten()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void, s.Import(typeof(Object)));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Tail);
            il.Emit(OpCodes.Call, s.Import(Destroy));
            il.Emit(OpCodes.Ret);

            ObjectHooksResult result = Run(s);
            MethodInfo f = Load(result, "F");
            var go = new GameObject("tail");
            // Object.Destroy outside play mode only logs this error; the hook ran and Unity still got the call.
            LogAssert.Expect(LogType.Error, new Regex("Destroy may not be called from edit mode"));
            using (var log = new HookLog())
            {
                f.Invoke(null, new object[] { go });
                Assert.AreEqual(new[] { "Object.Destroy(Object)" }, log.Hits);
            }

            UnityEngine.Object.DestroyImmediate(go);
            MethodDefinition rewritten = AssemblyDefinition.ReadAssembly(new MemoryStream(result.Pe)).MainModule.GetType("Synth.Cases").Methods.First(x => x.Name == "F");
            Assert.IsFalse(rewritten.Body.Instructions.Any(i => i.OpCode.Code == Code.Tail), "a tail call cannot target a hook that takes the caller's references");
        }

        [Test]
        public void ConstrainedCallIsLeftAloneWithAWarning()
        {
            var s = new Synth();
            var t = new GenericParameter("T", Type_Method(s));
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void, new ByReferenceType(t), s.Import(typeof(Transform)));
            m.GenericParameters.Add(t);
            t.Constraints.Add(new GenericParameterConstraint(s.Import(typeof(Transform))));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Constrained, t);
            il.Emit(OpCodes.Callvirt, s.Import(typeof(Transform).GetMethod("SetParent", new[] { typeof(Transform) })));
            il.Emit(OpCodes.Ret);

            ObjectHooksResult result = Run(s);
            Assert.IsNull(result.Pe, "nothing could be rewritten");
            Assert.IsTrue(Warnings(result).Any(w => w.Contains("constrained")), string.Join("; ", Warnings(result)));
        }

        private static IGenericParameterProvider Type_Method(Synth s) => new MethodDefinition("tmp", Mono.Cecil.MethodAttributes.Static, s.Module.TypeSystem.Void);

        [Test]
        public void VirtualFunctionPointerBecomesAHookDelegateAndStillFailsOnNull()
        {
            var s = new Synth();
            TypeReference actionOfBool = s.Import(typeof(Action<bool>));
            MethodDefinition m = s.Method("F", actionOfBool, s.Import(typeof(GameObject)));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldvirtftn, s.Import(SetActive));
            il.Emit(OpCodes.Newobj, s.Import(typeof(Action<bool>).GetConstructors()[0]));
            il.Emit(OpCodes.Ret);

            ObjectHooksResult result = Run(s);
            MethodInfo f = Load(result, "F");
            var go = new GameObject("virtual");
            using (var log = new HookLog())
            {
                var action = (Action<bool>)f.Invoke(null, new object[] { go });
                Assert.AreEqual(typeof(MoodyBluesObjects), action.Method.DeclaringType);
                Assert.AreSame(go, action.Target);
                action(false);
                Assert.AreEqual(new[] { "GameObject.SetActive(Boolean)" }, log.Hits);
                Assert.IsFalse(go.activeSelf);
            }

            UnityEngine.Object.DestroyImmediate(go);
            var thrown = Assert.Throws<TargetInvocationException>(() => f.Invoke(null, new object[] { null }));
            Assert.IsInstanceOf<NullReferenceException>(thrown.InnerException, "ldvirtftn on null throws NullReferenceException");
        }

        [Test]
        public void ShortBranchAcrossAGrowingRewriteIsWidened()
        {
            var s = new Synth();
            TypeReference actionOfBool = s.Import(typeof(Action<bool>));
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Int32, s.Import(typeof(GameObject)), s.Module.TypeSystem.Boolean);
            ILProcessor il = m.Body.GetILProcessor();
            Instruction end = Instruction.Create(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse_S, end);
            for (int i = 0; i < 110; i++) il.Emit(OpCodes.Nop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldftn, s.Import(SetActive));
            il.Emit(OpCodes.Newobj, s.Import(typeof(Action<bool>).GetConstructors()[0]));
            il.Emit(OpCodes.Pop);
            il.Append(end);
            il.Emit(OpCodes.Ret);

            // As built the branch fits in a signed byte; the rewrite adds seven bytes inside it.
            byte[] before = s.Pe(out _);
            MethodDefinition built = AssemblyDefinition.ReadAssembly(new MemoryStream(before)).MainModule.GetType("Synth.Cases").Methods.First(x => x.Name == "F");
            Assert.AreEqual(Code.Brfalse_S, built.Body.Instructions[1].OpCode.Code);

            ObjectHooksResult result = Run(s);
            MethodInfo f = Load(result, "F");
            var go = new GameObject("branch");
            Assert.AreEqual(1, f.Invoke(null, new object[] { go, false }));
            Assert.AreEqual(1, f.Invoke(null, new object[] { go, true }));
            UnityEngine.Object.DestroyImmediate(go);
        }

        [Test]
        public void DelegateOverNullReceiverThrowsLikeTheOriginal()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Import(typeof(Action<bool>)), s.Import(typeof(GameObject)));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldftn, s.Import(SetActive));
            il.Emit(OpCodes.Newobj, s.Import(typeof(Action<bool>).GetConstructors()[0]));
            il.Emit(OpCodes.Ret);

            MethodInfo f = Load(Run(s), "F");
            var thrown = Assert.Throws<TargetInvocationException>(() => f.Invoke(null, new object[] { null }));
            Assert.IsInstanceOf<ArgumentException>(thrown.InnerException);
        }

        [Test]
        public void GenericMethodOverTheCallersOwnTypeParameter()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("Spawn", s.Module.TypeSystem.Object);
            var t = new GenericParameter("T", m);
            t.Constraints.Add(new GenericParameterConstraint(s.Import(typeof(Object))));
            m.GenericParameters.Add(t);
            m.ReturnType = t;
            m.Parameters.Add(new ParameterDefinition(t));

            MethodInfo instantiate = typeof(Object).GetMethods().Single(x => x.Name == "Instantiate" && x.IsGenericMethodDefinition && x.GetParameters().Length == 1);
            var call = new GenericInstanceMethod(s.Import(instantiate));
            call.GenericArguments.Add(t);
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, call);
            il.Emit(OpCodes.Ret);

            MethodInfo spawn = Load(Run(s), "Spawn").MakeGenericMethod(typeof(GameObject));
            var go = new GameObject("generic");
            using (var log = new HookLog())
            {
                var clone = (GameObject)spawn.Invoke(null, new object[] { go });
                Assert.AreEqual(new[] { "Object.Instantiate<T>(T)" }, log.Hits);
                Assert.AreNotSame(go, clone);
                UnityEngine.Object.DestroyImmediate(clone);
            }

            UnityEngine.Object.DestroyImmediate(go);
        }

        [Test]
        public void StructInstanceMethodPassesTheInstanceByReference()
        {
            var s = new Synth();
            TypeReference handle = s.Import(typeof(TransformHandle));
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void, handle, handle);
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarga_S, m.Parameters[0]);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, s.Import(typeof(TransformHandle).GetMethod("SetParent", new[] { typeof(TransformHandle) })));
            il.Emit(OpCodes.Ret);

            MethodInfo f = Load(Run(s), "F");
            var a = new GameObject("a");
            var b = new GameObject("b");
            using (var log = new HookLog())
            {
                f.Invoke(null, new object[] { a.transformHandle, b.transformHandle });
                Assert.AreEqual(new[] { "TransformHandle.SetParent(TransformHandle)" }, log.Hits);
                Assert.AreSame(b.transform, a.transform.parent, "the real SetParent still ran on the struct passed by reference");
            }

            UnityEngine.Object.DestroyImmediate(a);
            UnityEngine.Object.DestroyImmediate(b);
        }

        [Test]
        public void DelegateOverAStructMethodIsLeftAloneWithAWarning()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Import(typeof(Action)));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, s.Import(typeof(TransformHandle).GetMethod("DetachChildren")));
            il.Emit(OpCodes.Newobj, s.Import(typeof(Action).GetConstructors()[0]));
            il.Emit(OpCodes.Ret);

            ObjectHooksResult result = Run(s);
            Assert.IsNull(result.Pe);
            Assert.IsTrue(Warnings(result).Any(w => w.Contains("struct method")), string.Join("; ", Warnings(result)));
        }

        [Test]
        public void OverloadWithoutAHookIsLeftAloneAndOnlyWarns()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void);
            var bogus = new MethodReference("Destroy", s.Module.TypeSystem.Void, s.Import(typeof(Object)));
            bogus.Parameters.Add(new ParameterDefinition(s.Module.TypeSystem.Int32));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, bogus);
            il.Emit(OpCodes.Ret);

            ObjectHooksResult result = Run(s);
            Assert.IsNull(result.Pe, "nothing to rewrite: the assembly is untouched");
            string[] warnings = Warnings(result);
            Assert.AreEqual(1, warnings.Length);
            StringAssert.Contains("no MoodyBlues hook", warnings[0]);
            StringAssert.Contains("Destroy", warnings[0]);
        }

        [Test]
        public void BurstCompiledMethodsAreNotRewritten()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void, s.Import(typeof(Object)));
            var burst = new TypeReference("Unity.Burst", "BurstCompileAttribute", s.Module, new AssemblyNameReference("Unity.Burst", new Version(1, 0)));
            m.CustomAttributes.Add(new CustomAttribute(new MethodReference(".ctor", s.Module.TypeSystem.Void, burst) { HasThis = true }));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, s.Import(Destroy));
            il.Emit(OpCodes.Ret);

            Assert.IsNull(Run(s).Pe);
        }

        [Test]
        public void PortablePdbAndLineNumbersSurvive()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void, s.Import(typeof(Object)));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, s.Import(Destroy));
            il.Emit(OpCodes.Ret);
            var document = new Document("Synth.cs");
            m.DebugInformation.SequencePoints.Add(new SequencePoint(m.Body.Instructions[0], document) { StartLine = 41, EndLine = 41, StartColumn = 1, EndColumn = 10 });
            m.DebugInformation.SequencePoints.Add(new SequencePoint(m.Body.Instructions[1], document) { StartLine = 42, EndLine = 42, StartColumn = 1, EndColumn = 10 });
            m.DebugInformation.SequencePoints.Add(new SequencePoint(m.Body.Instructions[2], document) { StartLine = 43, EndLine = 43, StartColumn = 1, EndColumn = 2 });

            ObjectHooksResult result = Run(s, symbols: true);
            Assert.IsNotNull(result.Pe);
            Assert.IsNotNull(result.Pdb, "the portable PDB must be written back");

            var parameters = new ReaderParameters { ReadSymbols = true, SymbolReaderProvider = new PortablePdbReaderProvider(), SymbolStream = new MemoryStream(result.Pdb) };
            MethodDefinition rewritten = AssemblyDefinition.ReadAssembly(new MemoryStream(result.Pe), parameters).MainModule.GetType("Synth.Cases").Methods.First(x => x.Name == "F");
            CollectionAssert.AreEqual(new[] { 41, 42, 43 }, rewritten.DebugInformation.SequencePoints.Select(p => p.StartLine).ToArray());
            Assert.AreEqual("MoodyBluesObjects", ((MethodReference)rewritten.Body.Instructions[1].Operand).DeclaringType.Name);
        }

        [Test]
        public void NothingToRewriteReturnsNull()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void);
            m.Body.GetILProcessor().Emit(OpCodes.Ret);
            ObjectHooksResult result = Run(s);
            Assert.IsNull(result.Pe);
            Assert.IsEmpty(result.Warnings);
        }

        [Test]
        public void RunningTwiceChangesNothingTheSecondTime()
        {
            var s = new Synth();
            MethodDefinition m = s.Method("F", s.Module.TypeSystem.Void, s.Import(typeof(Object)));
            ILProcessor il = m.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, s.Import(Destroy));
            il.Emit(OpCodes.Ret);

            ObjectHooksResult first = Run(s);
            Assert.IsNotNull(first.Pe);
            ObjectHooksResult second = ObjectHooksRewriter.Run(s.Assembly.Name.Name, first.Pe, first.Pdb, References);
            Assert.IsNull(second.Pe);
        }

        [Test]
        public void ABrokenAssemblyOrReferencesNeverThrow()
        {
            ObjectHooksResult garbage = ObjectHooksRewriter.Run("Garbage", new byte[] { 1, 2, 3, 4 }, null, References);
            Assert.IsNull(garbage.Pe);
            Assert.AreEqual(1, garbage.Warnings.Count);
            StringAssert.Contains("unchanged", garbage.Warnings[0].Message);

            var s = new Synth();
            s.Method("F", s.Module.TypeSystem.Void).Body.GetILProcessor().Emit(OpCodes.Ret);
            byte[] pe = s.Pe(out byte[] pdb);
            ObjectHooksResult noRuntime = ObjectHooksRewriter.Run("Synth", pe, pdb, new[] { "/nowhere/MoodyBlues.dll" });
            Assert.IsNull(noRuntime.Pe);
            Assert.IsNotEmpty(noRuntime.Warnings);
        }
    }
}
