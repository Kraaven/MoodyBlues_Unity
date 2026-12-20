using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using Mono.Collections.Generic;

[assembly: InternalsVisibleTo("MoodyBlues.Tests.ObjectHooks.EditMode")]

namespace MoodyBlues.CodeGen
{
    /// <summary>
    /// Rewrites calls to Unity's object lifetime API (Instantiate, Destroy, SetActive, SetParent and
    /// their overloads) in user assemblies into calls to the hooks in MoodyBluesObjects, so the
    /// recorder sees objects appear, disappear and move without the game being changed. See
    /// DOCUMENTATION.md ("Object hooks") for the user-facing rules. Works on plain bytes, so tests can
    /// drive it without Unity's compile pipeline; <see cref="ObjectHooksPostProcessor"/> is the adapter.
    ///
    /// What is rewritten: <c>call</c>/<c>callvirt</c> of a hooked method, <c>newobj</c> of a hooked
    /// GameObject constructor, and <c>ldftn</c>/<c>ldvirtftn</c> of a hooked method (method group
    /// conversions such as <c>Action&lt;bool&gt; a = go.SetActive</c>). The Unity call and the hook have the same
    /// stack shape, so no other instruction moves and sequence points stay valid. A delegate to a hooked
    /// instance method becomes a delegate to a static method closed over its first argument, the same
    /// shape C# emits for extension methods, behind a null-receiver check that reproduces the CLR's failure.
    ///
    /// Safety: a call with no hook for its exact overload is left alone and reported as a warning;
    /// any unexpected failure returns the assembly unchanged with a warning. It never fails a compile.
    /// </summary>
    internal static class ObjectHooksRewriter
    {
        private const string RuntimeAssembly = "MoodyBlues";
        private const string IgnoreAttribute = "MoodyBlues.MoodyBluesIgnoreObjectHooksAttribute";
        private const string IncludeAttribute = "MoodyBlues.MoodyBluesIncludeObjectHooksAttribute";
        private const string BurstAttribute = "Unity.Burst.BurstCompileAttribute";
        private const string DisableDefine = "MOODYBLUES_NO_OBJECT_HOOKS";
        private const int MaxWarnings = 25;

        // Unity members the hooks are about. A call to one of these names that matches no hook gets a warning.
        private static readonly HashSet<string> WatchedMembers = new HashSet<string>
        {
            "Instantiate", "InstantiateAsync", "Destroy", "DestroyImmediate", "DestroyObject",
            "SetActive", "SetActiveRecursively", "SetGameObjectsActive", "set_active",
            "SetParent", "set_parent", "DetachChildren", "CreatePrimitive", "InstantiateGameObjects", ".ctor",
        };

        private static readonly HashSet<string> WatchedOwners = new HashSet<string> { "Object", "GameObject", "Transform", "TransformHandle" };

        internal static bool ShouldProcess(string name, string[] defines, string[] references)
        {
            if (name == RuntimeAssembly || name == "MoodyBlues.EditorTools" || name.EndsWith(".CodeGen", StringComparison.Ordinal)) return false;

            defines = defines ?? Array.Empty<string>();
            if (Array.IndexOf(defines, DisableDefine) >= 0) return false;

            // Editor-only assemblies (editor folders, asmdefs limited to the Editor platform) are the only
            // ones compiled with this define. Their object calls are tooling, not gameplay.
            if (Array.IndexOf(defines, "UNITY_EDITOR_ONLY_COMPILATION") >= 0) return false;

            return references.Any(r => Path.GetFileName(r) == RuntimeAssembly + ".dll");
        }

        /// <summary>Rewrites one assembly. Never throws: a failure returns it unchanged with a warning.</summary>
        internal static ObjectHooksResult Run(string name, byte[] pe, byte[] pdb, IEnumerable<string> references)
        {
            var warnings = new List<ObjectHooksWarning>();
            try
            {
                return Rewrite(name, pe, pdb, references.ToArray(), warnings);
            }
            catch (Exception e)
            {
                warnings.Add(new ObjectHooksWarning("MoodyBlues object hooks skipped for " + name + ", the assembly is unchanged: " + e));
                return new ObjectHooksResult(null, null, warnings);
            }
        }

        private static ObjectHooksResult Rewrite(string name, byte[] pe, byte[] pdb, string[] references, List<ObjectHooksWarning> warnings)
        {
            var resolver = new ObjectHooksAssemblyResolver(name, references);
            bool hasSymbols = pdb != null && pdb.Length > 0;
            var readerParameters = new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadingMode = ReadingMode.Immediate,
                ReadSymbols = hasSymbols,
                SymbolStream = hasSymbols ? new MemoryStream(pdb) : null,
                SymbolReaderProvider = hasSymbols ? new PortablePdbReaderProvider() : null,
            };

            AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(pe), readerParameters);
            resolver.SetSelf(assembly);

            // Unity lists the test framework among the references of every assembly, so a test assembly is
            // recognised by what its code actually uses.
            bool isTestAssembly = assembly.MainModule.AssemblyReferences.Any(r => r.Name == "nunit.framework" || r.Name == "UnityEngine.TestRunner");
            if (isTestAssembly && !HasAttribute(assembly, IncludeAttribute)) return new ObjectHooksResult(null, null, warnings);
            if (HasAttribute(assembly, IgnoreAttribute)) return new ObjectHooksResult(null, null, warnings);

            string runtimePath = references.First(r => Path.GetFileName(r) == RuntimeAssembly + ".dll");
            ObjectHookTable table = ObjectHookTable.Read(resolver.ResolveFile(runtimePath));
            foreach (string problem in table.Problems) warnings.Add(new ObjectHooksWarning("MoodyBlues object hook table: " + problem));
            if (table.Count == 0) return new ObjectHooksResult(null, null, warnings);

            var rewriter = new Rewriter(assembly.MainModule, table, warnings);
            foreach (TypeDefinition type in assembly.MainModule.GetTypes())
            {
                foreach (MethodDefinition method in type.Methods)
                {
                    if (method.HasBody) rewriter.Process(method);
                }
            }

            if (rewriter.Changed == 0) return new ObjectHooksResult(null, null, warnings);

