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
        // GameObjects made from nothing cannot be replayed (no source prefab to describe them), so they are
        // only reported for the editor audit.
        [UnityHook(typeof(GameObject), HookKind.Constructor)]
        public static GameObject NewGameObject()
        {
            Hit("GameObject..ctor()");
            return Created(new GameObject(), "new GameObject");
        }

        [UnityHook(typeof(GameObject), HookKind.Constructor)]
        public static GameObject NewGameObject(string name)
        {
            Hit("GameObject..ctor(String)");
            return Created(new GameObject(name), "new GameObject");
        }

        [UnityHook(typeof(GameObject), HookKind.Constructor)]
        public static GameObject NewGameObject(string name, params Type[] components)
        {
            Hit("GameObject..ctor(String,Type[])");
            return Created(new GameObject(name, components), "new GameObject");
        }

        [UnityHook(typeof(GameObject))]
        public static GameObject CreatePrimitive(PrimitiveType type)
        {
            Hit("GameObject.CreatePrimitive(PrimitiveType)");
            return Created(GameObject.CreatePrimitive(type), "GameObject.CreatePrimitive");
        }

        [UnityHook(typeof(GameObject))]
        public static void InstantiateGameObjects(EntityId sourceInstanceID, int count, NativeArray<EntityId> newInstanceIDs, NativeArray<EntityId> newTransformInstanceIDs, Scene scene)
        {
            Hit("GameObject.InstantiateGameObjects(EntityId,Int32,NativeArray<EntityId>,NativeArray<EntityId>,Scene)");
            GameObject.InstantiateGameObjects(sourceInstanceID, count, newInstanceIDs, newTransformInstanceIDs, scene);
            if (!newInstanceIDs.IsCreated) return;
            for (int i = 0; i < newInstanceIDs.Length; i++) Created(Resources.EntityIdToObject(newInstanceIDs[i]), "GameObject.InstantiateGameObjects");
        }
    }
}
