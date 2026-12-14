using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

internal static partial class ConfigStore
{
    // The three core daily capabilities are visible in the in-game settings.
    // B1's own sub-switches (background reconsideration and proactive read-only)
    // follow the in-game B1 on/off choice so the switch has one clear meaning;
    // an old config that deliberately set either sub-switch false still works
    // until the user explicitly toggles B1 here.
    internal static BridgeConfig SetDailyCapability(string name, bool enabled)
    {
        if (name is not ("vision" or "b1" or "review"))
            throw new ArgumentException("Unknown daily capability", nameof(name));
        lock (LoadLock)
        {
            string root = DataRoot(), path = Path.Combine(root, "config.json");
            string? before = File.Exists(path) ? File.ReadAllText(path) : null;
            var document = before == null ? new JsonObject() : JsonNode.Parse(before) as JsonObject
                ?? throw new InvalidDataException("Config root must be an object");
            var meta = document["meta"] as JsonObject;
            if (meta == null)
            {
                if (document.ContainsKey("meta")) throw new InvalidDataException("Meta config must be an object.");
                meta = new JsonObject();
                document["meta"] = meta;
            }
            if (name == "vision")
            {
                var vision = EnsureObject(document, "vision");
                vision["enabled"] = enabled;
            }
            else if (name == "b1")
            {
                var b1 = EnsureObject(document, "b1");
                b1["enabled"] = enabled;
                if (enabled)
                {
                    b1["reflection_reconsideration_enabled"] = true;
                    b1["proactive_read_only_enabled"] = true;
                }
            }
            else
            {
                var review = EnsureObject(document, "review_context");
                review["mode"] = enabled ? ReviewContextModes.OnDemand : ReviewContextModes.Off;
            }
            // A user action after v0.5.1 is never re-migrated as an old config.
            meta["daily_defaults_version"] = DailyDefaultsVersion;
            Directory.CreateDirectory(root);
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(pending, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                if (before != null)
                {
                    if (File.ReadAllText(path) != before) throw new IOException("Config changed; retry the selection.");
                    File.Replace(pending, path, null);
                }
                else File.Move(pending, path);
                return Publish(ReadUncached());
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
    }
}
