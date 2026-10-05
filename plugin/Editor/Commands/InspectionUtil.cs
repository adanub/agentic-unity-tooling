using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>One scene whose objects the scene routes report, with those objects.</summary>
    public sealed class SceneGroup
    {
        public const string LoadedScene = "loadedScene";
        public const string DontDestroyOnLoad = "dontDestroyOnLoad";
        public const string PrefabStage = "prefabStage";
        /// <summary>A loaded scene the SceneManager does not list and that is not DontDestroyOnLoad.</summary>
        public const string UnlistedScene = "unlistedScene";

        public readonly string Name;
        public readonly string AssetPath;
        public readonly string Kind;
        public readonly List<GameObject> GameObjects = new List<GameObject>();

        public SceneGroup(string name, string assetPath, string kind)
        {
            Name = name;
            AssetPath = assetPath;
            Kind = kind;
        }

        public Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            { "scene", Name },
            { "scenePath", AssetPath },
            { "sceneKind", Kind },
        };

        public List<GameObject> RootGameObjectsInSiblingOrder()
        {
            var roots = new List<GameObject>();
            foreach (var go in GameObjects)
                if (go.transform.parent == null) roots.Add(go);
            roots.Sort((a, b) => a.transform.GetSiblingIndex().CompareTo(b.transform.GetSiblingIndex()));
            return roots;
        }
    }

    /// <summary>
    /// Shared helpers for the inspection routes: enumerating scene objects, resolving a GameObject
    /// from request args, building hierarchy paths, and serialising a component's properties to
    /// JSON-friendly data.
    /// </summary>
    public static class InspectionUtil
    {
        /// <summary>Appends one result entry per match found on the GameObject; none when it does not match.</summary>
        public delegate void SceneObjectMatcher(GameObject go, List<object> matches);

        private const int MaximumOtherMatchesListed = 5;

        /// <summary>
        /// Every GameObject of the loaded scenes, of DontDestroyOnLoad, of any other loaded scene the
        /// SceneManager does not list, and of the open prefab stage, grouped by scene in that order.
        /// Resources.FindObjectsOfTypeAll is the enumeration because Object.FindObjectsByType skips
        /// objects whose creator set HideFlags.DontSave. Assets, and objects of a preview scene that
        /// is not the open prefab stage, are left out.
        /// </summary>
        public static List<SceneGroup> EnumerateSceneGroups()
        {
            var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
            // A null value marks a scene whose objects are left out, so it is classified once.
            var groupsByScene = new Dictionary<Scene, SceneGroup>();

            var groups = new List<SceneGroup>();
            for (int s = 0; s < SceneManager.sceneCount; s++)
            {
                var scene = SceneManager.GetSceneAt(s);
                var group = NewGroupForScene(scene, prefabStage, listedBySceneManager: true);
                if (group is null || group.Kind != SceneGroup.LoadedScene || groupsByScene.ContainsKey(scene)) continue;
                groupsByScene[scene] = group;
                groups.Add(group);
            }

            int listedSceneCount = groups.Count;
            SceneGroup prefabStageGroup = null;
            foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
            {
                if (EditorUtility.IsPersistent(go)) continue;
                var scene = go.scene;
                if (!groupsByScene.TryGetValue(scene, out var group))
                {
                    group = NewGroupForScene(scene, prefabStage, listedBySceneManager: false);
                    groupsByScene[scene] = group;
                    if (group is null) continue;
                    if (group.Kind == SceneGroup.PrefabStage) prefabStageGroup = group;
                    else if (group.Kind == SceneGroup.DontDestroyOnLoad) groups.Insert(listedSceneCount, group);
                    else groups.Add(group);
                }
                group?.GameObjects.Add(go);
            }

            // An open stage holding no object is still listed; a stage whose scene is not loaded is not.
            prefabStageGroup ??= prefabStage != null
                ? NewGroupForScene(prefabStage.scene, prefabStage, listedBySceneManager: false)
                : null;
            if (prefabStageGroup is not null) groups.Add(prefabStageGroup);
            return groups;
        }

        /// <summary>The group a scene's objects are reported under; null when they are left out.</summary>
        private static SceneGroup NewGroupForScene(Scene scene, PrefabStage prefabStage, bool listedBySceneManager)
        {
            if (!scene.IsValid() || !scene.isLoaded) return null;
            if (prefabStage != null && prefabStage.scene == scene)
                return new SceneGroup(scene.name, prefabStage.assetPath, SceneGroup.PrefabStage);
            if (EditorSceneManager.IsPreviewScene(scene)) return null;
            if (listedBySceneManager) return new SceneGroup(scene.name, scene.path, SceneGroup.LoadedScene);
            // A scene asset of this name is listed by the SceneManager. Unity gives the
            // DontDestroyOnLoad scene its own name as its path; it has no asset.
            return scene.name == "DontDestroyOnLoad"
                ? new SceneGroup(scene.name, "", SceneGroup.DontDestroyOnLoad)
                : new SceneGroup(scene.name, scene.path, SceneGroup.UnlistedScene);
        }

        private static bool IsListedBySceneManager(Scene scene)
        {
            for (int s = 0; s < SceneManager.sceneCount; s++)
                if (SceneManager.GetSceneAt(s) == scene) return true;
            return false;
        }

        public static Dictionary<string, object> DescribeSceneObject(GameObject go) => new Dictionary<string, object>
        {
            { "name", go.name },
            { "path", GetPath(go.transform) },
            { "instanceId", go.GetInstanceID() },
            { "active", go.activeInHierarchy },
            { "hideFlags", go.hideFlags.ToString() },
        };

        /// <summary>
        /// Runs a matcher over every enumerated GameObject and returns the matches grouped by scene.
        /// 'limit' bounds the total across groups; 'truncated' is true only when a further match existed.
        /// </summary>
        public static Dictionary<string, object> SearchSceneObjects(int limit, SceneObjectMatcher collectMatches)
        {
            var scenes = new List<object>();
            var matches = new List<object>();
            int total = 0;
            bool truncated = false;

            foreach (var group in EnumerateSceneGroups())
            {
                var results = new List<object>();
                foreach (var go in group.GameObjects)
                {
                    if (truncated) break;
                    matches.Clear();
                    collectMatches(go, matches);
                    foreach (var match in matches)
                    {
                        if (total >= limit) { truncated = true; break; }
                        results.Add(match);
                        total++;
                    }
                }

                var entry = group.Describe();
                entry["count"] = results.Count;
                entry["results"] = results;
                scenes.Add(entry);
            }

            return new Dictionary<string, object>
            {
                { "count", total },
                { "limit", limit },
                { "truncated", truncated },
                { "scenes", scenes },
            };
        }

        /// <summary>
        /// Resolve a GameObject from args. Accepts (in priority order): instanceId, path
        /// (e.g. "Parent/Child"), or name (including inactive). A path or name matching several
        /// objects takes the first in scene-group order, then in hierarchy order within the group.
        /// Returns null if none match; otherwise 'resolution' says which object was taken and what
        /// else matched, for the route to report.
        /// </summary>
        public static GameObject ResolveGameObject(JObject args, out Dictionary<string, object> resolution)
        {
            int? instanceId = args.Value<int?>("instanceId");
            if (instanceId.HasValue && FindByInstanceId(instanceId.Value) is GameObject byInstanceId)
            {
                // A GameObject outside every scene group (a prefab asset's, or one of a preview scene
                // that is not the open prefab stage) is described without scene fields.
                var group = EditorUtility.IsPersistent(byInstanceId)
                    ? null
                    : NewGroupForScene(byInstanceId.scene, PrefabStageUtility.GetCurrentPrefabStage(),
                        IsListedBySceneManager(byInstanceId.scene));
                resolution = group?.Describe() ?? new Dictionary<string, object>();
                resolution["by"] = "instanceId";
                resolution["instanceId"] = byInstanceId.GetInstanceID();
                resolution["matchCount"] = 1;
                return byInstanceId;
            }

            var byPath = ResolveByPath(args.Value<string>("path"), out resolution, out _);
            if (byPath != null) return byPath;

            string name = args.Value<string>("name");
            if (!string.IsNullOrEmpty(name))
                return ResolveFirstMatch("name", go => go.name == name, out resolution, out _);

            return null;
        }

        /// <summary>
        /// Find a GameObject by full hierarchy path ("Root/Child/Leaf") across the scene groups,
        /// with the same resolution report as <see cref="ResolveGameObject"/>. Pass 'groups' when
        /// resolving several paths, so the scene objects are enumerated once.
        /// </summary>
        public static GameObject ResolveByPath(string path, out Dictionary<string, object> resolution,
            out SceneGroup resolvedGroup, List<SceneGroup> groups = null)
        {
            resolution = null;
            resolvedGroup = null;
            if (string.IsNullOrEmpty(path)) return null;
            // The name test only spares building a path for most objects; a name may itself hold '/'.
            return ResolveFirstMatch("path",
                go => path.EndsWith(go.name, StringComparison.Ordinal) && GetPath(go.transform) == path,
                out resolution, out resolvedGroup, groups);
        }

        private static GameObject ResolveFirstMatch(string resolvedBy, Predicate<GameObject> isMatch,
            out Dictionary<string, object> resolution, out SceneGroup resolvedGroup, List<SceneGroup> groups = null)
        {
            var matches = new List<(GameObject GameObject, SceneGroup Group, List<int> SiblingIndexChain)>();
            foreach (var group in groups ?? EnumerateSceneGroups())
            {
                int firstMatchOfGroup = matches.Count;
                foreach (var go in group.GameObjects)
                    if (isMatch(go)) matches.Add((go, group, SiblingIndexChainFromRoot(go.transform)));
                // Resources.FindObjectsOfTypeAll states no order, so "first" is made the hierarchy's.
                matches.Sort(firstMatchOfGroup, matches.Count - firstMatchOfGroup, MatchesInHierarchyOrder);
            }

            if (matches.Count == 0)
            {
                resolution = null;
                resolvedGroup = null;
                return null;
            }

            var first = matches[0].GameObject;
            resolvedGroup = matches[0].Group;
            resolution = resolvedGroup.Describe();
            resolution["by"] = resolvedBy;
            resolution["instanceId"] = first.GetInstanceID();
            resolution["matchCount"] = matches.Count;
            if (matches.Count > 1)
            {
                var otherMatches = new List<object>();
                for (int i = 1; i < matches.Count && otherMatches.Count < MaximumOtherMatchesListed; i++)
                {
                    var other = DescribeSceneObject(matches[i].GameObject);
                    foreach (var sceneField in matches[i].Group.Describe()) other[sceneField.Key] = sceneField.Value;
                    otherMatches.Add(other);
                }
                resolution["otherMatches"] = otherMatches;
                resolution["otherMatchesTruncated"] = matches.Count - 1 > otherMatches.Count;
            }
            return first;
        }

        private static readonly Comparer<(GameObject GameObject, SceneGroup Group, List<int> SiblingIndexChain)> MatchesInHierarchyOrder =
            Comparer<(GameObject GameObject, SceneGroup Group, List<int> SiblingIndexChain)>.Create((a, b) =>
            {
                var chainA = a.SiblingIndexChain;
                var chainB = b.SiblingIndexChain;
                for (int i = 0; i < chainA.Count && i < chainB.Count; i++)
                    if (chainA[i] != chainB[i]) return chainA[i].CompareTo(chainB[i]);
                return chainA.Count.CompareTo(chainB.Count);
            });

        private static List<int> SiblingIndexChainFromRoot(Transform transform)
        {
            var chain = new List<int>();
            for (var t = transform; t != null; t = t.parent) chain.Add(t.GetSiblingIndex());
            chain.Reverse();
            return chain;
        }

        /// <summary>Build the full hierarchy path of a transform ("Root/Child/Leaf").</summary>
        public static string GetPath(Transform t)
        {
            if (t == null) return "";
            var stack = new Stack<string>();
            while (t != null)
            {
                stack.Push(t.name);
                t = t.parent;
            }
            return string.Join("/", stack);
        }

        /// <summary>Serialise a component's top-level visible serialized properties to a dictionary.</summary>
        public static Dictionary<string, object> SerialiseComponent(Component component, int maxProps = 200)
            => SerialiseUnityObject(component, maxProps);

        /// <summary>
        /// Serialise any UnityEngine.Object's top-level visible serialized properties (components,
        /// ScriptableObjects, assets) — captures [SerializeField] privates as the inspector sees them.
        /// </summary>
        public static Dictionary<string, object> SerialiseUnityObject(UnityEngine.Object obj, int maxProps = 200)
        {
            var dict = new Dictionary<string, object>();
            if (obj == null) return dict;

            using (var so = new SerializedObject(obj))
            {
                var prop = so.GetIterator();
                int count = 0;
                if (prop.NextVisible(true))
                {
                    do
                    {
                        if (prop.name == "m_Script") continue;
                        dict[prop.name] = SerialiseProperty(prop);
                        count++;
                    }
                    while (count < maxProps && prop.NextVisible(false));
                }
            }
            return dict;
        }

        /// <summary>Elements of an array or list shown before the rest is summarised as a count.</summary>
        private const int ArrayPreview = 4;

        public static object SerialiseProperty(SerializedProperty p)
        {
            // An array or list is its SIZE and its first few elements, not an opaque "<Generic>":
            // a renderer's bones, a material list or a bake's slice table are what an inspection
            // is usually after, and the count alone answers "is it bound at all".
            if (p.isArray && p.propertyType != SerializedPropertyType.String)
            {
                var size = p.arraySize;
                var preview = new List<object>(Math.Min(size, ArrayPreview));
                for (var i = 0; i < size && i < ArrayPreview; i++)
                    preview.Add(SerialiseProperty(p.GetArrayElementAtIndex(i)));
                return new Dictionary<string, object>
                {
                    { "count", size },
                    { "first", preview },
                    { "truncated", size > ArrayPreview },
                };
            }

            switch (p.propertyType)
            {
                case SerializedPropertyType.Integer: return p.intValue;
                case SerializedPropertyType.Boolean: return p.boolValue;
                case SerializedPropertyType.Float: return p.doubleValue;
                case SerializedPropertyType.String: return p.stringValue;
                case SerializedPropertyType.LayerMask: return p.intValue;
                case SerializedPropertyType.ArraySize: return p.intValue;
                case SerializedPropertyType.Character: return p.intValue;
                case SerializedPropertyType.Enum:
                    return (p.enumValueIndex >= 0 && p.enumNames is not null && p.enumValueIndex < p.enumNames.Length)
                        ? (object)p.enumNames[p.enumValueIndex]
                        : p.intValue;
                case SerializedPropertyType.Color:
                {
                    var c = p.colorValue;
                    return new Dictionary<string, object> { { "r", c.r }, { "g", c.g }, { "b", c.b }, { "a", c.a } };
                }
                case SerializedPropertyType.Vector2:
                {
                    var v = p.vector2Value;
                    return new Dictionary<string, object> { { "x", v.x }, { "y", v.y } };
                }
                case SerializedPropertyType.Vector3:
                {
                    var v = p.vector3Value;
                    return new Dictionary<string, object> { { "x", v.x }, { "y", v.y }, { "z", v.z } };
                }
                case SerializedPropertyType.Vector4:
                {
                    var v = p.vector4Value;
                    return new Dictionary<string, object> { { "x", v.x }, { "y", v.y }, { "z", v.z }, { "w", v.w } };
                }
                case SerializedPropertyType.Quaternion:
                {
                    var q = p.quaternionValue.eulerAngles;
                    return new Dictionary<string, object> { { "euler", new Dictionary<string, object> { { "x", q.x }, { "y", q.y }, { "z", q.z } } } };
                }
                case SerializedPropertyType.ObjectReference:
                {
                    var o = p.objectReferenceValue;
                    if (o == null)
                    {
                        // Distinguish a genuinely-empty slot (null) from a BROKEN reference —
                        // destroyed target, missing script, or a type-mismatched/scene reference
                        // inside a prefab asset: the raw id stays non-zero when serialised data
                        // holds a reference that cannot resolve to a live object of the field's
                        // type. Rendering both as null hides exactly the states worth finding.
                        return p.objectReferenceInstanceIDValue != 0
                            ? new Dictionary<string, object>
                            {
                                { "missing", true },
                                { "instanceId", p.objectReferenceInstanceIDValue },
                            }
                            : null;
                    }
                    return new Dictionary<string, object>
                    {
                        { "name", o.name },
                        { "type", o.GetType().Name },
                        { "instanceId", o.GetInstanceID() },
                        { "assetPath", AssetDatabase.GetAssetPath(o) },
                    };
                }
                default:
                    // Generic/managed-ref/struct etc. — report the kind rather than a deep dump.
                    return $"<{p.propertyType}>";
            }
        }

        /// <summary>
        /// Resolve an Object from an integer instance id. Centralised so the single
        /// deprecated call lives in one place: Unity 6.3 marks EditorUtility.InstanceIDToObject(int)
        /// obsolete in favour of EntityIdToObject(EntityId), but our JSON API uses int instance
        /// ids throughout (GetInstanceID() is not deprecated), so the int lookup stays consistent.
        /// </summary>
        public static UnityEngine.Object FindByInstanceId(int instanceId)
        {
#pragma warning disable CS0618 // int InstanceIDToObject kept deliberately — see summary
            return EditorUtility.InstanceIDToObject(instanceId);
#pragma warning restore CS0618
        }

        /// <summary>Resolve a System.Type from a short name or full name, scanning loaded assemblies.</summary>
        public static Type FindType(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            var direct = Type.GetType(name)
                ?? Type.GetType($"UnityEngine.{name}, UnityEngine")
                ?? Type.GetType($"UnityEditor.{name}, UnityEditor");
            if (direct is not null) return direct;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch { continue; }
                foreach (var t in types)
                    if (t.Name == name || t.FullName == name) return t;
            }
            return null;
        }

        /// <summary>Summarise a GameObject's components as type names (with enabled state where applicable).</summary>
        public static List<object> SummariseComponents(GameObject go)
        {
            var list = new List<object>();
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null) { list.Add(new Dictionary<string, object> { { "type", "<missing script>" } }); continue; }
                var entry = new Dictionary<string, object> { { "type", c.GetType().Name } };
                if (c is Behaviour b) entry["enabled"] = b.enabled;
                else if (c is Renderer r) entry["enabled"] = r.enabled;
                else if (c is Collider col) entry["enabled"] = col.enabled;
                list.Add(entry);
            }
            return list;
        }
    }
}
