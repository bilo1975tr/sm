using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;

namespace StreamMesh.Core.Media.Web
{
    public sealed class BrowserSolveResult
    {
        public bool Success { get; set; }
        public string Html { get; set; } = "";
        public string FinalUrl { get; set; } = "";
        public string UserAgent { get; set; } = "";
        public string CookieHeader { get; set; } = "";
        public string SolverUsed { get; set; } = "";
        public string ErrorMessage { get; set; } = "";
    }

    internal sealed class SolvedCookieRecord
    {
        public string Name { get; set; } = "";
        public string Value { get; set; } = "";
        public string Domain { get; set; } = "";
        public string Path { get; set; } = "/";
        public bool Secure { get; set; }
        public bool HttpOnly { get; set; }
    }

    internal sealed class HostClearanceEntry
    {
        public string HostKey { get; set; } = "";
        public string UserAgent { get; set; } = "";
        public string CookieHeader { get; set; } = "";
        public List<SolvedCookieRecord> Cookies { get; set; } = new();
        public DateTime SolvedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }

    /// <summary>
    /// Browser-backed Cloudflare / Bot-Protection solver layer:
    /// 1) Reuses cached per-host clearance cookies & matching User-Agent on fast HttpClient requests.
    /// 2) Queries FlareSolverr API (if running/configured, e.g. http://localhost:8191/v1).
    /// 3) Falls back to an embedded Microsoft Edge WebView2 Chromium browser (hidden off-screen first,
    ///    promoting to a temporary interactive window only if Turnstile requires human verification).
    /// </summary>
    public static class CloudflareBrowserSolver
    {
        private static readonly ConcurrentDictionary<string, HostClearanceEntry> _clearanceCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _hostLocks =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, DateTime> _hostFailureCooldown =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly HttpClient _flareHttp = new()
        {
            Timeout = TimeSpan.FromSeconds(50)
        };

        private static DateTime _flareSolverrUnavailableUntilUtc = DateTime.MinValue;
        private static CoreWebView2Environment? _sharedWebViewEnv;
        private static readonly SemaphoreSlim _envLock = new(1, 1);
        private static bool _loggedMissingWebView2;

        private static Dispatcher? _fallbackStaDispatcher;
        private static readonly object _staInitLock = new();

        public static bool IsEnabled
        {
            get
            {
                try
                {
                    if (PluginManager.Instance.GetPluginById("web_streaming_hub") is BasePlugin hub)
                        return hub.GetBool("UseCloudflareBrowserSolver", true);
                }
                catch { }
                return true;
            }
        }

        public static bool AllowInteractivePrompt
        {
            get
            {
                try
                {
                    if (PluginManager.Instance.GetPluginById("web_streaming_hub") is BasePlugin hub)
                        return hub.GetBool("AllowInteractiveCloudflarePrompt", true);
                }
                catch { }
                return true;
            }
        }

        public static string FlareSolverrEndpoint
        {
            get
            {
                try
                {
                    if (PluginManager.Instance.GetPluginById("web_streaming_hub") is BasePlugin hub)
                        return (hub.GetString("FlareSolverrEndpoint", "http://localhost:8191/v1") ?? "").Trim();
                }
                catch { }
                return "http://localhost:8191/v1";
            }
        }

        public static void ClearCache()
        {
            _clearanceCache.Clear();
            _hostFailureCooldown.Clear();
            _flareSolverrUnavailableUntilUtc = DateTime.MinValue;
        }

        public static void InvalidateHost(string? url)
        {
            string key = NormalizeHostKey(url);
            if (!string.IsNullOrEmpty(key))
            {
                _clearanceCache.TryRemove(key, out _);
            }
        }

        public static string? GetCachedUserAgent(string? url)
        {
            string key = NormalizeHostKey(url);
            if (string.IsNullOrEmpty(key)) return null;
            if (_clearanceCache.TryGetValue(key, out var entry) && entry.ExpiresAtUtc > DateTime.UtcNow)
                return string.IsNullOrWhiteSpace(entry.UserAgent) ? null : entry.UserAgent;
            return null;
        }

