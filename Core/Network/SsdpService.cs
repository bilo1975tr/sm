using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace StreamMesh.Core.Network
{
    public class SsdpService
    {
        private UdpClient? _udp;
        private UdpClient? _listenUdp;
        private bool _isRunning = false;
        private readonly string _uuid = Guid.NewGuid().ToString();

        private int _port = 8088;

        public void Start(int port = 8088)
        {
            if (_isRunning) return;
            _port = port;
            _isRunning = true;
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

            Task.Run(() => ListenLoop());
            Task.Run(() => AnnounceLoop(port));
        }

        public void Stop()
        {
            _isRunning = false;
            try { _udp?.Close(); _udp?.Dispose(); } catch { }
            try { _listenUdp?.Close(); _listenUdp?.Dispose(); } catch { }
            _udp = null;
            _listenUdp = null;
        }

        private async Task ListenLoop()
        {
            try
            {
                using var listener = new UdpClient();
                _listenUdp = listener;
                listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Client.Bind(new IPEndPoint(IPAddress.Any, 1900));
                try
                {
                    listener.JoinMulticastGroup(IPAddress.Parse("239.255.255.250"));
                }
                catch { }

                while (_isRunning)
                {
                    try
                    {
                        var result = await listener.ReceiveAsync().ConfigureAwait(false);
                        string msg = Encoding.UTF8.GetString(result.Buffer);
                        if (msg.Contains("ssdp:discover", StringComparison.OrdinalIgnoreCase))
                        {
                            string response = $"HTTP/1.1 200 OK\r\n" +
                                $"CACHE-CONTROL: max-age=1800\r\n" +
                                $"DATE: {DateTime.UtcNow:R}\r\n" +
                                $"EXT:\r\n" +
                                $"LOCATION: http://{GetLocalIp()}:{_port}/desc.xml\r\n" +
                                $"SERVER: Windows/10 UPnP/1.0 StreamMesh/1.8\r\n" +
                                $"ST: upnp:rootdevice\r\n" +
                                $"USN: uuid:{_uuid}::upnp:rootdevice\r\n\r\n";
                            byte[] respBytes = Encoding.UTF8.GetBytes(response);
                            await listener.SendAsync(respBytes, respBytes.Length, result.RemoteEndPoint).ConfigureAwait(false);
                        }
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException) when (!_isRunning) { break; }
                    catch { }
                }
            }
            catch { }
            finally
            {
                _listenUdp = null;
            }
        }

        private async Task AnnounceLoop(int port)
        {
            var ep = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
            try
            {
                while (_isRunning && _udp != null)
                {
                    try
                    {
                        string msg = $"NOTIFY * HTTP/1.1\r\n" +
                            $"HOST: 239.255.255.250:1900\r\n" +
                            $"CACHE-CONTROL: max-age=1800\r\n" +
                            $"LOCATION: http://{GetLocalIp()}:{port}/desc.xml\r\n" +
                            $"NT: upnp:rootdevice\r\n" +
                            $"NTS: ssdp:alive\r\n" +
                            $"USN: uuid:{_uuid}::upnp:rootdevice\r\n\r\n";
                        byte[] buffer = Encoding.UTF8.GetBytes(msg);
                        var udp = _udp;
                        if (udp == null || !_isRunning) break;
                        await udp.SendAsync(buffer, buffer.Length, ep).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException) when (!_isRunning) { break; }
                    catch { }

                    int intervalSec = 30;
                    try
                    {
                        var srvPlugin = StreamMesh.Core.Plugins.PluginManager.Instance.GetPluginById("local_network_server") as StreamMesh.Core.Plugins.LocalNetworkServerPlugin;
                        if (srvPlugin != null)
                        {
                            intervalSec = Math.Clamp(srvPlugin.GetInt("AnnounceIntervalSeconds", 30), 5, 300);
                        }
                    }
                    catch { }

                    await Task.Delay(intervalSec * 1000).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private static string GetLocalIp()
        {
            return MediaServer.GetPrimaryLocalIPv4Address();
        }
    }
}
