using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace RepoXR.Standalone
{
    /// <summary>
    /// The self-test's network checks, without Unity (they run on a worker thread, and on the Mac in tests).
    /// Each returns (ok, detail); none throws
    /// </summary>
    public static class DiagProbes
    {
        // GetCMListForConnect: the WebSocket servers SteamKit connects to (SteamKitBackend.Protocol)
        public const string SteamDirectoryUrl = "https://api.steampowered.com/ISteamDirectory/GetCMListForConnect/v1/?cellid=0";

        // The Photon name server R.E.P.O. connects to first (UDP 27000 with the game's alternative ports, WSS on 443)
        public const string PhotonNameServer = "ns.photonengine.io";

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

        public static async Task<(bool ok, string detail)> Dns(string host)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var addresses = await System.Net.Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                if (addresses.Length == 0)
                    return (false, $"{host}: no address");
                return (true, $"{host} -> {addresses.Length} address(es), {watch.ElapsedMilliseconds} ms");
            }
            catch (Exception e)
            {
                return (false, $"{host}: {Short(e)}");
            }
        }

        /// <summary>HTTPS GET; the body on success</summary>
        public static async Task<(bool ok, string detail, string body)> Get(string url)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                using var response = await Http.GetAsync(url).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var ok = response.IsSuccessStatusCode;
                return (ok, $"HTTP {(int)response.StatusCode}, {watch.ElapsedMilliseconds} ms", ok ? body : null);
            }
            catch (Exception e)
            {
                return (false, Short(e), null);
            }
        }

        public static async Task<(bool ok, string detail)> Tcp(string host, int port, int timeoutMs = 5000)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                using var client = new TcpClient();
                var connect = client.ConnectAsync(host, port);
                if (await Task.WhenAny(connect, Task.Delay(timeoutMs)).ConfigureAwait(false) != connect)
                    return (false, $"{host}:{port} timed out after {timeoutMs} ms");
                await connect.ConfigureAwait(false);
                return (true, $"{host}:{port} in {watch.ElapsedMilliseconds} ms");
            }
            catch (Exception e)
            {
                return (false, $"{host}:{port}: {Short(e)}");
            }
        }

        /// <summary>A WebSocket handshake with a Steam server, the way SteamKit opens it (wss://host:port/cmsocket/)</summary>
        public static async Task<(bool ok, string detail)> SteamWebSocket(string host, int port, int timeoutMs = 5000)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                using var socket = new ClientWebSocket();
                using var cancel = new CancellationTokenSource(timeoutMs);
                await socket.ConnectAsync(new Uri($"wss://{host}:{port}/cmsocket/"), cancel.Token).ConfigureAwait(false);
                var connected = $"{host}:{port} in {watch.ElapsedMilliseconds} ms";
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
                return (true, connected);
            }
            catch (OperationCanceledException)
            {
                return (false, $"{host}:{port} timed out after {timeoutMs} ms");
            }
            catch (Exception e)
            {
                return (false, $"{host}:{port}: {Short(e)}");
            }
        }

        /// <summary>Steam's server list over HTTPS, then a WebSocket handshake with the first servers that answer</summary>
        public static async Task<(bool ok, string detail)> SteamCm()
        {
            var (ok, detail, body) = await Get(SteamDirectoryUrl).ConfigureAwait(false);
            if (!ok)
                return (false, "server list: " + detail);

            var servers = DiagText.ParseCmList(body);
            if (servers.Count == 0)
                return (false, "server list has no WebSocket servers");

            var failures = 0;
            foreach (var (host, port) in servers.Take(3))
            {
                var (wsOk, wsDetail) = await SteamWebSocket(host, port).ConfigureAwait(false);
                if (wsOk)
                    return (true, $"{servers.Count} servers, WebSocket to {wsDetail}");
                failures++;
                Trace($"[Diag] Steam server {wsDetail}");
            }
            return (false, $"{servers.Count} servers listed, the first {failures} refused WebSocket (firewall, VPN or DNS?)");
        }

        /// <summary>Where probe details go besides the result (the diagnostic log)</summary>
        public static Action<string> Trace = _ => { };

        private static string Short(Exception e)
        {
            while (e.InnerException != null && (e is AggregateException || e is HttpRequestException))
                e = e.InnerException;
            return e switch
            {
                SocketException s => $"{s.SocketErrorCode} ({s.Message})",
                WebException w => $"{w.Status} ({w.Message})",
                TaskCanceledException => "timed out",
                _ => $"{e.GetType().Name}: {e.Message}",
            };
        }
    }
}
