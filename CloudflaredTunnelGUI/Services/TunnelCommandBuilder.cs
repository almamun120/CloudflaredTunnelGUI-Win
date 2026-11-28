using System;
using System.Text;
using CloudflaredTunnelGUI.Models;

namespace CloudflaredTunnelGUI.Services
{
    /// <summary>Builds the cloudflared command line for each tunnel type.</summary>
    public static class TunnelCommandBuilder
    {
        /// <summary>Removes http(s):// and trailing slashes from a hostname the user typed.</summary>
        public static string CleanHost(string hostname)
        {
            string h = (hostname ?? "").Trim();
            if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h.Substring(8);
            else if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h.Substring(7);
            return h.TrimEnd('/');
        }

        public static bool IsWebProtocol(string protocol)
        {
            string p = (protocol ?? "").ToLowerInvariant();
            return p == "http" || p == "https";
        }

        public static string Build(TunnelProfile p)
        {
            return Build(p, false);
        }

        /// <summary>Same as Build, but with the service-token secret masked (safe to print in the log).</summary>
        public static string BuildForLog(TunnelProfile p)
        {
            return Build(p, true);
        }

        private static string Build(TunnelProfile p, bool maskSecrets)
        {
            var sb = new StringBuilder();

            switch (p.TunnelType)
            {
                case TunnelType.Client:
                    // Phone/PC side: forward 127.0.0.1:<port> to the remote tunnel hostname (raw TCP).
                    sb.AppendFormat("access tcp --hostname \"{0}\" --url 127.0.0.1:{1}", CleanHost(p.Hostname), p.Port);
                    if (!string.IsNullOrWhiteSpace(p.ServiceTokenId) && !string.IsNullOrWhiteSpace(p.ServiceTokenSecret))
                    {
                        sb.AppendFormat(" --service-token-id \"{0}\" --service-token-secret \"{1}\"",
                            p.ServiceTokenId.Trim(), maskSecrets ? "********" : p.ServiceTokenSecret.Trim());
                    }
                    break;

                case TunnelType.Named:
                    sb.AppendFormat("tunnel --no-autoupdate --config \"{0}\" run \"{1}\"",
                        p.ConfigFilePath,
                        string.IsNullOrWhiteSpace(p.TunnelName) ? p.TunnelId : p.TunnelName);
                    break;

                default:
                    sb.Append("tunnel --no-autoupdate");
                    if (string.Equals(p.Protocol, "https", StringComparison.OrdinalIgnoreCase))
                        sb.Append(" --no-tls-verify");
                    sb.AppendFormat(" --url {0}://localhost:{1}", p.Protocol, p.Port);
                    break;
            }

            return sb.ToString();
        }
    }
}
