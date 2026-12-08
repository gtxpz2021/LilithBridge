using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace LilithBridge;

internal sealed class DesktopIconPoint
{
    public int Index { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
}

internal sealed class NudgedIconRecord
{
    public int Index { get; set; }
    public int OriginalX { get; set; }
    public int OriginalY { get; set; }
    public int NudgedX { get; set; }
    public int NudgedY { get; set; }
}

internal sealed class IconNudgeSnapshot
{
    public DateTimeOffset CapturedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public List<NudgedIconRecord> Icons { get; set; } = new();
}

internal sealed record IconNudgeOutcome(
    bool Ok,
    string Status,
    string Error,
    IReadOnlyList<NudgedIconRecord> Icons);

internal sealed class DesktopArrangeSnapshot
{
    public int IconCount { get; init; }
    public int OriginX { get; init; }
    public int OriginY { get; init; }
    public List<DesktopIconPoint> Positions { get; init; } = new();
    public DesktopArrangeNativeState? NativeState { get; init; }
}

internal sealed class DesktopArrangeResult
{
    public bool Ok { get; init; }
    public bool DryRun { get; init; }
    public string Error { get; init; } = "";
    public string Method { get; init; } = "grid";
    public string Detail { get; init; } = "";
    public DesktopArrangeSnapshot? Before { get; init; }
    public DesktopArrangeSnapshot? After { get; init; }
}

internal static class DesktopArrangeService
{
    private const uint LvmGetItemCount = 0x1004;
    private const uint LvmSetItemPosition32 = 0x1031;
    private const uint SmtoAbortIfHung = 0x0002;
    private const uint TimeoutMs = 2000;

    private static IconNudgeSnapshot? _lastNudgeSnapshot;

    /// <summary>
    /// Pure geometry planner for lightweight single-icon nudging.
    /// Finds 1..2 desktop icons overlapping characterRect and places them in the nearest
    /// open desktop slot just outside characterRect. If 0 icons overlap, honestly returns
    /// status = "no_icon_overlapping" with an empty list.
    /// </summary>
    public static IconNudgeOutcome PlanOverlappingIconNudge(
        IReadOnlyList<DesktopIconPoint>? allIcons,
        DesktopRect characterRect,
        DesktopRect monitorBounds,
        int maxIcons = 2,
        int iconSize = 76,
        int gridStep = 96)
    {
        if (allIcons == null || allIcons.Count == 0 || !characterRect.IsValid || !monitorBounds.IsValid)
            return new IconNudgeOutcome(true, "no_icon_overlapping", "", Array.Empty<NudgedIconRecord>());

        int cap = Math.Clamp(maxIcons, 1, 2);
        var overlapping = new List<DesktopIconPoint>();
        foreach (DesktopIconPoint icon in allIcons)
        {
            var iconRect = new DesktopRect(icon.X, icon.Y, icon.X + iconSize, icon.Y + iconSize);
            if (characterRect.Intersects(iconRect))
                overlapping.Add(icon);
        }

        if (overlapping.Count == 0)
            return new IconNudgeOutcome(true, "no_icon_overlapping", "", Array.Empty<NudgedIconRecord>());

        // Sort closest to character center first so we nudge the most face-blocking icon(s).
        overlapping.Sort((a, b) =>
        {
            int da = (a.X + iconSize / 2 - characterRect.CenterX) * (a.X + iconSize / 2 - characterRect.CenterX)
                   + (a.Y + iconSize / 2 - characterRect.CenterY) * (a.Y + iconSize / 2 - characterRect.CenterY);
            int db = (b.X + iconSize / 2 - characterRect.CenterX) * (b.X + iconSize / 2 - characterRect.CenterX)
                   + (b.Y + iconSize / 2 - characterRect.CenterY) * (b.Y + iconSize / 2 - characterRect.CenterY);
            return da.CompareTo(db);
        });

        var occupied = new List<(int X, int Y)>(allIcons.Count + cap);
        foreach (DesktopIconPoint p in allIcons)
            occupied.Add((p.X, p.Y));

        var planned = new List<NudgedIconRecord>(cap);
        int margin = 16;
        int minX = monitorBounds.Left + margin;
        int maxX = Math.Max(minX, monitorBounds.Right - iconSize - margin);
        int minY = monitorBounds.Top + margin;
        int maxY = Math.Max(minY, monitorBounds.Bottom - iconSize - margin);

        for (int i = 0; i < Math.Min(cap, overlapping.Count); i++)
        {
            DesktopIconPoint icon = overlapping[i];
            if (!TryFindOpenSlotOutside(icon, characterRect, minX, maxX, minY, maxY, iconSize, gridStep, occupied, out int nx, out int ny))
                continue;
            occupied.Add((nx, ny));
            planned.Add(new NudgedIconRecord
            {
                Index = icon.Index,
                OriginalX = icon.X,
                OriginalY = icon.Y,
                NudgedX = nx,
                NudgedY = ny
            });
        }

        if (planned.Count == 0)
            return new IconNudgeOutcome(true, "no_space_to_nudge", "", Array.Empty<NudgedIconRecord>());

        return new IconNudgeOutcome(true, "planned", "", planned);
    }

