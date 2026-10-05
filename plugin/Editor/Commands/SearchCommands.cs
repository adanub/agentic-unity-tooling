using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Read-only scene/asset search routes. Scene searches return GameObject path + instance id,
    /// grouped by scene; asset searches use the AssetDatabase. All capped by a 'limit' arg.
    /// </summary>
    public static class SearchCommands
    {
        private const int DefaultLimit = 200;

        [McpRoute("search/by-name", "Find GameObjects whose name matches, grouped by scene. Args: query (required), regex (false), limit (200).")]
        public static object ByName(JObject args)
        {
            string query = args.Value<string>("query");
            if (string.IsNullOrEmpty(query)) return new { error = "Missing 'query'." };
            bool regex = args.Value<bool?>("regex") ?? false;
            int limit = args.Value<int?>("limit") ?? DefaultLimit;

            Regex re = null;
            if (regex)
            {
                try { re = new Regex(query, RegexOptions.IgnoreCase); }
                catch (Exception ex) { return new { error = $"Invalid regex: {ex.Message}" }; }
            }

            return InspectionUtil.SearchSceneObjects(limit, (go, matches) =>
            {
                bool match = re is not null ? re.IsMatch(go.name)
                                        : go.name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                if (match) matches.Add(InspectionUtil.DescribeSceneObject(go));
            });
        }

        [McpRoute("search/by-component", "Find GameObjects with a component type, grouped by scene. Args: type (required, e.g. 'Rigidbody'), limit (200).")]
        public static object ByComponent(JObject args)
        {
            string typeName = args.Value<string>("type");
            if (string.IsNullOrEmpty(typeName)) return new { error = "Missing 'type'." };
            int limit = args.Value<int?>("limit") ?? DefaultLimit;

            return InspectionUtil.SearchSceneObjects(limit, (go, matches) =>
            {
                foreach (var c in go.GetComponents<Component>())
                {
                    if (c == null) continue;
                    if (c.GetType().Name == typeName || c.GetType().FullName == typeName)
                    {
                        matches.Add(InspectionUtil.DescribeSceneObject(go));
                        break;
                    }
                }
            });
        }

        [McpRoute("search/by-tag", "Find GameObjects by tag, inactive ones included, grouped by scene. Args: tag (required), limit (200).")]
        public static object ByTag(JObject args)
        {
            string tag = args.Value<string>("tag");
            if (string.IsNullOrEmpty(tag)) return new { error = "Missing 'tag'." };
            // CompareTag logs an error per call for a tag the project does not define.
            if (Array.IndexOf(InternalEditorUtility.tags, tag) < 0)
                return new { error = $"Tag '{tag}' is not defined." };
            int limit = args.Value<int?>("limit") ?? DefaultLimit;

            return InspectionUtil.SearchSceneObjects(limit, (go, matches) =>
            {
                if (go.CompareTag(tag)) matches.Add(InspectionUtil.DescribeSceneObject(go));
            });
        }

        [McpRoute("search/by-layer", "Find GameObjects on a layer, grouped by scene. Args: layer (name or index, required), limit (200).")]
        public static object ByLayer(JObject args)
        {
            string layerName = args.Value<string>("layer");
            if (string.IsNullOrEmpty(layerName)) return new { error = "Missing 'layer'." };
            int layer = int.TryParse(layerName, out int idx) ? idx : LayerMask.NameToLayer(layerName);
            if (layer < 0) return new { error = $"Layer '{layerName}' not found." };
            int limit = args.Value<int?>("limit") ?? DefaultLimit;

            return InspectionUtil.SearchSceneObjects(limit, (go, matches) =>
            {
                if (go.layer == layer) matches.Add(InspectionUtil.DescribeSceneObject(go));
            });
        }

        [McpRoute("search/by-shader", "Find GameObjects whose renderer uses a shader, grouped by scene. Args: shader (name, required), limit (200).")]
        public static object ByShader(JObject args)
        {
            string shaderName = args.Value<string>("shader");
            if (string.IsNullOrEmpty(shaderName)) return new { error = "Missing 'shader'." };
            int limit = args.Value<int?>("limit") ?? DefaultLimit;

            var renderersOnGameObject = new List<Renderer>();
            return InspectionUtil.SearchSceneObjects(limit, (go, matches) =>
            {
                go.GetComponents(renderersOnGameObject);
                foreach (var r in renderersOnGameObject)
                {
                    foreach (var m in r.sharedMaterials)
                    {
                        if (m != null && m.shader != null &&
                            m.shader.name.IndexOf(shaderName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            var entry = InspectionUtil.DescribeSceneObject(go);
                            entry["shader"] = m.shader.name;
                            matches.Add(entry);
                            return;
                        }
                    }
                }
            });
        }

        [McpRoute("search/assets", "Search project assets. Args: filter (AssetDatabase filter, e.g. 't:Material name'), folder (optional), limit (200).")]
        public static object Assets(JObject args)
        {
            string filter = args.Value<string>("filter") ?? "";
            string folder = args.Value<string>("folder");
            int limit = args.Value<int?>("limit") ?? DefaultLimit;

            string[] guids = string.IsNullOrEmpty(folder)
                ? AssetDatabase.FindAssets(filter)
                : AssetDatabase.FindAssets(filter, new[] { folder });

            var results = new List<object>();
            for (int i = 0; i < guids.Length && results.Count < limit; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                results.Add(new Dictionary<string, object>
                {
                    { "path", path },
                    { "type", AssetDatabase.GetMainAssetTypeAtPath(path)?.Name ?? "Unknown" },
                    { "guid", guids[i] },
                });
            }
            return new Dictionary<string, object>
            {
                { "count", results.Count },
                { "total", guids.Length },
                { "truncated", guids.Length > results.Count },
                { "results", results },
            };
        }

        [McpRoute("search/missing-references", "Find missing scripts and broken object references among scene objects, grouped by scene. Args: limit (200).")]
        public static object MissingReferences(JObject args)
        {
            int limit = args.Value<int?>("limit") ?? DefaultLimit;

            return InspectionUtil.SearchSceneObjects(limit, (go, matches) =>
            {
                var components = go.GetComponents<Component>();
                for (int ci = 0; ci < components.Length; ci++)
                {
                    var c = components[ci];
                    if (c == null)
                    {
                        matches.Add(new Dictionary<string, object>
                        {
                            { "path", InspectionUtil.GetPath(go.transform) },
                            { "instanceId", go.GetInstanceID() },
                            { "hideFlags", go.hideFlags.ToString() },
                            { "issue", "missing script" },
                            { "componentIndex", ci },
                        });
                        continue;
                    }

                    using (var so = new SerializedObject(c))
                    {
                        var prop = so.GetIterator();
                        while (prop.NextVisible(true))
                        {
                            if (prop.propertyType != SerializedPropertyType.ObjectReference) continue;
                            if (prop.objectReferenceValue == null &&
                                prop.objectReferenceInstanceIDValue != 0)
                            {
                                matches.Add(new Dictionary<string, object>
                                {
                                    { "path", InspectionUtil.GetPath(go.transform) },
                                    { "instanceId", go.GetInstanceID() },
                                    { "hideFlags", go.hideFlags.ToString() },
                                    { "issue", "missing reference" },
                                    { "component", c.GetType().Name },
                                    { "property", prop.name },
                                });
                            }
                        }
                    }
                }
            });
        }
    }
}
