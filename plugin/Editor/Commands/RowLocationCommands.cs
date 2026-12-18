using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Adanub.UnityMcp.Editor.MacOS;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>
    /// Where a Hierarchy row or a Project window item is on screen, read from Unity's own
    /// conversion of the window's GUI coordinates (<see cref="GUIUtility.GUIToScreenRect"/>) while
    /// the window draws that row. No static state that touches Unity: the type's static
    /// constructor would run on a request thread.
    /// </summary>
    public static class RowLocationCommands
    {
        private const int DrawTimeoutMs = 5_000;
        private const int CleanupTimeoutMs = 5_000;
        private const string NotSupported = "Row locations are read on macOS only.";

        [McpRoute("window/row-location",
            "Reveals a Hierarchy row or a Project window item (expanding its parents and scrolling it into view, as Unity's own " +
            "framing does, without pinging or selecting it) and answers where it is on screen, in points from the top left of the " +
            "main display, the frame CGWindowListCopyWindowInfo and screencapture use. Args: hierarchyPath (an object's path in a " +
            "loaded scene, as unity_scene_hierarchy gives it) or assetPath (a path under Assets/ or Packages/); projectArea " +
            "('folderTree' or 'assetPane', for a folder in the Project window's two-column layout, where it can be in both). " +
            "Revealing an item in the asset pane shows its folder there and clears the window's search. Refused when the editor " +
            "is not the active application, because the row's place is read only while the window draws the row, and the window " +
            "of an editor in the background is not drawn; and when the window is not open or is not the visible tab of its dock " +
            "area; and while a gesture, a dialog press or another row reveal runs. macOS only.",
            RunOnRequestThread = true)]
        public static object Locate(JObject args)
        {
            if (!ObjectiveC.IsSupported) return new { error = NotSupported };
            return OneGestureAtATime.Run(() => Locate(args, CallBudget.From(args)));
        }

        private static object Locate(JObject args, CallBudget budget)
        {
            var location = new RowLocation();
            try
            {
                var started = McpBridgeServer.RunOnMainThread(
                    () => location.StartOrRefusal(args.Value<string>("hierarchyPath"), args.Value<string>("assetPath"), args.Value<string>("projectArea")),
                    budget.RemainingMs(int.MaxValue));
                if (started is string refusal) return new { error = refusal };
                if (started is not null) return started;
                var drawTimeoutMs = budget.RemainingMs(DrawTimeoutMs);
                var drawn = location.WaitForDraw(drawTimeoutMs);
                return McpBridgeServer.RunOnMainThread(() => location.Finish(drawn, drawTimeoutMs), budget.RemainingMs(int.MaxValue));
            }
            finally
            {
                MainRunLoop.RunOrRunAtNextUpdate(location.Unhook, CleanupTimeoutMs);
            }
        }
    }

    /// <summary>
    /// One request's reveal of a row and the hooks that read where the window draws it. Created on a
    /// request thread, hooked and unhooked on the main thread; a request thread waits for the end of
    /// the draw.
    /// </summary>
    internal sealed class RowLocation
    {
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        private enum Area
        {
            Hierarchy,
            FolderTree,
            AssetTree,
            AssetPane,
        }

        private readonly ManualResetEventSlim _drawEnded = new(false);
        private readonly List<(object Tree, PropertyInfo Callback, Delegate Hook)> _treeHooks = new();
        private readonly List<Rect> _treeRects = new();
        private readonly List<Rect> _paneRects = new();
        private EditorApplication.ProjectWindowItemInstanceCallback _paneHook;
        private EditorApplication.CallbackFunction _afterDraw;
        private Area _area;
        private int _instanceId;
        private string _windowTitle;
        private Dictionary<string, object> _resolved;

        /// <summary>
        /// Reveals the row and asks its window to draw, on the main thread; once started, the draw is
        /// waited for on a request thread and then <see cref="Finish"/> runs on the main thread.
        /// Several locations started in one main-thread call are read from the same draw of a window.
        /// </summary>
        public string StartOrRefusal(string hierarchyPath, string assetPath, string projectArea)
        {
            if (string.IsNullOrEmpty(hierarchyPath) == string.IsNullOrEmpty(assetPath))
                return "Give exactly one of 'hierarchyPath' and 'assetPath'.";
            if (!ObjectiveC.ApplicationIsActive)
                return "The editor is not the active application. Bring it to the front first: the row's place is read while the window draws it.";
            return string.IsNullOrEmpty(hierarchyPath) ? StartInProjectWindow(assetPath, projectArea) : StartInHierarchy(hierarchyPath);
        }

        /// <summary>The row's rectangle on screen, in points from the top left of the main display, once <see cref="Finish"/> found it.</summary>
        public Rect? FoundRect { get; private set; }

        public bool IsInAssetPane => _area == Area.AssetPane;

        public bool WaitForDraw(int timeoutMs) => _drawEnded.Wait(timeoutMs);

        public object Finish(bool drawn, int timeoutMs)
        {
            Unhook();
            if (!drawn)
                return new { error = $"The {_windowTitle} window did not draw within {timeoutMs / 1000.0:0.#} s of the request to repaint it." };
            // A window can draw more than once before the next editor update (after a selection
            // change, for one), so an item drawn several times at one place is at that place.
            var found = (_area == Area.AssetPane ? _paneRects.Where(rect => !_treeRects.Contains(rect)) : _treeRects).Distinct().ToList();
            if (found.Count != 1)
                return new
                {
                    error = found.Count == 0
                        ? $"The {_windowTitle} window drew without drawing the item in its {AreaName}."
                        : $"The {_windowTitle} window drew the item at {found.Count} different places in its {AreaName}. Ask again once it has settled.",
                    drawn = found.Select(rect => new { rect.x, rect.y, rect.width, rect.height }).ToList(),
                };
            var rect = found[0];
            FoundRect = rect;
            var result = new Dictionary<string, object>
            {
                ["window"] = _windowTitle,
                ["area"] = AreaName,
                ["rect"] = new { rect.x, rect.y, rect.width, rect.height },
                ["centre"] = new { rect.center.x, rect.center.y },
            };
            if (_resolved is not null) result["resolved"] = _resolved;
            return result;
        }

        private string AreaName => _area switch
        {
            Area.Hierarchy => "hierarchy",
            Area.FolderTree => "folderTree",
            Area.AssetTree => "assetTree",
            _ => "assetPane",
        };

        private string StartInHierarchy(string path)
        {
            var gameObject = InspectionUtil.ResolveByPath(path, out _resolved, out _);
            if (gameObject == null) return $"No object in a loaded scene has the path '{path}'.";
            var window = ShownWindow("UnityEditor.SceneHierarchyWindow", "lastInteractedHierarchyWindow", out var refusal);
            if (window == null) return refusal;

            _area = Area.Hierarchy;
            _instanceId = gameObject.GetInstanceID();
            _windowTitle = "Hierarchy";
            var sceneHierarchy = Member(window, "m_SceneHierarchy");
            sceneHierarchy.GetType().GetMethod("ReloadData", AnyInstance, null, Type.EmptyTypes, null)!.Invoke(sceneHierarchy, null);
            var tree = Member(sceneHierarchy, "m_TreeView");
            if (!RevealInTree(tree)) return $"The Hierarchy has no row for '{path}' after revealing it.";
            HookTree(tree);
            window.Repaint();
            return null;
        }

        private string StartInProjectWindow(string assetPath, string projectArea)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (asset == null) return $"No asset has the path '{assetPath}'.";
            var window = ShownWindow("UnityEditor.ProjectBrowser", "s_LastInteractedProjectBrowser", out var refusal);
            if (window == null) return refusal;

            _instanceId = asset.GetInstanceID();
            _windowTitle = "Project";
            var twoColumns = Member(window, "m_ViewMode").ToString() == "TwoColumns";
            var isFolder = AssetDatabase.IsValidFolder(assetPath);
            if (!twoColumns)
            {
                if (projectArea != null) return "'projectArea' applies to the two-column layout only, and the Project window shows one column.";
                _area = Area.AssetTree;
            }
            else if (!isFolder)
            {
                if (projectArea is not (null or "assetPane")) return $"'{assetPath}' is not a folder, so it is only in the asset pane.";
                _area = Area.AssetPane;
            }
            else
            {
                _area = projectArea switch
                {
                    "folderTree" => Area.FolderTree,
                    "assetPane" => Area.AssetPane,
                    _ => (Area)(-1),
                };
                if ((int)_area < 0) return "'projectArea' is required for a folder in the two-column layout: 'folderTree' or 'assetPane'.";
            }

            var folderTree = Member(window, "m_FolderTree");
            switch (_area)
            {
                case Area.AssetTree:
                    var assetTree = Member(window, "m_AssetTree");
                    if (!RevealInTree(assetTree)) return $"The Project window has no row for '{assetPath}' after revealing it.";
                    HookTree(assetTree);
                    break;
                case Area.FolderTree:
                    if (!RevealInTree(folderTree)) return $"The Project window's folder tree has no row for '{assetPath}' after revealing it.";
                    HookTree(folderTree);
                    break;
                default:
                    window.GetType().GetMethod("FrameObjectPrivate", AnyInstance)!.Invoke(window, new object[] { _instanceId, true, false });
                    var listArea = Member(window, "m_ListArea");
                    var isShowing = listArea.GetType().GetMethod("IsShowing", AnyInstance)!;
                    if (!(bool)isShowing.Invoke(listArea, new[] { Identifier(_instanceId, isShowing.GetParameters()[0].ParameterType) }))
                        return $"The Project window's asset pane does not show '{assetPath}' after revealing it.";
                    // The folder tree passes its rows to the same callback, so its rows are hooked
                    // too and told apart from the pane's items.
                    HookTree(folderTree);
                    _paneHook = OnPaneItem;
                    EditorApplication.projectWindowItemInstanceOnGUI += _paneHook;
                    break;
            }
            window.Repaint();
            return null;
        }

        private static EditorWindow ShownWindow(string typeName, string lastInteractedMember, out string refusal)
        {
            refusal = null;
            var type = typeof(EditorWindow).Assembly.GetType(typeName);
            var title = typeName.EndsWith("ProjectBrowser", StringComparison.Ordinal) ? "Project" : "Hierarchy";
            var open = Resources.FindObjectsOfTypeAll(type).Cast<EditorWindow>().ToList();
            if (open.Count == 0)
            {
                refusal = $"No {title} window is open.";
                return null;
            }
            var shown = open.Where(window => window.hasFocus).ToList();
            if (shown.Count == 0)
            {
                refusal = $"No {title} window is the visible tab of its dock area.";
                return null;
            }
            if (shown.Count == 1) return shown[0];
            var lastInteracted = (EditorWindow)(type.GetProperty(lastInteractedMember, AnyStatic)?.GetValue(null)
                                                ?? type.GetField(lastInteractedMember, AnyStatic)?.GetValue(null));
            if (lastInteracted != null && shown.Contains(lastInteracted)) return lastInteracted;
            refusal = $"{shown.Count} {title} windows are shown, and none is the one last used.";
            return null;
        }

        private bool RevealInTree(object tree)
        {
            var identifierType = tree.GetType().GetGenericArguments()[0];
            var identifier = Identifier(_instanceId, identifierType);
            tree.GetType().GetMethod("Frame", AnyInstance, null, new[] { identifierType, typeof(bool), typeof(bool), typeof(bool) }, null)!
                .Invoke(tree, new[] { identifier, true, false, false });
            var data = Member(tree, "data");
            return (int)data.GetType().GetMethod("GetRow", new[] { identifierType })!.Invoke(data, new[] { identifier }) >= 0;
        }

        private void HookTree(object tree)
        {
            var identifierType = tree.GetType().GetGenericArguments()[0];
            var hook = (Delegate)typeof(RowLocation).GetMethod(nameof(TreeRowHook), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(identifierType).Invoke(this, new[] { Identifier(_instanceId, identifierType) });
            var callback = tree.GetType().GetProperty("onGUIRowCallback", AnyInstance)!;
            callback.SetValue(tree, Delegate.Combine((Delegate)callback.GetValue(tree), hook));
            _treeHooks.Add((tree, callback, hook));
        }

        private Action<TIdentifier, Rect> TreeRowHook<TIdentifier>(TIdentifier target) where TIdentifier : IEquatable<TIdentifier> =>
            (identifier, rect) =>
            {
                if (Event.current.type != EventType.Repaint) return;
                AwaitEndOfDraw();
                if (identifier.Equals(target)) _treeRects.Add(GUIUtility.GUIToScreenRect(rect));
            };

        private void OnPaneItem(int instanceId, Rect rect)
        {
            if (Event.current.type != EventType.Repaint) return;
            AwaitEndOfDraw();
            if (instanceId == _instanceId) _paneRects.Add(GUIUtility.GUIToScreenRect(rect));
        }

        // The window's GUI pass runs on the main thread, so the next editor update comes after it
        // has drawn every row it draws.
        private void AwaitEndOfDraw()
        {
            if (_afterDraw is not null) return;
            _afterDraw = () =>
            {
                EditorApplication.update -= _afterDraw;
                _drawEnded.Set();
            };
            EditorApplication.update += _afterDraw;
        }

        /// <summary>Removes every hook, on the main thread; safe to run twice.</summary>
        public void Unhook()
        {
            for (var index = 0; index < _treeHooks.Count; index++)
            {
                var (tree, callback, hook) = _treeHooks[index];
                callback.SetValue(tree, Delegate.Remove((Delegate)callback.GetValue(tree), hook));
            }
            _treeHooks.Clear();
            if (_paneHook is not null) EditorApplication.projectWindowItemInstanceOnGUI -= _paneHook;
            _paneHook = null;
            if (_afterDraw is not null) EditorApplication.update -= _afterDraw;
        }

        // Unity 6.3 identifies objects by EntityId where earlier versions use int; EntityId
        // converts from an int instance id.
        private static object Identifier(int instanceId, Type identifierType)
        {
            if (identifierType == typeof(int)) return instanceId;
            var conversion = identifierType.GetMethods(BindingFlags.Static | BindingFlags.Public)
                .FirstOrDefault(method => method.Name is "op_Implicit" or "op_Explicit"
                                          && method.ReturnType == identifierType
                                          && method.GetParameters() is { Length: 1 } parameters
                                          && parameters[0].ParameterType == typeof(int));
            if (conversion == null)
                throw new MissingMethodException($"{identifierType.FullName} has no conversion from an int instance id; update RowLocationCommands.cs for this Unity version.");
            return conversion.Invoke(null, new object[] { instanceId });
        }

        private static object Member(object owner, string name)
        {
            for (var type = owner.GetType(); type != null; type = type.BaseType)
            {
                var field = type.GetField(name, AnyInstance);
                if (field != null) return field.GetValue(owner);
                var property = type.GetProperty(name, AnyInstance);
                if (property != null) return property.GetValue(owner);
            }
            throw new MissingMemberException($"{owner.GetType().FullName} has no member '{name}'; update RowLocationCommands.cs for this Unity version.");
        }
    }
}
