using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Adanub.UnityMcp.Editor
{
    /// <summary>
    /// This editor's file in the folder every editor of this user shares, from which the MCP server learns
    /// which editors run, on which port each bridge listens, and, by watching the folder, the moment a
    /// bridge listens again after a domain reload. It says the bridge has stopped before the bridge
    /// refuses its first connection, and that it listens only once it accepts them, so a refused
    /// connection always follows a change the server can see. One file per project, which one editor at a
    /// time has open, so a file a crashed editor left is replaced when the project is next opened.
    /// Main thread only.
    /// </summary>
    internal static class EditorRecord
    {
        // server/src/editorRecords.js names the same folder.
        private static readonly string FolderPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".adanub-unity-mcp", "editors");

        public static void WriteListening(int port) => Write(port, listening: true);

        public static void WriteReloading(int lastPort) => Write(lastPort, listening: false);

        public static void Delete()
        {
            try { File.Delete(FilePath()); }
            catch (DirectoryNotFoundException) { }
        }

        private static void Write(int port, bool listening)
        {
            Directory.CreateDirectory(FolderPath);
            var filePath = FilePath();
            var newFilePath = filePath + ".new";
            File.WriteAllText(newFilePath, JsonConvert.SerializeObject(new
            {
                processId = Commands.EditorIdentity.ProcessId,
                projectPath = Commands.EditorIdentity.ProjectPath,
                projectName = Commands.EditorIdentity.ProjectName,
                unityVersion = Commands.EditorIdentity.UnityVersion,
                port,
                listening,
                writtenId = Guid.NewGuid().ToString("N"),
            }));
            // Replaced in one step, so a reader finds the old text or the new one, never part of one.
            if (File.Exists(filePath)) File.Replace(newFilePath, filePath, null);
            else File.Move(newFilePath, filePath);
        }

        private static string FilePath()
        {
            using var sha1 = SHA1.Create();
            var hash = sha1.ComputeHash(Encoding.UTF8.GetBytes(Commands.EditorIdentity.ProjectPath));
            return Path.Combine(FolderPath, BitConverter.ToString(hash, 0, 8).Replace("-", "").ToLowerInvariant() + ".json");
        }
    }
}
