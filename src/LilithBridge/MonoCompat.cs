// Mono / .NET Framework 4.7.2 compatibility layer for the LilithBridge Mono port.
// Everything in this file is compiled only for the MONO build; the IL2CPP net6.0
// build keeps using the BCL APIs it already targets.
#if MONO
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace System.Runtime.CompilerServices
{
    // Required for C# 9 records / init-only setters on net472.
    internal static class IsExternalInit { }

    // Required by ReflectionFailureEvidence [ModuleInitializer] on net472.
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    internal sealed class ModuleInitializerAttribute : Attribute { }
}

namespace System.Runtime.Versioning
{
    // PlatformInfo.cs carries [assembly: SupportedOSPlatform("windows")].
    [AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method
        | AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Event | AttributeTargets.Constructor
        | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Delegate, AllowMultiple = true)]
    internal sealed class SupportedOSPlatformAttribute : Attribute
    {
        public SupportedOSPlatformAttribute(string platformName) { PlatformName = platformName; }
        public string PlatformName { get; }
    }
}

namespace System
{
    internal static class MonoStringCompat
    {
        // string.Contains(string, StringComparison) is .NET Core 2.1+.
        public static bool Contains(this string source, string value, StringComparison comparisonType)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            return source.IndexOf(value, comparisonType) >= 0;
        }

        public static bool Contains(this string source, char value)
            => source.IndexOf(value) >= 0;
    }
}

namespace System.Diagnostics
{
    internal static class MonoProcessCompat
    {
        // Process.Kill(bool entireProcessTree) is .NET Core 3.0+.
        public static void Kill(this Process process, bool entireProcessTree)
        {
            if (process == null) throw new ArgumentNullException(nameof(process));
            process.Kill();
        }

        // Process.WaitForExitAsync is .NET 5+.
        public static async Task WaitForExitAsync(this Process process, CancellationToken cancellationToken = default)
        {
            if (process == null) throw new ArgumentNullException(nameof(process));
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.EnableRaisingEvents = true;
            void OnExited(object? sender, EventArgs e) => tcs.TrySetResult(true);
            process.Exited += OnExited;
            try
            {
                if (process.HasExited) tcs.TrySetResult(true);
                using (cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken)))
                    await tcs.Task.ConfigureAwait(false);
            }
            finally { process.Exited -= OnExited; }
        }

        // ProcessStartInfo.ArgumentList is .NET Core 2.1+; append to Arguments with Windows quoting.
        public static void AddArgument(this ProcessStartInfo startInfo, string argument)
        {
            if (startInfo == null) throw new ArgumentNullException(nameof(startInfo));
            if (argument == null) throw new ArgumentNullException(nameof(argument));
            var quoted = QuoteArgument(argument);
            startInfo.Arguments = string.IsNullOrEmpty(startInfo.Arguments) ? quoted : startInfo.Arguments + " " + quoted;
        }

        private static string QuoteArgument(string argument)
        {
            if (argument.Length == 0) return "\"\"";
            if (argument.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return argument;
            var sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in argument)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', (backslashes * 2) + 1);
                    sb.Append('"');
                    backslashes = 0;
                    continue;
                }
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}

namespace System.Threading.Tasks
{
    internal static class MonoTaskCompat
    {
        // Task.WaitAsync is .NET 6+.
        public static async Task<T> WaitAsync<T>(this Task<T> task, CancellationToken cancellationToken)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (!cancellationToken.CanBeCanceled) return await task.ConfigureAwait(false);
            if (task.IsCompleted) return await task.ConfigureAwait(false);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => tcs.TrySetResult(true)))
            {
                var winner = await Task.WhenAny(task, tcs.Task).ConfigureAwait(false);
                if (winner != task)
                {
                    _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            return await task.ConfigureAwait(false);
        }

        public static async Task<T> WaitAsync<T>(this Task<T> task, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(timeout);
            try { return await task.WaitAsync(linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException();
            }
        }

        public static async Task WaitAsync(this Task task, CancellationToken cancellationToken)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (!cancellationToken.CanBeCanceled) { await task.ConfigureAwait(false); return; }
            if (task.IsCompleted) { await task.ConfigureAwait(false); return; }
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => tcs.TrySetResult(true)))
            {
                var winner = await Task.WhenAny(task, tcs.Task).ConfigureAwait(false);
                if (winner != task)
                {
                    _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            await task.ConfigureAwait(false);
        }
    }
}

