// Mono port compatibility helpers for APIs that exist in .NET 6 / netstandard2.1
// but not in the Unity 2021.3 Mono BCL (or are .NET 6-only). The IL2CPP net6.0
// build can use the same helpers; only P/Invoke paths are MONO-only.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace LilithBridge
{
    internal static partial class PortCompat
    {
        private static readonly Stopwatch Uptime = Stopwatch.StartNew();

        // Environment.TickCount64 is absent from the Mono 2021.3 mscorlib.
        internal static long TickCount64 => (long)(Uptime.ElapsedTicks * 1000.0 / Stopwatch.Frequency);

        // Environment.ProcessId is absent from the Mono 2021.3 mscorlib.
        internal static int ProcessId
        {
            get { try { using var p = Process.GetCurrentProcess(); return p.Id; } catch { return 0; } }
        }

        // Interlocked.Or is absent from the Mono 2021.3 mscorlib.
        internal static int InterlockedOr(ref int location, int value)
        {
            int current = Volatile.Read(ref location);
            while (true)
            {
                int next = current | value;
                int seen = Interlocked.CompareExchange(ref location, next, current);
                if (seen == current) return current;
                current = seen;
            }
        }

        internal static long InterlockedOr(ref long location, long value)
        {
            long current = Interlocked.Read(ref location);
            while (true)
            {
                long next = current | value;
                long seen = Interlocked.CompareExchange(ref location, next, current);
                if (seen == current) return current;
                current = seen;
            }
        }

        // Enum.GetValues<T>() is absent from the Mono 2021.3 mscorlib.
        internal static T[] GetEnumValues<T>() where T : struct, Enum
            => (T[])Enum.GetValues(typeof(T));

        // Path.TrimEndingDirectorySeparator is absent from the Mono 2021.3 mscorlib.
        internal static string TrimEndingDirectorySeparator(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            string? root = null;
            try { root = Path.GetPathRoot(path); } catch { }
            int rootLength = root?.Length ?? 0;
            int end = path.Length;
            while (end > rootLength && (path[end - 1] == Path.DirectorySeparatorChar || path[end - 1] == Path.AltDirectorySeparatorChar))
                end--;
            return end == path.Length ? path : path.Substring(0, end);
        }

        // RandomNumberGenerator.GetBytes(int) is absent from the Mono 2021.3 mscorlib.
        internal static byte[] RandomBytes(int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            var buffer = new byte[count];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(buffer);
            return buffer;
        }

        // File.Move(source, destination, overwrite) is absent from the Mono 2021.3 mscorlib.
        internal static void MoveFile(string source, string destination, bool overwrite)
        {
#if MONO
            const int MOVEFILE_REPLACE_EXISTING = 0x1;
            const int MOVEFILE_COPY_ALLOWED = 0x2;
            if (MoveFileExW(source, destination, overwrite ? MOVEFILE_REPLACE_EXISTING | MOVEFILE_COPY_ALLOWED : MOVEFILE_COPY_ALLOWED))
                return;
            int error = Marshal.GetLastWin32Error();
            throw new IOException("File move failed (win32 " + error + "): " + source + " -> " + destination);
#else
            File.Move(source, destination, overwrite);
#endif
        }

#if MONO
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileExW(string existingFileName, string newFileName, int flags);
#endif

        // HttpRequestException.StatusCode is absent from the Mono 2021.3 System.Net.Http.
        internal static HttpStatusCode? GetHttpStatusCode(HttpRequestException error)
        {
#if MONO
            try
            {
                var property = typeof(HttpRequestException).GetProperty("StatusCode");
                object? value = property?.GetValue(error, null);
                return value is HttpStatusCode status ? status : null;
            }
            catch { return null; }
#else
            return error.StatusCode;
#endif
        }

        // byte[] slice hashing for the Mono build (avoids ReadOnlySpan ambiguity).
        internal static byte[] Sha256(byte[] data, int offset, int count)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(data, offset, count);
        }

        internal static int ReadInt32BigEndian(byte[] data, int offset)
            => (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        internal static bool BytesEqual(byte[] left, int leftOffset, byte[] right, int rightOffset, int count)
        {
            if (left == null || right == null) return false;
            if (leftOffset < 0 || rightOffset < 0 || count < 0
                || leftOffset > left.Length - count || rightOffset > right.Length - count) return false;
            int i = 0;
#if MONO
            // Unity's 64-bit Windows player allows unaligned word reads.
            // Only pin for the comparison, never during file I/O. Include the
            // entire tail, even when a shared source block splits a word.
            if (count >= 32 && IntPtr.Size == 8 && BitConverter.IsLittleEndian)
            {
                unsafe
                {
                    fixed (byte* a = left, b = right)
                    {
                        for (; i <= count - 32; i += 32)
                        {
                            ulong* x = (ulong*)(a + leftOffset + i);
                            ulong* y = (ulong*)(b + rightOffset + i);
                            if (((x[0] ^ y[0]) | (x[1] ^ y[1]) |
                                 (x[2] ^ y[2]) | (x[3] ^ y[3])) != 0) return false;
                        }
                    }
                }
            }
#endif
            for (; i < count; i++) if (left[leftOffset + i] != right[rightOffset + i]) return false;
            return true;
        }

        internal static bool SubstringEquals(string left, int leftOffset, string right, int rightOffset, int count)
        {
            if (left == null || right == null) return false;
            if (leftOffset < 0 || rightOffset < 0 || count < 0
                || leftOffset + count > left.Length || rightOffset + count > right.Length) return false;
            return string.CompareOrdinal(left, leftOffset, right, rightOffset, count) == 0;
        }

        internal static bool IsWhiteSpace(string value, int start)
        {
            if (value == null || start < 0 || start > value.Length) return false;
            for (int i = start; i < value.Length; i++) if (!char.IsWhiteSpace(value[i])) return false;
            return true;
        }

        internal static bool IsWhiteSpace(string value, int start, int count)
        {
            if (value == null || start < 0 || count < 0 || start + count > value.Length) return false;
            for (int i = start; i < start + count; i++) if (!char.IsWhiteSpace(value[i])) return false;
            return true;
        }

        // StringSplitOptions.TrimEntries is absent from the Mono 2021.3 mscorlib.
        internal static string[] SplitRemoveEmptyTrimmed(string value, params char[] separators)
        {
            if (string.IsNullOrEmpty(value)) return Array.Empty<string>();
            return value.Split(separators, StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => part.Length > 0)
                .ToArray();
        }
    }
}
