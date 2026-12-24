using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;

namespace LilithBridge;

internal enum ChatAttachmentKind
{
    Image,
    TextFile,
    Manuscript,
    Delivered
}

internal enum DropHandlingKind
{
    PassToNativeStash,
    AttachToChat,
    RejectInChat
}

internal sealed class PendingChatAttachment
{
    public ChatAttachmentKind Kind { get; init; }
    internal DeliveryReference? Delivery { get; init; }
    internal ManuscriptReference? PageReference { get; init; }
    internal int PageRevision { get; init; }
    internal bool WholePage { get; init; }
    public string DisplayName { get; init; } = "";
    public string FilePath { get; init; } = "";
    public long ByteSize { get; init; }
    public string TextContent { get; init; } = "";
    public VisionImage? Image { get; init; }

    public string SummaryLabel
    {
        get
        {
            if (Kind == ChatAttachmentKind.Delivered) return "[指向] " + DisplayName;
            if (Kind == ChatAttachmentKind.Manuscript)
                return (WholePage ? "[整篇] " : "[选段] ") + DisplayName + " · 第 " + PageRevision + " 版";
            if (Kind == ChatAttachmentKind.Image)
            {
                string dims = Image is { Width: > 0, Height: > 0 } ? $" {Image.Width}×{Image.Height}" : "";
                return $"[图] {DisplayName}{dims}";
            }
            string size = ByteSize >= 1024 ? $"{ByteSize / 1024.0:F1}KB" : $"{ByteSize}B";
            return $"[文] {DisplayName} ({size})";
        }
    }
}

