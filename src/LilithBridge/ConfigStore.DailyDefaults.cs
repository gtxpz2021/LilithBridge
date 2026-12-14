using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LilithBridge;

internal static partial class ConfigStore
{
    // One-time, versioned upgrade for configurations written before the v0.5.1
    // daily defaults. Missing keys already follow BridgeConfig's defaults; this
    // pass also carries old template values that were never in-game choices:
    //   * vision.enabled=false and revisit_thought_tool_enabled=false (both were
    //     written by earlier config.example files) become on once.
    // Everything else that is explicitly set (B1/review switches, other daily
    // flags, history mode, room_trial, provider, model, limits) stays untouched.
    // The marker keeps a later manual off from being flipped back on.
    internal const int DailyDefaultsVersion = 1;
    internal const string DailyDefaultsMarkerFile = ".lilithbridge-daily-defaults-v1";

    private static JsonObject EnsureObject(JsonObject owner, string key)
    {
        if (!owner.ContainsKey(key)) owner[key] = new JsonObject();
        return owner[key] as JsonObject ?? throw new InvalidDataException("Invalid " + key + " settings");
    }

    private static void FillMissing(JsonObject owner, string key, JsonNode value)
    {
        if (!owner.ContainsKey(key)) owner[key] = value;
    }

    private static void WriteDailyDefaultsMarker(string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, DailyDefaultsMarkerFile),
                "{\"version\":" + DailyDefaultsVersion + "}\n");
        }
        catch { /* The config's own version marker still prevents a repeat. */ }
    }

    // Caller holds LoadLock. Reads config.json once before ReadUncached so the
    // first published snapshot already has the upgraded values.
    private static void UpgradeDailyDefaultsIfNeeded()
    {
        string root;
        try { root = DataRoot(); } catch { return; }
        string path = Path.Combine(root, "config.json");
        string marker = Path.Combine(root, DailyDefaultsMarkerFile);
        try
        {
            if (File.Exists(marker)) return;
            if (!File.Exists(path))
            {
                // No config yet: the new defaults already apply. Record that a
                // config created later by this version must not be migrated.
                WriteDailyDefaultsMarker(root);
                return;
            }
            string before = File.ReadAllText(path);
            JsonObject doc;
            try { doc = JsonNode.Parse(before) as JsonObject ?? throw new InvalidDataException(); }
            catch { return; } // Leave unreadable/foreign files exactly as they are.
            var meta = EnsureObject(doc, "meta");
            if (meta["daily_defaults_version"] is JsonValue versionValue
                && versionValue.TryGetValue<int>(out int version)
                && version >= DailyDefaultsVersion)
            {
                WriteDailyDefaultsMarker(root);
                return;
            }

            var vision = EnsureObject(doc, "vision");
            // Old templates wrote false; screen viewing was never an in-game
            // selector before v0.5.1. A later manual off is preserved by marker.
            vision["enabled"] = true;
            FillMissing(vision, "save_frames", JsonValue.Create(false)!);

            var b1 = EnsureObject(doc, "b1");
            FillMissing(b1, "enabled", JsonValue.Create(true)!);
            FillMissing(b1, "proactive_read_only_enabled", JsonValue.Create(true)!);
            if (!b1.ContainsKey("reflection_reconsideration_enabled")
                && !b1.ContainsKey("retrospective_development_enabled"))
                b1["reflection_reconsideration_enabled"] = true;

            var memory = EnsureObject(doc, "memory");
            FillMissing(memory, "derived_write_enabled", JsonValue.Create(true)!);

            // A legacy meta.review_context_mode value is an explicit old choice
            // only when no review_context object exists to carry the new mode.
            bool legacyReview = (doc["meta"] as JsonObject)?.ContainsKey("review_context_mode") == true;
            if (!legacyReview || doc["review_context"] is JsonObject)
            {
                var review = EnsureObject(doc, "review_context");
                FillMissing(review, "mode", JsonValue.Create(ReviewContextModes.OnDemand)!);
            }

            var dialogue = EnsureObject(doc, "dialogue");
            FillMissing(dialogue, "history_arrangement_mode", JsonValue.Create("preserve_turns")!);
            // v0.5.0's example wrote false for this one; the other daily keys
            // were not written by old versions. Explicit false on those survives.
            bool revisitWasOff = dialogue["revisit_thought_tool_enabled"] is JsonValue revisitValue
                && revisitValue.TryGetValue<bool>(out bool revisitEnabled) && !revisitEnabled;
            if (revisitWasOff) dialogue["revisit_thought_tool_enabled"] = true;
            FillMissing(dialogue, "revisit_thought_tool_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "previous_session_ondemand_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "thought_source_expansion_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "retrospective_lessons_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "persisted_self_draft_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "sealed_encounter_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "intervention_inquiry_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "readonly_tool_batch_enabled", JsonValue.Create(true)!);
            FillMissing(dialogue, "proactive_scoped_read_enabled", JsonValue.Create(true)!);
            var embodied = EnsureObject(doc, "embodied");
            FillMissing(embodied, "room_trial_enabled", JsonValue.Create(true)!);

            meta["daily_defaults_version"] = DailyDefaultsVersion;
            // Keep the pre-upgrade bytes beside the config. The installer only
            // backs up when it itself edits config, so the first game launch is
            // otherwise the only writer in this path.
            string backup = path + ".before-daily-defaults-v1.bak";
            if (!File.Exists(backup))
            {
                try { File.Copy(path, backup, false); }
                catch { return; } // Do not rewrite without a recoverable copy.
            }
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(pending, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                if (File.ReadAllText(path) != before) return; // Another writer won; retry later.
                File.Replace(pending, path, null);
                WriteDailyDefaultsMarker(root);
            }
            catch { /* Keep the old file and retry on a later load. */ }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
        catch { /* A migration failure must never make the plugin fail to load. */ }
    }
}
