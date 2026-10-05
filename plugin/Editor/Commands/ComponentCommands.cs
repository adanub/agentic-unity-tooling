using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>Read component properties, and discover what can be assigned to a reference field.</summary>
    public static class ComponentCommands
    {
        [McpRoute("component/get-properties", "Serialized properties of a component on a GameObject. Args: (path|name|instanceId) + type (component type name). Omit type to list available components. Returns 'resolved' (which object a path or name took, matchCount, other matches).")]
        public static object GetProperties(JObject args)
        {
            var go = InspectionUtil.ResolveGameObject(args, out var resolution);
            if (go == null) return new { error = "GameObject not found. Provide path, name, or instanceId." };

            string typeName = args.Value<string>("type");
            if (string.IsNullOrEmpty(typeName))
                return new Dictionary<string, object>
                {
                    { "error", "Missing 'type'. Available components below." },
                    { "resolved", resolution },
                    { "availableComponents", InspectionUtil.SummariseComponents(go) },
                };

            Component target = null;
            foreach (var c in go.GetComponents<Component>())
            {
                if (c != null && (c.GetType().Name == typeName || c.GetType().FullName == typeName))
                {
                    target = c;
                    break;
                }
            }
            if (target == null)
                return new Dictionary<string, object>
                {
                    { "error", $"Component '{typeName}' not found on '{go.name}'." },
                    { "resolved", resolution },
                    { "availableComponents", InspectionUtil.SummariseComponents(go) },
                };

            return new Dictionary<string, object>
            {
                { "gameObject", InspectionUtil.GetPath(go.transform) },
                { "resolved", resolution },
                { "component", target.GetType().Name },
                { "properties", InspectionUtil.SerialiseComponent(target) },
            };
        }

        [McpRoute("component/get-referenceable", "Scene objects (grouped by scene) and project assets assignable to a type. Args: type (required, e.g. 'Material', 'Rigidbody'), limit (100).")]
        public static object GetReferenceable(JObject args)
        {
            string typeName = args.Value<string>("type");
            if (string.IsNullOrEmpty(typeName)) return new { error = "Missing 'type'." };
            int limit = args.Value<int?>("limit") ?? 100;

            Type type = InspectionUtil.FindType(typeName);
            if (type is null) return new { error = $"Type '{typeName}' could not be resolved." };

            // Scene objects: GameObjects (if asking for GameObject) or holders of a component type.
            bool wantsGameObject = type == typeof(GameObject);
            bool wantsComponent = typeof(Component).IsAssignableFrom(type);
            // A type no scene object can be (a Material, a clip) is answered without enumerating the scenes.
            var sceneObjects = wantsGameObject || wantsComponent
                ? InspectionUtil.SearchSceneObjects(limit, (go, matches) =>
                {
                    if (wantsGameObject || go.GetComponent(type) != null)
                        matches.Add(InspectionUtil.DescribeSceneObject(go));
                })
                : new Dictionary<string, object> { { "count", 0 }, { "truncated", false }, { "scenes", new List<object>() } };

            // Project assets of the type.
            var assets = new List<object>();
            foreach (var guid in AssetDatabase.FindAssets($"t:{type.Name}"))
            {
                if (assets.Count >= limit) break;
                string path = AssetDatabase.GUIDToAssetPath(guid);
                assets.Add(new Dictionary<string, object> { { "path", path }, { "name", System.IO.Path.GetFileNameWithoutExtension(path) } });
            }

            return new Dictionary<string, object>
            {
                { "type", type.Name },
                { "sceneObjectCount", sceneObjects["count"] },
                { "sceneObjectsTruncated", sceneObjects["truncated"] },
                { "sceneObjects", sceneObjects["scenes"] },
                { "assetCount", assets.Count },
                { "assets", assets },
            };
        }
    }
}
