using System;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Threading.Tasks;
using System.Threading;
using CloudflaredTunnelGUI.Models;
using CloudflaredTunnelGUI.Windows;
using CloudflaredTunnelGUI.Services;

namespace CloudflaredTunnelGUI.Controls
{
    public partial class TunnelProfileControl : UserControl
    {
        private TunnelProfile profile;
        private string cloudflaredPath;
        private bool clientReady = false;
        private bool stopping = false;
        private FirebaseService firebaseService;
        private Timer healthCheckTimer;
        private bool isFirebaseEnabled = false;
        private int healthCheckCount = 0;

        // Named-tunnel connection state: cloudflared logs one "Registered tunnel
        // connection" line per edge connection (usually 4). We only want to react
        // to the first one.
        private bool namedTunnelConnected = false;

        // true once the tunnel was really live (URL / connection / listener seen). Decides whether an
        // unexpected exit is reported to Firebase as "failed" (never came up) or "stopped".
        private bool wentLive = false;
        private int logLineCount = 0;

        public TunnelProfile Profile { get { return profile; } }

        public delegate void StatusChangedHandler(TunnelProfile profile, bool isRunning, string status);
        public event StatusChangedHandler OnStatusChanged;

        public delegate void EditRequestedHandler(TunnelProfile profile);
        public event EditRequestedHandler OnEditRequested;

        public delegate void DeleteRequestedHandler(TunnelProfile profile);
        public event DeleteRequestedHandler OnDeleteRequested;

        public TunnelProfileControl(TunnelProfile profile, string cloudflaredPath)
        {
            InitializeComponent();
            this.profile = profile;
            this.cloudflaredPath = cloudflaredPath;
            InitializeProfile();
            InitializeFirebase();
        }

        private void InitializeProfile()
        {
            ProfileNameText.Text = profile.Name;
            PortText.Text = profile.Port.ToString();
            CreatedText.Text = profile.CreatedDate.ToString("yyyy-MM-dd HH:mm:ss");
            LocalUrlText.Text = string.Format("{0}://localhost:{1}", profile.Protocol, profile.Port);

            // Update protocol display
            ProtocolText.Text = profile.Protocol.ToUpper();
            ProtocolInfoText.Text = profile.Protocol.ToUpper();

            // Set protocol badge color
            if (profile.Protocol.ToLower() == "https")
            {
                ProtocolBadge.Background = new SolidColorBrush(Color.FromRgb(76, 175, 80)); // Green
            }
            else
            {
                ProtocolBadge.Background = new SolidColorBrush(Color.FromRgb(96, 125, 139)); // Gray
            }

            ApplyTunnelTypeDisplay();

            AddLog(string.Format("Profile '{0}' initialized.", profile.Name));
            AddLog(string.Format("Configured for {0}://localhost:{1}", profile.Protocol, profile.Port));

            // Show Firebase section if configured (Random tunnels only)
            if (profile.HasFirebaseConfig())
            {
                FirebaseStatusSection.Visibility = Visibility.Visible;
                TestFirebaseButton.Visibility = Visibility.Visible;
                FirebaseUrlSection.Visibility = Visibility.Visible;
                FirebaseUrlText.Text = profile.FirebaseUrl;
                AddLog("Firebase configuration detected");
            }
        }

