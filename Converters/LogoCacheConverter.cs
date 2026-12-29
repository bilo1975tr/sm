using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using StreamMesh.Core.Network;
using StreamMesh.Core.Utils;

namespace StreamMesh.Converters
{
    public class LogoCacheConverter : IValueConverter
    {
        private const int MaxMemoryBitmapCacheEntries = 512;
        private const int MaxDiskCacheFiles = 2000;
        private const long MaxDiskCacheBytes = 150L * 1024 * 1024;
        private static readonly object _lruLock = new();
        private static readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Value)>> _lruMap = new(StringComparer.OrdinalIgnoreCase);
        private static readonly LinkedList<(string Key, BitmapImage Value)> _lruList = new();
        private static readonly SemaphoreSlim _downloadThrottle = new(8, 8);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _failedUrlCooldown = new(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.OrdinalIgnoreCase);
        private static int _cleanupScheduled = 0;

        private static string CacheDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh", "logos", "cache");

        public static BitmapImage? TryGetMemoryCached(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var candidates = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(s => s.Trim())
                                .Where(s => !string.IsNullOrEmpty(s));

            lock (_lruLock)
            {
                foreach (var key in candidates)
                {
                    if (_lruMap.TryGetValue(key, out var node))
                    {
                        _lruList.Remove(node);
                        _lruList.AddFirst(node);
                        return node.Value.Value;
                    }
                }
            }
            return null;
        }

        private static void CacheBitmapInMemory(string key, BitmapImage bmp)
        {
            if (string.IsNullOrWhiteSpace(key) || bmp == null || !bmp.IsFrozen) return;

            lock (_lruLock)
            {
                if (_lruMap.TryGetValue(key, out var existingNode))
                {
                    _lruList.Remove(existingNode);
                    existingNode.Value = (key, bmp);
                    _lruList.AddFirst(existingNode);
                    return;
                }

                while (_lruMap.Count >= MaxMemoryBitmapCacheEntries && _lruList.Last != null)
                {
                    var last = _lruList.Last;
                    _lruList.RemoveLast();
                    _lruMap.Remove(last.Value.Key);
                }

                var newNode = new LinkedListNode<(string Key, BitmapImage Value)>((key, bmp));
                _lruList.AddFirst(newNode);
                _lruMap[key] = newNode;
            }
        }

