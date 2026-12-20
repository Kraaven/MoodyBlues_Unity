using UnityEditor;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// A test run that was aborted can leave the loopback-only guard on. Entering Play mode from
    /// the editor, and every domain reload, switch it off again; a PlayMode test run turns it on
    /// afterwards, in its SetUpFixture.
    /// </summary>
    [InitializeOnLoad]
    internal static class MoodyBluesNetworkGuardReset
    {
        static MoodyBluesNetworkGuardReset()
        {
            MoodyBluesNetworkGuard.LoopbackOnly = false;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.ExitingEditMode) MoodyBluesNetworkGuard.LoopbackOnly = false;
            };
        }
    }
}
