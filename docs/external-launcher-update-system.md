# External launcher update system

How DUSMP keeps the modpack up to date in third-party launchers, and what changed on 2026-11-08.

**Status:** implemented and tested on Linux. The builds are in `dist/`, but they have not been published to `site/`. Real Windows has not been tested.

## What "external launcher" means here

It is the **DUSMP profile inside another launcher**: the mods, configs and notifier mod that live in a Prism instance, for example.

DUSMP **does not update or replace the Prism, Modrinth or other launcher programs**. Each of those has its own updater.

| Status | Launchers |
|---|---|
| Profile synced automatically | Prism, PolyMC, MultiMC, Minecraft Launcher, Modrinth App, CurseForge |
| Detected only | ATLauncher, GDLauncher, SKLauncher, TLauncher |

Managed profiles are registered in `installations.json`, in the launcher's data folder.

## One profile per edition

Islands and Pre-DUSMP use different Minecraft versions and mods, so each edition has its own profile.

- Prism, PolyMC and MultiMC get an instance such as `DUSMP-pre-dusmp`. The Minecraft Launcher gets a game folder and profile of its own.
- A profile created before this change keeps its folder, such as `DUSMP`, and stays with the edition it was registered for.
- When a player switches edition, the launcher uses that edition's profile. If none exists, it creates one in the same launcher.
- Modrinth and CurseForge profiles cannot be created by DUSMP, so the player is asked to choose one. A profile registered to another edition is refused.
- The background agent syncs each profile against its own edition.

## Overview

Two processes share the same update code:

```text
Window (DusmpLauncher)              Agent (DusmpLauncher --background)
 - interface and game                - tray icon
 - checks once ready                 - checks at sign-in
   and every 30 min                    and every 30 min
          |                                       |
          +------------> UpdateCoordinator <------+
                                  |
              +-------------------+-------------------+
              |                                       |
    LauncherUpdateService                     BackgroundUpdater
    launcher: signed manifest,                modpack and external profiles
    executable swap and rollback
```

The agent is the same executable as the window, so it receives the signed updates along with it. If enabled, the agent keeps running after the window closes. Quit in the tray ends both.

## One update cycle

1. **Connection.** Calls `/health`. If that fails and the server name resolves, the error is "server unavailable". If it does not resolve, the error is "no internet".
2. **Main launcher.** Reads the signed manifest and compares versions. A failure here does not stop the next step.
3. **Modpack.** For each edition in use, fetches the manifest and downloads only what is missing, checking SHA-256. Files go to DUSMP's own instance.
4. **External profiles.** Copies from that instance to each registered profile of the same edition.
5. **Result.** Saves the status, updates the tray, and notifies the player only when an update finished or a problem needs action.

## Rules for copying to an external profile

Implemented in `ExternalLauncherManager.SyncManagedFilesAsync`:

- **No repeated downloads:** a file is copied again only if its size or SHA-256 differs. Size, date and hash are stored to avoid recalculating.
- **Repair:** a missing or altered file is restored at the next check.
- **Safe per-file swap:** copies to a temporary file, checks the hash, and only then replaces the original.
- **Disabled mods stay disabled:** a player's `.disabled` file is never replaced with an active mod.
- **Player configs:** files marked "write once" and performance profiles are not overwritten. If the pack changes a profile the player edited, Prism and similar launchers report a conflict instead of discarding the edit.
- **Symbolic links** are refused in the profile path.

## Who updates in each scenario

| Scenario | What happens |
|---|---|
| Computer started | The agent starts and checks after 20 s if background updates and Start with the system are enabled |
| Player never uses the external launcher | The main launcher updates itself, with no dependency on an external profile |
| Agent already updated and the window opens | The window checks everything and fixes only what differs |
| New version with the window open | The window checks every 30 min and applies it to the modpack and profiles |
| New launcher with the window open | Shown as available only. It installs from the button, or the agent installs it when the window closes |
| External launcher opened directly | The notifier mod compares versions and warns the player. An enabled agent updates at its next check after the game and launcher close. Players can also open DUSMP to update. |

## Conflict protection

