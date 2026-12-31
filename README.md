# NostromoInfoPanel

A status panel for a 3840x1100 display, styled after the ship's computers in *Alien*.
It focuses on PC sensors, with a status log and a read-only list of who is in up to three Discord voice channels.

![The panel running on simulated data: the GPU temperature climbs into caution, then returns to nominal](assets/panel.gif)

## Run

Needs Windows, the .NET 10 SDK and the WebView2 runtime (included with Windows 11).

```
dotnet run --project host
```

The panel opens full screen on the first display wider than 3:1, or in a window if there isn't one.
Add `-- --sensors` to print every available reading instead.

### Install

To install or update the panel and its sensor service, close the panel and run this from a normal PowerShell window.
Windows asks for approval.

```
powershell -ExecutionPolicy Bypass -File install.ps1
```

Then start `C:\Program Files\NostromoInfoPanel\Panel\NostromoInfoPanel.exe`. It runs without admin rights.
Add `-Uninstall` to remove both. Your settings are kept.

### Controls

Tap the panel to open its control bar: a brightness slider, **Blank**, settings, and close.
The slider remembers its level. When blank, tap anywhere to wake the panel.
Brightness changes the display's backlight if it allows that (DDC/CI), and otherwise darkens the picture.
Taps don't take focus from other windows, so a full-screen game keeps running.

The panel dims by itself while a game or video is full screen on another monitor. Set how far, or turn it off, in Settings.

### CPU temperature and power

These need an AMD Ryzen CPU, the [PawnIO](https://pawnio.eu) driver and admin rights. So the panel can run without admin,
a small Windows service reads them. It sends two numbers through a one-way pipe and accepts no input.

`install.ps1` always installs the service along with the panel. Everything else on the panel works without it, so if you have
another CPU or don't want the service, skip the installer and build only the panel into a folder of your choice:

```
dotnet publish host -c Release -o <folder>
```

Use PawnIO 2.1.0 or later: some anti-cheat software has blocked older versions.

#### What the service can do

It has to run as LocalSystem, the most powerful Windows account, because PawnIO only accepts that or an administrator.
So read `sensor-service/` before you install it. The installer limits what the service can do with that account:

- It loses the account's special privileges, except a basic one that every program has (`SeChangeNotifyPrivilege`).
- It is write-restricted: Windows only lets it change what is open to everyone or to this service by name, which leaves out
  system files and settings. It can still read most files on the PC.

What it does:

- **Reads** the CPU's temperature and its energy counter, once a second, only while the panel is connected.
- **Uses** PawnIO, a signed driver that runs signed modules. The one module loaded here can also write some CPU
  registers. The service opens PawnIO for reading only and has no code that calls that part.
- **Sends** two whole numbers over a local pipe. It doesn't read anything from the pipe or use the network.
  Any program run by someone signed in to the PC can read the numbers. They are rounded because precise power
  readings can reveal what other programs are doing.
- **Installs** to `C:\Program Files\NostromoInfoPanel`, where programs without admin rights can't change it.
  The installer refuses a build that was changed while Windows was asking for approval. It can't protect you from
  malware that changes the source code or the build before that.

Both programs are built from source on your PC. No ready-made downloads are published, so be wary of any you find.
PawnIO is installed separately, and removing the service leaves it in place.

### Discord voice channels

The panel can show who is in up to three voice channels. It reads them from the Discord app running on the same PC
and never changes anything in Discord. The permission Discord grants (`rpc`) is broader than that: it allows controlling
the Discord app, and there is no documented narrower one that covers what the panel reads.
Discord only allows this for an app's owner and invited testers, so create your own:

1. Create an app in the [Discord developer portal](https://discord.com/developers/applications).
2. On its **OAuth2** page, turn on **Public Client** and add `http://localhost` under **Redirects**.
3. Tap the panel, choose **Settings**, enter the client ID and choose **Connect**. Approve the app in Discord.
4. Pick a server, tick up to three voice channels, and save.

No client secret is needed. Settings are kept in `%USERPROFILE%\.nostromo-info-panel`, with the sign-in encrypted for your
Windows account.

To remove Discord, clear the client ID in Settings and save. This deletes the stored sign-in and asks Discord to revoke it,
so it stops working everywhere. Switching to another client ID does the same for the old app. If Discord can't be reached,
the sign-in is still deleted from this PC and the panel's log says it wasn't revoked. In that case, remove the app in Discord
under **User Settings > Authorized Apps**.

## Layout

- `host/`: Windows app that reads sensors and shows the page in WebView2.
- `sensor-service/`: the CPU temperature and power service.
- `install.ps1`: builds and installs both programs.
- `shared/`: the message format the two programs share.
- `ui/`: the panel itself. Open `ui/index.html` in a browser to see it with simulated data.
- `assets/`: logo and app icon, with the script that renders them.

## Security

Please report security problems privately, through **Report a vulnerability** on the repository's Security tab.

## Licence

[MIT](LICENSE). It comes with no warranty, so installing the service and using PawnIO are at your own risk.

The build downloads libraries from NuGet that have their own licences, including
[LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) (MPL-2.0) and Microsoft's WebView2 SDK.
If you share a built copy, include their licences.

This is an unofficial fan project, not connected with or endorsed by the makers of *Alien*, Discord or AMD.
