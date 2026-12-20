using System;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// Test seam. Every outgoing request (handshake, scene check, upload, WebSocket) passes through
    /// <see cref="Check"/>. Each test assembly's SetUpFixture switches <see cref="LoopbackOnly"/> on for the length of a run, after which a
    /// request to any non-loopback host logs an error and throws instead of leaving the machine.
    /// It is off, and costs one bool test per request, everywhere else.
    /// </summary>
    internal static class MoodyBluesNetworkGuard
    {
        internal static bool LoopbackOnly;

        // With domain reload off, a run that was aborted could leave the flag on; every play session
        // starts it off. A PlayMode test run sets it afterwards, in its SetUpFixture.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset() => LoopbackOnly = false;

        internal static void Check(Uri uri)
        {
            if (!LoopbackOnly) return;
            if (uri != null && uri.IsLoopback) return;

            string message = $"MoodyBluesNetworkGuard: a test tried to contact '{uri}'. Tests may only reach a loopback host.";
            Debug.LogError(message);
            throw new InvalidOperationException(message);
        }
    }
}