        public static string? GetCachedCookieHeader(string? url)
        {
            string key = NormalizeHostKey(url);
            if (string.IsNullOrEmpty(key)) return null;
            if (_clearanceCache.TryGetValue(key, out var entry) && entry.ExpiresAtUtc > DateTime.UtcNow)
                return string.IsNullOrWhiteSpace(entry.CookieHeader) ? null : entry.CookieHeader;
            return null;
        }

        public static bool HasActiveClearance(string? url)
        {
            string key = NormalizeHostKey(url);
            return !string.IsNullOrEmpty(key) &&
                   _clearanceCache.TryGetValue(key, out var entry) &&
                   entry.ExpiresAtUtc > DateTime.UtcNow;
        }

        public static void ApplyClearanceToCookieContainer(CookieContainer container, Uri targetUri)
        {
            if (container == null || targetUri == null) return;
            string key = NormalizeHostKey(targetUri.Host);
            if (string.IsNullOrEmpty(key)) return;
            if (!_clearanceCache.TryGetValue(key, out var entry) || entry.ExpiresAtUtc <= DateTime.UtcNow)
                return;

            foreach (var c in entry.Cookies)
            {
                if (string.IsNullOrWhiteSpace(c.Name)) continue;
                try
                {
                    string domain = string.IsNullOrWhiteSpace(c.Domain) ? targetUri.Host : c.Domain.Trim();
                    string path = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path;
                    var cookie = new Cookie(c.Name, c.Value ?? "", path, domain)
                    {
                        Secure = c.Secure,
                        HttpOnly = c.HttpOnly
                    };
                    container.Add(targetUri, cookie);
                }
                catch
                {
                    try
                    {
                        container.Add(targetUri, new Cookie(c.Name, c.Value ?? "", "/", targetUri.Host));
                    }
                    catch { }
                }
            }
        }

        public static bool IsBotChallengeStatus(HttpStatusCode statusCode) =>
            statusCode == HttpStatusCode.Forbidden ||
            statusCode == HttpStatusCode.TooManyRequests ||
            statusCode == HttpStatusCode.ServiceUnavailable ||
            ((int)statusCode >= 520 && (int)statusCode <= 526);

        public static bool IsCloudflareOrBotChallenge(string? html, HttpStatusCode? statusCode = null)
        {
            if (statusCode.HasValue && IsBotChallengeStatus(statusCode.Value))
            {
                if (string.IsNullOrWhiteSpace(html)) return true;
                string lowerStatusHtml = html.ToLowerInvariant();
                if (lowerStatusHtml.Contains("cloudflare") ||
                    lowerStatusHtml.Contains("cf-ray") ||
                    lowerStatusHtml.Contains("cf-browser-verification") ||
                    lowerStatusHtml.Contains("attention required") ||
                    lowerStatusHtml.Contains("just a moment") ||
                    lowerStatusHtml.Contains("bir dakika") ||
                    lowerStatusHtml.Contains("sorry, you have been blocked") ||
                    lowerStatusHtml.Contains("you are unable to access") ||
                    lowerStatusHtml.Contains("challenge-platform") ||
                    lowerStatusHtml.Contains("cf-turnstile") ||
                    lowerStatusHtml.Contains("ddos-guard"))
                {
                    return true;
                }
            }

            if (string.IsNullOrWhiteSpace(html)) return false;
            string lower = html.ToLowerInvariant();
            string titleLower = ExtractTitleLower(lower);

            if (titleLower.Contains("just a moment") ||
                titleLower.Contains("attention required! | cloudflare") ||
                titleLower.Contains("bir dakika") ||
                titleLower.Contains("ddos-guard"))
            {
                return true;
            }

            return lower.Contains("cf-browser-verification") ||
                   lower.Contains("attention required! | cloudflare") ||
                   lower.Contains("_cf_chl_opt") ||
                   lower.Contains("id=\"challenge-running\"") ||
                   lower.Contains("id='challenge-running'") ||
                   lower.Contains("id=\"challenge-form\"") ||
                   lower.Contains("id='challenge-form'") ||
                   lower.Contains("id=\"challenge-stage\"") ||
                   lower.Contains("id='challenge-stage'") ||
                   lower.Contains("id=\"cf-wrapper\"") ||
                   lower.Contains("id=\"cf-error-details\"") ||
                   lower.Contains("checking your browser before accessing") ||
                   lower.Contains("enable javascript and cookies to continue") ||
                   (lower.Contains("sorry, you have been blocked") && lower.Contains("cf-error")) ||
                   (lower.Contains("ddos-guard") && lower.Length < 15000);
        }

