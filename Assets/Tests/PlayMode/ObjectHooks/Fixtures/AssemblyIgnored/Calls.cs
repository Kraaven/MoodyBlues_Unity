using MoodyBlues;
using UnityEngine;

[assembly: MoodyBluesIgnoreObjectHooks]

namespace MoodyBlues.Tests.ObjectHooks.Fixtures
{
    /// <summary>One Unity object call in an assembly the post-processor must leave alone.</summary>
    public static class AssemblyIgnoredCalls
    {
        public static void Destroy(Object o) => Object.Destroy(o);
    }
}