            var peStream = new MemoryStream();
            var pdbStream = new MemoryStream();
            var writerParameters = new WriterParameters
            {
                WriteSymbols = hasSymbols,
                SymbolStream = hasSymbols ? pdbStream : null,
                SymbolWriterProvider = hasSymbols ? new PortablePdbWriterProvider() : null,
            };
            assembly.Write(peStream, writerParameters);
            return new ObjectHooksResult(peStream.ToArray(), hasSymbols ? pdbStream.ToArray() : null, warnings);
        }

        private static bool HasAttribute(ICustomAttributeProvider provider, string fullName)
        {
            if (!provider.HasCustomAttributes) return false;
            foreach (CustomAttribute a in provider.CustomAttributes)
            {
                if (a.AttributeType.FullName == fullName) return true;
            }

            return false;
        }

        private sealed class Rewriter
        {
            private readonly ModuleDefinition _module;
            private readonly ObjectHookTable _table;
            private readonly List<ObjectHooksWarning> _warningList;
            private readonly Dictionary<MethodDefinition, MethodReference> _imports = new Dictionary<MethodDefinition, MethodReference>();
            private readonly Dictionary<TypeDefinition, bool> _typeSkipped = new Dictionary<TypeDefinition, bool>();
            private int _warnings;

            public int Changed;

            public Rewriter(ModuleDefinition module, ObjectHookTable table, List<ObjectHooksWarning> warnings)
            {
                _module = module;
                _table = table;
                _warningList = warnings;
            }

            public void Process(MethodDefinition method)
            {
                Instruction[] matches = null;
                int count = 0;
                bool grows = false;
                Collection<Instruction> instructions = method.Body.Instructions;

                // Cheap first pass: most methods contain no Unity object call at all.
                for (int i = 0; i < instructions.Count; i++)
                {
                    Instruction instruction = instructions[i];
                    if (!IsRewritable(instruction.OpCode.Code) || !(instruction.Operand is MethodReference reference)) continue;
                    if (!IsWatched(reference)) continue;
                    if (matches == null) matches = new Instruction[instructions.Count];
                    matches[count++] = instruction;
                    if (instruction.OpCode.Code == Code.Ldftn || instruction.OpCode.Code == Code.Ldvirtftn) grows = true;
                }

                if (count == 0 || IsSkipped(method)) return;

                // A hooked delegate creation gains a null-receiver check, so the method grows: widen short branches first, narrow after.
                if (grows) method.Body.SimplifyMacros();
                bool any = false;
                for (int i = 0; i < count; i++) any |= Rewrite(method, matches[i]);
                if (grows) method.Body.OptimizeMacros();
                if (any) Changed++;
            }

            private static bool IsRewritable(Code code) =>
                code == Code.Call || code == Code.Callvirt || code == Code.Newobj || code == Code.Ldftn || code == Code.Ldvirtftn;

            private static bool IsWatched(MethodReference reference)
            {
                MethodReference element = reference is GenericInstanceMethod generic ? generic.ElementMethod : reference;
                TypeReference owner = element.DeclaringType;
                return owner.Namespace == "UnityEngine" && !owner.IsNested && WatchedOwners.Contains(owner.Name) && WatchedMembers.Contains(element.Name);
            }

            private bool Rewrite(MethodDefinition method, Instruction instruction)
            {
                var reference = (MethodReference)instruction.Operand;
                var generic = reference as GenericInstanceMethod;
                MethodReference element = generic != null ? generic.ElementMethod : reference;

                // Only members of the Unity types the table knows about are candidates; anything else sharing a name is not ours.
                if (!_table.OwnerNames.Contains(element.DeclaringType.Name)) return false;

                ObjectHook hook = _table.Find(Signatures.Of(element));
                Code code = instruction.OpCode.Code;
                if (hook == null)
                {
                    if (_table.MemberNames.Contains(element.Name) && element.Name != ".ctor")
                        Warn(method, instruction, "no MoodyBlues hook for " + element.FullName + "; the call is left unhooked and will not be recorded");
                    else if (element.Name == ".ctor" && code == Code.Newobj && element.DeclaringType.Name == "GameObject")
                        Warn(method, instruction, "no MoodyBlues hook for " + element.FullName + "; the construction is left unhooked and will not be audited");
                    return false;
                }

                if (hook.Kind == HookKind.Constructor && code != Code.Newobj) return false;
                if (hook.Kind != HookKind.Constructor && code == Code.Newobj) return false;

                Instruction previous = instruction.Previous;
                if ((code == Code.Call || code == Code.Callvirt) && previous != null && previous.OpCode.Code == Code.Constrained)
                {
                    // The receiver is a managed pointer here; turning it into the hook's reference argument needs a dereference at a point we cannot find.
                    Warn(method, instruction, "constrained call to " + element.FullName + " is left unhooked");
                    return false;
                }

                if ((code == Code.Ldftn || code == Code.Ldvirtftn) && hook.InstanceByRef)
                {
                    Warn(method, instruction, "delegate to " + element.FullName + " (a struct method) is left unhooked");
                    return false;
                }

                MethodReference target = Target(hook, generic);
                switch (code)
                {
                    case Code.Call:
                    case Code.Callvirt:
                    case Code.Newobj:
                        instruction.OpCode = OpCodes.Call;
                        instruction.Operand = target;
                        // A tail call cannot pass references to the caller's frame and gains nothing here; keep the slot so branches into it stay valid.
                        if (previous != null && previous.OpCode.Code == Code.Tail) { previous.OpCode = OpCodes.Nop; previous.Operand = null; }
                        break;

                    case Code.Ldftn:
                        if (hook.Kind != HookKind.Instance || _table.RequireDelegateTarget == null)
                        {
                            instruction.Operand = target;
                            break;
                        }

                        // [receiver] ldftn  ->  [receiver] dup ; ldc 0 ; call Require ; ldftn hook
                        // The first instruction keeps its identity so branches into it still land in the right place.
                        Instruction check = Instruction.Create(OpCodes.Call, RequireTarget());
                        ILProcessor il = method.Body.GetILProcessor();
                        instruction.OpCode = OpCodes.Dup;
                        instruction.Operand = null;
                        Instruction virtualFlag = Instruction.Create(OpCodes.Ldc_I4_0);
                        il.InsertAfter(instruction, virtualFlag);
                        il.InsertAfter(virtualFlag, check);
                        il.InsertAfter(check, Instruction.Create(OpCodes.Ldftn, target));
                        break;

                    case Code.Ldvirtftn:
                        if (hook.Kind != HookKind.Instance) return false;

                        // [receiver receiver] ldvirtftn  ->  [receiver receiver] ldc 1 ; call Require ; ldftn hook
                        // (the compiler's dup supplies the copy Require consumes).
                        if (_table.RequireDelegateTarget == null)
                        {
                            Warn(method, instruction, "delegate to " + element.FullName + " is left unhooked");
                            return false;
                        }

                        Instruction checkVirtual = Instruction.Create(OpCodes.Call, RequireTarget());
                        ILProcessor ilVirtual = method.Body.GetILProcessor();
                        instruction.OpCode = OpCodes.Ldc_I4_1;
                        instruction.Operand = null;
                        ilVirtual.InsertAfter(instruction, checkVirtual);
                        ilVirtual.InsertAfter(checkVirtual, Instruction.Create(OpCodes.Ldftn, target));
                        break;
                }

                return true;
            }

            private MethodReference RequireTarget() => _module.ImportReference(_table.RequireDelegateTarget);

            private MethodReference Target(ObjectHook hook, GenericInstanceMethod callSite)
            {
                if (!_imports.TryGetValue(hook.Method, out MethodReference imported))
                {
                    imported = _module.ImportReference(hook.Method);
                    _imports[hook.Method] = imported;
                }

                if (callSite == null) return imported;

                // The type arguments are already valid in this module (including the caller's own generic parameters), so they are reused as they are.
                var instance = new GenericInstanceMethod(imported);
                foreach (TypeReference argument in callSite.GenericArguments) instance.GenericArguments.Add(argument);
                return instance;
            }

            /// <summary>True for Burst-compiled code, code marked [MoodyBluesIgnoreObjectHooks], and anything compiler-generated from either.</summary>
            private bool IsSkipped(MethodDefinition method)
            {
                if (TypeSkipped(method.DeclaringType)) return true;
                if (MethodMarked(method)) return true;

                // Lambdas, local functions, iterators and async methods live in generated members named after the user method they came from.
                string origin = OriginName(method);
                if (origin == null) return false;
                TypeDefinition outer = method.DeclaringType;
                while (outer.DeclaringType != null && outer.Name.StartsWith("<", StringComparison.Ordinal)) outer = outer.DeclaringType;
                foreach (MethodDefinition candidate in outer.Methods)
                {
                    if (candidate.Name == origin && MethodMarked(candidate)) return true;
                }

                return false;
            }

            private bool TypeSkipped(TypeDefinition type)
            {
                if (_typeSkipped.TryGetValue(type, out bool skipped)) return skipped;
                skipped = HasAttribute(type, IgnoreAttribute) || HasAttribute(type, BurstAttribute) ||
                          (type.DeclaringType != null && TypeSkipped(type.DeclaringType));
                _typeSkipped[type] = skipped;
                return skipped;
            }

            private static bool MethodMarked(MethodDefinition method)
            {
                if (HasAttribute(method, IgnoreAttribute) || HasAttribute(method, BurstAttribute)) return true;
                if (!method.IsSpecialName) return false;

                // [MoodyBluesIgnoreObjectHooks] on a property is stored on the property, not its accessors.
                foreach (PropertyDefinition property in method.DeclaringType.Properties)
                {
                    if ((property.GetMethod == method || property.SetMethod == method) && HasAttribute(property, IgnoreAttribute)) return true;
                }

                return false;
            }

            /// <summary>"Foo" for "&lt;Foo&gt;b__0_0" (lambda), "&lt;Foo&gt;g__Local|0_0" (local function) or a MoveNext in "&lt;Foo&gt;d__3" (iterator/async).</summary>
            private static string OriginName(MethodDefinition method)
            {
                string fromMethod = Between(method.Name);
                if (fromMethod != null) return fromMethod;
                return Between(method.DeclaringType.Name);
            }

            private static string Between(string generated)
            {
                if (generated.Length < 3 || generated[0] != '<') return null;
                int end = generated.IndexOf('>');
                return end > 1 ? generated.Substring(1, end - 1) : null;
            }

            private void Warn(MethodDefinition method, Instruction instruction, string message)
            {
                if (_warnings++ >= MaxWarnings)
                {
                    if (_warnings == MaxWarnings + 1) _warningList.Add(new ObjectHooksWarning("MoodyBlues object hooks: further warnings suppressed"));
                    return;
                }

                SequencePoint point = FindSequencePoint(method, instruction);
                _warningList.Add(new ObjectHooksWarning("MoodyBlues object hooks: " + message + " (in " + method.FullName + ")", point?.Document.Url, point?.StartLine ?? 0));
            }

            private static SequencePoint FindSequencePoint(MethodDefinition method, Instruction instruction)
            {
                if (!method.DebugInformation.HasSequencePoints) return null;
                for (Instruction i = instruction; i != null; i = i.Previous)
                {
                    SequencePoint point = method.DebugInformation.GetSequencePoint(i);
                    if (point != null && !point.IsHidden) return point;
                }

                return null;
            }
        }
    }
}

namespace MoodyBlues.CodeGen
{
    internal readonly struct ObjectHooksWarning
    {
        public readonly string Message;
        public readonly string File;
        public readonly int Line;

        public ObjectHooksWarning(string message, string file = null, int line = 0)
        {
            Message = message;
            File = file;
            Line = line;
        }
    }

    /// <summary>The outcome of a rewrite; <see cref="Pe"/> is null when nothing changed.</summary>
    internal readonly struct ObjectHooksResult
    {
        public readonly byte[] Pe;
        public readonly byte[] Pdb;
        public readonly List<ObjectHooksWarning> Warnings;

        public ObjectHooksResult(byte[] pe, byte[] pdb, List<ObjectHooksWarning> warnings)
        {
            Pe = pe;
            Pdb = pdb;
            Warnings = warnings;
        }
    }
}