        private static string ExtractTitleLower(string lowerHtml)
        {
            int start = lowerHtml.IndexOf("<title", StringComparison.Ordinal);
            if (start < 0) return "";
            int gt = lowerHtml.IndexOf('>', start);
            if (gt < 0) return "";
            int end = lowerHtml.IndexOf("</title>", gt, StringComparison.Ordinal);
            if (end < 0 || end - gt > 300) return "";
            return lowerHtml.Substring(gt + 1, end - gt - 1);
        }

        private static bool IsSolvableChallengeHtml(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return false;
            string lower = html.ToLowerInvariant();
            string titleLower = ExtractTitleLower(lower);

            return titleLower.Contains("just a moment") ||
                   titleLower.Contains("bir dakika") ||
                   lower.Contains("_cf_chl_opt") ||
                   lower.Contains("cf-browser-verification") ||
                   lower.Contains("id=\"challenge-running\"") ||
                   lower.Contains("id=\"challenge-form\"") ||
                   lower.Contains("id=\"challenge-stage\"") ||
                   lower.Contains("checking your browser before accessing") ||
                   lower.Contains("enable javascript and cookies to continue");
        }

        private static bool IsHardStaticBlockHtml(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return false;
            if (IsSolvableChallengeHtml(html)) return false;
            string lower = html.ToLowerInvariant();
            return lower.Contains("sorry, you have been blocked") ||
                   lower.Contains("attention required! | cloudflare") ||
                   lower.Contains("you are unable to access") ||
                   lower.Contains("id=\"cf-error-details\"") ||
                   lower.Contains("error 1020") ||
                   lower.Contains("error 1015");
        }

