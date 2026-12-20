using System;

namespace MoodyBlues
{
    /// <summary>
    /// Leaves object lifetime calls (Instantiate, Destroy, SetActive, SetParent and the other
    /// overloads in <see cref="MoodyBluesObjects"/>) unhooked inside the marked assembly, class,
    /// struct, method or property. Use it for code that must not be recorded as gameplay, such
    /// as a pooling library's internals or an editor-time tool that runs in play mode.
    /// </summary>
    [AttributeUsage(
        AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct |
        AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property,
        Inherited = false)]
    public sealed class MoodyBluesIgnoreObjectHooksAttribute : Attribute
    {
    }

    /// <summary>
    /// Assembly attribute that opts a test assembly in to object hooking. Test assemblies are
    /// otherwise skipped, so a test that calls Instantiate is not mistaken for gameplay.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly)]
    public sealed class MoodyBluesIncludeObjectHooksAttribute : Attribute
    {
    }

    internal enum HookKind
    {
        Static = 0,
        Instance = 1,
        Constructor = 2,
    }

    /// <summary>
    /// Names the Unity member a <see cref="MoodyBluesObjects"/> method stands in for. The IL
    /// post-processor builds its rewrite table from these (and nothing else), so the table
    /// cannot drift from the API: the hook's parameters are the Unity member's parameters, with
    /// the instance first for <see cref="HookKind.Instance"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class UnityHookAttribute : Attribute
    {
        public readonly Type Owner;
        public readonly HookKind Kind;
        public readonly string MemberName;

        /// <param name="owner">Type declaring the Unity member.</param>
        /// <param name="kind">Static method, instance method or constructor.</param>
        /// <param name="memberName">Unity member name when it differs from the hook's, e.g. "set_parent".</param>
        public UnityHookAttribute(Type owner, HookKind kind = HookKind.Static, string memberName = null)
        {
            Owner = owner;
            Kind = kind;
            MemberName = memberName;
        }
    }
}
