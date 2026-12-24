using System.Collections.Generic;
using Adanub.UnityMcp.Editor.MacOS;
using Newtonsoft.Json.Linq;

namespace Adanub.UnityMcp.Editor.Commands
{
    /// <summary>Reads a gesture's <c>modifiers</c>, the names of the keys held down around it.</summary>
    internal static class ModifierArgs
    {
        public static string ReadOrRefusal(JToken names, List<ModifierKey> modifiers)
        {
            if (names is null) return null;
            if (names is not JArray list) return "'modifiers' is a list.";
            for (var index = 0; index < list.Count; index++)
            {
                var modifier = list[index].Value<string>()?.ToLowerInvariant() switch
                {
                    "command" => ModifierKey.Command,
                    "shift" => ModifierKey.Shift,
                    "option" => ModifierKey.Option,
                    "control" => ModifierKey.Control,
                    _ => (ModifierKey?)null,
                };
                if (modifier == null) return $"modifier '{list[index]}' is not command, shift, option or control.";
                if (!modifiers.Contains(modifier.Value)) modifiers.Add(modifier.Value);
            }
            return null;
        }
    }
}
