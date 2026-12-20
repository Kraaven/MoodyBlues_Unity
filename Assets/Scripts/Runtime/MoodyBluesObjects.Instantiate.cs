using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoodyBlues
{
    /// <summary>
    /// Hooks for the Object.Instantiate / Object.InstantiateAsync overloads. Each one runs the real Unity
    /// call exactly once and returns exactly what it returned, wrapped so the recorder learns about the
    /// clone with its original. See <see cref="MoodyBluesObjects"/> for the full contract.
    /// </summary>
    public static partial class MoodyBluesObjects
    {
        [UnityHook(typeof(Object))]
        public static Object Instantiate(Object original)
        {
            Hit("Object.Instantiate(Object)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original);

            BeginSpawn();
            Object clone = null;
            try
            {
                clone = Object.Instantiate(original);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static Object Instantiate(Object original, Scene scene)
        {
            Hit("Object.Instantiate(Object,Scene)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, scene);

            BeginSpawn();
            Object clone = null;
            try
            {
                clone = Object.Instantiate(original, scene);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static Object Instantiate(Object original, Transform parent)
        {
            Hit("Object.Instantiate(Object,Transform)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, parent);

            BeginSpawn();
            Object clone = null;
            try
            {
                clone = Object.Instantiate(original, parent);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static Object Instantiate(Object original, Transform parent, bool instantiateInWorldSpace)
        {
            Hit("Object.Instantiate(Object,Transform,Boolean)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, parent, instantiateInWorldSpace);

            BeginSpawn();
            Object clone = null;
            try
            {
                clone = Object.Instantiate(original, parent, instantiateInWorldSpace);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static Object Instantiate(Object original, Vector3 position, Quaternion rotation)
        {
            Hit("Object.Instantiate(Object,Vector3,Quaternion)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, position, rotation);

            BeginSpawn();
            Object clone = null;
            try
            {
                clone = Object.Instantiate(original, position, rotation);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static Object Instantiate(Object original, Vector3 position, Quaternion rotation, Transform parent)
        {
            Hit("Object.Instantiate(Object,Vector3,Quaternion,Transform)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, position, rotation, parent);

            BeginSpawn();
            Object clone = null;
            try
            {
                clone = Object.Instantiate(original, position, rotation, parent);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static T Instantiate<T>(T original) where T : Object
        {
            Hit("Object.Instantiate<T>(T)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original);

            BeginSpawn();
            T clone = null;
            try
            {
                clone = Object.Instantiate(original);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static T Instantiate<T>(T original, InstantiateParameters parameters) where T : Object
        {
            Hit("Object.Instantiate<T>(T,InstantiateParameters)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, parameters);

            BeginSpawn();
            T clone = null;
            try
            {
                clone = Object.Instantiate(original, parameters);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static T Instantiate<T>(T original, Transform parent) where T : Object
        {
            Hit("Object.Instantiate<T>(T,Transform)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, parent);

            BeginSpawn();
            T clone = null;
            try
            {
                clone = Object.Instantiate(original, parent);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static T Instantiate<T>(T original, Transform parent, bool instantiateInWorldSpace) where T : Object
        {
            Hit("Object.Instantiate<T>(T,Transform,Boolean)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, parent, instantiateInWorldSpace);

            BeginSpawn();
            T clone = null;
            try
            {
                clone = Object.Instantiate(original, parent, instantiateInWorldSpace);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation) where T : Object
        {
            Hit("Object.Instantiate<T>(T,Vector3,Quaternion)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, position, rotation);

            BeginSpawn();
            T clone = null;
            try
            {
                clone = Object.Instantiate(original, position, rotation);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation, InstantiateParameters parameters) where T : Object
        {
            Hit("Object.Instantiate<T>(T,Vector3,Quaternion,InstantiateParameters)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, position, rotation, parameters);

            BeginSpawn();
            T clone = null;
            try
            {
                clone = Object.Instantiate(original, position, rotation, parameters);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation, Transform parent) where T : Object
        {
            Hit("Object.Instantiate<T>(T,Vector3,Quaternion,Transform)");
            GameObject source = ResolveGameObject(original);
            if (source == null) return Object.Instantiate(original, position, rotation, parent);

            BeginSpawn();
            T clone = null;
            try
            {
                clone = Object.Instantiate(original, position, rotation, parent);
                return clone;
            }
            finally
            {
                EndSpawn(source, clone);
            }
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T)");
            return TrackAsync(Object.InstantiateAsync(original), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32)");
            return TrackAsync(Object.InstantiateAsync(original, count), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, ReadOnlySpan<Vector3> positions, ReadOnlySpan<Quaternion> rotations) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>)");
            return TrackAsync(Object.InstantiateAsync(original, count, positions, rotations), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, ReadOnlySpan<Vector3> positions, ReadOnlySpan<Quaternion> rotations, InstantiateParameters parameters, CancellationToken cancellationToken) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>,InstantiateParameters,CancellationToken)");
            return TrackAsync(Object.InstantiateAsync(original, count, positions, rotations, parameters, cancellationToken), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, InstantiateParameters parameters, CancellationToken cancellationToken) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,InstantiateParameters,CancellationToken)");
            return TrackAsync(Object.InstantiateAsync(original, count, parameters, cancellationToken), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, Transform parent) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,Transform)");
            return TrackAsync(Object.InstantiateAsync(original, count, parent), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, Transform parent, ReadOnlySpan<Vector3> positions, ReadOnlySpan<Quaternion> rotations) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,Transform,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>)");
            return TrackAsync(Object.InstantiateAsync(original, count, parent, positions, rotations), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, Transform parent, ReadOnlySpan<Vector3> positions, ReadOnlySpan<Quaternion> rotations, CancellationToken cancellationToken) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,Transform,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>,CancellationToken)");
            return TrackAsync(Object.InstantiateAsync(original, count, parent, positions, rotations, cancellationToken), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, Transform parent, Vector3 position, Quaternion rotation) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,Transform,Vector3,Quaternion)");
            return TrackAsync(Object.InstantiateAsync(original, count, parent, position, rotation), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, Transform parent, Vector3 position, Quaternion rotation, CancellationToken cancellationToken) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,Transform,Vector3,Quaternion,CancellationToken)");
            return TrackAsync(Object.InstantiateAsync(original, count, parent, position, rotation, cancellationToken), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, Vector3 position, Quaternion rotation) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,Vector3,Quaternion)");
            return TrackAsync(Object.InstantiateAsync(original, count, position, rotation), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, int count, Vector3 position, Quaternion rotation, InstantiateParameters parameters, CancellationToken cancellationToken) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Int32,Vector3,Quaternion,InstantiateParameters,CancellationToken)");
            return TrackAsync(Object.InstantiateAsync(original, count, position, rotation, parameters, cancellationToken), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, InstantiateParameters parameters, CancellationToken cancellationToken) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,InstantiateParameters,CancellationToken)");
            return TrackAsync(Object.InstantiateAsync(original, parameters, cancellationToken), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, Transform parent) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Transform)");
            return TrackAsync(Object.InstantiateAsync(original, parent), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, Transform parent, Vector3 position, Quaternion rotation) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Transform,Vector3,Quaternion)");
            return TrackAsync(Object.InstantiateAsync(original, parent, position, rotation), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, Vector3 position, Quaternion rotation) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Vector3,Quaternion)");
            return TrackAsync(Object.InstantiateAsync(original, position, rotation), original);
        }

        [UnityHook(typeof(Object))]
        public static AsyncInstantiateOperation<T> InstantiateAsync<T>(T original, Vector3 position, Quaternion rotation, InstantiateParameters parameters, CancellationToken cancellationToken) where T : Object
        {
            Hit("Object.InstantiateAsync<T>(T,Vector3,Quaternion,InstantiateParameters,CancellationToken)");
            return TrackAsync(Object.InstantiateAsync(original, position, rotation, parameters, cancellationToken), original);
        }
    }
}
