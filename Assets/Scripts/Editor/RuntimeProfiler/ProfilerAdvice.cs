namespace MoodyBlues.EditorTools.RuntimeProfiler
{
    /// <summary>Short titles and suggested fixes for the causes the profiler knows. Keyed by the finding's key prefix.</summary>
    internal static class ProfilerAdvice
    {
        public static string TitleFor(ProfilerCategory category, string key)
        {
            if (key.StartsWith("created:prefab:")) return "Prefab spawn not in the library";
            if (key.StartsWith("created:clone:")) return "Clone of a scene object";
            if (key.StartsWith("created:untracked:")) return "Object created without the hooks";
            if (key.StartsWith("created:extra:")) return "Untracked object in another scene";
            if (key.StartsWith("created:primitive")) return "Primitive is invisible in the replay";
            if (key.StartsWith("created:")) return "Object created in an unsupported way";
            if (key.StartsWith("tracking:structure:")) return "Spawn changed shape while being created";
            if (key.StartsWith("tracking:ids")) return "ObjectID space exhausted";
            if (key.StartsWith("tracking:clamp")) return "Value outside the recorded range";
            if (key.StartsWith("tracking:promotion")) return "Delta range too tight";
            if (key.StartsWith("tracking:resync")) return "Events dropped, resynced";
            if (key.StartsWith("parent:untracked")) return "Parent is not tracked";
            if (key.StartsWith("parent:inferred")) return "Parent registered as an empty object";
            if (key.StartsWith("destroyed:scheduled")) return "Delayed destroy ran";
            if (key.StartsWith("destroyed:unhooked")) return "Destroyed without the hooks";
            if (key.StartsWith("destroyed:poll")) return "Destroyed without the hooks";
            if (key.StartsWith("replaced:")) return "Transform replaced";
            if (key.StartsWith("parent:poll")) return "Reparented without the hooks";
            if (key.StartsWith("active:poll")) return "Active state changed without the hooks";
            if (key.StartsWith("move:drift")) return "Replay would drift";
            if (key.StartsWith("move:range")) return "Position or scale out of range";
            if (key.StartsWith("move:untracked")) return "Untracked object is moving";
            if (key.StartsWith("setup:assembly:")) return "Assembly not hooked";
            return category.ToString();
        }

        /// <summary>The suggested fix for a row, or an empty string.</summary>
        public static string FixFor(LogEntry e)
        {
            string key = e.Key ?? string.Empty;
            if (key.StartsWith("created:prefab:"))
                return "Add the prefab to the scene's prefab library: reference it from a serialized field on a scene object (or a prefab already in the library) and run Collect Prefabs on the library. Until then every spawn of it is missing from the replay.";
            if (key.StartsWith("created:clone:"))
                return "Spawn a library prefab instead of cloning a scene object, or keep the object in the library so its clones can be described.";
            if (key.StartsWith("created:untracked:"))
                return "Create it through the hooked API: Instantiate of a library prefab from a script in an assembly that references MoodyBlues. If the code lives in an assembly listed under Setup, add a reference to MoodyBlues to it. new GameObject and CreatePrimitive are recorded as empty objects when made through the hooks.";
            if (key.StartsWith("created:extra:"))
                return "Nothing to fix: only the scene with the recorder is recorded. Move the object into that scene if it should appear in the replay.";
            if (key.StartsWith("created:primitive"))
                return "Nothing is lost for movement. To see the shape in the replay, spawn a library prefab with that mesh instead of CreatePrimitive.";
            if (key.StartsWith("created:"))
                return "Add a MoodyBluesRuntimeManager to the scene: new GameObject and CreatePrimitive are recorded as empty objects once the scene has one. InstantiateGameObjects cannot be recorded; use a library prefab.";
            if (key.StartsWith("tracking:structure:"))
                return "Do not add or remove children of a clone in Awake/OnEnable; put them in the prefab, or spawn them as separate library prefabs.";
            if (key.StartsWith("tracking:ids"))
                return "Pool and reuse spawned objects instead of destroying and spawning continuously; ObjectIDs are never reused within a recording.";
            if (key.StartsWith("tracking:clamp") || key.StartsWith("move:range"))
                return "Raise positionRange / scaleMax on the MoodyBluesClientConfig, or keep the object inside the configured range.";
            if (key.StartsWith("tracking:promotion"))
                return "Widen the delta ranges on the MoodyBluesClientConfig to save bytes. Correctness is not affected.";
            if (key.StartsWith("parent:inferred"))
                return "Nothing to fix for placement. To record the object's mesh or components, make it a library prefab and spawn that.";
            if (key.StartsWith("parent:untracked"))
                return "The parent is EditorOnly, or the recording ran out of ObjectIDs (65,535 per run, never reused: pool objects instead of creating new ones).";
            if (key.StartsWith("destroyed:") || key.StartsWith("parent:poll") || key.StartsWith("active:poll"))
                return "Make the change through the hooked API: call Destroy / SetParent / SetActive from an assembly that references MoodyBlues. Likely sources: an Inspector UnityEvent, an Animation or Timeline signal, or a package assembly (see Setup).";
            if (key.StartsWith("replaced:"))
                return "Add the UI component (Canvas, Image, RectTransform...) in the Editor so the object already has its RectTransform when the scene loads, or in a library prefab. Adding it at runtime kills the old Transform, so the replay deletes the object.";
            if (key.StartsWith("move:drift"))
                return "The recorder's baseline for this object no longer matches where it is. Check for another script writing the transform after the capture tick, or a dropped-events resync that never completed.";
            if (key.StartsWith("move:untracked"))
                return "Only objects in the recorded scene are replayed. Move it there, or accept that it is invisible in the replay.";
            if (key.StartsWith("setup:assembly:"))
                return "If this assembly creates, destroys or moves recorded objects, add a reference to the MoodyBlues assembly definition so its Instantiate/Destroy/SetActive/SetParent calls are hooked.";
            return string.Empty;
        }
    }
}
