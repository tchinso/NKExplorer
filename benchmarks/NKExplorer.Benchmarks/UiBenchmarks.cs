using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using NKExplorer.Core;
using NKExplorer.Media;
using NKExplorer.UI;

namespace NKExplorer.Benchmarks;

internal static class UiBenchmarks
{
    internal static int Run(int count, int iterations)
    {
        Console.WriteLine($"== Synthetic UI benchmark: {count:N0} items, {iterations} iterations ==");
        Console.WriteLine($"CPU logical={Environment.ProcessorCount}, Vector128={System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated}, " +
            $"Vector256={System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated}");
        FileEntry[] entries = SyntheticData.Create(count);
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                NKExplorer.Program.BuildAvaloniaApp().SetupWithoutStarting();
                _ = Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    try
                    {
                        completion.TrySetResult(await MeasureUiAsync(entries, iterations));
                    }
                    catch (Exception error)
                    {
                        completion.TrySetException(error);
                    }
                    finally
                    {
                        lifetime.Cancel();
                    }
                });
                try { Dispatcher.UIThread.MainLoop(lifetime.Token); }
                catch (OperationCanceledException) { }
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        }) { IsBackground = true, Name = "NKExplorer UI benchmark" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task.GetAwaiter().GetResult();
    }

    private static async Task<int> MeasureUiAsync(FileEntry[] entries, int iterations)
    {
        PreviewImageCache.ShellRequestsDisabledForTests = true;
        using var cache = new PreviewImageCache(1, new PreviewBitmapStore(256));
        var view = new ExplorerView { Cache = cache };
        var window = new Window
        {
            Width = 1180, Height = 760, ShowInTaskbar = false,
            Content = view
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            List<EntryPreview>? previews = null;
            MeasureUi("preview creation (all rows)", () =>
            {
                previews = new List<EntryPreview>(entries.Length);
                foreach (FileEntry entry in entries) previews.Add(new EntryPreview(entry, cache));
                return previews;
            }, result => result.Count == entries.Length, iterations, result => $"{result.Count:N0} previews");

            int generation = 0;
            MeasureUi("view SetEntries (lazy details)", () =>
            {
                var lazy = new PreviewEntryList(entries, cache, null, null, ++generation);
                view.SetEntries(lazy);
                Dispatcher.UIThread.RunJobs();
                return lazy;
            }, result => result.Count == entries.Length && result.CreatedCount < 1000, Math.Max(3, iterations / 2),
                result => $"{result.Count:N0} entries, realized {view.Items.GetRealizedContainers().Count()}, previews {result.CreatedCount:N0}");

            MeasureUi("tile toggle + lazy SetEntries", () =>
            {
                view.SetTileView(true);
                Dispatcher.UIThread.RunJobs();
                var lazy = new PreviewEntryList(entries, cache, null, null, ++generation);
                view.SetEntries(lazy);
                Dispatcher.UIThread.RunJobs();
                view.SetTileView(false);
                Dispatcher.UIThread.RunJobs();
                return lazy;
            }, result => result.CreatedCount < 1000 && view.AllEntries.Count == entries.Length, Math.Max(3, iterations / 2),
                result => $"{result.Count:N0} entries, realized {view.Items.GetRealizedContainers().Count()}, previews {result.CreatedCount:N0}");

            // Same installed list for every iteration: only view switching and width changes are measured.
            var resizeList = new PreviewEntryList(entries, cache, null, null, ++generation);
            view.SetEntries(resizeList);
            Dispatcher.UIThread.RunJobs();
            int resizePreviews = 0;
            MeasureUi("tile toggle + width resize (same list)", () =>
            {
                view.SetTileView(true);
                Dispatcher.UIThread.RunJobs();
                double original = window.Width;
                window.Width = 640;
                Dispatcher.UIThread.RunJobs();
                window.Width = original;
                Dispatcher.UIThread.RunJobs();
                view.SetTileView(false);
                Dispatcher.UIThread.RunJobs();
                resizePreviews = resizeList.CreatedCount;
                return resizeList;
            }, result => result.CreatedCount < 2000, Math.Max(3, iterations / 2),
                result => $"width 1180->640->1180, previews {resizePreviews:N0}, same list");

            foreach (int size in new[] { 20, 112, 256 })
            {
                using Bitmap fixture = CreateBitmap(size);
                MeasureUi($"ImageConversion PNG {size}px", () =>
                {
                    var bitmap = ImageConversion.ToAvalonia(fixture);
                    return bitmap;
                }, result =>
                {
                    bool ok = result.PixelSize.Width == size && result.PixelSize.Height == size;
                    result.Dispose();
                    return ok;
                }, iterations, _ => $"{size}x{size} RGBA via PNG");

                var raw = new ThumbnailPixels(new byte[size * size * 4], size, size, false);
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int offset = (y * size + x) * 4;
                    byte alpha = (byte)((x + y) % 4 == 0 ? 0 : 128 + (x * 127 / Math.Max(1, size - 1)));
                    raw.Pixels[offset] = (byte)(x * 255 / Math.Max(1, size - 1));
                    raw.Pixels[offset + 1] = (byte)(y * 255 / Math.Max(1, size - 1));
                    raw.Pixels[offset + 2] = 128;
                    raw.Pixels[offset + 3] = alpha;
                }
                MeasureUi($"ImageConversion pixels {size}px", () => ImageConversion.ToAvalonia(raw), result =>
                {
                    bool ok = result.PixelSize.Width == size && result.PixelSize.Height == size;
                    result.Dispose();
                    return ok;
                }, iterations, _ => $"{size}x{size} BGRA direct copy");
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        Console.WriteLine("UI benchmark excludes shell icon acquisition and window startup.");
        return 0;
    }

    private static void MeasureUi<T>(string name, Func<T> operation, Func<T, bool> validate, int iterations,
        Func<T, string> describe)
    {
        T warm = operation();
        if (!validate(warm)) throw new InvalidOperationException($"Validation failed for {name}.");
        string detail = describe(warm);
        var times = new double[iterations];
        long allocated = 0;
        for (int index = 0; index < iterations; index++)
        {
            Dispatcher.UIThread.RunJobs();
            long before = GC.GetTotalAllocatedBytes(precise: false);
            long start = Stopwatch.GetTimestamp();
            T result = operation();
            times[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated += GC.GetTotalAllocatedBytes(precise: false) - before;
            if (!validate(result)) throw new InvalidOperationException($"Validation failed for {name}.");
        }
        Array.Sort(times);
        double median = times[times.Length / 2];
        double p95 = times[Math.Min(times.Length - 1, (int)Math.Ceiling(times.Length * 0.95) - 1)];
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name,-44} | median {median,9:F2} ms | p95 {p95,9:F2} ms | alloc {allocated / iterations,13:N0} B/op | {detail}"));
    }

    private static Bitmap CreateBitmap(int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                byte alpha = (byte)((x + y) % 4 == 0 ? 0 : 128 + (x * 127 / Math.Max(1, size - 1)));
                bitmap.SetPixel(x, y, Color.FromArgb(alpha, (byte)(x * 255 / Math.Max(1, size - 1)), (byte)(y * 255 / Math.Max(1, size - 1)), 128));
            }
        }
        return bitmap;
    }
}
