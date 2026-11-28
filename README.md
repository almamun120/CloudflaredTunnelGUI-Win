# CloudflaredTunnelGUI

WPF (.NET Framework 4.7.2) manager for `cloudflared` tunnels with multiple profiles (Random/quick, Named and **Client** tunnels, all protocols, QR codes, optional Firebase status, Backup/Restore). Feature-matched with the Android app. Details: `CloudflaredTunnelGUI/README.md`.

| Path | What |
|---|---|
| `CloudflaredTunnelGUI.slnx`, `CloudflaredTunnelGUI/` | App source |
| `android/cloudflare.apk` | Companion Android app |
| `tunnel_profiles.example.json` | Sample profile file (your real `tunnel_profiles.json` is git-ignored) |

`cloudflared.exe` is not stored in git; CI downloads the latest official build into the release zip. The app also downloads/updates it itself (top-bar **⬇ cloudflared** button, or the prompt on first start) and keeps it, the `.cloudflared` folder and `tunnel_profiles.json` **inside its own folder** (portable).

## CI / Release
`.github/workflows/build.yml` builds Release with MSBuild on Windows, bundles cloudflared, and on a tag like `v1.0.0` publishes a GitHub Release (zip + APK).
