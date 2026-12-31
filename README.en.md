![CC Canary](docs/banner.png)

[日本語](README.md)

# CC Canary

A Windows background tool that puts decoys at the front of the folders you care about. When a decoy is deleted, CC Canary freezes (suspends) the process doing it and asks you whether to end it or let it go on.

AI agents sometimes start deleting the wrong place. CC Canary is built to notice and stop that before it reaches your real files, like a canary in a coal mine.

- Besides AI agents, it watches deletions from PowerShell, Command Prompt, scripts and apps, including commands you type yourself. It looks at what happens to the decoy files, not the text of commands. Deletions made in File Explorer are not stopped (see "What it cannot do").
- You decide what happens next. It never ends a process on its own.
- It works only on your PC and makes no network connections.

> [!WARNING]
> CC Canary is not a backup. It cannot bring deleted files back, and it cannot notice every deletion. Read "What it cannot do" first.

> The app and its installer are in English and Japanese. They follow your Windows display language. You can change the app's language in Advanced settings; to run the installer in English on a Japanese Windows, start it with `/LANG=english`.

## How it works

![The canary holding back a row of falling folders](docs/how_it_works.png)

1. It places a decoy folder that sorts first by name inside the folder you want to protect.
2. Most recursive deletions hit a decoy before your real files. The order differs from tool to tool, so it also places a decoy that sorts last.
3. It finds the process that touched the decoy, and the AI agent that started it, and freezes them. It knows Claude Code, Codex, Gemini CLI, GitHub Copilot CLI, Cursor CLI, OpenCode and Qwen Code (tested with the real Claude Code and Codex only). With any other agent, it still freezes the process that touched the decoy.
4. A small card appears at the bottom right. You look at the process and choose.

## Screens

### Main window

<img src="docs/screen_main_en.png" alt="Main window with two watched places" width="820">

| No. | What it is |
|---|---|
| 1 | Current state. **Watching** means every protected folder is being watched |
| 2 | Number of folders: watched, partly watched, not watched |
| 3 | List of protected folders, with the number of usable decoys |
| 4 | **Open folder** / **Remove** (cleans up its decoys) |
| 5 | **Add folder** |
| 6 | Home, Add folder, Advanced settings, History |

### Detection alert

<img src="docs/screen_alert_en.png" alt="Detection alert with the frozen process and three buttons" width="820">

| No. | What it is |
|---|---|
| 1 | What was detected and how many processes are frozen |
| 2 | What happened and what is recommended |
| 3 | The frozen processes: name, PID, start time |
| 4 | **End process.** Choose this if you do not recognise it, an AI is working, or you are not sure. Its work is lost |
| 5 | **False alarm: unfreeze.** Only when you know what it is. If you are wrong, the deletion goes on |
| 6 | **More options** |

Ending and unfreezing both need administrator approval and your CC Canary password, which makes it harder for an AI to release itself.

### Adding a folder

<img src="docs/screen_add_en.png" alt="Choosing the root of the C drive as a place to protect" width="820">

The root of the C drive is the best first choice: it notices an attempt to wipe the whole drive. It does not notice a deletion aimed at one folder inside, so add your important folders too. Choosing a folder does not place the decoys yet: press **Place decoys** and enter your password to start watching.

### History

<img src="docs/screen_history_en.png" alt="History with detections per day" width="820">

## Requirements

| Item | Details |
|---|---|
| OS | Windows 11, 64-bit (the author's environment; not tested on Windows 10) |
| Rights | Administrator, because the watcher runs as a Windows service |
| Disk | About 200 MB; protected folders must be on NTFS |
| .NET | Not needed (included) |

## Install

1. Download `CC-Canary-Setup-<version>.exe` from [Releases](https://github.com/VTRiot/cc-canary/releases) and double-click it.
2. The installer is not signed. If SmartScreen appears, choose "More info" and then "Run anyway". You can compare the SHA-256 on the release page with your file:

   ```powershell
   Get-FileHash .\CC-Canary-Setup-<version>.exe -Algorithm SHA256
   ```

3. When it finishes, an icon appears at the bottom right and the tutorial opens.
4. Set a password and add the folders to protect.

To update, double-click the newer installer. Your password and protected folders are kept.

The decoys are named `1000c000` (a folder with 256 files), `ｚ1000c000` (a folder that sorts last) and `1000c000.txt` (not placed at a drive root). Deleting them yourself sets off the alarm; use **Remove** in the main window instead.

## What it cannot do

- It cannot restore deleted files. Keep backups.
- It does not notice deletions that never touch a decoy, such as deleting one file inside a folder or deleting in another order.
- When a drive root is protected, only the decoys at the root set it off.
- Some real files may be gone before it notices.
- It does not freeze File Explorer, because that would also freeze the desktop and the taskbar. It is designed only to notify you when Explorer touches a decoy, and this has not been tested with real Explorer operations yet.
- Wiping a whole drive root was tested once, on a virtual disk, and was stopped before it reached the real files. It has not been tried on a real C drive.
- It cannot freeze a process on another PC that deletes over a share.
- It cannot watch if someone with administrator rights stops the service.
- It may not trace processes started through scheduled tasks, WMI or services.
- Deletion from WSL has not been fully tested with the product yet. While one is frozen, all of WSL waits.
- Backup, sync or cleanup tools that touch a decoy can cause false alarms.

## Uninstall

Windows Settings → Apps → Installed apps → CC Canary → Uninstall. The decoys are removed as well. Decoys whose contents have changed are left in place and reported.

## Build from source

You need the .NET 10 SDK and Inno Setup 6. From this folder, in a normal (non-administrator) PowerShell:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\install\build-installer.ps1
```

## License

[PolyForm Noncommercial License 1.0.0](LICENSE): free for personal use, study, research and other noncommercial purposes. Commercial use is not permitted. No warranty.

Terms for bundled components are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

"CC" stands for Catch & Confirm. It is not limited to Claude Code. This is a personal project and is not affiliated with Anthropic, OpenAI, or any other company named here. It is also unrelated to `delta-hq/cc-canary`, a different tool with the same name.