        public static string GetDiskCachePath(string url)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(url.Trim()));
            string hex = System.Convert.ToHexString(hash).Substring(0, 32).ToLowerInvariant();
            return Path.Combine(CacheDirectory, $"{hex}.img");
        }

        public static async Task<BitmapImage?> LoadFrozenBitmapAsync(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var candidates = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(s => s.Trim())
                                .Where(s => !string.IsNullOrEmpty(s));

            foreach (var candidate in candidates)
            {
                var bmp = await TryLoadFrozenBitmapAsync(candidate).ConfigureAwait(false);
                if (bmp != null) return bmp;
            }

            return null;
        }

        private static async Task<BitmapImage?> TryLoadFrozenBitmapAsync(string pathOrUrl)
        {
            try
            {
                var memCached = TryGetMemoryCached(pathOrUrl);
                if (memCached != null) return memCached;

                if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uriResult) &&
                    (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps))
                {
                    if (pathOrUrl.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return null;

                    if (_failedUrlCooldown.TryGetValue(pathOrUrl, out var failedUntil) && DateTime.UtcNow < failedUntil)
                    {
                        return null;
                    }

                    string cacheFile = GetDiskCachePath(pathOrUrl);
                    var fileLock = _fileLocks.GetOrAdd(cacheFile, _ => new SemaphoreSlim(1, 1));
                    await fileLock.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var secondMem = TryGetMemoryCached(pathOrUrl);
                        if (secondMem != null) return secondMem;

                        if (File.Exists(cacheFile))
                        {
                            var info = new FileInfo(cacheFile);
                            if (info.Length > 32 && (DateTime.Now - info.LastWriteTime).TotalDays < 30)
                            {
                                var cachedBmp = DecodeBytesFrozen(await File.ReadAllBytesAsync(cacheFile).ConfigureAwait(false));
                                if (cachedBmp != null)
                                {
                                    CacheBitmapInMemory(pathOrUrl, cachedBmp);
                                    return cachedBmp;
                                }
                            }
                        }

                        await _downloadThrottle.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(5000));
                            using var req = new HttpRequestMessage(HttpMethod.Get, uriResult);
                            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) StreamMesh/1.0");
                            using var resp = await MediaHttpClient.Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                            if (!resp.IsSuccessStatusCode)
                            {
                                _failedUrlCooldown[pathOrUrl] = DateTime.UtcNow.AddMinutes(15);
                                return null;
                            }

                            string contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                            if (contentType.Contains("svg", StringComparison.OrdinalIgnoreCase) ||
                                contentType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                                contentType.Contains("text", StringComparison.OrdinalIgnoreCase))
                            {
                                _failedUrlCooldown[pathOrUrl] = DateTime.UtcNow.AddMinutes(30);
                                return null;
                            }

                            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
                            if (bytes == null || bytes.Length < 32 || bytes.Length > 8 * 1024 * 1024)
                            {
                                _failedUrlCooldown[pathOrUrl] = DateTime.UtcNow.AddMinutes(15);
                                return null;
                            }

                            var bitmap = DecodeBytesFrozen(bytes);
                            if (bitmap != null)
                            {
                                try
                                {
                                    Directory.CreateDirectory(CacheDirectory);
                                    string tmpFile = cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                                    await File.WriteAllBytesAsync(tmpFile, bytes).ConfigureAwait(false);
                                    File.Move(tmpFile, cacheFile, overwrite: true);
                                    ScheduleDiskCacheCleanupOnce();
                                }
                                catch { }
                                _failedUrlCooldown.TryRemove(pathOrUrl, out _);
                                CacheBitmapInMemory(pathOrUrl, bitmap);
                                return bitmap;
                            }
                            _failedUrlCooldown[pathOrUrl] = DateTime.UtcNow.AddMinutes(15);
                            return null;
                        }
                        finally
                        {
                            _downloadThrottle.Release();
                        }
                    }
                    finally
                    {
                        fileLock.Release();
                    }
                }

                // Local / file / pack fallback (already frozen)
                var localBmp = TryLoadLocalOnlyBitmap(pathOrUrl);
                if (localBmp != null) CacheBitmapInMemory(pathOrUrl, localBmp);
                return localBmp;
            }
            catch
            {
                _failedUrlCooldown[pathOrUrl] = DateTime.UtcNow.AddMinutes(10);
                return null;
            }
        }

        private static void ScheduleDiskCacheCleanupOnce()
        {
            if (Interlocked.CompareExchange(ref _cleanupScheduled, 1, 0) != 0) return;
            _ = Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(CacheDirectory)) return;
                    var files = new DirectoryInfo(CacheDirectory)
                        .GetFiles("*.img")
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .ToList();

                    long totalBytes = 0;
                    int kept = 0;
                    foreach (var fi in files)
                    {
                        kept++;
                        totalBytes += fi.Length;
                        if (kept > MaxDiskCacheFiles || totalBytes > MaxDiskCacheBytes || (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalDays > 30)
                        {
                            try { fi.Delete(); } catch { }
                        }
                    }
                }
                catch { }
            });
        }

        private static BitmapImage? DecodeBytesFrozen(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 16) return null;
            try
            {
                using var ms = new MemoryStream(bytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.StreamSource = ms;
                bitmap.DecodePixelWidth = 360;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                if (bitmap.CanFreeze) bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string? raw = value as string;
            if (string.IsNullOrWhiteSpace(raw)) return null;

            var candidates = raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(s => s.Trim())
                                .Where(s => !string.IsNullOrEmpty(s));

            foreach (var candidate in candidates)
            {
                var bitmap = TryLoadBitmap(candidate);
                if (bitmap != null) return bitmap;
            }

            return null;
        }

        private static BitmapImage? TryLoadLocalOnlyBitmap(string pathOrUrl)
        {
            try
            {
                if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uriResult))
                {
                    if (uriResult.Scheme == "pack")
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.UriSource = uriResult;
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.EndInit();
                        if (bitmap.CanFreeze) bitmap.Freeze();
                        return bitmap;
                    }
                    else if (uriResult.Scheme == Uri.UriSchemeFile && File.Exists(uriResult.LocalPath))
                    {
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.UriSource = uriResult;
                        bitmap.DecodePixelWidth = 360;
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.EndInit();
                        if (bitmap.CanFreeze) bitmap.Freeze();
                        return bitmap;
                    }
                }

                if (File.Exists(pathOrUrl))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(Path.GetFullPath(pathOrUrl), UriKind.Absolute);
                    bitmap.DecodePixelWidth = 360;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    if (bitmap.CanFreeze) bitmap.Freeze();
                    return bitmap;
                }

                string cleanRelative = pathOrUrl.TrimStart('/', '\\');
                string localBasePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, cleanRelative);
                if (File.Exists(localBasePath))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(localBasePath, UriKind.Absolute);
                    bitmap.DecodePixelWidth = 360;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    if (bitmap.CanFreeze) bitmap.Freeze();
                    return bitmap;
                }

                string appDataLogoPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh", "logos", Path.GetFileName(cleanRelative));
                if (File.Exists(appDataLogoPath))
                {
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.UriSource = new Uri(appDataLogoPath, UriKind.Absolute);
                    bitmap.DecodePixelWidth = 360;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.EndInit();
                    if (bitmap.CanFreeze) bitmap.Freeze();
                    return bitmap;
                }
            }
            catch { }
            return null;
        }

        private BitmapImage? TryLoadBitmap(string pathOrUrl)
        {
            try
            {
                var memCached = TryGetMemoryCached(pathOrUrl);
                if (memCached != null) return memCached;

                if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uriResult) &&
                    (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps))
                {
                    if (pathOrUrl.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return null;

                    string cacheFile = GetDiskCachePath(pathOrUrl);
                    if (File.Exists(cacheFile))
                    {
                        var info = new FileInfo(cacheFile);
                        if (info.Length > 32 && (DateTime.Now - info.LastWriteTime).TotalDays < 30)
                        {
                            var bitmap = new BitmapImage();
                            bitmap.BeginInit();
                            bitmap.UriSource = new Uri(cacheFile, UriKind.Absolute);
                            bitmap.DecodePixelWidth = 360;
                            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                            bitmap.CacheOption = BitmapCacheOption.OnLoad;
                            bitmap.EndInit();
                            if (bitmap.CanFreeze) bitmap.Freeze();
                            CacheBitmapInMemory(pathOrUrl, bitmap);
                            return bitmap;
                        }
                    }

                    if (_failedUrlCooldown.TryGetValue(pathOrUrl, out var failedUntil) && DateTime.UtcNow < failedUntil)
                    {
                        return null;
                    }

                    // Single non-blocking download for XAML binding callers (avoid double-downloading via background cache fetch)
                    var netBmp = new BitmapImage();
                    netBmp.BeginInit();
                    netBmp.UriSource = uriResult;
                    netBmp.DecodePixelWidth = 360;
                    netBmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    netBmp.CacheOption = BitmapCacheOption.OnLoad;
                    netBmp.EndInit();
                    netBmp.DownloadCompleted += (_, _) =>
                    {
                        try
                        {
                            if (netBmp.CanFreeze) netBmp.Freeze();
                            CacheBitmapInMemory(pathOrUrl, netBmp);
                        }
                        catch { }
                    };
                    netBmp.DownloadFailed += (_, _) =>
                    {
                        _failedUrlCooldown[pathOrUrl] = DateTime.UtcNow.AddMinutes(15);
                    };
                    return netBmp;
                }

                var localBmp = TryLoadLocalOnlyBitmap(pathOrUrl);
                if (localBmp != null) CacheBitmapInMemory(pathOrUrl, localBmp);
                return localBmp;
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"[LogoCache] Failed to load logo from '{pathOrUrl}': {ex.Message}");
            }

            return null;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return System.Windows.Data.Binding.DoNothing;
        }
    }
}
