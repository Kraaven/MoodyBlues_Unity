using MoodyBlues.EditorTools;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoodyBlues.Tests
{
    public class MoodyBluesSceneSetupTests
    {
        private Scene _scene;

        [SetUp]
        public void SetUp() => _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        [TearDown]
        public void TearDown() => EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        [Test]
        public void SetUp_AddsBothManagersOnOneObject_SelectsItAndMarksTheSceneDirty()
        {
            string message = MoodyBluesSceneSetup.SetUp(_scene);

            var session = Object.FindAnyObjectByType<MoodyBluesSessionManager>();
            var runtime = Object.FindAnyObjectByType<MoodyBluesRuntimeManager>();
            Assert.IsNotNull(session);
            Assert.AreSame(session.gameObject, runtime.gameObject);
            Assert.AreSame(session.gameObject, Selection.activeGameObject);
            Assert.IsTrue(_scene.isDirty);
            StringAssert.Contains("added MoodyBluesSessionManager", message);
        }

        [Test]
        public void SetUp_RunTwice_ChangesNothingTheSecondTime()
        {
            MoodyBluesSceneSetup.SetUp(_scene);
            string second = MoodyBluesSceneSetup.SetUp(_scene);

            Assert.AreEqual(1, Object.FindObjectsByType<MoodyBluesSessionManager>(FindObjectsInactive.Include).Length);
            Assert.AreEqual(1, Object.FindObjectsByType<MoodyBluesRuntimeManager>(FindObjectsInactive.Include).Length);
            Assert.AreEqual(1, _scene.rootCount);
            StringAssert.Contains("already set up", second);
        }

        [Test]
        public void SetUp_ReusesAnExistingSessionManagersObject_ForTheMissingRuntimeManager()
        {
            var existing = new GameObject("Mine");
            SceneManager.MoveGameObjectToScene(existing, _scene);
            existing.AddComponent<MoodyBluesSessionManager>();

            MoodyBluesSceneSetup.SetUp(_scene);

            Assert.IsNotNull(existing.GetComponent<MoodyBluesRuntimeManager>());
            Assert.AreEqual(1, _scene.rootCount);
        }
    }
}