        public static async Task<BrowserSolveResult> SolveUrlAsync(
            string url,
            string? referer = null,
            CookieContainer? targetCookieContainer = null,
            CancellationToken ct = default)
        {
            if (!IsEnabled)
                return new BrowserSolveResult { Success = false, ErrorMessage = "Tarayıcı tabanlı Cloudflare çözücü devre dışı." };

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return new BrowserSolveResult { Success = false, ErrorMessage = "Geçersiz URL." };

            string hostKey = NormalizeHostKey(uri.Host);
            if (_hostFailureCooldown.TryGetValue(hostKey, out var cooldownUntil) && cooldownUntil > DateTime.UtcNow)
            {
                return new BrowserSolveResult
                {
                    Success = false,
                    ErrorMessage = "Cloudflare erişim engeli (yakın zamanda başarısız olduğu için beklemede)."
                };
            }

            var hostLock = _hostLocks.GetOrAdd(hostKey, _ => new SemaphoreSlim(1, 1));
            await hostLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // If a sibling concurrent task just solved this host moments ago, test fast HttpClient with those fresh cookies first
                if (_clearanceCache.TryGetValue(hostKey, out var existing) &&
                    existing.ExpiresAtUtc > DateTime.UtcNow &&
                    (DateTime.UtcNow - existing.SolvedAtUtc).TotalSeconds < 120 &&
                    targetCookieContainer != null)
                {
                    ApplyClearanceToCookieContainer(targetCookieContainer, uri);
                    var fastCheck = await UniversalHosterResolver.FetchHtmlAsync(url, referer, 9000, ct, allowBrowserSolver: false).ConfigureAwait(false);
                    if (fastCheck.Ok && !IsCloudflareOrBotChallenge(fastCheck.Html))
                    {
                        return new BrowserSolveResult
                        {
                            Success = true,
                            Html = fastCheck.Html,
                            FinalUrl = fastCheck.FinalUrl,
                            UserAgent = existing.UserAgent,
                            CookieHeader = existing.CookieHeader,
                            SolverUsed = "CachedClearance"
                        };
                    }
                }

                if (_hostFailureCooldown.TryGetValue(hostKey, out cooldownUntil) && cooldownUntil > DateTime.UtcNow)
                {
                    return new BrowserSolveResult
                    {
                        Success = false,
                        ErrorMessage = "Cloudflare erişim engeli (bekleme süresinde)."
                    };
                }

                // Tier 1: FlareSolverr (when running locally or configured)
                string flareEndpoint = FlareSolverrEndpoint;
                if (!string.IsNullOrWhiteSpace(flareEndpoint) && DateTime.UtcNow >= _flareSolverrUnavailableUntilUtc)
                {
                    var flareRes = await TrySolveWithFlareSolverrAsync(flareEndpoint, url, targetCookieContainer, ct).ConfigureAwait(false);
                    if (flareRes.Success)
                    {
                        LogService.LogInfo($"[CloudflareSolver] Solved via FlareSolverr: {uri.Host}");
                        return flareRes;
                    }
                }

                // Tier 2: Embedded Microsoft Edge WebView2 Chromium browser
                var webViewRes = await TrySolveWithWebView2Async(url, targetCookieContainer, ct).ConfigureAwait(false);
                if (webViewRes.Success)
                {
                    LogService.LogInfo($"[CloudflareSolver] Solved via WebView2: {uri.Host}");
                    return webViewRes;
                }

                _hostFailureCooldown[hostKey] = DateTime.UtcNow.AddMinutes(3);
                return webViewRes;
            }
            finally
            {
                hostLock.Release();
            }
        }

        private static async Task<BrowserSolveResult> TrySolveWithFlareSolverrAsync(
            string endpoint,
            string url,
            CookieContainer? targetCookieContainer,
            CancellationToken ct)
        {
            try
            {
                var payload = JsonConvert.SerializeObject(new
                {
                    cmd = "request.get",
                    url,
                    maxTimeout = 45000
                });

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(48));

                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };

                using var resp = await _flareHttp.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return new BrowserSolveResult { Success = false, ErrorMessage = $"FlareSolverr HTTP {(int)resp.StatusCode}" };

