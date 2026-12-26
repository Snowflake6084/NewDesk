# NewDesk v1.4.3 — Fix Excel/WPS atomic-save escape & watcher stability (2026-12-19)

- Fixed files escaping fences (and losing desktop grid positions) after editing and saving in Excel/WPS: `Controller.OnRenamed` now ignores renames to atomic-save temporary files and refreshes in place when a temporary file is promoted back to the real file name.
- Added `DesktopHelper.IsTempSaveFile` to detect Office/WPS lock and atomic-save temp files (`~$*`, `~*`, `*.tmp`, `*.bak`, `*.crdownload`, `*.part`, extensionless `~<hex>` and 8-char hex temp names, `FileAttributes.Temporary`) while excluding directories and normal files containing `~` (e.g. `1月~3月销量.xlsx`).
- Filtered temporary save files in `DesktopItems.ShouldShow` and `Controller.OnChanged` so they do not flash on the desktop or trigger unnecessary rescans.
- Throttled high-frequency `FileSystemWatcher.Changed` events (800 ms per path) to avoid UI stutter during large downloads, increased `InternalBufferSize` to 64 KB, and handled `FileSystemWatcher.Error` with a full refresh.
- Added per-fence existence caching (`FenceForm.CachedExists`) invalidated on filesystem events and refreshes to avoid repeated disk I/O during hover redraws.
- Added a 512-entry cap to `IconCache`, disposed `nameTip`/`tipTimer`/`leaveTimer` in `FenceForm.Dispose`, synced `Program.Version` to `1.4.3` and `AssemblyInfo.cs` to `1.4.3.0`, and added `IsTempSaveFile` regression checks to `--selftest`.

# NewDesk v1.4.2 — Restore missing shortcut cache and test resolver declarations (2026-11-05)

- Fixed the incomplete v1.4.1 merge in `ShellDrop.cs`: declared the thread-safe shortcut probe cache (`shortcutCacheGate`, `shortcutCache`, and `ShortcutProbe`).
- Added the internal injectable `TestResolveLink` delegate used by the existing Network Location regression tests; production continues to resolve `.lnk` targets through Windows Shell COM.
- Updated assembly, file, build-script, README, and Windows test-plan versions to `1.4.2.0` / `v1.4.2`.
- This release specifically addresses the compile errors in the supplied v1.4.1 `build.log`. Windows compilation and NAS SMB drag/drop acceptance still require a Windows run; no unverified EXE is included.

# NewDesk v1.4.1 — Windows batch build launcher fix (2026-11-05)

- Replaced `build.bat` and `build-and-test.bat` with direct Windows CMD scripts.
- Converted BAT files to CRLF; removed nested `start ... cmd /k` invocation.
- Always pause and show `build.log` (and `selftest.log` when applicable), including errors.
- Compile into a staging EXE; only replace a prior EXE after success and preserve `NewDesk.previous.exe`.
- No new drag-and-drop behavior changes beyond v1.4.0.
- Windows compiler and NAS SMB integration are not available in the packaging environment, so this is a source release, not a verified new EXE.

# NewDesk v1.4.0 — Windows Network Location folder shortcut fix (2026-11-05)

- Corrected the actual Windows Network Location model: it is a special folder containing `desktop.ini` and `target.lnk`, not a `.100` Shell Link file.
- Detect `CLSID2={0AFACED1-E828-11D1-9187-B532F1E9575D}` before the generic `Directory.Exists` path handling.
- Resolve `target.lnk` to the real SMB/UNC folder for Network Shortcuts entries and desktop shortcuts that point to those entries.
- Preserve UNC targets during drag-over even when the NAS is offline; test SMB availability only on drop.
- Preserve the full display name `shared (192.168.1.100)`; `.100` is part of the folder name, not a file extension.
- Add regression tests for the actual `desktop.ini` + `target.lnk` structure, desktop `.lnk` indirection, missing target link, display name, and UNC handling.
- Rework `build-and-test.bat` and `build.bat` to keep a console open, write build/test logs, and avoid replacing the existing executable until the new build succeeds.
- Verification boundary: source/static checks only in the current non-Windows environment; Windows compilation and Explorer/NAS drag-drop acceptance remain required.

# NewDesk v1.3.9 — Incomplete network shortcut attempt (superseded)

- v1.3.9 incorrectly interpreted `.100` shown in the Windows Properties dialog as a custom file extension on a Shell Link file.
- The actual Windows Network Location is a special folder containing `desktop.ini` and `target.lnk`; v1.3.9 did not resolve this outer folder container and could treat it as a local destination.
- Do not use v1.3.9 for NAS Network Location drag-and-drop. The correct structure handling is implemented in v1.4.0.

# NewDesk v1.3.8 — Compile fixes (2026-11-05)

