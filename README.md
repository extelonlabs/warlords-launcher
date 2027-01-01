# Warlords launcher

Warlords.exe is a small Windows app. It installs the StratLords mod for
Mount & Blade II: Bannerlord and keeps it up to date. That is all it does.

> **Updating from 0.5.27, 0.5.26, 0.5.25 or 0.5.22?** Open the standalone launcher, choose **Update launcher 1.0.0** and confirm. It checks the download and restarts. Updates are optional. Microsoft Store installations update through the Store.
> Microsoft flagged 0.5.23 and 0.5.24. Do not run those copies. Download the latest version directly and keep Windows protections enabled.

**[Download Warlords.exe](https://github.com/extelonlabs/warlords-launcher/releases/latest/download/Warlords.exe)**
(free, open source, MIT license)

![The Warlords launcher window](docs/launcher.png)

## Check your download

- **Virus scan:** [VirusTotal scan of Warlords.exe 1.0.0](https://www.virustotal.com/gui/file/f3c57681de48a6d5bcb12f5600e3c61802e99deceb287a3053e03c59e391101f).
  VirusTotal checks a file with dozens of antivirus programs at once.
- **Same file:** in PowerShell, run `Get-FileHash .\Warlords.exe`.
  For launcher 1.0.0 it must show
  `F3C57681DE48A6D5BCB12F5600E3C61802E99DECEB287A3053E03C59E391101F`.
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
- keeps previous copies of the launcher beside it and writes the mod and retained recovery files in your
  Bannerlord folder, and its own settings in `%LOCALAPPDATA%\WarlordsLauncherV2`
- checks the Windows registry for Steam, its launch handler and .NET Framework 4.8
- asks Steam to start the game when you press Play

### Windows says "Windows protected your PC"

The app does not yet have a Windows publisher signature. Updates through the
launcher use a signed update manifest. If Windows reports a threat or the
fingerprint differs, stop and report the download to the team.

## How it works

Use Windows 10 or 11 (64-bit) and Steam Bannerlord. If your game differs from the
versions supported by the installed mod, the launcher shows your version
and the recommendation beside **Play Anyway**. The game may fail to start.
Unknown versions do not block updates or play. Armory must still match.
Windows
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
   For a previously verified Main install, **Settings & help → Play offline**
   checks all managed content against the cached signed catalog until it expires.
   Steam and multiplayer access requirements still apply. DEV needs a live check.
   A full replacement keeps the previous module folder. Smaller updates can keep
   unchanged files in place and back up the files they replace.

### Choose a Main version

**Mod version · Auto** follows the live Main release. Open the selector to pin
an available build. Older builds may be incompatible with live servers.
Choose **Follow live** to resume automatic mod updates. Use **Verify files**
for a full check if you suspect damage.

### Switch between Main and DEV

Close Bannerlord before switching. Main uses `Modules/StratLords` and DEV uses
`Modules/WarlordsDev`. Install each channel once. Switching between two current,
verified installations does not require another mod download. The launcher
activates one copy at a time. Updates, repairs and version changes can still
download files. Keep both folders and their recovery folders intact.

After a successful DEV sign-in, the launcher can move an older managed DEV
installation from StratLords to WarlordsDev. If the old file list is missing
or damaged, **Keep DEV copy** offers to save the entire old folder in
`.warlords-dev-recovery` before a fresh install. It will ask before moving it.
The launcher leaves Workshop subscriptions alone. If it reports a conflict
with Workshop Warlords, switch to Main or follow the onscreen instructions.
Keep Armory installed.

If activation is pending after an update, close Bannerlord and any apps
using its module folders, then choose **Check again**.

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
Main and DEV may recommend different game versions. To change yours, open **Bannerlord →
Properties → Betas** and select the matching version (**None** for the current
release). Wait for Steam to finish, then choose **Check again**. Warlords
never switches the game version itself.
Windows protects the saved tester code for your user account. Returning
to Main clears the saved DEV selection. You may need to enter the code again
after restarting. Each module keeps its own options file. Steam, Armory and
game-wide settings remain shared. Normal Steam and server sign-in still apply.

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