        private void ApplyTunnelTypeDisplay()
        {
            bool web = TunnelCommandBuilder.IsWebProtocol(profile.Protocol);
            QrCodeButton.Visibility = Visibility.Visible;
            UrlLabelText.Text = "🌐 Tunnel URL:";

            if (profile.TunnelType == TunnelType.Named)
            {
                TypeText.Text = "NAMED";
                TypeBadge.Background = new SolidColorBrush(Color.FromRgb(156, 39, 176)); // Purple

                bool hasHost = !string.IsNullOrWhiteSpace(profile.Hostname);
                HostnameLabel.Visibility = hasHost ? Visibility.Visible : Visibility.Collapsed;
                HostnameInfoText.Visibility = hasHost ? Visibility.Visible : Visibility.Collapsed;
                HostnameInfoText.Text = profile.Hostname;

                NamedTunnelHintText.Visibility = Visibility.Visible;
                if (!hasHost)
                {
                    NamedTunnelHintText.Text = string.Format(
                        "Named tunnel '{0}' has no hostname here: it serves {1}://localhost:{2} through its catch-all rule.",
                        profile.TunnelName, profile.Protocol, profile.Port);
                }
                else if (web)
                {
                    NamedTunnelHintText.Text = string.Format(
                        "Named tunnel '{0}' will be published at https://{1}", profile.TunnelName, profile.Hostname);
                }
                else
                {
                    NamedTunnelHintText.Text = string.Format(
                        "{0} service published at {1}. On the other PC / phone use a Client profile (or: cloudflared access tcp --hostname {1} --url 127.0.0.1:<port>) and connect your app to 127.0.0.1:<port>.",
                        profile.Protocol.ToUpper(), profile.Hostname);
                    UrlLabelText.Text = "🌐 Public hostname:";
                    QrCodeButton.Visibility = Visibility.Collapsed;
                }
                LocalUrlText.Text = string.Format("{0}://localhost:{1}", profile.Protocol, profile.Port);
            }
            else if (profile.TunnelType == TunnelType.Client)
            {
                TypeText.Text = "CLIENT";
                TypeBadge.Background = new SolidColorBrush(Color.FromRgb(0, 150, 136)); // Teal

                HostnameLabel.Visibility = Visibility.Visible;
                HostnameInfoText.Visibility = Visibility.Visible;
                HostnameInfoText.Text = profile.Hostname;

                NamedTunnelHintText.Visibility = Visibility.Visible;
                NamedTunnelHintText.Text = string.Format(
                    "Client: forwards 127.0.0.1:{0} to {1} (raw TCP, works for RDP / SMB / SSH / any TCP service; UDP is not supported). Point your {2} app at 127.0.0.1:{0}.",
                    profile.Port, profile.Hostname, profile.Protocol.ToUpper());
                LocalUrlText.Text = string.Format("127.0.0.1:{0}  ←  {1}", profile.Port, profile.Hostname);
                UrlLabelText.Text = "🔌 Local endpoint:";
                QrCodeButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                TypeText.Text = "RANDOM";
                TypeBadge.Background = new SolidColorBrush(Color.FromRgb(121, 85, 72)); // Brown

                HostnameLabel.Visibility = Visibility.Collapsed;
                HostnameInfoText.Visibility = Visibility.Collapsed;
                NamedTunnelHintText.Visibility = Visibility.Collapsed;
                LocalUrlText.Text = string.Format("{0}://localhost:{1}", profile.Protocol, profile.Port);
            }
        }

        private async void InitializeFirebase()
        {
            if (!profile.HasFirebaseConfig())
            {
                AddLog(profile.TunnelType == TunnelType.Named
                    ? "Named tunnels don't use Firebase (fixed hostname)."
                    : "No Firebase configuration found");
                return;
            }

            try
            {
                firebaseService = new FirebaseService(profile.FirebaseUrl, profile.FirebaseApiKey);

                // Test connection
                bool connected = await firebaseService.TestConnectionAsync();

                if (connected)
                {
                    isFirebaseEnabled = true;
                    UpdateFirebaseStatus("Connected", Colors.Green);
                    AddLog("✓ Firebase connected successfully");

                    // Initialize tunnel data in Firebase
                    await UpdateFirebaseStatus("stopped");
                }
                else
                {
                    UpdateFirebaseStatus("Connection Failed", Colors.Red);
                    AddLog("✗ Firebase connection failed");
                }
            }
            catch (Exception ex)
            {
                UpdateFirebaseStatus("Error", Colors.Red);
                AddLog($"Firebase initialization error: {ex.Message}");
            }
        }

        private void UpdateFirebaseStatus(string status, Color color)
        {
            Dispatcher.Invoke(() =>
            {
                FirebaseStatusText.Text = status;
                FirebaseStatusText.Foreground = new SolidColorBrush(color);
                FirebaseIndicator.Fill = new SolidColorBrush(color);
            });
        }

