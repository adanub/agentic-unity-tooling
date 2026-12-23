using System;
using System.Diagnostics;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace Adanub.UnityMcp.Editor.Commands
{
    public static class PingCommand
    {
        // On the request thread because the server pings to find the editor before every call: a
        // ping waiting for the main thread goes unanswered while a modal dialog holds that thread,
        // and every tool with it, the dialog tools included.
        [McpRoute("ping", "Check the bridge is alive; returns Unity version, project name, and path.",
            RunOnRequestThread = true)]
        public static object Ping(JObject args) => EditorIdentity.Describe();
    }

    /// <summary>
    /// What the ping reports, held where a request thread can read it: written only on the main
    /// thread, by the static constructor (which <see cref="McpBridgeServer"/> runs before it starts
    /// listening) and by the play-mode and compilation events.
    /// </summary>
    internal static class EditorIdentity
    {
        internal static readonly string UnityVersion;
        internal static readonly string ProjectName;
        internal static readonly string ProjectPath;
        internal static readonly int ProcessId;
        private static volatile bool s_isPlaying;
        private static volatile bool s_isCompiling;

        static EditorIdentity()
        {
            var dataPath = Application.dataPath;
            UnityVersion = Application.unityVersion;
            ProjectName = Application.productName;
            ProjectPath = dataPath.EndsWith("/Assets", StringComparison.Ordinal) ? dataPath[..^"/Assets".Length] : dataPath;
            ProcessId = Process.GetCurrentProcess().Id;
            s_isPlaying = EditorApplication.isPlaying;
            s_isCompiling = EditorApplication.isCompiling;

            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            CompilationPipeline.compilationStarted -= OnCompilationStarted;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.compilationFinished -= OnCompilationFinished;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange _) => s_isPlaying = EditorApplication.isPlaying;
        private static void OnCompilationStarted(object _) => s_isCompiling = true;
        private static void OnCompilationFinished(object _) => s_isCompiling = false;

        internal static object Describe() => new
        {
            status = "ok",
            unityVersion = UnityVersion,
            projectName = ProjectName,
            projectPath = ProjectPath,
            port = McpBridgeServer.ActivePort,
            isPlaying = s_isPlaying,
            isCompiling = s_isCompiling,
            processId = ProcessId,
        };
    }
}
