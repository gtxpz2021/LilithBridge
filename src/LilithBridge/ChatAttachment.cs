using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEngine;

namespace LilithBridge;

internal enum ChatAttachmentKind
{
    Image,
    TextFile
}

internal sealed class PendingChatAttachment
{
    public ChatAttachmentKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public string FilePath { get; init; } = "";
    public long ByteSize { get; init; }
    public string TextContent { get; init; } = "";
    public VisionImage? Image { get; init; }

    public string SummaryLabel
    {
        get
        {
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
    internal const long MaxTextFileBytes = 64 * 1024;
    internal const long MaxImageFileBytes = 12 * 1024 * 1024;
    internal const int MaxTextChars = 3200;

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
        ".dpapi", ".exe", ".dll", ".sys", ".msi", ".zip", ".7z", ".rar", ".tar", ".gz", ".pfx", ".p12", ".key"
    };

    public static bool IsSupportedImageExtension(string ext) => ImageExtensions.Contains(ext ?? "");
    public static bool IsSupportedTextExtension(string ext) => TextExtensions.Contains(ext ?? "");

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
                error = "文本文件超过 64KB，请截取需要的片段再发";
                return false;
            }
            try
            {
                byte[] raw = File.ReadAllBytes(fullPath);
                if (LooksBinary(raw))
                {
                    error = "该文件似乎是二进制格式，无法直接当文本读取";
                    return false;
                }
                string text = DecodeUtf8Text(raw).Replace("\r\n", "\n").Trim();
                if (text.Length == 0)
                {
                    error = "文件内容为空";
                    return false;
                }
                if (text.Length > MaxTextChars)
                    text = text[..MaxTextChars] + "\n…（仅读取前 " + MaxTextChars + " 字）";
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

        error = "暂只支持图片（png/jpg/webp/bmp）和 64KB 以内的文本/代码文件";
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
                            Graphics.Blit(tex, tempRt);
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
                            Sha256 = Convert.ToHexString(SHA256.HashData(jpeg))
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
            Sha256 = Convert.ToHexString(SHA256.HashData(rawBytes))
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

    private static string DecodeUtf8Text(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.UTF8.GetString(bytes);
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
}
