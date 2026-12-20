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
        [UnityHook(typeof(GameObject), HookKind.Instance)]
        public static void SetActive(GameObject self, bool value)
        {
            Hit("GameObject.SetActive(Boolean)");
            if (!self)
            {
                self.SetActive(value);
                return;
            }

            bool before = self.activeSelf;
            self.SetActive(value);
            ReportActive(self, before);
        }

        [UnityHook(typeof(GameObject))]
        public static void SetGameObjectsActive(ReadOnlySpan<EntityId> ids, bool active)
        {
            Hit("GameObject.SetGameObjectsActive(ReadOnlySpan<EntityId>,Boolean)");
            List<ActiveSnapshot> snapshots = ListPool<ActiveSnapshot>.Rent();
            try
            {
                for (int i = 0; i < ids.Length; i++) Snapshot(snapshots, Resources.EntityIdToObject(ids[i]));
                GameObject.SetGameObjectsActive(ids, active);
                ReportActive(snapshots);
            }
            finally
            {
                ListPool<ActiveSnapshot>.Return(snapshots);
            }
        }

        [UnityHook(typeof(GameObject))]
        public static void SetGameObjectsActive(NativeArray<EntityId> ids, bool active)
        {
            Hit("GameObject.SetGameObjectsActive(NativeArray<EntityId>,Boolean)");
            List<ActiveSnapshot> snapshots = ListPool<ActiveSnapshot>.Rent();
            try
            {
                for (int i = 0; i < ids.Length; i++) Snapshot(snapshots, Resources.EntityIdToObject(ids[i]));
                GameObject.SetGameObjectsActive(ids, active);
                ReportActive(snapshots);
            }
            finally
            {
                ListPool<ActiveSnapshot>.Return(snapshots);
            }
        }
    }
}