- 修复 `FileTransfers.cs` 中 `finally` 子句内 `break` 导致的 CS0157。现在只在 `finally` 完成后检查历史写入状态并停止撤销循环。
- 调整 Pending / PendingBackup 恢复分支，不再用 `continue` 跳过 `finally` 后的错误检查。
- 修复 `Program.cs` 自测中的 CS0136 局部变量命名冲突：`old` 改为 `legacyConfig` / `existingTargetPath`，委托参数 `a`、`b` 改为 `sourcePath`、`targetPath`。
- 保留 v1.3.7 的文件移动历史、撤销、冲突处理、批量结果和快捷方式目标检测功能。
- 程序与文件版本升级为 `1.3.8.0`。

# NewDesk v1.3.7 — Safe folder transfers (2026-11-05)

Based on the user-provided NewDesk v1.3.5 and the v1.3.6 drag-drop safety fix.

1. Folder hover tooltip: actual destination path and Move/Copy indication; broken `.lnk` destination warning.
2. Persistent per-item operation history: `%APPDATA%\NewDesk\file-moves.xml`, including source, destination, operation, status, hidden replacement-backup path, and pre-operation Pending receipts.
3. Undo last move batch: moves files back only when the source filename is free; restores the previous fence and list position when known. Repeatable retries on remaining conflicts.
4. Collision dialog: Keep both (recommended/default), Replace with retained backup, Skip item, Cancel remaining; apply choice to later conflicts in the same batch.
5. Batch result with successful, skipped and failed counts, plus failed names.
6. Invalid `.lnk` target/temporarily unavailable network folder: prevent fallback to inserting a misleading fence entry and show an explicit warning.
7. File operations are performed by NewDesk only after a prewritten receipt and are verified (`source absent && target present` for Move); only then are fence references removed. For external drag sources, report Copy/None after handling to avoid duplicate deletion.
8. Move-history and undo actions available in both tray menu and fence gear menu.
9. `--selftest` contains regression scenarios for file move/undo, keeping both, replacement backup/undo, directory move/undo, Ctrl-copy, partial batch failure, undo collision, and invalid nested folder destinations.

Important: This is SOURCE-ONLY, **not** a Windows-built executable. The current Linux environment has neither Windows COM/Explorer nor the .NET Framework C# compiler; Windows build and drag/drop end-to-end validation remain pending. Use `build-and-test.bat` on Windows and perform the manual checks in `WINDOWS-TESTING.md` before using important files.

Known limits: Alt or Ctrl+Shift shortcut creation and drops onto applications/recycle-bin still use Windows Shell rather than the new per-file history engine. Cross-volume directory transfers use Windows SHFileOperation and need Windows validation. Replacement backups are deliberately kept in a hidden `.newdesk-undo` directory under the destination until manually reviewed/cleaned; do NOT delete the backups if you may want to undo.

---

# NewDesk v1.3.6 — Drag-to-folder fix

Source basis: user-supplied `NewDesk-v1.3.5.zip`, assembly `1.3.5.0`.

## Correctness and safety
- Resolve folder `.lnk` targets and bind Windows `IDropTarget` to the **actual directory**, both in fence/list mode and on the desktop icon surface.
- Reject a drop onto a folder or `.lnk` item if the Shell target cannot accept it, instead of accidentally treating the drop as a fence-list insertion or empty-desktop drop.
- Require the release position to match the pending drop item to avoid stale hover targets.
- When a move is reported, track the original filename and expected destination. Remove the fence entry only after verifying the source is gone and the destination exists; if the operation is ambiguous (same-name collision or an unexpected target), leave the entry and warn.
- Prevent dropping folders into themselves or their descendants, without filesystem I/O during frequent drag-over events.
- Preserve Ctrl=copy, Alt=link and normal folder move defaults.
- Keep list reordering behavior when dropping between items.

## Files changed
- `src/ShellDrop.cs` — actual target folder binding, drop result validation, move receipt.
- `src/FenceForm.cs` — accurate hit testing and safe entry cleanup.
- `src/SurfaceForm.cs` — shortcut drop routing and safe failure behavior.
- `src/Program.cs` — new regression assertions, version update.
- `src/AssemblyInfo.cs` — version 1.3.6.0.
- `README.txt` — release notes.
- `build-and-test.bat` — one-click Windows build and console self-tests.

## Verification limits
- ZIP/source integrity and static consistency checks were completed in the authoring environment.
- Windows `.exe` compilation and real Windows Explorer drag-and-drop tests **could not be executed** here because the environment has no Windows/.NET Framework compiler or GUI shell.
- The `NewDesk.exe` from v1.3.5 is intentionally **not** included: packaging an unchanged old executable as v1.3.6 would be misleading.

## Regression scenarios for Windows
1. Fence in list mode: move a file onto a `.lnk` targeting a local folder, ensure it appears in the folder and disappears from fence only after success.
2. Repeat with fence icon mode and the desktop icon surface.
3. Ctrl-drop to copy; Alt-drop to create a shortcut; ensure the source remains where appropriate.
4. Drag files from outside NewDesk to a fence's folder shortcut; inspect target folder.
5. Unavailable/network/permission-denied target: source remains, no silent fence insertion.
6. Target already containing same-named file: accept Windows conflict dialog and verify neither file is lost.
7. Attempt to move a folder to itself or its descendant: should be refused.
8. Drop between list items: should reorder/insert, not move into neighboring folder.
