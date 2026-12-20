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
        [UnityHook(typeof(Transform), HookKind.Instance)]
        public static void SetParent(Transform self, Transform parent)
        {
            Hit("Transform.SetParent(Transform)");
            if (!self)
            {
                self.SetParent(parent);
                return;
            }

            Transform before = self.parent;
            self.SetParent(parent);
            ReportParent(self, before);
        }

        [UnityHook(typeof(Transform), HookKind.Instance)]
        public static void SetParent(Transform self, Transform parent, bool worldPositionStays)
        {
            Hit("Transform.SetParent(Transform,Boolean)");
            if (!self)
            {
                self.SetParent(parent, worldPositionStays);
                return;
            }

            Transform before = self.parent;
            self.SetParent(parent, worldPositionStays);
            ReportParent(self, before);
        }

        [UnityHook(typeof(Transform), HookKind.Instance, "set_parent")]
        public static void SetParentProperty(Transform self, Transform value)
        {
            Hit("Transform.set_parent(Transform)");
            if (!self)
            {
                self.parent = value;
                return;
            }

            Transform before = self.parent;
            self.parent = value;
            ReportParent(self, before);
        }

        [UnityHook(typeof(Transform), HookKind.Instance)]
        public static void DetachChildren(Transform self)
        {
            Hit("Transform.DetachChildren()");
            if (!self || self.childCount == 0)
            {
                self.DetachChildren();
                return;
            }

            List<Transform> children = ListPool<Transform>.Rent();
            try
            {
                for (int i = 0, n = self.childCount; i < n; i++) children.Add(self.GetChild(i));
                self.DetachChildren();
                for (int i = 0; i < children.Count; i++) ReportParent(children[i], self);
            }
            finally
            {
                ListPool<Transform>.Return(children);
            }
        }

        [UnityHook(typeof(TransformHandle), HookKind.Instance)]
        public static void SetParent(ref TransformHandle self, TransformHandle parent)
        {
            Hit("TransformHandle.SetParent(TransformHandle)");
            self.SetParent(parent);
        }

        [UnityHook(typeof(TransformHandle), HookKind.Instance)]
        public static void SetParent(ref TransformHandle self, TransformHandle parent, bool worldPositionStays)
        {
            Hit("TransformHandle.SetParent(TransformHandle,Boolean)");
            self.SetParent(parent, worldPositionStays);
        }

        [UnityHook(typeof(TransformHandle), HookKind.Instance, "set_parent")]
        public static void SetParentProperty(ref TransformHandle self, TransformHandle value)
        {
            Hit("TransformHandle.set_parent(TransformHandle)");
            self.parent = value;
        }

        [UnityHook(typeof(TransformHandle), HookKind.Instance)]
        public static void DetachChildren(ref TransformHandle self)
        {
            Hit("TransformHandle.DetachChildren()");
            self.DetachChildren();
        }
    }
}
