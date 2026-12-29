using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using StreamMesh.Core.Database;
using StreamMesh.Core.Media;
using StreamMesh.Core.Plugins;
using StreamMesh.Core.Utils;
using StreamMesh.Models;

namespace StreamMesh.Core.Network
{
    public class MediaServer
    {
        private HttpListener? _listener;
        private readonly DatabaseEngine _db = DatabaseEngine.Instance;
        private bool _isRunning = false;
        private int _port = 8088;

        // Shared HttpClient for proxying and smart routing to prevent socket exhaustion
        private static readonly HttpClient _proxyClient = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true,
            MaxConnectionsPerServer = 100
        }) { Timeout = TimeSpan.FromSeconds(30) };

        // "Last Known Good" source tracker for multi-source channels
        private static readonly ConcurrentDictionary<string, int> _lastKnownGoodIndex = new(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Text.RegularExpressions.Regex UriAttrRegex = new("URI=\"([^\"]+)\"", System.Text.RegularExpressions.RegexOptions.Compiled);
        private static int _activeStreamCount = 0;

        private static LocalNetworkServerPlugin? GetServerPlugin() =>
            PluginManager.Instance.GetPluginById("local_network_server") as LocalNetworkServerPlugin;

        private static async Task WriteTextAsync(HttpListenerResponse res, string content, string contentType = "text/plain; charset=utf-8", int statusCode = 200)
        {
            byte[] buffer = Encoding.UTF8.GetBytes(content);
            res.StatusCode = statusCode;
            res.ContentType = contentType;
            res.ContentLength64 = buffer.Length;
            await res.OutputStream.WriteAsync(buffer, 0, buffer.Length);
        }

        private static Task WriteJsonAsync(HttpListenerResponse res, object payload, int statusCode = 200, Newtonsoft.Json.Formatting formatting = Newtonsoft.Json.Formatting.None)
        {
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(payload, formatting);
            return WriteTextAsync(res, json, "application/json; charset=utf-8", statusCode);
        }

        public MediaServer(int port = 0)
        {
            if (port <= 0)
            {
                try
                {
                    string savedPort = _db.GetSetting("ServerPort", "8088");
                    port = int.TryParse(savedPort, out int p) ? p : 8088;
                }
                catch
                {
                    port = 8088;
                }
            }
            _port = port;
        }

        public int Port => _port;
        public bool IsRunning => _isRunning;
        public bool IsLanAccessible { get; private set; } = false;
        public string BindingMode { get; private set; } = "Kapalı";

        private static string _cachedPrimaryIp = "127.0.0.1";
        private static DateTime _lastIpCheckUtc = DateTime.MinValue;

        public static List<string> GetLocalIPv4Addresses()
        {
            var list = new List<string>();
            try
            {
                // 1. Prioritize active physical Ethernet and Wi-Fi adapters with a Default Gateway
                var activeInterfaces = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                                 ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                 ni.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .OrderByDescending(ni => ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet || ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    .ThenByDescending(ni => ni.GetIPProperties().GatewayAddresses.Count > 0)
                    .ToList();

                foreach (var ni in activeInterfaces)
                {
                    var props = ni.GetIPProperties();
                    foreach (var addr in props.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
                        {
                            string ipStr = addr.Address.ToString();
                            if (!list.Contains(ipStr))
                            {
                                list.Add(ipStr);
                            }
                        }
                    }
                }

                // 2. Non-blocking routing fallback if interface scan yielded nothing
                if (list.Count == 0)
                {
                    try
                    {
                        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
                        socket.SendTimeout = 500;
                        socket.ReceiveTimeout = 500;
                        socket.Connect("8.8.8.8", 65530);
                        if (socket.LocalEndPoint is IPEndPoint endPoint && !IPAddress.IsLoopback(endPoint.Address))
                        {
                            string ipStr = endPoint.Address.ToString();
                            if (!list.Contains(ipStr)) list.Add(ipStr);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"GetLocalIPv4Addresses error: {ex.Message}");
            }
            return list;
        }

        public static string GetPrimaryLocalIPv4Address()
        {
            if ((DateTime.UtcNow - _lastIpCheckUtc).TotalSeconds < 30 && !string.IsNullOrEmpty(_cachedPrimaryIp))
            {
                return _cachedPrimaryIp;
            }

            var ips = GetLocalIPv4Addresses();
            _cachedPrimaryIp = ips.FirstOrDefault() ?? "127.0.0.1";
            _lastIpCheckUtc = DateTime.UtcNow;
            return _cachedPrimaryIp;
        }

        public bool Start()
        {
            if (_isRunning) return true;

            int attempts = 0;
            int basePort = _port;
            int maxAttempts = 5;

            var localIps = GetLocalIPv4Addresses();
            bool tryLanBinding = localIps.Count > 0;

            while (attempts < maxAttempts)
            {
                try
                {
                    if (_listener != null)
                    {
                        try { _listener.Close(); } catch { }
                    }

                    _listener = new HttpListener();
                    _listener.Prefixes.Add($"http://localhost:{_port}/");
                    _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
                    LogService.LogInfo($"MediaServer: Registered localhost & 127.0.0.1 prefixes on port {_port}.");

                    // 1. Try binding Wildcard prefix so ANY incoming IP/host (including LAN, direct IP, mDNS) succeeds
                    bool wildcardAdded = false;
                    try
                    {
                        _listener.Prefixes.Add($"http://+:{_port}/");
                        wildcardAdded = true;
                        LogService.LogInfo($"MediaServer: Registered plus-wildcard prefix http://+:{_port}/");
                    }
                    catch
                    {
                        try
                        {
                            _listener.Prefixes.Add($"http://*:{_port}/");
                            wildcardAdded = true;
                            LogService.LogInfo($"MediaServer: Registered wildcard prefix http://*:{_port}/");
                        }
                        catch { }
                    }

                    // 2. Also register specific detected LAN IPs if wildcard wasn't accepted
                    if (!wildcardAdded && tryLanBinding)
                    {
                        foreach (var ip in localIps)
                        {
                            try
                            {
                                _listener.Prefixes.Add($"http://{ip}:{_port}/");
                                LogService.LogInfo($"MediaServer: Registered LAN IP prefix: http://{ip}:{_port}/");
                            }
                            catch { }
                        }
                    }

                    _listener.Start();
                    _isRunning = true;
                    IsLanAccessible = true;
                    BindingMode = wildcardAdded ? "Tüm Ağ Cihazları (Wildcard + LAN)" : "Ağ Yerel IP Dinleyici";
                    Task.Run(ListenLoop);
                    LogService.LogInfo($"MediaServer: Started successfully on Port: {_port} [Bound to: localhost, 127.0.0.1{(wildcardAdded ? ", +" : (tryLanBinding ? $", {string.Join(", ", localIps)}" : ""))}]");

                    // Background asynchronous ACL and firewall registration so startup is instantaneous
                    int boundPort = _port;
                    bool needsUrlAcl = !wildcardAdded;
                    Task.Run(() =>
                    {
                        if (needsUrlAcl) TryRegisterUrlAcl(boundPort);
                        TryRegisterFirewallRule(boundPort);
                    });

                    return true;
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 5 || ex.NativeErrorCode == 5)
                {
                    // Access Denied (Win32 Error 5 / ERROR_ACCESS_DENIED) -> URL ACL restriction for wildcard / LAN IP
                    LogService.LogWarning($"MediaServer: Wildcard/LAN prefix binding hit Windows HTTP.sys URL ACL restrictions on port {_port}. Falling back to localhost/127.0.0.1.");

                    // Localhost fallback: try localhost+127.0.0.1, then 127.0.0.1-only, then alternate port
                    bool fallbackStarted = false;
                    string[][] fallbackPrefixSets =
                    {
                        new[] { $"http://localhost:{_port}/", $"http://127.0.0.1:{_port}/" },
                        new[] { $"http://127.0.0.1:{_port}/" }
                    };

                    foreach (var prefixes in fallbackPrefixSets)
                    {
                        try
                        {
                            if (_listener != null)
                            {
                                try { _listener.Close(); } catch { }
                            }

                            _listener = new HttpListener();
                            foreach (var prefix in prefixes) _listener.Prefixes.Add(prefix);

                            _listener.Start();
                            _isRunning = true;
                            IsLanAccessible = false;
                            BindingMode = "Sadece Bu Bilgisayar (Localhost - Güvenlik Duvarı Engelli)";
                            Task.Run(ListenLoop);
                            LogService.LogInfo($"MediaServer: Started in fallback mode on Port: {_port} [Bound to: {string.Join(", ", prefixes)}].");
                            fallbackStarted = true;
                            break;
                        }
                        catch (HttpListenerException fallbackEx) when (fallbackEx.ErrorCode == 5 || fallbackEx.NativeErrorCode == 5)
                        {
                            LogService.LogWarning($"MediaServer: Fallback prefix [{string.Join(", ", prefixes)}] blocked by URL ACL on port {_port}.");
                        }
                        catch (HttpListenerException fallbackEx) when (fallbackEx.ErrorCode == 183 || fallbackEx.ErrorCode == 32 || fallbackEx.ErrorCode == 48 || fallbackEx.NativeErrorCode == 183 || fallbackEx.NativeErrorCode == 32 || fallbackEx.NativeErrorCode == 48)
                        {
                            LogService.LogWarning($"MediaServer: Port {_port} in use during fallback ({fallbackEx.Message}).");
                            break;
                        }
                        catch (Exception fallbackEx)
                        {
                            LogService.LogError($"MediaServer Start Localhost Fallback Error (Win32/Ex: {fallbackEx.Message})", fallbackEx);
                            break;
                        }
                    }

                    if (fallbackStarted) return true;

                    attempts++;
                    _port = basePort + attempts;
                    if (attempts < maxAttempts)
                    {
                        LogService.LogWarning($"MediaServer: Retrying localhost binding on alternate port {_port} (attempt {attempts}/{maxAttempts})...");
                    }
                    else
                    {
                        LogService.LogError($"MediaServer: Could not bind on any candidate port starting at {basePort}.");
                        return false;
                    }
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 183 || ex.ErrorCode == 32 || ex.ErrorCode == 48 || ex.NativeErrorCode == 183 || ex.NativeErrorCode == 32 || ex.NativeErrorCode == 48)
                {
                    attempts++;
                    _port = basePort + attempts;
                    LogService.LogWarning($"MediaServer: Port in use, retrying on port {_port} (attempt {attempts}/{maxAttempts})...");
                }
                catch (Exception ex)
                {
                    LogService.LogError($"MediaServer Start Unexpected Error: {ex.Message}", ex);
                    return false;
                }
            }
            return false;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _attemptedNetshRules = new();

        private static void TryRegisterUrlAcl(int port)
        {
            if (!_attemptedNetshRules.TryAdd($"urlacl:{port}", 1)) return;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = "netsh",
                        Arguments = $"http add urlacl url=http://+:{port}/ sddl=\"D:(A;;GX;;;WD)\"",
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    using var p = Process.Start(psi);
                    p?.WaitForExit(500);
                }
            }
            catch { }
        }

        private static void TryRegisterFirewallRule(int port)
        {
            if (!_attemptedNetshRules.TryAdd($"fw:{port}", 1)) return;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    var checkPsi = new ProcessStartInfo
                    {
                        FileName = "netsh",
                        Arguments = $"advfirewall firewall show rule name=\"StreamMesh Media Server (Port {port})\"",
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    using (var checkProc = Process.Start(checkPsi))
                    {
                        if (checkProc != null)
                        {
                            checkProc.WaitForExit(500);
                            if (checkProc.ExitCode == 0) return;
                        }
                    }

                    var psi = new ProcessStartInfo
                    {
                        FileName = "netsh",
                        Arguments = $"advfirewall firewall add rule name=\"StreamMesh Media Server (Port {port})\" dir=in action=allow protocol=TCP localport={port}",
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    using var p = Process.Start(psi);
                    p?.WaitForExit(500);
                }
            }
            catch { }
        }

        public static bool RepairNetworkAclAndFirewall(int port)
        {
            try
            {
                if (!OperatingSystem.IsWindows()) return true;

                LogService.LogInfo($"MediaServer: Executing elevated network ACL and firewall repair for Port {port}...");

                // Run elevated netsh commands to open Firewall TCP Port & HTTP.sys URL ACL
                var psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c netsh http add urlacl url=http://+:{port}/ sddl=\"D:(A;;GX;;;WD)\" & netsh advfirewall firewall add rule name=\"StreamMesh Media Server (Port {port})\" dir=in action=allow protocol=TCP localport={port}",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(4000);
                return true;
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"MediaServer RepairNetworkAclAndFirewall warning: {ex.Message}");
                return false;
            }
        }

        public void Stop()
        {
            try
            {
                _isRunning = false;
                if (_listener != null && _listener.IsListening)
                {
                    _listener.Stop();
                    _listener.Close();
                }
            }
            catch { }
        }

        private async Task ListenLoop()
        {
            while (_isRunning && _listener != null && _listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    _ = Task.Run(() => HandleRequest(context));
                }
                catch (ObjectDisposedException) { break; }
                catch (HttpListenerException) { if (!_isRunning) break; }
                catch { }
            }
        }

        private async Task HandleRequest(HttpListenerContext context)
        {
            var req = context.Request;
            var res = context.Response;
            string rawPath = req.Url?.AbsolutePath ?? "/";
            string path = rawPath.ToLowerInvariant();

            var serverPlugin = GetServerPlugin();
            bool enableCors = serverPlugin == null || serverPlugin.GetBool("EnableCors", true);

            // Enable CORS for web players without duplicates
            if (enableCors)
            {
                res.Headers["Access-Control-Allow-Origin"] = "*";
                res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS, HEAD";
                res.Headers["Access-Control-Allow-Headers"] = "*";
                res.Headers["Access-Control-Expose-Headers"] = "*";
            }

            if (req.HttpMethod == "OPTIONS")
            {
                res.StatusCode = 204;
                res.Close();
                return;
            }

            LogService.LogInfo($"MediaServer: Request {req.HttpMethod} {rawPath} from {req.RemoteEndPoint}");

            try
            {
                // Smart Router: /stream/{channelId} and /stream/ace?infohash=...
                if (path.StartsWith("/stream/"))
                {
                    int maxStreams = Math.Max(1, serverPlugin?.GetInt("MaxConcurrentStreams", 20) ?? 20);
                    int active = Interlocked.Increment(ref _activeStreamCount);
                    try
                    {
                        if (active > maxStreams)
                        {
                            await WriteTextAsync(res, "Eşzamanlı yayın sınırı aşıldı.", statusCode: 503);
                            return;
                        }

                        string channelId = Uri.UnescapeDataString(rawPath.Substring(8).Trim('/'));
                        if (string.Equals(channelId, "ace", StringComparison.OrdinalIgnoreCase))
                        {
                            await HandleDirectAceStreamAsync(req, res);
                            return;
                        }

                        await HandleSmartRouterStreamAsync(channelId, req, res);
                        return;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeStreamCount);
                    }
                }
                else if (path == "/desc.xml")
                {
                    await ServeDeviceDescription(res);
                }
                else if (path == "/playlist.m3u" || path == "/api/playlist.m3u" || path == "/direct.m3u" || path == "/api/direct.m3u")
                {
                    if (serverPlugin != null && !serverPlugin.GetBool("EnableDirectM3uExport", true))
                    {
                        await WriteTextAsync(res, "M3U dışa aktarımı eklenti ayarlarından devre dışı bırakılmış.", statusCode: 403);
                        return;
                    }
                    bool isDirect = path.Contains("direct") || (req.QueryString["direct"] == "1" || string.Equals(req.QueryString["direct"], "true", StringComparison.OrdinalIgnoreCase));
                    await ServeM3u(req, res, isDirect);
                }
                else if (path == "/web" || path == "/web/" || path == "/")
                {
                    await ServeHtmlPlayer(req, res);
                }
                else if (path == "/channels" || path == "/api/channels")
                {
                    await ServeChannelsJson(res);
                }
                else if (path == "/api/channels/signature" && req.HttpMethod == "GET")
                {
                    await ServeChannelsSignatureJson(res);
                }
                else if (path == "/proxy" || path == "/api/proxy")
                {
                    int maxStreams = Math.Max(1, serverPlugin?.GetInt("MaxConcurrentStreams", 20) ?? 20);
                    int active = Interlocked.Increment(ref _activeStreamCount);
                    try
                    {
                        if (active > maxStreams)
                        {
                            await WriteTextAsync(res, "Eşzamanlı yayın sınırı aşıldı.", statusCode: 503);
                            return;
                        }
                        await ServeProxyStream(req, res);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeStreamCount);
                    }
                }
                else if (path == "/ping" || path == "/api/ping")
                {
                    await WriteTextAsync(res, "pong", "text/plain");
                }
                else if (path == "/api/version")
                {
                    await ServeVersionJson(res);
                }
                else if (path == "/logs")
                {
                    if (!IsLoopbackRequest(req))
                    {
                        await WriteTextAsync(res, "Bu uç noktaya yalnızca yerel bağlantıdan erişilebilir.", statusCode: 403);
                        return;
                    }
                    await ServeLogs(req, res);
                }
                else if (path == "/debug")
                {
                    if (!IsLoopbackRequest(req))
                    {
                        await WriteTextAsync(res, "Bu uç noktaya yalnızca yerel bağlantıdan erişilebilir.", statusCode: 403);
                        return;
                    }
                    await ServeDebugInfo(res);
                }
                else if (path == "/api/play")
                {
                    await ServeApiPlay(req, res);
                }
                else if (path == "/api/epg" || path == "/api/epg/query")
                {
                    await ServeApiEpgQuery(req, res);
                }
                else if (path == "/api/epg/batch")
                {
                    await ServeApiEpgBatch(req, res);
                }
                else if (path == "/api/epg/guide")
                {
                    await ServeApiEpgGuide(req, res);
                }
                else if (path == "/api/yt/resolve")
                {
                    await ServeApiYtResolve(req, res);
                }
                else if (path == "/api/logos/find")
                {
                    await ServeApiLogosFind(req, res);
                }
                else if (path == "/api/logo")
                {
                    await ServeApiChannelLogoAsync(req, res);
                }
                else if (path == "/api/channels/search")
                {
                    await ServeApiChannelsSearch(req, res);
                }
                else if (path == "/api/logs/errors")
                {
                    if (!IsLoopbackRequest(req))
                    {
                        await WriteTextAsync(res, "Bu uç noktaya yalnızca yerel bağlantıdan erişilebilir.", statusCode: 403);
                        return;
                    }
                    await ServeApiLogsErrors(res);
                }
                else if (path == "/api/m3u/sources")
                {
                    await ServeApiM3uSources(res);
                }
                else if (path == "/api/plugins" && req.HttpMethod == "GET")
                {
                    await ServePluginsList(res);
                }
                else if (path == "/api/plugins/toggle" && req.HttpMethod == "POST")
                {
                    if (!IsLoopbackRequest(req))
                    {
                        await WriteTextAsync(res, "Bu uç noktaya yalnızca yerel bağlantıdan erişilebilir.", statusCode: 403);
                        return;
                    }
                    await HandlePluginToggle(req, res);
                }
                else if (path == "/api/plugins/settings" && req.HttpMethod == "POST")
                {
                    if (!IsLoopbackRequest(req))
                    {
                        await WriteTextAsync(res, "Bu uç noktaya yalnızca yerel bağlantıdan erişilebilir.", statusCode: 403);
                        return;
                    }
                    await HandlePluginSettings(req, res);
                }
                else if (path == "/api/plugins/action" && req.HttpMethod == "POST")
                {
                    if (!IsLoopbackRequest(req))
                    {
                        await WriteTextAsync(res, "Bu uç noktaya yalnızca yerel bağlantıdan erişilebilir.", statusCode: 403);
                        return;
                    }
                    await HandlePluginAction(req, res);
                }
                else if (path == "/api/pin/verify" && req.HttpMethod == "POST")
                {
                    await HandlePinVerify(req, res);
                }
                else if (path == "/api/favorites/toggle" && req.HttpMethod == "POST")
                {
                    if (!IsLocalOrPrivateNetworkRequest(req))
                    {
                        await WriteTextAsync(res, "Bu işlem yalnızca yerel ağdaki cihazlardan yapılabilir.", statusCode: 403);
                        return;
                    }
                    await HandleFavoriteToggle(req, res);
                }
                else if (path == "/api/watch/progress" && req.HttpMethod == "POST")
                {
                    if (!IsLocalOrPrivateNetworkRequest(req))
                    {
                        await WriteTextAsync(res, "Bu işlem yalnızca yerel ağdaki cihazlardan yapılabilir.", statusCode: 403);
                        return;
                    }
                    await HandleWatchProgress(req, res);
                }
                else if (path == "/api/dvr/status" && req.HttpMethod == "GET")
                {
                    await ServeApiDvrStatusAsync(req, res);
                }
                else if (path == "/api/dvr/pause" && req.HttpMethod == "POST")
                {
                    if (!IsLocalOrPrivateNetworkRequest(req))
                    {
                        await WriteTextAsync(res, "Bu işlem yalnızca yerel ağdaki cihazlardan yapılabilir.", statusCode: 403);
                        return;
                    }
                    await HandleApiDvrPauseAsync(req, res);
                }
                else if (await TryServeStaticAsset(rawPath, res))
                {
                    return;
                }
                else
                {
                    res.StatusCode = 404;
                }
            }
            catch (Exception ex)
            {
                LogService.LogError($"MediaServer: Handler exception on {path}", ex);
                res.StatusCode = 500;
            }
            finally
            {
                try { res.Close(); } catch { }
            }
        }

        private static bool IsHlsProxyUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            int localPort = HlsProxyEngine.Instance.LocalPort;
            bool isHlsPort = (localPort > 0 && uri.Port == localPort) || (uri.Port >= 48931 && uri.Port <= 48949);
            return uri.IsLoopback && isHlsPort && uri.AbsolutePath.StartsWith("/playlist.m3u8", StringComparison.OrdinalIgnoreCase);
        }

        private static int ParseStartOffsetSeconds(HttpListenerRequest req)
        {
            return int.TryParse(req.QueryString["start"], out int parsedStart) && parsedStart >= 0
                ? parsedStart
                : -1;
        }

        private async Task<string?> ResolveAceStreamDvrProxyUrlAsync(string rawHash, string pid, int acePort, int startSec)
        {
            if (string.IsNullOrWhiteSpace(rawHash) || !System.Text.RegularExpressions.Regex.IsMatch(rawHash, "^[a-fA-F0-9]{40}$"))
                return null;

            string hash = rawHash.ToLowerInvariant();
            if (acePort < 1 || acePort > 65535) acePort = 6878;
            AceStreamService.Instance.RegisterSession(hash);

            var existing = HlsProxyEngine.Instance.GetSession($"ace_{hash}");
            if (HlsProxyEngine.Instance.IsSessionFresh(existing, 45))
            {
                HlsProxyEngine.Instance.Start();
                string reusedUrl = HlsProxyEngine.Instance.GetAceStreamProxyUrl(hash, startSec);
                if (IsHlsProxyUrl(reusedUrl))
                {
                    LogService.LogInfo($"SmartRouter: Reusing active AceStream DVR proxy session ace_{hash} -> {reusedUrl}");
                    return reusedUrl;
                }
            }

            string pidParam = !string.IsNullOrWhiteSpace(pid) ? $"&pid={Uri.EscapeDataString(pid)}" : "";
            string aceManifestUrl = $"http://127.0.0.1:{acePort}/ace/manifest.m3u8?infohash={hash}{pidParam}";
            LogService.LogInfo($"SmartRouter: Initializing AceStream DVR HLS proxy -> {aceManifestUrl}");

            try
            {
                var session = await HlsProxyEngine.Instance.InspectAndPrepareHlsAsync(aceManifestUrl);
                if (session != null && session.Segments.Count > 0)
                {
                    HlsProxyEngine.Instance.Start();
                    string proxyUrl = HlsProxyEngine.Instance.GetProxyPlaybackUrl(aceManifestUrl, startSec);
                    if (IsHlsProxyUrl(proxyUrl))
                    {
                        LogService.LogInfo($"SmartRouter: AceStream DVR HLS proxy ready -> {proxyUrl}");
                        return proxyUrl;
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"SmartRouter: AceStream DVR HLS proxy unavailable ({ex.Message}), falling back to getstream.");
            }

            return null;
        }

        private async Task<string?> TryPrepareLiveHlsDvrProxyUrlAsync(string targetUrl, Channel? ch, int startSec)
        {
            if (string.IsNullOrWhiteSpace(targetUrl)) return null;
            string lower = targetUrl.ToLowerInvariant();
            bool looksHls = lower.Contains(".m3u8") || lower.Contains("extension=m3u8") || lower.Contains("/hls/") || lower.Contains("format=m3u8") || lower.Contains("type=m3u8");
            if (!looksHls) return null;

            var existing = HlsProxyEngine.Instance.GetSession(targetUrl);
            if (HlsProxyEngine.Instance.IsSessionFresh(existing, 45))
            {
                HlsProxyEngine.Instance.Start();
                string reused = HlsProxyEngine.Instance.GetProxyPlaybackUrl(targetUrl, startSec);
                if (IsHlsProxyUrl(reused)) return reused;
            }

            if (startSec >= 0 && existing != null && existing.Segments.Count > 0)
            {
                HlsProxyEngine.Instance.Start();
                string seekUrl = HlsProxyEngine.Instance.GetProxyPlaybackUrl(targetUrl, startSec);
                if (IsHlsProxyUrl(seekUrl)) return seekUrl;
            }

            try
            {
                var session = await HlsProxyEngine.Instance.InspectAndPrepareHlsAsync(
                    targetUrl,
                    ch?.HttpUserAgent,
                    ch?.HttpReferer,
                    ch?.HttpCookie,
                    ch?.HttpOrigin,
                    ch?.CustomHeaders);

                if (session != null && session.IsLive && session.Segments.Count > 0)
                {
                    HlsProxyEngine.Instance.Start();
                    string proxyUrl = HlsProxyEngine.Instance.GetProxyPlaybackUrl(targetUrl, startSec);
                    if (IsHlsProxyUrl(proxyUrl))
                    {
                        LogService.LogInfo($"SmartRouter: Live HLS DVR proxy ready -> {proxyUrl}");
                        return proxyUrl;
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.LogWarning($"SmartRouter: Live HLS DVR inspect skipped ({ex.Message})");
            }

            return null;
        }

        private async Task ServeHlsProxyMasterAsync(string proxyPlaylistUrl, string? channelId, HttpListenerRequest req, HttpListenerResponse res, CancellationToken ct)
        {
            string scheme = GetRequestScheme(req);
            string host = req.Headers["Host"] ?? $"127.0.0.1:{_port}";
            string cidSuffix = !string.IsNullOrWhiteSpace(channelId) ? $"&cid={Uri.EscapeDataString(channelId)}" : "";
            string variantUrl = $"{scheme}://{host}/proxy?url={Uri.EscapeDataString(proxyPlaylistUrl)}{cidSuffix}";

            var sb = new StringBuilder();
            sb.AppendLine("#EXTM3U");
            sb.AppendLine("#EXT-X-VERSION:3");
            sb.AppendLine("#EXT-X-STREAM-INF:BANDWIDTH=4000000");
            sb.AppendLine(variantUrl);

            byte[] manifestBytes = Encoding.UTF8.GetBytes(sb.ToString());
            res.ContentType = "application/vnd.apple.mpegurl; charset=utf-8";
            res.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            res.Headers["Pragma"] = "no-cache";
            res.StatusCode = 200;
            res.ContentLength64 = manifestBytes.Length;
            await res.OutputStream.WriteAsync(manifestBytes, 0, manifestBytes.Length, ct);
        }

        private async Task HandleDirectAceStreamAsync(HttpListenerRequest req, HttpListenerResponse res)
        {
            string rawHash = (req.QueryString["infohash"] ?? "").Replace("acestream://", "", StringComparison.OrdinalIgnoreCase).Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(rawHash, "^[a-fA-F0-9]{40}$"))
            {
                await WriteJsonAsync(res, new { error = "Geçersiz AceStream infohash parametresi (40 karakterlik hex bekleniyor)" }, statusCode: 400);
                return;
            }

            string pid = (req.QueryString["pid"] ?? "").Trim();
            int startSec = ParseStartOffsetSeconds(req);
            bool forceDirect = req.QueryString["direct"] == "1";

            await AceEngine.Instance.StartEngineIfNotRunningAsync();
            var p2p = PluginManager.Instance.GetPluginById("p2p_stats") as P2PStatsPlugin;
            int acePort = p2p?.GetInt("AcePort", 6878) ?? 6878;
            if (acePort < 1 || acePort > 65535) acePort = 6878;

            string hash = rawHash.ToLowerInvariant();
            AceStreamService.Instance.RegisterSession(hash);

            if (!forceDirect)
            {
                using var cts = new CancellationTokenSource();
                string? dvrUrl = await ResolveAceStreamDvrProxyUrlAsync(hash, pid, acePort, startSec);
                if (!string.IsNullOrEmpty(dvrUrl))
                {
                    await ServeHlsProxyMasterAsync(dvrUrl, null, req, res, cts.Token);
                    return;
                }
            }

            string pidParam = !string.IsNullOrWhiteSpace(pid) ? $"&pid={Uri.EscapeDataString(pid)}" : "";
            string aceUrl = $"http://127.0.0.1:{acePort}/ace/getstream?infohash={hash}{pidParam}";
            await ProxyDirectUrlAsync(aceUrl, req, res);
        }

        /// <summary>
        /// Smart Stream Router: Dispatches stream playback requests based on SourceType:
        /// - ACESTREAM: AceStream manifest -> HlsProxyEngine DVR/Timeshift HLS (fallback to getstream)
        /// - YOUTUBE / STALKER / GEILTO / WEBSTREAM: Resolved stream URL + DVR HLS proxy when live HLS
        /// - MULTI-SOURCE / PROTECTED / M3U: Last Known Good failover + Custom Header injection + DVR HLS proxy
        /// </summary>
        private async Task HandleSmartRouterStreamAsync(string channelId, HttpListenerRequest req, HttpListenerResponse res)
        {
            if (string.IsNullOrWhiteSpace(channelId))
            {
                res.StatusCode = 400;
                return;
            }

            var ch = await _db.GetChannelByIdAsync(channelId);

            if (ch == null)
            {
                LogService.LogWarning($"SmartRouter: Channel '{channelId}' not found.");
                res.StatusCode = 404;
                return;
            }

            LogService.LogInfo($"SmartRouter: Routing channel '{ch.PrimaryName}' (Type: {ch.SourceType}, Sources: {ch.SourcesCount})");

            using var cts = new CancellationTokenSource();
            int startSec = ParseStartOffsetSeconds(req);
            bool forceDirect = req.QueryString["direct"] == "1";

            // Route AceStream channels through HlsProxyEngine DVR/Timeshift HLS proxy so browsers get
            // standard HLS playback with pause/rewind/forward/seek support.
            bool isAceSource =
                string.Equals(ch.SourceType, "ACESTREAM", StringComparison.OrdinalIgnoreCase) ||
                AceEngine.Instance.IsAceStreamUrl(ch.Url);

            if (isAceSource && !forceDirect)
            {
                try
                {
                    await AceEngine.Instance.StartEngineIfNotRunningAsync();
                    var p2p = PluginManager.Instance.GetPluginById("p2p_stats") as P2PStatsPlugin;
                    int acePort = p2p?.GetInt("AcePort", 6878) ?? 6878;
                    if (acePort < 1 || acePort > 65535) acePort = 6878;

                    string aceHash = AceEngine.Instance.ExtractAceId(ch.Url);
                    string acePid = AceEngine.Instance.ExtractPid(ch.Url);

                    if (!System.Text.RegularExpressions.Regex.IsMatch(aceHash, "^[a-fA-F0-9]{40}$"))
                    {
                        string preResolved = await StreamResolverRegistry.Instance.ResolveStreamAsync(ch.Url, ch, cts.Token);
                        if (!string.IsNullOrEmpty(preResolved))
                        {
                            string extractedFromResolved = AceEngine.Instance.ExtractAceId(preResolved);
                            if (System.Text.RegularExpressions.Regex.IsMatch(extractedFromResolved, "^[a-fA-F0-9]{40}$"))
                            {
                                aceHash = extractedFromResolved;
                                if (string.IsNullOrWhiteSpace(acePid)) acePid = AceEngine.Instance.ExtractPid(preResolved);
                            }
                        }
                    }

                    if (System.Text.RegularExpressions.Regex.IsMatch(aceHash, "^[a-fA-F0-9]{40}$"))
                    {
                        string? dvrUrl = await ResolveAceStreamDvrProxyUrlAsync(aceHash, acePid, acePort, startSec);
                        if (!string.IsNullOrEmpty(dvrUrl))
                        {
                            await ServeHlsProxyMasterAsync(dvrUrl, ch.Id, req, res, cts.Token);
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"SmartRouter: AceStream DVR setup failed for '{ch.PrimaryName}' ({ex.Message}), trying fallback.");
                }
            }

            // Resolve special sources (AceStream fallback, YouTube, Stalker, GeilTo, WebStream, or already-proxied loopback URLs)
            // Never redirect a LAN client to 127.0.0.1/localhost; relay it through MediaServer instead.
            int localHlsPort = HlsProxyEngine.Instance.LocalPort;
            bool isSpecialSource =
                isAceSource ||
                string.Equals(ch.SourceType, "YOUTUBE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ch.SourceType, "STALKER", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ch.SourceType, "GEILTO", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ch.SourceType, "WEBSTREAM", StringComparison.OrdinalIgnoreCase) ||
                ch.Url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                ch.Url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase) ||
                ch.Url.StartsWith("stalker://", StringComparison.OrdinalIgnoreCase) ||
                ch.Url.StartsWith("geil://", StringComparison.OrdinalIgnoreCase) ||
                ch.Url.StartsWith("webstream://", StringComparison.OrdinalIgnoreCase) ||
                (localHlsPort > 0 && ch.Url.Contains($"127.0.0.1:{localHlsPort}", StringComparison.OrdinalIgnoreCase)) ||
                ch.Url.Contains("127.0.0.1:48931", StringComparison.OrdinalIgnoreCase) ||
                ch.Url.Contains("/ace/getstream", StringComparison.OrdinalIgnoreCase) ||
                ch.Url.Contains("/ace/manifest.m3u8", StringComparison.OrdinalIgnoreCase);

            if (isSpecialSource)
            {
                try
                {
                    string resolvedUrl = await StreamResolverRegistry.Instance.ResolveStreamAsync(ch.Url, ch, cts.Token);
                    if (!string.IsNullOrEmpty(resolvedUrl))
                    {
                        if (resolvedUrl.Contains("/ace/", StringComparison.OrdinalIgnoreCase))
                        {
                            AceStreamService.Instance.RegisterSession(AceEngine.Instance.ExtractAceId(ch.Url));
                        }

                        if (!forceDirect && IsHlsProxyUrl(resolvedUrl))
                        {
                            string finalDvrUrl = startSec >= 0
                                ? HlsProxyEngine.Instance.GetProxyPlaybackUrl(resolvedUrl, startSec)
                                : resolvedUrl;
                            await ServeHlsProxyMasterAsync(finalDvrUrl, ch.Id, req, res, cts.Token);
                            return;
                        }

                        await ProxyDirectUrlAsync(resolvedUrl, req, res, ch, cts);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    LogService.LogError($"SmartRouter: Route error for {ch.PrimaryName}", ex);
                }
            }

            // 3. MULTI-SOURCE & DIRECT IPTV ROUTE (With Failover & Custom Headers)
            var urls = ch.GetUrlList();
            if (urls.Count == 0 && !string.IsNullOrEmpty(ch.Url)) urls.Add(ch.Url);

            if (urls.Count == 0)
            {
                res.StatusCode = 404;
                return;
            }

            // Determine start index using explicit query parameter or "Last Known Good"
            int startIndex = 0;
            if (int.TryParse(req.QueryString["sourceIndex"], out int requestedIdx) && requestedIdx >= 0 && requestedIdx < urls.Count)
            {
                startIndex = requestedIdx;
            }
            else if (_lastKnownGoodIndex.TryGetValue(ch.Id, out int lkg) && lkg >= 0 && lkg < urls.Count)
            {
                startIndex = lkg;
            }

            bool streamEstablished = false;

            for (int i = 0; i < urls.Count; i++)
            {
                int currentIndex = (startIndex + i) % urls.Count;
                string targetUrl = urls[currentIndex];

                try
                {
                    // Extract pipe headers from URL if present
                    var (cleanUrl, pipeHeaders) = HlsProxyEngine.ExtractHeadersFromUrl(targetUrl);
                    if (!Uri.TryCreate(cleanUrl, UriKind.Absolute, out var candidateUri) ||
                        (!string.Equals(candidateUri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(candidateUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
                    {
                        LogService.LogWarning($"SmartRouter: Skipping non-HTTP source [{currentIndex + 1}/{urls.Count}]: {targetUrl}");
                        continue;
                    }

                    LogService.LogInfo($"SmartRouter: Trying source [{currentIndex + 1}/{urls.Count}]: {targetUrl}");

                    // For live HLS IPTV channels, prefer HlsProxyEngine DVR/Timeshift proxy when available
                    bool isLiveCat = string.Equals(ch.Category, "TV", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(ch.Category, "Canlı TV", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(ch.Category, "Canli TV", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(ch.Category, "Kamera", StringComparison.OrdinalIgnoreCase);
                    if (!forceDirect && (isLiveCat || startSec >= 0))
                    {
                        string? liveDvrUrl = await TryPrepareLiveHlsDvrProxyUrlAsync(targetUrl, ch, startSec);
                        if (!string.IsNullOrEmpty(liveDvrUrl))
                        {
                            _lastKnownGoodIndex[ch.Id] = currentIndex;
                            await ServeHlsProxyMasterAsync(liveDvrUrl, ch.Id, req, res, cts.Token);
                            streamEstablished = true;
                            break;
                        }
                    }

                    using var request = new HttpRequestMessage(HttpMethod.Get, cleanUrl);
                    ApplyHeadersToRequest(request, ch, pipeHeaders);

                    // Forward client Range header if requested (essential for HTML5 video seeking & VOD MP4/MKV)
                    if (!string.IsNullOrEmpty(req.Headers["Range"]))
                    {
                        request.Headers.TryAddWithoutValidation("Range", req.Headers["Range"]);
                    }

                    using var response = await _proxyClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                    if (response.IsSuccessStatusCode)
                    {
                        _lastKnownGoodIndex[ch.Id] = currentIndex;
                        await RelayHttpResponseAsync(response, cleanUrl, req, res, cts.Token, ch.Id);
                        streamEstablished = true;
                        LogService.LogInfo($"SmartRouter: Stream active from source [{currentIndex + 1}] for '{ch.PrimaryName}'");
                        break;
                    }
                    else
                    {
                        LogService.LogWarning($"SmartRouter: Source [{currentIndex + 1}] returned HTTP {response.StatusCode}, attempting failover...");
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogService.LogWarning($"SmartRouter: Source [{currentIndex + 1}] failed ({ex.Message}), failover to next source...");
                }
            }

            if (!streamEstablished)
            {
                // Intelligent fallback: check if VodSmartResolver can resolve an alternative CDN URL
                string primaryTarget = urls.Count > 0 ? urls[0] : ch.Url;
                var (primaryClean, _) = HlsProxyEngine.ExtractHeadersFromUrl(primaryTarget);

                if (VodSmartResolver.IsVodCdnUrl(primaryClean))
                {
                    try
                    {
                        string? workingVod = await VodSmartResolver.FindWorkingVodAlternativeAsync(primaryClean, cts.Token);
                        if (!string.IsNullOrEmpty(workingVod))
                        {
                            LogService.LogInfo($"SmartRouter: VodSmartResolver redirected to working alternative: {workingVod}");
                            res.StatusCode = (int)HttpStatusCode.Redirect;
                            res.Redirect(workingVod);
                            return;
                        }
                    }
                    catch { }
                }

                // If proxy failed due to CDN/token/ip restrictions, only redirect when target is a public HTTP/HTTPS URL
                if (!string.IsNullOrWhiteSpace(primaryClean) &&
                    Uri.TryCreate(primaryClean, UriKind.Absolute, out var redirUri) &&
                    (string.Equals(redirUri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(redirUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) &&
                    !redirUri.IsLoopback &&
                    !(IPAddress.TryParse(redirUri.Host, out var redirIp) && IsRestrictedIpAddress(redirIp)))
                {
                    LogService.LogInfo($"SmartRouter: Proxy unable to stream, redirecting browser directly (302) to: {primaryClean}");
                    res.StatusCode = (int)HttpStatusCode.Redirect;
                    res.Redirect(primaryClean);
                    return;
                }

                res.StatusCode = 502;
            }
        }

        private string RewriteHlsManifest(string manifestText, string baseUrl, string scheme, string host, string? channelId = null)
        {
            var (cleanBaseUrl, _) = HlsProxyEngine.ExtractHeadersFromUrl(baseUrl);
            string cidSuffix = !string.IsNullOrWhiteSpace(channelId) ? $"&cid={Uri.EscapeDataString(channelId)}" : "";
            var lines = manifestText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            var rewritten = new List<string>();

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();

                if (string.IsNullOrEmpty(trimmed))
                {
                    rewritten.Add(line);
                    continue;
                }

                if (trimmed.StartsWith("#EXT-X-KEY") ||
                    trimmed.StartsWith("#EXT-X-SESSION-KEY") ||
                    trimmed.StartsWith("#EXT-X-MAP") ||
                    trimmed.StartsWith("#EXT-X-MEDIA") ||
                    trimmed.StartsWith("#EXT-X-I-FRAME-STREAM-INF"))
                {
                    line = UriAttrRegex.Replace(line, match =>
                    {
                        try
                        {
                            var (rawUri, _) = HlsProxyEngine.ExtractHeadersFromUrl(match.Groups[1].Value);
                            var abs = new Uri(new Uri(cleanBaseUrl), rawUri).AbsoluteUri;
                            return $"URI=\"{scheme}://{host}/proxy?url={Uri.EscapeDataString(abs)}{cidSuffix}\"";
                        }
                        catch
                        {
                            return match.Value;
                        }
                    });
                    rewritten.Add(line);
                    continue;
                }

                if (trimmed.StartsWith("#"))
                {
                    rewritten.Add(line);
                    continue;
                }

                try
                {
                    var (cleanSeg, _) = HlsProxyEngine.ExtractHeadersFromUrl(trimmed);
                    var absUrl = new Uri(new Uri(cleanBaseUrl), cleanSeg).AbsoluteUri;
                    rewritten.Add($"{scheme}://{host}/proxy?url={Uri.EscapeDataString(absUrl)}{cidSuffix}");
                }
                catch
                {
                    rewritten.Add(line);
                }
            }

            return string.Join("\n", rewritten);
        }

        private async Task RelayHttpResponseAsync(HttpResponseMessage response, string targetUrl, HttpListenerRequest req, HttpListenerResponse res, CancellationToken ct, string? channelId = null)
        {
            string? forwardedProto = req.Headers["X-Forwarded-Proto"];
            string scheme = (!string.IsNullOrWhiteSpace(forwardedProto) && string.Equals(forwardedProto.Split(',')[0].Trim(), "https", StringComparison.OrdinalIgnoreCase)) ||
                            string.Equals(req.Url?.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                ? "https"
                : "http";
            string host = req.Headers["Host"] ?? $"127.0.0.1:{_port}";
            string contentType = response.Content.Headers.ContentType?.ToString() ?? "";
            bool hasM3u8Path = Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri) &&
                               targetUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
            bool isM3u8 = response.StatusCode == HttpStatusCode.OK &&
                          (contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
                           contentType.Contains("application/x-mpegurl", StringComparison.OrdinalIgnoreCase) ||
                           hasM3u8Path);

            if (isM3u8)
            {
                string rawManifest = await response.Content.ReadAsStringAsync(ct);
                string rewritten = RewriteHlsManifest(rawManifest, targetUrl, scheme, host, channelId);
                byte[] manifestBytes = Encoding.UTF8.GetBytes(rewritten);
                res.ContentType = "application/vnd.apple.mpegurl; charset=utf-8";
                res.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                res.Headers["Pragma"] = "no-cache";
                res.StatusCode = (int)response.StatusCode;
                res.ContentLength64 = manifestBytes.Length;
                await res.OutputStream.WriteAsync(manifestBytes, 0, manifestBytes.Length, ct);
                return;
            }

            res.ContentType = !string.IsNullOrEmpty(contentType) ? contentType :
                              targetUrl.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "video/mp4" :
                              targetUrl.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? "video/x-matroska" : "video/mp2t";
            res.StatusCode = (int)response.StatusCode;

            if (response.Content.Headers.ContentRange != null)
            {
                res.Headers.Add("Content-Range", response.Content.Headers.ContentRange.ToString());
            }

            if (response.Content.Headers.ContentLength.HasValue)
            {
                res.Headers.Add("Accept-Ranges", "bytes");
                res.ContentLength64 = response.Content.Headers.ContentLength.Value;
                res.SendChunked = false;
            }
            else
            {
                res.SendChunked = true;
            }

            try
            {
                using var stream = await response.Content.ReadAsStreamAsync(ct);
                await stream.CopyToAsync(res.OutputStream, ct);
            }
            catch (HttpListenerException) { }
            catch (IOException) { }
        }

        private static bool IsTargetAllowedForChannel(string targetUrl, Channel ch)
        {
            if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri)) return false;
            var urls = ch.GetUrlList();
            if (urls.Count == 0 && !string.IsNullOrWhiteSpace(ch.Url)) urls.Add(ch.Url);

            foreach (var raw in urls)
            {
                var (clean, _) = HlsProxyEngine.ExtractHeadersFromUrl(raw);
                if (Uri.TryCreate(clean, UriKind.Absolute, out var chUri) &&
                    string.Equals(chUri.Host, targetUri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        private async Task ProxyDirectUrlAsync(string targetUrl, HttpListenerRequest req, HttpListenerResponse res, Channel? ch = null, CancellationTokenSource? streamCts = null)
        {
            var (cleanTargetUrl, pipeHeaders) = HlsProxyEngine.ExtractHeadersFromUrl(targetUrl);
            bool allowChannelHost = ch != null && (IsTrustedLocalStreamUrl(cleanTargetUrl) || IsTargetAllowedForChannel(cleanTargetUrl, ch));
            if (!await IsAllowedProxyTargetAsync(cleanTargetUrl, allowInternalAceOrHls: allowChannelHost || IsTrustedLocalStreamUrl(cleanTargetUrl)))
            {
                LogService.LogWarning($"MediaServer: Blocked unsafe proxy target: {cleanTargetUrl}");
                res.StatusCode = 403;
                await WriteTextAsync(res, "Bu hedef URL proxy üzerinden engellendi.", statusCode: 403);
                return;
            }

            using var ownedCts = streamCts == null ? new CancellationTokenSource() : null;
            var activeCts = streamCts ?? ownedCts!;
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(activeCts.Token);
            headerCts.CancelAfter(TimeSpan.FromSeconds(20));

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, cleanTargetUrl);
                if (ch != null)
                {
                    ApplyHeadersToRequest(request, ch, pipeHeaders);
                }
                else
                {
                    string ua = req.Headers["User-Agent"] ?? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";
                    request.Headers.TryAddWithoutValidation("User-Agent", ua);
                    foreach (var kv in pipeHeaders)
                    {
                        request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
                bool isM3u8Target = Uri.TryCreate(cleanTargetUrl, UriKind.Absolute, out var tUri) &&
                                    tUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
                if (!isM3u8Target && !string.IsNullOrEmpty(req.Headers["Range"]))
                {
                    request.Headers.TryAddWithoutValidation("Range", req.Headers["Range"]);
                }

                // Timeout only bounds connection/headers; ongoing live/VOD stream copy stops when client disconnects or upstream ends.
                using var response = await _proxyClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                if (!response.IsSuccessStatusCode)
                {
                    res.StatusCode = (int)response.StatusCode;
                    return;
                }
                await RelayHttpResponseAsync(response, cleanTargetUrl, req, res, activeCts.Token, ch?.Id);
            }
            catch (OperationCanceledException)
            {
                try { activeCts.Cancel(); } catch { }
            }
            catch (Exception ex)
            {
                try { activeCts.Cancel(); } catch { }
                LogService.LogError($"ProxyDirectUrlAsync failed for {cleanTargetUrl}", ex);
                try { res.StatusCode = 502; } catch { }
            }
        }

        private static bool IsLoopbackRequest(HttpListenerRequest req)
        {
            var remoteIp = req.RemoteEndPoint?.Address;
            if (remoteIp == null) return false;
            if (remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();
            return IPAddress.IsLoopback(remoteIp);
        }

        private static bool IsLocalOrPrivateNetworkRequest(HttpListenerRequest req)
        {
            var remoteIp = req.RemoteEndPoint?.Address;
            if (remoteIp == null) return false;
            if (remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();
            if (IPAddress.IsLoopback(remoteIp)) return true;

            byte[] bytes = remoteIp.GetAddressBytes();
            if (remoteIp.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
            {
                if (bytes[0] == 10) return true; // 10.0.0.0/8
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true; // 172.16.0.0/12
                if (bytes[0] == 192 && bytes[1] == 168) return true; // 192.168.0.0/16
                return false;
            }
            if (remoteIp.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
            {
                if ((bytes[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            }
            return false;
        }

        private static bool IsTrustedLocalStreamUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)) return false;
            bool isLoopHost = uri.IsLoopback ||
                              string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal);
            if (!isLoopHost) return false;

            int acePort = (PluginManager.Instance.GetPluginById("p2p_stats") as P2PStatsPlugin)?.GetInt("AcePort", 6878) ?? 6878;
            bool isAce = ((uri.Port >= 6878 && uri.Port <= 6898) || uri.Port == acePort) &&
                         uri.AbsolutePath.StartsWith("/ace/", StringComparison.OrdinalIgnoreCase);

            int hlsPort = HlsProxyEngine.Instance.LocalPort;
            bool isHlsProxyPort = (hlsPort > 0 && uri.Port == hlsPort) || (uri.Port >= 48931 && uri.Port <= 48949);
            bool isHlsProxyPath = uri.AbsolutePath.StartsWith("/playlist.m3u8", StringComparison.OrdinalIgnoreCase) ||
                                  uri.AbsolutePath.StartsWith("/seg/", StringComparison.OrdinalIgnoreCase) ||
                                  uri.AbsolutePath.StartsWith("/hls/", StringComparison.OrdinalIgnoreCase);

            return isAce || (isHlsProxyPort && isHlsProxyPath);
        }

        private static bool IsRestrictedIpAddress(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || IPAddress.Any.Equals(ip) || IPAddress.IPv6Any.Equals(ip)) return true;

            byte[] bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
            {
                if (bytes[0] == 0) return true; // 0.0.0.0/8
                if (bytes[0] == 10) return true; // 10.0.0.0/8
                if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return true; // 100.64.0.0/10 CGNAT
                if (bytes[0] == 127) return true; // 127.0.0.0/8
                if (bytes[0] == 169 && bytes[1] == 254) return true; // 169.254.0.0/16 Link-local & Metadata
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true; // 172.16.0.0/12
                if (bytes[0] == 192 && bytes[1] == 168) return true; // 192.168.0.0/16
                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return true;
                if ((bytes[0] & 0xFE) == 0xFC) return true; // fc00::/7 ULA
            }
            return false;
        }

        private static async Task<bool> IsAllowedProxyTargetAsync(string url, bool allowInternalAceOrHls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (IsTrustedLocalStreamUrl(url)) return true;
            if (allowInternalAceOrHls) return true;

            if (IPAddress.TryParse(uri.Host, out var literalIp))
            {
                return !IsRestrictedIpAddress(literalIp);
            }

            if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                var addrs = await Dns.GetHostAddressesAsync(uri.DnsSafeHost).ConfigureAwait(false);
                if (addrs.Length == 0) return false;
                return addrs.All(ip => !IsRestrictedIpAddress(ip));
            }
            catch
            {
                return false;
            }
        }

        private void ApplyHeadersToRequest(HttpRequestMessage request, Channel ch, Dictionary<string, string> pipeHeaders)
        {
            // User-Agent
            string ua = !string.IsNullOrWhiteSpace(ch.HttpUserAgent) ? ch.HttpUserAgent :
                        pipeHeaders.TryGetValue("User-Agent", out var pUa) ? pUa :
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", ua);

            // Referer
            string? referer = !string.IsNullOrWhiteSpace(ch.HttpReferer) ? ch.HttpReferer :
                              pipeHeaders.TryGetValue("Referer", out var pRef) ? pRef : null;
            if (!string.IsNullOrWhiteSpace(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var refUri))
            {
                request.Headers.Referrer = refUri;
            }

            // Cookie
            string? cookie = !string.IsNullOrWhiteSpace(ch.HttpCookie) ? ch.HttpCookie :
                             pipeHeaders.TryGetValue("Cookie", out var pCk) ? pCk : null;
            if (!string.IsNullOrWhiteSpace(cookie))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            // Origin
            string? origin = !string.IsNullOrWhiteSpace(ch.HttpOrigin) ? ch.HttpOrigin :
                             pipeHeaders.TryGetValue("Origin", out var pOg) ? pOg : null;
            if (!string.IsNullOrWhiteSpace(origin))
            {
                request.Headers.TryAddWithoutValidation("Origin", origin);
            }

            // Custom Headers
            if (ch.CustomHeaders != null)
            {
                foreach (var kv in ch.CustomHeaders)
                {
                    request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
            }
            foreach (var kv in pipeHeaders)
            {
                request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        private static string GetRequestScheme(HttpListenerRequest req)
        {
            string? forwardedProto = req.Headers["X-Forwarded-Proto"];
            if (!string.IsNullOrWhiteSpace(forwardedProto) &&
                string.Equals(forwardedProto.Split(',')[0].Trim(), "https", StringComparison.OrdinalIgnoreCase))
            {
                return "https";
            }
            return string.Equals(req.Url?.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        }

        private static bool IsAllowedLocalLogoFile(string? rawPath, out string resolvedFullPath)
        {
            resolvedFullPath = "";
            if (string.IsNullOrWhiteSpace(rawPath)) return false;
            string trimmed = rawPath.Trim().Trim('"');
            if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri))
            {
                trimmed = fileUri.LocalPath;
            }
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                string full = Path.GetFullPath(trimmed);
                string ext = Path.GetExtension(full).ToLowerInvariant();
                if (ext != ".png" && ext != ".jpg" && ext != ".jpeg" && ext != ".webp" && ext != ".svg" && ext != ".ico")
                    return false;

                string appRoot = ResolveAppRootForStatic();
                string[] allowedRoots =
                {
                    Path.GetFullPath(Path.Combine(appRoot, "logos")) + Path.DirectorySeparatorChar,
                    Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logos")) + Path.DirectorySeparatorChar,
                    Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "logos")) + Path.DirectorySeparatorChar,
                    Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh")) + Path.DirectorySeparatorChar
                };

                bool underAllowed = allowedRoots.Any(r => full.StartsWith(r, StringComparison.OrdinalIgnoreCase));
                if (!underAllowed || !File.Exists(full)) return false;

                resolvedFullPath = full;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string SanitizeHttpLogoUrl(string? logoUrl, string? channelId = null)
        {
            if (string.IsNullOrWhiteSpace(logoUrl)) return "";
            string trimmed = logoUrl.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("/logos/", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("/Web/", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            if (!string.IsNullOrWhiteSpace(channelId) && IsAllowedLocalLogoFile(trimmed, out _))
            {
                return $"/api/logo?id={Uri.EscapeDataString(channelId)}";
            }
            return "";
        }

        private static bool HasCustomHttpHeaders(Channel ch)
        {
            return !string.IsNullOrWhiteSpace(ch.HttpUserAgent) ||
                   !string.IsNullOrWhiteSpace(ch.HttpReferer) ||
                   !string.IsNullOrWhiteSpace(ch.HttpCookie) ||
                   !string.IsNullOrWhiteSpace(ch.HttpOrigin) ||
                   (ch.CustomHeaders != null && ch.CustomHeaders.Count > 0) ||
                   (!string.IsNullOrWhiteSpace(ch.Url) && ch.Url.Contains('|'));
        }

        private static (bool required, string streamType) ClassifyStreamRouterRequirement(Channel ch)
        {
            string src = (ch.SourceType ?? "").ToUpperInvariant();
            string rawUrl = ch.PrimaryUrl ?? ch.Url ?? "";

            if (src == "YOUTUBE" || rawUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) || rawUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
                return (true, "YOUTUBE");
            if (src == "ACESTREAM" || AceEngine.Instance.IsAceStreamUrl(rawUrl))
                return (true, "ACESTREAM");
            if (src == "STALKER" || rawUrl.StartsWith("stalker://", StringComparison.OrdinalIgnoreCase))
                return (true, "STALKER");
            if (src == "GEILTO" || rawUrl.StartsWith("geil://", StringComparison.OrdinalIgnoreCase))
                return (true, "GEILTO");
            if (src == "WEBSTREAM" || rawUrl.StartsWith("webstream://", StringComparison.OrdinalIgnoreCase))
                return (true, "WEBSTREAM");
            if (HasCustomHttpHeaders(ch))
                return (true, "PROTECTED_HEADERS");
            if (ch.SourcesCount > 1)
                return (true, "MULTI_SOURCE");

            return (false, "DIRECT");
        }

        private static string GetPrimaryEpgId(Channel ch)
        {
            var ids = ch.GetEpgIdList();
            if (ids.Count == 0) return "";
            if (ch.PreferredEpgIndex >= 0 && ch.PreferredEpgIndex < ids.Count) return ids[ch.PreferredEpgIndex];
            return ids[0];
        }

        private async Task ServeM3u(HttpListenerRequest req, HttpListenerResponse res, bool isDirect = false)
        {
            var channels = await _db.GetLightweightChannelsAsync();
            string? categoryFilter = req.QueryString["category"]?.Trim();
            bool excludeLocked = req.QueryString["excludeLocked"] == "1" ||
                                 string.Equals(req.QueryString["excludeLocked"], "true", StringComparison.OrdinalIgnoreCase);

            IEnumerable<Channel> filtered = channels;
            if (excludeLocked)
            {
                filtered = filtered.Where(c => !c.IsLocked);
            }
            if (!string.IsNullOrWhiteSpace(categoryFilter) && !string.Equals(categoryFilter, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                filtered = filtered.Where(c => string.Equals(c.Category, categoryFilter, StringComparison.OrdinalIgnoreCase));
            }

            string scheme = GetRequestScheme(req);
            string? reqHost = req.Headers["Host"];
            string lanIp = GetPrimaryLocalIPv4Address();
            string host = !string.IsNullOrWhiteSpace(reqHost) ? reqHost : $"{lanIp}:{_port}";

            var sb = new StringBuilder();
            string playlistName = isDirect ? "StreamMesh Direct Playlist" : "StreamMesh Smart Router Playlist";
            string epgSourcesHeader = "";
            try
            {
                var epgUrls = _db.GetEpgSources().Where(u => !string.IsNullOrWhiteSpace(u) && (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))).ToList();
                if (epgUrls.Count > 0)
                {
                    epgSourcesHeader = $" url-tvg=\"{string.Join(",", epgUrls.Select(u => u.Replace("\"", "'").Replace("\r", "").Replace("\n", "").Trim()))}\"";
                }
            }
            catch { }

            sb.AppendLine($"#EXTM3U name=\"{playlistName}\"{epgSourcesHeader}");

            static string SanitizeAttr(string? s) => (s ?? "").Replace("\"", "'").Replace("\r", "").Replace("\n", "").Trim();
            static string SanitizeTitle(string? s) => (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim();

            foreach (var ch in filtered)
            {
                var (requiresRouter, streamType) = ClassifyStreamRouterRequirement(ch);
                string groupTitle = ch.GroupTitle ?? "Genel";
                if (!isDirect)
                {
                    string groupSuffix = streamType switch
                    {
                        "YOUTUBE" => " [StreamMesh YouTube]",
                        "ACESTREAM" => " [StreamMesh P2P]",
                        "STALKER" => " [StreamMesh Stalker]",
                        "GEILTO" => " [StreamMesh GeilTo]",
                        "WEBSTREAM" => " [StreamMesh Web]",
                        "PROTECTED_HEADERS" => " [StreamMesh Proxy]",
                        "MULTI_SOURCE" => " [StreamMesh Smart Router]",
                        _ => ""
                    };
                    groupTitle = $"{groupTitle}{groupSuffix}";
                }

                string routerUrl = $"{scheme}://{host}/stream/{Uri.EscapeDataString(ch.Id)}";
                string playbackUrl = routerUrl;
                var vlcOpts = new List<string>();

                if (isDirect)
                {
                    string rawCandidate = ch.GetOrderedUrlList().FirstOrDefault() ?? ch.GetUrlList().FirstOrDefault() ?? ch.Url;
                    var (cleanUrl, pipeHeaders) = HlsProxyEngine.ExtractHeadersFromUrl(rawCandidate);
                    bool isDirectHttp = Uri.TryCreate(cleanUrl, UriKind.Absolute, out var parsedDirect) &&
                                        (string.Equals(parsedDirect.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
                                         string.Equals(parsedDirect.Scheme, "https", StringComparison.OrdinalIgnoreCase));

                    if (isDirectHttp && !requiresRouter)
                    {
                        playbackUrl = cleanUrl;
                    }
                    else if (isDirectHttp && (streamType == "PROTECTED_HEADERS" || streamType == "MULTI_SOURCE"))
                    {
                        bool hasExtraHeaders = !string.IsNullOrWhiteSpace(ch.HttpCookie) ||
                                               !string.IsNullOrWhiteSpace(ch.HttpOrigin) ||
                                               pipeHeaders.Keys.Any(k => !string.Equals(k, "User-Agent", StringComparison.OrdinalIgnoreCase) &&
                                                                         !string.Equals(k, "Referer", StringComparison.OrdinalIgnoreCase));
                        if (hasExtraHeaders)
                        {
                            // Keep Smart Router URL so Cookie/Origin/custom headers aren't dropped by direct VLC/TV clients
                            playbackUrl = routerUrl;
                        }
                        else
                        {
                            playbackUrl = cleanUrl;
                            string? ua = !string.IsNullOrWhiteSpace(ch.HttpUserAgent) ? ch.HttpUserAgent : (pipeHeaders.TryGetValue("User-Agent", out var pUa) ? pUa : null);
                            string? refH = !string.IsNullOrWhiteSpace(ch.HttpReferer) ? ch.HttpReferer : (pipeHeaders.TryGetValue("Referer", out var pRef) ? pRef : null);
                            if (!string.IsNullOrWhiteSpace(ua)) vlcOpts.Add($"#EXTVLCOPT:http-user-agent={SanitizeTitle(ua)}");
                            if (!string.IsNullOrWhiteSpace(refH)) vlcOpts.Add($"#EXTVLCOPT:http-referrer={SanitizeTitle(refH)}");
                        }
                    }
                    else
                    {
                        // Non-HTTP special sources (acestream://, stalker://, geil://, webstream://, youtube) cannot play directly on VLC/TV without router
                        playbackUrl = routerUrl;
                    }
                }

                string safeLogo = SanitizeHttpLogoUrl(ch.PrimaryLogoUrl);
                string primaryEpgId = GetPrimaryEpgId(ch);
                string reqFlag = requiresRouter ? "true" : "false";

                sb.AppendLine($"#EXTINF:-1 tvg-id=\"{SanitizeAttr(primaryEpgId)}\" tvg-name=\"{SanitizeAttr(ch.PrimaryName)}\" tvg-logo=\"{SanitizeAttr(safeLogo)}\" group-title=\"{SanitizeAttr(groupTitle)}\" streammesh-required=\"{reqFlag}\" streammesh-type=\"{SanitizeAttr(streamType)}\",{SanitizeTitle(ch.PrimaryName)}");
                foreach (var opt in vlcOpts)
                {
                    sb.AppendLine(opt);
                }
                sb.AppendLine(playbackUrl);
            }

            byte[] buffer = Encoding.UTF8.GetBytes(sb.ToString());
            res.ContentType = "application/x-mpegurl; charset=utf-8";
            string filename = isDirect ? "StreamMesh-Direct.m3u" : "StreamMesh.m3u";
            res.Headers.Add("Content-Disposition", $"attachment; filename=\"{filename}\"");
            await res.OutputStream.WriteAsync(buffer, 0, buffer.Length);
        }

        private async Task ServeChannelsJson(HttpListenerResponse res)
        {
            var channels = await _db.GetLightweightChannelsAsync();
            var payload = channels.Select(c =>
            {
                var (requiresRouter, routerType) = ClassifyStreamRouterRequirement(c);
                var safeLogo = SanitizeHttpLogoUrl(c.PrimaryLogoUrl, c.Id);
                var safeBackdrop = SanitizeHttpLogoUrl(c.BackdropUrl);
                var orderedUrls = c.GetOrderedUrlList();
                var cleanRawUrl = HlsProxyEngine.ExtractHeadersFromUrl(c.PrimaryUrl ?? c.Url).Item1;

                return new
                {
                    c.Id,
                    Name = c.PrimaryName,
                    c.GroupTitle,
                    c.Category,
                    c.Language,
                    c.SourceType,
                    SourcesCount = c.SourcesCount,
                    LogoUrl = safeLogo,
                    BackdropUrl = safeBackdrop,
                    Url = cleanRawUrl,
                    StreamUrl = $"/stream/{Uri.EscapeDataString(c.Id)}",
                    IsStreamMeshRequired = requiresRouter,
                    RouterType = routerType,
                    HasCustomHeaders = HasCustomHttpHeaders(c),
                    EpgId = GetPrimaryEpgId(c),
                    CurrentEpgTitle = c.CurrentEpgTitle == "Yükleniyor..." ? "" : c.CurrentEpgTitle,
                    CurrentEpgTime = c.CurrentEpgTime == "--:--" ? "" : c.CurrentEpgTime,
                    c.Overview,
                    ImdbRating = c.ImdbRating,
                    c.ReleaseYear,
                    c.Cast,
                    c.LastPositionMs,
                    c.PersonalWatchCount,
                    c.IsFavorite,
                    c.IsLocked,
                    c.IsVerified,
                    c.SeasonNumber,
                    c.EpisodeNumber,
                    c.SeriesBaseName,
                    SourceLabels = orderedUrls.Select((_, idx) => $"Kaynak {idx + 1}").ToList()
                };
            });

            await WriteJsonAsync(res, payload);
        }

        private async Task ServeChannelsSignatureJson(HttpListenerResponse res)
        {
            var (count, maxAddedDate, signature) = await _db.GetChannelsSignatureAsync();
            await WriteJsonAsync(res, new
            {
                count,
                maxAddedDate,
                signature
            });
        }

        private static string? _cachedHtmlPath = null;

        private static string ResolveWebIndexPath()
        {
            if (_cachedHtmlPath != null && File.Exists(_cachedHtmlPath))
            {
                return _cachedHtmlPath;
            }

            var candidates = new List<string>
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web", "index.html"),
                Path.Combine(Directory.GetCurrentDirectory(), "Web", "index.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "Web", "index.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "Web", "index.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "Web", "index.html"),
                Path.Combine("Web", "index.html")
            };

            foreach (var path in candidates)
            {
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    if (File.Exists(fullPath))
                    {
                        _cachedHtmlPath = fullPath;
                        return fullPath;
                    }
                }
                catch { }
            }

            return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web", "index.html");
        }

        private async Task ServeHtmlPlayer(HttpListenerRequest req, HttpListenerResponse res)
        {
            try
            {
                string filePath = ResolveWebIndexPath();
                if (File.Exists(filePath))
                {
                    byte[] buffer = await File.ReadAllBytesAsync(filePath);
                    res.ContentType = "text/html; charset=utf-8";
                    res.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                    res.Headers["Pragma"] = "no-cache";
                    res.StatusCode = 200;
                    res.ContentLength64 = buffer.Length;
                    await res.OutputStream.WriteAsync(buffer, 0, buffer.Length);
                    return;
                }

                LogService.LogWarning($"MediaServer: Web player dosyası bulunamadı ({filePath})");
                res.StatusCode = 404;
                byte[] err = Encoding.UTF8.GetBytes("<html><body><h3>StreamMesh Web Player bulunamadı (Web/index.html).</h3></body></html>");
                res.ContentType = "text/html; charset=utf-8";
                await res.OutputStream.WriteAsync(err, 0, err.Length);
            }
            catch (Exception ex)
            {
                LogService.LogError("MediaServer: ServeHtmlPlayer error", ex);
                res.StatusCode = 500;
            }
        }

        private async Task ServeVersionJson(HttpListenerResponse res)
        {
            try
            {
                string ver = UpdateService.GetCurrentVersion();
                var verObj = new
                {
                    version = ver,
                    status = "online",
                    engine = "StreamMesh MediaServer & Smart Router",
                    capabilities = new { dvr = true },
                    features = new[] { "20-Item Paginated Unified Player", "Universal HLS Manifest Rewriter", "SmartRouter", "Zero-Crash Safe Logos" }
                };
                await WriteJsonAsync(res, verObj);
            }
            catch (Exception ex)
            {
                LogService.LogError("MediaServer: ServeVersionJson error", ex);
                res.StatusCode = 500;
            }
        }

        private async Task ServeLogs(HttpListenerRequest req, HttpListenerResponse res)
        {
            try
            {
                string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh", "app.log");
                if (!File.Exists(logPath))
                {
                    byte[] buffer = Encoding.UTF8.GetBytes("Log dosyası henüz oluşturulmadı.");
                    await res.OutputStream.WriteAsync(buffer, 0, buffer.Length);
                    return;
                }

                bool full = req.QueryString["full"] == "true";
                int limit = 500;
                if (int.TryParse(req.QueryString["limit"], out int l))
                    limit = Math.Clamp(l, 1, 10000);

                res.ContentType = "text/plain; charset=utf-8";

                if (full)
                {
                    using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        await fs.CopyToAsync(res.OutputStream);
                    }
                }
                else
                {
                    string content = await ReadLastLinesAsync(logPath, limit);
                    byte[] buffer = Encoding.UTF8.GetBytes(content);
                    await res.OutputStream.WriteAsync(buffer, 0, buffer.Length);
                }
            }
            catch (Exception ex)
            {
                byte[] buffer = Encoding.UTF8.GetBytes("Log okuma hatası: " + ex.Message);
                try { await res.OutputStream.WriteAsync(buffer, 0, buffer.Length); } catch { }
            }
        }

        private async Task<string> ReadLastLinesAsync(string path, int lineCount)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0 || lineCount <= 0) return "";

            long position = fs.Length;
            int newlineCount = 0;
            const int MaxLogReadBytes = 2 * 1024 * 1024;
            int totalReadBytes = 0;
            var chunks = new List<byte[]>();
            var buffer = new byte[65536];

            while (position > 0 && newlineCount <= lineCount && totalReadBytes < MaxLogReadBytes)
            {
                int toRead = (int)Math.Min(Math.Min(position, buffer.Length), MaxLogReadBytes - totalReadBytes);
                if (toRead <= 0) break;
                position -= toRead;
                fs.Seek(position, SeekOrigin.Begin);
                int read = await fs.ReadAsync(buffer, 0, toRead);
                if (read <= 0) break;

                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                chunks.Add(chunk);
                totalReadBytes += read;

                for (int i = read - 1; i >= 0; i--)
                {
                    if (chunk[i] == (byte)'\n')
                    {
                        newlineCount++;
                        if (newlineCount > lineCount) break;
                    }
                }
            }

            chunks.Reverse();
            byte[] combined = new byte[totalReadBytes];
            int offset = 0;
            foreach (var chunk in chunks)
            {
                Buffer.BlockCopy(chunk, 0, combined, offset, chunk.Length);
                offset += chunk.Length;
            }

            // Skip partial leading UTF-8 continuation bytes if we stopped mid-file
            int startIdx = 0;
            if (position > 0)
            {
                while (startIdx < combined.Length && (combined[startIdx] & 0xC0) == 0x80)
                {
                    startIdx++;
                }
            }

            string decoded = Encoding.UTF8.GetString(combined, startIdx, combined.Length - startIdx);
            string[] lines = decoded.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            int skip = Math.Max(0, lines.Length - lineCount);
            if (position > 0 && skip == 0 && lines.Length > 1) skip = 1;
            return string.Join(Environment.NewLine, lines.Skip(skip));
        }

        private Task ServeDebugInfo(HttpListenerResponse res)
        {
            var info = new
            {
                OS = Environment.OSVersion.ToString(),
                DotNetVersion = Environment.Version.ToString(),
                CurrentDirectory = Environment.CurrentDirectory,
                Is64Bit = Environment.Is64BitProcess,
                ProcessName = Process.GetCurrentProcess().ProcessName,
                Port = _port,
                ActiveAceSessions = AceStreamService.Instance.GetActiveSessionsSnapshot().Count
            };
            return WriteJsonAsync(res, info, formatting: Newtonsoft.Json.Formatting.Indented);
        }

        private Task ServeDeviceDescription(HttpListenerResponse res)
        {
            string friendlyName = System.Security.SecurityElement.Escape(
                GetServerPlugin()?.GetString("DeviceFriendlyName", "StreamMesh Media Server") ?? "StreamMesh Media Server");
            string xml = $@"<?xml version=""1.0"" encoding=""utf-8""?>
<root xmlns=""urn:schemas-upnp-org:device-1-0"">
  <specVersion>
    <major>1</major>
    <minor>0</minor>
  </specVersion>
  <device>
    <deviceType>urn:schemas-upnp-org:device:MediaServer:1</deviceType>
    <friendlyName>{friendlyName}</friendlyName>
    <manufacturer>StreamMesh</manufacturer>
    <modelName>StreamMesh Smart Router DLNA Server</modelName>
    <modelNumber>2.0</modelNumber>
    <UDN>uuid:STREAMMESH-MEDIA-SERVER-01</UDN>
    <serviceList>
      <service>
        <serviceType>urn:schemas-upnp-org:service:ContentDirectory:1</serviceType>
        <serviceId>urn:upnp-org:serviceId:ContentDirectory</serviceId>
        <controlURL>/upnp/control/content_directory</controlURL>
        <eventSubURL>/upnp/event/content_directory</eventSubURL>
        <SCPDURL>/upnp/scpd/content_directory.xml</SCPDURL>
      </service>
    </serviceList>
  </device>
</root>";
            return WriteTextAsync(res, xml, "text/xml; charset=utf-8");
        }

        private async Task ServeApiPlay(HttpListenerRequest req, HttpListenerResponse res)
        {
            string id = req.QueryString["id"] ?? "";
            var ch = !string.IsNullOrWhiteSpace(id) ? await _db.GetChannelByIdAsync(id) : null;

            if (ch != null)
            {
                await WriteJsonAsync(res, new { success = true, channel = ch.PrimaryName, streamUrl = $"/stream/{Uri.EscapeDataString(ch.Id)}" });
            }
            else
            {
                res.StatusCode = 404;
            }
        }

        private async Task ServeApiEpgQuery(HttpListenerRequest req, HttpListenerResponse res)
        {
            string id = req.QueryString["id"] ?? "";
            string name = req.QueryString["name"] ?? "";
            var epgService = new EpgService();

            Channel? ch = null;
            if (!string.IsNullOrEmpty(id))
            {
                ch = await _db.GetChannelByIdAsync(id);
            }
            if (ch == null && !string.IsNullOrEmpty(name))
            {
                ch = new Channel { Name = name };
            }

            if (ch == null)
            {
                res.StatusCode = 400;
                return;
            }

            var programs = await epgService.GetChannelEpgHistoryAsync(ch);
            var now = DateTime.Now;
            var currentProg = programs.FirstOrDefault(p => now >= p.StartTime && now <= p.EndTime);
            var nextProg = programs.FirstOrDefault(p => p.StartTime > now);

            var result = new
            {
                channel = ch.PrimaryName,
                current = currentProg != null ? new
                {
                    title = currentProg.Title,
                    desc = currentProg.Description,
                    start = currentProg.StartTime.ToString("HH:mm"),
                    end = currentProg.EndTime.ToString("HH:mm"),
                    timeRange = $"{currentProg.StartTime:HH:mm} - {currentProg.EndTime:HH:mm}"
                } : null,
                next = nextProg != null ? new
                {
                    title = nextProg.Title,
                    desc = nextProg.Description,
                    start = nextProg.StartTime.ToString("HH:mm"),
                    end = nextProg.EndTime.ToString("HH:mm"),
                    timeRange = $"{nextProg.StartTime:HH:mm} - {nextProg.EndTime:HH:mm}"
                } : null,
                programs = programs.Take(25).Select(p => new
                {
                    title = p.Title,
                    desc = p.Description,
                    startTime = p.StartTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    endTime = p.EndTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    timeRange = $"{p.StartTime:HH:mm} - {p.EndTime:HH:mm}"
                })
            };

            await WriteJsonAsync(res, result);
        }

        private async Task ServeApiEpgBatch(HttpListenerRequest req, HttpListenerResponse res)
        {
            var channels = await _db.GetLightweightChannelsAsync();
            var epgService = new EpgService();
            var epgDict = await epgService.GetCurrentEpgsAsync(channels);

            var result = new Dictionary<string, object>();
            foreach (var ch in channels)
            {
                if (epgDict.TryGetValue(ch.Id, out var prog))
                {
                    result[ch.Id] = new
                    {
                        title = prog.Title,
                        time = $"{prog.StartTime:HH:mm} - {prog.EndTime:HH:mm}"
                    };
                }
            }

            await WriteJsonAsync(res, result);
        }

        private async Task ServeApiEpgGuide(HttpListenerRequest req, HttpListenerResponse res)
        {
            DateTime now = DateTime.Now;
            var epgPlugin = PluginManager.Instance.GetPluginById("epg_guide");
            if (epgPlugin != null && !epgPlugin.IsEnabled)
            {
                await WriteJsonAsync(res, new
                {
                    disabled = true,
                    generatedAt = now.ToString("yyyy-MM-ddTHH:mm:ss"),
                    items = Array.Empty<object>()
                });
                return;
            }

            var channels = await _db.GetTopLiveTvChannelsAsync(350);

            var programs = await _db.GetEpgProgramsInRangeAsync(now.AddHours(-3), now.AddHours(9));
            var progLookup = new Dictionary<string, List<EpgProgram>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in programs)
            {
                string key = ChannelUtils.NormalizeForMatch(p.ChannelName);
                if (string.IsNullOrEmpty(key)) continue;
                if (!progLookup.TryGetValue(key, out var list))
                {
                    list = new List<EpgProgram>();
                    progLookup[key] = list;
                }
                list.Add(p);
            }

            var items = new List<object>();
            foreach (var ch in channels)
            {
                var matched = new List<EpgProgram>();
                foreach (var idCandidate in ch.GetEpgIdList())
                {
                    string k = ChannelUtils.NormalizeForMatch(idCandidate);
                    if (!string.IsNullOrEmpty(k) && progLookup.TryGetValue(k, out var list)) matched.AddRange(list);
                }
                if (matched.Count == 0)
                {
                    string nameKey = ChannelUtils.NormalizeForMatch(ch.CleanName ?? ch.PrimaryName);
                    if (!string.IsNullOrEmpty(nameKey) && progLookup.TryGetValue(nameKey, out var list)) matched.AddRange(list);
                }

                var ordered = matched.OrderBy(p => p.StartTime).GroupBy(p => p.StartTime).Select(g => g.First()).ToList();
                var cur = ordered.FirstOrDefault(p => now >= p.StartTime && now <= p.EndTime) ?? ordered.FirstOrDefault();
                var nxt = ordered.FirstOrDefault(p => p.StartTime > now);

                items.Add(new
                {
                    id = ch.Id,
                    name = ch.PrimaryName,
                    logo = ch.PrimaryLogoUrl,
                    group = ch.GroupTitle,
                    currentTitle = cur != null ? cur.Title : (ch.CurrentEpgTitle ?? "Canlı Yayın"),
                    currentTime = cur != null ? $"{cur.StartTime:HH:mm} - {cur.EndTime:HH:mm}" : "--:--",
                    nextTitle = nxt != null ? $"{nxt.StartTime:HH:mm} {nxt.Title}" : "--:--",
                    desc = cur?.Description ?? ""
                });
            }

            await WriteJsonAsync(res, new
            {
                generatedAt = now.ToString("yyyy-MM-ddTHH:mm:ss"),
                items
            });
        }

        private async Task ServeApiYtResolve(HttpListenerRequest req, HttpListenerResponse res)
        {
            string url = req.QueryString["url"] ?? "";
            var yt = new YoutubeEngine();
            string? resolved = await yt.GetStreamUrlAsync(url);

            await WriteJsonAsync(res, new { Original = url, Resolved = resolved, Success = !string.IsNullOrEmpty(resolved) });
        }

        private async Task ServeApiLogosFind(HttpListenerRequest req, HttpListenerResponse res)
        {
            string q = req.QueryString["q"] ?? "";
            var results = await LogoSearchEngine.SearchLogosAsync(q);
            await WriteJsonAsync(res, results);
        }

        private async Task ServeApiChannelLogoAsync(HttpListenerRequest req, HttpListenerResponse res)
        {
            string id = req.QueryString["id"] ?? "";
            if (string.IsNullOrWhiteSpace(id))
            {
                res.StatusCode = 400;
                return;
            }

            var ch = await _db.GetChannelByIdAsync(id);
            if (ch == null || !IsAllowedLocalLogoFile(ch.PrimaryLogoUrl, out string fullPath))
            {
                res.StatusCode = 404;
                return;
            }

            string ext = Path.GetExtension(fullPath).ToLowerInvariant();
            res.ContentType = ext switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".svg" => "image/svg+xml",
                ".ico" => "image/x-icon",
                _ => "application/octet-stream"
            };
            res.Headers.Add("Cache-Control", "public, max-age=3600");
            byte[] bytes = await File.ReadAllBytesAsync(fullPath);
            res.StatusCode = 200;
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        }

        private async Task ServeApiChannelsSearch(HttpListenerRequest req, HttpListenerResponse res)
        {
            string q = req.QueryString["q"] ?? "";
            string source = req.QueryString["source"] ?? "Tümü";
            string category = req.QueryString["category"] ?? "Tüm Kategoriler";
            string lang = req.QueryString["lang"] ?? "Tüm Diller";
            var results = await new GlobalSearchEngine().SearchGlobalAsync(q, source, category, lang);
            await WriteJsonAsync(res, results);
        }

        private async Task ServeApiLogsErrors(HttpListenerResponse res)
        {
            try
            {
                string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamMesh", "app.log");
                if (File.Exists(logPath))
                {
                    var errors = File.ReadAllLines(logPath).Where(l => l.Contains("[ERROR]")).TakeLast(50).ToList();
                    await WriteJsonAsync(res, errors);
                }
                else { res.StatusCode = 404; }
            }
            catch { res.StatusCode = 500; }
        }

        private Task ServeApiM3uSources(HttpListenerResponse res)
        {
            var sources = _db.GetM3uSources();
            return WriteJsonAsync(res, sources);
        }

        private async Task ServeProxyStream(HttpListenerRequest req, HttpListenerResponse res)
        {
            string url = req.QueryString["url"] ?? "";
            string id = req.QueryString["id"] ?? "";
            string cid = req.QueryString["cid"] ?? "";

            if (!string.IsNullOrEmpty(url))
            {
                Channel? ch = !string.IsNullOrWhiteSpace(cid) ? await _db.GetChannelByIdAsync(cid) : null;
                await ProxyDirectUrlAsync(url, req, res, ch);
            }
            else if (!string.IsNullOrEmpty(id))
            {
                await HandleSmartRouterStreamAsync(id, req, res);
            }
            else
            {
                res.StatusCode = 400;
            }
        }

        private static object SerializePlugin(IPlugin p) => new
        {
            id = p.Id,
            name = p.Name,
            category = p.Category,
            version = p.Version,
            author = p.Author,
            icon = p.Icon,
            isEnabled = p.IsEnabled,
            status = p.Status,
            statusMessage = p.StatusMessage,
            description = p.Description,
            settings = p.Settings.Select(s => new
            {
                key = s.Key,
                label = s.Label,
                value = s.Type == PluginSettingType.Password && !string.IsNullOrEmpty(s.Value) ? "****" : s.Value,
                defaultValue = s.Type == PluginSettingType.Password && !string.IsNullOrEmpty(s.DefaultValue) ? "****" : s.DefaultValue,
                type = s.Type.ToString().ToLowerInvariant(),
                options = s.Options,
                description = s.Description
            }).ToList(),
            stats = p.GetStatistics()
        };

        private Task ServePluginsList(HttpListenerResponse res)
        {
            var all = PluginManager.Instance.GetAllPlugins().ToList();
            return WriteJsonAsync(res, new
            {
                total = all.Count,
                active = all.Count(p => p.IsEnabled),
                plugins = all.Select(SerializePlugin).ToList()
            });
        }

        private static async Task<Newtonsoft.Json.Linq.JObject?> ReadJsonRequestAsync(HttpListenerRequest req)
        {
            using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
            string body = await reader.ReadToEndAsync();
            return string.IsNullOrWhiteSpace(body) ? null : Newtonsoft.Json.Linq.JObject.Parse(body);
        }

        private async Task HandlePluginToggle(HttpListenerRequest req, HttpListenerResponse res)
        {
            Newtonsoft.Json.Linq.JObject? body;
            try
            {
                body = await ReadJsonRequestAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                await WriteJsonAsync(res, new { error = "Geçersiz JSON verisi" }, statusCode: 400);
                return;
            }

            string id = body?["id"]?.ToString() ?? "";
            var plugin = PluginManager.Instance.GetPluginById(id);
            if (plugin == null)
            {
                res.StatusCode = 404;
                return;
            }

            bool enabled = (body?["enabled"] != null && bool.TryParse(body["enabled"]!.ToString(), out bool parsedEnabled))
                ? parsedEnabled
                : !plugin.IsEnabled;
            PluginManager.Instance.SetPluginEnabled(id, enabled);
            await WriteJsonAsync(res, new { success = true, plugin = SerializePlugin(plugin) });
        }

        private static (bool ok, string value, string error) ValidatePluginSetting(PluginSettingItem target, string rawVal)
        {
            string val = (rawVal ?? "").Trim();
            if (target.Type == PluginSettingType.Boolean)
            {
                string low = val.ToLowerInvariant();
                if (low != "true" && low != "false")
                    return (false, "", $"'{target.Label}' için geçerli bir mantıksal değer (true/false) gerekli.");
                return (true, low, "");
            }
            if (target.Type == PluginSettingType.Number)
            {
                if (!int.TryParse(val, out int num))
                    return (false, "", $"'{target.Label}' geçerli bir tam sayı olmalıdır.");
                if (target.Key.EndsWith("Port", StringComparison.OrdinalIgnoreCase) && (num < 1 || num > 65535))
                    return (false, "", $"'{target.Label}' 1 ile 65535 arasında olmalıdır.");
                if (!target.Key.EndsWith("Port", StringComparison.OrdinalIgnoreCase) && num < 0)
                    return (false, "", $"'{target.Label}' negatif olamaz.");
                return (true, num.ToString(), "");
            }
            if (target.Type == PluginSettingType.Select && target.Options != null && target.Options.Count > 0)
            {
                if (!target.Options.Contains(val))
                    return (false, "", $"'{target.Label}' için geçersiz seçenek.");
                return (true, val, "");
            }
            if (string.Equals(target.Key, "ParentalPin", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(val) &&
                !System.Text.RegularExpressions.Regex.IsMatch(val, @"^\d{4}$"))
            {
                return (false, "", "Güvenlik PIN kodu 4 haneli rakamlardan oluşmalıdır.");
            }
            return (true, val.Length > 512 ? val.Substring(0, 512) : val, "");
        }

        private async Task HandlePluginSettings(HttpListenerRequest req, HttpListenerResponse res)
        {
            Newtonsoft.Json.Linq.JObject? body;
            try
            {
                body = await ReadJsonRequestAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                await WriteJsonAsync(res, new { error = "Geçersiz JSON verisi" }, statusCode: 400);
                return;
            }

            string id = body?["id"]?.ToString() ?? "";
            var plugin = PluginManager.Instance.GetPluginById(id);
            if (plugin == null)
            {
                res.StatusCode = 404;
                return;
            }

            if (body?["settings"] is Newtonsoft.Json.Linq.JArray settingsArr)
            {
                var pending = new List<(PluginSettingItem Target, string Value)>();
                foreach (var item in settingsArr)
                {
                    string key = item["key"]?.ToString() ?? "";
                    string val = item["value"]?.ToString() ?? "";
                    var target = plugin.Settings.FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
                    if (target == null) continue;
                    if (target.Type == PluginSettingType.Password && val == "****")
                        continue;

                    var check = ValidatePluginSetting(target, val);
                    if (!check.ok)
                    {
                        await WriteJsonAsync(res, new { error = check.error }, statusCode: 400);
                        return;
                    }
                    pending.Add((target, check.value));
                }

                foreach (var (target, value) in pending)
                {
                    target.Value = value;
                }
                PluginManager.Instance.SavePluginSettings(plugin);
            }

            await WriteJsonAsync(res, new { success = true, message = "Ayarlar kaydedildi", plugin = SerializePlugin(plugin) });
        }

        private async Task HandlePinVerify(HttpListenerRequest req, HttpListenerResponse res)
        {
            Newtonsoft.Json.Linq.JObject? body;
            try
            {
                body = await ReadJsonRequestAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                await WriteJsonAsync(res, new { error = "Geçersiz JSON verisi" }, statusCode: 400);
                return;
            }

            string enteredPin = body?["pin"]?.ToString() ?? "";
            var auth = PluginManager.Instance.GetPluginById("user_auth") as UserAuthPlugin;
            bool pinEnabled = auth != null && auth.IsEnabled && auth.GetBool("EnableParentalPin");
            bool ok = !pinEnabled || auth!.VerifyPin(enteredPin);
            await WriteJsonAsync(res, new { valid = ok, pinRequired = pinEnabled }, statusCode: ok ? 200 : 403);
        }

        private async Task HandleFavoriteToggle(HttpListenerRequest req, HttpListenerResponse res)
        {
            Newtonsoft.Json.Linq.JObject? body;
            try
            {
                body = await ReadJsonRequestAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                await WriteJsonAsync(res, new { error = "Geçersiz JSON verisi" }, statusCode: 400);
                return;
            }

            string id = body?["id"]?.ToString() ?? "";
            var ch = await _db.GetChannelByIdAsync(id);
            if (ch == null)
            {
                await WriteJsonAsync(res, new { error = "Kanal bulunamadı" }, statusCode: 404);
                return;
            }

            bool nextState = body?["isFavorite"] != null && bool.TryParse(body["isFavorite"]!.ToString(), out bool parsedFav)
                ? parsedFav
                : !ch.IsFavorite;

            bool updated = await _db.UpdateChannelFavoriteAsync(id, nextState);
            await WriteJsonAsync(res, new { success = updated, id, isFavorite = nextState });
        }

        private async Task HandleWatchProgress(HttpListenerRequest req, HttpListenerResponse res)
        {
            Newtonsoft.Json.Linq.JObject? body;
            try
            {
                body = await ReadJsonRequestAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                await WriteJsonAsync(res, new { error = "Geçersiz JSON verisi" }, statusCode: 400);
                return;
            }

            string id = body?["id"]?.ToString() ?? "";
            long posMs = 0;
            if (body?["positionMs"] != null && long.TryParse(body["positionMs"]!.ToString(), out long parsedPos))
            {
                posMs = Math.Max(0, parsedPos);
            }

            bool updated = await _db.UpdateChannelPositionAsync(id, posMs);
            await WriteJsonAsync(res, new { success = updated, id, lastPositionMs = posMs }, statusCode: updated ? 200 : 404);
        }

        private async Task<HlsSessionInfo?> FindDvrSessionAsync(string? channelId, string? infohash)
        {
            if (!string.IsNullOrWhiteSpace(infohash))
            {
                string hash = infohash.Replace("acestream://", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
                if (System.Text.RegularExpressions.Regex.IsMatch(hash, "^[a-f0-9]{40}$"))
                {
                    var aceSession = HlsProxyEngine.Instance.GetSession($"ace_{hash}");
                    if (aceSession != null) return aceSession;
                }
            }

            if (!string.IsNullOrWhiteSpace(channelId))
            {
                var ch = await _db.GetChannelByIdAsync(channelId.Trim());
                if (ch != null)
                {
                    string aceHash = AceEngine.Instance.ExtractAceId(ch.Url);
                    if (!string.IsNullOrEmpty(aceHash))
                    {
                        var aceSession = HlsProxyEngine.Instance.GetSession($"ace_{aceHash.ToLowerInvariant()}");
                        if (aceSession != null) return aceSession;
                    }

                    foreach (var rawUrl in ch.GetUrlList())
                    {
                        var s = HlsProxyEngine.Instance.GetSession(rawUrl);
                        if (s != null) return s;
                    }

                    var byUrl = HlsProxyEngine.Instance.GetSession(ch.Url);
                    if (byUrl != null) return byUrl;
                }
            }

            return null;
        }

        private async Task ServeApiDvrStatusAsync(HttpListenerRequest req, HttpListenerResponse res)
        {
            string? id = req.QueryString["id"];
            string? infohash = req.QueryString["infohash"];
            var session = await FindDvrSessionAsync(id, infohash);
            if (session == null)
            {
                await WriteJsonAsync(res, new
                {
                    active = false,
                    hasDvrWindow = false,
                    isLive = true,
                    isPaused = false,
                    earliestSec = 0,
                    latestSec = 0,
                    windowSec = 0
                });
                return;
            }

            var (earliestSec, latestSec) = HlsProxyEngine.Instance.GetSeekableWindowSeconds(session);
            await WriteJsonAsync(res, new
            {
                active = true,
                sessionId = session.SessionId,
                isLive = session.IsLive,
                isPaused = session.IsPaused,
                hasDvrWindow = session.HasDvrWindow || (latestSec - earliestSec >= 20),
                earliestSec = Math.Round(earliestSec, 1),
                latestSec = Math.Round(latestSec, 1),
                windowSec = Math.Round(Math.Max(0, latestSec - earliestSec), 1),
                totalDurationSec = Math.Round(session.TotalDurationSeconds, 1)
            });
        }

        private async Task HandleApiDvrPauseAsync(HttpListenerRequest req, HttpListenerResponse res)
        {
            Newtonsoft.Json.Linq.JObject? body;
            try
            {
                body = await ReadJsonRequestAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                await WriteJsonAsync(res, new { error = "Geçersiz JSON verisi" }, statusCode: 400);
                return;
            }

            string? id = body?["id"]?.ToString();
            string? infohash = body?["infohash"]?.ToString();
            bool paused = body?["paused"]?.ToObject<bool>() ?? false;

            var session = await FindDvrSessionAsync(id, infohash);
            if (session == null)
            {
                await WriteJsonAsync(res, new { success = false, active = false });
                return;
            }

            HlsProxyEngine.Instance.SetSessionPaused(session, paused);
            await WriteJsonAsync(res, new { success = true, active = true, isPaused = session.IsPaused });
        }

        private static string MapWebPluginAction(string pluginId, string requestedAction)
        {
            if (!string.IsNullOrWhiteSpace(requestedAction) &&
                !string.Equals(requestedAction, "test", StringComparison.OrdinalIgnoreCase))
            {
                return requestedAction;
            }

            return pluginId.ToLowerInvariant() switch
            {
                "epg_guide" => "CleanOldData",
                "stream_resolution" => "ResetBuffer",
                "local_network_server" => "TestPortAvailability",
                "metadata_enricher" => "TestMetadataConnection",
                "xtream_client" => "TestAllAccounts",
                "github_sync" => "StartSync",
                "p2p_stats" => "TestEngine",
                "auto_updater" => "CheckForUpdates",
                "system_maintenance" => "RunMaintenance",
                "user_auth" => "TestPin",
                "global_search" => "TestSearch",
                "geil_to_provider" => "SyncAll",
                "web_streaming_hub" => "AnalyzeOrSync",
                "hdfilmcehennemi_site" or "diziyou_site" or "artidijitalmedya_site" => "Test",
                _ => "Test"
            };
        }

        private async Task HandlePluginAction(HttpListenerRequest req, HttpListenerResponse res)
        {
            Newtonsoft.Json.Linq.JObject? body;
            try
            {
                body = await ReadJsonRequestAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                await WriteJsonAsync(res, new { error = "Geçersiz JSON verisi" }, statusCode: 400);
                return;
            }

            string id = body?["id"]?.ToString() ?? "";
            string rawAction = body?["action"]?.ToString() ?? "test";
            var plugin = PluginManager.Instance.GetPluginById(id);
            if (plugin == null)
            {
                res.StatusCode = 404;
                return;
            }

            string resolvedAction = MapWebPluginAction(plugin.Id, rawAction);
            string result = await PluginManager.Instance.ExecutePluginActionAsync(plugin.Id, resolvedAction);
            await WriteJsonAsync(res, new { success = true, result, plugin = SerializePlugin(plugin) });
        }

        private static string ResolveAppRootForStatic()
        {
            string webIndex = ResolveWebIndexPath();
            string? webDir = Path.GetDirectoryName(webIndex);
            return webDir != null ? Path.GetFullPath(Path.Combine(webDir, "..")) : AppDomain.CurrentDomain.BaseDirectory;
        }

        private async Task<bool> TryServeStaticAsset(string rawPath, HttpListenerResponse res)
        {
            string relPath = rawPath.TrimStart('/');
            if (string.Equals(rawPath, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
            {
                relPath = "logos/StreamMesh_Icon.ico";
            }

            if (!relPath.StartsWith("Web/", StringComparison.OrdinalIgnoreCase) &&
                !relPath.StartsWith("logos/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string root = ResolveAppRootForStatic();
            string webRoot = Path.GetFullPath(Path.Combine(root, "Web")) + Path.DirectorySeparatorChar;
            string logosRoot = Path.GetFullPath(Path.Combine(root, "logos")) + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar)));

            if (!fullPath.StartsWith(webRoot, StringComparison.OrdinalIgnoreCase) &&
                !fullPath.StartsWith(logosRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!File.Exists(fullPath)) return false;

            string ext = Path.GetExtension(fullPath).ToLowerInvariant();
            res.ContentType = ext switch
            {
                ".html" => "text/html; charset=utf-8",
                ".js" => "application/javascript; charset=utf-8",
                ".css" => "text/css; charset=utf-8",
                ".json" => "application/json; charset=utf-8",
                ".png" => "image/png",
                ".jpg" => "image/jpeg",
                ".svg" => "image/svg+xml",
                ".ico" => "image/x-icon",
                ".webp" => "image/webp",
                ".woff2" => "font/woff2",
                ".m3u8" => "application/vnd.apple.mpegurl",
                ".map" => "application/json; charset=utf-8",
                _ => "application/octet-stream"
            };

            if (ext == ".html" || ext == ".js" || ext == ".css")
            {
                res.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
                res.Headers["Pragma"] = "no-cache";
            }

            byte[] bytes = await File.ReadAllBytesAsync(fullPath);
            res.StatusCode = 200;
            res.ContentLength64 = bytes.Length;
            await res.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            return true;
        }
    }
}
