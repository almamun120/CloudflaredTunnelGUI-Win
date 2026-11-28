using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace CloudflaredTunnelGUI.Services
{
    /// <summary>
    /// Everything this app needs lives inside its own folder (portable layout):
    ///   &lt;app&gt;\cloudflared.exe      - the cloudflared binary
    ///   &lt;app&gt;\.cloudflared\        - cert.pem, tunnel credentials (*.json), generated config_*.yml
    ///   &lt;app&gt;\tunnel_profiles.json - saved profiles
    /// If the app folder is not writable (e.g. C:\Program Files) it falls back to
    /// %LOCALAPPDATA%\CloudflaredTunnelGUI.
    /// </summary>
    public static class AppPaths
    {
        public static string BaseDir { get; private set; }

        public static string CloudflaredExe { get { return Path.Combine(BaseDir, "cloudflared.exe"); } }
        public static string ConfigDir { get { return Path.Combine(BaseDir, ".cloudflared"); } }
        public static string ProfilesFile { get { return Path.Combine(BaseDir, "tunnel_profiles.json"); } }

        /// <summary>The system-wide %USERPROFILE%\.cloudflared that a normal cloudflared install uses.</summary>
        public static string LegacyConfigDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cloudflared"); }
        }

        static AppPaths()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
            BaseDir = IsWritable(exeDir)
                ? exeDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudflaredTunnelGUI");

            try
            {
                Directory.CreateDirectory(BaseDir);
                Directory.CreateDirectory(ConfigDir);
            }
            catch { /* reported later when something actually needs the folder */ }
        }

        private static bool IsWritable(string dir)
        {
            try
            {
                string probe = Path.Combine(dir, ".write_test_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void EnsureConfigDir()
        {
            try { Directory.CreateDirectory(ConfigDir); } catch { }
        }

        /// <summary>
        /// Makes cloudflared treat the app folder as the user's home, so its default
        /// "~/.cloudflared" (cert.pem, credentials, config) resolves to &lt;app&gt;\.cloudflared.
        /// Must be called on a ProcessStartInfo that uses UseShellExecute = false.
        /// </summary>
        public static void ApplyEnvironment(ProcessStartInfo psi)
        {
            EnsureConfigDir();
            psi.EnvironmentVariables["USERPROFILE"] = BaseDir;
            psi.EnvironmentVariables["HOME"] = BaseDir;
        }

        public static bool IsInsideConfigDir(string path)
        {
            try
            {
                string root = Path.GetFullPath(ConfigDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Input checks so tunnel names / hostnames / tokens can never break out of the
    /// quoted command line that is passed to cloudflared.
    /// </summary>
    public static class InputValidator
    {
        private static readonly Regex SafeToken = new Regex(@"^[A-Za-z0-9._:/@ \-]*$", RegexOptions.Compiled);
        private static readonly char[] BadPathChars = { '"', '%', '&', '|', '<', '>', '^' };

        /// <summary>Letters, digits, space and . _ - : / @ only (empty is allowed).</summary>
        public static bool IsSafeToken(string s)
        {
            return string.IsNullOrEmpty(s) || SafeToken.IsMatch(s);
        }

        public static bool IsSafePath(string s)
        {
            return string.IsNullOrEmpty(s) || s.IndexOfAny(BadPathChars) < 0;
        }

        public static bool IsAllowedProtocol(TunnelTypeKind kind, string protocol)
        {
            if (string.IsNullOrEmpty(protocol)) return false;
            protocol = protocol.ToLowerInvariant();
            switch (kind)
            {
                case TunnelTypeKind.Client:
                    return protocol == "tcp" || protocol == "rdp" || protocol == "ssh" || protocol == "smb";
                case TunnelTypeKind.Named:
                    return protocol == "http" || protocol == "https" || protocol == "tcp" ||
                           protocol == "ssh" || protocol == "rdp" || protocol == "smb";
                default:
                    return protocol == "http" || protocol == "https";
            }
        }
    }

    /// <summary>Mirror of Models.TunnelType used by validators that must not depend on the model layer.</summary>
    public enum TunnelTypeKind
    {
        Random = 0,
        Named = 1,
        Client = 2
    }
}
