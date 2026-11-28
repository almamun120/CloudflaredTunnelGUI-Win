# Cloudflare GUI Tunnel

## v1.2 - remaining Android features

- **Shared console** (bottom of the window): all tunnels + system messages, colour-coded (error / warn / success / debug),
  last 1000 lines, *Selected profile only* filter, auto-scroll, **Copy / Save...** (= Android "Share logs"), Clear.
- **Header**: live summary (`2 of 5 LIVE`), **Stop All**, **About**, cloudflared version + size + arch.
- **System tray** (Android's foreground notification): closing the window while tunnels run asks *stop & exit / keep running in tray / cancel*.
  Tray menu: Open, Stop all tunnels, Exit.
- **Running-state recovery**: `running_state.json` remembers PIDs; after a crash the app re-attaches to a still-running cloudflared.exe.
- **Non-blocking Stop**, **network check** before start, **update cloudflared** now offers to stop running tunnels itself.
- **Firebase**: API key URL-encoded, record deleted when a profile is deleted, `stopped`/`failed` status on unexpected exit.
- **Named setup**: tunnel *name or ID* is enough, credentials auto-picked from `.cloudflared\<ID>.json`, **List Tunnels** button,
  *Copy login URL* button, DNS error 1003 ("record already exists") explained instead of reported as success,
  name/hostname validated before Create / Route DNS / Find.
- **Restore accepts Android backups** (`tunnels.json` + `cloudflared/` folder) - move your phone tunnels to the PC.
- Fixes: `api.trycloudflare.com` was mistaken for the tunnel URL; duplicate URL lines pushed duplicate Firebase history.

> Not compiled in the authoring environment - build with the GitHub Actions workflow (or Visual Studio) and test once.

---


A WPF (.NET Framework 4.7.2) manager for `cloudflared` tunnels with multiple profiles.

## v1.1 - matches the Android app

### Everything stays inside the app (portable)

```
<app folder>\
  CloudflaredTunnelGUI.exe
  cloudflared.exe          <- the binary, installed / updated from inside the app
  .cloudflared\            <- cert.pem, <TUNNEL-ID>.json credentials, generated config_<id>.yml
  tunnel_profiles.json     <- your profiles
```

- cloudflared is started with its home set to the app folder, so `login`, `create`, `route dns`,
  `list` and `run` all read/write **`<app>\.cloudflared`** - nothing is written to `%USERPROFILE%\.cloudflared`.
- If `cloudflared.exe` is missing the app offers to download the latest official build.
  The **⬇ cloudflared** button shows the installed version and updates it (stop all tunnels first).
- First start: if an old `%USERPROFILE%\.cloudflared` with a login/credentials exists, the app offers to
  **copy** it in (originals untouched). Existing Named profiles are re-pointed to the copied files and their
  `config_<id>.yml` is regenerated automatically.
- If the app folder is not writable (e.g. `C:\Program Files`) it uses `%LOCALAPPDATA%\CloudflaredTunnelGUI` instead.
- **📂 Data folder** opens that folder.

### Tunnel types

| Type | What it runs | Protocols |
|---|---|---|
| **Random** (quick) | `cloudflared tunnel --no-autoupdate --url <proto>://localhost:<port>` | http, https |
| **Named** | `cloudflared tunnel --no-autoupdate --config <config>.yml run "<name>"` (ingress `config.yml` written by the app) | http, https, tcp, ssh, rdp, smb |
| **Client** (new) | `cloudflared access tcp --hostname <host> --url 127.0.0.1:<port>` | tcp, rdp, ssh, smb |

- **Named + rdp/smb/tcp/ssh**: the app writes `service: rdp://localhost:3389` (etc.) into the profile's ingress.
  An empty hostname creates a single catch-all rule. https origins get `noTLSVerify: true`.
- **Client**: use it on the *other* PC to reach a remote Named tunnel. Connect your RDP / SMB / SSH / any TCP
  app to `127.0.0.1:<port>`. Choosing RDP / SSH / SMB fills in the usual port (3389 / 22 / 445); every protocol is
  forwarded as raw TCP. Optional **Service Token ID/Secret** for hostnames protected by Cloudflare Access
  (leave empty to use the browser login, which works on a PC).
- **UDP is not supported** by cloudflared tunnels (only TCP-based protocols). RDP falls back to TCP by itself.
- FTP: only via `tcp` (port 21) and usually fails because of passive data ports - use SFTP/SMB.
- Firebase status is for Random tunnels only (same as Android).

### Backup / Restore

- **💾 Backup** writes a zip with all profiles (`tunnels.json`) and the app's `.cloudflared` folder
  (cert + tunnel credentials). You choose whether Firebase API keys and Client service-token secrets are included.
  Keep the zip private - it contains your Cloudflare login certificate and tunnel credentials.
- **📥 Restore** merges a backup: new profiles are added, same-Id profiles are updated, invalid ones are skipped.
  Paths with `../` (Zip-Slip) are ignored, entry count and total size are limited (zip-bomb protection),
  and Named profiles get their credentials path / `config_<id>.yml` rebuilt for this machine.

### Safety

Tunnel name / ID / hostname / token fields accept only letters, digits, space and `. _ - : / @`
(credential paths must not contain `" % & | < > ^`), so nothing can break out of the command line.
The Service Token Secret is stored in `tunnel_profiles.json` (git-ignored) and is shown masked in the log.
cloudflared is run with `--no-autoupdate`, so the exe only changes when you press **⬇ cloudflared**.

> This version was written without a Windows build environment - build it with the GitHub Actions workflow
> (or Visual Studio) and test once.

---

## Earlier notes (still valid)

## What's new: Tunnel Type = Named Tunnel | Random Tunnel

Every profile now has a **Tunnel Type**:

- **Random Tunnel** — the original "quick tunnel" behavior. Runs
  `cloudflared tunnel --url <protocol>://localhost:<port>` and gets a random
  `*.trycloudflare.com` URL each time it starts. Optional Firebase real-time
  status integration is still available for this type only.

- **Named Tunnel** — a persistent tunnel bound to your own domain
  (e.g. `app.yourdomain.com`), the same flow you'd normally do by hand:

  ```
  cloudflared tunnel login
  cloudflared tunnel create mytunnel
  cloudflared tunnel route dns mytunnel app.yourdomain.com
  cloudflared tunnel --config config.yml run mytunnel
  ```

  The app now does all of this for you from the Add/Edit Profile dialog.
  Named tunnels don't use Firebase — the hostname is fixed and known ahead
  of time, so there's nothing dynamic to broadcast.

### Setting up a Named Tunnel from the GUI

1. Click **➕ Add New Profile**.
2. Set **Tunnel Type** to `Named Tunnel (your own domain)`.
3. Fill in the local **Port** / **Protocol** as usual (this is your local app).
4. Enter a **Tunnel Name** (a friendly name, e.g. `mytunnel`).
5. Enter the **Public Hostname** (e.g. `app.yourdomain.com` — must be a
   domain/subdomain already added to your Cloudflare account).
6. Click **1️⃣ Cloudflare Login** — a browser window opens; pick your domain
   (e.g. `mamun995599.dpdns.org`) and authorize.
7. Click **2️⃣ Create Tunnel** — creates the tunnel and fills in the
   **Tunnel ID** and **Credentials File** fields automatically.
8. Click **3️⃣ Route DNS** — creates the DNS record pointing your hostname
   at the tunnel.
9. Click **Save** — a `config.yml` is generated automatically for this
   profile (stored as `%USERPROFILE%\.cloudflared\config_<profileId>.yml`,
   so multiple named-tunnel profiles never clash).
10. Click **▶️ Start Tunnel**. Once cloudflared registers its edge
    connections, the profile shows the public URL: `https://app.yourdomain.com`.

### Using an existing tunnel (already created from a terminal)

**Tunnel ID** and **Credentials File** are regular editable text boxes —
you can type or paste into them directly. To fill them in:

1. Set **Tunnel Type** to `Named Tunnel`, enter the **Tunnel Name** and
   **Public Hostname** you already used.
2. Click **🔎 Find Existing Tunnel ID** — runs `cloudflared tunnel list`,
   matches by name, and fills in the Tunnel ID. It also auto-fills the
   Credentials File if it finds `<TUNNEL-ID>.json` in the default
   `%USERPROFILE%\.cloudflared\` folder.
3. If the credentials file isn't in the default folder, click
   **📁 Browse...** next to that field and pick the `.json` file yourself.
4. Or skip all of that and just type the Tunnel ID / Credentials File path
   in manually if you already know them (e.g. from `tunnel list` output or
   your own notes).
5. Click **Save** — the app writes its own `config.yml` for this profile
   from what you entered.

Note: "Find Existing Tunnel ID" requires you to already be logged in
(run **1️⃣ Cloudflare Login** once first if `tunnel list` comes back empty).

### Random Tunnel (unchanged)

Set **Tunnel Type** to `Random Tunnel`, fill in Port/Protocol, optionally
configure Firebase, and click **▶️ Start Tunnel** — behaves exactly as
before, with a fresh `*.trycloudflare.com` URL every run.

## Requirements

- `cloudflared.exe` in the application folder - the app can download it for you
- .NET Framework 4.7.2
- A Cloudflare account with a domain added (for Named Tunnels only)

## Project layout

```
CloudflaredTunnelGUI.csproj
App.xaml / App.xaml.cs
MainWindow.xaml / MainWindow.xaml.cs        - profile list + Add/Edit dialog (incl. Named Tunnel wizard)
Controls/TunnelProfileControl.xaml(.cs)     - per-profile card: start/stop, log, URL, QR code
Models/TunnelProfile.cs                     - profile model incl. TunnelType enum
Services/FirebaseService.cs                 - Firebase Realtime Database client (Random tunnels)
Services/CloudflaredCliService.cs           - login / create / route dns / config.yml generation
Services/AppPaths.cs                        - NEW: portable paths, cloudflared home override, input validation
Services/TunnelCommandBuilder.cs            - NEW: command line per tunnel type (random / named / client)
Services/CloudflaredBinaryService.cs        - NEW: download / update / version of cloudflared.exe
Services/BackupService.cs                   - NEW: backup / restore zip + legacy .cloudflared import
Windows/QRCodeWindow.xaml(.cs)              - QR code display/export
```
