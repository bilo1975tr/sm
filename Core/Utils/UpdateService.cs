using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using StreamMesh.Core.Media;
using StreamMesh.Core.Network;

namespace StreamMesh.Core.Utils
{
    public class UpdateService
    {
        private const string REMOTE_VERSION_URL = "https://raw.githubusercontent.com/bilo1975tr/sm/refs/heads/main/version.txt";
        private const string GITHUB_REPO_TAG_API = "https://api.github.com/repos/bilo1975tr/sm/releases/tags/v";

        public static event Action<string>? OnVersionUpdated;

        public static string GetCurrentVersion()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string vPath = Path.Combine(baseDir, "version.txt");

                if (!File.Exists(vPath))
                {
                    vPath = "version.txt";
                }

                if (File.Exists(vPath))
                {
                    string content = File.ReadAllText(vPath).Trim();
                    if (!string.IsNullOrWhiteSpace(content))
                    {
                        string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        if (lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0]))
                        {
                            return lines[0].Trim().TrimStart('v', 'V');
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("UpdateService: GetCurrentVersion error", ex);
            }

            var asmVer = typeof(UpdateService).Assembly.GetName().Version;
            return asmVer != null ? $"{asmVer.Major}.{asmVer.Minor}.{asmVer.Build}" : "0.1.28";
        }

        public async Task<(bool HasUpdate, string RemoteVersion)> CheckForUpdateAsync()
        {
            try
            {
                string currentVersionStr = GetCurrentVersion();
                string remoteVersionStr = "";

                try
                {
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                    using var response = await MediaHttpClient.Client.GetAsync(REMOTE_VERSION_URL, cts.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        string content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        string[] lines = content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        if (lines.Length > 0) remoteVersionStr = lines[0].Trim();
                    }
                }
                catch { }

                if (string.IsNullOrWhiteSpace(remoteVersionStr))
                {
                    return (false, currentVersionStr);
                }

                string cleanLocal = currentVersionStr.TrimStart('v', 'V');
                string cleanRemote = remoteVersionStr.TrimStart('v', 'V');

                if (Version.TryParse(cleanLocal, out Version? vLocal) && Version.TryParse(cleanRemote, out Version? vRemote))
                {
                    if (vRemote > vLocal)
                    {
                        return (true, remoteVersionStr);
                    }
                }
                else if (!string.Equals(cleanLocal, cleanRemote, StringComparison.OrdinalIgnoreCase))
                {
                    return (true, remoteVersionStr);
                }
            }
            catch (Exception ex)
            {
                LogService.LogError("UpdateService: CheckForUpdateAsync error", ex);
            }

            return (false, GetCurrentVersion());
        }

        public async Task<(string? downloadUrl, string? fileName)> GetLatestReleaseAssetAsync(string targetVersion)
        {
            string cleanTargetVersion = targetVersion.TrimStart('v', 'V').Trim();
            string expectedExeName = $"StreamMesh-Setup-v{cleanTargetVersion}.exe";
            string fallbackUrl = $"https://github.com/bilo1975tr/sm/releases/download/v{cleanTargetVersion}/{expectedExeName}";

            try
            {
                string tagApiUrl = GITHUB_REPO_TAG_API + cleanTargetVersion;
                using var request = new HttpRequestMessage(HttpMethod.Get, tagApiUrl);
                request.Headers.Add("User-Agent", "StreamMesh-Updater");
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var response = await MediaHttpClient.Client.SendAsync(request, cts.Token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
                    string cleanTagName = tagName.TrimStart('v', 'V').Trim();

                    // MUST verify tag_name matches target version
                    if (string.Equals(cleanTagName, cleanTargetVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                        {
                            string? installerUrl = null;
                            string? installerName = null;
                            string? zipUrl = null;
                            string? zipName = null;

                            foreach (var asset in assets.EnumerateArray())
                            {
                                string name = asset.GetProperty("name").GetString() ?? "";
                                string url = asset.GetProperty("browser_download_url").GetString() ?? "";

                                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                                {
                                    // Ensure asset file name matches target version if version is present in name
                                    if (name.Contains("v0.") || name.Contains("v1.") || name.Contains("v2."))
                                    {
                                        if (!name.Contains(cleanTargetVersion, StringComparison.OrdinalIgnoreCase))
                                        {
                                            LogService.LogWarning($"UpdateService: Skipping asset '{name}' because version does not match target '{cleanTargetVersion}'.");
                                            continue;
                                        }
                                    }

                                    installerUrl = url;
                                    installerName = name;
                                    break;
                                }
                                else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (name.Contains("v0.") || name.Contains("v1.") || name.Contains("v2."))
                                    {
                                        if (!name.Contains(cleanTargetVersion, StringComparison.OrdinalIgnoreCase))
                                        {
                                            continue;
                                        }
                                    }
                                    zipUrl = url;
                                    zipName = name;
                                }
                            }

                            if (!string.IsNullOrEmpty(installerUrl)) return (installerUrl, installerName);
                            if (!string.IsNullOrEmpty(zipUrl)) return (zipUrl, zipName);
                        }
                    }
                    else
                    {
                        LogService.LogWarning($"UpdateService: Tag mismatch. Expected v{cleanTargetVersion}, got {tagName}. Using fallback.");
                    }
                }
                else
                {
                    LogService.LogWarning($"UpdateService: GitHub Release API for tag v{cleanTargetVersion} returned status {response.StatusCode}. Using fallback URL.");
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"UpdateService: GitHub Releases API check failed: {ex.Message}");
            }

            // Fallback direct URL schema strictly matching target version
            return (fallbackUrl, expectedExeName);
        }

