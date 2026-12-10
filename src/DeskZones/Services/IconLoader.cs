using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeskZones.Native;

namespace DeskZones.Services;

/// <summary>
/// High-resolution shell icons (or thumbnails for pictures), cached per path in memory and on disk.
/// Extracting one from the shell takes 50–350 ms, so zones ask with <see cref="Request"/>: a cached icon
/// comes back at once (and is re-checked quietly in the background), a new one is extracted on a
/// background thread and filled in when ready. Startup used to spend ~6 s doing this one by one.
/// </summary>
public static class IconLoader
{
    private static readonly Dictionary<string, ImageSource> Cache = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Failures are remembered only briefly: the file may not exist yet (an entry whose file is being
    /// copied in, a drive that is still waking up), and a cached failure would leave its icon blank for good.
    /// </summary>
    private static readonly Dictionary<string, DateTime> Failed = new(StringComparer.OrdinalIgnoreCase);
    private static Guid _factoryIid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b");

    /// <summary>An icon on disk differed from the shell's current one (e.g. a program updated its icon).</summary>
    public static event Action<string>? Changed;

    /// <summary>Synchronous: from the caches, else extracted right now.</summary>
    public static ImageSource? Get(string path, int size = 96)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var cached = TryCached(path, size, out _);
        if (cached != null) return cached;
        if (RecentlyFailed(path)) return null;
        var image = Load(path, size);
        Store(path, image);
        if (image != null) _ = Task.Run(() => SaveToDisk(path, size, image));
        return image;
    }

    /// <summary>
    /// Asynchronous: <paramref name="done"/> runs on the UI thread, right away when the icon is cached,
    /// otherwise once a background thread has extracted it (with null when there is none).
    /// </summary>
    public static void Request(string path, Action<ImageSource?> done, int size = 96)
    {
        if (string.IsNullOrEmpty(path))
        {
            done(null);
            return;
        }
        var cached = TryCached(path, size, out bool fromDisk);
        if (cached != null)
        {
            done(cached);
            if (fromDisk) Enqueue(path, size, verify: true);
            return;
        }
        if (RecentlyFailed(path))
        {
            done(null);
            return;
        }
        if (Waiting.TryGetValue(path, out var list))
        {
            list.Add(done);
            return;
        }
        Waiting[path] = new List<Action<ImageSource?>> { done };
        Enqueue(path, size, verify: false);
    }

    private static bool RecentlyFailed(string path) =>
        Failed.TryGetValue(path, out var when) && DateTime.UtcNow - when < TimeSpan.FromSeconds(1);

    private static void Store(string path, ImageSource? image)
    {
        if (image != null)
        {
            Cache[path] = image;
            Failed.Remove(path);
        }
        else
        {
            Failed[path] = DateTime.UtcNow;
        }
    }

    // ───────── disk cache: DataDir\iconcache\<hash of path + file time + size>.png ─────────

    private static string CacheDir => System.IO.Path.Combine(ConfigStore.DataDir, "iconcache");
    private static bool _pruned;

    /// <summary>此电脑、回收站… change their icon (回收站 full / empty) without a file time to notice it by.</summary>
    private static bool DiskCacheable(string path) => !path.StartsWith("::", StringComparison.Ordinal);