    private static bool TryFindOpenSlotOutside(
        DesktopIconPoint icon,
        DesktopRect characterRect,
        int minX, int maxX, int minY, int maxY,
        int iconSize, int gridStep,
        List<(int X, int Y)> occupied,
        out int targetX, out int targetY)
    {
        targetX = icon.X;
        targetY = icon.Y;

        int leftEdge = characterRect.Left - iconSize - 20;
        int rightEdge = characterRect.Right + 20;
        int topEdge = characterRect.Top - iconSize - 20;
        int bottomEdge = characterRect.Bottom + 20;

        var candidates = new List<(int X, int Y)>();
        for (int ring = 0; ring < 4; ring++)
        {
            int shift = ring * gridStep;
            candidates.Add((leftEdge - shift, icon.Y));
            candidates.Add((rightEdge + shift, icon.Y));
            candidates.Add((leftEdge - shift, icon.Y - gridStep));
            candidates.Add((leftEdge - shift, icon.Y + gridStep));
            candidates.Add((rightEdge + shift, icon.Y - gridStep));
            candidates.Add((rightEdge + shift, icon.Y + gridStep));
            candidates.Add((icon.X, topEdge - shift));
            candidates.Add((icon.X, bottomEdge + shift));
        }

        long bestDist = long.MaxValue;
        bool found = false;
        foreach (var (rawX, rawY) in candidates)
        {
            int cx = Math.Clamp(rawX, minX, maxX);
            int cy = Math.Clamp(rawY, minY, maxY);
            var candRect = new DesktopRect(cx, cy, cx + iconSize, cy + iconSize);
            if (characterRect.Intersects(candRect))
                continue;
            bool collides = false;
            foreach (var (ox, oy) in occupied)
            {
                if (Math.Abs(ox - cx) < iconSize - 8 && Math.Abs(oy - cy) < iconSize - 8)
                {
                    collides = true;
                    break;
                }
            }
            if (collides) continue;
            long dx = cx - icon.X;
            long dy = cy - icon.Y;
            long dist = dx * dx + dy * dy;
            if (dist < bestDist)
            {
                bestDist = dist;
                targetX = cx;
                targetY = cy;
                found = true;
            }
        }
        return found;
    }

