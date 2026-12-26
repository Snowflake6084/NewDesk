# NewDesk v1.4.2 Windows validation plan

## Build script fixes
- `build.bat` and `build-and-test.bat` are ASCII and CRLF with no nested `cmd /k` startup.
- Both scripts print their log and always pause before returning (including on failure).
- `build.bat` builds directly; `build-and-test.bat` builds and runs self-tests first.
- A failed build must not replace an existing `NewDesk.exe`.
- If a prior EXE exists and a new build succeeds, a backup is kept as `NewDesk.previous.exe`.
- Check the Windows file version `1.4.2.0` after successful compilation.

## Prior v1.4.0 acceptance tests


## v1.4.0 编译回归
- `FileTransfers.cs` 的 `finally` 块中不得出现 `break` / `continue` / `return`。
- `Program.cs` 自测代码使用独立局部变量名，避免与外层变量或参数冲突。
- 双击 `build-and-test.bat`；脚本先编译并运行自测，再编译正式 GUI 程序。窗口必须保持打开。

> Use **disposable test files only** until the real Windows tests pass. Never test a critical document first.

## Build and self-test
1. On Windows 10/11, unzip into a normal writable folder.
2. Double-click `build-and-test.bat`. It opens a persistent command window, invokes the installed .NET Framework `csc.exe`, runs the self-tests first, and only then compiles/replaces `NewDesk.exe`.
3. Check `build.log` for compiler output and `selftest.log` for every `通过` plus the final `全部通过`. Self-tests do not exercise Windows Explorer OLE drag/drop.
4. Verify `NewDesk.exe` file version is `1.4.0.0`.

## Manual GUI acceptance tests
1. **Folder shortcut in fence**: Create `A\test.txt`, `B\` and a shortcut to `B` inside a fence. Drag `test.txt` onto the shortcut. Hover displays real path `B`. On drop, file appears in `B` and is absent from `A`; the item disappears from fence only after successful move.
2. **Undo**: Tray or fence gear -> Undo last file move. File returns to `A` and its prior fence slot.
3. **Conflict/keep both**: Create `B\test.txt`, then drag a different `test.txt` to the shortcut. Select Keep both. Existing file is unchanged; new file gets `test (2).txt`. Undo and verify both originals.
4. **Conflict/replace**: Select Replace with backup. Verify existing target moved to `.newdesk-undo\<batch>\test.txt` under `B`, and the new file replaced it. Undo: both the original source and target contents are restored.
5. **Skip/cancel all**: Drag three colliding files. Test Skip and Cancel remaining; inspect count and history status.
6. **Batch partial failure**: Drag multiple disposable files, including an invalid/missing source if possible, and check successes/failures match records.
7. **Missing shortcut target**: Point a `.lnk` at a renamed or disconnected folder. Hover should warn; drop must be rejected without changing source or fence list.
8. **Modifiers**: Default Move, Ctrl Copy, Alt or Ctrl+Shift Shell shortcut. On Ctrl Copy, original source remains in its fence.
9. **Across disks**: Test one file and a nested folder from a disposable USB/external drive or second volume. Confirm target contents and ability to undo. If any failure, inspect both locations and the history BEFORE any retry.
10. **Desktop icon surface**: Repeat move, undo, collisions, and broken shortcuts using desktop icon view, not only fence view.
11. **Program/recycle-bin**: Ensure non-folder drop targets still receive normal Windows Shell actions.
12. **Restart persistence**: Exit and relaunch NewDesk; verify file-move history and undo are still available.

## Data safety
- Move receipts: `%APPDATA%\NewDesk\file-moves.xml` (check for `Pending` / `PendingBackup` records after a crash).
- Replacement backups: inside a hidden `.newdesk-undo` folder at the destination. Do not delete until the restored content has been checked.
- Errors: `%APPDATA%\NewDesk\error.log`.
- `Pending` means the operation may have been interrupted. Inspect source, target, and backup before taking action.
- Without an actual Windows build and GUI integration test, this release remains unverified for production data.


## v1.4.0 网络位置文件夹快捷方式验收（重点）
1. 在整理框列表模式中放入 Windows「网络位置」快捷方式。它不是 `.100` 文件：检查 `%APPDATA%\Microsoft\Windows\Network Shortcuts\shared (192.168.1.100)`，内部应有 `desktop.ini` 和 `target.lnk`；`desktop.ini` 的 `CLSID2` 应为 `{0AFACED1-E828-11D1-9187-B532F1E9575D}`，`target.lnk` 指向 `\\192.168.1.100\shared`。
2. 同时测试两种入口：直接使用 `%APPDATA%\Microsoft\Windows\Network Shortcuts\shared (192.168.1.100)`，以及桌面上的 `shared (192.168.1.100)` 快捷方式。鼠标悬停提示必须显示真实 UNC 目标，而不是本机快捷方式容器路径。
3. 松开后确认文件出现在 NAS 的 `shared` 共享中，来源文件消失；NewDesk 文件移动历史记录 Source / Destination 均正确。
4. 在托盘或格子齿轮中执行“撤销上次文件移动”，确认文件从 NAS 返回原位置，原整理框位置恢复。
5. 按住 Ctrl 再拖一次，确认执行复制，来源保留，NAS 出现副本。
6. 断开 NAS 或临时移除当前账户的共享权限，再拖动测试文件：NewDesk 应在松开时提示网络共享不可访问，来源文件不得消失，整理框记录不得清除。
7. 在 NAS 目标目录预先创建同名文件，测试“保留两个”和“替换并备份”；撤销后检查两份原内容。
8. 同样在图标模式和桌面图标层各测试一次，确认 Windows Folder Shortcut 识别一致。

> 网络测试只使用可丢弃文件。第一次确认来源和 NAS 目标两处均正确后，再考虑真实文件。

## 构建日志
- 双击 `build-and-test.bat` 后应打开并保持一个命令窗口，不应瞬间关闭。
- `build.log` 保存编译器输出；`selftest.log` 保存每项自测结果。
- 若窗口提示找不到 `csc.exe`，这是 .NET Framework 编译器路径/组件问题；日志会保留明确原因。
- 自测未通过或编译失败时，脚本不得覆盖已有 `NewDesk.exe`。
