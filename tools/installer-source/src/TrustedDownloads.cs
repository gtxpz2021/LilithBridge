using System;
using System.IO;
using System.Net;
using System.Linq;
using System.Threading;
using System.Collections.Generic;

namespace LilithSetup
{
    public sealed class DownloadSpec
    {
        public readonly string Name, Url, Hash; public readonly long Bytes; internal readonly string[] Hosts;
        internal DownloadSpec(string name, string url, long bytes, string hash, params string[] hosts)
        { Name = name; Url = url; Bytes = bytes; Hash = InstallManifest.Digest(hash); Hosts = hosts; }
    }
    public static class TrustedDownloads
    {
        public static readonly DownloadSpec PluginRelease = new DownloadSpec("LilithBridge-installer-20261029-r5.zip", "https://github.com/gtxpz2021/LilithBridge/releases/download/preview-20261029-r2/LilithBridge-installer-20261029-r5.zip", 1577555, "dfe9cd914a77607d96c3d7184e09bf7126750d82d0c44cd6fdd17b26ed33611a", "github.com", "release-assets.githubusercontent.com");
        public static readonly DownloadSpec Python = new DownloadSpec("python.3.12.10.nupkg", "https://api.nuget.org/v3-flatcontainer/python/3.12.10/python.3.12.10.nupkg", 14515433L, "0eb85c2dfccccf1b17352de4c397f69194035b7d37149eacc16f1147d93de3b8", "api.nuget.org", "globalcdn.nuget.org");
        public static readonly DownloadSpec Loader = new DownloadSpec("BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.769+32fb12f.zip", "https://builds.bepinex.dev/projects/bepinex_be/769/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.769%2B32fb12f.zip", 34325441L, "12f70b8d7489c0931de5dada591b0e2eb6dc9d16a17161fe15f4144912f8924f", "builds.bepinex.dev");
        public const string WheelManifestHash = "17f66187aae50df1e0613305b0f1d8f42b2665ea499d8f1952483ca85d566891";
        public static void UsePlatformTls() { ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault; }
        public static bool IsInstallerArchive(string name)
        { return name != null && System.Text.RegularExpressions.Regex.IsMatch(name, "^LilithBridge-(?:unified-)?installer-(?!source(?:-|\\.))(?!changes(?:-|\\.))(?!evidence(?:-|\\.))[A-Za-z0-9._-]+\\.zip$"); }
        public const string MirrorPypiPrefix = "https://mirrors.tuna.tsinghua.edu.cn/pypi/web";
        public const string MirrorTorchPrefix = "https://mirrors.sjtug.sjtu.edu.cn/pytorch-wheels/";
        public const string ModelScopePrefix = "https://modelscope.cn/models/BAAI/bge-small-zh-v1.5/resolve/8399f11f8da998fe932df2684586c92024219d05/";
        internal static readonly string[] MirrorPypiHosts = new[] { "mirrors.tuna.tsinghua.edu.cn" };
        internal static readonly string[] MirrorTorchHosts = new[] { "mirrors.sjtug.sjtu.edu.cn", "ftp.sjtu.edu.cn", "s3.jcloud.sjtu.edu.cn" };
        internal static readonly string[] ModelScopeHosts = new[] { "modelscope.cn", "cdn-lfs-cn-1.modelscope.cn" };
        internal static readonly string[] HfHosts = new[] { "huggingface.co", "cdn-lfs.huggingface.co", "cdn-lfs-us-1.hf.co", "cas-bridge.xethub.hf.co", "us.aws.cdn.hf.co" };
        public static string LauncherDirectory = "";
        public static string DefaultCache { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"LilithBridge\InstallerCache\v1"); } }
        public static List<DownloadSpec> Wheels(string manifest)
        {
            SetupCore.NoReparse(manifest); SetupCore.Require(SetupCore.FileHash(manifest) == WheelManifestHash, "LBWIZ_WHEEL_LOCK_CHANGED");
            var list = new List<DownloadSpec>(); var rows = (object[])DataJson.Read(File.ReadAllText(manifest))["wheels"];
            SetupCore.Require(rows.Length == 34, "LBWIZ_WHEEL_LOCK_CHANGED");
            foreach (Dictionary<string, object> row in rows)
            {
                string name = (string)row["filename"]; SetupCore.Require(Path.GetFileName(name) == name && name.EndsWith(".whl", StringComparison.Ordinal), "LBWIZ_UNSAFE_DOWNLOAD_NAME");
                var item = new DownloadSpec(name, (string)row["url"], Convert.ToInt64(row["size_bytes"]), (string)row["sha256"], "files.pythonhosted.org", "download.pytorch.org", "download-r2.pytorch.org"); ValidateUri(new Uri(item.Url), item); list.Add(item);
            }
            return list;
        }
        public static List<DownloadSpec> Model(string manifest)
        {
            SetupCore.Require(SetupCore.FileHash(manifest) == SetupCore.ManifestHash, "LBSETUP_TRUSTED_MANIFEST_HASH_MISMATCH");
            var result = new List<DownloadSpec>();
            foreach (Dictionary<string, object> row in (object[])DataJson.Read(File.ReadAllText(manifest))["files"])
            {
                string file = (string)row["file"];
                // Model files use their immutable revision, never a URL supplied by the user.
                string url = "https://huggingface.co/BAAI/bge-small-zh-v1.5/resolve/" + SetupCore.ModelRevision + "/" + String.Join("/", file.Split('/').Select(Uri.EscapeDataString));
                result.Add(new DownloadSpec(file.Replace('/', '_'), url, Convert.ToInt64(row["bytes"]), (string)row["sha256"], HfHosts));
            }
            return result;
        }
        internal static void ValidateUri(Uri uri, DownloadSpec item)
        {
            SetupCore.Require(uri.IsAbsoluteUri && uri.Scheme == "https" && String.IsNullOrEmpty(uri.UserInfo) &&
                String.IsNullOrEmpty(uri.Fragment) && item.Hosts.Contains(uri.DnsSafeHost, StringComparer.OrdinalIgnoreCase),
                "LBWIZ_DOWNLOAD_SOURCE_REFUSED");
            // SJTUG now redirects this pinned CPU wheel via the same HTTPS path
            // on ftp.sjtu.edu.cn before the existing jcloud object store.
            if (uri.DnsSafeHost.Equals("ftp.sjtu.edu.cn", StringComparison.OrdinalIgnoreCase))
                SetupCore.Require(uri.IsDefaultPort && String.IsNullOrEmpty(uri.Query) &&
                    item.Hash == "2be20b2c05a0cce10430cc25f32b689259640d273232b2de357c35729132256d" &&
                    item.Url == MirrorTorchPrefix + "cpu/" + Uri.EscapeDataString(item.Name) &&
                    uri.AbsolutePath == new Uri(item.Url).AbsolutePath, "LBWIZ_DOWNLOAD_SOURCE_REFUSED");
        }
        public static bool Matches(string path, DownloadSpec item)
        { SetupCore.NoReparse(path); return File.Exists(path) && new FileInfo(path).Length == item.Bytes && SetupCore.FileHash(path) == item.Hash; }
        public static string Find(DownloadSpec item, IEnumerable<string> caches)
        {
            foreach (string cache in caches.Where(x => !String.IsNullOrWhiteSpace(x)))
            {
                string path = SetupCore.SafePath(item.Name, cache); SetupCore.NoReparse(path);
                if (File.Exists(path) && Matches(path, item)) return path;
            }
            return null;
        }
        public static IEnumerable<string> ResourceCacheRoots(string cache, string offline, string package, string kind)
        {
            var roots = new List<string>();
            foreach (string root in new[] { offline, String.IsNullOrWhiteSpace(LauncherDirectory) ? "" : Path.Combine(LauncherDirectory, "offline-cache"), LauncherDirectory, String.IsNullOrWhiteSpace(package) ? "" : Path.Combine(package, "offline-cache") })
            {
                if (String.IsNullOrWhiteSpace(root)) continue;
                if (!String.IsNullOrEmpty(kind)) roots.Add(Path.Combine(root, kind));
                roots.Add(root);
            }
            if (!String.IsNullOrWhiteSpace(cache)) roots.Add(cache);
            return roots.Distinct(StringComparer.OrdinalIgnoreCase);
        }
        public static string FindResource(DownloadSpec item, string cache, string offline, string package, string kind)
        {
            // Never select a mismatched supplied file; leave it untouched and try
            // the next exact locked copy. The pip helper receives only staged selections.
            return Find(item, ResourceCacheRoots(cache, offline, package, kind))
                ?? CompletedPart(item, cache, true, CancellationToken.None);
        }
        // A cancelled transfer may already contain every byte. Preview must not
        // rename files or interfere with an active writer. Only the installer
        // cache owns .part files; never promote one from a supplied directory.
        static string CompletedPart(DownloadSpec item, string cache, bool preview, CancellationToken cancel)
        {
            if (String.IsNullOrWhiteSpace(cache)) return null;
            string destination = SetupCore.SafePath(item.Name, cache), part = destination + ".part";
            try { if (!Matches(part, item)) return null; }
            catch (IOException) { if (preview) return null; throw; }
            if (preview) return part;
            cancel.ThrowIfCancellationRequested();
            SetupCore.NoReparse(destination);
            if (File.Exists(destination))
            {
                if (Matches(destination, item)) return destination;
                File.Move(destination, destination + ".invalid-" + Guid.NewGuid().ToString("N"));
            }
            File.Move(part, destination);
            return destination;
        }
        public static string Acquire(DownloadSpec item, string cache, string offline, bool allowNetwork, Action<string, long, long> progress, CancellationToken cancel, string package, string kind)
        { return AcquireResource(item, cache, offline, allowNetwork, progress, cancel, package, kind, new Batch()); }
        internal static string AcquireResource(DownloadSpec item, string cache, string offline, bool allowNetwork, Action<string, long, long> progress, CancellationToken cancel, string package, string kind, Batch batch)
        {
            cancel.ThrowIfCancellationRequested();
            if (progress != null) progress(item.Name + " @ 校验本地缓存SHA256", 0, item.Bytes);
            string existing = Find(item, ResourceCacheRoots(cache, offline, package, kind))
                ?? CompletedPart(item, cache, false, cancel);
            if (existing != null) { if (progress != null) progress(item.Name + " @ 已核本地缓存", item.Bytes, item.Bytes); return existing; }
            string unpacked = OfflineResourceArchive.TryExtract(item, cache, offline, package, kind, progress, cancel);
            if (unpacked != null) return unpacked;
            return Acquire(item, cache, String.IsNullOrEmpty(offline) || String.IsNullOrEmpty(kind) ? offline : Path.Combine(offline, kind), allowNetwork, progress, cancel, batch);
        }
        // Mirror transport only: the locked artifact, byte count and SHA-256 never change.
        internal static IEnumerable<DownloadSpec> Sources(DownloadSpec item)
        {
            var uri = new Uri(item.Url);
            if (uri.Host == "files.pythonhosted.org" && uri.AbsolutePath.StartsWith("/packages/", StringComparison.Ordinal))
                yield return new DownloadSpec(item.Name, MirrorPypiPrefix + uri.AbsolutePath, item.Bytes, item.Hash, MirrorPypiHosts);
            else if ((uri.Host == "download.pytorch.org" || uri.Host == "download-r2.pytorch.org") && uri.AbsolutePath.StartsWith("/whl/", StringComparison.Ordinal))
                yield return new DownloadSpec(item.Name, MirrorTorchPrefix + uri.AbsolutePath.Substring(5), item.Bytes, item.Hash, MirrorTorchHosts);
            else if (uri.Host == "huggingface.co" && String.IsNullOrEmpty(uri.Query) && uri.AbsolutePath.StartsWith("/BAAI/bge-small-zh-v1.5/resolve/" + SetupCore.ModelRevision + "/", StringComparison.Ordinal))
                yield return new DownloadSpec(item.Name, ModelScopePrefix + uri.AbsolutePath.Substring(("/BAAI/bge-small-zh-v1.5/resolve/" + SetupCore.ModelRevision + "/").Length), item.Bytes, item.Hash, ModelScopeHosts);
            yield return item;
        }
        public static string Acquire(DownloadSpec item, string cache, string offline, bool allowNetwork, Action<string, long, long> progress, CancellationToken cancel)
        {
            return Acquire(item, cache, offline, allowNetwork, progress, cancel, new Batch());
        }

        // Scoped to one wheelhouse or model installation. Only a transport failure
        // followed by an official success counts. A missing file is not a dead host.
        internal sealed class Batch
        {
            readonly Dictionary<string, int> failures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            internal string Fetch(DownloadSpec item, Func<DownloadSpec, int, string> fetch,
                Action<string, long, long> progress, CancellationToken cancel)
            {
                var sources = Sources(item).ToArray();
                string mirror = new Uri(sources[0].Url).Host;
                int count;
                failures.TryGetValue(mirror, out count);
                bool reversed = sources.Length == 2 && count >= 2;
                if (reversed) Array.Reverse(sources);
                bool unavailable = false;
                var attempts = new List<DownloadSpec>(sources);
                for (int i = 0; i < attempts.Count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var source = attempts[i];
                    string host = new Uri(source.Url).Host;
                    bool retry = i >= sources.Length;
                    string reason;
                    try
                    {
                        // Give each source a short first chance before using its one
                        // full retry. Transfers keep the full read timeout throughout.
                        string path = fetch(source, retry || sources.Length == 1 ? 45000 : 12000);
                        if (sources.Length == 2)
                        {
                            if (host == mirror || (!reversed && !unavailable)) failures.Remove(mirror);
                            else failures[mirror] = count >= 5 ? 1 : count + 1; // probe again after four files
                        }
                        return path;
                    }
                    catch (WebException error)
                    {
                        bool transient = Retryable(error);
                        if (error.Response != null) error.Response.Close();
                        cancel.ThrowIfCancellationRequested();
                        if (transient && !retry) attempts.Add(source);
                        if (i + 1 >= attempts.Count) throw;
                        if (host == mirror) unavailable = transient || error.Status == WebExceptionStatus.NameResolutionFailure;
                        reason = error.Status == WebExceptionStatus.Timeout ? "连接超时" :
                            error.Status == WebExceptionStatus.ReceiveFailure ? "传输中断，保留断点" : "连接或请求失败";
                    }
                    catch (SetupException error)
                    {
                        bool badPrefix = error.Message == "LBWIZ_DOWNLOAD_BAD_PREFIX";
                        if (badPrefix && !retry) attempts.Add(source);
                        if (i + 1 >= attempts.Count || !(error.Message.StartsWith("LBWIZ_DOWNLOAD_", StringComparison.Ordinal)
                            || error.Message == "LBWIZ_TOO_MANY_REDIRECTS" || error.Message == "LBWIZ_REDIRECT_MISSING")) throw;
                        reason = badPrefix ? "续传校验失败，从头下载" : "未通过下载校验";
                    }
                    string next = new Uri(attempts[i + 1].Url).Host;
                    if (progress != null) progress(item.Name + " @ " + host + " " + reason +
                        (next == host ? "，正在重试" : "，切换至 " + next), 0, item.Bytes);
                }
                throw new SetupException("LBWIZ_DOWNLOAD_FAILED");
            }
        }

        static string Acquire(DownloadSpec item, string cache, string offline, bool allowNetwork,
            Action<string, long, long> progress, CancellationToken cancel, Batch batch)
        {
            cancel.ThrowIfCancellationRequested(); cache = SetupCore.SafePath(cache, null); SetupCore.NoReparse(cache);
            string existing = Find(item, new[] { offline, cache })
                ?? CompletedPart(item, cache, false, cancel);
            if (existing != null) { if (progress != null) progress(item.Name, item.Bytes, item.Bytes); return existing; }
            SetupCore.Require(allowNetwork, "LBWIZ_OFFLINE_FILE_MISSING:" + item.Name);
            UsePlatformTls();
            return batch.Fetch(item, (source, timeout) => AcquireSource(source, cache, progress, cancel, timeout), progress, cancel);
        }
        static bool Retryable(WebException error)
        {
            var response = error.Response as HttpWebResponse;
            if (response != null) return response.StatusCode == HttpStatusCode.RequestTimeout || response.StatusCode == HttpStatusCode.BadGateway || response.StatusCode == HttpStatusCode.ServiceUnavailable || response.StatusCode == HttpStatusCode.GatewayTimeout;
            return error.Status == WebExceptionStatus.Timeout || error.Status == WebExceptionStatus.ConnectFailure || error.Status == WebExceptionStatus.ConnectionClosed || error.Status == WebExceptionStatus.ReceiveFailure || error.Status == WebExceptionStatus.SendFailure;
        }
        static HttpWebResponse OpenResponse(HttpWebRequest request, bool ranged)
        {
            try { return (HttpWebResponse)request.GetResponse(); }
            catch (WebException error)
            {
                var response = error.Response as HttpWebResponse;
                if (!ranged || response == null || response.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable) throw;
                return response;
            }
        }
        static string AcquireSource(DownloadSpec item, string cache, Action<string, long, long> progress, CancellationToken cancel, int timeout)
        {
            Directory.CreateDirectory(cache); string destination = Path.Combine(cache, item.Name), part = destination + ".part";
            SetupCore.NoReparse(part); SetupCore.NoReparse(destination);
            if (File.Exists(destination))
            {
                if (Matches(destination, item)) return destination;
                File.Move(destination, destination + ".invalid-" + Guid.NewGuid().ToString("N"));
            }
            if (File.Exists(part) && new FileInfo(part).Length >= item.Bytes)
            {
                if (Matches(part, item)) { File.Move(part, destination); return destination; }
                File.Move(part, part + ".invalid-" + Guid.NewGuid().ToString("N"));
            }
            long resume = File.Exists(part) ? new FileInfo(part).Length : 0; Uri uri = new Uri(item.Url);
            int redirects = 0;
            while (redirects <= 8)
            {
                cancel.ThrowIfCancellationRequested(); ValidateUri(uri, item);
                if (progress != null) progress(item.Name + " @ " + uri.Host, resume, item.Bytes);
                var request = (HttpWebRequest)WebRequest.Create(uri); request.AllowAutoRedirect = false; request.Timeout = timeout; request.ReadWriteTimeout = 45000; request.UserAgent = "LilithBridge-Installer/0.2"; request.UseDefaultCredentials = false;
                if (resume > 0) request.AddRange(resume);
                // Framework/OS defaults validate certificates. No validation callback or protocol weakening.
                using (cancel.Register(request.Abort))
                using (var response = OpenResponse(request, resume > 0))
                {
                    int code = (int)response.StatusCode;
                    if (code == 416 && resume > 0)
                    {
                        // Retry this URL once without Range. Keep the old prefix
                        // until the full response passes the status/size checks.
                        cancel.ThrowIfCancellationRequested();
                        resume = 0;
                        if (progress != null) progress(item.Name + " @ " + uri.Host + " 不接受断点，尝试完整下载", 0, item.Bytes);
                        continue;
                    }
                    if (code >= 300 && code < 400)
                    {
                        string location = response.Headers["Location"];
                        Uri redirected;
                        if (String.IsNullOrEmpty(location) || !Uri.TryCreate(uri, location, out redirected))
                            throw new SetupException("LBWIZ_REDIRECT_MISSING");
                        redirects++; uri = redirected; continue;
                    }
                    bool partial = code == 206 && resume > 0;
                    if (partial) SetupCore.Require(response.Headers["Content-Range"] == "bytes " + resume + "-" + (item.Bytes - 1) + "/" + item.Bytes, "LBWIZ_DOWNLOAD_RANGE_MISMATCH");
                    long start = partial ? resume : 0;
                    SetupCore.Require((code == 200 || partial) && (response.ContentLength < 0 || response.ContentLength == item.Bytes - start), "LBWIZ_DOWNLOAD_SIZE_MISMATCH");
                    using (var input = response.GetResponseStream())
                    using (var output = new FileStream(part, partial ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        CopyResponse(input, output, start, item, uri.Host, progress, cancel);
                        output.Flush(true);
                    }
                    cancel.ThrowIfCancellationRequested();
                    if (!Matches(part, item))
                    {
                        File.Move(part, part + ".invalid-" + Guid.NewGuid().ToString("N"));
                        // An old or truncated prefix can invalidate a perfectly good
                        // range from a different source. Retry this source from zero.
                        if (partial) throw new SetupException("LBWIZ_DOWNLOAD_BAD_PREFIX");
                        throw new SetupException("LBWIZ_DOWNLOAD_INTEGRITY_FAILED");
                    }
                    SetupCore.Require(!File.Exists(destination), "LBWIZ_CACHE_CHANGED_RETRY"); File.Move(part, destination); return destination;
                }
            }
            throw new SetupException("LBWIZ_TOO_MANY_REDIRECTS");
        }

        internal static void CopyResponse(Stream input, Stream output, long total, DownloadSpec item, string host,
            Action<string, long, long> progress, CancellationToken cancel)
        {
            byte[] buffer = new byte[131072];
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                int count;
                try { count = input.Read(buffer, 0, buffer.Length); }
                catch (IOException error)
                {
                    cancel.ThrowIfCancellationRequested();
                    throw new WebException("LBWIZ_DOWNLOAD_INTERRUPTED", error, WebExceptionStatus.ReceiveFailure, null);
                }
                if (count == 0) break;
                cancel.ThrowIfCancellationRequested();
                total += count;
                SetupCore.Require(total <= item.Bytes, "LBWIZ_DOWNLOAD_SIZE_EXCEEDED");
                // A disk failure must propagate, never masquerade as a network retry.
                output.Write(buffer, 0, count);
                if (progress != null) progress(item.Name + " @ " + host, total, item.Bytes);
            }
            if (total < item.Bytes) throw new WebException("LBWIZ_DOWNLOAD_INTERRUPTED", WebExceptionStatus.ReceiveFailure);
        }
    }
}
