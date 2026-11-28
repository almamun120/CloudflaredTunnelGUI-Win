using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudflaredTunnelGUI.Models;
using CloudflaredTunnelGUI.Controls;
using CloudflaredTunnelGUI.Services;
using Newtonsoft.Json;

namespace CloudflaredTunnelGUI
{
    public partial class MainWindow : Window
    {
        private List<TunnelProfile> profiles;
        private Dictionary<string, TunnelProfileControl> profileControls;
        // Everything lives inside the app folder: cloudflared.exe, .cloudflared\, tunnel_profiles.json
        private string cloudflaredPath = AppPaths.CloudflaredExe;
        private TunnelProfile selectedProfile;
        private string profilesFilePath = AppPaths.ProfilesFile;

        private bool exitRequested;
        private bool hiddenToTray;
        private System.Windows.Forms.NotifyIcon trayIcon;
        private bool consoleAutoScroll = true;

        public MainWindow()
        {
            InitializeComponent();
            profiles = new List<TunnelProfile>();
            profileControls = new Dictionary<string, TunnelProfileControl>();

            InitTray();
            LogHub.LineAdded += Hub_LineAdded;
            LogHub.Cleared += Hub_Cleared;
            RebuildConsole();

            // Windows log-off / shutdown must not be blocked by the "tunnels are running" question.
            Application.Current.SessionEnding += (s, e) => { exitRequested = true; };

            LoadProfiles();
            UpdateProfileCount();
            Loaded += MainWindow_Loaded;
        }

