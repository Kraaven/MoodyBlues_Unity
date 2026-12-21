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
        // A GameObject made from nothing is recorded as a spawn of the scene's built-in empty
        // template: the recorder has no prefab to describe it, but it still has a place in the
        // hierarchy and a pose. The constructor is bracketed like Instantiate because the components
        // passed to it run Awake inside it, and anything they spawn must be registered after it.
        [UnityHook(typeof(GameObject), HookKind.Constructor)]
        public static GameObject NewGameObject()
        {
            Hit("GameObject..ctor()");
            BeginSpawn();
            GameObject go = null;
            try { go = new GameObject(); }
            finally { EndCreate(go, ObjectEvents.NewGameObjectCreation); }
            return go;
        }

        [UnityHook(typeof(GameObject), HookKind.Constructor)]
        public static GameObject NewGameObject(string name)
        {
            Hit("GameObject..ctor(String)");
            BeginSpawn();
            GameObject go = null;
            try { go = new GameObject(name); }
            finally { EndCreate(go, ObjectEvents.NewGameObjectCreation); }
            return go;
        }

        [UnityHook(typeof(GameObject), HookKind.Constructor)]
        public static GameObject NewGameObject(string name, params Type[] components)
        {
            Hit("GameObject..ctor(String,Type[])");
            BeginSpawn();
            GameObject go = null;
            try { go = new GameObject(name, components); }
            finally { EndCreate(go, ObjectEvents.NewGameObjectCreation); }
            return go;
        }

        // Recorded as an empty object: the primitive's mesh and collider are not part of the scene
        // export, so the replay shows nothing at its place (an editor audit note says so).
        [UnityHook(typeof(GameObject))]
        public static GameObject CreatePrimitive(PrimitiveType type)
        {
            Hit("GameObject.CreatePrimitive(PrimitiveType)");
            BeginSpawn();
            GameObject go = null;
            try { go = GameObject.CreatePrimitive(type); }
            finally { EndCreate(go, ObjectEvents.PrimitiveCreation); }
            return go;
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
