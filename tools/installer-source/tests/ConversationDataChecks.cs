using System;
using System.IO;
using System.Text;
using System.Reflection;
using System.Collections.Generic;

namespace LilithSetup
{
    // Offline fixtures only. Exercise both the install preflight and the exact
    // recovery preflight used by RestoreJournal, without installing anything.
    internal static class ConversationDataChecks
    {
        const string Unsupported = "LBINSTALL_NEW_DATA_TARGET_UNVERIFIED";
        const string Unknown = "LBINSTALL_DATA_STATE_UNKNOWN";
        const string OK = "OK";
        const string Draft = "v4-self-draft-v1.json", Window = "v4-reflection-window.json";
        const string History = "{\"ModelRequestSerial\":{\"reader\":\"reflection-revisit-history-v1\",\"value\":2},\"EarlierRevisits\":[{}]}";
        const string One = "{\"Version\":1,\"Text\":\"wind\"}";
        const string Bundle = "{\"Version\":5,\"Lines\":[" + One + ",{\"Version\":3,\"Text\":\"sea\"}]}";
        const string InFlight = "{\"ModelRequestSerial\":1,\"Work\":{\"Target\":" + History + "}}";
        static string work, joint;
        static int count;
        static void Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
        static string Result(Action run)
        {
            try { run(); return OK; }
            catch (SetupException ex) { return ex.Message; }
            catch (TargetInvocationException ex) { if (!(ex.InnerException is SetupException)) throw; return ex.InnerException.Message; }
        }
        static void Case(string name, string pluginHash, string file, string body, string expected)
        {
            string game = Path.Combine(work, (++count).ToString()), data = Path.Combine(game, "LilithBridgeData");
            string test = Path.Combine(data, file);
            Write(Path.Combine(game, InstallManifest.Marker), "LilithBridgeData");
            Write(Path.Combine(game, InstallManifest.Plugin), "fixture");
            if (body != null) Write(test, body);
            string before = body == null ? "" : SetupCore.Hash(File.ReadAllBytes(test));
            var j = new Dictionary<string, object> {
                { "files", new object[] { new Dictionary<string, object>{{"path", InstallManifest.Plugin},{"before",pluginHash}} } },
                { "data_root", data }
            };
            string check = Result(() => PersistentStateCompatibility.Check(data, pluginHash));
            var method = typeof(InstallerCore).GetMethod("CheckRecoveryWork", BindingFlags.Static | BindingFlags.NonPublic);
            string recovery = Result(() => method.Invoke(null, new object[] { game, j }));
            if (check != expected || recovery != expected) throw new Exception(name + " expected " + expected + " actual " + check + "/" + recovery);
            if (body != null && (before != SetupCore.Hash(File.ReadAllBytes(test)) || Directory.GetFiles(data, "*", SearchOption.AllDirectories).Length != 1))
                throw new Exception(name + " mutated fixture");
            Console.WriteLine("PASS " + name + " " + expected);
        }
        static string Packet(string field)
        {
            return "{\"format\":\"reflection-purpose-transfer-v1\",\"" + field + "\":" + InFlight + "}";
        }
        public static void Main(string[] args)
        {
            Environment.SetEnvironmentVariable("LILITH_BRIDGE_DATA_DIR", null);
            work = Path.Combine(Path.GetFullPath(args[0]), "cases-" + Guid.NewGuid().ToString("N").Substring(0,8));
            joint = args[1];
            if (joint != PersistentStateCompatibility.BundleReader || joint != ReflectionWorkCompatibility.HistoryReader)
                throw new Exception("Candidate does not match independently pinned readers");
            string older = ReflectionWorkCompatibility.CurrentWorkReader;
            string daily = PersistentStateCompatibility.Daily166;
            string transfer = @"reflection-purpose-transfers-v1\parked.json";
            string first = PersistentStateCompatibility.FirstUnion;
            const string Card = @"合玩信笺\aabbccddaabbccddaabbccddaabbccdd.json";
            const string Timed = "{\"Version\":3,\"When\":\"quiet\",\"NotBeforeUtc\":\"2026-12-28T10:10:00Z\",";
            const string Paced = Timed + "\"Pace\":{\"Count\":2,\"EarliestUtc\":\"2026-12-28T10:30:00Z\"}}";
            const string Spaced = Timed + "\"OpeningAfterUtc\":\"2026-12-28T10:15:00Z\"}";
            foreach (string image in new[] { joint, daily, older, first })
            {
                string prefix = image.Substring(0,8) + "/";
                string result = image == joint || image == first ? OK : Unsupported;
                string latest = image == joint ? OK : Unsupported;
                Case(prefix + "plain-card", image, Card, "{\"text\":\"wind\"}", OK);
                Case(prefix + "null-sheet", image, Card, "{\"sheet\":null}", OK);
                Case(prefix + "sheet", image, Card, "{\"sheet\":\"2,1,A,03\"}", latest);
                Case(prefix + "v6-protected", image, Draft, "{\"Version\":6,\"Lines\":[" + One + "]}", latest);
                Case(prefix + "v6-multi", image, Draft, "{\"Version\":6,\"Lines\":[" + Spaced + "," + Paced + "]}", latest);
                Case(prefix + "pace", image, Draft, Paced, latest);
                Case(prefix + "spacing", image, Draft, Spaced, latest);
                Case(prefix + "v5-mixed", image, Draft, Bundle.Replace(One, Paced), latest);
                if (args.Length > 4) Case(prefix + "product-v6", image, Draft, File.ReadAllText(args[4]), latest);
                if (args.Length > 5) Case(prefix + "product-card", image, Card, File.ReadAllText(args[5]), latest);
                for (int v=1; v<=4; ++v)
                    Case(prefix + "line-" + v, image, Draft, One.Replace(":1", ":" + v), OK);
                Case(prefix + "legacy-receipt", image, Window, "{\"ModelRequestSerial\":{\"reader\":\"reflection-main-revisit-origin-v1\",\"value\":2}}", OK);
                Case(prefix + "line-with-revisit-proof", image, Draft, "{\"Version\":1,\"Dependencies\":[{\"Kind\":\"revisit_purpose\"}]}", result);
                Case(prefix + "ordinary-line-with-proof", image, Draft, "{\"Version\":2,\"Dependencies\":[{\"Kind\":\"utterance\"}]}", OK);
                Case(prefix + "one-protected-line", image, Draft, "{\"Version\":5,\"Lines\":[" + One + "]}", result);
                Case(prefix + "multiple-lines", image, Draft, Bundle, result);
                Case(prefix + "older-receipts", image, Window, History, result);
                Case(prefix + "history-in-target", image, Window, InFlight, result);
                Case(prefix + "unmarked-history", image, Window, "{\"EarlierRevisits\":[{}]}", result);
                Case(prefix + "unmarked-retained", image, Window, "{\"Work\":{\"Target\":{\"ReferencedRevisits\":[{}]}}}", result);
                Case(prefix + "transfer-journal", image, transfer, Packet("journal"), result);
                Case(prefix + "transfer-restore", image, transfer + ".purge-tmp", Packet("restore_plan"), result);
                Case(prefix + "future-line", image, Draft, "{\"Version\":7}", Unsupported);
                Case(prefix + "unknown-reader", image, Window, History.Replace("history-v1", "history-v2"), "LBINSTALL_RECEIPT_READER_UNSUPPORTED");
                Case(prefix + "corrupt", image, Draft, "{", Unknown);
                if (args.Length > 2) Case(prefix + "product-window", image, Window, File.ReadAllText(args[2]), result);
                if (args.Length > 3) Case(prefix + "product-lines", image, Draft, File.ReadAllText(args[3]), result);
            }
            Case("bad-pace", joint, Draft, Paced.Replace("\"Count\":2","\"Count\":9"), Unknown);
            Case("bad-floor", joint, Draft, Spaced.Replace("2026-12-28T10:15:00Z","x"), Unknown);
            Case("malformed-v6", joint, Draft, "{\"Version\":6}", Unknown);
            Case("bad-card-old", first, Card, "{", Unknown);
            Case("legacy-lacks-v3", "5703512a6a89261848e79d31253c39dc9e2b2ba81f2ccc7b1f829e1ad5056491", Draft, One.Replace(":1", ":3"), Unsupported);
            Case("unverified-dll", new string('1',64), Draft, Bundle, Unsupported);
            Case("unverified-history", new string('1',64), Window, History, Unsupported);
            Case("nested-bundle", joint, Draft, Bundle.Replace(One,Bundle), Unknown);
            Case("missing-entries", joint, Draft, "{\"Version\":5}", Unknown);
            Case("empty-entries", joint, Draft, "{\"Version\":5,\"Lines\":[]}", Unknown);
            Case("unknown-entries", joint, Draft, Bundle.Replace(":3",":9"), Unknown);
            Case("mislabelled-bundle", joint, Draft, Bundle.Replace(":5",":2"), Unsupported);
            Console.WriteLine("PASS installer check + rollback preflight: " + count + " fixtures");
        }
    }
}
