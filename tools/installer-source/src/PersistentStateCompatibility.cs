using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;

namespace LilithSetup
{
    // Header/reader preflight only. This does not migrate data, load product code,
    // validate all row contents, or claim that a DLL backup is a data snapshot.
    internal static class PersistentStateCompatibility
    {
        const string Candidate = "caf0be7e84531a1922cf5eb5c300f57434fcbd37286cb1540c4001aab2c80325";
        const string BaseUnified = "6148f5f9139d998cd26ddb877ff12c1b760d3395dbe21d04bb150cfaa4855a3a";
        const string IdleCompat = "1e7011343ce0e601224ce3bd794b61197fce03aa5576d20ff88b331cfcd0a249";
        // v0.5.0-beta ed5e9ec7ef97c0c2875f2ff7783431f6f173f720b8de5565b37641e869d38f04:
        // same persisted B1/generated reader as reviewed v0.4.6 dc655013. Receipt keys unchanged.
        // v0.5.1-beta 3cc476c9cde5f5b8c7cdf108177eed84dcde7d670706842e8c57b0bc61c1170a:
        // daily-continuity defaults-on build; keeps the same B1 SQLite schema and
        // generated-expression container as the prior daily candidate and v0.5.0-beta.
        // Installer preserves all files and recognizes the reader.
        // v0.5.2-beta 5703512a6a89261848e79d31253c39dc9e2b2ba81f2ccc7b1f829e1ad5056491:
        // Mono-runtime port + readonly_tool_batch inspect-image delivery fix; same
        // persisted B1 SQLite schema, generated-expression container and Work/receipt
        // envelope as v0.5.1-beta. Installer preserves all files and recognizes the reader.
        // v0.5.1-mono rescue build 3e71a93de2dcea688fca6fbd8e0ba61067f8106d724f636ad167679a9d0fe5fa:
        // Mono port of v0.5.1-beta (same B1/generated/Work/receipt persistence as 3cc476c9/5703512a;
        // installed by the rescue path on the real machine before the v0.5.2-beta installer existed).
        // Listed so "rollback last" can restore it; target hashes are still validated separately.
        // v0.5.3-beta c07095aa keeps B1 application 1279406386, schema 2/3/4,
        // generated-public-v1 and the existing reflection transfer reader.
        const string CurrentReader = "c07095aa03d8450a130c8f26b693fee69bb4be976a14cb600e05557969c1a334";
        static bool KnownCurrentReader(string hash) { return hash==CurrentReader || hash=="3e71a93de2dcea688fca6fbd8e0ba61067f8106d724f636ad167679a9d0fe5fa" || hash==Candidate || hash==BaseUnified || hash==IdleCompat || hash=="f7c67ee6f305eda6758f546b6eac34d7a4a211095ead0d481fbd2342e32d4a30" || hash=="4b53c5366d77ed61b827d69380d04cdb729a1d93cdf98848d07e2cf61ca60e80" || hash=="89c86d1fb43132d0ed46037ae6d15b0906979d7b6a30353c3d1257203e997c9e" || hash=="9ce6835396b4fd97925cdbd0685399f4bcb6336977ca762137c2c4c80cbd697e" || hash=="83168a8fd166b87c56d0ebc3fa9a5cae0f045b2f07b5622e38cb180a3bc54dda" || hash=="afd03ea7b66f8ad3b5d2513467803e326c40253f3d742d7f681b2a6e74fd4ca7" || hash=="e4c865ca691559e8b9fe784c88cc7c491f825e32f8cf051b0496f027319152ff" || hash == "bfb40b65f2bfeb2963cb753967e6d6d8cb5fac864896103927c1994c321858e6" || hash == "ea9fe04b2fa22fbc903538d46790a624cfe634153874daa79495c28f7fe1e802" || hash == "61122db554cdc2f71ae52dabae49d4c9fb8bb09c5266e57583353681572bfaf5" || hash == "4de072f7e01f0e820f1ae6c7069963165bf969d4e99f21b8e9d8638e54bcf492" || hash == "2576304bf3d9fc5c1ed4db241a58b9b5b97d49efea69b4bce8266b1612a8a6a3" || hash == "ffe08b05eddca0ae3ef7c4be619b5974a472a7bf7990abff5e9b4a8d93bfc8df" || hash == "2a2a26e41bba3776384c710cfc68b6a4685133935912cb37bda17356c3f0f0b4" || hash == "310561f95e5b7fdb916e03db90157635214253fd148816d5db7e9b41b1a817ea" || hash == "1be326698ff78dfd8a3574f76c87aa81a5f025ac78a0b0a8851a518dec72f6c6" || hash == "29dc4d8ac8efc8337480ae409bb5ed66e39300decffb6c5e6e9be4ff221f8cdd" || hash == "9a5c6c8056dcdfafe807824dbb77dcd233a1291ad968e26b213070d406cff674" || hash == "7f44b518339f2449909092b3696deba67f34a0fc1bb2361b25328e541a52c090" || hash == "dc6550135e02fa5cc14106333d2ffac96220c3b5505754ec63db53ff48d19cef" || hash == "ed5e9ec7ef97c0c2875f2ff7783431f6f173f720b8de5565b37641e869d38f04" || hash == "3b1c5222d769e972e6c143d784c1f50abb4c20a1a1d602b8245088a402e49b51" || hash == "b3405429e44f3618c9b6270d226bb06e09675f98880e52376fd85165f0efe26d" || hash == "6281e9c50b6a7e17c64800b08a875a7ce206ea3af55d04e5f6fffd3af91fb13d" || hash == "3cc476c9cde5f5b8c7cdf108177eed84dcde7d670706842e8c57b0bc61c1170a" || hash == "5703512a6a89261848e79d31253c39dc9e2b2ba81f2ccc7b1f829e1ad5056491"; }
        const string PublicFix2 = "08cef63c6315d9564f59f8d97b510c4671e4eb5ed7e71ca3e21fde76f8755bd7";
        static FileAttributes? Attributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }
        static FileAttributes? SafeAttributes(string path)
        {
            for (string p=path;!String.IsNullOrEmpty(p);p=Path.GetDirectoryName(p))
            {
                var a=Attributes(p);
                SetupCore.Require(!a.HasValue || (a.Value&FileAttributes.ReparsePoint)==0,"LBINSTALL_DATA_STATE_UNKNOWN");
            }
            return Attributes(path);
        }
        static bool Exists(string path) { return SafeAttributes(path).HasValue; }
        static bool HasNewFiles(string path)
        {
            var a=SafeAttributes(path);if(!a.HasValue)return false;
            SetupCore.Require((a.Value&FileAttributes.Directory)!=0,"LBINSTALL_DATA_STATE_UNKNOWN");
            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        // Older writers can replace a journal or ledger while silently
        // discarding fields added in 0.5.3. Check these only on downgrade.
        // Never repair, rewrite or include private contents in diagnostics.
        static Dictionary<string,object> ReadState(string path)
        {
            var attributes = SafeAttributes(path);
            if (!attributes.HasValue) return null;
            SetupCore.Require((attributes.Value & FileAttributes.Directory) == 0, "LBINSTALL_DATA_STATE_UNKNOWN");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false,true), false))
            {
                SetupCore.Require(stream.Length > 0 && stream.Length <= 4194304, "LBINSTALL_DATA_STATE_UNKNOWN");
                return DataJson.Read(reader.ReadToEnd());
            }
        }
        static void CheckOlderWriter(string root)
        {
            const string unsupported = "LBINSTALL_NEW_DATA_TARGET_UNVERIFIED";
            var draft = ReadState(Path.Combine(root, "v4-self-draft-v1.json"));
            if (draft != null)
                SetupCore.Require(Object.Equals(DataJson.Get(draft, "Version"), 1)
                    && !draft.ContainsKey("WaitForPlayer") && !draft.ContainsKey("OriginRequest"), unsupported);

            var journal = ReadState(Path.Combine(root, "v4-b1-reflection-work.json"));
            var work = DataJson.Get(journal, "Work") == null ? null : DataJson.Map(journal, "Work", false);
            if (work != null)
            {
                var accepted = DataJson.Get(work, "Accepted") == null ? null : DataJson.Map(work, "Accepted", false);
                SetupCore.Require(!work.ContainsKey("EarlierPlayer") && !work.ContainsKey("LaterPlayer")
                    && (accepted == null || !accepted.ContainsKey("ForLater") && !accepted.ContainsKey("OnOccasion")), unsupported);
            }

            var ledger = ReadState(Path.Combine(root, @"encounters\ledger.json"));
            if (ledger == null) return;
            var versions = DataJson.Get(ledger, "DraftVersions") as object[];
            SetupCore.Require(versions != null, "LBINSTALL_DATA_STATE_UNKNOWN");
            foreach (var entry in versions)
            {
                var page = entry as Dictionary<string,object>;
                SetupCore.Require(page != null, "LBINSTALL_DATA_STATE_UNKNOWN");
                SetupCore.Require(!page.ContainsKey("Occasion") && !page.ContainsKey("ClipSha256")
                    && !page.ContainsKey("SharedAtUtc") && !page.ContainsKey("Work")
                    && !page.ContainsKey("StoredBy") && !page.ContainsKey("OpenedAtUtc"), unsupported);
            }
        }
        static int BigEndian(byte[] b,int at) { return (b[at]<<24)|(b[at+1]<<16)|(b[at+2]<<8)|b[at+3]; }
        internal static string Check(string root,string imageHash)
        {
            string work=ReflectionWorkCompatibility.Check(root,imageHash);
            try
            {
                root=SetupCore.SafePath(root,null);
                // A known reader keeps a parked transfer lock and recovers or pauses
                // on next launch. This installer does not delete the lock.
                bool known=KnownCurrentReader(imageHash);
                if (imageHash != CurrentReader) CheckOlderWriter(root);
                SetupCore.Require(known || !Exists(Path.Combine(root,".reflection-purpose-transfer.lock")),"LBINSTALL_DATA_TRANSFER_PENDING");
                bool generated=HasNewFiles(Path.Combine(root,@"sessions\generated-public-v1"));
                bool transfer=HasNewFiles(Path.Combine(root,"reflection-purpose-transfers-v1"));
                SetupCore.Require(KnownCurrentReader(imageHash) || !generated&&!transfer,"LBINSTALL_NEW_DATA_TARGET_UNVERIFIED");
                string database=Path.Combine(root,"v4-b1-continuity-v2.sqlite3");int version=0;
                var a=SafeAttributes(database);
                if(a.HasValue)
                {
                    SetupCore.Require((a.Value&FileAttributes.Directory)==0,"LBINSTALL_DATA_STATE_UNKNOWN");
                    // Leftover journals stay beside the database. A known reader lets
                    // SQLite recover them on next launch. This installer never
                    // checkpoints or deletes them. Unknown images still stop.
                    if(!known)
                        foreach(string suffix in new[]{"-journal","-wal","-shm"})
                            SetupCore.Require(!Exists(database+suffix),"LBINSTALL_DATA_STATE_UNKNOWN");
                    byte[] header=new byte[100];
                    using(var stream=new FileStream(database,FileMode.Open,FileAccess.Read,FileShare.Read))
                        SetupCore.Require(stream.Read(header,0,100)==100,"LBINSTALL_DATA_STATE_UNKNOWN");
                    SetupCore.Require(header.Take(16).SequenceEqual(Encoding.ASCII.GetBytes("SQLite format 3\0"))
                        &&BigEndian(header,68)==1279406386&&header[18]==1&&header[19]==1,"LBINSTALL_DATA_STATE_UNKNOWN");
                    version=BigEndian(header,60);
                    SetupCore.Require(version==2||version==3||version==4,"LBINSTALL_DATA_STATE_UNKNOWN");
                    // Bound to reviewed readers, not version strings or previous hashes.
                    SetupCore.Require(KnownCurrentReader(imageHash) || imageHash==PublicFix2&&version==2,"LBINSTALL_B1_TARGET_UNVERIFIED");
                }
                return work+"|b1="+version+"|generated="+generated+"|transfer="+transfer;
            }
            catch(SetupException error)
            {
                if (error.Message.StartsWith("LBSETUP_", StringComparison.Ordinal))
                    throw new SetupException("LBINSTALL_DATA_STATE_UNKNOWN");
                throw;
            }
            catch {throw new SetupException("LBINSTALL_DATA_STATE_UNKNOWN");}
        }
    }
}
