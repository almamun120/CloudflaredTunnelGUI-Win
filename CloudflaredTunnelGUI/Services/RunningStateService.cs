using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Newtonsoft.Json;

namespace CloudflaredTunnelGUI.Services
{
    public class RunningEntry
    {
        public string ProfileId { get; set; }
        public int Pid { get; set; }
        public string Url { get; set; }
    }

    /// <summary>
    /// Remembers which tunnels were running (profile id + cloudflared PID + URL), like the Android app's
    /// "running state". If the app crashed and cloudflared.exe is still alive, the next start re-attaches
    /// to it instead of leaving an orphan process behind.
    /// </summary>
    public static class RunningStateService
    {
        private static string FilePath
        {
            get { return Path.Combine(AppPaths.BaseDir, "running_state.json"); }
        }

        public static void Save(IEnumerable<RunningEntry> entries)
        {
            try
            {
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(new List<RunningEntry>(entries), Formatting.Indented));
            }
            catch { /* non-critical */ }
        }

        public static List<RunningEntry> Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<RunningEntry>();
                var list = JsonConvert.DeserializeObject<List<RunningEntry>>(File.ReadAllText(FilePath));
                return list ?? new List<RunningEntry>();
            }
            catch
            {
                return new List<RunningEntry>();
            }
        }

        /// <summary>The live process with this PID, but only if it really is OUR cloudflared.exe (PIDs get reused).</summary>
        public static Process TryGetCloudflaredProcess(int pid)
        {
            if (pid <= 0) return null;
            try
            {
                Process p = Process.GetProcessById(pid);
                if (p.HasExited) return null;

                bool match;
                try
                {
                    match = string.Equals(
                        Path.GetFullPath(p.MainModule.FileName),
                        Path.GetFullPath(AppPaths.CloudflaredExe),
                        StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    // MainModule can be unreadable (access / 32-64 bit); fall back to the process name.
                    match = p.ProcessName.StartsWith("cloudflared", StringComparison.OrdinalIgnoreCase);
                }
                return match ? p : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