        public void UpdateProfile(TunnelProfile updatedProfile)
        {
            ProfileNameText.Text = updatedProfile.Name;
            PortText.Text = updatedProfile.Port.ToString();
            LocalUrlText.Text = string.Format("{0}://localhost:{1}", updatedProfile.Protocol, updatedProfile.Port);

            // Update protocol display
            ProtocolText.Text = updatedProfile.Protocol.ToUpper();
            ProtocolInfoText.Text = updatedProfile.Protocol.ToUpper();

            // Set protocol badge color
            if (updatedProfile.Protocol.ToLower() == "https")
            {
                ProtocolBadge.Background = new SolidColorBrush(Color.FromRgb(76, 175, 80)); // Green
            }
            else
            {
                ProtocolBadge.Background = new SolidColorBrush(Color.FromRgb(96, 125, 139)); // Gray
            }

            // Update Firebase configuration
            bool hadFirebase = profile.HasFirebaseConfig();
            profile.FirebaseUrl = updatedProfile.FirebaseUrl;
            profile.FirebaseApiKey = updatedProfile.FirebaseApiKey;
            profile.Protocol = updatedProfile.Protocol;

            // Update tunnel-type specific fields
            profile.TunnelType = updatedProfile.TunnelType;
            profile.TunnelName = updatedProfile.TunnelName;
            profile.TunnelId = updatedProfile.TunnelId;
            profile.Hostname = updatedProfile.Hostname;
            profile.CredentialsFilePath = updatedProfile.CredentialsFilePath;
            profile.ConfigFilePath = updatedProfile.ConfigFilePath;
            profile.ServiceTokenId = updatedProfile.ServiceTokenId;
            profile.ServiceTokenSecret = updatedProfile.ServiceTokenSecret;
            profile.Port = updatedProfile.Port;
            profile.Name = updatedProfile.Name;

            profile.EnforceFirebaseRule();
            bool hasFirebase = profile.HasFirebaseConfig();

            ApplyTunnelTypeDisplay();

            if (hasFirebase && !hadFirebase)
            {
                // Firebase was added
                FirebaseStatusSection.Visibility = Visibility.Visible;
                TestFirebaseButton.Visibility = Visibility.Visible;
                FirebaseUrlSection.Visibility = Visibility.Visible;
                FirebaseUrlText.Text = profile.FirebaseUrl;
                InitializeFirebase();
            }
            else if (!hasFirebase && hadFirebase)
            {
                // Firebase was removed (or tunnel type switched to Named)
                FirebaseStatusSection.Visibility = Visibility.Collapsed;
                TestFirebaseButton.Visibility = Visibility.Collapsed;
                FirebaseUrlSection.Visibility = Visibility.Collapsed;
                firebaseService?.Dispose();
                firebaseService = null;
                isFirebaseEnabled = false;
            }
            else if (hasFirebase)
            {
                // Firebase was updated
                FirebaseUrlText.Text = profile.FirebaseUrl;
                InitializeFirebase();
            }

            AddLog(string.Format("Profile updated: {0} (Port: {1}, Protocol: {2}, Type: {3})",
                updatedProfile.Name, updatedProfile.Port, updatedProfile.Protocol, updatedProfile.TunnelType));
        }

        private void StartStopButton_Click(object sender, RoutedEventArgs e)
        {
            if (!profile.IsRunning)
            {
                StartTunnel();
            }
            else
            {
                StopTunnel();
            }
        }

