using System;
using System.Diagnostics;
using Newtonsoft.Json;

namespace CloudflaredTunnelGUI.Models
{
    /// <summary>
    /// Random = a "quick tunnel" (cloudflared tunnel --url ...), gets a random *.trycloudflare.com URL.
    /// Named  = a persistent, DNS-routed tunnel (cloudflared tunnel run ...), gets your own hostname.
    /// Client = the "other end": cloudflared access tcp --hostname H --url 127.0.0.1:PORT, so an
    ///          RDP / SMB / SSH / any-TCP app on this PC can reach a remote Named tunnel.
    /// (Numeric values are stored in tunnel_profiles.json - do not reorder.)
    /// </summary>
    public enum TunnelType
    {
        Random = 0,
        Named = 1,
        Client = 2
    }

    public class TunnelProfile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public int Port { get; set; }
        public string Protocol { get; set; } = "http";

        public TunnelType TunnelType { get; set; } = TunnelType.Random;

        // ----- Named tunnel fields (ignored for Random tunnels) -----
        public string TunnelName { get; set; } = "";
        public string TunnelId { get; set; } = "";
        public string Hostname { get; set; } = "";
        public string CredentialsFilePath { get; set; } = "";
        public string ConfigFilePath { get; set; } = "";

        // ----- Client fields (ignored for Random / Named tunnels) -----
        // Optional Cloudflare Access service token. Leave empty to use the browser login.
        public string ServiceTokenId { get; set; } = "";
        public string ServiceTokenSecret { get; set; } = "";

        // ----- Firebase (Random tunnels only) -----
        public string FirebaseUrl { get; set; } = "";
        public string FirebaseApiKey { get; set; } = "";

        [JsonIgnore]
        public string TunnelUrl { get; set; }

        [JsonIgnore]
        public bool IsRunning { get; set; }

        [JsonIgnore]
        public Process Process { get; set; }

        public DateTime CreatedDate { get; set; }
        public DateTime LastModified { get; set; }

        public TunnelProfile()
        {
            Id = Guid.NewGuid().ToString();
            CreatedDate = DateTime.Now;
            LastModified = DateTime.Now;
            IsRunning = false;
            TunnelUrl = string.Empty;
            FirebaseUrl = string.Empty;
            FirebaseApiKey = string.Empty;
            Protocol = "http";
            TunnelType = TunnelType.Random;
            TunnelName = string.Empty;
            TunnelId = string.Empty;
            Hostname = string.Empty;
            CredentialsFilePath = string.Empty;
            ConfigFilePath = string.Empty;
            ServiceTokenId = string.Empty;
            ServiceTokenSecret = string.Empty;
        }

        public TunnelProfile Clone()
        {
            return new TunnelProfile
            {
                Id = this.Id,
                Name = this.Name,
                Port = this.Port,
                Protocol = this.Protocol,
                TunnelType = this.TunnelType,
                TunnelName = this.TunnelName,
                TunnelId = this.TunnelId,
                Hostname = this.Hostname,
                CredentialsFilePath = this.CredentialsFilePath,
                ConfigFilePath = this.ConfigFilePath,
                ServiceTokenId = this.ServiceTokenId,
                ServiceTokenSecret = this.ServiceTokenSecret,
                FirebaseUrl = this.FirebaseUrl,
                FirebaseApiKey = this.FirebaseApiKey,
                TunnelUrl = this.TunnelUrl,
                IsRunning = this.IsRunning,
                Process = this.Process,
                CreatedDate = this.CreatedDate,
                LastModified = DateTime.Now
            };
        }

        /// <summary>
        /// Firebase live-status integration only ever applies to Random (quick) tunnels.
        /// Named tunnels already have a stable, known public hostname, so there's
        /// nothing dynamic to broadcast.
        /// </summary>
        /// <summary>Firebase belongs to Random tunnels only: wipe any leftover Firebase data on Named / Client profiles.</summary>
        public void EnforceFirebaseRule()
        {
            if (TunnelType != TunnelType.Random)
            {
                FirebaseUrl = string.Empty;
                FirebaseApiKey = string.Empty;
            }
        }

        public bool HasFirebaseConfig()
        {
            return TunnelType == TunnelType.Random && !string.IsNullOrWhiteSpace(FirebaseUrl);
        }

        [JsonIgnore]
        public bool IsNamed => TunnelType == TunnelType.Named;

        [JsonIgnore]
        public bool IsClient => TunnelType == TunnelType.Client;

        /// <summary>The public URL for this profile, whichever type it is.</summary>
        public string GetPublicUrl()
        {
            if (TunnelType == TunnelType.Client)
            {
                return $"127.0.0.1:{Port}";
            }
            if (TunnelType == TunnelType.Named && !string.IsNullOrWhiteSpace(Hostname))
            {
                string p = (Protocol ?? "").ToLowerInvariant();
                return (p == "http" || p == "https") ? $"https://{Hostname}" : Hostname;
            }
            return TunnelUrl;
        }
    }
}
