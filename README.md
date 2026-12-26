# Noita Save Manager & Parallel World Tool (`noita-save-manager`)

A zero-dependency Windows PowerShell + portable C# (`.NET Framework 4.0`) utility for **Noita** save backup/restore, auto-save watching, binary world analysis, and selective parallel-world resetting.

*零外部依赖的 Noita 存档管理、后台自动备份、二进制世界解析与平行世界选择性重置工具（Windows 原生 PowerShell + 便携 C# 引擎，首次运行自动使用系统 `csc.exe` 编译，不含预编译二进制）。*

---

## Features

- **Fast backup / restore / quick-SL**: multithreaded `robocopy` mirroring for `save00` with pre-restore rollback slot (`_before_restore`) and background process watcher (`watch`) using an operation mutex lock (`.operation.lock`).
- **Binary world engine** (`tools/NoitaWorldTool.cs`):
  - FastLZ Level 1/2 decompression and byte-for-byte round-trip verified Level 1 compression.
  - `.stream_info` parsing and `session_numbers.salakieli` AES-128-CTR decryption.
  - `world_pixel_scenes.bin`, `world_state.xml`, and `player.xml` inspection & selective parallel-world reset (`East` / `West` / `Custom`, `Full` / `Trim`).
  - 10-point static consistency verification (`verify`) before deploying candidate worlds (`deploy`).
  - Perk statistics / stack adjustment, wand inspection, and entity/map queries.
- **No prebuilt binaries**: `noita-save.ps1` automatically compiles `tools/NoitaWorldTool.cs` into `tools/NoitaWorldTool.dll` on first run via Windows' built-in `.NET Framework 4.0` compiler (`csc.exe`), or you can build manually with `tools/build-tool.ps1`.

## Quick Start (Windows)

Double-click `启动存档工具.bat` for the interactive menu, or run PowerShell commands directly:

```powershell
# Interactive menu
.\noita-save.ps1

# Analyze current save00 (seed, NG+, player position, parallel world usage)
.\noita-save.ps1 -Action analyze

# Dry-run selective parallel world reset (East PW 1..8)
.\noita-save.ps1 -Action resetworld -Direction East -From 1 -To 8 -DryRun

# Optional: specify a custom backup directory or save path
.\noita-save.ps1 -Action save -Name "before_boss" -BackupDir ".\backups"

# Optional: pre-build the C# engine DLL manually
.\tools\build-tool.ps1
```

By default:
- Active save path resolves to `%USERPROFILE%\AppData\LocalLow\Nolla_Games_Noita\save00` (overridable via `-SaveDir`).
- Backups are stored in `.\backups` under the script directory (overridable via `-BackupDir`).
- Steam / Noita installation paths are discovered automatically via the Windows Steam registry and `libraryfolders.vdf` (overridable via `-NoitaDir`).

## Credits

Binary chunk, `.stream_info`, and FastLZ format structures were implemented with reference to [pudy248/NoitaMapViewer](https://github.com/pudy248/NoitaMapViewer).
