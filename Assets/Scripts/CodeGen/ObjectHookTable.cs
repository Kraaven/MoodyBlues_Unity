using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mono.Cecil;

namespace MoodyBlues.CodeGen
{
    /// <summary>Mirrors <c>MoodyBlues.HookKind</c> (same values); the attribute stores it as an int.</summary>
    internal enum HookKind
    {
        Static = 0,
        Instance = 1,
        Constructor = 2,
    }

    internal sealed class ObjectHook
    {
        public MethodDefinition Method;
        public HookKind Kind;

        /// <summary>The hooked struct is passed by reference (TransformHandle): such an instance method cannot become a delegate.</summary>
        public bool InstanceByRef;
    }

    /// <summary>
    /// The rewrite table: every public <c>[UnityHook]</c> method of MoodyBluesObjects, keyed by
    /// the full signature of the Unity member it replaces. Read from the compiled MoodyBlues
    /// assembly itself, so the table is the API and cannot drift from it.
    /// </summary>
    internal sealed class ObjectHookTable
    {
        private const string HooksType = "MoodyBlues.MoodyBluesObjects";
        private const string HookAttribute = "MoodyBlues.UnityHookAttribute";

        private readonly Dictionary<string, ObjectHook> _hooks = new Dictionary<string, ObjectHook>();

        /// <summary>Names of Unity members that have a hook in some overload, used to flag the overloads that do not.</summary>
        public readonly HashSet<string> MemberNames = new HashSet<string>();

        /// <summary>Simple names of the Unity types that own hooked members.</summary>
        public readonly HashSet<string> OwnerNames = new HashSet<string>();

        public int Count => _hooks.Count;

        public readonly List<string> Problems = new List<string>();

        /// <summary>The helper that reproduces the CLR's null-receiver failure for rewritten delegates.</summary>
        public MethodDefinition RequireDelegateTarget;

        public static ObjectHookTable Read(AssemblyDefinition runtime)
        {
            var table = new ObjectHookTable();
            TypeDefinition type = runtime.MainModule.GetType(HooksType);
            if (type == null)
            {
                table.Problems.Add("MoodyBlues.dll has no " + HooksType);
                return table;
            }

            table.RequireDelegateTarget = type.Methods.FirstOrDefault(m => m.Name == "RequireDelegateTarget" && m.IsPublic && m.IsStatic);
            if (table.RequireDelegateTarget == null) table.Problems.Add(HooksType + ".RequireDelegateTarget is missing; delegates cannot be hooked");

            foreach (MethodDefinition method in type.Methods)
            {
                if (!method.IsPublic || !method.IsStatic) continue;
                CustomAttribute attribute = method.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == HookAttribute);
                if (attribute == null) continue;
                table.Add(method, attribute);
            }

            return table;
        }

        public ObjectHook Find(string signature) => _hooks.TryGetValue(signature, out ObjectHook hook) ? hook : null;

        private void Add(MethodDefinition method, CustomAttribute attribute)
        {
            var owner = (TypeReference)attribute.ConstructorArguments[0].Value;
            var kind = (HookKind)(int)attribute.ConstructorArguments[1].Value;
            string name = (string)attribute.ConstructorArguments[2].Value;
            if (kind == HookKind.Constructor) name = ".ctor";
            else if (string.IsNullOrEmpty(name)) name = method.Name;

            int skip = 0;
            bool byRef = false;
            if (kind == HookKind.Instance)
            {
                if (method.Parameters.Count == 0)
                {
                    Problems.Add(method.FullName + ": instance hook without a receiver parameter");
                    return;
                }

                TypeReference receiver = method.Parameters[0].ParameterType;
                byRef = receiver.IsByReference;
                if (byRef) receiver = ((ByReferenceType)receiver).ElementType;
                if (receiver.FullName != owner.FullName)
                {
                    Problems.Add(method.FullName + ": receiver is " + receiver.FullName + ", expected " + owner.FullName);
                    return;
                }

                skip = 1;
            }

            string returnType = kind == HookKind.Constructor ? "System.Void" : Signatures.Of(method.ReturnType);
            string key = Signatures.Key(returnType, owner.FullName, name, method.GenericParameters.Count,
                method.Parameters.Skip(skip).Select(p => p.ParameterType));

            if (_hooks.ContainsKey(key))
            {
                Problems.Add(method.FullName + ": two hooks for " + key);
                return;
            }

            _hooks[key] = new ObjectHook { Method = method, Kind = kind, InstanceByRef = byRef };
            MemberNames.Add(name);
            OwnerNames.Add(owner.Name);
        }
    }

    /// <summary>Canonical, scope-free signature text shared by the hook table and the call-site matcher.</summary>
    internal static class Signatures
    {
        public static string Key(string returnType, string owner, string name, int genericArity, IEnumerable<TypeReference> parameters)
        {
            var sb = new StringBuilder();
            sb.Append(returnType).Append(' ').Append(owner).Append("::").Append(name);
            if (genericArity > 0) sb.Append('`').Append(genericArity);
            sb.Append('(');
            bool first = true;
            foreach (TypeReference p in parameters)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(Of(p));
            }

            return sb.Append(')').ToString();
        }

        /// <summary>The key of a Unity method as it is referenced at a call site.</summary>
        public static string Of(MethodReference method)
        {
            return Key(Of(method.ReturnType), method.DeclaringType.FullName, method.Name, method.GenericParameters.Count,
                method.Parameters.Select(p => p.ParameterType));
        }

        public static string Of(TypeReference type)
        {
            switch (type)
            {
                case GenericParameter gp:
                    return (gp.Type == GenericParameterType.Method ? "!!" : "!") + gp.Position;
                case ByReferenceType byRef:
                    return Of(byRef.ElementType) + "&";
                case ArrayType array:
                    return Of(array.ElementType) + (array.Rank == 1 ? "[]" : "[" + new string(',', array.Rank - 1) + "]");
                case PointerType pointer:
                    return Of(pointer.ElementType) + "*";
                case GenericInstanceType instance:
                    return Of(instance.ElementType) + "<" + string.Join(",", instance.GenericArguments.Select(Of)) + ">";
                case IModifierType modifier:
                    return Of(modifier.ElementType);
                default:
                    return type.FullName;
            }
        }
    }
}