    private static string? DiskFile(string path, int size)
    {
        if (!DiskCacheable(path)) return null;
        long stamp = 0;
        try
        {
            if (System.IO.File.Exists(path)) stamp = System.IO.File.GetLastWriteTimeUtc(path).Ticks;
            else if (System.IO.Directory.Exists(path)) stamp = System.IO.Directory.GetLastWriteTimeUtc(path).Ticks;
            else if (ZoneFiles.IsFilePath(path)) return null; // missing file: nothing to show from the cache
        }
        catch
        {
            return null;
        }
        var key = System.Text.Encoding.UTF8.GetBytes($"{path.ToLowerInvariant()}|{stamp}|{size}");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(key));
        return System.IO.Path.Combine(CacheDir, hash + ".png");
    }

    private static ImageSource? TryCached(string path, int size, out bool fromDisk)
    {
        fromDisk = false;
        if (Cache.TryGetValue(path, out var hit)) return hit;
        var file = DiskFile(path, size);
        if (file == null || !System.IO.File.Exists(file)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new System.IO.MemoryStream(System.IO.File.ReadAllBytes(file));
            bmp.EndInit();
            bmp.Freeze();
            Cache[path] = bmp;
            fromDisk = true;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Writes the PNG unless the same bytes are there already. Returns true when it changed.</summary>
    private static bool SaveToDisk(string path, int size, ImageSource image)
    {
        try
        {
            var file = DiskFile(path, size);
            if (file == null || image is not BitmapSource bmp) return false;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new System.IO.MemoryStream();
            encoder.Save(ms);
            var bytes = ms.ToArray();
            if (System.IO.File.Exists(file) && System.IO.File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)) return false;
            System.IO.Directory.CreateDirectory(CacheDir);
            if (!_pruned)
            {
                _pruned = true;
                var old = System.IO.Directory.GetFiles(CacheDir);
                if (old.Length > 4000) foreach (var f in old) System.IO.File.Delete(f); // a stale pile: start over
            }
            var tmp = file + "." + Environment.CurrentManagedThreadId + ".tmp";
            System.IO.File.WriteAllBytes(tmp, bytes);
            System.IO.File.Move(tmp, file, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ───────── background extraction: a few STA threads (shell icon handlers expect STA) ─────────

    private static readonly Dictionary<string, List<Action<ImageSource?>>> Waiting = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Path, int Size, bool Verify)> Jobs = new();
    private static readonly object JobsLock = new();
    private static readonly SemaphoreSlim JobsReady = new(0);
    private static System.Windows.Threading.Dispatcher? _ui;
    private static bool _started;

    private static void Enqueue(string path, int size, bool verify)
    {
        _ui ??= System.Windows.Application.Current?.Dispatcher;
        if (!_started)
        {
            _started = true;
            for (int i = 0; i < 3; i++)
            {
                var t = new Thread(Work) { IsBackground = true, Name = "icons", Priority = ThreadPriority.BelowNormal };
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
            }
        }
        lock (JobsLock)
        {
            // icons someone is waiting for go first; background re-checks go last
            if (verify) Jobs.AddLast((path, size, true));
            else Jobs.AddFirst((path, size, false));
        }
        JobsReady.Release();
    }

    private static void Work()
    {
        while (true)
        {
            JobsReady.Wait();
            (string Path, int Size, bool Verify) job;
            lock (JobsLock)
            {
                if (Jobs.Count == 0) continue;
                job = Jobs.First!.Value;
                Jobs.RemoveFirst();
            }
            if (job.Verify) Thread.Sleep(30); // stay out of the way of startup
            var image = Load(job.Path, job.Size);
            bool changed = image != null && SaveToDisk(job.Path, job.Size, image);
            var ui = _ui;
            if (ui == null) continue;
            if (job.Verify)
            {
                if (!changed) continue;
                ui.BeginInvoke(() =>
                {
                    Cache[job.Path] = image!;
                    Changed?.Invoke(job.Path);
                });
            }
            else
            {
                ui.BeginInvoke(() =>
                {
                    Store(job.Path, image);
                    if (!Waiting.Remove(job.Path, out var list)) return;
                    foreach (var done in list) done(image);
                });
            }
        }
    }

    /// <summary>
    /// The icon Explorer would give a file of this type (or a folder), for an entry whose file is gone.
    /// Built from a "simple" ID list, which needs no file on disk.
    /// </summary>
    public static ImageSource? ForType(string path, int size = 96)
    {
        var key = "type:" + System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (Cache.TryGetValue(key, out var hit)) return hit;
        IntPtr pidl = IntPtr.Zero, hbm = IntPtr.Zero;
        try
        {
            pidl = SHSimpleIDListFromPath(path);
            if (pidl == IntPtr.Zero) return null;
            if (SHCreateItemFromIDList(pidl, ref _factoryIid, out var factory) != 0) return null;
            if (factory.GetImage(new Win32.SIZE { cx = size, cy = size }, 0x4 /* SIIGBF_ICONONLY */, out hbm) != 0 || hbm == IntPtr.Zero)
                return null;
            var image = ToBitmapSource(hbm);
            if (image != null) Cache[key] = image;
            return image;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hbm != IntPtr.Zero) Win32.DeleteObject(hbm);
            if (pidl != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeCoTaskMem(pidl);
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SHSimpleIDListFromPath(string path);

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid riid,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Interface)] out Win32.IShellItemImageFactory ppv);

    public static void Forget(string path)
    {
        Cache.Remove(path);
        Failed.Remove(path);
    }

    private static ImageSource? Load(string path, int size)
    {
        IntPtr hbm = IntPtr.Zero;
        try
        {
            Win32.SHCreateItemFromParsingName(path, IntPtr.Zero, ref _factoryIid, out var factory);
            // 0 = resize to fit, thumbnail for images, icon otherwise
            if (factory.GetImage(new Win32.SIZE { cx = size, cy = size }, 0, out hbm) != 0 || hbm == IntPtr.Zero)
                return null;
            return ToBitmapSource(hbm);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hbm != IntPtr.Zero) Win32.DeleteObject(hbm);
        }
    }

    private static BitmapSource? ToBitmapSource(IntPtr hbm)
    {
        if (Win32.GetObject(hbm, System.Runtime.InteropServices.Marshal.SizeOf<Win32.BITMAP>(), out var bm) == 0)
            return null;
        int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
        var header = new Win32.BITMAPINFOHEADER
        {
            biSize = 40,
            biWidth = w,
            biHeight = -h, // top-down rows
            biPlanes = 1,
            biBitCount = 32,
        };
        var pixels = new byte[w * h * 4];
        var hdc = Win32.GetDC(IntPtr.Zero);
        try
        {
            if (Win32.GetDIBits(hdc, hbm, 0, (uint)h, pixels, ref header, 0) == 0) return null;
        }
        finally
        {
            Win32.ReleaseDC(IntPtr.Zero, hdc);
        }

        // Old 24-bit icons come back with an all-zero alpha channel: treat them as opaque.
        bool hasAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0) { hasAlpha = true; break; }
        }
        if (!hasAlpha)
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;

        var source = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
        source.Freeze();
        return source;
    }
}
