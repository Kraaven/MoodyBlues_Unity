#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MoodyBlues;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>
    /// Signature text for Unity overloads and for the hooks that replace them, built by reflection
    /// from both sides so the two can be compared. Form: <c>Owner.Member&lt;T&gt;(Param,Param)</c>,
    /// types by their reflection Name (Int32, Boolean, ReadOnlySpan&lt;Vector3&gt;), no receiver.
    /// </summary>
    public static class ObjectHooksSignatures
    {
        public static string TypeName(Type t)
        {
            if (t.IsByRef) t = t.GetElementType();
            if (t.IsArray) return TypeName(t.GetElementType()) + "[]";
            if (t.IsGenericParameter) return t.Name;
            if (!t.IsGenericType) return t.Name;

            string name = t.Name.Substring(0, t.Name.IndexOf('`'));
            return name + "<" + string.Join(",", t.GetGenericArguments().Select(TypeName)) + ">";
        }

        public static string Of(string owner, string member, MethodBase method, int skipParameters)
        {
            string generic = method.IsGenericMethodDefinition ? "<T>" : "";
            string parameters = string.Join(",", method.GetParameters().Skip(skipParameters).Select(p => TypeName(p.ParameterType)));
            return $"{owner}.{member}{generic}({parameters})";
        }

        /// <summary>Every public overload of the object lifetime families in this Unity version.</summary>
        public static List<(string Signature, MethodBase Method)> UnityOverloads()
        {
            var result = new List<(string, MethodBase)>();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

            void Collect(Type type, params string[] names)
            {
                foreach (MethodInfo m in type.GetMethods(flags))
                {
                    if (names.Contains(m.Name)) result.Add((Of(type.Name, m.Name, m, 0), m));
                }
            }

            Collect(typeof(Object), "Instantiate", "InstantiateAsync", "Destroy", "DestroyImmediate", "DestroyObject");
            Collect(typeof(GameObject), "SetActive", "SetActiveRecursively", "set_active", "SetGameObjectsActive", "CreatePrimitive", "InstantiateGameObjects");
            Collect(typeof(Transform), "SetParent", "set_parent", "DetachChildren");
            Collect(typeof(TransformHandle), "SetParent", "set_parent", "DetachChildren");
            foreach (ConstructorInfo c in typeof(GameObject).GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                result.Add((Of("GameObject", ".ctor", c, 0), c));
            return result;
        }

        /// <summary>The signature of the Unity member each hook declares itself to replace, sorted.</summary>
        public static string[] Hooks()
        {
            var result = new List<string>();
            foreach (MethodInfo m in typeof(MoodyBluesObjects).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                UnityHookAttribute hook = m.GetCustomAttribute<UnityHookAttribute>();
                if (hook == null) continue;

                string member = hook.Kind == HookKind.Constructor ? ".ctor" : hook.MemberName ?? m.Name;
                result.Add(Of(hook.Owner.Name, member, m, hook.Kind == HookKind.Instance ? 1 : 0));
            }

            result.Sort(StringComparer.Ordinal);
            return result.ToArray();
        }
    }
}
#endif