namespace System.Net.Http
{
    internal static class MonoHttpCompat
    {
        // HttpContent.ReadAsStringAsync(CancellationToken) / ReadAsStreamAsync(CancellationToken) are .NET 5+.
        public static Task<string> ReadAsStringAsync(this HttpContent content, CancellationToken cancellationToken)
            => WithCancellation(content.ReadAsStringAsync(), cancellationToken);

        public static Task<System.IO.Stream> ReadAsStreamAsync(this HttpContent content, CancellationToken cancellationToken)
            => WithCancellation(content.ReadAsStreamAsync(), cancellationToken);

        public static Task<byte[]> ReadAsByteArrayAsync(this HttpContent content, CancellationToken cancellationToken)
            => WithCancellation(content.ReadAsByteArrayAsync(), cancellationToken);

        private static async Task<T> WithCancellation<T>(Task<T> task, CancellationToken cancellationToken)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (!cancellationToken.CanBeCanceled) return await task.ConfigureAwait(false);
            if (task.IsCompleted) return await task.ConfigureAwait(false);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => tcs.TrySetResult(true)))
            {
                var winner = await Task.WhenAny(task, tcs.Task).ConfigureAwait(false);
                if (winner != task)
                {
                    _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            return await task.ConfigureAwait(false);
        }
    }
}

namespace Il2CppInterop.Runtime.Attributes
{
    // The attribute is a no-op on Mono: plugin classes are ordinary managed classes
    // and Unity's Mono scripting backend has no IL2CPP metadata injection step.
    [AttributeUsage(AttributeTargets.All, AllowMultiple = false, Inherited = false)]
    internal sealed class HideFromIl2CppAttribute : Attribute { }
}
#endif

namespace LilithBridge
{
    // Helpers used by both the IL2CPP (net6.0) and Mono (net472) builds so the
    // source only diverges where the runtime semantics really differ.
    internal static partial class PortCompat
    {
        internal static bool IsWindows =>
#if MONO
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
#else
            OperatingSystem.IsWindows();
#endif

        internal static string ToHexString(byte[] bytes)
        {
#if MONO
            return BitConverter.ToString(bytes).Replace("-", "");
#else
            return Convert.ToHexString(bytes);
#endif
        }

        internal static byte[] Sha256(byte[] data)
        {
#if MONO
            using var sha = SHA256.Create();
            return sha.ComputeHash(data);
#else
            // The IL2CPP build keeps the .NET 6 API; fully qualified because the
            // using directives above are inside the MONO block.
            return System.Security.Cryptography.SHA256.HashData(data);
#endif
        }

        internal static int GetRandomInt32(int fromInclusive, int toExclusive)
        {
#if MONO
            using var rng = RandomNumberGenerator.Create();
            // Rejection sampling to stay uniform for small ranges.
            uint range = (uint)(toExclusive - fromInclusive);
            if (range == 0) return fromInclusive;
            uint limit = uint.MaxValue - (uint.MaxValue % range);
            var buffer = new byte[4];
            while (true)
            {
                rng.GetBytes(buffer);
                uint value = BitConverter.ToUInt32(buffer, 0);
                if (value < limit) return fromInclusive + (int)(value % range);
            }
#else
            return System.Security.Cryptography.RandomNumberGenerator.GetInt32(fromInclusive, toExclusive);
#endif
        }

        internal static void KillProcessTree(System.Diagnostics.Process process)
        {
#if MONO
            try { process.Kill(); } catch { }
#else
            try { process.Kill(true); } catch { }
#endif
        }
    }
}

// IL2CPP-only counterpart of MonoProcessCompat.AddArgument (the Mono implementation
// above appends quoted arguments to ProcessStartInfo.Arguments because net472 has no
// ArgumentList). The ported call sites use psi.AddArgument(...) on both targets.
#if !MONO
namespace System.Diagnostics
{
    internal static class MonoDualProcessCompat
    {
        public static void AddArgument(this ProcessStartInfo startInfo, string argument)
        {
            if (startInfo == null) throw new ArgumentNullException(nameof(startInfo));
            if (argument == null) throw new ArgumentNullException(nameof(argument));
            startInfo.ArgumentList.Add(argument);
        }
    }
}
#endif
