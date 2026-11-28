using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using CloudflaredTunnelGUI.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CloudflaredTunnelGUI.Services
{
    public class RestoreResult
    {
        public int Added { get; set; }
        public int Updated { get; set; }
        public int Skipped { get; set; }
        public int Files { get; set; }
    }

    /// <summary>
    /// Backup / restore of the profile list plus the app's own .cloudflared folder
    /// (cert.pem + tunnel credentials), as one zip. Restore is merge-based and
    /// protected against Zip-Slip (../ paths) and zip bombs.
    /// </summary>
    public static class BackupService
    {
        private const string ConfigPrefix = ".cloudflared/";
        private const string AndroidConfigPrefix = "cloudflared/";   // backups made by the Android app
        private const string ProfilesEntry = "tunnels.json";
        private const long MaxTotalBytes = 100L * 1024 * 1024;
        private const int MaxEntries = 2000;
        private const long MaxProfilesJsonBytes = 5L * 1024 * 1024;

        public static void Export(string zipPath, IEnumerable<TunnelProfile> profiles, bool includeSecrets)
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);

            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var copies = profiles.Select(p =>
                {
                    var c = p.Clone();
                    c.Process = null;
                    c.IsRunning = false;
                    if (!includeSecrets)
                    {
                        c.ServiceTokenSecret = "";
                        c.FirebaseApiKey = "";
                    }
                    return c;
                }).ToList();

                var entry = zip.CreateEntry(ProfilesEntry);
                using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                {
                    w.Write(JsonConvert.SerializeObject(copies, Formatting.Indented));
                }

                if (Directory.Exists(AppPaths.ConfigDir))
                {
                    foreach (string file in Directory.GetFiles(AppPaths.ConfigDir, "*", SearchOption.AllDirectories))
                    {
                        string rel = file.Substring(AppPaths.ConfigDir.Length).TrimStart('\\', '/').Replace('\\', '/');
                        string leaf = Path.GetFileName(file);

                        // Generated per-profile config files hold absolute paths; they are recreated on restore.
                        if (leaf.StartsWith("config_", StringComparison.OrdinalIgnoreCase) &&
                            leaf.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)) continue;

                        zip.CreateEntryFromFile(file, ConfigPrefix + rel);
                    }
                }
            }
        }

        public static RestoreResult Restore(string zipPath, List<TunnelProfile> profiles)
        {
            var result = new RestoreResult();

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                if (zip.Entries.Count > MaxEntries)
                    throw new InvalidDataException("The backup contains too many files.");

                long declared = 0;
                foreach (var e in zip.Entries) declared += e.Length;
                if (declared > MaxTotalBytes)
                    throw new InvalidDataException("The backup is too large.");

                long budget = MaxTotalBytes;   // real bytes written, in case the declared sizes lie

                string root = Path.GetFullPath(AppPaths.ConfigDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                Directory.CreateDirectory(AppPaths.ConfigDir);

                foreach (var e in zip.Entries)
                {
                    if (string.IsNullOrEmpty(e.Name)) continue;   // folder entry

                    string name = e.FullName.Replace('\\', '/');
                    string rel;
                    if (name.StartsWith(ConfigPrefix, StringComparison.Ordinal)) rel = name.Substring(ConfigPrefix.Length);
                    else if (name.StartsWith(AndroidConfigPrefix, StringComparison.Ordinal)) rel = name.Substring(AndroidConfigPrefix.Length);
                    else continue;
                    if (rel.Length == 0) continue;
                    string dest = Path.GetFullPath(Path.Combine(AppPaths.ConfigDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;   // Zip-Slip

                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (var src = e.Open())
                    using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        CopyLimited(src, dst, ref budget);
                    }
                    result.Files++;
                }

                var pe = zip.GetEntry(ProfilesEntry);
                if (pe != null)
                {
                    if (pe.Length > MaxProfilesJsonBytes)
                        throw new InvalidDataException("tunnels.json in the backup is too large.");

                    List<TunnelProfile> incoming;
                    using (var r = new StreamReader(pe.Open(), Encoding.UTF8))
                    {
                        incoming = ParseProfiles(r.ReadToEnd());
                    }

                    foreach (var p in incoming ?? new List<TunnelProfile>())
                    {
                        if (!IsValid(p)) { result.Skipped++; continue; }

                        p.Process = null;
                        p.IsRunning = false;
                        p.TunnelUrl = string.Empty;
                        p.EnforceFirebaseRule();
                        if (string.IsNullOrWhiteSpace(p.Id)) p.Id = Guid.NewGuid().ToString();

                        try { ProfileMaintenance.NormalizeNamed(p); } catch { /* user can fix in Edit */ }

                        int idx = profiles.FindIndex(x => x.Id == p.Id);
                        if (idx >= 0)
                        {
                            // Keep secrets that this machine already has when the backup was made without them.
                            var old = profiles[idx];
                            if (string.IsNullOrEmpty(p.ServiceTokenSecret)) p.ServiceTokenSecret = old.ServiceTokenSecret;
                            if (string.IsNullOrEmpty(p.FirebaseApiKey)) p.FirebaseApiKey = old.FirebaseApiKey;
                            profiles[idx] = p;
                            result.Updated++;
                        }
                        else
                        {
                            profiles.Add(p);
                            result.Added++;
                        }
                    }
                }
            }

            return result;
        }

        /// <summary>Copies cert.pem and tunnel credential *.json files from an existing .cloudflared folder.</summary>
        public static int ImportConfigFolder(string sourceDir)
        {
            if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir)) return 0;

            AppPaths.EnsureConfigDir();
            int count = 0;

            string cert = Path.Combine(sourceDir, "cert.pem");
            var files = new List<string>();
            if (File.Exists(cert)) files.Add(cert);
            files.AddRange(Directory.GetFiles(sourceDir, "*.json"));

            foreach (string f in files)
            {
                try
                {
                    string dest = Path.Combine(AppPaths.ConfigDir, Path.GetFileName(f));
                    if (File.Exists(dest)) continue;
                    File.Copy(f, dest);
                    count++;
                }
                catch { /* skip files that cannot be copied */ }
            }
            return count;
        }

        /// <summary>
        /// Reads tunnels.json from either app: this app's format (a JSON array of profiles) or the
        /// Android app's format ({ "version": 1, "tunnels": [ ... ] }).
        /// </summary>
        private static List<TunnelProfile> ParseProfiles(string json)
        {
            var list = new List<TunnelProfile>();
            JToken root = JToken.Parse(json);

            JArray arr = root as JArray;
            if (arr != null)
            {
                var own = arr.ToObject<List<TunnelProfile>>();
                return own ?? list;
            }

            JObject obj = root as JObject;
            JArray tunnels = obj == null ? null : obj["tunnels"] as JArray;
            if (tunnels != null)
            {
                foreach (JToken tok in tunnels)
                {
                    JObject o = tok as JObject;
                    if (o == null) continue;
                    try
                    {
                        var p = FromAndroid(o);
                        if (p != null) list.Add(p);
                    }
                    catch { /* skip an unreadable entry */ }
                }
            }
            return list;
        }

        private static string Str(JObject o, string key)
        {
            JToken t = o[key];
            return (t == null || t.Type == JTokenType.Null) ? "" : t.ToString();
        }

        private static TunnelProfile FromAndroid(JObject o)
        {
            var p = new TunnelProfile();

            string id = Str(o, "id");
            if (id.Length > 0) p.Id = id;
            p.Name = Str(o, "name");

            string type = Str(o, "tunnelType").ToUpperInvariant();
            p.TunnelType = type == "NAMED" ? TunnelType.Named
                         : type == "CLIENT" ? TunnelType.Client
                         : TunnelType.Random;

            int port;
            p.Port = int.TryParse(Str(o, "port"), out port) ? port : 8080;

            string proto = Str(o, "protocol");
            p.Protocol = proto.Length > 0 ? proto.ToLowerInvariant() : "http";

            p.TunnelName = Str(o, "tunnelName");
            p.TunnelId = Str(o, "tunnelId");
            p.Hostname = Str(o, "hostname");

            // Android keeps only a file name (e.g. <id>.json) that lives in its .cloudflared folder.
            string cred = Str(o, "credentialsFile");
            p.CredentialsFilePath = cred.Length == 0 ? "" : Path.Combine(AppPaths.ConfigDir, Path.GetFileName(cred));

            p.ServiceTokenId = Str(o, "serviceTokenId");
            p.ServiceTokenSecret = Str(o, "serviceTokenSecret");

            bool firebase = string.Equals(Str(o, "enableFirebaseSync"), "true", StringComparison.OrdinalIgnoreCase);
            if (p.TunnelType == TunnelType.Random && firebase)
            {
                p.FirebaseUrl = Str(o, "firebaseDatabaseUrl");
                p.FirebaseApiKey = Str(o, "firebaseApiKey");
            }
            return p;
        }

        private static bool IsValid(TunnelProfile p)
        {
            if (p == null || string.IsNullOrWhiteSpace(p.Name)) return false;
            if (p.Port < 1 || p.Port > 65535) return false;

            var kind = (TunnelTypeKind)(int)p.TunnelType;
            if (!InputValidator.IsAllowedProtocol(kind, p.Protocol)) return false;

            if (!InputValidator.IsSafeToken(p.TunnelName) || !InputValidator.IsSafeToken(p.TunnelId) ||
                !InputValidator.IsSafeToken(p.Hostname) || !InputValidator.IsSafeToken(p.ServiceTokenId) ||
                !InputValidator.IsSafeToken(p.ServiceTokenSecret)) return false;

            if (!InputValidator.IsSafePath(p.CredentialsFilePath) || !InputValidator.IsSafePath(p.ConfigFilePath)) return false;
            return true;
        }

        private static void CopyLimited(Stream src, Stream dst, ref long budget)
        {
            var buffer = new byte[81920];
            int n;
            while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                budget -= n;
                if (budget < 0) throw new InvalidDataException("The backup expands to more data than allowed.");
                dst.Write(buffer, 0, n);
            }
        }
    }

    /// <summary>Keeps Named-tunnel profiles pointing at files inside the app's own .cloudflared folder.</summary>
    public static class ProfileMaintenance
    {
        public static void NormalizeNamed(TunnelProfile p)
        {
            if (p.TunnelType != TunnelType.Named) return;

            string cred = p.CredentialsFilePath;
            string local = string.IsNullOrWhiteSpace(p.TunnelId)
                ? null
                : Path.Combine(AppPaths.ConfigDir, p.TunnelId + ".json");

            if (!string.IsNullOrWhiteSpace(cred) && File.Exists(cred))
            {
                if (!AppPaths.IsInsideConfigDir(cred))
                {
                    AppPaths.EnsureConfigDir();
                    string dest = Path.Combine(AppPaths.ConfigDir, Path.GetFileName(cred));
                    if (!File.Exists(dest)) File.Copy(cred, dest);
                    p.CredentialsFilePath = dest;
                }
            }
            else if (local != null && File.Exists(local))
            {
                p.CredentialsFilePath = local;
            }
            else if (string.IsNullOrWhiteSpace(cred) && local != null)
            {
                p.CredentialsFilePath = local;
            }

            if (!string.IsNullOrWhiteSpace(p.TunnelId) && !string.IsNullOrWhiteSpace(p.CredentialsFilePath))
            {
                p.ConfigFilePath = CloudflaredCliService.WriteConfigFile(
                    p.Id, p.TunnelId, p.CredentialsFilePath, p.Hostname, p.Protocol, p.Port);
            }
        }
    }
}