        private void SaveProfiles()
        {
            try
            {
                string json = JsonConvert.SerializeObject(profiles, Formatting.Indented);
                File.WriteAllText(profilesFilePath, json);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Error saving profiles: {ex.Message}",
                    "Save Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private void LoadProfiles()
        {
            try
            {
                if (File.Exists(profilesFilePath))
                {
                    string json = File.ReadAllText(profilesFilePath);
                    var loadedProfiles = JsonConvert.DeserializeObject<List<TunnelProfile>>(json);

                    if (loadedProfiles != null && loadedProfiles.Count > 0)
                    {
                        profiles = loadedProfiles;

                        // Ensure protocol is set for existing profiles
                        foreach (var profile in profiles)
                        {
                            if (string.IsNullOrEmpty(profile.Protocol))
                                profile.Protocol = "http";
                            profile.EnforceFirebaseRule();
                        }

                        foreach (var profile in profiles)
                        {
                            AddProfileToList(profile);
                        }

                        NoProfilesText.Visibility = Visibility.Collapsed;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Error loading profiles: {ex.Message}",
                    "Load Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        // ==================================================================
        //  Start-up: bundled cloudflared binary + app-local .cloudflared config
        // ==================================================================
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            LogHub.Sys("[INFO] Cloudflared Tunnel Manager v" + ver.ToString(3) + " ready - data folder: " + AppPaths.BaseDir);

            await EnsureBinaryAsync();
            ImportLegacyConfigIfNeeded();
            FixNamedProfiles();
            RecoverRunningTunnels();
            await RefreshBinaryVersionAsync();

            if (!File.Exists(cloudflaredPath)) LogHub.Sys("[WARN] cloudflared is not installed. Use the cloudflared button to install it.");
        }

        private async Task<bool> EnsureBinaryAsync()
        {
            if (File.Exists(cloudflaredPath))
            {
                AddProfileButton.IsEnabled = true;
                return true;
            }

            AddProfileButton.IsEnabled = false;
            var ask = MessageBox.Show(
                "cloudflared.exe was not found inside the app folder.\n\n" +
                "Download the latest official build now? It will be stored here:\n" + cloudflaredPath,
                "cloudflared not found",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (ask != MessageBoxResult.Yes) return false;

            bool ok = await DownloadBinaryAsync();
            AddProfileButton.IsEnabled = ok;
            return ok;
        }

        private async Task<bool> DownloadBinaryAsync()
        {
            BinaryButton.IsEnabled = false;
            LogHub.Sys("[INFO] Downloading the latest cloudflared...");
            try
            {
                var result = await CloudflaredBinaryService.DownloadLatestAsync(
                    cloudflaredPath,
                    pct => Dispatcher.BeginInvoke(new Action(() => BinaryVersionText.Text = "Downloading cloudflared... " + pct + "%")));

                if (!result.success)
                {
                    LogHub.Sys("[ERROR] cloudflared download failed: " + result.message);
                    MessageBox.Show("Could not download cloudflared:\n" + result.message,
                        "Download failed", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
                LogHub.Sys("[SUCCESS] " + result.message);
                return true;
            }
            finally
            {
                BinaryButton.IsEnabled = true;
                await RefreshBinaryVersionAsync();
            }
        }

        private async Task RefreshBinaryVersionAsync()
        {
            string v = await CloudflaredBinaryService.GetVersionAsync(cloudflaredPath);
            if (string.IsNullOrEmpty(v))
            {
                BinaryVersionText.Text = "cloudflared: not installed";
                return;
            }

            long mb = 0;
            try { mb = new FileInfo(cloudflaredPath).Length / 1048576; } catch { }
            BinaryVersionText.Text = string.Format("cloudflared {0} \u00B7 {1} MB \u00B7 {2}",
                v, mb, Environment.Is64BitOperatingSystem ? "amd64" : "386");
        }

        private async void BinaryButton_Click(object sender, RoutedEventArgs e)
        {
            int running = profiles.Count(p => p.IsRunning);

            string current = await CloudflaredBinaryService.GetVersionAsync(cloudflaredPath);
            string msg = current == null
                ? "cloudflared is not installed in the app folder.\n\nDownload the latest official build?"
                : "Installed: " + current + "\n\nDownload the latest official build and replace it?";
            if (running > 0)
                msg += string.Format("\n\nThis will stop {0} running tunnel(s) first (cloudflared.exe can't be replaced while it runs).", running);

            if (MessageBox.Show(msg, "cloudflared", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            if (running > 0)
            {
                await StopAllTunnelsAsync();
                await Task.Delay(500);
            }

            if (await DownloadBinaryAsync())
            {
                AddProfileButton.IsEnabled = true;
                MessageBox.Show("cloudflared is up to date.\n\nRestart your tunnels if you stopped them.", "cloudflared",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>
        /// First run only: if the system-wide %USERPROFILE%\.cloudflared has a login cert / tunnel
        /// credentials and the app's own folder is empty, offer to copy them in (originals untouched).
        /// </summary>
        private void ImportLegacyConfigIfNeeded()
        {
            try
            {
                string marker = Path.Combine(AppPaths.BaseDir, ".legacy_checked");
                if (File.Exists(marker)) return;

                string localCert = Path.Combine(AppPaths.ConfigDir, "cert.pem");
                bool localHasData = File.Exists(localCert) ||
                    (Directory.Exists(AppPaths.ConfigDir) && Directory.GetFiles(AppPaths.ConfigDir, "*.json").Length > 0);

                string legacy = AppPaths.LegacyConfigDir;
                bool legacyHasData = Directory.Exists(legacy) &&
                    (File.Exists(Path.Combine(legacy, "cert.pem")) || Directory.GetFiles(legacy, "*.json").Length > 0);

                if (!localHasData && legacyHasData)
                {
                    var ask = MessageBox.Show(
                        "Found an existing cloudflared login / tunnel credentials in:\n" + legacy +
                        "\n\nCopy them into this app's own .cloudflared folder?\n(The originals are left untouched.)",
                        "Import existing cloudflared config",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (ask == MessageBoxResult.Yes)
                    {
                        int n = BackupService.ImportConfigFolder(legacy);
                        MessageBox.Show(string.Format("Imported {0} file(s) into:\n{1}", n, AppPaths.ConfigDir),
                            "Import finished", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }

                File.WriteAllText(marker, DateTime.Now.ToString("o"));
            }
            catch { /* non-critical */ }
        }

        /// <summary>Points every Named profile at credentials/config inside the app's .cloudflared folder.</summary>
        private void FixNamedProfiles()
        {
            bool changed = false;
            foreach (var p in profiles.Where(x => x.TunnelType == TunnelType.Named))
            {
                try
                {
                    string before = p.CredentialsFilePath + "|" + p.ConfigFilePath;
                    ProfileMaintenance.NormalizeNamed(p);
                    if (before != p.CredentialsFilePath + "|" + p.ConfigFilePath) changed = true;
                }
                catch { /* the user can fix it from Edit */ }
            }
            if (changed) SaveProfiles();
        }

        // ==================================================================
        //  Backup / Restore / data folder
        // ==================================================================
        private void BackupButton_Click(object sender, RoutedEventArgs e)
        {
            var ask = MessageBox.Show(
                "Include secrets in the backup?\n\n" +
                "Secrets = Firebase API keys and Client service-token secrets.\n" +
                "The login cert and tunnel credentials from .cloudflared are always included, so keep the zip private.\n\n" +
                "Yes = include secrets     No = leave them out",
                "Backup",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);
            if (ask == MessageBoxResult.Cancel) return;

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save backup",
                Filter = "Zip backup (*.zip)|*.zip",
                FileName = "cloudflared-tunnels-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".zip"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                SaveProfiles();
                BackupService.Export(dlg.FileName, profiles, ask == MessageBoxResult.Yes);
                LogHub.Sys("[SUCCESS] Backup saved: " + dlg.FileName);
                MessageBox.Show("Backup saved:\n" + dlg.FileName, "Backup", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LogHub.Sys("[ERROR] Backup failed: " + ex.Message);
                MessageBox.Show("Backup failed: " + ex.Message, "Backup", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RestoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (profiles.Any(p => p.IsRunning))
            {
                MessageBox.Show("Stop all running tunnels before restoring.", "Tunnels running",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select backup zip",
                Filter = "Zip backup (*.zip)|*.zip"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                var r = BackupService.Restore(dlg.FileName, profiles);
                SaveProfiles();
                ReloadProfileListUi();
                LogHub.Sys(string.Format("[SUCCESS] Restored {0} new / {1} updated profile(s), {2} config file(s)", r.Added, r.Updated, r.Files));
                MessageBox.Show(
                    string.Format("Restore finished.\n\nNew profiles: {0}\nUpdated profiles: {1}\nSkipped (invalid): {2}\nConfig files restored: {3}",
                        r.Added, r.Updated, r.Skipped, r.Files),
                    "Restore", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                LogHub.Sys("[ERROR] Restore failed: " + ex.Message);
                MessageBox.Show("Restore failed: " + ex.Message, "Restore", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void OpenDataFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + AppPaths.BaseDir + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open the folder: " + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ReloadProfileListUi()
        {
            selectedProfile = null;
            profileControls.Clear();

            ProfileListPanel.Children.Clear();
            ProfileListPanel.Children.Add(NoProfilesText);
            NoProfilesText.Visibility = profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            ProfileDetailsPanel.Children.Clear();
            ProfileDetailsPanel.Children.Add(NoSelectionText);
            NoSelectionText.Visibility = Visibility.Visible;

            foreach (var profile in profiles.ToList())
            {
                AddProfileToList(profile);
            }
            UpdateProfileCount();
        }

        private static TextBox AddLabeledTextBox(StackPanel parent, string label, string hint, string text)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            panel.Children.Add(new TextBlock
            {
                Text = label,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });
            var box = new TextBox
            {
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center,
                Text = text ?? ""
            };
            panel.Children.Add(box);
            if (!string.IsNullOrEmpty(hint))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = hint,
                    FontSize = 10,
                    Foreground = Brushes.Gray,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }
            parent.Children.Add(panel);
            return box;
        }

        private static string TypeLabel(TunnelType t)
        {
            return t == TunnelType.Named ? "NAMED" : t == TunnelType.Client ? "CLIENT" : "RANDOM";
        }

        private static SolidColorBrush TypeBrush(TunnelType t)
        {
            return t == TunnelType.Named ? new SolidColorBrush(Color.FromRgb(156, 39, 176))
                 : t == TunnelType.Client ? new SolidColorBrush(Color.FromRgb(0, 150, 136))
                 : new SolidColorBrush(Color.FromRgb(121, 85, 72));
        }

        private void AddProfileButton_Click(object sender, RoutedEventArgs e)
        {
            ShowAddEditProfileDialog(null);
        }

        // ==================================================================
        //  Add / Edit Profile dialog
        // ==================================================================
        private void ShowAddEditProfileDialog(TunnelProfile existingProfile)
        {
            bool isEdit = existingProfile != null;
            string title = isEdit ? "Edit Profile" : "Add New Profile";

            Window dialog = new Window
            {
                Title = title,
                Width = 560,
                Height = 760,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                ResizeMode = ResizeMode.CanResize,
                MinWidth = 480,
                MinHeight = 500
            };

            ScrollViewer scrollViewer = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(20)
            };

            StackPanel root = new StackPanel();

            // ---------------- Profile Name ----------------
            StackPanel namePanel = new StackPanel { Margin = new Thickness(0, 0, 0, 15) };
            namePanel.Children.Add(new TextBlock
            {
                Text = "Profile Name:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });

            TextBox nameTextBox = new TextBox
            {
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            if (isEdit) nameTextBox.Text = existingProfile.Name;
            namePanel.Children.Add(nameTextBox);
            root.Children.Add(namePanel);

            // ---------------- Tunnel Type ----------------
            StackPanel typePanel = new StackPanel { Margin = new Thickness(0, 0, 0, 15) };
            typePanel.Children.Add(new TextBlock
            {
                Text = "Tunnel Type:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });

            ComboBox tunnelTypeComboBox = new ComboBox
            {
                Height = 30,
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            tunnelTypeComboBox.Items.Add(new ComboBoxItem { Content = "Random Tunnel (quick, *.trycloudflare.com)", Tag = TunnelType.Random });
            tunnelTypeComboBox.Items.Add(new ComboBoxItem { Content = "Named Tunnel (your own domain)", Tag = TunnelType.Named });
            tunnelTypeComboBox.Items.Add(new ComboBoxItem { Content = "Client (connect to a remote tunnel: RDP / SMB / SSH / TCP)", Tag = TunnelType.Client });
            tunnelTypeComboBox.SelectedIndex = isEdit ? (int)existingProfile.TunnelType : 0;
            typePanel.Children.Add(tunnelTypeComboBox);
            root.Children.Add(typePanel);

            // ---------------- Port ----------------
            StackPanel portPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 15) };
            TextBlock portLabel = new TextBlock
            {
                Text = "Local Port:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            };
            portPanel.Children.Add(portLabel);

            TextBox portTextBox = new TextBox
            {
                Height = 30,
                Text = "8080",
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            if (isEdit) portTextBox.Text = existingProfile.Port.ToString();
            portPanel.Children.Add(portTextBox);
            root.Children.Add(portPanel);

            // ---------------- Protocol ----------------
            StackPanel protocolPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 15) };
            TextBlock protocolLabel = new TextBlock
            {
                Text = "Local Service Protocol:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            };
            protocolPanel.Children.Add(protocolLabel);

            ComboBox protocolComboBox = new ComboBox
            {
                Height = 30,
                FontSize = 12,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            // Items are filled per tunnel type by refreshTypeVisibility() below.
            protocolPanel.Children.Add(protocolComboBox);
            root.Children.Add(protocolPanel);

            // ==================================================================
            //  RANDOM TUNNEL PANEL (Firebase, optional)
            // ==================================================================
            StackPanel randomPanel = new StackPanel();

            TextBlock firebaseHeader = new TextBlock
            {
                Text = "🔥 Firebase Configuration (Optional)",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(255, 87, 34)),
                Margin = new Thickness(0, 10, 0, 10)
            };
            randomPanel.Children.Add(firebaseHeader);

            StackPanel firebaseUrlPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 15) };
            firebaseUrlPanel.Children.Add(new TextBlock
            {
                Text = "Firebase Database URL:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });

            TextBox firebaseUrlTextBox = new TextBox
            {
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center,
                Text = ""
            };
            if (isEdit && !string.IsNullOrEmpty(existingProfile.FirebaseUrl))
                firebaseUrlTextBox.Text = existingProfile.FirebaseUrl;

            firebaseUrlPanel.Children.Add(firebaseUrlTextBox);
            firebaseUrlPanel.Children.Add(new TextBlock
            {
                Text = "Example: https://your-project-default-rtdb.firebaseio.com",
                FontSize = 10,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0)
            });
            randomPanel.Children.Add(firebaseUrlPanel);

            StackPanel firebaseKeyPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 15) };
            firebaseKeyPanel.Children.Add(new TextBlock
            {
                Text = "Firebase API Key (Optional):",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });

            TextBox firebaseKeyTextBox = new TextBox
            {
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            if (isEdit) firebaseKeyTextBox.Text = existingProfile.FirebaseApiKey ?? "";
            firebaseKeyPanel.Children.Add(firebaseKeyTextBox);
            firebaseKeyPanel.Children.Add(new TextBlock
            {
                Text = "Leave empty for public access or if using Firebase Security Rules",
                FontSize = 10,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0)
            });
            randomPanel.Children.Add(firebaseKeyPanel);

            Border firebaseHelpBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(245, 245, 245)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(224, 224, 224)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 15)
            };
            firebaseHelpBorder.Child = new TextBlock
            {
                Text = "ℹ️ Firebase Setup:\n" +
                       "1. Go to Firebase Console (console.firebase.google.com)\n" +
                       "2. Create/select your project\n" +
                       "3. Go to Realtime Database\n" +
                       "4. Copy the database URL\n" +
                       "5. Optionally get API key from Project Settings",
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 100))
            };
            randomPanel.Children.Add(firebaseHelpBorder);

            root.Children.Add(randomPanel);

            // ==================================================================
            //  NAMED TUNNEL PANEL (login / create / route dns / config)
            // ==================================================================
            StackPanel namedPanel = new StackPanel();

            TextBlock namedHeader = new TextBlock
            {
                Text = "🔗 Named Tunnel Setup",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(156, 39, 176)),
                Margin = new Thickness(0, 10, 0, 10)
            };
            namedPanel.Children.Add(namedHeader);

            // Tunnel Name
            StackPanel tunnelNamePanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            tunnelNamePanel.Children.Add(new TextBlock
            {
                Text = "Tunnel Name:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });
            TextBox tunnelNameTextBox = new TextBox
            {
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center,
                Text = isEdit ? existingProfile.TunnelName : ""
            };
            tunnelNamePanel.Children.Add(tunnelNameTextBox);
            tunnelNamePanel.Children.Add(new TextBlock
            {
                Text = "e.g. mytunnel  (a friendly name for the tunnel in your Cloudflare account)",
                FontSize = 10,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0)
            });
            namedPanel.Children.Add(tunnelNamePanel);

            // Public Hostname
            StackPanel hostnamePanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            hostnamePanel.Children.Add(new TextBlock
            {
                Text = "Public Hostname:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });
            TextBox hostnameTextBox = new TextBox
            {
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center,
                Text = isEdit ? existingProfile.Hostname : ""
            };
            hostnamePanel.Children.Add(hostnameTextBox);
            hostnamePanel.Children.Add(new TextBlock
            {
                Text = "e.g. app.yourdomain.com  (a domain/subdomain in your Cloudflare account; leave empty for a catch-all rule)",
                FontSize = 10,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0)
            });
            namedPanel.Children.Add(hostnamePanel);

            // Setup step buttons
            WrapPanel setupButtonsPanel = new WrapPanel
            {
                Margin = new Thickness(0, 5, 0, 10)
            };

            Button loginButton = new Button
            {
                Content = "1️⃣ Cloudflare Login",
                Height = 32,
                Background = new SolidColorBrush(Color.FromRgb(33, 150, 243)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0)
            };
            Button createTunnelButton = new Button
            {
                Content = "2️⃣ Create Tunnel",
                Height = 32,
                Background = new SolidColorBrush(Color.FromRgb(255, 152, 0)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0)
            };
            Button routeDnsButton = new Button
            {
                Content = "3️⃣ Route DNS",
                Height = 32,
                Background = new SolidColorBrush(Color.FromRgb(76, 175, 80)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0)
            };

            setupButtonsPanel.Children.Add(loginButton);
            setupButtonsPanel.Children.Add(createTunnelButton);
            setupButtonsPanel.Children.Add(routeDnsButton);

            // Shown once cloudflared prints the login URL (in case the browser did not open by itself).
            string lastLoginUrl = null;
            Button copyLoginUrlButton = new Button
            {
                Content = "\U0001F4CB Copy login URL",
                Height = 32,
                Background = new SolidColorBrush(Color.FromRgb(96, 125, 139)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Visibility = Visibility.Collapsed
            };
            setupButtonsPanel.Children.Add(copyLoginUrlButton);
            namedPanel.Children.Add(setupButtonsPanel);

            // Already have a tunnel? Look its ID up by name instead of creating a new one.
            TextBlock existingHeader = new TextBlock
            {
                Text = "Already have a tunnel? Fill these in manually, or look the ID up:",
                FontSize = 11,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 4, 0, 8)
            };
            namedPanel.Children.Add(existingHeader);

            Button findTunnelButton = new Button
            {
                Content = "🔎 Find Existing Tunnel ID",
                Height = 30,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Color.FromRgb(96, 125, 139)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Margin = new Thickness(0, 0, 0, 10)
            };
            Button listTunnelsButton = new Button
            {
                Content = "\U0001F4CB List Tunnels",
                Height = 30,
                Background = new SolidColorBrush(Color.FromRgb(96, 125, 139)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Margin = new Thickness(6, 0, 0, 10)
            };

            StackPanel existingButtonsRow = new StackPanel { Orientation = Orientation.Horizontal };
            existingButtonsRow.Children.Add(findTunnelButton);
            existingButtonsRow.Children.Add(listTunnelsButton);
            namedPanel.Children.Add(existingButtonsRow);

            // Tunnel ID - editable, can be auto-filled by "Create Tunnel" / "Find Existing Tunnel ID"
            // or typed in directly if you already know it.
            StackPanel tunnelIdPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            tunnelIdPanel.Children.Add(new TextBlock
            {
                Text = "Tunnel ID:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });
            TextBox tunnelIdTextBox = new TextBox
            {
                Height = 28,
                FontSize = 11,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center,
                IsReadOnly = false,
                Background = Brushes.White,
                Text = isEdit ? existingProfile.TunnelId : ""
            };
            tunnelIdPanel.Children.Add(tunnelIdTextBox);
            tunnelIdPanel.Children.Add(new TextBlock
            {
                Text = "From 'cloudflared tunnel list', or auto-filled by the buttons above.",
                FontSize = 10,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0)
            });
            namedPanel.Children.Add(tunnelIdPanel);

            // Credentials file path - editable, with a Browse button
            StackPanel credsPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            credsPanel.Children.Add(new TextBlock
            {
                Text = "Credentials File:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });

            Grid credsRow = new Grid();
            credsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            credsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBox credsTextBox = new TextBox
            {
                Height = 28,
                FontSize = 10,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center,
                IsReadOnly = false,
                Background = Brushes.White,
                Text = isEdit ? existingProfile.CredentialsFilePath : ""
            };
            Grid.SetColumn(credsTextBox, 0);
            credsRow.Children.Add(credsTextBox);

            Button browseCredsButton = new Button
            {
                Content = "📁 Browse...",
                Height = 28,
                Margin = new Thickness(6, 0, 0, 0),
                Background = new SolidColorBrush(Color.FromRgb(96, 125, 139)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0)
            };
            Grid.SetColumn(browseCredsButton, 1);
            credsRow.Children.Add(browseCredsButton);

            credsPanel.Children.Add(credsRow);
            credsPanel.Children.Add(new TextBlock
            {
                Text = "Kept in this app's .cloudflared folder (a file you pick is copied there on Save)",
                FontSize = 10,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0)
            });
            namedPanel.Children.Add(credsPanel);

            browseCredsButton.Click += (s, args) =>
            {
                var openDialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Select cloudflared credentials JSON file",
                    Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                    InitialDirectory = Directory.Exists(CloudflaredCliService.GetDefaultConfigDir())
                        ? CloudflaredCliService.GetDefaultConfigDir()
                        : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                };

                if (openDialog.ShowDialog() == true)
                {
                    credsTextBox.Text = openDialog.FileName;
                }
            };

            // Log output
            namedPanel.Children.Add(new TextBlock
            {
                Text = "Setup Log:",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });
            TextBox setupLogTextBox = new TextBox
            {
                Height = 110,
                FontSize = 10,
                FontFamily = new FontFamily("Consolas"),
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new SolidColorBrush(Color.FromRgb(30, 30, 30)),
                Foreground = Brushes.LightGreen,
                Padding = new Thickness(5),
                Margin = new Thickness(0, 0, 0, 10)
            };
            namedPanel.Children.Add(setupLogTextBox);

            Action<string> appendSetupLog = (msg) =>
            {
                Dispatcher.Invoke(() =>
                {
                    setupLogTextBox.AppendText($"{DateTime.Now:HH:mm:ss} {msg}\n");
                    setupLogTextBox.ScrollToEnd();
                });
            };

            Border namedHelpBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(245, 245, 245)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(224, 224, 224)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 15)
            };
            namedHelpBorder.Child = new TextBlock
            {
                Text = "ℹ️ New tunnel: 1) Cloudflare Login  2) Create Tunnel  3) Route DNS, then Save.\n" +
                       "Existing tunnel: type the Tunnel Name and Public Hostname, then either click " +
                       "'🔎 Find Existing Tunnel ID' to fetch the ID automatically, or paste the Tunnel ID " +
                       "and Credentials File path directly (both fields are editable). Save generates the " +
                       "config.yml for this profile either way.",
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 100))
            };
            namedPanel.Children.Add(namedHelpBorder);

            root.Children.Add(namedPanel);

            // ==================================================================
            //  CLIENT PANEL (cloudflared access tcp - connect to a remote Named tunnel)
            // ==================================================================
            StackPanel clientPanel = new StackPanel();
            clientPanel.Children.Add(new TextBlock
            {
                Text = "🔌 Client (Access) Setup",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(0, 150, 136)),
                Margin = new Thickness(0, 10, 0, 10)
            });

            TextBox clientHostTextBox = AddLabeledTextBox(clientPanel, "Tunnel Hostname:",
                "e.g. pc.example.com  (the Public Hostname of the remote Named tunnel)",
                isEdit && existingProfile.TunnelType == TunnelType.Client ? existingProfile.Hostname : "");

            TextBox tokenIdTextBox = AddLabeledTextBox(clientPanel, "Service Token ID (optional):",
                "Only for hostnames protected by Cloudflare Access. Leave empty to use the browser login.",
                isEdit ? existingProfile.ServiceTokenId : "");

            StackPanel tokenSecretPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            tokenSecretPanel.Children.Add(new TextBlock
            {
                Text = "Service Token Secret (optional):",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 5)
            });
            PasswordBox tokenSecretBox = new PasswordBox
            {
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(5),
                VerticalContentAlignment = VerticalAlignment.Center,
                Password = isEdit ? (existingProfile.ServiceTokenSecret ?? "") : ""
            };
            tokenSecretPanel.Children.Add(tokenSecretBox);
            clientPanel.Children.Add(tokenSecretPanel);

            Border clientHelpBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(245, 245, 245)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(224, 224, 224)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 15)
            };
            clientHelpBorder.Child = new TextBlock
            {
                Text = "ℹ️ Runs: cloudflared access tcp --hostname <hostname> --url 127.0.0.1:<port>\n" +
                       "Then connect your RDP / SMB / SSH / any TCP app to 127.0.0.1:<port>. " +
                       "The protocol you pick only sets the default port and the label - every protocol is forwarded as raw TCP. " +
                       "UDP is not supported by cloudflared tunnels.",
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 100, 100))
            };
            clientPanel.Children.Add(clientHelpBorder);
            root.Children.Add(clientPanel);

            // ---------------- Toggle visibility / protocol list based on tunnel type ----------------
            bool buildingProtocols = false;
            string initialProtocol = isEdit ? (existingProfile.Protocol ?? "http").ToLower() : null;
            var defaultClientPorts = new Dictionary<string, int> { { "rdp", 3389 }, { "ssh", 22 }, { "smb", 445 } };

            Func<TunnelType, string[]> protocolsFor = t =>
                t == TunnelType.Named ? new[] { "http", "https", "tcp", "ssh", "rdp", "smb" }
                : t == TunnelType.Client ? new[] { "tcp", "rdp", "ssh", "smb" }
                : new[] { "http", "https" };

            Action refreshTypeVisibility = () =>
            {
                var selected = (TunnelType)((ComboBoxItem)tunnelTypeComboBox.SelectedItem).Tag;
                randomPanel.Visibility = selected == TunnelType.Random ? Visibility.Visible : Visibility.Collapsed;
                namedPanel.Visibility = selected == TunnelType.Named ? Visibility.Visible : Visibility.Collapsed;
                clientPanel.Visibility = selected == TunnelType.Client ? Visibility.Visible : Visibility.Collapsed;

                portLabel.Text = selected == TunnelType.Client
                    ? "Local proxy port (your RDP/SMB/SSH app connects to 127.0.0.1:port):"
                    : "Local Port:";
                protocolLabel.Text = selected == TunnelType.Client
                    ? "Protocol (always forwarded as raw TCP):"
                    : "Local Service Protocol:";

                string current = (protocolComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? initialProtocol;
                string[] list = protocolsFor(selected);

                buildingProtocols = true;
                protocolComboBox.Items.Clear();
                foreach (string proto in list)
                {
                    protocolComboBox.Items.Add(new ComboBoxItem { Content = proto.ToUpper(), Tag = proto });
                }
                int idx = current == null ? -1 : Array.IndexOf(list, current);
                protocolComboBox.SelectedIndex = idx >= 0 ? idx : 0;
                buildingProtocols = false;
                initialProtocol = null;
            };

            tunnelTypeComboBox.SelectionChanged += (s, args) => refreshTypeVisibility();
            refreshTypeVisibility();

            // Client mode: picking RDP / SSH / SMB fills in the usual port (only while the port is still a default)
            protocolComboBox.SelectionChanged += (s, args) =>
            {
                if (buildingProtocols) return;
                var selected = (TunnelType)((ComboBoxItem)tunnelTypeComboBox.SelectedItem).Tag;
                if (selected != TunnelType.Client) return;

                string proto = (protocolComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                int dp;
                if (proto == null || !defaultClientPorts.TryGetValue(proto, out dp)) return;

                int cur;
                bool parsed = int.TryParse(portTextBox.Text.Trim(), out cur);
                if (!parsed || cur == 8080 || defaultClientPorts.Values.Contains(cur))
                {
                    portTextBox.Text = dp.ToString();
                }
            };

            // ---------------- Setup button handlers ----------------
            var cliService = new CloudflaredCliService(cloudflaredPath);
            cliService.OnOutput += line =>
            {
                appendSetupLog(line);
                LogHub.Sys("[CMD] " + line);

                Match um = Regex.Match(line ?? "", "https?://[^\\s\"']+");
                if (um.Success &&
                    um.Value.IndexOf("cloudflare", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    um.Value.IndexOf("api.trycloudflare.com", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    lastLoginUrl = um.Value;
                    Dispatcher.BeginInvoke(new Action(() => copyLoginUrlButton.Visibility = Visibility.Visible));
                }
            };

            copyLoginUrlButton.Click += (s, args) =>
            {
                if (string.IsNullOrEmpty(lastLoginUrl)) return;
                try
                {
                    Clipboard.SetText(lastLoginUrl);
                    appendSetupLog("\u2713 Login URL copied - paste it into any browser.");
                }
                catch (Exception ex)
                {
                    appendSetupLog("\u2717 Could not copy: " + ex.Message);
                }
            };

            loginButton.Click += async (s, args) =>
            {
                loginButton.IsEnabled = false;
                appendSetupLog("Opening Cloudflare login in your browser... complete the authorization there.");
                try
                {
                    var result = await cliService.LoginAsync();
                    appendSetupLog(result.Success ? "✓ Login completed (saved in this app's .cloudflared folder)." : "✗ Login did not complete successfully. Check the log above.");
                }
                catch (Exception ex)
                {
                    appendSetupLog($"✗ Login error: {ex.Message}");
                }
                finally
                {
                    loginButton.IsEnabled = true;
                }
            };

            createTunnelButton.Click += async (s, args) =>
            {
                string tName = tunnelNameTextBox.Text.Trim();
                if (string.IsNullOrEmpty(tName))
                {
                    MessageBox.Show("Please enter a Tunnel Name first.", "Validation Error",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (!InputValidator.IsSafeToken(tName))
                {
                    MessageBox.Show("The tunnel name may only contain letters, digits, space and . _ - : / @",
                        "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                createTunnelButton.IsEnabled = false;
                appendSetupLog($"Creating tunnel '{tName}'...");
                try
                {
                    var (success, tunnelId, credentialsPath, message) = await cliService.CreateTunnelAsync(tName);
                    if (success && !string.IsNullOrEmpty(tunnelId))
                    {
                        tunnelIdTextBox.Text = tunnelId;
                        credsTextBox.Text = credentialsPath;
                        appendSetupLog($"✓ Tunnel created. ID: {tunnelId}");
                    }
                    else
                    {
                        appendSetupLog("✗ Could not create/find the tunnel. Make sure you're logged in first.");
                    }
                }
                catch (Exception ex)
                {
                    appendSetupLog($"✗ Create tunnel error: {ex.Message}");
                }
                finally
                {
                    createTunnelButton.IsEnabled = true;
                }
            };

            routeDnsButton.Click += async (s, args) =>
            {
                string tName = tunnelNameTextBox.Text.Trim();
                string hName = hostnameTextBox.Text.Trim();

                if (string.IsNullOrEmpty(tName) || string.IsNullOrEmpty(hName))
                {
                    MessageBox.Show("Please enter both Tunnel Name and Public Hostname first.", "Validation Error",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                hName = TunnelCommandBuilder.CleanHost(hName);
                if (!InputValidator.IsSafeToken(tName) || !InputValidator.IsSafeToken(hName) || hName.Contains(" "))
                {
                    MessageBox.Show("Tunnel name / hostname may only contain letters, digits and . _ - : / @ (no spaces in the hostname).",
                        "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                routeDnsButton.IsEnabled = false;
                appendSetupLog($"Routing DNS: {hName} -> {tName}...");
                try
                {
                    var (success, message) = await cliService.RouteDnsAsync(tName, hName);
                    if (success)
                    {
                        appendSetupLog($"✓ DNS route created for {hName}.");
                    }
                    else if (CloudflaredCliService.IsDnsAlreadyExists(message))
                    {
                        appendSetupLog($"⚠ A DNS record for '{hName}' already exists in Cloudflare.");
                        MessageBox.Show(
                            "A DNS record for '" + hName + "' already exists in Cloudflare and does not point to this tunnel.\n\n" +
                            "Delete the old record in the Cloudflare dashboard if this tunnel should take over that hostname.",
                            "DNS record exists", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    else
                    {
                        appendSetupLog("✗ Failed to create DNS route. Check the log above.");
                    }
                }
                catch (Exception ex)
                {
                    appendSetupLog($"✗ Route DNS error: {ex.Message}");
                }
                finally
                {
                    routeDnsButton.IsEnabled = true;
                }
            };

            findTunnelButton.Click += async (s, args) =>
            {
                string tName = tunnelNameTextBox.Text.Trim();
                if (string.IsNullOrEmpty(tName))
                {
                    MessageBox.Show("Please enter the Tunnel Name first (the name you used when you created it).",
                        "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (!InputValidator.IsSafeToken(tName))
                {
                    MessageBox.Show("The tunnel name may only contain letters, digits, space and . _ - : / @",
                        "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                findTunnelButton.IsEnabled = false;
                appendSetupLog($"Looking up tunnel '{tName}'...");
                try
                {
                    var (success, tunnelId, message) = await cliService.FindTunnelIdAsync(tName);
                    if (success && !string.IsNullOrEmpty(tunnelId))
                    {
                        tunnelIdTextBox.Text = tunnelId;
                        appendSetupLog($"✓ Found tunnel. ID: {tunnelId}");

                        // Try to auto-fill the credentials file from the default location.
                        string guessedPath = Path.Combine(CloudflaredCliService.GetDefaultConfigDir(), $"{tunnelId}.json");
                        if (File.Exists(guessedPath))
                        {
                            credsTextBox.Text = guessedPath;
                            appendSetupLog($"✓ Found credentials file: {guessedPath}");
                        }
                        else
                        {
                            appendSetupLog("Credentials file not found at the default location - " +
                                "use 'Browse...' to point at it manually (it's the <TUNNEL-ID>.json file " +
                                "cloudflared created when the tunnel was made).");
                        }
                    }
                    else
                    {
                        appendSetupLog($"✗ No tunnel named '{tName}' was found. Make sure you're logged in " +
                            "(1️⃣ Cloudflare Login) and the name matches exactly. You can also just type the " +
                            "Tunnel ID in directly if you already know it.");
                    }
                }
                catch (Exception ex)
                {
                    appendSetupLog($"✗ Lookup error: {ex.Message}");
                }
                finally
                {
                    findTunnelButton.IsEnabled = true;
                }
            };

            listTunnelsButton.Click += async (s, args) =>
            {
                listTunnelsButton.IsEnabled = false;
                appendSetupLog("Running: cloudflared tunnel list");
                try
                {
                    var result = await cliService.ListTunnelsAsync();
                    if (!result.Success)
                    {
                        appendSetupLog("✗ 'tunnel list' failed. Make sure you did 1️⃣ Cloudflare Login first.");
                    }
                }
                catch (Exception ex)
                {
                    appendSetupLog($"✗ List error: {ex.Message}");
                }
                finally
                {
                    listTunnelsButton.IsEnabled = true;
                }
            };

            // ---------------- Save / Cancel ----------------
            StackPanel buttonPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 20, 0, 0)
            };

            Button saveButton = new Button
            {
                Content = isEdit ? "Save" : "Add",
                Width = 80,
                Height = 30,
                Background = new SolidColorBrush(Color.FromRgb(76, 175, 80)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Margin = new Thickness(5),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            Button cancelButton = new Button
            {
                Content = "Cancel",
                Width = 80,
                Height = 30,
                Background = new SolidColorBrush(Color.FromRgb(158, 158, 158)),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Margin = new Thickness(5),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            saveButton.Click += (s, args) =>
            {
                string name = nameTextBox.Text.Trim();
                string portText = portTextBox.Text.Trim();
                string protocol = ((ComboBoxItem)protocolComboBox.SelectedItem)?.Tag?.ToString() ?? "http";
                TunnelType selectedType = (TunnelType)((ComboBoxItem)tunnelTypeComboBox.SelectedItem).Tag;

                if (string.IsNullOrEmpty(name))
                {
                    MessageBox.Show("Please enter a profile name.", "Validation Error",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    nameTextBox.Focus();
                    return;
                }

                int port;
                if (!int.TryParse(portText, out port) || port < 1 || port > 65535)
                {
                    MessageBox.Show("Please enter a valid port number (1-65535).", "Validation Error",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    portTextBox.Focus();
                    portTextBox.SelectAll();
                    return;
                }

                if (profiles.Any(p => p.Port == port && (existingProfile == null || p.Id != existingProfile.Id)))
                {
                    MessageBox.Show(string.Format("Port {0} is already used by another profile.", port),
                        "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    portTextBox.Focus();
                    portTextBox.SelectAll();
                    return;
                }

                string firebaseUrl = "";
                string firebaseApiKey = "";
                string tunnelName = "";
                string hostname = "";
                string tunnelId = "";
                string credentialsPath = "";
                string configFilePath = "";
                string tokenId = "";
                string tokenSecret = "";

                if (selectedType == TunnelType.Random)
                {
                    firebaseUrl = firebaseUrlTextBox.Text.Trim();
                    firebaseApiKey = firebaseKeyTextBox.Text.Trim();

                    // Validate Firebase URL if provided
                    if (!string.IsNullOrEmpty(firebaseUrl))
                    {
                        if (!Uri.IsWellFormedUriString(firebaseUrl, UriKind.Absolute) ||
                            !firebaseUrl.StartsWith("https://"))
                        {
                            MessageBox.Show("Please enter a valid Firebase URL starting with https://",
                                "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                            firebaseUrlTextBox.Focus();
                            return;
                        }
                    }
                }
                else if (selectedType == TunnelType.Client)
                {
                    hostname = TunnelCommandBuilder.CleanHost(clientHostTextBox.Text);
                    tokenId = tokenIdTextBox.Text.Trim();
                    tokenSecret = tokenSecretBox.Password.Trim();

                    if (string.IsNullOrEmpty(hostname) || hostname.Contains(" ") || !InputValidator.IsSafeToken(hostname))
                    {
                        MessageBox.Show("Enter the tunnel's public hostname (e.g. pc.example.com).", "Validation Error",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                        clientHostTextBox.Focus();
                        return;
                    }

                    if (!InputValidator.IsSafeToken(tokenId) || !InputValidator.IsSafeToken(tokenSecret))
                    {
                        MessageBox.Show("Service token may only contain letters, digits and . _ - : / @",
                            "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    if (string.IsNullOrEmpty(tokenId) != string.IsNullOrEmpty(tokenSecret))
                    {
                        MessageBox.Show("Fill both the Service Token ID and Secret, or leave both empty.",
                            "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }
                else // Named
                {
                    tunnelName = tunnelNameTextBox.Text.Trim();
                    hostname = TunnelCommandBuilder.CleanHost(hostnameTextBox.Text);
                    tunnelId = tunnelIdTextBox.Text.Trim();
                    credentialsPath = credsTextBox.Text.Trim();

                    if (string.IsNullOrEmpty(tunnelName) && string.IsNullOrEmpty(tunnelId))
                    {
                        MessageBox.Show("Enter a Tunnel Name or a Tunnel ID.", "Validation Error",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                        tunnelNameTextBox.Focus();
                        return;
                    }

                    if (!InputValidator.IsSafeToken(tunnelName) || !InputValidator.IsSafeToken(hostname) ||
                        hostname.Contains(" ") || !InputValidator.IsSafeToken(tunnelId))
                    {
                        MessageBox.Show("Tunnel name / ID / hostname may only contain letters, digits and . _ - : /  @ (no spaces in the hostname).",
                            "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    if (!InputValidator.IsSafePath(credentialsPath))
                    {
                        MessageBox.Show("The credentials path contains characters that are not allowed (\" % & | < > ^).",
                            "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        credsTextBox.Focus();
                        return;
                    }

                    // Credentials left empty, but <TUNNEL-ID>.json is already in the app's .cloudflared folder: use it.
                    if (credentialsPath.Length == 0 && tunnelId.Length > 0)
                    {
                        string guess = Path.Combine(AppPaths.ConfigDir, tunnelId + ".json");
                        if (File.Exists(guess)) credentialsPath = guess;
                    }

                    if (string.IsNullOrEmpty(tunnelId) || string.IsNullOrEmpty(credentialsPath))
                    {
                        MessageBox.Show(
                            "Tunnel ID / Credentials File are missing.\n\n" +
                            "Click '1) Cloudflare Login' then '2) Create Tunnel' to have these filled in automatically, " +
                            "or enter them manually if you already created the tunnel from a terminal.",
                            "Setup Incomplete", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    if (!File.Exists(credentialsPath))
                    {
                        var proceed = MessageBox.Show(
                            $"The credentials file was not found at:\n{credentialsPath}\n\nSave anyway?",
                            "Credentials File Not Found", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                        if (proceed != MessageBoxResult.Yes) return;
                    }

                    // Keep everything inside the app: copy a credentials file picked from elsewhere
                    if (File.Exists(credentialsPath) && !AppPaths.IsInsideConfigDir(credentialsPath))
                    {
                        try
                        {
                            AppPaths.EnsureConfigDir();
                            string inside = Path.Combine(AppPaths.ConfigDir, Path.GetFileName(credentialsPath));
                            if (!File.Exists(inside)) File.Copy(credentialsPath, inside);
                            credentialsPath = inside;
                        }
                        catch { /* keep the original path if the copy fails */ }
                    }

                    // Generate / refresh the per-profile config.yml
                    string profileIdForConfig = isEdit ? existingProfile.Id : Guid.NewGuid().ToString();
                    try
                    {
                        configFilePath = CloudflaredCliService.WriteConfigFile(
                            profileIdForConfig, tunnelId, credentialsPath, hostname, protocol, port);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show($"Failed to write config.yml: {ex.Message}", "Error",
                            MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }

                    if (!isEdit)
                    {
                        // Stash the id we generated so the profile below uses the same one
                        pendingNewProfileId = profileIdForConfig;
                    }
                }

                if (isEdit)
                {
                    existingProfile.Name = name;
                    existingProfile.Port = port;
                    existingProfile.Protocol = protocol;
                    existingProfile.TunnelType = selectedType;
                    existingProfile.FirebaseUrl = firebaseUrl;
                    existingProfile.FirebaseApiKey = firebaseApiKey;
                    existingProfile.TunnelName = tunnelName;
                    existingProfile.Hostname = hostname;
                    existingProfile.TunnelId = tunnelId;
                    existingProfile.CredentialsFilePath = credentialsPath;
                    existingProfile.ServiceTokenId = tokenId;
                    existingProfile.ServiceTokenSecret = tokenSecret;
                    existingProfile.ConfigFilePath = selectedType == TunnelType.Named ? configFilePath : "";
                    existingProfile.LastModified = DateTime.Now;
                    RefreshProfileListItem(existingProfile);

                    if (profileControls.ContainsKey(existingProfile.Id))
                    {
                        profileControls[existingProfile.Id].UpdateProfile(existingProfile);
                    }
                }
                else
                {
                    TunnelProfile newProfile = new TunnelProfile
                    {
                        Name = name,
                        Port = port,
                        Protocol = protocol,
                        TunnelType = selectedType,
                        FirebaseUrl = firebaseUrl,
                        FirebaseApiKey = firebaseApiKey,
                        TunnelName = tunnelName,
                        Hostname = hostname,
                        TunnelId = tunnelId,
                        CredentialsFilePath = credentialsPath,
                        ConfigFilePath = configFilePath,
                        ServiceTokenId = tokenId,
                        ServiceTokenSecret = tokenSecret
                    };

                    if (selectedType == TunnelType.Named && !string.IsNullOrEmpty(pendingNewProfileId))
                    {
                        newProfile.Id = pendingNewProfileId;
                        pendingNewProfileId = null;
                    }

                    profiles.Add(newProfile);
                    AddProfileToList(newProfile);
                }

                SaveProfiles();
                UpdateProfileCount();
                LogHub.Sys(string.Format("[INFO] \u2713 {0} profile: {1} (port {2}, {3})", isEdit ? "Updated" : "Created", name, port, TypeLabel(selectedType)));
                dialog.Close();
            };

            cancelButton.Click += (s, args) => dialog.Close();

            buttonPanel.Children.Add(cancelButton);
            buttonPanel.Children.Add(saveButton);
            root.Children.Add(buttonPanel);

            scrollViewer.Content = root;
            dialog.Content = scrollViewer;
            dialog.Loaded += (s, e) => nameTextBox.Focus();
            dialog.ShowDialog();
        }

        // Used to keep the profile Id in sync with the config.yml filename
        // that gets written *before* the TunnelProfile object exists (for new profiles).
        private string pendingNewProfileId;

        private void AddProfileToList(TunnelProfile profile)
        {
            if (NoProfilesText.Visibility == Visibility.Visible)
            {
                NoProfilesText.Visibility = Visibility.Collapsed;
            }

            Border profileItem = CreateProfileListItem(profile);
            ProfileListPanel.Children.Add(profileItem);

            if (selectedProfile == null)
            {
                SelectProfile(profile);
            }
        }

        private Border CreateProfileListItem(TunnelProfile profile)
        {
            Border border = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(224, 224, 224)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 10),
                Padding = new Thickness(10),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = profile.Id
            };

            Grid grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Profile name with protocol + type badges
            StackPanel namePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 5)
            };

            TextBlock nameText = new TextBlock
            {
                Text = profile.Name,
                FontWeight = FontWeights.Bold,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };

            Border protocolBadge = new Border
            {
                Background = profile.Protocol.ToLower() == "https" ?
                    new SolidColorBrush(Color.FromRgb(76, 175, 80)) :
                    new SolidColorBrush(Color.FromRgb(96, 125, 139)),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            TextBlock protocolText = new TextBlock
            {
                Text = profile.Protocol.ToUpper(),
                FontSize = 9,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };

            protocolBadge.Child = protocolText;
            namePanel.Children.Add(nameText);
            namePanel.Children.Add(protocolBadge);

            Border typeBadge = new Border
            {
                Background = TypeBrush(profile.TunnelType),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(4, 1, 4, 1),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            typeBadge.Child = new TextBlock
            {
                Text = TypeLabel(profile.TunnelType),
                FontSize = 9,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };
            namePanel.Children.Add(typeBadge);

            Grid.SetRow(namePanel, 0);
            grid.Children.Add(namePanel);

            TextBlock portText = new TextBlock
            {
                Text = string.Format("Port: {0}", profile.Port),
                FontSize = 11,
                Foreground = Brushes.Gray
            };
            Grid.SetRow(portText, 1);
            grid.Children.Add(portText);

            // Named / Client tunnel: show the hostname
            if ((profile.TunnelType == TunnelType.Named || profile.TunnelType == TunnelType.Client) && !string.IsNullOrWhiteSpace(profile.Hostname))
            {
                TextBlock hostnameText = new TextBlock
                {
                    Text = profile.Hostname,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromRgb(156, 39, 176)),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 2, 0, 2)
                };
                Grid.SetRow(hostnameText, 2);
                grid.Children.Add(hostnameText);
            }

            // Firebase indicator (Random tunnels only)
            if (profile.HasFirebaseConfig())
            {
                TextBlock firebaseText = new TextBlock
                {
                    Text = "🔥 Firebase",
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 87, 34)),
                    Margin = new Thickness(0, 2, 0, 2)
                };
                Grid.SetRow(firebaseText, 2);
                grid.Children.Add(firebaseText);
            }

            Border statusBorder = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(244, 67, 54)),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 2, 5, 2),
                Margin = new Thickness(0, 5, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Tag = "StatusBorder"
            };

            TextBlock statusText = new TextBlock
            {
                Text = "Stopped",
                FontSize = 10,
                Foreground = Brushes.White,
                Tag = "StatusText"
            };

            statusBorder.Child = statusText;
            Grid.SetRow(statusBorder, 4);
            grid.Children.Add(statusBorder);

            border.Child = grid;

            border.MouseLeftButtonUp += (s, e) =>
            {
                SelectProfile(profile);
            };

            return border;
        }

        private void RefreshProfileListItem(TunnelProfile profile)
        {
            foreach (Border item in ProfileListPanel.Children.OfType<Border>())
            {
                if (item.Tag.ToString() == profile.Id)
                {
                    // Recreate the item to update badges
                    int index = ProfileListPanel.Children.IndexOf(item);
                    ProfileListPanel.Children.Remove(item);

                    Border newItem = CreateProfileListItem(profile);
                    ProfileListPanel.Children.Insert(index, newItem);

                    // Maintain selection
                    if (selectedProfile?.Id == profile.Id)
                    {
                        SelectProfile(profile);
                    }
                    break;
                }
            }
        }

        private void SelectProfile(TunnelProfile profile)
        {
            selectedProfile = profile;

            foreach (Border item in ProfileListPanel.Children.OfType<Border>())
            {
                if (item.Tag.ToString() == profile.Id)
                {
                    item.Background = new SolidColorBrush(Color.FromRgb(227, 242, 253));
                    item.BorderBrush = new SolidColorBrush(Color.FromRgb(33, 150, 243));
                    item.BorderThickness = new Thickness(2);
                }
                else
                {
                    item.Background = Brushes.White;
                    item.BorderBrush = new SolidColorBrush(Color.FromRgb(224, 224, 224));
                    item.BorderThickness = new Thickness(1);
                }
            }

            ShowProfileControl(profile);

            if (ConsoleSelectedOnlyCheck != null && ConsoleSelectedOnlyCheck.IsChecked == true) RebuildConsole();
        }

        private TunnelProfileControl GetOrCreateControl(TunnelProfile profile)
        {
            TunnelProfileControl control;
            if (!profileControls.TryGetValue(profile.Id, out control))
            {
                control = new TunnelProfileControl(profile, cloudflaredPath);
                control.OnStatusChanged += Control_OnStatusChanged;
                control.OnEditRequested += Control_OnEditRequested;
                control.OnDeleteRequested += Control_OnDeleteRequested;
                profileControls[profile.Id] = control;
            }
            return control;
        }

        private void ShowProfileControl(TunnelProfile profile)
        {
            NoSelectionText.Visibility = Visibility.Collapsed;
            ProfileDetailsPanel.Children.Clear();

            ProfileDetailsPanel.Children.Add(GetOrCreateControl(profile));
        }

        private void Control_OnStatusChanged(TunnelProfile profile, bool isRunning, string status)
        {
            SaveRunningState();
            UpdateSummary();

            foreach (Border item in ProfileListPanel.Children.OfType<Border>())
            {
                if (item.Tag.ToString() == profile.Id)
                {
                    Grid grid = item.Child as Grid;
                    if (grid != null)
                    {
                        Border statusBorder = grid.Children.OfType<Border>().FirstOrDefault(b => b.Tag?.ToString() == "StatusBorder");
                        TextBlock statusText = statusBorder?.Child as TextBlock;

                        if (statusBorder != null && statusText != null)
                        {
                            statusText.Text = status;
                            if (isRunning)
                            {
                                statusBorder.Background = new SolidColorBrush(Color.FromRgb(76, 175, 80));
                            }
                            else
                            {
                                statusBorder.Background = new SolidColorBrush(Color.FromRgb(244, 67, 54));
                            }
                        }
                    }
                    break;
                }
            }
        }

        private void Control_OnEditRequested(TunnelProfile profile)
        {
            if (profile.IsRunning)
            {
                MessageBox.Show("Please stop the tunnel before editing.", "Cannot Edit", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ShowAddEditProfileDialog(profile);
        }

        private void Control_OnDeleteRequested(TunnelProfile profile)
        {
            if (profile.IsRunning)
            {
                MessageBox.Show("Please stop the tunnel before deleting.", "Cannot Delete", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            MessageBoxResult result = MessageBox.Show(
                string.Format("Are you sure you want to delete the profile '{0}'?", profile.Name),
                "Confirm Delete",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                // Android parity: also remove the tunnel's record from Firebase.
                if (profile.HasFirebaseConfig())
                {
                    var fb = new FirebaseService(profile.FirebaseUrl, profile.FirebaseApiKey);
                    fb.DeleteDataAsync("tunnels/" + profile.Id).ContinueWith(t => fb.Dispose());
                }

                profiles.Remove(profile);
                profileControls.Remove(profile.Id);
                LogHub.Sys("[INFO] Deleted profile: " + profile.Name);

                Border itemToRemove = null;
                foreach (Border item in ProfileListPanel.Children.OfType<Border>())
                {
                    if (item.Tag.ToString() == profile.Id)
                    {
                        itemToRemove = item;
                        break;
                    }
                }

                if (itemToRemove != null)
                {
                    ProfileListPanel.Children.Remove(itemToRemove);
                }

                // Clean up the generated config.yml for named tunnels
                if (profile.TunnelType == TunnelType.Named && !string.IsNullOrWhiteSpace(profile.ConfigFilePath))
                {
                    try
                    {
                        if (File.Exists(profile.ConfigFilePath))
                            File.Delete(profile.ConfigFilePath);
                    }
                    catch { /* non-critical cleanup */ }
                }

                ProfileDetailsPanel.Children.Clear();
                NoSelectionText.Visibility = Visibility.Visible;
                selectedProfile = null;

                if (profiles.Count == 0)
                {
                    NoProfilesText.Visibility = Visibility.Visible;
                }

                SaveProfiles();
                UpdateProfileCount();
            }
        }

        private void UpdateProfileCount()
        {
            ProfileCountText.Text = string.Format("({0} profile{1})", profiles.Count, profiles.Count != 1 ? "s" : "");
            UpdateSummary();
        }

        // ==================================================================
        //  Closing / system tray (Android: foreground-service notification + "Stop All")
        // ==================================================================
        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            int running = profiles.Count(p => p.IsRunning);
            if (!exitRequested && running > 0)
            {
                var ask = MessageBox.Show(
                    string.Format("{0} tunnel(s) are still running.\n\n" +
                                  "Yes  = stop them and exit\n" +
                                  "No   = keep them running in the system tray\n" +
                                  "Cancel = back to the app", running),
                    "Tunnels running", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

                if (ask == MessageBoxResult.Cancel) { e.Cancel = true; return; }
                if (ask == MessageBoxResult.No)
                {
                    e.Cancel = true;
                    if (trayIcon != null) HideToTray();   // no tray icon = cannot hide safely, so just stay open
                    return;
                }
            }

            // Real exit: stop everything and remember nothing as running.
            LogHub.LineAdded -= Hub_LineAdded;
            LogHub.Cleared -= Hub_Cleared;

            foreach (var control in profileControls.Values)
            {
                if (control.Profile.IsRunning) control.KillNow();
            }

            SaveRunningState();
            SaveProfiles();

            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
        }

        private void InitTray()
        {
            try
            {
                trayIcon = new System.Windows.Forms.NotifyIcon();
                try
                {
                    trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location);
                }
                catch
                {
                    trayIcon.Icon = System.Drawing.SystemIcons.Application;
                }
                trayIcon.Text = "Cloudflared Tunnel Manager";
                trayIcon.Visible = false;

                var menu = new System.Windows.Forms.ContextMenuStrip();
                menu.Items.Add("Open", null, (s, e) => ShowFromTray());
                menu.Items.Add("Stop all tunnels", null, (s, e) =>
                    Dispatcher.BeginInvoke(new Action(() => { var ignored = StopAllTunnelsAsync(); })));
                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("Exit", null, (s, e) =>
                    Dispatcher.BeginInvoke(new Action(() => { exitRequested = true; Close(); })));
                trayIcon.ContextMenuStrip = menu;
                trayIcon.DoubleClick += (s, e) => ShowFromTray();
            }
            catch
            {
                trayIcon = null;   // the app works without a tray icon
            }
        }

        private void HideToTray()
        {
            hiddenToTray = true;
            Hide();
            UpdateTray();
            try
            {
                trayIcon.ShowBalloonTip(3000, "Cloudflared Tunnel Manager",
                    "Tunnels keep running in the system tray. Double-click the icon to open.",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch { }
        }

        private void ShowFromTray()
        {
            hiddenToTray = false;
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            UpdateTray();
        }

        private void UpdateTray()
        {
            if (trayIcon == null) return;

            int running = profiles.Count(p => p.IsRunning);
            trayIcon.Visible = running > 0 || hiddenToTray;

            string text = running > 0
                ? string.Format("Cloudflared: {0} of {1} LIVE", running, profiles.Count)
                : "Cloudflared Tunnel Manager";
            trayIcon.Text = text.Length > 60 ? text.Substring(0, 60) : text;
        }

        // ==================================================================
        //  Header: live summary / Stop All / About
        // ==================================================================
        private void UpdateSummary()
        {
            int running = profiles.Count(p => p.IsRunning);
            int total = profiles.Count;

            if (running > 0)
            {
                LiveSummaryText.Text = string.Format("{0} of {1} LIVE", running, total);
                LiveSummaryText.Foreground = new SolidColorBrush(Color.FromRgb(46, 125, 50));
            }
            else if (total > 0)
            {
                LiveSummaryText.Text = string.Format("{0} TUNNEL{1} \u00B7 IDLE", total, total > 1 ? "S" : "");
                LiveSummaryText.Foreground = Brushes.Gray;
            }
            else
            {
                LiveSummaryText.Text = "NO TUNNELS";
                LiveSummaryText.Foreground = Brushes.Gray;
            }

            UpdateTray();
        }

        private void StopAllButton_Click(object sender, RoutedEventArgs e)
        {
            int running = profiles.Count(p => p.IsRunning);
            if (running == 0)
            {
                MessageBox.Show("No running tunnels.", "Stop all", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (MessageBox.Show(string.Format("Stop {0} running tunnel(s)?", running), "Stop all tunnels",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

            var ignored = StopAllTunnelsAsync();
        }

        private async Task StopAllTunnelsAsync()
        {
            var running = profileControls.Values.Where(c => c.Profile.IsRunning).ToList();
            if (running.Count == 0) return;

            LogHub.Sys(string.Format("[INFO] Stopping {0} tunnel(s)...", running.Count));
            await Task.WhenAll(running.Select(c => c.StopTunnelAsync()));
            LogHub.Sys("[SUCCESS] All tunnels stopped");
            UpdateSummary();
        }

        private async void AboutButton_Click(object sender, RoutedEventArgs e)
        {
            string cf = await CloudflaredBinaryService.GetVersionAsync(cloudflaredPath);
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;

            MessageBox.Show(
                string.Format(
                    "Cloudflared Tunnel Manager v{0}\n\n" +
                    "cloudflared: {1}\n" +
                    "Tunnels: {2}/{3} live\n" +
                    "Data folder: {4}\n\n" +
                    "Developer: Abdullah Al Mamun\nDhaka, Bangladesh\nmamun995599@gmail.com\n+8801945120109\n\n" +
                    "WPF (.NET Framework 4.7.2) + Firebase REST",
                    ver.ToString(3),
                    cf ?? "not installed",
                    profiles.Count(p => p.IsRunning), profiles.Count,
                    AppPaths.BaseDir),
                "About", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // ==================================================================
        //  Running state (re-attach to cloudflared.exe left over from a crash)
        // ==================================================================
        private void SaveRunningState()
        {
            var list = new List<RunningEntry>();
            foreach (var p in profiles)
            {
                if (!p.IsRunning || p.Process == null) continue;
                try
                {
                    if (p.Process.HasExited) continue;
                    list.Add(new RunningEntry { ProfileId = p.Id, Pid = p.Process.Id, Url = p.TunnelUrl });
                }
                catch { /* process object already disposed */ }
            }
            RunningStateService.Save(list);
        }

        private void RecoverRunningTunnels()
        {
            try
            {
                foreach (var entry in RunningStateService.Load())
                {
                    var profile = profiles.FirstOrDefault(p => p.Id == entry.ProfileId);
                    if (profile == null || profile.IsRunning) continue;

                    Process proc = RunningStateService.TryGetCloudflaredProcess(entry.Pid);
                    if (proc == null) continue;

                    GetOrCreateControl(profile).AttachRecovered(proc, entry.Url);
                    LogHub.Sys(string.Format("[SUCCESS] Recovered running tunnel '{0}' (PID {1})", profile.Name, entry.Pid));
                }
            }
            catch (Exception ex)
            {
                LogHub.Sys("[WARN] Could not recover running tunnels: " + ex.Message);
            }

            SaveRunningState();
            UpdateSummary();
        }

        // ==================================================================
        //  Shared console (all tunnels + system messages; colours like the Android console)
        // ==================================================================
        private static SolidColorBrush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static readonly SolidColorBrush BrInfo = Frozen(0xD5, 0xDB, 0xEB);
        private static readonly SolidColorBrush BrError = Frozen(0xF8, 0x71, 0x71);
        private static readonly SolidColorBrush BrWarn = Frozen(0xFB, 0xBF, 0x24);
        private static readonly SolidColorBrush BrOk = Frozen(0x34, 0xD3, 0x99);
        private static readonly SolidColorBrush BrDebug = Frozen(0x7D, 0xD3, 0xFC);
        private static readonly SolidColorBrush BrDim = Frozen(0x6B, 0x77, 0x94);

        private static SolidColorBrush BrushFor(LogKind kind)
        {
            switch (kind)
            {
                case LogKind.Error: return BrError;
                case LogKind.Warn: return BrWarn;
                case LogKind.Success: return BrOk;
                case LogKind.Debug: return BrDebug;
                default: return BrInfo;
            }
        }

        private bool ConsoleAccepts(LogLine line)
        {
            if (ConsoleSelectedOnlyCheck == null || ConsoleSelectedOnlyCheck.IsChecked != true) return true;
            if (selectedProfile == null) return true;
            return line.ProfileId == null || line.ProfileId == selectedProfile.Id;
        }

        private void Hub_LineAdded(LogLine line)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ConsoleAccepts(line)) AppendConsoleLine(line, true);
            }));
        }

        private void Hub_Cleared()
        {
            Dispatcher.BeginInvoke(new Action(RebuildConsole));
        }

        private void AppendConsoleLine(LogLine l, bool scroll)
        {
            var paragraph = new System.Windows.Documents.Paragraph();
            paragraph.Inlines.Add(new System.Windows.Documents.Run(l.Time.ToString("HH:mm:ss") + " ") { Foreground = BrDim });
            if (!string.IsNullOrEmpty(l.Source))
            {
                paragraph.Inlines.Add(new System.Windows.Documents.Run("[" + l.Source + "] ") { Foreground = BrDim });
            }
            paragraph.Inlines.Add(new System.Windows.Documents.Run(l.Text) { Foreground = BrushFor(l.Kind) });
            ConsoleBox.Document.Blocks.Add(paragraph);

            while (ConsoleBox.Document.Blocks.Count > LogHub.MaxLines)
            {
                ConsoleBox.Document.Blocks.Remove(ConsoleBox.Document.Blocks.FirstBlock);
            }

            if (scroll && consoleAutoScroll) ConsoleBox.ScrollToEnd();
        }

        private void RebuildConsole()
        {
            if (ConsoleBox == null) return;

            ConsoleBox.Document.Blocks.Clear();
            foreach (var l in LogHub.Snapshot())
            {
                if (ConsoleAccepts(l)) AppendConsoleLine(l, false);
            }
            if (consoleAutoScroll) ConsoleBox.ScrollToEnd();
        }

        private string GetConsoleText()
        {
            return LogHub.Format(LogHub.Snapshot().Where(l => ConsoleAccepts(l)));
        }

        private void ConsoleAutoScroll_Click(object sender, RoutedEventArgs e)
        {
            consoleAutoScroll = ConsoleAutoScrollCheck.IsChecked == true;
            if (consoleAutoScroll) ConsoleBox.ScrollToEnd();
        }

        private void ConsoleFilter_Click(object sender, RoutedEventArgs e)
        {
            RebuildConsole();
        }

        private void ConsoleCopy_Click(object sender, RoutedEventArgs e)
        {
            string text = GetConsoleText();
            if (string.IsNullOrWhiteSpace(text))
            {
                MessageBox.Show("No logs to copy.", "Console", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try { Clipboard.SetText(text); }
            catch (Exception ex)
            {
                MessageBox.Show("Could not copy: " + ex.Message, "Console", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ConsoleSave_Click(object sender, RoutedEventArgs e)
        {
            string text = GetConsoleText();
            if (string.IsNullOrWhiteSpace(text))
            {
                MessageBox.Show("No logs to save.", "Console", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save console log",
                Filter = "Text file (*.txt)|*.txt",
                FileName = "cloudflared-log-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt"
            };
            if (dlg.ShowDialog() != true) return;

            try
            {
                File.WriteAllText(dlg.FileName, text, new System.Text.UTF8Encoding(false));
                LogHub.Sys("[SUCCESS] Log saved: " + dlg.FileName);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not save the log: " + ex.Message, "Console", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ConsoleClear_Click(object sender, RoutedEventArgs e)
        {
            LogHub.Clear();
        }
    }
}
