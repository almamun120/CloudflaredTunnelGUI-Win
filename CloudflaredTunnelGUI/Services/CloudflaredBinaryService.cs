using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace CloudflaredTunnelGUI.Services
{
    /// <summary>
    /// Installs / updates the cloudflared.exe that is kept inside the app folder,
    /// and reads its version.
    /// </summary>
    public static class CloudflaredBinaryService
    {
        private const string ReleaseBase = "https://github.com/cloudflare/cloudflared/releases/latest/download/";

        public static string AssetName
        {
            get { return Environment.Is64BitOperatingSystem ? "cloudflared-windows-amd64.exe" : "cloudflared-windows-386.exe"; }
        }

        /// <summary>Downloads the latest official build to destPath (atomic replace). progress gets 0-100.</summary>
        public static async Task<(bool success, string message)> DownloadLatestAsync(string destPath, Action<int> progress)
        {
            string tmp = destPath + ".part";
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                Directory.CreateDirectory(Path.GetDirectoryName(destPath));

                using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("CloudflaredTunnelGUI");
                    using (var resp = await client.GetAsync(ReleaseBase + AssetName, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        long? total = resp.Content.Headers.ContentLength;

                        using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            var buffer = new byte[81920];
                            long readTotal = 0;
                            int lastPct = -1;
                            int n;
                            while ((n = await src.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                            {
                                await dst.WriteAsync(buffer, 0, n).ConfigureAwait(false);
                                readTotal += n;
                                if (total.HasValue && total.Value > 0 && progress != null)
                                {
                                    int pct = (int)(readTotal * 100 / total.Value);
                                    if (pct != lastPct) { lastPct = pct; progress(pct); }
                                }
                            }
                        }
                    }
                }

                // Sanity check: a Windows executable ("MZ") of a plausible size.
                var info = new FileInfo(tmp);
                bool looksLikeExe = false;
                if (info.Length > 5L * 1024 * 1024)
                {
                    using (var fs = File.OpenRead(tmp))
                    {
                        looksLikeExe = fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
                    }
                }
                if (!looksLikeExe)
                {
                    TryDelete(tmp);
                    return (false, "The downloaded file is not a valid cloudflared.exe.");
                }

                if (File.Exists(destPath)) File.Delete(destPath);   // fails if cloudflared is still running
                File.Move(tmp, destPath);
                return (true, "cloudflared installed: " + destPath);
            }
            catch (Exception ex)
            {
                TryDelete(tmp);
                return (false, ex.Message);
            }
        }

        /// <summary>Returns e.g. "2025.8.1" or null if the binary is missing / not runnable.</summary>
        public static async Task<string> GetVersionAsync(string exePath)
        {
            if (!File.Exists(exePath)) return null;

            return await Task.Run(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = "--version",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    AppPaths.ApplyEnvironment(psi);

                    using (var p = Process.Start(psi))
                    {
                        if (!p.WaitForExit(8000))
                        {
                            try { p.Kill(); } catch { }
                            return null;
                        }
                        string text = (p.StandardOutput.ReadToEnd() + " " + p.StandardError.ReadToEnd()).Trim();
                        // "cloudflared version 2025.8.1 (built 2025-08-21-1234 UTC)"
                        var m = System.Text.RegularExpressions.Regex.Match(text, @"version\s+(\S+)");
                        return m.Success ? m.Groups[1].Value : text;
                    }
                }
                catch
                {
                    return null;
                }
            }).ConfigureAwait(false);
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
