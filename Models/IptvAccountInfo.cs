using System;

namespace StreamMesh.Models
{
    /// <summary>
    /// Represents parsed IPTV provider account credentials and server endpoint.
    /// </summary>
    public class IptvAccountInfo
    {
        public string Scheme { get; set; } = "http";
        public string HostWithPort { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
        public int ConfidenceScore { get; set; } = 0;
        public string PreferredUserAgent { get; set; } = "";

        public string SignatureKey => $"{HostWithPort}/{Username}/{Password}".ToLowerInvariant();
        public string DisplaySummary => $"{Username} @ {HostWithPort}";

        public static IptvAccountInfo FromAccount(IptvAccount? acc)
        {
            if (acc == null) return new IptvAccountInfo();
            string server = (acc.ServerUrl ?? "").Trim();
            string scheme = server.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
            string normalizedHost = StreamMesh.Core.Media.Iptv.IptvUrlParser.ExtractHostAndPort(server);
            return new IptvAccountInfo
            {
                Scheme = scheme,
                HostWithPort = string.IsNullOrWhiteSpace(normalizedHost) ? server : normalizedHost,
                Username = acc.Username ?? "",
                Password = acc.Password ?? ""
            };
        }
    }
}