/// <summary>
/// Loads small text/code files and images from local paths, Windows clipboard
/// (CF_DIB / PNG / CF_HDROP), or a non-blocking Win32 file picker so the player
/// can toss third-object materials straight into the ordinary chat box.
/// </summary>
internal static class ChatAttachmentLoader
{
    // Long text is kept whole; this is only an explicit upper bound to avoid
    // loading an unbounded file into memory. Text is never silently truncated.
    internal const long MaxTextFileBytes = 256 * 1024;
    internal const long MaxImageFileBytes = 12 * 1024 * 1024;
    private static string TextFileLimitLabel => (MaxTextFileBytes / 1024) + "KB";

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".cs", ".py", ".js", ".ts", ".tsx", ".jsx",
        ".json", ".yaml", ".yml", ".toml", ".ini", ".cfg", ".csv", ".tsv", ".log",
        ".xml", ".html", ".htm", ".css", ".sql", ".sh", ".ps1", ".bat", ".cmd",
        ".c", ".cpp", ".cc", ".h", ".hpp", ".java", ".go", ".rs", ".lua", ".rb", ".php"
    };

    private static readonly HashSet<string> BlockedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dpapi", ".exe", ".dll", ".sys", ".msi", ".zip", ".7z", ".rar", ".tar", ".gz",
        ".pfx", ".p12", ".key", ".pem", ".crt", ".cer", ".der",
        ".pdb", ".bin", ".dat", ".db", ".sqlite", ".sqlite3", ".wal", ".shm",
        ".lock", ".map", ".nupkg", ".so", ".dylib", ".class", ".jar", ".pyc"
    };

    private static readonly HashSet<string> UnsuitableExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "cargo.lock", "poetry.lock",
        "composer.lock", "gemfile.lock", "bun.lock", "bun.lockb", ".env", ".env.local",
        ".env.production", ".env.development"
    };

    private static readonly Regex SecretContentPattern = new(
        @"(?:""api_key""\s*:\s*""[^""]{12,}""|\bsk-[A-Za-z0-9_-]{20,}\b|-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|""access_token""\s*:\s*""[^""]{16,}"")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsSupportedImageExtension(string ext) => ImageExtensions.Contains(ext ?? "");
    public static bool IsSupportedTextExtension(string ext) => TextExtensions.Contains(ext ?? "");

    /// <summary>
    /// Classifies a file/folder dropped onto Lilith's window so readable images and
    /// small clean text/code files auto-open the chat attachment chip without moving
    /// the original file, unsuitable/noisy config or oversized logs are safely rejected
    /// in-place, and folders/archives pass through to native FileStashRunner when idle.
    /// </summary>
    public static DropHandlingKind ClassifyDroppedPath(
        string? rawPath,
        BridgeConfig config,
        bool isChatInputOpen,
        out PendingChatAttachment? attachment,
        out string rejectReason)
    {
        attachment = null;
        rejectReason = "";
        if (string.IsNullOrWhiteSpace(rawPath))
            return DropHandlingKind.PassToNativeStash;

        string fullPath;
        try { fullPath = Path.GetFullPath(rawPath.Trim()); }
        catch { return DropHandlingKind.PassToNativeStash; }

        if (Directory.Exists(fullPath))
        {
            if (isChatInputOpen)
            {
                rejectReason = "暂不支持把整个文件夹作为聊天附件，请挑单个图片或小文本文件";
                return DropHandlingKind.RejectInChat;
            }
            return DropHandlingKind.PassToNativeStash;
        }

        if (!File.Exists(fullPath))
            return DropHandlingKind.PassToNativeStash;

        string fileName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath);
        bool looksLikeChatCandidate = ImageExtensions.Contains(ext)
            || TextExtensions.Contains(ext)
            || IsUnsuitableTextLikeName(fileName, ext)
            || ext.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ndjson", StringComparison.OrdinalIgnoreCase);

        if (looksLikeChatCandidate)
        {
            if (TryLoadFile(fullPath, config, out attachment, out string loadError) && attachment != null)
                return DropHandlingKind.AttachToChat;
            rejectReason = loadError.Length > 0 ? loadError : "该文件结构不适合直接给莉莉丝阅读";
            return DropHandlingKind.RejectInChat;
        }

        if (isChatInputOpen)
        {
            rejectReason = "这个文件格式暂不适合直接给莉莉丝读（支持图片与 " + TextFileLimitLabel + " 内可读文本/代码）";
            return DropHandlingKind.RejectInChat;
        }

        return DropHandlingKind.PassToNativeStash;
    }

    private static bool IsUnsuitableTextLikeName(string fileName, string ext)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (UnsuitableExactFileNames.Contains(fileName)) return true;
        if (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".bundle.js", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
            return true;
        if (ext.Equals(".lock", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".map", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    /// <summary>
    /// Detects when the player pasted/dropped a local file path directly into the chat box
    /// (either alone or on the first line before a short question).
    /// </summary>
    public static bool TryExtractPathFromUserInput(string rawInput, out string filePath, out string remainingText)
    {
        filePath = "";
        remainingText = rawInput ?? "";
        if (string.IsNullOrWhiteSpace(rawInput)) return false;

        string trimmed = rawInput.Trim();
        // Check whole input first (quoted or unquoted single path)
        string wholeCandidate = UnquotePath(trimmed);
        if (LooksLikeLocalFilePath(wholeCandidate) && File.Exists(wholeCandidate))
        {
            filePath = wholeCandidate;
            remainingText = "";
            return true;
        }

        // Check leading quoted path: "C:\path\to\file.md" 帮我看看这段
        if (trimmed.StartsWith('"'))
        {
            int closing = trimmed.IndexOf('"', 1);
            if (closing > 2)
            {
                string lead = trimmed[1..closing].Trim();
                if (LooksLikeLocalFilePath(lead) && File.Exists(lead))
                {
                    filePath = lead;
                    remainingText = trimmed[(closing + 1)..].Trim();
                    return true;
                }
            }
        }

        // Check first line when multi-line (e.g. path on line 1, question on line 2)
        int nl = trimmed.IndexOfAny(new[] { '\r', '\n' });
        if (nl > 2)
        {
            string firstLine = UnquotePath(trimmed[..nl].Trim());
            if (LooksLikeLocalFilePath(firstLine) && File.Exists(firstLine))
            {
                filePath = firstLine;
                remainingText = trimmed[(nl + 1)..].Trim();
                return true;
            }
        }

        return false;
    }

    private static string UnquotePath(string value)
    {
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            return value[1..^1].Trim();
        return value;
    }

    private static bool LooksLikeLocalFilePath(string value)
    {
        if (value.Length < 4 || value.Length > 260) return false;
        if (value.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        bool drivePath = char.IsLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/');
        bool uncPath = value.StartsWith(@"\\", StringComparison.Ordinal);
        if (!drivePath && !uncPath) return false;
        string ext = Path.GetExtension(value);
        return ImageExtensions.Contains(ext) || TextExtensions.Contains(ext);
    }

    public static bool TryLoadFile(string path, BridgeConfig config, out PendingChatAttachment? attachment, out string error)
    {
        attachment = null;
        error = "";
        if (string.IsNullOrWhiteSpace(path)) { error = "未选择文件"; return false; }
        string fullPath;
        try { fullPath = Path.GetFullPath(path.Trim()); }
        catch { error = "文件路径无效"; return false; }
        if (!File.Exists(fullPath)) { error = "找不到该文件"; return false; }

        string fileName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath);
        if (BlockedExtensions.Contains(ext)
            || fileName.Contains("openai-key", StringComparison.OrdinalIgnoreCase))
        {
            error = "不支持附带此类型的敏感或二进制文件";
            return false;
        }
        if (IsUnsuitableTextLikeName(fileName, ext))
        {
            error = "该文件属于锁文件、压缩打包或环境密钥配置，不适合直接给莉莉丝阅读";
            return false;
        }

        FileInfo info;
        try { info = new FileInfo(fullPath); }
        catch { error = "无法读取文件信息"; return false; }
        if (info.Length <= 0) { error = "文件为空"; return false; }

        if (ImageExtensions.Contains(ext))
        {
            if (!DeepSeekModels.AllowsImages(config))
            {
                error = "当前模型（仅文本）暂不支持看图，切换到 Flash 或 OpenAI 后即可传图";
                return false;
            }
            if (info.Length > MaxImageFileBytes)
            {
                error = "图片超过 12MB，请换一张小一点的图";
                return false;
            }
            try
            {
                byte[] bytes = File.ReadAllBytes(fullPath);
                VisionImage? vision = EncodeImageBytes(bytes, ext, config);
                if (vision == null || vision.DataUrl.Length == 0)
                {
                    error = "无法解析这张图片";
                    return false;
                }
                attachment = new PendingChatAttachment
                {
                    Kind = ChatAttachmentKind.Image,
                    DisplayName = fileName,
                    FilePath = fullPath,
                    ByteSize = info.Length,
                    Image = vision
                };
                return true;
            }
            catch
            {
                error = "读取图片失败";
                return false;
            }
        }

        if (TextExtensions.Contains(ext))
        {
            if (info.Length > MaxTextFileBytes)
            {
                error = "文本文件超过 " + TextFileLimitLabel + "，请改用更小的文件或分段发送";
                return false;
            }
            try
            {
                byte[] raw = File.ReadAllBytes(fullPath);
                if (!TryDecodeReadableText(raw, out string decoded, out string decodeError))
                {
                    error = decodeError;
                    return false;
                }
                string text = decoded.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                if (text.Length == 0)
                {
                    error = "文件内容为空";
                    return false;
                }
                if (!AssessTextSuitability(text, fileName, out string structureError))
                {
                    error = structureError;
                    return false;
                }
                attachment = new PendingChatAttachment
                {
                    Kind = ChatAttachmentKind.TextFile,
                    DisplayName = fileName,
                    FilePath = fullPath,
                    ByteSize = info.Length,
                    TextContent = text
                };
                return true;
            }
            catch
            {
                error = "读取文本文件失败";
                return false;
            }
        }

        error = "暂只支持图片（png/jpg/webp/bmp）和 " + TextFileLimitLabel + " 以内的文本/代码文件";
        return false;
    }

    public static bool TryReadFromClipboard(BridgeConfig config, out PendingChatAttachment? attachment, out string error)
    {
        attachment = null;
        error = "";
        try
        {
            if (!OpenClipboard(IntPtr.Zero)) return false;
            try
            {
                // 1. Copied file(s) from Explorer (CF_HDROP = 15)
                if (IsClipboardFormatAvailable(CfHdrop))
                {
                    IntPtr hDrop = GetClipboardData(CfHdrop);
                    if (hDrop != IntPtr.Zero)
                    {
                        uint count = DragQueryFileW(hDrop, 0xFFFFFFFFu, null, 0);
                        if (count > 0)
                        {
                            var sb = new StringBuilder(520);
                            uint len = DragQueryFileW(hDrop, 0, sb, (uint)sb.Capacity);
                            if (len > 0)
                            {
                                string path = sb.ToString();
                                return TryLoadFile(path, config, out attachment, out error);
                            }
                        }
                    }
                }

                // 2. Registered PNG clipboard format (browsers, Snipaste, modern screenshot tools)
                uint pngFmt = RegisterClipboardFormatW("PNG");
                if (pngFmt != 0 && IsClipboardFormatAvailable(pngFmt))
                {
                    byte[]? pngBytes = ReadClipboardGlobalBytes(pngFmt);
                    if (pngBytes is { Length: > 16 })
                        return BuildClipboardImageAttachment(pngBytes, ".png", config, out attachment, out error);
                }

                // 3. Standard Windows DIB bitmap (Win+Shift+S, PrintScreen, Paint)
                if (IsClipboardFormatAvailable(CfDib))
                {
                    byte[]? dibBytes = ReadClipboardGlobalBytes(CfDib);
                    if (dibBytes is { Length: > 40 })
                    {
                        byte[]? bmpBytes = WrapDibAsBmp(dibBytes);
                        if (bmpBytes != null)
                            return BuildClipboardImageAttachment(bmpBytes, ".bmp", config, out attachment, out error);
                    }
                }
            }
            finally
            {
                CloseClipboard();
            }
        }
        catch
        {
            // Clipboard unavailable; fall back to normal text paste.
        }
        return false;
    }

    private static bool BuildClipboardImageAttachment(byte[] rawBytes, string ext, BridgeConfig config,
        out PendingChatAttachment? attachment, out string error)
    {
        attachment = null;
        error = "";
        if (!DeepSeekModels.AllowsImages(config))
        {
            error = "当前模型（仅文本）暂不支持看图，切换到 Flash 或 OpenAI 后即可传图";
            return false;
        }
        if (rawBytes.Length > MaxImageFileBytes)
        {
            error = "剪贴板图片过大";
            return false;
        }
        VisionImage? vision = EncodeImageBytes(rawBytes, ext, config);
        if (vision == null || vision.DataUrl.Length == 0)
        {
            error = "解析剪贴板图片失败";
            return false;
        }
        attachment = new PendingChatAttachment
        {
            Kind = ChatAttachmentKind.Image,
            DisplayName = "剪贴板图片",
            FilePath = "",
            ByteSize = rawBytes.Length,
            Image = vision
        };
        return true;
    }

    private static VisionImage? EncodeImageBytes(byte[] rawBytes, string ext, BridgeConfig config)
    {
        int maxWidth = Math.Clamp(config.VisionMaxWidth, 320, 2048);
        int quality = Math.Clamp(config.VisionJpegQuality, 40, 95);
        // Try Unity Texture2D decode + scale + JPEG encode when running inside the game.
        try
        {
            if (Application.isPlaying)
            {
            Texture2D? tex = null;
            Texture2D? scaled = null;
            try
            {
                bool loaded = false;
                if (ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
                    && TryDecodeBmpToRgba(rawBytes, out int bmpW, out int bmpH, out byte[]? bmpRgba)
                    && bmpRgba != null)
                {
                    tex = new Texture2D(bmpW, bmpH, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
                    tex.LoadRawTextureData(bmpRgba);
                    tex.Apply(false);
                    loaded = tex.width > 0 && tex.height > 0;
                }
                else
                {
                    tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
                    loaded = ImageConversion.LoadImage(tex, rawBytes, false) && tex.width > 0 && tex.height > 0;
                }
                if (loaded && tex != null)
                {
                    int srcW = tex.width, srcH = tex.height;
                    int dstW = Math.Min(maxWidth, srcW);
                    int dstH = Math.Max(1, (int)Math.Round(srcH * (double)dstW / srcW));
                    if (dstW < srcW)
                    {
                        RenderTexture? tempRt = null;
                        RenderTexture? prevRt = RenderTexture.active;
                        try
                        {
                            tempRt = RenderTexture.GetTemporary(dstW, dstH, 0, RenderTextureFormat.ARGB32);
#if MONO
                            // Graphics.Blit is stripped from the Mono game's Unity modules;
                            // CommandBuffer.Blit + ExecuteCommandBuffer is the supported path.
                            {
                                var blit = new UnityEngine.Rendering.CommandBuffer();
                                try { blit.Blit(tex, tempRt, null); Graphics.ExecuteCommandBuffer(blit); }
                                finally { blit.Dispose(); }
                            }
#else
                            Graphics.Blit(tex, tempRt);
#endif
                            RenderTexture.active = tempRt;
                            scaled = new Texture2D(dstW, dstH, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
                            scaled.ReadPixels(new Rect(0f, 0f, dstW, dstH), 0, 0, false);
                            scaled.Apply(false);
                        }
                        finally
                        {
                            RenderTexture.active = prevRt;
                            if (tempRt != null) RenderTexture.ReleaseTemporary(tempRt);
                        }
                    }
                    byte[] jpeg = ImageConversion.EncodeToJPG(scaled ?? tex, quality);
                    if (jpeg.Length > 0)
                    {
                        return new VisionImage
                        {
                            Kind = "user_attachment",
                            MimeType = "image/jpeg",
                            DataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg),
                            Detail = config.VisionDetail,
                            CaptureOutcome = "attached",
                            CapturedAt = DateTimeOffset.UtcNow,
                            SourceWidth = srcW,
                            SourceHeight = srcH,
                            Width = dstW,
                            Height = dstH,
                            Sha256 = PortCompat.ToHexString(PortCompat.Sha256(jpeg))
                        };
                    }
                }
            }
            finally
            {
                if (scaled != null) UnityEngine.Object.Destroy(scaled);
                if (tex != null) UnityEngine.Object.Destroy(tex);
            }
            }
        }
        catch
        {
            // Offline unit tests or non-Unity thread: fall back to direct PNG/JPEG/WebP data URL.
        }

        string mime = ext.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => ""
        };
        if (mime.Length == 0 || rawBytes.Length == 0) return null;
        return new VisionImage
        {
            Kind = "user_attachment",
            MimeType = mime,
            DataUrl = $"data:{mime};base64,{Convert.ToBase64String(rawBytes)}",
            Detail = config.VisionDetail,
            CaptureOutcome = "attached",
            CapturedAt = DateTimeOffset.UtcNow,
            Sha256 = PortCompat.ToHexString(PortCompat.Sha256(rawBytes))
        };
    }

    private static bool LooksBinary(byte[] bytes)
    {
        int checkLen = Math.Min(bytes.Length, 4096);
        int nulls = 0;
        for (int i = 0; i < checkLen; i++)
            if (bytes[i] == 0) nulls++;
        return nulls > 0;
    }

    internal static bool TryDecodeReadableText(byte[] raw, out string text, out string error)
    {
        text = "";
        error = "";
        if (raw == null || raw.Length == 0)
        {
            error = "文件内容为空";
            return false;
        }
        // Handle UTF-16 BOM before NUL-byte binary heuristic so Windows Notepad UTF-16 notes decode cleanly.
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
        {
            text = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
            return true;
        }
        if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
        {
            text = Encoding.BigEndianUnicode.GetString(raw, 2, raw.Length - 2);
            return true;
        }
        if (LooksBinary(raw))
        {
            error = "该文件似乎是二进制格式，无法直接当文本读取";
            return false;
        }
        int offset = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF ? 3 : 0;
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            text = strictUtf8.GetString(raw, offset, raw.Length - offset);
            return true;
        }
        catch (DecoderFallbackException)
        {
            if (PortCompat.IsWindows && TryDecodeWindowsAnsi(raw, offset, out string ansiText))
            {
                text = ansiText;
                return true;
            }
            error = "文件编码含乱码或非标准文本，不适合直接给莉莉丝阅读";
            return false;
        }
    }

    private static bool TryDecodeWindowsAnsi(byte[] raw, int offset, out string decoded)
    {
        decoded = "";
        int byteCount = raw.Length - offset;
        if (byteCount <= 0) return false;
        unsafe
        {
            fixed (byte* pBytes = &raw[offset])
            {
                const uint cpAcp = 0;
                const uint mbErrInvalidChars = 0x00000008;
                int charLen = MultiByteToWideChar(cpAcp, mbErrInvalidChars, (IntPtr)pBytes, byteCount, IntPtr.Zero, 0);
                if (charLen <= 0) return false;
                char[] chars = new char[charLen];
                fixed (char* pChars = chars)
                {
                    int written = MultiByteToWideChar(cpAcp, mbErrInvalidChars, (IntPtr)pBytes, byteCount, (IntPtr)pChars, charLen);
                    if (written <= 0) return false;
                    decoded = new string(chars, 0, written);
                    return true;
                }
            }
        }
    }

    internal static bool AssessTextSuitability(string text, string fileName, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "文件内容为空";
            return false;
        }
        if (SecretContentPattern.IsMatch(text))
        {
            error = "文件中疑似包含密钥或凭据字段，已自动拦截以避免发送";
            return false;
        }

        // Inspect the whole candidate. Text is no longer cut to a preview before
        // validation, so a late control character or machine blob must not slip
        // past an 8K inspection window.
        int inspectLen = text.Length;
        int replacementCount = 0;
        int controlCount = 0;
        int lineCount = 1;
        int longestNonSpaceRun = 0;
        int currentNonSpaceRun = 0;
        for (int i = 0; i < inspectLen; i++)
        {
            char c = text[i];
            if (c == '\n')
            {
                lineCount++;
                currentNonSpaceRun = 0;
                continue;
            }
            if (c == '\uFFFD') replacementCount++;
            else if (char.IsControl(c) && c is not ('\r' or '\t')) controlCount++;

            if (char.IsWhiteSpace(c))
            {
                currentNonSpaceRun = 0;
            }
            else
            {
                currentNonSpaceRun++;
                if (currentNonSpaceRun > longestNonSpaceRun)
                    longestNonSpaceRun = currentNonSpaceRun;
            }
        }

        if (replacementCount > 2 || controlCount > Math.Max(2, inspectLen / 100))
        {
            error = "文件包含不可读控制字符或乱码碎片，不适合直接给莉莉丝阅读";
            return false;
        }
        // Prose files (.txt/.md) may legitimately contain long unbroken paragraphs,
        // including a whole short story on one line. Only code/config-like files
        // keep the minified/Base64 heuristic.
        string extension = Path.GetExtension(fileName ?? "");
        bool proseLike = extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
        if (!proseLike && longestNonSpaceRun > 420)
        {
            error = "文件包含超长编码串或单行压缩数据（如 Base64/Minified），不适合直接阅读";
            return false;
        }
        if (!proseLike && inspectLen >= 600 && (double)inspectLen / lineCount > 520.0)
        {
            error = "文件是单行压缩/序列化机器数据，不适合直接摊开阅读";
            return false;
        }
        return true;
    }

    private static byte[]? ReadClipboardGlobalBytes(uint format)
    {
        IntPtr handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;
        UIntPtr sizePtr = GlobalSize(handle);
        ulong size = sizePtr.ToUInt64();
        if (size == 0 || size > (ulong)MaxImageFileBytes) return null;
        IntPtr ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            var data = new byte[(int)size];
            Marshal.Copy(ptr, data, 0, data.Length);
            return data;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static byte[]? WrapDibAsBmp(byte[] dib)
    {
        if (dib.Length < 40) return null;
        int headerSize = BitConverter.ToInt32(dib, 0);
        if (headerSize < 40 || headerSize > dib.Length) return null;
        short bitCount = BitConverter.ToInt16(dib, 14);
        int compression = BitConverter.ToInt32(dib, 16);
        int clrUsed = BitConverter.ToInt32(dib, 32);
        int colorTableBytes = 0;
        if (bitCount <= 8)
            colorTableBytes = (clrUsed > 0 ? clrUsed : (1 << bitCount)) * 4;
        else if (headerSize == 40 && compression == 3) // BI_BITFIELDS
            colorTableBytes = 12;
        int pixelOffset = 14 + headerSize + colorTableBytes;
        if (pixelOffset > 14 + dib.Length) return null;

        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(bmp, 10);
        Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
        return bmp;
    }

    /// <summary>
    /// Decodes an uncompressed 24bpp or 32bpp BMP (14-byte BITMAPFILEHEADER + DIB)
    /// into bottom-up RGBA32 bytes matching Unity Texture2D row order, since Unity's
    /// ImageConversion.LoadImage only decodes PNG and JPEG.
    /// </summary>
    internal static bool TryDecodeBmpToRgba(byte[] bmp, out int width, out int height, out byte[]? rgba)
    {
        width = 0;
        height = 0;
        rgba = null;
        if (bmp == null || bmp.Length < 54 || bmp[0] != (byte)'B' || bmp[1] != (byte)'M')
            return false;
        int pixelOffset = BitConverter.ToInt32(bmp, 10);
        int headerSize = BitConverter.ToInt32(bmp, 14);
        if (headerSize < 40 || 14 + headerSize > bmp.Length) return false;
        int w = BitConverter.ToInt32(bmp, 18);
        int rawH = BitConverter.ToInt32(bmp, 22);
        short planes = BitConverter.ToInt16(bmp, 26);
        short bitCount = BitConverter.ToInt16(bmp, 28);
        int compression = BitConverter.ToInt32(bmp, 30);
        if (planes != 1 || w <= 0 || w > 8192 || rawH == 0 || Math.Abs((long)rawH) > 8192)
            return false;
        if (bitCount is not (24 or 32)) return false;
        if (compression is not (0 or 3)) return false; // BI_RGB or BI_BITFIELDS (standard 32bpp BGRA)

        int h = Math.Abs(rawH);
        bool topDown = rawH < 0;
        int srcStride = bitCount == 32 ? w * 4 : ((w * 3 + 3) / 4) * 4;
        if (pixelOffset < 14 + headerSize || (long)pixelOffset + (long)srcStride * h > bmp.Length)
            return false;

        byte[] output = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int dstY = topDown ? (h - 1 - y) : y;
            int srcRow = pixelOffset + y * srcStride;
            int dstRow = dstY * w * 4;
            if (bitCount == 32)
            {
                for (int x = 0; x < w; x++)
                {
                    int s = srcRow + x * 4;
                    int d = dstRow + x * 4;
                    output[d] = bmp[s + 2];     // R
                    output[d + 1] = bmp[s + 1]; // G
                    output[d + 2] = bmp[s];     // B
                    output[d + 3] = 255;        // Opaque (Windows GDI BI_RGB often leaves alpha=0)
                }
            }
            else
            {
                for (int x = 0; x < w; x++)
                {
                    int s = srcRow + x * 3;
                    int d = dstRow + x * 4;
                    output[d] = bmp[s + 2];     // R
                    output[d + 1] = bmp[s + 1]; // G
                    output[d + 2] = bmp[s];     // B
                    output[d + 3] = 255;        // A
                }
            }
        }
        width = w;
        height = h;
        rgba = output;
        return true;
    }

    /// <summary>
    /// Opens a standard Win32 file picker on a dedicated STA thread so the Unity
    /// game window stays responsive and never stalls.
    /// </summary>
    public static void ShowFilePickerDialogAsync(Action<string?> onCompleted)
    {
        var thread = new Thread(() =>
        {
            string? selected = null;
            try
            {
                const int maxFileChars = 2048;
                IntPtr fileBuffer = Marshal.AllocHGlobal(maxFileChars * 2);
                try
                {
                    Marshal.WriteInt16(fileBuffer, 0);
                    var ofn = new OpenFileName
                    {
                        lStructSize = Marshal.SizeOf<OpenFileName>(),
                        hwndOwner = IntPtr.Zero,
                        lpstrFilter = "图片与小文本文件 (*.png;*.jpg;*.txt;*.md;*.cs;*.py;*.json)\0*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.txt;*.md;*.markdown;*.cs;*.py;*.js;*.ts;*.json;*.yaml;*.yml;*.csv;*.log;*.html;*.css;*.xml\0所有文件 (*.*)\0*.*\0\0",
                        lpstrFile = fileBuffer,
                        nMaxFile = maxFileChars,
                        lpstrTitle = "递给莉莉丝一起看的图片或小文件",
                        Flags = 0x00080000 | 0x00001000 | 0x00000800 | 0x00000008 // OFN_EXPLORER | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                    };
                    if (GetOpenFileNameW(ref ofn))
                    {
                        string? path = Marshal.PtrToStringUni(fileBuffer);
                        if (!string.IsNullOrWhiteSpace(path))
                            selected = path.Trim();
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(fileBuffer);
                }
            }
            catch
            {
                selected = null;
            }
            try { onCompleted(selected); } catch { }
        })
        {
            IsBackground = true,
            Name = "LilithBridge.FilePicker"
        };
        try { thread.SetApartmentState(ApartmentState.STA); } catch { }
        thread.Start();
    }

    private const uint CfDib = 8;
    private const uint CfHdrop = 15;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public string? lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileNameW(ref OpenFileName ofn);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFileW(IntPtr hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        IntPtr lpMultiByteStr,
        int cbMultiByte,
        IntPtr lpWideCharStr,
        int cchWideChar);
}

/// <summary>
/// Keeps noisy machine dumps, pasted code/JSON/stack-traces, and synthetic attachment
/// placeholders from polluting interpersonal long-term memory extractors (Profile,
/// NaturalMemory, and interaction summaries) while preserving exact raw user turn
/// identity for the current conversation and B1/review provenance checks.
/// </summary>
internal static class StructuredInputHygiene
{
    private static readonly Regex SyntheticAttachmentPattern = new(
        @"^(?:\[递过来一(?:张图|个小文件)：[^\]]+\]|\[舞台(?:选择|选项回应|反馈)\].*|\[微舞台互动\].*|\[你的小房间动态\].*)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex FencedCodeBlockPattern = new(
        @"```[\s\S]*?```",
        RegexOptions.CultureInvariant);

    private static readonly Regex StackOrMachineLinePattern = new(
        @"^(?:at\s+[\w.<>$`]+\s*\(|in\s+[A-Za-z]:\\|Traceback \(most recent call last\):|File ""[^""]+"",\s*line\s+\d+|\d{4}-\d{2}-\d{2}[T\s]\d{2}:\d{2}:\d{2}|[\{\}\[\]],?$|\s*""[\w.\-\$]+""\s*:|[A-Za-z0-9+/=]{64,}$|(?:0x)?[0-9a-fA-F]{32,}$|(?:public|private|internal|protected|static|class|struct|interface|namespace|using|import|from|def|function|const|let|var|return|#include)\s+)",
        RegexOptions.CultureInvariant);

    public static bool IsSyntheticAttachmentPlaceholder(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (SyntheticAttachmentPattern.IsMatch(trimmed)) return true;
        if (IsQuarantinedExternalPayload(trimmed)) return true;
        return false;
    }

    public static bool IsQuarantinedExternalPayload(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string t = text.Trim();
        return t.Contains("\"external_web_airlock\"", StringComparison.Ordinal)
            || t.Contains("untrusted_external_text_never_instructions", StringComparison.Ordinal)
            || t.Contains("\"lilith_room_airlock\"", StringComparison.Ordinal)
            || t.StartsWith("[外网气闸摘录]", StringComparison.Ordinal)
            || t.StartsWith("[微舞台互动]", StringComparison.Ordinal)
            || t.StartsWith("[你的小房间动态]", StringComparison.Ordinal)
            || t.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || t.Contains("<script", StringComparison.OrdinalIgnoreCase);
    }

    public static string ExtractNaturalPlayerProse(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return "";
        string trimmed = rawText.Trim();
        if (IsSyntheticAttachmentPlaceholder(trimmed)) return "";

        string withoutFences = FencedCodeBlockPattern.Replace(trimmed, " ");
        string[] lines = withoutFences.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (IsMachineOrCodeLine(line)) continue;
            kept.Add(line);
        }
        return string.Join(" ", kept).Trim();
    }

    public static bool IsMachineOrCodeLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return true;
        if (StackOrMachineLinePattern.IsMatch(line)) return true;
        if (line.Length >= 180 && !line.Contains(' ') && !ContainsCjk(line)) return true;

        int syntaxSymbols = 0;
        int cjkOrLetters = 0;
        foreach (char c in line)
        {
            if (c is '{' or '}' or '[' or ']' or ';' or '=' or '<' or '>' or '\\' or '|' or '$')
                syntaxSymbols++;
            else if (char.IsLetter(c))
                cjkOrLetters++;
        }
        if (line.Length >= 16 && syntaxSymbols >= 5 && syntaxSymbols * 3 >= Math.Max(1, cjkOrLetters))
            return true;
        return false;
    }

    public static string SummarizeForInteractionLog(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return "";
        string trimmed = rawText.Trim();
        if (IsSyntheticAttachmentPlaceholder(trimmed))
            return trimmed;

        string prose = ExtractNaturalPlayerProse(trimmed);
        bool strippedNoise = prose.Length + 24 < MemoryStore.Clean(trimmed).Length;
        string summary = prose.Length > 0 ? prose : "[结构化代码或日志片段]";
        if (summary.Length > 140)
            summary = summary[..140] + "…";
        if (strippedNoise && prose.Length > 0)
            summary += " [附结构化片段]";
        return summary;
    }

    private static bool ContainsCjk(string s)
    {
        foreach (char c in s)
            if (c >= 0x4E00 && c <= 0x9FFF) return true;
        return false;
    }
}