    public static IconNudgeOutcome NudgeOverlappingCharacterIcon(
        BridgeConfig config,
        DesktopRect characterRect,
        DesktopRect monitorBounds,
        string snapshotFilePath)
    {
        DesktopArrangeSnapshot? before = ReadSnapshot(config, out string error, captureNativeState: false);
        if (before == null)
            return new IconNudgeOutcome(false, "unavailable", error, Array.Empty<NudgedIconRecord>());

        IconNudgeOutcome plan = PlanOverlappingIconNudge(before.Positions, characterRect, monitorBounds, maxIcons: 2);
        if (plan.Status != "planned" || plan.Icons.Count == 0)
            return plan;

        IntPtr listView = FindListView();
        if (listView == IntPtr.Zero)
            return new IconNudgeOutcome(false, "unavailable", "desktop icon list window not found", Array.Empty<NudgedIconRecord>());

        var targets = plan.Icons.Select(r => new DesktopIconPoint { Index = r.Index, X = r.NudgedX, Y = r.NudgedY }).ToList();
        if (!WritePositions(listView, targets, out string writeError))
            return new IconNudgeOutcome(false, "write_failed", writeError, Array.Empty<NudgedIconRecord>());

        var snapshot = new IconNudgeSnapshot
        {
            CapturedAtUtc = DateTimeOffset.UtcNow,
            Icons = plan.Icons.ToList()
        };
        _lastNudgeSnapshot = snapshot;
        SaveNudgeSnapshot(snapshotFilePath, snapshot);
        return new IconNudgeOutcome(true, "nudged", "", plan.Icons);
    }

    public static IconNudgeOutcome RestoreNudgedIcons(string snapshotFilePath)
    {
        IconNudgeSnapshot? snapshot = _lastNudgeSnapshot ?? LoadNudgeSnapshot(snapshotFilePath);
        if (snapshot == null || snapshot.Icons.Count == 0)
            return new IconNudgeOutcome(true, "nothing_to_restore", "", Array.Empty<NudgedIconRecord>());

        IntPtr listView = FindListView();
        if (listView == IntPtr.Zero)
            return new IconNudgeOutcome(false, "unavailable", "desktop icon list window not found", Array.Empty<NudgedIconRecord>());

        var original = snapshot.Icons.Select(r => new DesktopIconPoint { Index = r.Index, X = r.OriginalX, Y = r.OriginalY }).ToList();
        if (!WritePositions(listView, original, out string writeError))
            return new IconNudgeOutcome(false, "write_failed", writeError, Array.Empty<NudgedIconRecord>());

        _lastNudgeSnapshot = null;
        try { if (!string.IsNullOrWhiteSpace(snapshotFilePath) && File.Exists(snapshotFilePath)) File.Delete(snapshotFilePath); } catch { }
        return new IconNudgeOutcome(true, "restored", "", snapshot.Icons);
    }

    internal static void SaveNudgeSnapshot(string path, IconNudgeSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, DialogueMaterialEnvelope.DataJson), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    internal static IconNudgeSnapshot? LoadNudgeSnapshot(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<IconNudgeSnapshot>(File.ReadAllText(path, Encoding.UTF8)); }
        catch { return null; }
    }

    public static DesktopArrangeResult Inspect(BridgeConfig config)
    {
        DesktopArrangeSnapshot? snapshot = ReadSnapshot(config, out string error);
        if (snapshot == null)
            return new DesktopArrangeResult { Error = error };
        return new DesktopArrangeResult
        {
            Ok = true,
            DryRun = true,
            Before = snapshot
        };
    }

    public static DesktopArrangeResult Arrange(BridgeConfig config)
    {
        DesktopArrangeSnapshot? before = ReadSnapshot(config, out string error, true);
        if (before == null)
            return new DesktopArrangeResult { Error = error };

        string sortMode = NormalizeSort(config.DesktopArrangeSort);
        if (config.DesktopArrangeDryRun)
        {
            if (sortMode == "item_type")
            {
                return new DesktopArrangeResult
                {
                    Ok = true,
                    DryRun = true,
                    Method = "native_item_type",
                    Detail = "read-only native Windows category sort inspection",
                    Before = before
                };
            }

            List<DesktopIconPoint> dryTargets = BuildGrid(before, config);
            return new DesktopArrangeResult
            {
                Ok = true,
                DryRun = true,
                Method = "grid",
                Before = before,
                After = new DesktopArrangeSnapshot
                {
                    IconCount = before.IconCount,
                    OriginX = before.OriginX,
                    OriginY = before.OriginY,
                    Positions = dryTargets
                }
            };
        }

        return sortMode == "item_type"
            ? ArrangeByNativeCategory(config, before)
            : ArrangeByGrid(config, before);
    }