                string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var obj = JObject.Parse(json);
                string status = obj["status"]?.ToString() ?? "";
                if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return new BrowserSolveResult
                    {
                        Success = false,
                        ErrorMessage = obj["message"]?.ToString() ?? "FlareSolverr başarısız."
                    };
                }

                var solution = obj["solution"] as JObject;
                string html = solution?["response"]?.ToString() ?? "";
                string finalUrl = solution?["url"]?.ToString() ?? url;
                string ua = solution?["userAgent"]?.ToString() ?? "";

                if (string.IsNullOrWhiteSpace(html) || IsCloudflareOrBotChallenge(html))
                {
                    return new BrowserSolveResult { Success = false, ErrorMessage = "FlareSolverr challenge aşamadı." };
                }

                var cookies = new List<SolvedCookieRecord>();
                if (solution?["cookies"] is JArray cookieArr)
                {
                    foreach (var c in cookieArr.OfType<JObject>())
                    {
                        string name = c["name"]?.ToString() ?? "";
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        cookies.Add(new SolvedCookieRecord
                        {
                            Name = name,
                            Value = c["value"]?.ToString() ?? "",
                            Domain = c["domain"]?.ToString() ?? "",
                            Path = c["path"]?.ToString() ?? "/",
                            Secure = c["secure"]?.Value<bool>() ?? false,
                            HttpOnly = c["httpOnly"]?.Value<bool>() ?? false
                        });
                    }
                }

                string cookieHeader = StoreClearance(finalUrl, ua, cookies, targetCookieContainer);
                return new BrowserSolveResult
                {
                    Success = true,
                    Html = html,
                    FinalUrl = finalUrl,
                    UserAgent = ua,
                    CookieHeader = cookieHeader,
                    SolverUsed = "FlareSolverr"
                };
            }
            catch (HttpRequestException)
            {
                _flareSolverrUnavailableUntilUtc = DateTime.UtcNow.AddSeconds(60);
                return new BrowserSolveResult { Success = false, ErrorMessage = "FlareSolverr erişilemiyor." };
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                _flareSolverrUnavailableUntilUtc = DateTime.UtcNow.AddSeconds(60);
                return new BrowserSolveResult { Success = false, ErrorMessage = "FlareSolverr zaman aşımı." };
            }
            catch (Exception ex)
            {
                return new BrowserSolveResult { Success = false, ErrorMessage = ex.Message };
            }
        }

        private static async Task<BrowserSolveResult> TrySolveWithWebView2Async(
            string url,
            CookieContainer? targetCookieContainer,
            CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new BrowserSolveResult { Success = false, ErrorMessage = "WebView2 yalnızca Windows üzerinde desteklenir." };
            }

            try
            {
                string? ver = CoreWebView2Environment.GetAvailableBrowserVersionString();
                if (string.IsNullOrWhiteSpace(ver))
                {
                    if (!_loggedMissingWebView2)
                    {
                        _loggedMissingWebView2 = true;
                        LogService.LogWarning("[CloudflareSolver] Microsoft Edge WebView2 Runtime bulunamadı.");
                    }
                    return new BrowserSolveResult { Success = false, ErrorMessage = "WebView2 Runtime sistemde kurulu değil." };
                }
            }
            catch (Exception ex)
            {
                if (!_loggedMissingWebView2)
                {
                    _loggedMissingWebView2 = true;
                    LogService.LogWarning($"[CloudflareSolver] WebView2 Runtime kontrol hatası: {ex.Message}");
                }
                return new BrowserSolveResult { Success = false, ErrorMessage = "WebView2 Runtime kullanılamıyor." };
            }

            var dispatcher = GetOrCreateStaDispatcher();
            if (dispatcher == null)
            {
                return new BrowserSolveResult { Success = false, ErrorMessage = "WebView2 UI Dispatcher başlatılamadı." };
            }

            var tcs = new TaskCompletionSource<BrowserSolveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var ctReg = ct.Register(() => tcs.TrySetResult(new BrowserSolveResult { Success = false, ErrorMessage = "İptal edildi." }));

            _ = dispatcher.BeginInvoke(new Action(async () =>
            {
                System.Windows.Window? hostWindow = null;
                WebView2? webView = null;
                bool userClosed = false;

                try
                {
                    var env = await GetOrCreateWebViewEnvironmentAsync();

                    webView = new WebView2
                    {
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                        VerticalAlignment = System.Windows.VerticalAlignment.Stretch
                    };

                    hostWindow = new System.Windows.Window
                    {
                        Title = "StreamMesh — Tarayıcı Doğrulaması",
                        Width = 1024,
                        Height = 768,
                        Left = -24000,
                        Top = -24000,
                        WindowStyle = System.Windows.WindowStyle.None,
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Content = webView
                    };

                    hostWindow.Closed += (_, _) => userClosed = true;
                    hostWindow.Show();

                    await webView.EnsureCoreWebView2Async(env);
                    if (webView.CoreWebView2 == null)
                    {
                        tcs.TrySetResult(new BrowserSolveResult { Success = false, ErrorMessage = "WebView2 çekirdeği başlatılamadı." });
                        return;
                    }

                    webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    webView.CoreWebView2.Settings.IsStatusBarEnabled = false;

                    bool navCompleted = false;
                    int lastNavStatus = 0;
                    webView.CoreWebView2.NavigationCompleted += (_, e) =>
                    {
                        navCompleted = true;
                        lastNavStatus = e.HttpStatusCode;
                    };
                    webView.CoreWebView2.Navigate(url);

                    var startedAt = DateTime.UtcNow;
                    bool promotedToInteractive = false;
                    bool allowInteractive = AllowInteractivePrompt;
                    int maxTotalSeconds = allowInteractive ? 45 : 14;

                    while (!ct.IsCancellationRequested && !userClosed && (DateTime.UtcNow - startedAt).TotalSeconds < maxTotalSeconds)
                    {
                        await Task.Delay(450);
                        if (userClosed || ct.IsCancellationRequested || webView.CoreWebView2 == null) break;

                        string readyState = await ExecuteScriptStringAsync(webView.CoreWebView2, "document.readyState");
                        string html = await ExecuteScriptStringAsync(webView.CoreWebView2, "document.documentElement ? document.documentElement.outerHTML : ''");
                        string currentUrl = webView.Source?.ToString() ?? url;

                        HttpStatusCode? navStatusCode = (navCompleted && lastNavStatus >= 400)
                            ? (HttpStatusCode)lastNavStatus
                            : null;
                        bool isBlockedOrChallenge = IsCloudflareOrBotChallenge(html, navStatusCode);

                        if (!isBlockedOrChallenge && html.Length > 450 &&
                            (readyState == "complete" || (readyState == "interactive" && navCompleted)))
                        {
                            string ua = await ExecuteScriptStringAsync(webView.CoreWebView2, "navigator.userAgent");
                            var rawCookies = await webView.CoreWebView2.CookieManager.GetCookiesAsync(currentUrl);
                            var cookies = rawCookies.Select(c => new SolvedCookieRecord
                            {
                                Name = c.Name,
                                Value = c.Value,
                                Domain = c.Domain,
                                Path = c.Path,
                                Secure = c.IsSecure,
                                HttpOnly = c.IsHttpOnly
                            }).ToList();

                            string cookieHeader = StoreClearance(currentUrl, ua, cookies, targetCookieContainer);
                            tcs.TrySetResult(new BrowserSolveResult
                            {
                                Success = true,
                                Html = html,
                                FinalUrl = currentUrl,
                                UserAgent = ua,
                                CookieHeader = cookieHeader,
                                SolverUsed = promotedToInteractive ? "WebView2 (Interactive)" : "WebView2"
                            });
                            return;
                        }

                        // If Cloudflare returned a hard static 1020/WAF block with no JS/Turnstile widget even inside real Edge Chromium, fail fast
                        if (navCompleted && readyState == "complete" && IsHardStaticBlockHtml(html) && (DateTime.UtcNow - startedAt).TotalSeconds >= 4.0)
                        {
                            tcs.TrySetResult(new BrowserSolveResult
                            {
                                Success = false,
                                FinalUrl = currentUrl,
                                ErrorMessage = "Cloudflare tarafından erişim engellendi (statik WAF engeli / IP kısıtlaması)."
                            });
                            return;
                        }

                        // If JS challenge / Turnstile needs user interaction after 9 seconds, show the window briefly
                        if (!promotedToInteractive && allowInteractive &&
                            (IsSolvableChallengeHtml(html) || (navStatusCode.HasValue && IsBotChallengeStatus(navStatusCode.Value))) &&
                            (DateTime.UtcNow - startedAt).TotalSeconds >= 9.0)
                        {
                            promotedToInteractive = true;
                            try
                            {
                                var work = System.Windows.SystemParameters.WorkArea;
                                hostWindow.WindowStyle = System.Windows.WindowStyle.SingleBorderWindow;
                                hostWindow.ShowInTaskbar = true;
                                hostWindow.Title = $"StreamMesh — Cloudflare Doğrulaması ({new Uri(url).Host}) • Tamamlanınca otomatik kapanır";
                                hostWindow.Left = work.Left + Math.Max(0, (work.Width - hostWindow.Width) / 2);
                                hostWindow.Top = work.Top + Math.Max(0, (work.Height - hostWindow.Height) / 2);
                                hostWindow.Activate();
                            }
                            catch { }
                        }
                    }

                    tcs.TrySetResult(new BrowserSolveResult
                    {
                        Success = false,
                        ErrorMessage = userClosed
                            ? "Cloudflare doğrulama penceresi kullanıcı tarafından kapatıldı."
                            : "Cloudflare doğrulaması zaman aşımına uğradı."
                    });
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"[CloudflareSolver] WebView2 solve error for {url}: {ex.Message}");
                    tcs.TrySetResult(new BrowserSolveResult { Success = false, ErrorMessage = ex.Message });
                }
                finally
                {
                    try { webView?.Dispose(); } catch { }
                    try { hostWindow?.Close(); } catch { }
                }
            }));

            return await tcs.Task.ConfigureAwait(false);
        }

        private static async Task<CoreWebView2Environment> GetOrCreateWebViewEnvironmentAsync()
        {
            if (_sharedWebViewEnv != null) return _sharedWebViewEnv;

            await _envLock.WaitAsync();
            try
            {
                if (_sharedWebViewEnv != null) return _sharedWebViewEnv;
                string userDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "StreamMesh",
                    "WebView2Solver");
                Directory.CreateDirectory(userDataDir);
                _sharedWebViewEnv = await CoreWebView2Environment.CreateAsync(null, userDataDir);
                return _sharedWebViewEnv;
            }
            finally
            {
                _envLock.Release();
            }
        }

        private static Dispatcher? GetOrCreateStaDispatcher()
        {
            if (System.Windows.Application.Current?.Dispatcher != null)
                return System.Windows.Application.Current.Dispatcher;

            lock (_staInitLock)
            {
                if (_fallbackStaDispatcher != null && !_fallbackStaDispatcher.HasShutdownStarted)
                    return _fallbackStaDispatcher;

                using var ready = new ManualResetEventSlim(false);
                var thread = new Thread(() =>
                {
                    _fallbackStaDispatcher = Dispatcher.CurrentDispatcher;
                    ready.Set();
                    Dispatcher.Run();
                })
                {
                    IsBackground = true,
                    Name = "StreamMesh-WebView2-STA"
                };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
                ready.Wait(5000);
                return _fallbackStaDispatcher;
            }
        }

        private static async Task<string> ExecuteScriptStringAsync(CoreWebView2 core, string script)
        {
            try
            {
                string raw = await core.ExecuteScriptAsync(script);
                if (string.IsNullOrWhiteSpace(raw) || raw == "null") return "";
                return JsonConvert.DeserializeObject<string>(raw) ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static string StoreClearance(
            string url,
            string userAgent,
            List<SolvedCookieRecord> cookies,
            CookieContainer? targetCookieContainer)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return "";

            string hostKey = NormalizeHostKey(uri.Host);
            string cookieHeader = string.Join("; ", cookies
                .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                .Select(c => $"{c.Name}={c.Value}"));

            var entry = new HostClearanceEntry
            {
                HostKey = hostKey,
                UserAgent = userAgent ?? "",
                CookieHeader = cookieHeader,
                Cookies = cookies,
                SolvedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(25)
            };

            _clearanceCache[hostKey] = entry;
            _hostFailureCooldown.TryRemove(hostKey, out _);

            if (targetCookieContainer != null)
            {
                ApplyClearanceToCookieContainer(targetCookieContainer, uri);
            }

            return cookieHeader;
        }

        public static string NormalizeHostKey(string? hostOrUrl)
        {
            if (string.IsNullOrWhiteSpace(hostOrUrl)) return "";
            string h = hostOrUrl.Trim();
            if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                h.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(h, UriKind.Absolute, out var u))
                    h = u.Host;
            }
            h = h.ToLowerInvariant().Trim('.');
            if (h.StartsWith("www.", StringComparison.Ordinal))
                h = h.Substring(4);
            return h;
        }
    }
}
