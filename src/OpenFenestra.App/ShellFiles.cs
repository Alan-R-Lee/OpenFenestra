using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using OpenFenestra.Core;

namespace OpenFenestra.App;

internal static class ShellFiles
{
    [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int Width, Height; }
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    { [PreserveSig] int GetImage(NativeSize size, uint flags, out nint bitmap); }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint bindContext, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory factory);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint bitmap);
    private static readonly ConcurrentDictionary<string, ImageSource> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> CacheOrder = new(); // Only accessed on the icon STA.
    private static IReadOnlyDictionary<string, DesktopEntry> _desktopNames = new Dictionary<string, DesktopEntry>(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<Task<Dispatcher>> IconDispatcher = CreateDispatcher("OpenFenestra Shell Icons");
    private static readonly Lazy<Task<Dispatcher>> ScanDispatcher = CreateDispatcher("OpenFenestra Desktop Scan");
    private static readonly Lazy<Task<Dispatcher>> OpenDispatcher = CreateDispatcher("OpenFenestra Shell Open");

    private static Lazy<Task<Dispatcher>> CreateDispatcher(string name) => new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = name };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    });

    internal static async Task<ImageSource?> IconAsync(string path, int pixels = 128, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Cache.TryGetValue(IconKey(path, pixels), out var image)) return image;
        var dispatcher = await IconDispatcher.Value.ConfigureAwait(false);
        return await dispatcher.InvokeAsync(() => ExtractIcon(path, pixels), DispatcherPriority.Background, cancellation).Task.ConfigureAwait(false);
    }
    private static string IconKey(string path, int pixels) => path + "|" + Math.Clamp(pixels, 48, 256);

    private static ImageSource? ExtractIcon(string path, int pixels)
    {
        pixels = Math.Clamp(pixels, 48, 256);
        var key = IconKey(path, pixels);
        if (Cache.TryGetValue(key, out var cached)) return cached;
        ImageSource? image = null;
        IShellItemImageFactory? factory = null;
        nint bitmap = 0;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            // ICONONLY | BIGGERSIZEOK: original icon frames, no thumbnail or GDI upscale.
            if (SHCreateItemFromParsingName(path, 0, ref iid, out factory) >= 0
                && factory.GetImage(new() { Width = pixels, Height = pixels }, 0x01 | 0x04, out bitmap) >= 0 && bitmap != 0)
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze(); image = source;
            }
        }
        catch (Exception e) when (e is COMException or ArgumentException) { Debug.WriteLine(e); }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (factory is not null) Marshal.ReleaseComObject(factory);
        }
        if (image is null)
        {
            var flags = 0x100u;
            if (!File.Exists(path) && !Directory.Exists(path) && !DesktopAssignments.IsVirtual(path)) flags |= 0x10;
            if (SHGetFileInfo(path, Directory.Exists(path) ? 0x10u : 0x80u, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) != 0 && info.Icon != 0)
            {
                try { var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); source.Freeze(); image = source; }
                finally { DestroyIcon(info.Icon); }
            }
        }
        if (image is not null && Cache.TryAdd(key, image))
        {
            CacheOrder.Enqueue(key);
            while (CacheOrder.Count > 1500) Cache.TryRemove(CacheOrder.Dequeue(), out _);
        }
        return image;
    }

    internal static IReadOnlyList<DesktopEntry> DesktopItems()
    {
        // The desktop namespace also contains navigation entries which are not
        // shown on the desktop. Enumerate the actual Explorer view instead.
        var entries = NativeDesktopShell.ReadSnapshot().Items.Select(item => new DesktopEntry(item.Path, item.Name, item.IsFolder)).ToList();
        var names = new Dictionary<string, DesktopEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries) names[entry.Path] = entry;
        Volatile.Write(ref _desktopNames, names);
        return entries;
    }

    internal static DesktopEntry Entry(DesktopEntry entry) => Volatile.Read(ref _desktopNames).TryGetValue(entry.Path, out var named) ? named : entry;

    internal static async Task<IReadOnlyList<DesktopEntry>> ScanAsync(Func<IReadOnlyList<DesktopEntry>> scan)
    {
        var dispatcher = await ScanDispatcher.Value.ConfigureAwait(false);
        return await dispatcher.InvokeAsync(scan).Task.ConfigureAwait(false);
    }

    internal static async Task OpenAsync(string path, Action<string> open, CancellationToken cancellation)
    {
        var dispatcher = await OpenDispatcher.Value.ConfigureAwait(false);
        await dispatcher.InvokeAsync(() => open(path), DispatcherPriority.Normal, cancellation).Task.ConfigureAwait(false);
    }

    internal static IReadOnlyList<DesktopEntry> DesktopItemsForCapture()
    {
        // Directory entries can arrive before Explorer publishes its updated view.
        IReadOnlyList<DesktopEntry> shell = [];
        try { shell = DesktopItems(); }
        catch (Exception error) { Debug.WriteLine(error); } // Shell startup must not block filesystem capture.
        return MergeDesktopEntries(WorkspaceController.DesktopPaths, shell);
    }

    internal static IReadOnlyList<DesktopEntry> MergeDesktopEntries(IEnumerable<string> directories, IEnumerable<DesktopEntry> shell)
    {
        var entries = new Dictionary<string, DesktopEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
            foreach (var path in FileCatalog.ReadFolder(directory)) entries[path] = FileCatalog.Entry(path);
        foreach (var entry in shell) entries[entry.Path] = entry;
        return entries.Values.ToArray();
    }

    internal static void Open(string path)
    {
        if (DesktopAssignments.IsVirtual(path))
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add("shell:" + path); Process.Start(start)?.Dispose(); return;
        }
        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException("原文件已移动或删除。", path);
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }
    internal static void Reveal(string path)
    {
        if (DesktopAssignments.IsVirtual(path)) { Open(path); return; }
        var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        start.ArgumentList.Add("/select,"); start.ArgumentList.Add(path); Process.Start(start);
    }
}
