using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;

namespace LilithSetup
{
    // Mono runtime loader profile + migration (task-13, v0.5.2-beta Mono-only release).
    // The installer owns loader files (BepInEx 5.4.23.6 core/root/overlay/cfg/patcher/companions)
    // and migrates the old BepInEx 6 IL2CPP loader + old plugin into a per-migration backup.
    // Old files are moved (never deleted); unknown loader files stop before any write.
    // The old plugin is archived here; the plugin transaction sees old=MISSING and installs the
    // new plugin. Therefore rolling back only the plugin transaction does NOT bring back the old
    // plugin: use MonoLoader.RollbackLast / InstallerCore.RestoreLast (combined runtime rollback).
    public sealed class MonoLoaderFile
    {
        public string Path, Role, Sha256; public long Bytes;
    }
    public sealed class MonoLoaderWrite
    {
        public string Path, Role, Sha256; public long Bytes;
    }
    public sealed class MonoLoaderMove
    {
        public string Kind, From; public readonly List<MonoLoaderFile> Files = new List<MonoLoaderFile>();
    }
    public sealed class MonoLoaderPlan
    {
        public string GameRoot, State, FromProfile = "none", ToProfile = "mono-5-5.4.23.6", Fingerprint, CatalogSha256;
        public bool LoaderCurrent, PluginCurrent, NeedsWork;
        public int MoveFileCount, WriteFileCount; public long MoveBytes, WriteBytes;
        public readonly List<string> Conflicts = new List<string>(), Warnings = new List<string>(), Changes = new List<string>(), Notes = new List<string>();
        public readonly List<MonoLoaderMove> Moves = new List<MonoLoaderMove>();
        public readonly List<MonoLoaderWrite> Writes = new List<MonoLoaderWrite>();
        internal MonoLoaderProfile Profile;
        internal Dictionary<string, string> Preserved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal List<MonoLoaderFile> Identity = new List<MonoLoaderFile>();
        internal List<string> CreatedDirs = new List<string>();
        internal string MarkerState = "MISSING", MarkerPath = "BepInEx/plugins/LilithBridge.data-dir.txt";
        internal List<string> MovedRoots = new List<string>();
        public string ToSummary()
        {
            return State + " moves=" + Moves.Count + "/" + MoveFileCount + " writes=" + WriteFileCount;
        }
    }
    public sealed class MonoLoaderResult
    {
        public bool NoChange; public string Id, State, Journal, MigrationDir, ReportPath;
        public List<string> Warnings = new List<string>(), Notes = new List<string>();
    }
    public sealed class MonoLoaderProfile
    {
        public string CatalogPath, CatalogSha256, PayloadRoot;
        public readonly Dictionary<string, string> TargetSha = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> TargetRole = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> TargetBytes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> OldIl2Cpp = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> OldRootAux = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> StaleDirs = new List<string>(), StaleFiles = new List<string>();
        public readonly HashSet<string> OldPluginPins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> OverlayNames = new List<string>();
        public static MonoLoaderProfile Load(InstallManifest m)
        {
            string root = SetupCore.SafePath(m.PackageRoot, null); SetupCore.NoReparse(root);
            string catalog = SetupCore.SafePath("loader-files-mono5.json", root); SetupCore.NoReparse(catalog);
            SetupCore.Require(File.Exists(catalog), "LBWIZ_MONO_CATALOG_MISSING");
            string hash = SetupCore.FileHash(catalog);
            SetupCore.Require(hash == m.MonoCatalogSha256, "LBWIZ_MONO_CATALOG_HASH_MISMATCH");
            var doc = DataJson.Read(File.ReadAllText(catalog, new UTF8Encoding(false, true)));
            SetupCore.Require(DataJson.String(doc, "profile", "") == "mono-5-5.4.23.6" && DataJson.String(doc, "runtime", "") == "mono", "LBWIZ_MONO_CATALOG_INVALID");
            string payloadRoot = DataJson.String(doc, "payload_root", "");
            SetupCore.Require(payloadRoot == "payload/mono", "LBWIZ_MONO_CATALOG_INVALID");
            var p = new MonoLoaderProfile { CatalogPath = catalog, CatalogSha256 = hash, PayloadRoot = payloadRoot };
            object[] files = doc["files"] as object[];
            SetupCore.Require(files != null && files.Length == 36, "LBWIZ_MONO_CATALOG_INVALID");
            foreach (object o in files)
            {
                var row = o as Dictionary<string, object>; SetupCore.Require(row != null, "LBWIZ_MONO_CATALOG_INVALID");
                string rel = (string)row["path"], role = (string)row["role"], sha = (string)row["sha256"];
                string bytes = Convert.ToString(row["bytes"]);
                string normal = rel.Replace('\\', '/');
                SetupCore.Require(IsAllowedTarget(normal, role), "LBWIZ_MONO_CATALOG_FORBIDDEN_PATH");
                SetupCore.Require(!p.TargetSha.ContainsKey(normal), "LBWIZ_MONO_CATALOG_DUPLICATE");
                string source = SetupCore.SafePath(payloadRoot + "/" + normal, root); SetupCore.NoReparse(source);
                SetupCore.Require(File.Exists(source) && SetupCore.FileHash(source) == sha, "LBWIZ_MONO_PAYLOAD_HASH_MISMATCH:" + normal);
                p.TargetSha[normal] = sha; p.TargetRole[normal] = role; p.TargetBytes[normal] = bytes;
                if (role == "loader-overlay") p.OverlayNames.Add(Path.GetFileName(normal));
            }
            var old = DataJson.Map(doc, "old_il2cpp", false); SetupCore.Require(old != null, "LBWIZ_MONO_CATALOG_INVALID");
            var oldFiles = old["files"] as Dictionary<string, object>; SetupCore.Require(oldFiles != null && oldFiles.Count >= 200, "LBWIZ_MONO_CATALOG_INVALID");
            foreach (var kv in oldFiles) p.OldIl2Cpp[kv.Key.Replace('\\', '/')] = (string)kv.Value;
            var aux = old["root_aux"] as Dictionary<string, object>;
            if (aux != null) foreach (var kv in aux) p.OldRootAux[kv.Key.Replace('\\', '/')] = (string)kv.Value;
            var dirs = old["stale_dirs"] as object[]; if (dirs != null) foreach (object d in dirs) p.StaleDirs.Add((string)d);
            var staleFiles = old["stale_files"] as object[]; if (staleFiles != null) foreach (object d in staleFiles) p.StaleFiles.Add((string)d);
            var pins = old["old_plugin_pins"] as object[];
            if (pins != null) foreach (object x in pins) p.OldPluginPins.Add((string)x);
            p.OldPluginPins.Add(m.PluginSha256);
            foreach (string h in m.PreviousPluginHashes) p.OldPluginPins.Add(h);
            return p;
        }
        static bool IsAllowedTarget(string rel, string role)
        {
            if (role == "loader-root") return rel == "winhttp.dll" || rel == ".doorstop_version" || rel == "doorstop_config.ini";
            if (role == "loader-core") return System.Text.RegularExpressions.Regex.IsMatch(rel, @"^BepInEx/core/[^/]+$");
            if (role == "loader-overlay") return System.Text.RegularExpressions.Regex.IsMatch(rel, @"^BepInEx/unstripped_corlib/[^/]+$");
            if (role == "loader-config") return rel == "BepInEx/config/BepInEx.cfg";
            if (role == "patcher") return System.Text.RegularExpressions.Regex.IsMatch(rel, @"^BepInEx/patchers/[^/]+\.dll$");
            if (role == "companion") return System.Text.RegularExpressions.Regex.IsMatch(rel, @"^BepInEx/plugins/[^/]+\.dll$") && rel != "BepInEx/plugins/LilithBridge.dll";
            return false;
        }
    }
    public static class MonoLoader
    {
        const string StateDir = ".LilithBridge-installer", LoaderDir = "loader-migrations";
        const string PluginPath = "BepInEx/plugins/LilithBridge.dll";
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        static readonly string[] RootLoader = { "winhttp.dll", ".doorstop_version", "doorstop_config.ini" };
        static readonly string[] IdentityFiles = { "Lilith.exe", "UnityPlayer.dll", "Lilith_Data/Managed/Assembly-CSharp.dll", "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll" };

