# Warlords launcher

Warlords.exe is a small Windows app. It installs the StratLords mod for
Mount & Blade II: Bannerlord and keeps it up to date. That is all it does.

> **Unresolved Microsoft detection for 0.5.23.** [VirusTotal report](https://www.virustotal.com/gui/file/0b17ce068543bc91f420d2d8e090af13a692d886e33392ac82995e7cc54d4171)
> Microsoft flagged this executable as `Trojan:Win32/Wacatac.C!ml` after previously reporting `Wacatac.B!ml` for the same file.
> Local Defender found no threats. We have no confirmation that this is a false positive.
> Keep security protections enabled. If you see a warning, stop and keep [0.5.22](https://github.com/extelonlabs/warlords-launcher/releases/tag/v0.5.22). That version requires Bannerlord 1.5.7 and cannot join servers running 1.5.8.

**[Download Warlords.exe](https://github.com/extelonlabs/warlords-launcher/releases/latest/download/Warlords.exe)**
(free, open source, MIT license)

![The Warlords launcher window](docs/launcher.png)

## Check your download

- **Virus scan:** [VirusTotal scan of Warlords.exe 0.5.23](https://www.virustotal.com/gui/file/0b17ce068543bc91f420d2d8e090af13a692d886e33392ac82995e7cc54d4171).
  VirusTotal checks a file with dozens of antivirus programs at once.
- **Same file:** in PowerShell, run `Get-FileHash .\Warlords.exe`.
  For launcher 0.5.23 it must show
  `0B17CE068543BC91F420D2D8E090AF13A692D886E33392AC82995E7CC54D4171`.
  This is the file's fingerprint. It is the same one VirusTotal scanned, and the
  release page lists it in `SHA256SUMS.txt`.
- **Open code:** every line of the app is in [src/Warlords.Launcher](src/Warlords.Launcher).
  Anyone can read it or build it.

**It is not a hacking or cheat tool.** It does not:

- change the game's program files, Native, Armory or any other mod
- read your Steam login or passwords
- skip Steam or TaleWorlds sign-in, or server rules
- ask for admin rights
- upload your game files or logs

What it does:

- downloads over HTTPS from GitHub and, for testers, the private StratLords DEV service
- writes only the StratLords mod (plus temporary recovery files) in your
  Bannerlord folder, and its own settings in `%LOCALAPPDATA%\WarlordsLauncherV2`
- checks the Windows registry for Steam, its launch handler and .NET Framework 4.8
- asks Steam to start the game when you press Play

### Windows says "Windows protected your PC"

The app does not yet have a Windows publisher signature. Updates through the
launcher use a signed update manifest. If Windows reports a threat or the
fingerprint differs, stop and report the download to the team.

## How it works

Use Windows 10 or 11 (64-bit) and Steam Bannerlord. The launcher shows the
exact Bannerlord and Armory versions required by the selected release. Windows
normally has .NET Framework 4.8 already. If yours does not, the launcher tells
you and opens Microsoft's download page.

1. **Download** `Warlords.exe` and double-click it. There is nothing to install.
2. **Bannerlord:** it finds your game folder by itself. If it picks the wrong
   one, click **Change…** and choose it.
3. **Armory:** it checks the required Warlords Armory version. If it is missing, click
   **Get Armory** and subscribe on the
   [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3712562953).
   If you have copies in multiple Steam libraries, check the paths and versions.
   Choose **Use this copy** beside the compatible copy in Bannerlord's registered
   library. **Forget choice** resets the saved selection. Steam controls loading.
   Warlords leaves both folders untouched.
4. **Warlords:** click **Install Warlords**. It downloads the mod, checks the
   fingerprint of every file, and installs it. If a check fails, it stops and
   installs nothing.
5. **Play:** click **Play Warlords**. Steam opens the game.

While setup is incomplete, the launcher checks local files every five seconds
and when you return from Steam. Choose **Check again** on any setup card to
refresh immediately. Let Steam finish downloading Armory after subscribing.

**Linux with Wine (experimental)** — Keep Bannerlord and its launcher closed
during updates. If automatic detection misses your installation, select the
real game folder under the Z drive. If Play does not open Steam, launch
Bannerlord from Linux Steam and choose Multiplayer.

After setup, it checks for updates each time you open it and again before you
play. The newest notes show on the main screen, and **Read all** opens the full
list. **Settings & help** has **Verify files**, **Reinstall / repair**,
**Uninstall Warlords** and **Open logs**. Uninstall removes the launcher-managed
mod and keeps player options, changed files and extra files in the folder shown
afterwards. Steam subscriptions and the launcher itself stay in place.
Leave Warlords open after Play to check startup for up to three minutes.
Choose **Diagnose startup problems** for a recent failure. It reads recent Bannerlord
and Windows security events locally and compares mod DLLs with the selected build.
Only **Copy report** puts a summary on your clipboard. Nothing is uploaded.

**Main** is the default. To try an unreleased build, close Bannerlord, choose
**Switch to DEV** and enter your tester code. It goes only to the DEV service.
Main and DEV can require different versions. In Steam, open **Bannerlord →
Properties → Betas** and select the matching version (**None** for the current
release). Wait for Steam to finish, then choose **Check again**. Warlords
never switches the game version itself.
Windows protects the saved code for your user account. If the code changes,
enter the new one to keep updating. **Switch to Main** restores the public
build and forgets the code. Both channels share one mod folder and keep your
player options. The code unlocks downloads. Normal Steam and server sign-in
still apply.

## Build it yourself

With the **.NET 10 SDK** on Windows, run this from the repository root:

```powershell
./src/Warlords.Launcher/Build.ps1
```

You get `artifacts/launcher/Warlords.exe`. No game files, private code or
passwords are needed.

## More

- [SECURITY.md](SECURITY.md): known limits, and how to report a problem privately.
- [SOURCE-EXPORT.md](SOURCE-EXPORT.md): what this repository contains.
- The MIT license covers the launcher code only. The game, the mods, and the
  Warlords name, logo and artwork keep their own rights. See the
  [branding notice](src/Warlords.Launcher/Assets/NOTICE.md).