    private static DesktopArrangeResult ArrangeByGrid(
        BridgeConfig config,
        DesktopArrangeSnapshot before)
    {
        List<DesktopIconPoint> targets = BuildGrid(before, config);
        IntPtr listView = FindListView();
        if (listView == IntPtr.Zero)
            return new DesktopArrangeResult { Error = "桌面图标列表窗口未找到" };

        bool applied = WritePositions(listView, targets, out string writeError);
        if (!applied)
        {
            WritePositions(listView, before.Positions, out _);
            return new DesktopArrangeResult
            {
                Error = "desktop icon position write failed, rolled back: " + writeError
            };
        }

        return new DesktopArrangeResult
        {
            Ok = true,
            Method = "grid",
            Before = before,
            After = new DesktopArrangeSnapshot
            {
                IconCount = before.IconCount,
                OriginX = before.OriginX,
                OriginY = before.OriginY,
                Positions = targets
            }
        };
    }

    private static DesktopArrangeResult ArrangeByNativeCategory(
        BridgeConfig config,
        DesktopArrangeSnapshot before)
    {
        DesktopFolderViewHandle? handle =
            DesktopFolderViewHandle.Open(out string openError);
        if (handle == null)
            return new DesktopArrangeResult
            {
                Error = "windows shell view unavailable: " + openError
            };

        try
        {
            if (!handle.SetCategorySort(out string sortError))
            {
                handle.RestoreNativeState(before.NativeState, out _);
                return new DesktopArrangeResult { Error = sortError };
            }

            Thread.Sleep(250);
            if (config.DesktopArrangeNativeAutoArrange
                && !handle.RefreshNativeAutoArrange(
                    before.NativeState,
                    out string autoArrangeError))
            {
                handle.RestoreNativeState(before.NativeState, out _);
                return new DesktopArrangeResult { Error = autoArrangeError };
            }

            DesktopArrangeSnapshot? after = ReadSnapshot(config, out string afterError);
            if (after == null)
            {
                handle.RestoreNativeState(before.NativeState, out _);
                return new DesktopArrangeResult
                {
                    Error = "native sort applied but post-snapshot failed: " + afterError
                };
            }

            return new DesktopArrangeResult
            {
                Ok = true,
                Method = "native_item_type",
                Detail = "native Windows category sort by item type",
                Before = before,
                After = after
            };
        }
        finally
        {
            handle.Dispose();
        }
    }

    private static string NormalizeSort(string sort)
    {
        string normalized = (sort ?? "").Trim().ToLowerInvariant();
        return normalized is "item_type" or "type" or "category" or "native" or "current"
            ? "item_type"
            : "grid";
    }

    public static bool Undo(DesktopArrangeSnapshot snapshot, out string error)
    {
        error = "";
        if (snapshot == null || snapshot.Positions.Count == 0)
        {
            error = "没有可撤销的桌面整理记录";
            return false;
        }

        IntPtr listView = FindListView();
        if (listView == IntPtr.Zero)
        {
            error = "桌面图标列表窗口未找到";
            return false;
        }

        DesktopFolderViewHandle? nativeHandle = null;
        try
        {
            nativeHandle = DesktopFolderViewHandle.Open(out string openError);
            if (nativeHandle == null && snapshot.NativeState != null)
            {
                error = "windows shell view unavailable during undo: " + openError;
                return false;
            }

            if (nativeHandle != null)
            {
                if (snapshot.NativeState?.FlagsAvailable == true)
                {
                    if (!nativeHandle.DisableAutoArrange(out string disableError))
                    {
                        error = disableError;
                        return false;
                    }
                    Thread.Sleep(120);
                }
                else if (snapshot.NativeState == null)
                {
                    nativeHandle.DisableAutoArrange(out _);
                    Thread.Sleep(120);
                }

                if (snapshot.NativeState != null
                    && !nativeHandle.RestoreSortColumns(
                        snapshot.NativeState,
                        out string sortError))
                {
                    error = sortError;
                    return false;
                }
                Thread.Sleep(120);
            }

            if (!WritePositions(listView, snapshot.Positions, out string writeError))
            {
                error = writeError;
                return false;
            }

            if (nativeHandle != null
                && snapshot.NativeState != null
                && !nativeHandle.RestoreNativeState(
                    snapshot.NativeState,
                    out string restoreError))
            {
                error = restoreError;
                return false;
            }
            return true;
        }
        finally
        {
            nativeHandle?.Dispose();
        }
    }

