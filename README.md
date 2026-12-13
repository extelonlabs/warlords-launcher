# Warlords launcher

Warlords.exe is a small Windows app. It installs the StratLords mod for
Mount & Blade II: Bannerlord and keeps it up to date. That is all it does.

> **Unresolved detection for 0.5.17.** [VirusTotal report](https://www.virustotal.com/gui/file/5ffcba011c0991b3591487f7e98cadc47338797d19943591341aac6a5f990a31)
> Microsoft flagged this file as `Trojan:Win32/Wacatac.B!ml`. Local Defender found no threats.
> Keep your security protections enabled. If you receive a warning, stop and stay on 0.5.16.

**[Download Warlords.exe](https://github.com/extelonlabs/warlords-launcher/releases/latest/download/Warlords.exe)**
(free, open source, MIT license)

![The Warlords launcher window](docs/launcher.png)

## Check your download

- **Virus scan:** [VirusTotal scan of Warlords.exe 0.5.17](https://www.virustotal.com/gui/file/5ffcba011c0991b3591487f7e98cadc47338797d19943591341aac6a5f990a31).
  VirusTotal checks a file with dozens of antivirus programs at once.
- **Same file:** in PowerShell, run `Get-FileHash .\Warlords.exe`.
  For launcher 0.5.17 it must show
  `5FFCBA011C0991B3591487F7E98CADC47338797D19943591341AAC6A5F990A31`.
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
- reads the Windows registry only to find where Steam is installed and to check
  that .NET Framework 4.8 is there
- asks Steam to start the game when you press Play

### Windows says "Windows protected your PC"

The app does not yet have a Windows publisher signature. Updates through the
launcher use a signed update manifest. If Windows reports a threat or the
fingerprint differs, stop and report the download to the team.

## How it works

You need Windows 10 or 11 (64-bit) and Bannerlord **1.5.7** on Steam. Windows
normally has .NET Framework 4.8 already. If yours does not, the launcher tells
you and opens Microsoft's download page.

1. **Download** `Warlords.exe` and double-click it. There is nothing to install.
2. **Bannerlord:** it finds your game folder by itself. If it picks the wrong
   one, click **Change…** and choose it.
3. **Armory:** it checks for Warlords Armory **1.0.0.17**. If it is missing, click
   **Get Armory** and subscribe on the
   [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3712562953).
4. **Warlords:** click **Install Warlords**. It downloads the mod, checks the
   fingerprint of every file, and installs it. If a check fails, it stops and
   installs nothing.
5. **Play:** click **Play Warlords**. Steam opens the game.

After that, it checks for updates each time you open it and again before you
play. The newest notes show on the main screen, and **Read all** opens the full
list. **Settings & help** has **Verify files**, **Reinstall / repair** and
**Open logs**.

**Main** is the default. To try an unreleased build, close Bannerlord, choose
**Switch to DEV** and enter your tester code. It goes only to the DEV service.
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
