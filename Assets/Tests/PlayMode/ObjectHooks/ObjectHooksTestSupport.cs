#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using MoodyBlues;
using UnityEngine;
using Object = UnityEngine.Object;

// The post-processor skips test assemblies unless they opt in. This one does, so every plain Unity call
// below runs through MoodyBluesObjects exactly as it would in a game.
[assembly: MoodyBluesIncludeObjectHooks]

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>One entry of what the hooks reported while a log was open.</summary>
    public readonly struct HookEvent
    {
        public readonly string Kind;
        public readonly Object First;
        public readonly Object Second;

        public HookEvent(string kind, Object first, Object second)
        {
            Kind = kind;
            First = first;
            Second = second;
        }

        /// <summary>True for a hook entered (its overload), false for an ObjectEvents call ("@Name").</summary>
        public bool IsHit => !Kind.StartsWith("@", StringComparison.Ordinal);

        public override string ToString() => Kind;
    }

    /// <summary>Records the hooks' test observer for the duration of a using block.</summary>
    public sealed class HookLog : IDisposable
    {
        public readonly List<HookEvent> Events = new List<HookEvent>();

        public HookLog()
        {
            MoodyBluesObjects.Observer = (kind, first, second) => Events.Add(new HookEvent(kind, first, second));
        }

        public string[] Hits => Events.Where(e => e.IsHit).Select(e => e.Kind).ToArray();

        public string[] Notes => Events.Where(e => !e.IsHit).Select(e => e.Kind).ToArray();

        public void Clear() => Events.Clear();

        public void Dispose() => MoodyBluesObjects.Observer = null;
    }
}
#endif
