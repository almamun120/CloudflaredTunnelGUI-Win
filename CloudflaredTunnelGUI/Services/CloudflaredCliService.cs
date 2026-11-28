using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CloudflaredTunnelGUI.Services
{
    /// <summary>
    /// Result of a single cloudflared CLI invocation.
    /// </summary>
    public class CliResult
    {
        public bool Success { get; set; }
        public string Output { get; set; } = string.Empty;
        public string Error { get; set; } = string.Empty;
        public string Combined => (Output + "\n" + Error).Trim();
    }

    /// <summary>
    /// Wraps the "cloudflared tunnel ..." CLI commands needed to set up a
    /// Named (persistent, DNS-routed) tunnel: login, create, route dns and
    /// config.yml generation. Random ("quick") tunnels don't need any of this.
    /// </summary>
    public class CloudflaredCliService
    {
        private static readonly Regex TunnelIdRegex = new Regex(
            @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
            RegexOptions.Compiled);

        private readonly string cloudflaredPath;

        /// <summary>Raised for every line of stdout/stderr produced by a running command.</summary>
        public event Action<string> OnOutput;

        public CloudflaredCliService(string cloudflaredPath)
        {
            this.cloudflaredPath = cloudflaredPath;
        }

        private async Task<CliResult> RunAsync(string arguments, int timeoutMs)
        {
            var psi = new ProcessStartInfo
            {
                FileName = cloudflaredPath,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            // cloudflared's "~/.cloudflared" becomes <app>\.cloudflared (everything stays inside the app).
            AppPaths.ApplyEnvironment(psi);

            var outputBuilder = new StringBuilder();
            var errorBuilder = new StringBuilder();

            using (var process = new Process { StartInfo = psi, EnableRaisingEvents = true })
            {
                process.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    outputBuilder.AppendLine(e.Data);
                    OnOutput?.Invoke(e.Data);
                };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    errorBuilder.AppendLine(e.Data);
                    OnOutput?.Invoke(e.Data);
                };

                try
                {
                    process.Start();
                }
                catch (Exception ex)
                {
                    return new CliResult
                    {
                        Success = false,
                        Error = $"Failed to start cloudflared: {ex.Message}"
                    };
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                bool exited = await Task.Run(() => process.WaitForExit(timeoutMs)).ConfigureAwait(false);

                if (!exited)
                {
                    try { process.Kill(); } catch { /* ignore */ }
                    return new CliResult
                    {
                        Success = false,
                        Output = outputBuilder.ToString(),
                        Error = "Operation timed out."
                    };
                }

                return new CliResult
                {
                    Success = process.ExitCode == 0,
                    Output = outputBuilder.ToString(),
                    Error = errorBuilder.ToString()
                };
            }
        }

        /// <summary>
        /// Opens the browser-based Cloudflare login. Blocks (async) until the
        /// user authorizes in the browser or the timeout is hit.
        /// </summary>
        public Task<CliResult> LoginAsync()
        {
            return RunAsync("tunnel login", 180000); // up to 3 minutes for the user to authorize
        }

        /// <summary>
        /// Creates a named tunnel and resolves its Tunnel ID + credentials file path.
        /// If the tunnel already exists, falls back to "tunnel list" to find its ID.
        /// </summary>
        public async Task<(bool success, string tunnelId, string credentialsPath, string message)> CreateTunnelAsync(string tunnelName)
        {
            var result = await RunAsync($"tunnel create \"{tunnelName}\"", 60000).ConfigureAwait(false);
            string combined = result.Combined;

            var match = TunnelIdRegex.Match(combined);
            string tunnelId = match.Success ? match.Value : null;

            if (tunnelId == null)
            {
                // The tunnel might already exist - look it up instead of failing outright.
                var listResult = await RunAsync("tunnel list", 30000).ConfigureAwait(false);
                foreach (var line in listResult.Output.Split('\n'))
                {
                    if (line.IndexOf(tunnelName, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var idMatch = TunnelIdRegex.Match(line);
                        if (idMatch.Success)
                        {
                            tunnelId = idMatch.Value;
                            combined += "\n(Found existing tunnel with matching name.)";
                            break;
                        }
                    }
                }
            }

            if (tunnelId == null)
            {
                return (false, null, null, combined);
            }

            string credentialsPath = Path.Combine(GetDefaultConfigDir(), $"{tunnelId}.json");
            bool success = result.Success || File.Exists(credentialsPath);

            return (success, tunnelId, credentialsPath, combined);
        }

        /// <summary>
        /// Looks up the Tunnel ID of an already-existing named tunnel by name
        /// (runs "cloudflared tunnel list" and searches the output). Useful when
        /// the tunnel was created outside this app, e.g. from a terminal.
        /// </summary>
        public async Task<(bool success, string tunnelId, string message)> FindTunnelIdAsync(string tunnelName)
        {
            var listResult = await RunAsync("tunnel list", 30000).ConfigureAwait(false);
            string tunnelId = null;

            foreach (var line in listResult.Output.Split('\n'))
            {
                if (line.IndexOf(tunnelName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var idMatch = TunnelIdRegex.Match(line);
                    if (idMatch.Success)
                    {
                        tunnelId = idMatch.Value;
                        break;
                    }
                }
            }

            return (tunnelId != null, tunnelId, listResult.Combined);
        }

        /// <summary>Runs "cloudflared tunnel list" (output is streamed through OnOutput).</summary>
        public Task<CliResult> ListTunnelsAsync()
        {
            return RunAsync("tunnel list", 30000);
        }

        /// <summary>True when cloudflared reported that the DNS record already exists (error 1003).</summary>
        public static bool IsDnsAlreadyExists(string output)
        {
            return output != null &&
                   (output.IndexOf("1003", StringComparison.Ordinal) >= 0 ||
                    output.IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        /// <summary>
        /// Routes a public DNS hostname to the named tunnel (creates a CNAME
        /// record in Cloudflare pointing at the tunnel).
        /// </summary>
        public async Task<(bool success, string message)> RouteDnsAsync(string tunnelName, string hostname)
        {
            var result = await RunAsync($"tunnel route dns \"{tunnelName}\" \"{hostname}\"", 60000).ConfigureAwait(false);
            string combined = result.Combined;

            // Exit code 0 = routed (also when the record already points at this tunnel).
            // Error 1003 / "already exists" = a record for that host exists and points elsewhere: NOT a success.
            return (result.Success, combined);
        }

        /// <summary>
        /// Builds the contents of a cloudflared config.yml for a single ingress rule pointing
        /// at a local service. Works for http, https, tcp, ssh, rdp and smb. An empty hostname
        /// produces one catch-all rule; https origins skip certificate verification (like the Android app).
        /// </summary>
        public static string GenerateConfigYaml(string tunnelId, string credentialsPath, string hostname, string protocol, int port)
        {
            string host = TunnelCommandBuilder.CleanHost(hostname);
            string svc = string.Format("{0}://localhost:{1}", protocol, port);
            bool https = string.Equals(protocol, "https", StringComparison.OrdinalIgnoreCase);

            var sb = new StringBuilder();
            sb.AppendLine("tunnel: " + tunnelId);
            sb.AppendLine("credentials-file: '" + (credentialsPath ?? "").Replace("'", "''") + "'");
            sb.AppendLine("ingress:");

            if (host.Length > 0)
            {
                sb.AppendLine("  - hostname: " + host);
                sb.AppendLine("    service: " + svc);
                if (https)
                {
                    sb.AppendLine("    originRequest:");
                    sb.AppendLine("      noTLSVerify: true");
                }
                sb.AppendLine("  - service: http_status:404");
            }
            else
            {
                sb.AppendLine("  - service: " + svc);
                if (https)
                {
                    sb.AppendLine("    originRequest:");
                    sb.AppendLine("      noTLSVerify: true");
                }
            }
            return sb.ToString();
        }

        /// <summary>The app's own ".cloudflared" folder (next to the exe) - NOT the system-wide one.</summary>
        public static string GetDefaultConfigDir()
        {
            AppPaths.EnsureConfigDir();
            return AppPaths.ConfigDir;
        }

        /// <summary>True once "Cloudflare Login" has produced cert.pem in the app's .cloudflared folder.</summary>
        public static bool HasLoginCert()
        {
            return File.Exists(Path.Combine(AppPaths.ConfigDir, "cert.pem"));
        }

        /// <summary>Writes (or overwrites) a per-profile config.yml and returns its full path.</summary>
        public static string WriteConfigFile(string profileId, string tunnelId, string credentialsPath, string hostname, string protocol, int port)
        {
            string dir = GetDefaultConfigDir();
            Directory.CreateDirectory(dir);

            string configPath = Path.Combine(dir, $"config_{profileId}.yml");
            string yaml = GenerateConfigYaml(tunnelId, credentialsPath, hostname, protocol, port);
            File.WriteAllText(configPath, yaml);
            return configPath;
        }
    }
}