        private async void StartTunnel()
        {
            try
            {
                // Clear previous URL
                UrlTextBox.Text = "";
                UrlSection.Visibility = Visibility.Collapsed;
                profile.TunnelUrl = string.Empty;
                healthCheckCount = 0;
                namedTunnelConnected = false;
                clientReady = false;
                wentLive = false;
                stopping = false;

                if (!System.IO.File.Exists(cloudflaredPath))
                {
                    MessageBox.Show(
                        "cloudflared.exe was not found:\n" + cloudflaredPath + "\n\nUse the \"cloudflared\" button in the top bar to download it.",
                        "cloudflared missing", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable())
                {
                    MessageBox.Show("No internet connection.\n\nCloudflare Tunnel needs an active network connection.",
                        "No internet", MessageBoxButton.OK, MessageBoxImage.Warning);
                    AddLog("\u2717 No internet connection - tunnel not started.");
                    return;
                }

                if (profile.TunnelType == TunnelType.Client && string.IsNullOrWhiteSpace(profile.Hostname))
                {
                    MessageBox.Show("This Client profile has no hostname. Edit the profile and enter the tunnel's public hostname.",
                        "Setup Incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (profile.TunnelType == TunnelType.Named)
                {
                    if (string.IsNullOrWhiteSpace(profile.ConfigFilePath) || !System.IO.File.Exists(profile.ConfigFilePath))
                    {
                        MessageBox.Show(
                            "This named tunnel doesn't have a config file yet. Edit the profile and finish the setup steps (Login / Create Tunnel / Route DNS) first.",
                            "Setup Incomplete",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                        return;
                    }
                }

                // Update Firebase status
                if (isFirebaseEnabled)
                {
                    await UpdateFirebaseStatus("starting");
                }

                // Configure process
                profile.Process = new Process();
                profile.Process.StartInfo.FileName = cloudflaredPath;

                profile.Process.StartInfo.Arguments = TunnelCommandBuilder.Build(profile);

                profile.Process.StartInfo.UseShellExecute = false;
                profile.Process.StartInfo.RedirectStandardOutput = true;
                profile.Process.StartInfo.RedirectStandardError = true;
                profile.Process.StartInfo.CreateNoWindow = true;
                // Keep cert / credentials inside the app's own .cloudflared folder
                AppPaths.ApplyEnvironment(profile.Process.StartInfo);
                profile.Process.EnableRaisingEvents = true;
                profile.Process.Exited += Process_Exited;

                // Event handlers for output
                profile.Process.OutputDataReceived += Process_OutputDataReceived;
                profile.Process.ErrorDataReceived += Process_ErrorDataReceived;

                // Start process
                profile.Process.Start();
                profile.Process.BeginOutputReadLine();
                profile.Process.BeginErrorReadLine();

                // Update UI
                profile.IsRunning = true;
                StartStopButton.Content = "⏹️ Stop Tunnel";
                StartStopButton.Background = new SolidColorBrush(Color.FromRgb(244, 67, 54));
                StatusText.Text = "Starting...";
                StatusText.Foreground = new SolidColorBrush(Colors.Orange);
                StatusIndicator.Fill = new SolidColorBrush(Colors.Orange);
                EditButton.IsEnabled = false;
                DeleteButton.IsEnabled = false;

                AddLog("═══════════════════════════════════════");
                if (profile.TunnelType == TunnelType.Named)
                {
                    AddLog(string.Format("Starting named tunnel '{0}' -> {1}://localhost:{2}...",
                        profile.TunnelName, profile.Protocol, profile.Port));
                }
                else if (profile.TunnelType == TunnelType.Client)
                {
                    AddLog(string.Format("Starting {0} client: 127.0.0.1:{1} -> {2}...",
                        profile.Protocol.ToUpper(), profile.Port, profile.Hostname));
                }
                else
                {
                    AddLog(string.Format("Starting tunnel on {0}://localhost:{1}...", profile.Protocol, profile.Port));
                }
                AddLog("> cloudflared " + TunnelCommandBuilder.BuildForLog(profile));
                AddLog("═══════════════════════════════════════");

                OnStatusChanged?.Invoke(profile, true, "Starting...");

                // Start health check timer if Firebase is enabled
                if (isFirebaseEnabled)
                {
                    StartHealthCheckTimer();
                }

                // Client mode prints no public URL: treat it as ready once the listener is up
                // (normally detected from the log; this is the fallback if the line is missed).
                if (profile.TunnelType == TunnelType.Client)
                {
                    await Task.Delay(5000);
                    if (profile.IsRunning && !clientReady && profile.Process != null && !profile.Process.HasExited)
                    {
                        MarkClientReady();
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    string.Format("Error starting tunnel: {0}", ex.Message),
                    "Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);

                AddLog(string.Format("ERROR: {0}", ex.Message));
                ResetUI();
                if (isFirebaseEnabled) { await UpdateFirebaseStatus("failed"); }
            }
        }

        /// <summary>Stops the tunnel without freezing the UI (fire and forget).</summary>
        public void StopTunnel()
        {
            var ignored = StopTunnelAsync();
        }

        /// <summary>
        /// Non-blocking stop (like the Android app): the UI state is reset at once, the process is killed
        /// in the background. Await it when the process must really be gone (e.g. before updating cloudflared.exe).
        /// </summary>
        public async Task StopTunnelAsync()
        {
            try
            {
                stopping = true;

                Process proc = profile.Process;
                profile.Process = null;

                healthCheckTimer?.Dispose();
                healthCheckTimer = null;

                AddLog("Stopping tunnel...");
                ResetUI();
                OnStatusChanged?.Invoke(profile, false, "Stopped");

                if (proc != null)
                {
                    await Task.Run(() =>
                    {
                        try
                        {
                            if (!proc.HasExited)
                            {
                                proc.Kill();
                                proc.WaitForExit(5000);
                            }
                        }
                        catch { /* already gone */ }
                        try { proc.Dispose(); } catch { }
                    });
                }

                if (isFirebaseEnabled)
                {
                    await UpdateFirebaseStatus("stopped");
                }

                AddLog("Tunnel stopped successfully.");
                AddLog("\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550\u2550");
            }
            catch (Exception ex)
            {
                AddLog(string.Format("ERROR: {0}", ex.Message));
            }
        }

        /// <summary>
        /// Used when the app exits: kills cloudflared right now (blocking) and does a best-effort
        /// Firebase "stopped" update so a dead URL is not left behind as "running".
        /// </summary>
        public void KillNow()
        {
            stopping = true;
            healthCheckTimer?.Dispose();
            healthCheckTimer = null;

            Process proc = profile.Process;
            profile.Process = null;
            bool wasRunning = profile.IsRunning;
            profile.IsRunning = false;
            profile.TunnelUrl = string.Empty;

            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        proc.WaitForExit(3000);
                    }
                }
                catch { }
                try { proc.Dispose(); } catch { }
            }

            if (wasRunning && isFirebaseEnabled)
            {
                // Task.Run keeps the continuation off the UI thread, so waiting here cannot deadlock.
                try { Task.Run(() => UpdateFirebaseStatus("stopped")).Wait(3000); } catch { }
            }
        }

        /// <summary>
        /// Re-attaches to a cloudflared.exe that is still running from a previous session
        /// (the app crashed / was killed). Its console output is not available any more.
        /// </summary>
        public void AttachRecovered(Process proc, string url)
        {
            stopping = false;
            wentLive = true;
            namedTunnelConnected = true;
            clientReady = true;

            profile.Process = proc;
            profile.IsRunning = true;
            profile.TunnelUrl = !string.IsNullOrEmpty(url) ? url : (profile.GetPublicUrl() ?? string.Empty);

            try
            {
                proc.EnableRaisingEvents = true;
                proc.Exited += Process_Exited;
            }
            catch { /* cannot watch it; Stop still works */ }

            UrlTextBox.Text = profile.TunnelUrl;
            UrlSection.Visibility = profile.TunnelUrl.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            StartStopButton.Content = "\u23F9\uFE0F Stop Tunnel";
            StartStopButton.Background = new SolidColorBrush(Color.FromRgb(244, 67, 54));
            StatusText.Text = "Running";
            StatusText.Foreground = new SolidColorBrush(Colors.Green);
            StatusIndicator.Fill = new SolidColorBrush(Colors.Green);
            EditButton.IsEnabled = false;
            DeleteButton.IsEnabled = false;

            AddLog(string.Format("\u2713 Recovered the running tunnel from the previous session (PID {0}). Its console output is not available.", proc.Id));
            OnStatusChanged?.Invoke(profile, true, "Running");
        }

        private void ResetUI()
        {
            profile.IsRunning = false;
            profile.TunnelUrl = string.Empty;
            namedTunnelConnected = false;
            clientReady = false;
            StartStopButton.Content = "▶️ Start Tunnel";
            StartStopButton.Background = new SolidColorBrush(Color.FromRgb(76, 175, 80));
            StatusText.Text = "Stopped";
            StatusText.Foreground = new SolidColorBrush(Colors.Red);
            StatusIndicator.Fill = new SolidColorBrush(Colors.Red);
            UrlSection.Visibility = Visibility.Collapsed;
            EditButton.IsEnabled = true;
            DeleteButton.IsEnabled = true;
        }

        private void Process_Exited(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // Ignore events of an old process (stopped by the user, or replaced by a newer start).
                if (stopping || !profile.IsRunning || !ReferenceEquals(sender, profile.Process)) return;

                int code = -1;
                try { code = ((Process)sender).ExitCode; } catch { }
                AddLog(string.Format("✗ cloudflared exited unexpectedly (exit code {0}). See the log above.", code));
                healthCheckTimer?.Dispose();
                healthCheckTimer = null;
                profile.Process = null;
                ResetUI();
                OnStatusChanged?.Invoke(profile, false, "Stopped");

                if (isFirebaseEnabled)
                {
                    var ignored = UpdateFirebaseStatus(wentLive ? "stopped" : "failed");
                }
            }));
        }