    private static DesktopArrangeSnapshot? ReadSnapshot(
        BridgeConfig config,
        out string error,
        bool captureNativeState = false)
    {
        error = "";
        IntPtr listView = FindListView();
        if (listView == IntPtr.Zero)
        {
            error = "desktop icon list window not found";
            return null;
        }

        long countValue = SendMessage(listView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero).ToInt64();
        if (countValue <= 0)
        {
            error = "desktop icon count is zero";
            return null;
        }
        int count = (int)Math.Min(countValue, config.DesktopArrangeMaxIcons);
        if (count <= 0)
        {
            error = "desktop icon count is zero";
            return null;
        }

        if (!GetWindowThreadProcessId(listView, out uint processId))
        {
            error = "failed to resolve explorer process id";
            return null;
        }
        IntPtr process = OpenProcess(0x438, false, processId);
        if (process == IntPtr.Zero)
        {
            error = "failed to open explorer process";
            return null;
        }

        IntPtr remote = IntPtr.Zero;
        IntPtr local = IntPtr.Zero;
        try
        {
            remote = VirtualAllocEx(process, IntPtr.Zero, 8u, 0x3000u, 0x04u);
            if (remote == IntPtr.Zero)
            {
                error = "failed to allocate remote desktop position buffer";
                return null;
            }
            local = Marshal.AllocHGlobal(8);
            if (local == IntPtr.Zero)
            {
                error = "failed to allocate local desktop position buffer";
                return null;
            }
            var positions = new List<DesktopIconPoint>(count);
            for (int i = 0; i < count; i++)
            {
                IntPtr result = SendMessage(listView, 0x1010u, (IntPtr)i, remote);
                if (result == IntPtr.Zero)
                {
                    error = "LVM_GETITEMPOSITION failed for icon " + i;
                    return null;
                }
                if (!ReadProcessMemory(process, remote, local, 8u, out _))
                {
                    error = "ReadProcessMemory failed for icon " + i;
                    return null;
                }
                byte[] bytes = new byte[8];
                Marshal.Copy(local, bytes, 0, 8);
                int first = BitConverter.ToInt32(bytes, 0);
                int second = BitConverter.ToInt32(bytes, 4);
                long packed = ((long)first << 32) | (uint)second;
                int x = (int)(packed >> 32);
                int y = (int)(packed & 0xFFFFFFFFL);
                positions.Add(new DesktopIconPoint { Index = i, X = x, Y = y });
            }
            int originX = int.MaxValue;
            int originY = int.MaxValue;
            foreach (DesktopIconPoint item in positions)
            {
                originX = Math.Min(originX, item.X);
                originY = Math.Min(originY, item.Y);
            }
            if (originX == int.MaxValue) originX = 0;
            if (originY == int.MaxValue) originY = 0;
            DesktopArrangeNativeState? nativeState = null;
            if (captureNativeState)
            {
                DesktopFolderViewHandle? nativeHandle =
                    DesktopFolderViewHandle.Open(out _);
                if (nativeHandle != null)
                {
                    try
                    {
                        nativeState = nativeHandle.CaptureState();
                    }
                    finally
                    {
                        nativeHandle.Dispose();
                    }
                }
            }
            return new DesktopArrangeSnapshot
            {
                IconCount = count,
                OriginX = originX,
                OriginY = originY,
                Positions = positions,
                NativeState = nativeState
            };
        }
        catch (Exception exception)
        {
            error = "desktop snapshot read failed: " + exception.Message;
            return null;
        }
        finally
        {
            if (local != IntPtr.Zero)
                Marshal.FreeHGlobal(local);
            if (remote != IntPtr.Zero)
                VirtualFreeEx(process, remote, 0u, 0x8000u);
            CloseHandle(process);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(
        IntPtr process,
        IntPtr address,
        uint size,
        uint allocationType,
        uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr process,
        IntPtr address,
        IntPtr buffer,
        uint size,
        out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(
        IntPtr process,
        IntPtr address,
        IntPtr buffer,
        uint size,
        out IntPtr bytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(
        IntPtr process,
        IntPtr address,
        uint size,
        uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static List<DesktopIconPoint> BuildGrid(
        DesktopArrangeSnapshot snapshot,
        BridgeConfig config)
    {
        int columns = Math.Clamp(config.DesktopArrangeColumns, 1, Math.Max(1, snapshot.IconCount));
        int spacing = Math.Clamp(config.DesktopArrangeSpacing, 32, 256);
        int margin = 8;
        var targets = new List<DesktopIconPoint>(snapshot.IconCount);
        for (int i = 0; i < snapshot.IconCount; i++)
        {
            int row = i / columns;
            int column = i % columns;
            targets.Add(new DesktopIconPoint
            {
                Index = i,
                X = snapshot.OriginX + margin + column * spacing,
                Y = snapshot.OriginY + margin + row * spacing
            });
        }
        return targets;
    }

    private static bool WritePositions(
        IntPtr listView,
        List<DesktopIconPoint> positions,
        out string error)
    {
        error = "";
        if (!GetWindowThreadProcessId(listView, out uint processId))
        {
            error = "GetWindowThreadProcessId failed";
            return false;
        }
        IntPtr process = OpenProcess(0x438, false, processId);
        if (process == IntPtr.Zero)
        {
            error = "OpenProcess failed";
            return false;
        }
        IntPtr remote = VirtualAllocEx(process, IntPtr.Zero, 8u, 0x3000u, 0x04u);
        IntPtr local = Marshal.AllocHGlobal(8);
        try
        {
            if (remote == IntPtr.Zero || local == IntPtr.Zero)
            {
                error = "remote or local desktop position buffer allocation failed";
                return false;
            }
            foreach (DesktopIconPoint position in positions)
            {
                var point = new Point { X = position.X, Y = position.Y };
                Marshal.StructureToPtr(point, local, false);
                if (!WriteProcessMemory(process, remote, local, 8u, out _))
                {
                    error = "WriteProcessMemory failed at icon " + position.Index;
                    return false;
                }
                IntPtr result = SendMessage(
                    listView,
                    LvmSetItemPosition32,
                    (IntPtr)position.Index,
                    remote);
                if (result == IntPtr.Zero)
                {
                    error = "LVM_SETITEMPOSITION32 failed at icon " + position.Index;
                    return false;
                }
            }
            return true;
        }
        finally
        {
            if (local != IntPtr.Zero)
                Marshal.FreeHGlobal(local);
            if (remote != IntPtr.Zero)
                VirtualFreeEx(process, remote, 0u, 0x8000u);
            CloseHandle(process);
        }
    }

    private static IntPtr FindListView()
    {
        try
        {
            IntPtr native = DesktopIconCounter.FindDesktopListView();
            if (native != IntPtr.Zero)
                return native;
        }
        catch
        {
            // Fall through to the managed implementation.
        }

        IntPtr progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero)
            progman = FindWindow("WorkerW", null);
        if (progman == IntPtr.Zero)
            return IntPtr.Zero;

        IntPtr defView = FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (defView == IntPtr.Zero)
        {
            IntPtr worker = IntPtr.Zero;
            while ((worker = FindWindowEx(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero)
            {
                defView = FindWindowEx(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero)
                    break;
            }
        }
        if (defView == IntPtr.Zero)
            return IntPtr.Zero;
        return FindWindowEx(defView, IntPtr.Zero, "SysListView32", null);
    }

    private static IntPtr SendMessage(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        IntPtr result = IntPtr.Zero;
        SendMessageTimeout(
            hWnd,
            message,
            wParam,
            lParam,
            SmtoAbortIfHung,
            TimeoutMs,
            out result);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(
        IntPtr parent,
        IntPtr childAfter,
        string? className,
        string? windowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        uint flags,
        uint timeout,
        out IntPtr result);
}
