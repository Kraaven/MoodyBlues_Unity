using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoodyBlues
{
    public static partial class MoodyBluesObjects
    {
        // Destroy rules: only a target that IS a scene GameObject counts. Destroying a component (Unity
        // refuses a Transform) or an asset is never an object-lifetime event for the recorder. Destroy(go, t)
        // with t > 0 is scheduled: the recorder is told when the object actually dies.
        [UnityHook(typeof(Object))]
        public static void Destroy(Object obj)
        {
            Hit("Object.Destroy(Object)");
            GameObject target = DestroyTarget(obj);
            if (target != null) Destroying(target);
            Object.Destroy(obj);
        }

        [UnityHook(typeof(Object))]
        public static void Destroy(Object obj, float t)
        {
            Hit("Object.Destroy(Object,Single)");
            GameObject target = DestroyTarget(obj);
            if (target != null)
            {
                if (t > 0f) DestroyScheduled(target);
                else Destroying(target);
            }
            Object.Destroy(obj, t);
        }

        [UnityHook(typeof(Object))]
        public static void DestroyImmediate(Object obj)
        {
            Hit("Object.DestroyImmediate(Object)");
            GameObject target = DestroyTarget(obj);
            if (target != null) Destroying(target);
            Object.DestroyImmediate(obj);
        }

        [UnityHook(typeof(Object))]
        public static void DestroyImmediate(Object obj, bool allowDestroyingAssets)
        {
            Hit("Object.DestroyImmediate(Object,Boolean)");
            GameObject target = DestroyTarget(obj);
            if (target != null) Destroying(target);
            Object.DestroyImmediate(obj, allowDestroyingAssets);
        }

#pragma warning disable CS0618
        [UnityHook(typeof(Object))]
        public static void DestroyObject(Object obj)
        {
            Hit("Object.DestroyObject(Object)");
            GameObject target = DestroyTarget(obj);
            if (target != null) Destroying(target);
            Object.DestroyObject(obj);
        }

        [UnityHook(typeof(Object))]
        public static void DestroyObject(Object obj, float t)
        {
            Hit("Object.DestroyObject(Object,Single)");
            GameObject target = DestroyTarget(obj);
            if (target != null)
            {
                if (t > 0f) DestroyScheduled(target);
                else Destroying(target);
            }
            Object.DestroyObject(obj, t);
        }
#pragma warning restore CS0618
    }
}
