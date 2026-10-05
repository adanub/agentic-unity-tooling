using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Scene hierarchy dump, bounded by depth and node count so large scenes don't blow
    /// the response limit. Optionally rooted at a subtree and/or include component names.
    /// </summary>
    public static class SceneHierarchyCommands
    {
        [McpRoute("scene/hierarchy", "GameObject tree of the loaded scenes, DontDestroyOnLoad, any other loaded scene the SceneManager does not list and an open prefab stage, grouped by scene. Args: maxDepth (8), maxNodes (2000), parentPath (subtree), includeComponents (false), includeInactive (true).")]
        public static object Hierarchy(JObject args)
        {
            int maxDepth = args.Value<int?>("maxDepth") ?? 8;
            int maxNodes = args.Value<int?>("maxNodes") ?? 2000;
            string parentPath = args.Value<string>("parentPath");
            bool includeComponents = args.Value<bool?>("includeComponents") ?? false;
            bool includeInactive = args.Value<bool?>("includeInactive") ?? true;

            var budget = new Budget { Remaining = maxNodes };
            var scenes = new List<object>();
            var result = new Dictionary<string, object>();

            if (!string.IsNullOrEmpty(parentPath))
            {
                var go = InspectionUtil.ResolveByPath(parentPath, out var resolution, out var group);
                if (go == null) return new { error = $"GameObject not found at path '{parentPath}'." };
                result["resolved"] = resolution;
                var entry = group.Describe();
                entry["roots"] = new List<object> { BuildNode(go.transform, 0, maxDepth, includeComponents, includeInactive, budget) };
                scenes.Add(entry);
            }
            else
            {
                foreach (var group in InspectionUtil.EnumerateSceneGroups())
                {
                    var roots = new List<object>();
                    foreach (var root in group.RootGameObjectsInSiblingOrder())
                    {
                        if (!includeInactive && !root.activeInHierarchy) continue;
                        if (budget.Remaining <= 0) { budget.Truncated = true; break; }
                        roots.Add(BuildNode(root.transform, 0, maxDepth, includeComponents, includeInactive, budget));
                    }

                    var entry = group.Describe();
                    entry["roots"] = roots;
                    scenes.Add(entry);
                }
            }

            result["nodeCount"] = maxNodes - budget.Remaining;
            result["truncated"] = budget.Truncated;
            result["scenes"] = scenes;
            return result;
        }

        private class Budget
        {
            public int Remaining;
            public bool Truncated;
        }

        private static object BuildNode(Transform t, int depth, int maxDepth, bool includeComponents, bool includeInactive, Budget budget)
        {
            budget.Remaining--;

            var node = new Dictionary<string, object>
            {
                { "name", t.name },
                { "active", t.gameObject.activeSelf },
                { "tag", t.tag },
                { "layer", LayerMask.LayerToName(t.gameObject.layer) },
                { "instanceId", t.gameObject.GetInstanceID() },
            };

            if (includeComponents)
                node["components"] = InspectionUtil.SummariseComponents(t.gameObject);

            if (depth < maxDepth && t.childCount > 0)
            {
                var children = new List<object>();
                for (int i = 0; i < t.childCount; i++)
                {
                    if (budget.Remaining <= 0) { budget.Truncated = true; break; }
                    var child = t.GetChild(i);
                    if (!includeInactive && !child.gameObject.activeInHierarchy) continue;
                    children.Add(BuildNode(child, depth + 1, maxDepth, includeComponents, includeInactive, budget));
                }
                if (children.Count > 0) node["children"] = children;
            }
            else if (t.childCount > 0)
            {
                node["childCount"] = t.childCount; // depth-capped: report count without expanding
            }

            return node;
        }
    }
}
