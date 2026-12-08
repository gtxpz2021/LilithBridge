using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LilithSetup
{
    // Deploys the airlocked out-of-process micro-stage runtime (net48 LilithStageHost.exe + WebView2 DLLs)
    // into <DataRoot>\stage-runtime with strict manifest SHA-256 verification and atomic replacement.
    public static class StageRuntimeProvisioning
    {
        public const string RelativePayloadDir = @"payload\stage-runtime";
        public const string ManifestFileName = "stage-runtime-manifest.json";

        private static readonly HashSet<string> AllowedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "LilithStageHost.exe",
            "LilithStageHost.exe.config",
            "Microsoft.Web.WebView2.Core.dll",
            "Microsoft.Web.WebView2.WinForms.dll",
            "WebView2Loader.dll"
        };

        public static bool Deploy(string packageRoot, string dataRoot)
        {
            string sourceDir = WizardProvisioning.PathIn(packageRoot, RelativePayloadDir);
            string manifestPath = WizardProvisioning.PathIn(sourceDir, ManifestFileName);
            if (!File.Exists(manifestPath))
                return false;

            SetupCore.NoReparse(manifestPath);
            SetupCore.Require(new FileInfo(manifestPath).Length <= 65536, "LBWIZ_STAGE_MANIFEST_TOO_LARGE");
            string manifestText = File.ReadAllText(manifestPath, new UTF8Encoding(false, true));
            Dictionary<string, object> doc = DataJson.Read(manifestText);
            SetupCore.Require(Convert.ToInt32(doc["schema"]) == 1, "LBWIZ_STAGE_MANIFEST_INVALID");

            object[] rows = doc["files"] as object[];
            SetupCore.Require(rows != null && rows.Length > 0 && rows.Length <= 8, "LBWIZ_STAGE_MANIFEST_INVALID");

            string targetDir = WizardProvisioning.PathIn(dataRoot, "stage-runtime");
            Directory.CreateDirectory(targetDir);
            SetupCore.NoReparse(targetDir);

            foreach (object item in rows)
            {
                Dictionary<string, object> row = item as Dictionary<string, object>;
                SetupCore.Require(row != null, "LBWIZ_STAGE_MANIFEST_INVALID");
                string name = DataJson.String(row, "name", "");
                string expectedHash = InstallManifest.Digest(DataJson.String(row, "sha256", ""));
                SetupCore.Require(AllowedFiles.Contains(name), "LBWIZ_STAGE_UNEXPECTED_FILE");

                string srcPath = WizardProvisioning.PathIn(sourceDir, name);
                SetupCore.Require(File.Exists(srcPath), "LBWIZ_STAGE_FILE_MISSING");
                SetupCore.Require(SetupCore.FileHash(srcPath) == expectedHash, "LBWIZ_STAGE_FILE_HASH_MISMATCH");

                string dstPath = WizardProvisioning.PathIn(targetDir, name);
                if (File.Exists(dstPath) && SetupCore.FileHash(dstPath) == expectedHash)
                    continue;

                string tempPath = dstPath + ".part";
                SetupCore.NoReparse(tempPath);
                using (var input = File.OpenRead(srcPath))
                using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                SetupCore.Require(SetupCore.FileHash(tempPath) == expectedHash, "LBWIZ_STAGE_COPY_VERIFY_FAILED");
                if (File.Exists(dstPath)) File.Replace(tempPath, dstPath, null);
                else File.Move(tempPath, dstPath);
                SetupCore.Require(SetupCore.FileHash(dstPath) == expectedHash, "LBWIZ_STAGE_COPY_VERIFY_FAILED");
            }
            return true;
        }
    }
}