| Lock or check | Purpose |
|---|---|
| `updates/agent.lock` | Allows a single agent |
| `updates/instance.lock` | Held by the window. The agent also holds it during a cycle |
| `updates/update-run.lock` | Prevents two updates at once |
| `yield` command | The window asks for its turn, and the agent cancels and releases. In testing the window opened in 2 s |
| Minecraft or another launcher open | The update is deferred and retried in 5 min |

The Minecraft check reads process arguments (`Core/MinecraftProcesses.cs`), so other Java programs no longer block updates.

## Failures and retries

| Problem | Behavior |
|---|---|
| No internet or server down | Keeps running; retries after 2, 5, 15, 30 and 60 min |
| Interrupted download | Fails before touching the profile and resumes later |
| Corrupted file | Discarded; the current version stays as it is |
| Disk full, no permission, integrity failure | Notifies once per problem |
| Launcher update does not start | The existing transaction restores the previous version and does not retry that version |
| Process killed midway | The lock is released and the next start works |

## Where things live

| Item | Location |
|---|---|
| New code | `src/DusmpLauncher/Background/` |
| Shared status | `<data>/updates/status.json` |
| Agent log | `<data>/logs/agent.log` (rotates at 2 MB) |
| Autostart on Linux | `~/.config/autostart/dusmp-launcher.desktop` |
| Autostart on Windows | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `DUSMP Launcher` |
| Options | `backgroundUpdatesEnabled` and `startWithSystem` in `config.json`. Enable background updates during setup or in Settings → System. |

On Linux, the icon needs `libayatana-appindicator3` or `libappindicator3`. GNOME also needs the AppIndicator extension. With no tray, an enabled agent keeps running and is managed from Settings → System.

## What was done

**Already existed and was reused:** `BackgroundUpdater`, copying to external profiles, the notifier mod, the signed manifest, and the executable swap with rollback.

**Created:**

| File in `Background/` | Purpose |
|---|---|
| `BackgroundAgent.cs` | Agent cycle, commands, retries and notifications |
| `UpdateCoordinator.cs` | Single update order and result recording |
| `UpdateStatus.cs` | Shared status and mapping failures to messages |
| `TrayIcon.cs`, `LinuxTrayIcon.cs`, `WindowsTrayIcon.cs` | Tray on both systems and notifications |
| `AutostartManager.cs`, `BackgroundIntegration.cs` | Autostart and connecting the window to the agent |
| `LocalChannel.cs` | Commands between window and agent |

**Changed:**

- `BackgroundUpdater` now returns a per-profile result and no longer blocks itself on seeing its own agent.
- `UpdateTransaction` can come back from an update without opening a window.
- `LauncherCore`, `WebBridge`, `UiHost` and `Program` connect all of this to the window.
- Settings gained an Updates section, with text in all 16 languages.
- The Linux and Windows installers register autostart, respect players who turned it off, and stop the agent before replacing files. The old Windows scheduled task is removed.
- Launcher logos were replaced with the originals (sources in `THIRD_PARTY_LICENSES-launchers.md`).

## Tested

Real tests on Linux, using the published binary and a local update server:

- Updating the Prism profile without opening the window, and not downloading again what was already correct.
- A new version with the agent running.
- A corrupted file and a cut download, keeping the last good version and recovering afterwards.
- Server down, no connection, and the agent killed by force.
- The window restoring a file deleted from the profile.
- The window opening in the middle of an update.
- Single agent, closing the window while the agent keeps running, and Quit leaving no processes behind.
- The tray menu on GNOME, triggered through the menu system.
- Install, reinstall and the opted-out case, in a temporary home folder.

## Not verified and limitations

**Not verified:**

- **Real Windows.** Under Wine the agent started and autostart registration worked, but update signature checks do not work there.
- An actual computer restart.
- KDE, and how the three icons look in the tray.
- The agent's launcher self-update end to end, which needs a signed release to be published.

**Known limitations:**

- The swap is safe per file, but there is no transaction for the whole profile. If copying fails midway, the profile stays mixed until the next attempt.
- Any open launcher defers the whole update, even one that does not use DUSMP.
- The notifier mod opens the launcher by itself only on Windows, and it looks in the default install path. On Linux it asks the player to open it manually.
- The notifier mod covers NeoForge 1.21.1 and 1.21.11.
- The `ExternalDetection` check was already failing before these changes and stops `run-all.sh` from publishing.
