using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace LilithSetup
{
    public static class WizardPlanning
    {
        public static string Preview(WizardOptions options) { return Preview(options, null); }
        public static string Preview(WizardOptions options, Action<string> progress)
        { return Preview(options, progress, null); }
        internal static string Preview(WizardOptions options, Action<string> progress, Action<string,string> overview)
        {
            SetupCore.Require(options.Plugin || options.Loader || options.Runtime || options.VoicePack || options.Configure, "LBWIZ_SELECT_COMPONENT_FIRST");
            string root = SetupCore.SafePath(options.GameRoot, null); SetupCore.NoReparse(root);
            var manifest = InstallManifest.Load(options.PackageRoot); var host = HostCapabilities.Inspect(root, Path.Combine(options.PackageRoot, "payload/LilithBridge.dll"), manifest);
            SetupCore.Require(host.BasicHost, "LBINSTALL_SELECT_CORRECT_LILITH_HOST_FIRST");
            if (manifest.Runtime == "mono")
            {
                SetupCore.Require(host.Runtime != "Il2Cpp", "LBWIZ_IL2CPP_GAME_REQUIRES_V051");
                SetupCore.Require(!(options.Loader && !options.Plugin), "LBWIZ_MONO_LOADER_REQUIRES_PLUGIN");
            }
            Snapshot storySnapshot = new Snapshot{Exists=false,Digest="MISSING",Document=new Dictionary<string,object>()};
            var downloads = new List<Tuple<DownloadSpec, string, string>>();
            string offline = options.OfflineRoot ?? ""; bool runtimeReady = false, modelReady = false; string data = Path.Combine(root, "LilithBridgeData");
            if (File.Exists(Path.Combine(root, InstallManifest.Plugin)))
            {
                var context = SetupCore.Inspect(root); var snapshot = SetupCore.ReadSnapshot(context.ConfigPath); SetupCore.Require(snapshot.Digest == options.ExpectedConfigDigest, "LBSETUP_CONFIG_CHANGED_RECHECK"); data = context.DataRoot; storySnapshot = snapshot;
                if (options.Runtime || options.Model)
                {
                    var current = SetupCore.Locate(context, snapshot, "");
                    try { SetupCore.ValidateRuntimeFiles(current); runtimeReady = WizardProvisioning.IsKnownWorkerHash(SetupCore.FileHash(current.Worker)); } catch (SetupException) { }
                    try { new ModelValidator(Path.Combine(options.PackageRoot, "model-manifest.json")).Verify(current.Model, progress); modelReady = true; } catch (SetupException) { }
                }
            }
            else { string retained = InstallerCore.FindRetainedDataRoot(root); if (retained != null) { data = retained; storySnapshot = SetupCore.ReadSnapshot(Path.Combine(data, "config.json")); SetupCore.Require(storySnapshot.Digest == options.ExpectedConfigDigest, "LBSETUP_CONFIG_CHANGED_RECHECK"); } }
            ExistingVoiceStatus existingVoice = VoicePackProvisioning.InspectExisting(data, storySnapshot);
            VoicePackSource voiceSource = null;
            string voiceWarning = "";
            // An unfinished optional download next to Setup must not block an unrelated update.
            try { voiceSource = VoicePackProvisioning.TryLocate(options.PackageRoot, offline); }
            catch (Exception e)
            {
                if (options.VoicePack || !(e is SetupException || e is IOException || e is UnauthorizedAccessException)) throw;
                voiceWarning = "已跳过未选择的语音包。请在加装语音前确认分卷完整、可读。";
            }
            if (options.VoicePack)
            {
                SetupCore.Require(options.Configure, "LBWIZ_VOICE_REQUIRES_CONFIG_SELECTION");
                SetupCore.Require(existingVoice.Ready || voiceSource != null, "LBWIZ_VOICEPACK_NOT_FOUND");
            }
            SetupCore.Require(!options.Plugin || !options.DownloadPlugin || options.Update != null, "LBWIZ_CHECK_UPDATE_FIRST");
            if (options.Plugin && options.DownloadPlugin) downloads.Add(Tuple.Create(options.Update == null ? TrustedDownloads.PluginRelease : options.Update.Asset, options.CacheRoot, ""));
            if (manifest.Runtime != "mono" && options.Loader && host.State == "NeedsLoader") downloads.Add(Tuple.Create(TrustedDownloads.Loader, options.CacheRoot, "loader"));
            if (options.Runtime && !runtimeReady)
            {
                downloads.Add(Tuple.Create(TrustedDownloads.Python, options.CacheRoot, ""));
                foreach (var item in TrustedDownloads.Wheels(Path.Combine(options.PackageRoot, "optional-recall/wheels.lock.json"))) downloads.Add(Tuple.Create(item, Path.Combine(options.CacheRoot, "wheelhouse"), "wheelhouse"));
            }
            else if (options.VoicePack && !existingVoice.Ready)
            {
                downloads.Add(Tuple.Create(TrustedDownloads.Python, options.CacheRoot, ""));
            }
            if (options.Model && !modelReady) foreach (var item in TrustedDownloads.Model(Path.Combine(options.PackageRoot, "model-manifest.json"))) downloads.Add(Tuple.Create(item, Path.Combine(options.CacheRoot, "model"), "model"));
            long missing = 0; int cached = 0, archived = 0, absent = 0; string firstMissing = "";
            int checkAt = 0;
            foreach (var item in downloads)
            {
                if (progress != null) progress("正在核对已下载文件 " + (++checkAt) + "/" + downloads.Count + "：" + item.Item1.Name + "（读取本地文件并校验SHA256）");
                if (TrustedDownloads.FindResource(item.Item1, item.Item2, offline, options.PackageRoot, item.Item3) != null) cached++;
                else if (OfflineResourceArchive.CanSupply(item.Item1, options.PackageRoot, offline, item.Item3)) archived++;
                else { missing += item.Item1.Bytes; if (++absent == 1) firstMissing = item.Item1.Name; }
            }
            if (!options.Network && absent != 0)
                throw new SetupException("LBWIZ_OFFLINE_MISSING:" + absent + ":" + firstMissing);
            string space = CheckSpace(options, root, data, options.Runtime && !runtimeReady, options.Model && !modelReady,
                options.VoicePack && !existingVoice.Ready ? voiceSource : null, downloads, drive => new DriveInfo(drive).AvailableFreeSpace);
            string state;
            if (manifest.Runtime == "mono" && host.Runtime == "Mono")
            {
                if (host.CanInstall && host.LoaderState == "NeedsSwitch") state = "Mono 运行时检查通过；将备份旧 BepInEx 6 IL2CPP 加载器与旧插件，并安装 BepInEx 5 Mono 加载器（其他模组/配置/数据保留）";
                else if (host.CanInstall && (host.LoaderState == "NeedsInstall" || host.LoaderState == "NeedsRepair")) state = "Mono 运行时检查通过；将安装/补全 BepInEx 5 Mono 加载器（其他模组/配置/数据保留）";
                else if (host.CanInstall && host.LoaderState == "NeedsPlugin") state = "Mono 运行时检查通过；加载器已就绪，将更新插件";
                else if (host.CanInstall) state = "Mono 运行时与加载器检查通过";
                else state = "Mono 游戏运行条件需核对：" + host.State;
            }
            else state = host.CanInstall ? "游戏接口检查通过" : host.State == "PendingFirstRun" || host.State == "PendingRegeneration" ? "需主动启动所选游戏完成接口生成，正常退出后重新检查再安装" : host.State == "InteropGenerationDisabled" ? "接口缓存缺失或过期，且自动生成已关闭；请启用生成后完成初始化再检查" : host.State == "NeedsInteropConfiguration" ? "接口生成路径或设置需核对，当前不能安装" : host.State == "NeedsLoader" ? "将按勾选准备缺少的游戏加载器" : "游戏运行条件需核对：" + host.State;
            string origin = options.DownloadPlugin ? (options.Update == null ? "官方已核验发行" : options.Update.Tag + " / " + options.Update.Asset.Name) : "安装包内已核验版本";
            string voiceLine = options.VoicePack
                ? (voiceSource != null ? "语音包：已识别 " + voiceSource.DisplayName + "，将一键部署 TTS 语音与 F8 语音输入。" : "语音包：已有本地 TTS/STT 环境就绪，将同步最新脚本并启用。")
                : (voiceSource != null ? "语音包：同目录已检测到 " + voiceSource.DisplayName + "（可在更多选项里勾选本地语音）。" : (existingVoice.Ready ? "语音包：已有本地语音环境，保持现有设置（脚本自动同步）。" : "语音包：未勾选（把分卷或整合语音包放在同目录即可自动识别安装）。"));
            if (voiceWarning.Length != 0) voiceLine = voiceWarning;
            if (overview != null)
            {
                string size = missing == 0 ? "无需额外下载" : "预计下载 " + (missing / 1048576.0).ToString("F1") + " MiB";
                string note = !host.CanInstall || host.LoaderState == "NeedsSwitch" ? state : "";
                if (voiceWarning.Length != 0) note += voiceWarning;
                if (host.Warnings.Count > 0) note += " 发现 " + host.Warnings.Count + " 项兼容性提醒，请查看明细。";
                if (options.DownloadPlugin && options.Plugin && options.Update != null) note = "已选择在线版本 " + options.Update.Tag + "。" + note;
                overview(size + (options.Network ? "" : " · 离线") + "\r\n建议预留 " + space, note);
            }
            if (host.Warnings.Count > 0) state += "\r\n" + String.Join("\r\n",host.Warnings);
            return state + "。" + ExistingDataRoot.Review(root).Summary + "\r\n" + (options.KeepService ? "保留原服务与登录；" + LoginGuidance.InGame : "仅保存明确填写的API字段，原OpenAI/ChatGPT选择不变。") + "\r\n" + StorySetup.Plan(storySnapshot, options, data) + "\r\n" + voiceLine + "\r\n插件来源：" + origin + "。目标：" + root + "\r\n预计新增联网下载 " + (missing / 1048576.0).ToString("F1") + " MiB；已核验缓存 " + cached + " 项；本地资源包待自动解压 " + archived + " 项。建议可用空间 " + space + "。";
        }

        // Resolve only the target volumes. ManagedRuntimeBase and PrivateBase create directories.
        internal static string CheckSpace(WizardOptions options, string game, string data, bool newRuntime, bool newModel,
            VoicePackSource voice, IEnumerable<Tuple<DownloadSpec,string,string>> downloads, Func<string,long> available)
        {
            const long MiB = 1048576L, GiB = 1024L * MiB;
            string runtime = String.IsNullOrEmpty(options.RuntimeStorageRoot)
                ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : options.RuntimeStorageRoot;
            var totals = new SortedDictionary<string,long>(StringComparer.OrdinalIgnoreCase);
            Action<string,long> reserve = (path,bytes) => {
                if (bytes <= 0) return;
                string drive = Path.GetPathRoot(SetupCore.SafePath(path, null)).ToUpperInvariant();
                long current; totals.TryGetValue(drive, out current);
                totals[drive] = checked(current + bytes);
            };
            if (options.Plugin || options.Loader) reserve(game, 256 * MiB);
            reserve(data, options.Plugin ? 64 * MiB : 8 * MiB);
            reserve(options.CacheRoot, options.DownloadPlugin && options.Plugin ? 128 * MiB : 4 * MiB);

            // Wheels are copied into the verified cache even when the input comes from an offline pack.
            long wheelBytes = 0;
            foreach (var item in downloads)
            {
                if (item.Item3 == "wheelhouse") wheelBytes += item.Item1.Bytes;
                string target = Path.Combine(item.Item2, item.Item1.Name);
                if (!File.Exists(target) || new FileInfo(target).Length != item.Item1.Bytes)
                    reserve(item.Item2, item.Item1.Bytes);
            }
            if (newRuntime) reserve(runtime, Math.Max(GiB, 8 * GiB - wheelBytes));
            if (newModel) reserve(newRuntime ? runtime : data, 100 * MiB);
            if (voice != null)
            {
                // Voice models go to the data root, wheels to the cache and the venv to user-local storage.
                reserve(runtime, GiB);
                foreach (var entry in voice.Entries)
                {
                    bool wheel = entry.RelativePath.StartsWith("voice-wheelhouse/", StringComparison.Ordinal);
                    string directory = wheel ? options.CacheRoot : data;
                    string target = Path.Combine(directory, entry.RelativePath);
                    // A size match is only an estimate. The installer still verifies every SHA-256.
                    if (!File.Exists(target) || new FileInfo(target).Length != entry.Bytes)
                        reserve(directory, entry.Bytes);
                }
            }

            var summary = new List<string>();
            foreach (var volume in totals)
            {
                long free = available(volume.Key), required = volume.Value;
                string letter = volume.Key.Substring(0, 1);
                if (free < required)
                    throw new SetupException(String.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "LBWIZ_SPACE:{0}:{1}:{2}:{3}", letter, (required-free+MiB-1)/MiB, (required+MiB-1)/MiB, free/MiB));
                summary.Add(letter + "盘 " + (required < GiB ? ((required+MiB-1)/MiB) + " MiB"
                    : (Math.Ceiling(required * 10.0 / GiB) / 10.0).ToString("0.#") + " GiB"));
            }
            return String.Join("，", summary);
        }
    }
}