        private void MarkClientReady()
        {
            if (clientReady) return;
            clientReady = true;
            wentLive = true;

            string endpoint = string.Format("127.0.0.1:{0}", profile.Port);
            profile.TunnelUrl = endpoint;
            UrlTextBox.Text = endpoint;
            UrlSection.Visibility = Visibility.Visible;
            StatusText.Text = "Running";
            StatusText.Foreground = new SolidColorBrush(Colors.Green);
            StatusIndicator.Fill = new SolidColorBrush(Colors.Green);

            AddLog("═══════════════════════════════════════");
            AddLog("✓ Client is ACTIVE!");
            AddLog(string.Format("✓ Connect your {0} app to {1}", profile.Protocol.ToUpper(), endpoint));
            AddLog("═══════════════════════════════════════");

            OnStatusChanged?.Invoke(profile, true, "Running");
            try { System.Media.SystemSounds.Beep.Play(); } catch { }
        }

        private void Process_OutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                Dispatcher.Invoke(() =>
                {
                    AddLog(e.Data);
                    ProcessTunnelOutput(e.Data);
                });
            }
        }

        private void Process_ErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                Dispatcher.Invoke(() =>
                {
                    AddLog(e.Data);
                    ProcessTunnelOutput(e.Data);
                });
            }
        }

        /// <summary>
        /// Watches cloudflared's stdout/stderr to figure out when the tunnel
        /// is actually live, and what its public URL is. Random tunnels print
        /// a random *.trycloudflare.com URL; named tunnels just log connection
        /// registrations since the hostname is already known up front.
        /// </summary>
        private async void ProcessTunnelOutput(string output)
        {
            if (profile.TunnelType == TunnelType.Client)
            {
                if (!clientReady && output.IndexOf("listener", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    MarkClientReady();
                }
                return;
            }

            if (profile.TunnelType == TunnelType.Named)
            {
                if (namedTunnelConnected) return;

                if (output.IndexOf("Registered tunnel connection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    output.IndexOf("Connection established", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    namedTunnelConnected = true;
                    wentLive = true;

                    string url = profile.GetPublicUrl();
                    if (string.IsNullOrWhiteSpace(profile.Hostname)) url = "";
                    profile.TunnelUrl = url;
                    UrlTextBox.Text = url;
                    UrlSection.Visibility = url.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    StatusText.Text = "Running";
                    StatusText.Foreground = new SolidColorBrush(Colors.Green);
                    StatusIndicator.Fill = new SolidColorBrush(Colors.Green);

                    AddLog("═══════════════════════════════════════");
                    AddLog("✓ Named tunnel is ACTIVE!");
                    AddLog(string.Format("✓ Public URL: {0}", url));
                    AddLog("═══════════════════════════════════════");

                    OnStatusChanged?.Invoke(profile, true, "Running");

                    try { System.Media.SystemSounds.Beep.Play(); } catch { }
                }
                else if (output.IndexOf("failed to connect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         output.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Keep status as "Starting..." but surface it via the log; the
                    // process error stream already shows the details above.
                }

                return;
            }

            // ----- Random (quick) tunnel: look for the *.trycloudflare.com URL -----
            Match match = Regex.Match(output, @"https://[a-zA-Z0-9\-]+\.trycloudflare\.com");

            if (match.Success)
            {
                string url = match.Value;

                // "https://api.trycloudflare.com" shows up in cloudflared's own messages/errors - it is not the tunnel.
                if (url.IndexOf("api.trycloudflare.com", StringComparison.OrdinalIgnoreCase) >= 0) return;
                // The same URL is printed again in later lines: only react once.
                if (string.Equals(url, profile.TunnelUrl, StringComparison.OrdinalIgnoreCase)) return;

                wentLive = true;
                profile.TunnelUrl = url;
                UrlTextBox.Text = url;
                UrlSection.Visibility = Visibility.Visible;
                StatusText.Text = "Running";
                StatusText.Foreground = new SolidColorBrush(Colors.Green);
                StatusIndicator.Fill = new SolidColorBrush(Colors.Green);

                AddLog("═══════════════════════════════════════");
                AddLog("✓ Tunnel is ACTIVE!");
                AddLog(string.Format("✓ Public URL: {0}", url));

                // Update Firebase with tunnel URL
                if (isFirebaseEnabled)
                {
                    await UpdateFirebaseTunnelInfo(url, "running");
                    AddLog("✓ Firebase updated with tunnel URL");
                }

                AddLog("═══════════════════════════════════════");

                OnStatusChanged?.Invoke(profile, true, "Running");

                try
                {
                    System.Media.SystemSounds.Beep.Play();
                }
                catch { }
            }
        }

        private async Task UpdateFirebaseStatus(string status)
        {
            if (!isFirebaseEnabled || firebaseService == null) return;

            try
            {
                var data = new
                {
                    status = status,
                    updated_at = GetPreciseTimestamp(),
                    name = profile.Name,
                    local_port = profile.Port,
                    protocol = profile.Protocol,
                    is_healthy = status == "running",
                    health_check_count = healthCheckCount
                };

                await firebaseService.UpdateDataAsync($"tunnels/{profile.Id}", data);
            }
            catch (Exception ex)
            {
                AddLog($"Firebase update error: {ex.Message}");
            }
        }

        private async Task UpdateFirebaseTunnelInfo(string url, string status)
        {
            if (!isFirebaseEnabled || firebaseService == null) return;

            try
            {
                var now = GetPreciseTimestamp();
                healthCheckCount = 0;

                var tunnelData = new TunnelFirebaseData
                {
                    url = url,
                    name = profile.Name,
                    local_port = profile.Port,
                    protocol = profile.Protocol,
                    status = status,
                    created_at = now,
                    updated_at = now,
                    is_healthy = true,
                    health_check_count = healthCheckCount
                };

                // Save current tunnel using profile ID as key
                await firebaseService.SetDataAsync($"tunnels/{profile.Id}", tunnelData);

                // Add to history
                var historyData = new TunnelHistoryData
                {
                    url = url,
                    name = profile.Name,
                    local_port = profile.Port,
                    created_at = now
                };

                await firebaseService.PushToHistoryAsync(historyData);
            }
            catch (Exception ex)
            {
                AddLog($"Firebase tunnel update error: {ex.Message}");
            }
        }

        private void StartHealthCheckTimer()
        {
            // Health check every 30 seconds
            healthCheckTimer = new Timer(async _ => await PerformHealthCheck(), null,
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }

        private async Task PerformHealthCheck()
        {
            if (!profile.IsRunning || string.IsNullOrEmpty(profile.TunnelUrl) || !isFirebaseEnabled)
                return;

            try
            {
                using (var httpClient = new System.Net.Http.HttpClient())
                {
                    httpClient.Timeout = TimeSpan.FromSeconds(10);
                    var response = await httpClient.GetAsync(profile.TunnelUrl);

                    bool isHealthy = response.IsSuccessStatusCode ||
                                   (int)response.StatusCode == 503 ||
                                   (int)response.StatusCode < 502;

                    healthCheckCount++;

                    // Update Firebase health status
                    var healthData = new
                    {
                        is_healthy = isHealthy,
                        health_check_count = healthCheckCount,
                        updated_at = GetPreciseTimestamp(),
                        last_health_check_status = (int)response.StatusCode
                    };

                    await firebaseService.UpdateDataAsync($"tunnels/{profile.Id}", healthData);

                    Dispatcher.Invoke(() =>
                    {
                        if (isHealthy)
                        {
                            AddLog($"Health check: OK (HTTP {(int)response.StatusCode})");
                        }
                        else
                        {
                            AddLog($"Health check: WARNING (HTTP {(int)response.StatusCode})");
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => AddLog($"Health check failed: {ex.Message}"));

                if (isFirebaseEnabled)
                {
                    var healthData = new
                    {
                        is_healthy = false,
                        health_check_count = healthCheckCount,
                        updated_at = GetPreciseTimestamp(),
                        last_health_error = ex.Message
                    };

                    await firebaseService.UpdateDataAsync($"tunnels/{profile.Id}", healthData);
                }
            }
        }

        private async void TestFirebaseButton_Click(object sender, RoutedEventArgs e)
        {
            if (!profile.HasFirebaseConfig())
            {
                MessageBox.Show("No Firebase configuration found.", "Firebase Test",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            TestFirebaseButton.IsEnabled = false;
            TestFirebaseButton.Content = "🔄 Testing...";

            try
            {
                var testFirebase = new FirebaseService(profile.FirebaseUrl, profile.FirebaseApiKey);
                bool result = await testFirebase.TestConnectionAsync();

                if (result)
                {
                    UpdateFirebaseStatus("Test Successful", Colors.Green);
                    AddLog("✓ Firebase connection test successful");
                    MessageBox.Show("Firebase connection test successful!", "Firebase Test",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    UpdateFirebaseStatus("Test Failed", Colors.Red);
                    AddLog("✗ Firebase connection test failed");
                    MessageBox.Show("Firebase connection test failed. Check your URL and API key.", "Firebase Test",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }

                testFirebase.Dispose();
            }
            catch (Exception ex)
            {
                UpdateFirebaseStatus("Test Error", Colors.Red);
                AddLog($"Firebase test error: {ex.Message}");
                MessageBox.Show($"Firebase test error: {ex.Message}", "Firebase Test",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                TestFirebaseButton.IsEnabled = true;
                TestFirebaseButton.Content = "🔥 Test Firebase";
            }
        }

        private string GetPreciseTimestamp()
        {
            return DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        }

        private async void CopyUrlButton_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(UrlTextBox.Text))
            {
                try
                {
                    Clipboard.SetText(UrlTextBox.Text);
                    AddLog("\u2713 URL copied to clipboard.");

                    // Short inline confirmation instead of a modal box (like the Android toast).
                    CopyUrlButton.Content = "\u2713 Copied";
                    await Task.Delay(1500);
                    CopyUrlButton.Content = "\U0001F4CB Copy";
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        string.Format("Failed to copy URL: {0}", ex.Message),
                        "Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                }
            }
        }

        private void QrCodeButton_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(profile.TunnelUrl))
            {
                QRCodeWindow qrWindow = new QRCodeWindow(profile.TunnelUrl, profile.Name);
                qrWindow.Owner = Window.GetWindow(this);
                qrWindow.ShowDialog();
                AddLog("QR Code displayed.");
            }
        }

        private void ClearLogButton_Click(object sender, RoutedEventArgs e)
        {
            LogTextBox.Text = "";
            logLineCount = 0;
            AddLog("Log cleared.");
        }

        private void EditButton_Click(object sender, RoutedEventArgs e)
        {
            OnEditRequested?.Invoke(profile);
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            OnDeleteRequested?.Invoke(profile);
        }

        private void AddLog(string message)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            LogTextBox.AppendText(string.Format("[{0}] {1}\n", timestamp, message));

            // Keep the box small: drop the oldest 100 lines once it passes 600 (no unbounded growth).
            if (++logLineCount > 600)
            {
                string text = LogTextBox.Text;
                int idx = 0;
                for (int i = 0; i < 100; i++)
                {
                    idx = text.IndexOf('\n', idx);
                    if (idx < 0) break;
                    idx++;
                }
                if (idx > 0)
                {
                    LogTextBox.Text = text.Substring(idx);
                    logLineCount -= 100;
                }
            }
            LogTextBox.ScrollToEnd();

            // Also show it in the shared console (skip the decorative separator lines).
            if (message != null && !message.StartsWith("\u2550"))
            {
                LogHub.Add(profile.Id, profile.Name, message);
            }
        }
    }
}