        static string P(string game, string rel) { string path = SetupCore.SafePath(rel, game); SetupCore.Require(SetupCore.Inside(game, path, false), "LBWIZ_LOADER_PATH_ESCAPES"); SetupCore.NoReparse(path); return path; }
        static string Rel(string game, string abs) { return abs.Substring(game.Length + 1).Replace('\\', '/'); }
        static Dictionary<string, object> AsMap(object o) { var m = o as Dictionary<string, object>; if (m == null) throw new SetupException("LBWIZ_LOADER_JOURNAL_INVALID"); return m; }
        static string Str(Dictionary<string, object> m, string k) { object v; if (!m.TryGetValue(k, out v) || !(v is string)) return null; return (string)v; }
        static long Num(Dictionary<string, object> m, string k) { object v; if (!m.TryGetValue(k, out v) || v == null) return 0; try { return Convert.ToInt64(v); } catch { return 0; } }

        static void WriteBytesNew(string path, byte[] bytes)
        {
            SetupCore.NoReparse(path); string dir = Path.GetDirectoryName(path);
            if (!Directory.Exists(dir)) { Directory.CreateDirectory(dir); }
            using (var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(bytes, 0, bytes.Length); f.Flush(true); }
        }
        static void WriteJsonAtomic(string path, Dictionary<string, object> doc)
        {
            string dir = Path.GetDirectoryName(path); if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            WriteBytesNew(temp, Utf8.GetBytes(DataJson.Write(doc)));
            if (File.Exists(path)) { File.Replace(temp, path, null); } else { File.Move(temp, path); }
        }
        static string StateString(string game)
        {
            string plugin = InstallerCore.FileState(P(game, PluginPath));
            return plugin;
        }
        // Deterministic tree signature (paths + sizes + mtimes); old artifacts are not hashed in preview.
        static string TreeSig(string root, string rel)
        {
            string abs = P(root, rel);
            if (!File.Exists(abs) && !Directory.Exists(abs)) return "MISSING";
            if (File.Exists(abs)) return "F|" + new FileInfo(abs).Length + "|" + File.GetLastWriteTimeUtc(abs).Ticks;
            var sb = new StringBuilder();
            foreach (string f in Directory.EnumerateFiles(abs, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.Append(Rel(root, f)).Append('|').Append(new FileInfo(f).Length).Append('|').Append(File.GetLastWriteTimeUtc(f).Ticks).Append('\n');
            foreach (string d in Directory.EnumerateDirectories(abs, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.Append("D|").Append(Rel(root, d)).Append('\n');
            return sb.ToString();
        }
        static string MarkerPathFor(string game) { return P(game, "BepInEx/plugins/LilithBridge.data-dir.txt"); }

        static bool HasReparseUnder(string abs)
        {
            if (File.Exists(abs) || Directory.Exists(abs)) { if ((File.GetAttributes(abs) & FileAttributes.ReparsePoint) != 0) return true; }
            if (Directory.Exists(abs)) foreach (string e in Directory.EnumerateFileSystemEntries(abs, "*", SearchOption.AllDirectories)) if ((File.GetAttributes(e) & FileAttributes.ReparsePoint) != 0) return true;
            return false;
        }

        static List<string> PreservedPaths(string game, List<MonoLoaderMove> moves, MonoLoaderProfile profile)
        {
            var movedExact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var movedPrefix = new List<string>();
            foreach (var mv in moves)
            {
                if (mv.Kind == "dir") movedPrefix.Add(mv.From + "/"); else movedExact.Add(mv.From);
            }
            var managedPlugin = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PluginPath, "BepInEx/plugins/LilithBridge.data-dir.txt" };
            foreach (var kv in profile.TargetRole) if (kv.Value == "companion") managedPlugin.Add(kv.Key);
            var managedPatcher = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in profile.TargetRole) if (kv.Value == "patcher") managedPatcher.Add(kv.Key);
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = delegate(string rel)
            {
                string norm = rel.Replace('\\', '/');
                if (!seen.Add(norm)) return;
                if (movedExact.Contains(norm)) return;
                foreach (string pre in movedPrefix) if (norm.StartsWith(pre, StringComparison.OrdinalIgnoreCase)) return;
                if (norm.StartsWith("BepInEx/core/", StringComparison.OrdinalIgnoreCase) || norm.StartsWith("BepInEx/unstripped_corlib/", StringComparison.OrdinalIgnoreCase)) return;
                if (managedPlugin.Contains(norm) || managedPatcher.Contains(norm)) return;
                if (norm.StartsWith(".LilithBridge-installer/", StringComparison.OrdinalIgnoreCase) && !norm.StartsWith(".LilithBridge-installer/transactions/", StringComparison.OrdinalIgnoreCase)) return;
                string abs = P(game, norm);
                if (File.Exists(abs)) result.Add(norm);
            };
            foreach (string f in Directory.EnumerateFiles(game, "*", SearchOption.TopDirectoryOnly)) add(Rel(game, f));
            string bep = P(game, "BepInEx");
            if (Directory.Exists(bep))
            {
                foreach (string f in Directory.EnumerateFiles(bep, "*", SearchOption.TopDirectoryOnly)) add(Rel(game, f));
                foreach (string sub in new[] { "config", "plugins", "patchers", "backups" })
                {
                    string abs = Path.Combine(bep, sub);
                    if (Directory.Exists(abs)) foreach (string f in Directory.EnumerateFiles(abs, "*", SearchOption.AllDirectories)) add(Rel(game, f));
                }
            }
            foreach (string extra in new[] { ".LilithBridge-installer/transactions", ".LilithBridge-dependencies" })
            {
                string abs = P(game, extra);
                if (Directory.Exists(abs)) foreach (string f in Directory.EnumerateFiles(abs, "*", SearchOption.AllDirectories)) add(Rel(game, f));
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        static void SnapshotPreserved(string game, MonoLoaderProfile profile, List<MonoLoaderMove> moves, MonoLoaderPlan plan)
        {
            foreach (string rel in PreservedPaths(game, moves, profile)) plan.Preserved[rel] = SetupCore.FileHash(P(game, rel));
            foreach (string rel in IdentityFiles)
            {
                string abs = P(game, rel);
                SetupCore.Require(File.Exists(abs), "LBINSTALL_HOST_UNSUPPORTED");
                plan.Identity.Add(new MonoLoaderFile { Path = rel, Bytes = new FileInfo(abs).Length, Sha256 = SetupCore.FileHash(abs) });
            }
            string marker = MarkerPathFor(game);
            plan.MarkerState = File.Exists(marker) ? SetupCore.FileHash(marker) : "MISSING";
        }

        static void AddMove(List<MonoLoaderMove> moves, string game, string kind, string from)
        {
            var mv = new MonoLoaderMove { Kind = kind, From = from };
            string abs = P(game, from);
            if (kind == "dir")
            {
                if (Directory.Exists(abs)) foreach (string f in Directory.EnumerateFiles(abs, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) mv.Files.Add(new MonoLoaderFile { Path = Rel(game, f), Bytes = new FileInfo(f).Length });
            }
            else { if (File.Exists(abs)) mv.Files.Add(new MonoLoaderFile { Path = from, Bytes = new FileInfo(abs).Length }); }
            moves.Add(mv);
        }

        static string BuildFingerprint(string game, MonoLoaderProfile profile, MonoLoaderPlan plan)
        {
            var sb = new StringBuilder();
            sb.Append(game).Append('\n').Append(profile.CatalogSha256).Append('\n');
            foreach (var kv in plan.Profile.TargetSha.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) sb.Append(kv.Key).Append('|').Append(InstallerCore.FileState(P(game, kv.Key))).Append('\n');
            foreach (var kv in plan.Profile.OldRootAux.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) sb.Append("aux|").Append(kv.Key).Append('|').Append(InstallerCore.FileState(P(game, kv.Key))).Append('\n');
            foreach (string rel in plan.Profile.StaleDirs.Concat(plan.Profile.StaleFiles)) sb.Append("stale|").Append(rel).Append('|').Append(TreeSig(game, rel)).Append('\n');
            sb.Append("plugin|").Append(InstallerCore.FileState(P(game, PluginPath))).Append('\n');
            sb.Append("marker|").Append(plan.MarkerState).Append('\n');
            foreach (var kv in plan.Preserved.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) sb.Append("keep|").Append(kv.Key).Append('|').Append(kv.Value).Append('\n');
            foreach (var f in plan.Identity) sb.Append("game|").Append(f.Path).Append('|').Append(f.Sha256).Append('\n');
            return SetupCore.Hash(Utf8.GetBytes(sb.ToString()));
        }

        public static MonoLoaderPlan Preview(InstallManifest m, string rawGame)
        {
            string game = SetupCore.SafePath(rawGame, null); SetupCore.NoReparse(game);
            MonoLoaderProfile profile = MonoLoaderProfile.Load(m);
            var plan = new MonoLoaderPlan { GameRoot = game, Profile = profile, CatalogSha256 = profile.CatalogSha256 };
            var coreTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var overlayTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rootTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string cfgRel = null, cfgSha = null; var support = new List<KeyValuePair<string, string>>();
            foreach (var kv in profile.TargetRole)
            {
                if (kv.Value == "loader-core") coreTarget[kv.Key] = profile.TargetSha[kv.Key];
                else if (kv.Value == "loader-overlay") overlayTarget[kv.Key] = profile.TargetSha[kv.Key];
                else if (kv.Value == "loader-root") rootTarget[kv.Key] = profile.TargetSha[kv.Key];
                else if (kv.Value == "loader-config") { cfgRel = kv.Key; cfgSha = profile.TargetSha[kv.Key]; }
                else if (kv.Value == "patcher" || kv.Value == "companion") support.Add(new KeyValuePair<string, string>(kv.Key, profile.TargetSha[kv.Key]));
            }
            // parent path type checks
            var checkedParents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rel in profile.TargetSha.Keys)
            {
                string[] parts = rel.Split('/'); string acc = "";
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    acc = acc.Length == 0 ? parts[i] : acc + "/" + parts[i];
                    if (!checkedParents.Add(acc)) continue;
                    string abs = P(game, acc);
                    if (File.Exists(abs)) plan.Conflicts.Add("expected directory, found file: " + acc);
                    else if (Directory.Exists(abs) && HasReparseUnder(abs)) plan.Conflicts.Add("directory is a reparse point: " + acc);
                }
            }
            // old plugin / marker
            string pluginAbs = P(game, PluginPath);
            bool pluginExists = File.Exists(pluginAbs);
            string oldPlugin = InstallerCore.FileState(pluginAbs);
            bool pluginCurrent = oldPlugin == m.PluginSha256;
            bool oldPluginPresent = pluginExists && !pluginCurrent;
            // core
            string coreRel = "BepInEx/core"; string coreAbs = P(game, coreRel);
            bool coreExists = Directory.Exists(coreAbs);
            var coreFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool coreExact = coreExists; bool coreHasOld = false;
            if (File.Exists(coreAbs)) { plan.Conflicts.Add("BepInEx/core is a file"); coreExact = false; }
            if (coreExists)
            {
                if (HasReparseUnder(coreAbs)) plan.Conflicts.Add("BepInEx/core contains a reparse point");
                foreach (string e in Directory.EnumerateFileSystemEntries(coreAbs))
                {
                    string rel = coreRel + "/" + Path.GetFileName(e);
                    if (Directory.Exists(e)) { plan.Conflicts.Add("unexpected subdirectory in BepInEx/core: " + rel); coreExact = false; continue; }
                    string h = SetupCore.FileHash(e);
                    bool t = coreTarget.ContainsKey(rel) && coreTarget[rel] == h;
                    bool o = profile.OldIl2Cpp.ContainsKey(rel) && profile.OldIl2Cpp[rel] == h;
                    if (t) coreFiles[rel] = h;
                    else if (o) { coreExact = false; coreHasOld = true; }
                    else { plan.Conflicts.Add("unknown file in BepInEx/core (not a pinned BepInEx 5 file and not a pinned IL2CPP be.769 file): " + rel); coreExact = false; }
                }
                if (coreFiles.Count != coreTarget.Count) coreExact = false;
            }
            else coreExact = false;
            // overlay
            string ovRel = "BepInEx/unstripped_corlib"; string ovAbs = P(game, ovRel);
            bool ovExists = Directory.Exists(ovAbs); bool ovExact = ovExists;
            if (File.Exists(ovAbs)) { plan.Conflicts.Add("BepInEx/unstripped_corlib is a file"); ovExact = false; }
            if (ovExists)
            {
                if (HasReparseUnder(ovAbs)) plan.Conflicts.Add("BepInEx/unstripped_corlib contains a reparse point");
                int count = 0;
                foreach (string e in Directory.EnumerateFileSystemEntries(ovAbs))
                {
                    string rel = ovRel + "/" + Path.GetFileName(e);
                    if (Directory.Exists(e)) { plan.Conflicts.Add("unexpected subdirectory in BepInEx/unstripped_corlib: " + rel); ovExact = false; continue; }
                    string h = SetupCore.FileHash(e);
                    if (overlayTarget.ContainsKey(rel) && overlayTarget[rel] == h) count++;
                    else { plan.Conflicts.Add("unexpected file in BepInEx/unstripped_corlib (wrong/stale BCL overlay): " + rel); ovExact = false; }
                }
                if (count != overlayTarget.Count) ovExact = false;
            }
            else ovExact = false;
            // root files
            bool rootExact = true; bool rootOld = false;
            foreach (string rel in RootLoader)
            {
                string abs = P(game, rel); string st = InstallerCore.FileState(abs);
                if (st == "MISSING") { rootExact = false; continue; }
                if (rootTarget.ContainsKey(rel) && rootTarget[rel] == st) continue;
                if (profile.OldIl2Cpp.ContainsKey(rel) && profile.OldIl2Cpp[rel] == st) { rootExact = false; rootOld = true; continue; }
                plan.Conflicts.Add("unknown root loader file (matches neither BepInEx 5 profile pin nor old IL2CPP be.769 pin): " + rel); rootExact = false;
            }
            // cfg
            string cfgAbs = P(game, cfgRel); string cfgState = InstallerCore.FileState(cfgAbs);
            if (Directory.Exists(cfgAbs)) { plan.Conflicts.Add("BepInEx/config/BepInEx.cfg is a directory"); cfgState = "DIR"; }
            bool cfgMatch = cfgState == cfgSha;
            bool cfgOld = cfgState != "MISSING" && !cfgMatch;
            // stale dirs/files
            var staleMoves = new List<KeyValuePair<string, string>>();
            foreach (string rel in profile.StaleDirs.Concat(profile.StaleFiles))
            {
                string abs = P(game, rel);
                if (!File.Exists(abs) && !Directory.Exists(abs)) continue;
                if (HasReparseUnder(abs)) { plan.Conflicts.Add("reparse point; refusing to move: " + rel); continue; }
                staleMoves.Add(new KeyValuePair<string, string>(rel, Directory.Exists(abs) ? "dir" : "file"));
            }
            // old root aux (optional)
            var auxMoves = new List<string>();
            foreach (var kv in profile.OldRootAux)
            {
                string abs = P(game, kv.Key);
                if (!File.Exists(abs) && !Directory.Exists(abs)) continue;
                if (Directory.Exists(abs)) { plan.Conflicts.Add("expected old loader aux file, found directory: " + kv.Key); continue; }
                if (HasReparseUnder(abs)) { plan.Conflicts.Add("reparse point: " + kv.Key); continue; }
                if (SetupCore.FileHash(abs) != kv.Value) plan.Warnings.Add("old loader aux file hash differs from be.769 pin; backing it up anyway: " + kv.Key);
                auxMoves.Add(kv.Key);
            }
            // support files (patcher + companions)
            var supportMoves = new List<string>(); var supportWrites = new List<KeyValuePair<string, string>>();
            foreach (var kv in support)
            {
                string abs = P(game, kv.Key); string st = InstallerCore.FileState(abs);
                if (Directory.Exists(abs)) { plan.Conflicts.Add("expected file, found directory: " + kv.Key); continue; }
                if (st == "MISSING" || st != kv.Value) { if (st != "MISSING") supportMoves.Add(kv.Key); supportWrites.Add(kv); }
            }
            // preserve warnings for other plugins/patchers
            string pluginsAbs = P(game, "BepInEx/plugins");
            if (Directory.Exists(pluginsAbs))
            {
                var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BepInEx/plugins/LilithBridge.dll", "BepInEx/plugins/LilithBridge.data-dir.txt" };
                foreach (var kv in profile.TargetRole) if (kv.Value == "companion") managed.Add(kv.Key);
                foreach (string f in Directory.EnumerateFiles(pluginsAbs, "*", SearchOption.AllDirectories))
                {
                    string rel = Rel(game, f);
                    if (!managed.Contains(rel)) plan.Warnings.Add("other plugin preserved (third-party/IL2CPP mods may not work under Mono): " + rel);
                }
            }
            string patchersAbs = P(game, "BepInEx/patchers");
            if (Directory.Exists(patchersAbs))
            {
                var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in profile.TargetRole) if (kv.Value == "patcher") managed.Add(kv.Key);
                foreach (string f in Directory.EnumerateFiles(patchersAbs, "*", SearchOption.AllDirectories))
                {
                    string rel = Rel(game, f);
                    if (!managed.Contains(rel)) plan.Warnings.Add("other patcher preserved (third-party/IL2CPP patchers may not work under Mono): " + rel);
                }
            }
            plan.PluginCurrent = pluginCurrent;
            // Loader files/support are current. When only the plugin differs (NeedsPlugin), the existing
            // plugin transaction backs up/replaces the old plugin itself -- no loader migration is needed
            // and the old plugin is NOT archived by the loader migration (ordinary plugin rollback works).
            bool loaderFilesCurrent = coreExact && ovExact && rootExact && cfgMatch && staleMoves.Count == 0 && auxMoves.Count == 0 && supportMoves.Count == 0 && supportWrites.Count == 0;
            plan.LoaderCurrent = loaderFilesCurrent;
            bool oldPluginMove = oldPluginPresent && !loaderFilesCurrent;
            if (oldPluginPresent && !loaderFilesCurrent)
            {
                if (!HostCapabilities.IsNamedBridge(pluginAbs)) plan.Conflicts.Add("existing BepInEx/plugins/LilithBridge.dll is not a recognized LilithBridge assembly; back it up manually");
                else if (!profile.OldPluginPins.Contains(oldPlugin)) plan.Warnings.Add("existing BepInEx/plugins/LilithBridge.dll hash " + oldPlugin + " is not in the known old-plugin pin list; it will be archived in the loader migration backup (never deleted).");
            }
            bool oldSig = oldPluginMove || rootOld || cfgOld || staleMoves.Count > 0 || auxMoves.Count > 0 || coreHasOld;
            bool anyTarget = coreExists || ovExists || rootStateAny(game, rootTarget) || cfgMatch;
            if (plan.Conflicts.Count > 0) { SnapshotPreserved(game, profile, new List<MonoLoaderMove>(), plan); plan.State = "Conflict"; plan.NeedsWork = true; plan.Fingerprint = BuildFingerprint(game, profile, plan); plan.Changes.Add("加载器冲突：未写入任何文件。"); return plan; }
            if (plan.LoaderCurrent && pluginCurrent) plan.State = "Current";
            else if (plan.LoaderCurrent) plan.State = "NeedsPlugin";
            else if (oldSig) plan.State = "NeedsSwitch";
            else if (anyTarget) plan.State = "NeedsRepair";
            else plan.State = "NeedsInstall";
            plan.FromProfile = oldSig ? "il2cpp-6-be769" : (anyTarget || plan.LoaderCurrent ? "mono-5-5.4.23.6" : "none");
            // --- plan moves (order: old plugin, support, stale, aux, core, overlay, root, cfg) ---
            if (oldPluginMove) AddMove(plan.Moves, game, "file", PluginPath);
            foreach (string rel in supportMoves) AddMove(plan.Moves, game, "file", rel);
            foreach (var s in staleMoves) AddMove(plan.Moves, game, s.Value, s.Key);
            foreach (string rel in auxMoves) AddMove(plan.Moves, game, "file", rel);
            if (coreExists && !coreExact) AddMove(plan.Moves, game, "dir", coreRel);
            if (ovExists && !ovExact) AddMove(plan.Moves, game, "dir", ovRel);
            foreach (string rel in RootLoader) if (InstallerCore.FileState(P(game, rel)) != "MISSING" && !(rootTarget.ContainsKey(rel) && rootTarget[rel] == InstallerCore.FileState(P(game, rel)))) AddMove(plan.Moves, game, "file", rel);
            if (cfgState != "MISSING" && !cfgMatch) AddMove(plan.Moves, game, "file", cfgRel);
            // --- plan writes ---
            if (!coreExact) foreach (var kv in coreTarget.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) plan.Writes.Add(WriteFor(profile, kv.Key, kv.Value));
            if (!ovExact) foreach (var kv in overlayTarget.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) plan.Writes.Add(WriteFor(profile, kv.Key, kv.Value));
            foreach (string rel in RootLoader) if (!(rootTarget.ContainsKey(rel) && rootTarget[rel] == InstallerCore.FileState(P(game, rel)))) plan.Writes.Add(WriteFor(profile, rel, rootTarget[rel]));
            if (!cfgMatch) plan.Writes.Add(WriteFor(profile, cfgRel, cfgSha));
            foreach (var kv in supportWrites.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) plan.Writes.Add(WriteFor(profile, kv.Key, kv.Value));
            foreach (var mv in plan.Moves) { plan.MoveFileCount += mv.Files.Count; plan.MoveBytes += mv.Files.Sum(f => f.Bytes); plan.MovedRoots.Add(mv.From); }
            plan.WriteFileCount = plan.Writes.Count; plan.WriteBytes = plan.Writes.Sum(w => w.Bytes);
            plan.NeedsWork = plan.Moves.Count > 0 || plan.Writes.Count > 0;
            // Preserved-file snapshot must be taken AFTER moves are known, otherwise root loader files
            // and the old BepInEx.cfg that will be moved to before/ are misclassified as "preserved"
            // and the post-apply preserved check fails (LBWIZ_LOADER_PRESERVED_CHANGED).
            SnapshotPreserved(game, profile, plan.Moves, plan);
            // Directories created for writes (e.g. BepInEx/unstripped_corlib); removed again on rollback
            // when empty so the pre-migration tree is restored exactly.
            {
                var createdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var w in plan.Writes)
                {
                    string[] parts = w.Path.Split('/'); string acc = "";
                    for (int i = 0; i < parts.Length - 1; i++)
                    {
                        acc = acc.Length == 0 ? parts[i] : acc + "/" + parts[i];
                        if (!createdSet.Add(acc)) continue;
                        if (!Directory.Exists(P(game, acc))) plan.CreatedDirs.Add(acc);
                    }
                }
            }
            // changes text
            if (plan.State == "NeedsSwitch") plan.Changes.Add("备份旧 BepInEx 6 IL2CPP 加载器（core/stale 目录/根文件/旧 BepInEx.cfg）与旧插件到 .LilithBridge-installer\\loader-migrations\\<id>\\before；旧插件归档后由插件事务安装新版。");
            else if (plan.State == "NeedsInstall") plan.Changes.Add("全新安装 BepInEx 5.4.23.6 Mono 加载器（core/overlay/root/cfg/patcher/companions）。");
            else if (plan.State == "NeedsRepair") plan.Changes.Add("修复/补全 BepInEx 5 Mono 加载器（已知目标文件备份后重写）。");
            else if (plan.State == "NeedsPlugin") plan.Changes.Add("Mono 加载器已就绪；仅更新插件（旧插件由插件事务备份/回滚，不创建加载器迁移）。");
            else if (plan.State == "Current") plan.Changes.Add("Mono 加载器与插件均为当前版本：无需改动。");
            if (plan.Moves.Count > 0) plan.Changes.Add("加载器迁移备份 " + plan.Moves.Count + " 组 / " + plan.MoveFileCount + " 个文件（" + plan.MoveBytes + " 字节）→ before\\。");
            if (plan.Writes.Count > 0) plan.Changes.Add("写入 " + plan.WriteFileCount + " 个加载器/支持文件（" + plan.WriteBytes + " 字节）：core/overlay/root/cfg/patcher/companions。");
            plan.Changes.Add("保留其他 plugins/patchers/config（含 BepInEx.cfg 旧备份）、数据标记与数据根；不迁移/不改写玩家数据。");
            plan.Changes.Add("旧 IL2CPP 加载器/旧插件备份可用于恢复旧运行时：MonoLoader.RollbackLast 或安装器“回退上次安装”（组合回退插件+加载器）。");
            plan.Changes.Add("第三方 IL2CPP 模组保留但可能在 Mono 下不可用；未知 core 文件会严格停止且不删除。");
            foreach (var mv in plan.Moves) plan.Notes.Add("move " + mv.Kind + ": " + mv.From + " (" + mv.Files.Count + " files)");
            plan.Notes.Add("marker: " + plan.MarkerState + " (untouched by loader migration)");
            plan.Fingerprint = BuildFingerprint(game, profile, plan);
            return plan;
        }
        static bool rootStateAny(string game, Dictionary<string, string> rootTarget)
        {
            foreach (string rel in RootLoader) if (File.Exists(P(game, rel))) return true;
            return false;
        }
        static MonoLoaderWrite WriteFor(MonoLoaderProfile profile, string rel, string sha)
        {
            long bytes = 0; string b; if (profile.TargetBytes.TryGetValue(rel, out b)) { try { bytes = Convert.ToInt64(b); } catch { bytes = 0; } }
            return new MonoLoaderWrite { Path = rel, Role = profile.TargetRole.ContainsKey(rel) ? profile.TargetRole[rel] : "loader-root", Sha256 = sha, Bytes = bytes };
        }

        static string MigrationsDir(string game) { return P(game, StateDir + "\\" + LoaderDir); }
        static string MigrationDir(string game, string id) { return P(game, StateDir + "\\" + LoaderDir + "\\" + id); }
        static string JournalPath(string game, string id) { return Path.Combine(MigrationDir(game, id), "journal.json"); }
        static Dictionary<string, object> ReadJournal(string game, string id)
        {
            SetupCore.Require(System.Text.RegularExpressions.Regex.IsMatch(id ?? "", "^[0-9a-f]{32}$"), "LBWIZ_LOADER_MIGRATION_ID_INVALID");
            string path = JournalPath(game, id); SetupCore.NoReparse(path);
            SetupCore.Require(File.Exists(path), "LBWIZ_LOADER_MIGRATION_NOT_FOUND");
            var j = DataJson.Read(File.ReadAllText(path, Utf8));
            SetupCore.Require(Convert.ToInt32(j["schema"]) == 1 && Str(j, "kind") == "mono-loader-migration" && SetupCore.Same(Str(j, "game") ?? "", game), "LBWIZ_LOADER_JOURNAL_IDENTITY_MISMATCH");
            return j;
        }
        public static List<string> Migrations(string game)
        {
            string dir = MigrationsDir(SetupCore.SafePath(game, null)); var ids = new List<string>();
            if (Directory.Exists(dir)) foreach (string d in Directory.GetDirectories(dir)) { string id = Path.GetFileName(d); if (System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-f]{32}$") && File.Exists(Path.Combine(d, "journal.json"))) ids.Add(id); }
            return ids;
        }
        public static List<string> Pending(string game)
        {
            var outIds = new List<string>();
            foreach (string id in Migrations(game)) { try { var j = ReadJournal(SetupCore.SafePath(game, null), id); string ph = Str(j, "phase"); if (ph != "Applied" && ph != "RolledBack") outIds.Add(id); } catch { outIds.Add(id); } }
            return outIds;
        }
        public static string LatestApplied(string game)
        {
            string best = null; string bestUtc = "";
            foreach (string id in Migrations(game))
            {
                try { var j = ReadJournal(SetupCore.SafePath(game, null), id); if (Str(j, "phase") != "Applied") continue; string u = Str(j, "utc") ?? ""; if (best == null || String.CompareOrdinal(u, bestUtc) >= 0) { best = id; bestUtc = u; } } catch { }
            }
            return best;
        }
        public static string Latest(string game)
        {
            string best = null; string bestUtc = "";
            foreach (string id in Migrations(game))
            {
                try { var j = ReadJournal(SetupCore.SafePath(game, null), id); string ph = Str(j, "phase"); if (ph == "RolledBack") continue; string u = Str(j, "utc") ?? ""; if (best == null || String.CompareOrdinal(u, bestUtc) >= 0) { best = id; bestUtc = u; } } catch { }
            }
            return best;
        }
        internal static string JournalUtc(string game, string id) { try { return Str(ReadJournal(SetupCore.SafePath(game, null), id), "utc") ?? ""; } catch { return ""; } }
        internal static string PluginBefore(string game, string id) { try { var j = ReadJournal(SetupCore.SafePath(game, null), id); var pj = j["plugin"] as Dictionary<string, object>; return pj == null ? "MISSING" : (Str(pj, "before") ?? "MISSING"); } catch { return "MISSING"; } }
        internal static string RecoveryFingerprint(string game, string id)
        {
            string g = SetupCore.SafePath(game, null); var j = ReadJournal(g, id); var sb = new StringBuilder();
            sb.Append(id).Append('|').Append(SetupCore.FileHash(JournalPath(g, id))).Append('|').Append(InstallerCore.FileState(P(g, PluginPath))).Append('\n');
            object[] writes = j["writes"] as object[];
            if (writes != null) foreach (object o in writes) { var w = AsMap(o); string wp = P(g, Str(w, "path")); sb.Append(Str(w, "path")).Append('=').Append(Directory.Exists(wp) ? "DIR" : InstallerCore.FileState(wp)).Append('\n'); }
            object[] moves = j["moves"] as object[];
            if (moves != null) foreach (object o in moves) { var mv = AsMap(o); string from = Str(mv, "from"); sb.Append("M|").Append(from).Append('=').Append(TreeSig(g, from)).Append('\n'); }
            return SetupCore.Hash(Utf8.GetBytes(sb.ToString()));
        }
        internal static List<string> RecoveryIds(string game, bool pendingOnly, string latestCommittedPluginUtc, bool anyPendingPluginBeforeMissing)
        {
            string g = SetupCore.SafePath(game, null);
            var ids = new List<string>();
            var pending = Pending(g);
            string latest = LatestApplied(g);
            if (pendingOnly)
            {
                foreach (string id in pending) ids.Add(id);
                if (latest != null && (latestCommittedPluginUtc == null || String.CompareOrdinal(JournalUtc(g, latest), latestCommittedPluginUtc) > 0 || anyPendingPluginBeforeMissing) && !ids.Contains(latest)) ids.Add(latest);
            }
            else
            {
                if (latest != null && (latestCommittedPluginUtc == null || anyPendingPluginBeforeMissing || String.CompareOrdinal(JournalUtc(g, latest), latestCommittedPluginUtc) > 0)) ids.Add(latest);
            }
            ids.Sort(delegate(string a, string b) { return String.CompareOrdinal(JournalUtc(g, b), JournalUtc(g, a)); });
            return ids;
        }

        public static MonoLoaderResult Execute(InstallManifest m, MonoLoaderPlan approved)
        {
            SetupCore.Require(approved != null, "LBWIZ_LOADER_PREVIEW_REQUIRED");
            string game = approved.GameRoot; SetupCore.NoReparse(game);
            var fresh = Preview(m, game);
            SetupCore.Require(fresh.State != "Conflict", "LBWIZ_LOADER_CONFLICT:" + String.Join(";", fresh.Conflicts.ToArray()));
            SetupCore.Require(approved.Fingerprint == fresh.Fingerprint && approved.State == fresh.State && SetupCore.Same(approved.GameRoot, game), "LBWIZ_LOADER_PREVIEW_CHANGED_RECHECK");
            if (!fresh.NeedsWork) return new MonoLoaderResult { NoChange = true, State = fresh.State, Notes = fresh.Notes, Warnings = fresh.Warnings };
            string id = Guid.NewGuid().ToString("N");
            string migDir = MigrationDir(game, id); Directory.CreateDirectory(migDir);
            string beforeDir = Path.Combine(migDir, "before"); Directory.CreateDirectory(beforeDir);
            string journalPath = Path.Combine(migDir, "journal.json");
            // before-file hashes (computed before any move; old artifacts ~160MB)
            foreach (var mv in fresh.Moves)
            {
                foreach (var f in mv.Files)
                {
                    string abs = P(game, f.Path); SetupCore.Require(File.Exists(abs), "LBWIZ_LOADER_SOURCE_MISSING:" + f.Path);
                    f.Sha256 = SetupCore.FileHash(abs); f.Bytes = new FileInfo(abs).Length;
                }
            }
            var j = new Dictionary<string, object>();
            j["schema"] = 1; j["kind"] = "mono-loader-migration"; j["id"] = id; j["game"] = game;
            j["utc"] = DateTime.UtcNow.ToString("o"); j["phase"] = "Prepared";
            j["from_profile"] = fresh.FromProfile; j["to_profile"] = fresh.ToProfile; j["catalog_sha256"] = fresh.CatalogSha256;
            j["plugin"] = new Dictionary<string, object> { { "path", PluginPath }, { "before", InstallerCore.FileState(P(game, PluginPath)) }, { "after", m.PluginSha256 } };
            var moveRows = new List<object>(); var beforeFiles = new List<object>();
            foreach (var mv in fresh.Moves)
            {
                var files = new List<object>();
                foreach (var f in mv.Files) { files.Add(new Dictionary<string, object> { { "path", f.Path }, { "sha256", f.Sha256 }, { "bytes", f.Bytes } }); beforeFiles.Add(new Dictionary<string, object> { { "path", f.Path }, { "backup", "before/" + f.Path }, { "sha256", f.Sha256 }, { "bytes", f.Bytes }, { "group", mv.From } }); }
                moveRows.Add(new Dictionary<string, object> { { "kind", mv.Kind }, { "from", mv.From }, { "to", "before/" + mv.From }, { "files", files.ToArray() } });
            }
            j["moves"] = moveRows.ToArray();
            var writeRows = new List<object>(); foreach (var w in fresh.Writes) writeRows.Add(new Dictionary<string, object> { { "path", w.Path }, { "role", w.Role }, { "sha256", w.Sha256 }, { "bytes", w.Bytes } });
            j["writes"] = writeRows.ToArray();
            var keepRows = new List<object>(); foreach (var kv in fresh.Preserved.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) keepRows.Add(new Dictionary<string, object> { { "path", kv.Key }, { "sha256", kv.Value } });
            j["preserved"] = keepRows.ToArray();
            var identityRows = new List<object>(); foreach (var f in fresh.Identity) identityRows.Add(new Dictionary<string, object> { { "path", f.Path }, { "sha256", f.Sha256 }, { "bytes", f.Bytes } });
            j["game_identity"] = identityRows.ToArray();
            j["marker"] = new Dictionary<string, object> { { "path", fresh.MarkerPath }, { "sha256", fresh.MarkerState } };
            j["warnings"] = fresh.Warnings.ToArray();
            j["changes"] = fresh.Changes.ToArray();
            j["created_dirs"] = fresh.CreatedDirs.ToArray();
            WriteJsonAtomic(journalPath, j);
            try
            {
                j["phase"] = "Applying"; WriteJsonAtomic(journalPath, j);
                foreach (var mv in fresh.Moves)
                {
                    string src = P(game, mv.From), dst = Path.Combine(beforeDir, mv.From.Replace('/', '\\'));
                    SetupCore.Require(File.Exists(src) || Directory.Exists(src), "LBWIZ_LOADER_MOVE_SOURCE_MISSING:" + mv.From);
                    string dstParent = Path.GetDirectoryName(dst); if (!Directory.Exists(dstParent)) Directory.CreateDirectory(dstParent);
                    SetupCore.Require(!File.Exists(dst) && !Directory.Exists(dst), "LBWIZ_LOADER_BACKUP_EXISTS:" + mv.From);
                    if (mv.Kind == "dir") Directory.Move(src, dst); else File.Move(src, dst);
                    WriteJsonAtomic(journalPath, j);
                }
                foreach (var w in fresh.Writes)
                {
                    string src = P(m.PackageRoot, m.MonoPayloadRoot + "/" + w.Path.Replace('\\', '/'));
                    string dst = P(game, w.Path); string parent = Path.GetDirectoryName(dst);
                    if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                    SetupCore.Require(!File.Exists(dst) && !Directory.Exists(dst), "LBWIZ_LOADER_TARGET_EXISTS:" + w.Path);
                    SetupCore.Require(File.Exists(src) && SetupCore.FileHash(src) == w.Sha256, "LBWIZ_LOADER_PAYLOAD_CHANGED:" + w.Path);
                    string temp = dst + ".lb-" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".tmp";
                    File.Copy(src, temp); SetupCore.Require(SetupCore.FileHash(temp) == w.Sha256, "LBWIZ_LOADER_COPY_VERIFY_FAILED:" + w.Path);
                    File.Move(temp, dst);
                    WriteJsonAtomic(journalPath, j);
                }
                // verify installed files + backups
                foreach (var w in fresh.Writes) SetupCore.Require(InstallerCore.FileState(P(game, w.Path)) == w.Sha256, "LBWIZ_LOADER_COPY_VERIFY_FAILED:" + w.Path);
                foreach (var mv in fresh.Moves) foreach (var f in mv.Files) SetupCore.Require(InstallerCore.FileState(Path.Combine(beforeDir, f.Path.Replace('/', '\\'))) == f.Sha256, "LBWIZ_LOADER_BACKUP_HASH_MISMATCH:" + f.Path);
                // moved-away stale/aux/plugin paths must be gone unless re-created by a write
                var writeSet = new HashSet<string>(fresh.Writes.Select(w => w.Path), StringComparer.OrdinalIgnoreCase);
                foreach (var mv in fresh.Moves)
                {
                    bool recreated = writeSet.Contains(mv.From) || fresh.Writes.Any(w => w.Path.StartsWith(mv.From + "/", StringComparison.OrdinalIgnoreCase));
                    if (!recreated) SetupCore.Require(!File.Exists(P(game, mv.From)) && !Directory.Exists(P(game, mv.From)), "LBWIZ_LOADER_MOVED_PATH_REMAINS:" + mv.From);
                }
                // preserved + game identity + marker untouched
                foreach (var kv in fresh.Preserved) SetupCore.Require(InstallerCore.FileState(P(game, kv.Key)) == kv.Value, "LBWIZ_LOADER_PRESERVED_CHANGED:" + kv.Key);
                foreach (var f in fresh.Identity) SetupCore.Require(InstallerCore.FileState(P(game, f.Path)) == f.Sha256, "LBWIZ_LOADER_GAME_CHANGED:" + f.Path);
                SetupCore.Require(InstallerCore.FileState(MarkerPathFor(game)) == fresh.MarkerState, "LBWIZ_LOADER_MARKER_CHANGED");
                // manifests + reports
                WriteJsonAtomic(Path.Combine(migDir, "before-manifest.json"), new Dictionary<string, object> { { "schema", 1 }, { "id", id }, { "game", game }, { "utc", j["utc"] }, { "files", beforeFiles.ToArray() } });
                var afterRows = new List<object>(); foreach (var w in fresh.Writes) afterRows.Add(new Dictionary<string, object> { { "path", w.Path }, { "role", w.Role }, { "sha256", w.Sha256 }, { "bytes", w.Bytes } });
                WriteJsonAtomic(Path.Combine(migDir, "after-manifest.json"), new Dictionary<string, object> { { "schema", 1 }, { "id", id }, { "game", game }, { "utc", DateTime.UtcNow.ToString("o") }, { "writes", afterRows.ToArray() }, { "preserved", keepRows.ToArray() }, { "game_identity", identityRows.ToArray() }, { "marker", j["marker"] } });
                j["phase"] = "Applied"; j["applied_utc"] = DateTime.UtcNow.ToString("o"); WriteJsonAtomic(journalPath, j);
                var report = new StringBuilder();
                report.AppendLine("# Mono loader migration " + id).AppendLine();
                report.AppendLine("- game: " + game);
                report.AppendLine("- from " + fresh.FromProfile + " -> " + fresh.ToProfile + " (state " + fresh.State + ")");
                report.AppendLine("- catalog SHA-256: " + fresh.CatalogSha256);
                report.AppendLine("- plugin before: " + ((Dictionary<string, object>)j["plugin"])["before"] + " -> after " + m.PluginSha256);
                report.AppendLine("- moves: " + fresh.Moves.Count + " groups / " + fresh.MoveFileCount + " files; writes: " + fresh.WriteFileCount + " files; preserved: " + fresh.Preserved.Count + " files");
                report.AppendLine("- rollback: MonoLoader.RollbackLast / InstallerCore.RestoreLast (plugin transaction rollback alone does NOT restore the old plugin; it lives in before/).");
                File.WriteAllText(Path.Combine(migDir, "report.md"), report.ToString(), Utf8);
                return new MonoLoaderResult { NoChange = false, Id = id, State = "Applied", Journal = journalPath, MigrationDir = migDir, ReportPath = Path.Combine(migDir, "report.md"), Warnings = fresh.Warnings, Notes = fresh.Notes };
            }
            catch (Exception error)
            {
                j["error"] = error.Message; j["failed_utc"] = DateTime.UtcNow.ToString("o");
                try { WriteJsonAtomic(journalPath, j); } catch { }
                try { RollbackInternal(game, id, true); }
                catch { try { j["phase"] = "RecoveryBlocked"; j["recovery_error"] = "rollback_failed"; WriteJsonAtomic(journalPath, j); } catch { } throw new SetupException("LBWIZ_LOADER_RECOVERY_BLOCKED"); }
                throw new SetupException("LBWIZ_LOADER_MIGRATION_FAILED_ROLLED_BACK");
            }
        }

        public static MonoLoaderResult RollbackLast(string rawGame, bool confirm)
        {
            SetupCore.Require(confirm, "LBWIZ_LOADER_ROLLBACK_REVIEW_AND_CONFIRM_FIRST");
            string game = SetupCore.SafePath(rawGame, null); SetupCore.NoReparse(game);
            string id = Latest(game);
            SetupCore.Require(id != null, "LBWIZ_LOADER_NO_MIGRATION_TO_ROLLBACK");
            return InstallerCore.WithGameStopped(game, delegate { return RollbackInternal(game, id, false); });
        }
        public static MonoLoaderResult Rollback(string rawGame, string id, bool confirm)
        {
            SetupCore.Require(confirm, "LBWIZ_LOADER_ROLLBACK_REVIEW_AND_CONFIRM_FIRST");
            string game = SetupCore.SafePath(rawGame, null); SetupCore.NoReparse(game);
            return InstallerCore.WithGameStopped(game, delegate { return RollbackInternal(game, id, false); });
        }
        internal static MonoLoaderResult RollbackTolerant(string rawGame, string id)
        {
            string game = SetupCore.SafePath(rawGame, null); SetupCore.NoReparse(game);
            return RollbackInternal(game, id, true);
        }
        internal static MonoLoaderResult RollbackUnderLock(string rawGame, string id)
        {
            string game = SetupCore.SafePath(rawGame, null); SetupCore.NoReparse(game);
            return RollbackInternal(game, id, false);
        }

        static bool DirEqualsFiles(string abs, object[] files)
        {
            if (!Directory.Exists(abs)) return false;
            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (object o in files) { var f = AsMap(o); expected[Str(f, "path")] = Str(f, "sha256"); }
            int seen = 0;
            foreach (string e in Directory.EnumerateFileSystemEntries(abs, "*", SearchOption.AllDirectories))
            {
                if (Directory.Exists(e)) return false;
                string rel = e; string norm = rel.Replace('\\', '/'); string suffix = null;
                foreach (string k in expected.Keys) if (norm.EndsWith("/" + k, StringComparison.OrdinalIgnoreCase) || norm.Equals(k, StringComparison.OrdinalIgnoreCase)) { suffix = k; break; }
                if (suffix == null) return false;
                if (SetupCore.FileHash(e) != expected[suffix]) return false;
                seen++;
            }
            return seen == expected.Count;
        }
        static bool MoveRestored(string game, Dictionary<string, object> mv)
        {
            string from = Str(mv, "from"); object[] files = mv["files"] as object[];
            string abs = P(game, from);
            if (Str(mv, "kind") == "file")
            {
                if (!File.Exists(abs) || files.Length != 1) return false;
                return SetupCore.FileHash(abs) == Str(AsMap(files[0]), "sha256");
            }
            return DirEqualsFiles(abs, files);
        }
        static MonoLoaderResult RollbackInternal(string rawGame, string id, bool tolerant)
        {
            string game = SetupCore.SafePath(rawGame, null); SetupCore.NoReparse(game);
            var j = ReadJournal(game, id); string phase = Str(j, "phase");
            if (phase == "RolledBack") throw new SetupException("LBWIZ_LOADER_ALREADY_ROLLED_BACK");
            bool strict = phase == "Applied"; if (!strict && !tolerant && phase != "Prepared" && phase != "Applying" && phase != "RecoveryBlocked") throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_UNKNOWN");
            string migDir = MigrationDir(game, id), journalPath = Path.Combine(migDir, "journal.json");
            string discard = Path.Combine(migDir, "discard-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")); int discarded = 0, restored = 0;
            object[] writes = j["writes"] as object[]; if (writes == null) writes = new object[0];
            object[] moves = j["moves"] as object[]; if (moves == null) moves = new object[0];
            var plugin = AsMap(j["plugin"]); string pluginBefore = Str(plugin, "before"), pluginAfter = Str(plugin, "after");
            string pluginAbs = P(game, PluginPath);
            var beforeHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (object o in moves) { var mv = AsMap(o); object[] files = mv["files"] as object[]; if (files != null) foreach (object fo in files) { var f = AsMap(fo); beforeHash[Str(f, "path")] = Str(f, "sha256"); } }
            Action<string, string> discardTarget = delegate(string rel, string kind)
            {
                string abs = P(game, rel), dst = Path.Combine(discard, rel.Replace('/', '\\'));
                string parent = Path.GetDirectoryName(dst); if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                if (Directory.Exists(abs)) Directory.Move(abs, dst); else if (File.Exists(abs)) File.Move(abs, dst); else return;
                discarded++;
            };
            // 1) plugin target: new plugin (from plugin tx) may still be installed when rolling back standalone.
            if (File.Exists(pluginAbs) || Directory.Exists(pluginAbs))
            {
                string st = InstallerCore.FileState(pluginAbs);
                if (Directory.Exists(pluginAbs)) { if (strict) throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_CHANGED:plugin_directory"); discardTarget(PluginPath, "plugin"); }
                else if (st == pluginAfter) discardTarget(PluginPath, "plugin");
                else if (st == pluginBefore) { /* already restored */ }
                else if (!strict) discardTarget(PluginPath, "plugin");
                else throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_CHANGED:plugin");
            }
            // 2) discard installed writes (reverse); tolerate already-restored before files.
            for (int i = writes.Length - 1; i >= 0; i--)
            {
                var w = AsMap(writes[i]); string rel = Str(w, "path"), abs = P(game, rel); string expected = Str(w, "sha256");
                if (!File.Exists(abs)) { if (strict) throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_CHANGED:" + rel); continue; }
                string h = SetupCore.FileHash(abs);
                if (h == expected) { discardTarget(rel, "write"); continue; }
                if (beforeHash.ContainsKey(rel) && h == beforeHash[rel]) continue; // already restored
                if (!strict) { discardTarget(rel, "write"); continue; }
                throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_CHANGED:" + rel);
            }
            // 3) leftover files inside wholly-owned dirs (core/overlay): tolerate already-restored or remove empty; non-strict discards extras.
            foreach (object o in moves)
            {
                var mv = AsMap(o); if (Str(mv, "kind") != "dir") continue;
                string from = Str(mv, "from"), abs = P(game, from);
                if (!Directory.Exists(abs)) continue;
                object[] files = mv["files"] as object[];
                if (DirEqualsFiles(abs, files)) continue; // already restored
                bool empty = !Directory.EnumerateFileSystemEntries(abs, "*", SearchOption.AllDirectories).Any();
                if (empty) { Directory.Delete(abs, true); continue; }
                if (strict) throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_CHANGED:" + from);
                discardTarget(from, "dir");
            }
            // 4) restore backups (reverse)
            for (int i = moves.Length - 1; i >= 0; i--)
            {
                var mv = AsMap(moves[i]); string from = Str(mv, "from"), kind = Str(mv, "kind");
                string backup = Path.Combine(migDir, "before", from.Replace('/', '\\')); string dst = P(game, from);
                if (MoveRestored(game, mv)) { restored += (mv["files"] as object[]).Length; continue; }
                if (!File.Exists(backup) && !Directory.Exists(backup)) { if (strict) throw new SetupException("LBWIZ_LOADER_BACKUP_MISSING:" + from); continue; }
                if (File.Exists(dst) || Directory.Exists(dst))
                {
                    bool derived = kind == "dir" && (from == "BepInEx/cache" || from == "dotnet" || from == "BepInEx/interop" || from == "BepInEx/unity-libs");
                    if (strict && !derived) throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_CHANGED:" + from);
                    discardTarget(from, "recreated");
                }
                string parent = Path.GetDirectoryName(dst); if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                if (kind == "dir") Directory.Move(backup, dst); else File.Move(backup, dst);
                object[] files = mv["files"] as object[];
                if (files != null) foreach (object fo in files)
                {
                    var f = AsMap(fo); string rel = Str(f, "path"), sha = Str(f, "sha256");
                    string abs = P(game, rel); SetupCore.Require(File.Exists(abs) && SetupCore.FileHash(abs) == sha, "LBWIZ_LOADER_RESTORE_VERIFY_FAILED:" + rel);
                    restored++;
                }
            }
            // 4b) remove directories created for writes when now empty (deepest first).
            object[] createdDirs = j["created_dirs"] as object[];
            if (createdDirs != null)
            {
                foreach (string d in createdDirs.Cast<string>().OrderByDescending(x => x.Length))
                {
                    string abs = P(game, d);
                    if (Directory.Exists(abs) && !Directory.EnumerateFileSystemEntries(abs, "*", SearchOption.AllDirectories).Any()) Directory.Delete(abs, true);
                }
            }
            // 5) final consistency: writes targets must be absent or equal their before hash
            for (int i = 0; i < writes.Length; i++)
            {
                var w = AsMap(writes[i]); string rel = Str(w, "path"), abs = P(game, rel);
                if (File.Exists(abs) && beforeHash.ContainsKey(rel) && SetupCore.FileHash(abs) == beforeHash[rel]) continue;
                if (File.Exists(abs) && SetupCore.FileHash(abs) == Str(w, "sha256")) throw new SetupException("LBWIZ_LOADER_ROLLBACK_LEFTOVER:" + rel);
                if (File.Exists(abs) && strict) throw new SetupException("LBWIZ_LOADER_ROLLBACK_STATE_CHANGED:" + rel);
            }
            j["phase"] = "RolledBack"; j["rolled_back_utc"] = DateTime.UtcNow.ToString("o");
            j["rollback"] = new Dictionary<string, object> { { "strict", strict }, { "tolerant", tolerant }, { "discard", Path.GetFileName(discard) }, { "restored_files", restored }, { "discarded", discarded } };
            WriteJsonAtomic(journalPath, j);
            var report = new StringBuilder();
            report.AppendLine("# Rollback of Mono loader migration " + id).AppendLine();
            report.AppendLine("- game: " + game).AppendLine("- strict: " + strict + "; restored files: " + restored + "; discarded: " + discarded);
            report.AppendLine("- old loader/plugin restored from before/ (byte-verified SHA-256).");
            File.WriteAllText(Path.Combine(migDir, "rollback-report.md"), report.ToString(), Utf8);
            return new MonoLoaderResult { NoChange = false, Id = id, State = "RolledBack", Journal = journalPath, MigrationDir = migDir, ReportPath = Path.Combine(migDir, "rollback-report.md") };
        }
    }
}
