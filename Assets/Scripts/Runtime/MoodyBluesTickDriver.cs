using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// Runs the parts of the recorder that must come AFTER the game's scripts: the capture tick
    /// (LateUpdate), and the auto start plus any StartRecording calls deferred until the scene has
    /// settled (Start).
    ///
    /// MoodyBluesSessionManager runs at the earliest execution order so its Awake sees the scene as
    /// saved, and Unity applies an execution order to every callback of a component, so its own
    /// LateUpdate would run FIRST and miss other scripts' LateUpdate changes. This component is
    /// ordered at 1000 instead. The manager adds it to its own GameObject after the scene walk, so
    /// it is not part of the walk and has no Transform of its own.
    /// </summary>
    [DefaultExecutionOrder(1000)]
    [DisallowMultipleComponent]
    internal sealed class MoodyBluesTickDriver : MonoBehaviour
    {
        private MoodyBluesSessionManager _owner;

        internal void Bind(MoodyBluesSessionManager owner) => _owner = owner;

        private void Start()
        {
            if (_owner == null)
            {
                Destroy(this);
                return;
            }

            _owner.OnDriverStart();
        }

        private void LateUpdate()
        {
            if (_owner == null)
            {
                // The manager component was destroyed on its own; there is nothing left to drive.
                Destroy(this);
                return;
            }

            _owner.Tick();
        }
    }
}
