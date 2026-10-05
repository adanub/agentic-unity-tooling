using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Global editor / project / scene state readers. All return aggregate data with no
    /// target parameters, so they are safe and cheap to call at any time.
    /// </summary>
    public static class EditorInfoCommands
    {
        [McpRoute("editor/state", "Editor state: play/pause/compile/update flags, active scene, selection count.")]
        public static object GetState(JObject args)
        {
            var scene = SceneManager.GetActiveScene();
            return new Dictionary<string, object>
            {
                { "isPlaying", EditorApplication.isPlaying },
                { "isPaused", EditorApplication.isPaused },
                { "isCompiling", EditorApplication.isCompiling },
                { "isUpdating", EditorApplication.isUpdating },
                { "activeScene", scene.name },
                { "activeScenePath", scene.path },
                { "activeSceneDirty", scene.isDirty },
                { "selectionCount", Selection.objects is not null ? Selection.objects.Length : 0 },
            };
        }

        [McpRoute("project/info", "Project info: name, paths, Unity version, render pipeline, build target, scene count.")]
        public static object GetProjectInfo(JObject args)
        {
            var rp = GraphicsSettings.currentRenderPipeline;
            return new Dictionary<string, object>
            {
                { "projectName", Application.productName },
                { "companyName", Application.companyName },
                { "unityVersion", Application.unityVersion },
                { "projectPath", ProjectPath() },
                { "dataPath", Application.dataPath },
                { "platform", Application.platform.ToString() },
                { "renderPipeline", rp != null ? rp.GetType().Name : "Built-in" },
                { "activeBuildTarget", EditorUserBuildSettings.activeBuildTarget.ToString() },
                { "scenesInBuildSettings", EditorBuildSettings.scenes.Length },
            };
        }

        [McpRoute("scene/info", "Open scene(s): name, path, loaded/dirty/active state, root object count.")]
        public static object GetSceneInfo(JObject args)
        {
            var active = SceneManager.GetActiveScene();
            var scenes = new List<object>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var s = SceneManager.GetSceneAt(i);
                scenes.Add(new Dictionary<string, object>
                {
                    { "name", s.name },
                    { "path", s.path },
                    { "isLoaded", s.isLoaded },
                    { "isDirty", s.isDirty },
                    { "isActive", s == active },
                    { "rootCount", s.isLoaded ? s.rootCount : 0 },
                });
            }
            return new Dictionary<string, object> { { "sceneCount", SceneManager.sceneCount }, { "scenes", scenes } };
        }

        [McpRoute("scene/stats", "Scene totals, overall and per scene: objects, renderers, lights, cameras, colliders, verts, tris.")]
        public static object GetSceneStats(JObject args)
        {
            var allScenes = new SceneStats();
            var statsByScene = new List<object>();
            foreach (var group in InspectionUtil.EnumerateSceneGroups())
            {
                var inGroup = new SceneStats();
                foreach (var go in group.GameObjects)
                    inGroup.Add(go);
                allScenes.Add(inGroup);

                var entry = group.Describe();
                inGroup.WriteTo(entry);
                statsByScene.Add(entry);
            }

            var result = new Dictionary<string, object>();
            allScenes.WriteTo(result);
            result["scenes"] = statsByScene;
            return result;
        }

        private sealed class SceneStats
        {
            private static readonly List<Renderer> Renderers = new List<Renderer>();
            private static readonly List<Light> Lights = new List<Light>();
            private static readonly List<Camera> Cameras = new List<Camera>();
            private static readonly List<Collider> Colliders3D = new List<Collider>();
            private static readonly List<Collider2D> Colliders2D = new List<Collider2D>();
            private static readonly List<MeshFilter> MeshFilters = new List<MeshFilter>();

            private int _gameObjects, _renderers, _lights, _realtimeLights, _bakedLights, _shadowLights;
            private int _cameras, _colliders3D, _colliders2D;
            private long _vertices, _triangles;

            public void Add(GameObject go)
            {
                _gameObjects++;

                go.GetComponents(Renderers);
                _renderers += Renderers.Count;
                foreach (var r in Renderers)
                    if (r is SkinnedMeshRenderer skinned) AccumulateMesh(skinned.sharedMesh);

                go.GetComponents(MeshFilters);
                foreach (var mf in MeshFilters) AccumulateMesh(mf.sharedMesh);

                go.GetComponents(Lights);
                _lights += Lights.Count;
                foreach (var l in Lights)
                {
                    if (l.lightmapBakeType == LightmapBakeType.Realtime) _realtimeLights++;
                    else if (l.lightmapBakeType == LightmapBakeType.Baked) _bakedLights++;
                    if (l.shadows != LightShadows.None) _shadowLights++;
                }

                go.GetComponents(Cameras);
                _cameras += Cameras.Count;
                go.GetComponents(Colliders3D);
                _colliders3D += Colliders3D.Count;
                go.GetComponents(Colliders2D);
                _colliders2D += Colliders2D.Count;
            }

            public void Add(SceneStats other)
            {
                _gameObjects += other._gameObjects;
                _renderers += other._renderers;
                _lights += other._lights;
                _realtimeLights += other._realtimeLights;
                _bakedLights += other._bakedLights;
                _shadowLights += other._shadowLights;
                _cameras += other._cameras;
                _colliders3D += other._colliders3D;
                _colliders2D += other._colliders2D;
                _vertices += other._vertices;
                _triangles += other._triangles;
            }

            public void WriteTo(Dictionary<string, object> target)
            {
                target["gameObjectCount"] = _gameObjects;
                target["rendererCount"] = _renderers;
                target["lightCount"] = _lights;
                target["realtimeLights"] = _realtimeLights;
                target["bakedLights"] = _bakedLights;
                target["shadowCastingLights"] = _shadowLights;
                target["cameraCount"] = _cameras;
                target["collider3DCount"] = _colliders3D;
                target["collider2DCount"] = _colliders2D;
                target["approxVertices"] = _vertices;
                target["approxTriangles"] = _triangles;
            }

            // Uses index counts per submesh (no managed triangles[] allocation).
            private void AccumulateMesh(Mesh mesh)
            {
                if (mesh == null) return;
                _vertices += mesh.vertexCount;
                for (int s = 0; s < mesh.subMeshCount; s++)
                    _triangles += mesh.GetIndexCount(s) / 3;
            }
        }

        private static string ProjectPath()
        {
            string dataPath = Application.dataPath;
            return dataPath.EndsWith("/Assets")
                ? dataPath.Substring(0, dataPath.Length - "/Assets".Length)
                : dataPath;
        }
    }
}