        public async Task<bool> DownloadAndInstallUpdateAsync(string targetVersion, Action<int, string, string?> onProgress)
        {
            try
            {
                onProgress(5, "Son yayın paketi aranıyor...", "GitHub Release bilgileri taranıyor");

                var (downloadUrl, fileName) = await GetLatestReleaseAssetAsync(targetVersion).ConfigureAwait(false);
                if (string.IsNullOrEmpty(downloadUrl))
                {
                    onProgress(0, "İndirme bağlantısı bulunamadı.", null);
                    return false;
                }

                string tempDir = Path.GetTempPath();
                string localInstallerPath = Path.Combine(tempDir, fileName ?? "StreamMesh-Setup.exe");

                onProgress(15, "İndirme başlatılıyor...", $"Dosya: {fileName}");

                using var dlCts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(10));
                using (var response = await MediaHttpClient.Client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, dlCts.Token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        LogService.LogWarning($"UpdateService: Release file not accessible ({response.StatusCode}).");
                        onProgress(0, $"Güncelleme paketi indirilemedi (HTTP {(int)response.StatusCode}).", null);
                        return false;
                    }

                    long totalBytes = response.Content.Headers.ContentLength ?? -1;

                    using (var contentStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fileStream = new FileStream(localInstallerPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        var buffer = new byte[81920];
                        long totalRead = 0;
                        int bytesRead;

                        while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                        {
                            await fileStream.WriteAsync(buffer, 0, bytesRead).ConfigureAwait(false);
                            totalRead += bytesRead;

                            if (totalBytes > 0)
                            {
                                int percent = 15 + (int)((totalRead * 75.0) / totalBytes);
                                double mbDownloaded = totalRead / (1024.0 * 1024.0);
                                double mbTotal = totalBytes / (1024.0 * 1024.0);
                                onProgress(percent, "Yeni sürüm indiriliyor...", $"{mbDownloaded:0.0} MB / {mbTotal:0.0} MB");
                            }
                            else
                            {
                                double mbDownloaded = totalRead / (1024.0 * 1024.0);
                                onProgress(50, "Yeni sürüm indiriliyor...", $"{mbDownloaded:0.0} MB indirildi");
                            }
                        }
                    }
                }

                onProgress(95, "Kurulum başlatılıyor...", "Mevcut uygulama kapatılıp yeni sürüm kurulacak");
                await Task.Delay(1000).ConfigureAwait(false);

                // Execute downloaded installer or extract portable ZIP
                if (File.Exists(localInstallerPath))
                {
                    if (localInstallerPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string extractDir = Path.Combine(tempDir, $"StreamMesh-v{targetVersion.TrimStart('v', 'V')}");
                            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                            System.IO.Compression.ZipFile.ExtractToDirectory(localInstallerPath, extractDir, overwriteFiles: true);
                            Process.Start(new ProcessStartInfo { FileName = extractDir, UseShellExecute = true });
                            onProgress(100, "Taşınabilir paket çıkarıldı.", extractDir);
                            return true;
                        }
                        catch (Exception ex)
                        {
                            LogService.LogError("UpdateService: Portable zip extraction failed", ex);
                            return false;
                        }
                    }

                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = localInstallerPath,
                            Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                            UseShellExecute = true
                        };
                        Process.Start(psi);

                        // Safely shut down the current application instance so the installer can replace files without file-lock issues
                        System.Windows.Application.Current?.Dispatcher?.Invoke(() =>
                        {
                            System.Windows.Application.Current?.Shutdown();
                        });

                        return true;
                    }
                    catch (Exception ex)
                    {
                        LogService.LogError("UpdateService: Installer launch failed", ex);
                        return false;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                LogService.LogError("UpdateService: DownloadAndInstallUpdateAsync error", ex);
                onProgress(0, $"Güncelleme hatası: {ex.Message}", null);
                return false;
            }
        }

        private async Task<bool> FallbackContentUpdateAsync(Action<int, string, string?> onProgress)
        {
            try
            {
                onProgress(40, "Kanal listeleri ve sistem güncelleniyor...", "GitHub Sync");
                var gitSync = new GitHubSyncEngine();
                gitSync.OnProgress += (percent, msg) => {
                    onProgress(40 + (int)(percent * 0.4), msg, null);
                };
                await gitSync.PullFromGitHubAsync().ConfigureAwait(false);

                string currentVersion = GetCurrentVersion();
                OnVersionUpdated?.Invoke(currentVersion);

                onProgress(100, "Kanal listeleri ve içerikler eşitlendi!", "Mevcut uygulama sürümü: v" + currentVersion);
                return true;
            }
            catch (Exception ex)
            {
                LogService.LogError("UpdateService: FallbackContentUpdateAsync error", ex);
                return false;
            }
        }
    }
}
