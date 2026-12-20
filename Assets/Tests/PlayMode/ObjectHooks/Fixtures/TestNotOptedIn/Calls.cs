
using UnityEngine;

namespace MoodyBlues.Tests.ObjectHooks.Fixtures
{
    /// <summary>One Unity object call in an assembly the post-processor must leave alone.</summary>
    [NUnit.Framework.Category("ObjectHooksFixture")] // uses the test framework, which makes this a test assembly; it holds no tests
    public static class TestNotOptedInCalls
    {
        public static void Destroy(Object o) => Object.Destroy(o);
    }
}
