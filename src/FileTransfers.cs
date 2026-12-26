using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using System.Xml.Serialization;

namespace NewDesk
{
    /// <summary>移动与复制的持久收据。没有确认目的地前，绝不从整理框清除项目。</summary>
    public class TransferReceipt
    {
        public string Source;
        public string Destination;
        public string Backup;
        public string Operation; // Move, Copy
        public string Status;    // Done, Failed, Skipped, Undone
        public string Error;
        public string FromFenceId;
        public int FromFenceIndex;
        public string OriginalPath;
        public string StoredPath;
        public bool HiddenByUs;
        public bool AddedSystem;
    }

    public class TransferBatch
    {
        public string Id = Guid.NewGuid().ToString("N");
        public DateTime When = DateTime.Now;
        public List<TransferReceipt> Entries = new List<TransferReceipt>();
    }

    public class TransferHistory
    {
        public List<TransferBatch> Batches = new List<TransferBatch>();
    }

    enum ConflictChoice { KeepBoth, Replace, Skip, CancelAll }

    class ConflictDialog : Form
    {
        readonly CheckBox all;
        public ConflictChoice Choice = ConflictChoice.CancelAll;
        public bool ApplyAll { get { return all.Checked; } }

        public ConflictDialog(string source, string target, bool folder, bool batch)
        {
            Text = "NewDesk - 同名文件冲突";
            Font = new Font("Microsoft YaHei UI", 9F);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(570, 212);
            Label info = new Label();
            info.AutoSize = false;
            info.Location = new Point(16, 12);
            info.Size = new Size(535, 112);
            info.Text = "来源：" + source + "\r\n目标已有同名" + (folder ? "文件夹" : "文件") + "：" + target +
                "\r\n\r\n保留两个：重新命名新文件。替换：旧文件先备份，以便撤销。";
            Controls.Add(info);
            all = new CheckBox(); all.Text = "后续同名冲突使用相同选择";
            all.Location = new Point(16, 133); all.AutoSize = true; all.Enabled = batch;
            Controls.Add(all);
            AddButton("保留两个（推荐）", 12, ConflictChoice.KeepBoth, true);
            AddButton("替换并备份", 160, ConflictChoice.Replace, false);
            AddButton("跳过此项", 305, ConflictChoice.Skip, false);
            AddButton("取消剩余", 437, ConflictChoice.CancelAll, false);
        }

        void AddButton(string caption, int x, ConflictChoice choice, bool selected)
        {
            Button b = new Button(); b.Text = caption; b.Location = new Point(x, 173);
            b.Width = x == 12 ? 142 : (x == 437 ? 116 : 132); b.Height = 28;
            b.Click += delegate { Choice = choice; DialogResult = DialogResult.OK; Close(); };
            Controls.Add(b);
            if (selected) AcceptButton = b;
        }

        public static ConflictChoice Ask(IWin32Window owner, string source, string target, bool directory, bool batch, out bool applyAll)
        {
            using (ConflictDialog dialog = new ConflictDialog(source, target, directory, batch))
            {
                DialogResult result = owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
                applyAll = dialog.ApplyAll;
                return result == DialogResult.OK ? dialog.Choice : ConflictChoice.CancelAll;
            }
        }
    }

    /// <summary>
    /// 可恢复的拖放处理器：来源/目标核对、同名保护、逐项收据、成组撤销。
    /// 传入的源路径只接受实际存在的磁盘文件/文件夹；其它 Shell 数据仍由原接收方处理。
    /// </summary>
    static class FileTransfers
    {
        // SHFileOperation 保留 Windows 资源管理器跨卷移动/目录复制语义和进度 UI。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHFileOperation(ref SHFILEOPSTRUCT operation);

        const uint FO_MOVE = 1, FO_COPY = 2;
        const ushort FOF_MULTIDESTFILES = 0x0001,
            FOF_NOCONFIRMMKDIR = 0x0200, FOF_NOERRORUI = 0x0400;
        internal static string TestHistoryPath;
        internal static Func<string, string, ConflictChoice> TestChooseConflict;
        internal static bool TestSilent;
        static readonly object gate = new object();
        public static string HistoryPath { get { return TestHistoryPath ?? Path.Combine(AppConfig.DataDir, "file-moves.xml"); } }

        static bool Exists(string path) { return File.Exists(path) || Directory.Exists(path); }

        static bool IsWithin(string directory, string potentialChild)
        {
            try
            {
                string parent = Path.GetFullPath(directory).TrimEnd('\\', '/');
                string child = Path.GetFullPath(potentialChild).TrimEnd('\\', '/');
                return DesktopHelper.SamePath(parent, child) ||
                    child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }


        /// <summary>决定是否能安全移动文件夹到目标（纯路径检查，避免自己进入自己的子目录）。</summary>
        public static bool ValidDestination(string source, string folder)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(folder)) return false;
            try
            {
                string s = Path.GetFullPath(source).TrimEnd('\\', '/');
                string d = Path.GetFullPath(folder).TrimEnd('\\', '/');
                return !DesktopHelper.SamePath(s, d) &&
                    !d.StartsWith(s + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>新文件保留两个时按 Windows 风格分配独立名字（不覆盖旧数据）。</summary>
        public static string UniqueName(string desired, bool directory)
        {
            if (!Exists(desired)) return desired;
            string parent = Path.GetDirectoryName(desired);
            string name = Path.GetFileName(desired);
            string extension = directory ? "" : Path.GetExtension(name);
            string stem = directory ? name : Path.GetFileNameWithoutExtension(name);
            for (int i = 2; i <= 10000; i++)
            {
                string candidate = Path.Combine(parent, stem + " (" + i + ")" + extension);
                if (!Exists(candidate)) return candidate;
            }
            throw new IOException("同名文件过多，无法创建唯一名称。");
        }

        static string BackupLocation(string batchId, string destination)
        {
            string parent = Path.GetDirectoryName(destination);
            string undoDir = Path.Combine(parent, ".newdesk-undo");
            string batchDir = Path.Combine(undoDir, batchId);
            Directory.CreateDirectory(batchDir);
            try { File.SetAttributes(undoDir, File.GetAttributes(undoDir) | FileAttributes.Hidden); } catch { }
            return UniqueName(Path.Combine(batchDir, Path.GetFileName(destination)), Directory.Exists(destination));
        }

        static bool SameVolume(string a, string b)
        {
            try { return string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        static void ShellOperation(string source, string target, uint command, IntPtr hwnd)
        {
            // 单路径时 pTo 可为目标完整文件名；双 \0 结尾是 SHFileOperation 的必要条件。
            SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
            op.hwnd = hwnd; op.wFunc = command;
            op.pFrom = source + "\0\0"; op.pTo = target + "\0\0";
            // 明确使用完整目标文件名，而非让 Shell 将 pTo 视为目标目录。
            // 不使用 NOCONFIRMATION：若在预检查后出现并发同名目标，也不能自动覆盖。
            op.fFlags = (ushort)(FOF_MULTIDESTFILES | FOF_NOCONFIRMMKDIR | FOF_NOERRORUI);
            int result = SHFileOperation(ref op);
            if (result != 0 || op.fAnyOperationsAborted)
            {
                string hint = ShellDrop.IsUncPath(target)
                    ? " 网络共享可能断开、拒绝写入或登录凭据失效。"
                    : "";
                throw new IOException("Windows 文件操作失败或取消（代码 " + result + "）。" + hint +
                    "\n来源：" + source + "\n目标：" + target);
            }
        }

        static void MoveExact(string source, string target, IntPtr hwnd)
        {
            if (Exists(target)) throw new IOException("目标文件已存在，未覆盖：" + target);
            string parent = Path.GetDirectoryName(target);
            if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("目标目录不存在：" + parent);
            bool directory = Directory.Exists(source);
            if (!directory && !File.Exists(source)) throw new FileNotFoundException("原文件不存在", source);
            long originalLength = directory ? -1 : new FileInfo(source).Length;
            if (SameVolume(source, target))
            {
                if (directory) Directory.Move(source, target);
                else File.Move(source, target);
            }
            else ShellOperation(source, target, FO_MOVE, hwnd);
            if (Exists(source) || !Exists(target) ||
                (!directory && new FileInfo(target).Length != originalLength))
                throw new IOException("移动结果未确认：目标缺失、长度异常，或来源仍存在。" + source + " -> " + target);
        }

        static void CopyExact(string source, string target, IntPtr hwnd)
        {
            if (Exists(target)) throw new IOException("目标文件已存在，未覆盖：" + target);
            if (Directory.Exists(source)) ShellOperation(source, target, FO_COPY, hwnd);
            else if (File.Exists(source)) File.Copy(source, target, false);
            else throw new FileNotFoundException("原文件不存在", source);
            if (!Exists(target) || !Exists(source)) throw new IOException("复制结果未确认。" + source + " -> " + target);
        }

        public static TransferHistory ReadHistory()
        {
            lock (gate)
            {
                try
                {
                    if (!File.Exists(HistoryPath)) return new TransferHistory();
                    XmlSerializer serializer = new XmlSerializer(typeof(TransferHistory));
                    using (FileStream stream = File.OpenRead(HistoryPath))
                    {
                        TransferHistory h = (TransferHistory)serializer.Deserialize(stream);
                        if (h.Batches == null) h.Batches = new List<TransferBatch>();
                        foreach (TransferBatch b in h.Batches)
                            if (b.Entries == null) b.Entries = new List<TransferReceipt>();
                        return h;
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("移动历史读取失败: " + ex.Message);
                    // 不覆盖损坏的历史文件，避免让恢复凭据丢失。
                    throw new IOException("无法读取文件移动历史，原始文件已保留：" + HistoryPath, ex);
                }
            }
        }

        static void WriteHistory(TransferHistory history)
        {
            lock (gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath));
                string temp = HistoryPath + ".tmp";
                XmlSerializer serializer = new XmlSerializer(typeof(TransferHistory));
                using (FileStream fs = File.Create(temp)) serializer.Serialize(fs, history);
                if (File.Exists(HistoryPath))
                {
                    string backup = HistoryPath + ".bak";
                    try { File.Replace(temp, HistoryPath, backup); }
                    catch
                    {
                        // 绝不先删旧记录；复制确认成功后再删临时文件。
                        File.Copy(temp, HistoryPath, true);
                        File.Delete(temp);
                    }
                }
                else File.Move(temp, HistoryPath);
            }
        }

        public static bool CanUndo(TransferHistory history)
        {
            for (int b = history.Batches.Count - 1; b >= 0; b--)
                foreach (TransferReceipt e in history.Batches[b].Entries)
                    if (e.Operation == "Move" && (e.Status == "Done" || e.Status == "Pending" || e.Status == "PendingBackup")) return true;
            return false;
        }

        public static List<TransferReceipt> MoveReceipts(TransferBatch batch)
        {
            List<TransferReceipt> result = new List<TransferReceipt>();
            foreach (TransferReceipt r in batch.Entries)
                if (r.Operation == "Move" && (r.Status == "Done" || r.Status == "Pending" || r.Status == "PendingBackup")) result.Add(r);
            return result;
        }

        public static TransferBatch LastUndoable(TransferHistory history)
        {
            for (int i = history.Batches.Count - 1; i >= 0; i--)
                if (MoveReceipts(history.Batches[i]).Count > 0) return history.Batches[i];
            return null;
        }

        static IntPtr Handle(IWin32Window owner) { return owner == null ? IntPtr.Zero : owner.Handle; }

        static void Alert(IWin32Window owner, string text, MessageBoxIcon icon)
        {
            if (TestSilent) { Console.WriteLine("  消息  " + text.Replace('\n', ' ')); return; }
            if (owner == null) MessageBox.Show(text, "NewDesk", MessageBoxButtons.OK, icon);
            else MessageBox.Show(owner, text, "NewDesk", MessageBoxButtons.OK, icon);
        }

        /// <summary>投放到真实文件夹：逐项处理，逐项保存收据。默认 Move，Ctrl Copy；快捷方式由原 Shell 处理。</summary>
        public static List<TransferReceipt> Execute(string folder, string[] sources, bool copy, IWin32Window owner, Controller controller)
        {
            List<TransferReceipt> moved = new List<TransferReceipt>();
            if (sources == null || sources.Length == 0) return moved;
            if (!Directory.Exists(folder))
            {
                string reason = ShellDrop.IsUncPath(folder)
                    ? "网络共享当前不可访问。请检查 NAS 是否在线、共享名称是否正确，以及当前 Windows 账户是否具有访问权限。"
                    : "目标文件夹不存在或当前无法访问。";
                Log.Write("文件夹拖放目标不可访问: " + folder);
                Alert(owner, reason + "\n目标：" + folder + "\n\n文件未移动，来源文件保持不变。", MessageBoxIcon.Warning);
                return moved;
            }
            TransferHistory history;
            try { history = ReadHistory(); }
            catch (Exception ex) { Alert(owner, ex.Message + "\n\n为保护撤销记录，本次移动已取消。", MessageBoxIcon.Error); return moved; }
            TransferBatch batch = new TransferBatch();
            history.Batches.Add(batch);
            bool all = false;
            ConflictChoice choice = ConflictChoice.KeepBoth;
            bool stop = false;
            int good = 0, fail = 0, skipped = 0;
            List<string> errors = new List<string>();
            HashSet<string> uniqueSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string source in sources)
            {
                if (stop) break;
                TransferReceipt receipt = new TransferReceipt();
                receipt.Source = source;
                receipt.Operation = copy ? "Copy" : "Move";
                receipt.Status = "Failed";
                batch.Entries.Add(receipt);
                if (controller != null && !copy) controller.CaptureTransferPlacement(source, receipt);
                try
                {
                    if (string.IsNullOrEmpty(source) || !uniqueSources.Add(Path.GetFullPath(source)))
                    { receipt.Status = "Skipped"; skipped++; continue; }
                    if (!Exists(source)) throw new IOException("来源已不存在或不可访问。");
                    if (Controller.IsSelf(source)) throw new IOException("不能移动正在运行的 NewDesk 程序或包含该程序的文件夹。");
                    if (Directory.Exists(source) && (IsWithin(source, AppConfig.DataDir) || IsWithin(source, Paths.ConfigDir)))
                        throw new IOException("不能移动包含 NewDesk 配置或历史文件的整个文件夹。");
                    if (!ValidDestination(source, folder)) throw new IOException("不能把文件夹放入自身或其子文件夹。");
                    string dest = Path.Combine(folder, Path.GetFileName(source.TrimEnd('\\', '/')));
                    if (DesktopHelper.SamePath(source, dest)) throw new IOException("来源与目标路径相同。");
                    bool directory = Directory.Exists(source);
                    if (Exists(dest))
                    {
                        bool apply = false;
                        ConflictChoice decision = all ? choice :
                            (TestChooseConflict != null ? TestChooseConflict(source, dest) : ConflictDialog.Ask(owner, source, dest, directory, sources.Length > 1, out apply));
                        if (apply) { all = true; choice = decision; }
                        if (decision == ConflictChoice.CancelAll)
                        { receipt.Status = "Skipped"; skipped++; stop = true; continue; }
                        if (decision == ConflictChoice.Skip)
                        { receipt.Status = "Skipped"; skipped++; continue; }
                        if (decision == ConflictChoice.KeepBoth) dest = UniqueName(dest, directory);
                        else
                        {
                            // 先准备独立备份路径；真正改动磁盘前必须写入 Pending 收据。
                            receipt.Backup = BackupLocation(batch.Id, dest);
                        }
                    }
                    receipt.Destination = dest;
                    receipt.Status = "Pending";
                    WriteHistory(history); // 预写收据：进程意外退出后仍能找到原路径、目标和备份。
                    if (!string.IsNullOrEmpty(receipt.Backup))
                        MoveExact(dest, receipt.Backup, Handle(owner));
                    try
                    {
                        if (copy) CopyExact(source, dest, Handle(owner));
                        else MoveExact(source, dest, Handle(owner));
                    }
                    catch
                    {
                        // 新文件未创建、旧文件还在备份时，可立即无损恢复替换前状态。
                        if (!string.IsNullOrEmpty(receipt.Backup) && !Exists(dest) && Exists(receipt.Backup))
                        {
                            try { MoveExact(receipt.Backup, dest, Handle(owner)); receipt.Backup = null; }
                            catch (Exception rollback) { Log.Write("冲突备份恢复失败：" + rollback.Message); }
                        }
                        throw;
                    }
                    receipt.Status = "Done";
                    good++;
                    moved.Add(receipt);
                }
                catch (Exception ex)
                {
                    fail++;
                    // 替换发生故障时，旧目标若还在隐藏备份中，保留可恢复状态。
                    receipt.Status = !string.IsNullOrEmpty(receipt.Backup) && Exists(receipt.Backup) ? "PendingBackup" : "Failed";
                    receipt.Error = ex.Message;
                    errors.Add(Path.GetFileName(source ?? "") + "：" + ex.Message);
                    Log.Write("拖放文件失败：" + source + " → " + folder + "：" + ex);
                }
                finally
                {
                    // 每完成一项就落盘：即使下一项失败，已成功的项仍可追踪/撤销。
                    try { WriteHistory(history); }
                    catch (Exception ex)
                    {
                        Log.Write("保存文件移动记录失败: " + ex);
                        Alert(owner, "文件操作记录无法保存：" + ex.Message + "\n请先检查文件是否已移动，再继续操作。", MessageBoxIcon.Warning);
                        stop = true;
                    }
                }
            }
            // 取消剩余项时，未执行的文件也计入“跳过”，并保留历史记录。
            if (batch.Entries.Count < sources.Length)
            {
                for (int i = batch.Entries.Count; i < sources.Length; i++)
                {
                    TransferReceipt remaining = new TransferReceipt();
                    remaining.Source = sources[i]; remaining.Operation = copy ? "Copy" : "Move";
                    remaining.Status = "Skipped"; remaining.Error = "本批次提前取消";
                    batch.Entries.Add(remaining);
                    skipped++;
                }
                try { WriteHistory(history); } catch (Exception ex) { Log.Write("保存剩余跳过记录失败：" + ex.Message); }
            }
            if (sources.Length > 1 || fail > 0 || skipped > 0)
            {
                StringBuilder summary = new StringBuilder();
                summary.Append(copy ? "批量复制结果" : "批量移动结果");
                summary.Append("\n成功：").Append(good).Append("  跳过：").Append(skipped).Append("  失败：").Append(fail);
                if (errors.Count > 0)
                {
                    summary.Append("\n\n失败详情：\n");
                    for (int i = 0; i < errors.Count && i < 6; i++) summary.Append(errors[i]).Append('\n');
                    if (errors.Count > 6) summary.Append("其余请查看文件移动历史。");
                }
                Alert(owner, summary.ToString(), fail == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            return moved;
        }

        /// <summary>撤销最近一次有成功移动的批次，逐条恢复；原位出现新文件时拒绝覆盖。</summary>
        public static List<TransferReceipt> UndoLast(IWin32Window owner)
        {
            List<TransferReceipt> restored = new List<TransferReceipt>();
            TransferHistory history;
            try { history = ReadHistory(); }
            catch (Exception ex) { Alert(owner, ex.Message, MessageBoxIcon.Error); return restored; }
            TransferBatch last = LastUndoable(history);
            if (last == null) { Alert(owner, "没有可撤销的文件移动。", MessageBoxIcon.Information); return restored; }
            List<TransferReceipt> entries = MoveReceipts(last);
            string prompt = "撤销最近一次移动（" + last.When.ToString("yyyy-MM-dd HH:mm:ss") + "）？\n" +
                "准备恢复 " + entries.Count + " 项。\n\n如果原位置已有同名文件，将跳过该项，绝不覆盖。";
            DialogResult confirm = TestSilent ? DialogResult.Yes : (owner == null ?
                MessageBox.Show(prompt, "NewDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) :
                MessageBox.Show(owner, prompt, "NewDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question));
            if (confirm != DialogResult.Yes) return restored;
            int ok = 0, failed = 0;
            List<string> errors = new List<string>();
            bool historyWriteFailed = false;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                historyWriteFailed = false;
                TransferReceipt r = entries[i];
                try
                {
                    bool recoveredPending = false;
                    if (r.Status == "Pending" || r.Status == "PendingBackup")
                    {
                        // 异常中断时，如原文件未移走、目标目录被备份挪空，只需要还原旧目标。
                        if (Exists(r.Source) && !Exists(r.Destination))
                        {
                            if (!string.IsNullOrEmpty(r.Backup) && Exists(r.Backup))
                            {
                                MoveExact(r.Backup, r.Destination, Handle(owner));
                                r.Backup = null;
                            }
                            r.Status = "Undone";
                            ok++;
                            recoveredPending = true;
                        }
                        // 源与目标都存在：不能判定哪个是用户修改过的，拒绝自动覆盖。
                        if (!recoveredPending && Exists(r.Source)) throw new IOException("原位置和目标都存在，请先手动检查，未覆盖任何文件。");
                    }
                    if (!recoveredPending)
                    {
                        if (!Exists(r.Destination)) throw new IOException("移动后的目标已不存在。");
                        if (Exists(r.Source)) throw new IOException("原位置已有同名文件，未覆盖。");
                        if (!Directory.Exists(Path.GetDirectoryName(r.Source))) throw new IOException("原目录不可访问。");
                        MoveExact(r.Destination, r.Source, Handle(owner));
                        r.Status = "Undone";
                        ok++;
                        restored.Add(r);
                        if (!string.IsNullOrEmpty(r.Backup))
                        {
                            try
                            {
                                if (!Exists(r.Backup)) throw new IOException("旧目标备份缺失：" + r.Backup);
                                MoveExact(r.Backup, r.Destination, Handle(owner));
                                r.Backup = null;
                            }
                            catch (Exception ex)
                            {
                                // 新文件已回到来源，旧目标保留在备份里；下次撤销仍可重试恢复。
                                r.Status = "PendingBackup";
                                failed++; errors.Add("旧目标仍在备份中，待恢复：" + ex.Message);
                            }
                        }
                    }
                }
                catch (Exception ex) { failed++; errors.Add(Path.GetFileName(r.Destination ?? "") + "：" + ex.Message); }
                finally
                {
                    try { WriteHistory(history); }
                    catch (Exception ex)
                    {
                        Alert(owner, "撤销历史写入失败：" + ex.Message, MessageBoxIcon.Error);
                        historyWriteFailed = true;
                    }
                }
                // C# 不允许从 finally 跳出循环；在 finally 结束后再安全停止。
                if (historyWriteFailed) break;
            }
            StringBuilder summary = new StringBuilder("已恢复 " + ok + " 项，失败 " + failed + " 项。");
            if (errors.Count > 0)
            {
                summary.Append("\n\n");
                for (int i = 0; i < errors.Count && i < 6; i++) summary.Append(errors[i]).Append('\n');
            }
            Alert(owner, summary.ToString(), failed == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return restored;
        }
    }

    /// <summary>鼠标在快捷方式上停留 350ms 时展示真实目标目录；失效目标展示警告。</summary>
    class DropPathTip : IDisposable
    {
        readonly ToolTip tip = new ToolTip();
        readonly Timer timer = new Timer();
        Control control;
        string currentKey, text;
        Point where;

        public DropPathTip()
        {
            tip.ShowAlways = true;
            timer.Interval = 350;
            timer.Tick += delegate
            {
                timer.Stop();
                if (control != null && !control.IsDisposed && control.IsHandleCreated && !string.IsNullOrEmpty(text))
                    try { tip.Show(text, control, where.X, where.Y + 14, 3000); } catch { }
            };
        }

        public void ShowLater(Control c, string key, string label, Point pt)
        {
            if (string.Equals(currentKey, key, StringComparison.OrdinalIgnoreCase) && text == label) return;
            Hide();
            control = c; currentKey = key; text = label; where = pt;
            timer.Start();
        }

        public void Hide()
        {
            timer.Stop();
            if (control != null && !control.IsDisposed) try { tip.Hide(control); } catch { }
            currentKey = null; text = null; control = null;
        }

        public void Dispose() { Hide(); timer.Dispose(); tip.Dispose(); }
    }

    class TransferHistoryDialog : Form
    {
        readonly DataGridView grid = new DataGridView();
        readonly Button refresh = new Button();
        readonly Label location = new Label();

        public TransferHistoryDialog()
        {
            Text = "NewDesk - 文件移动历史";
            Font = new Font("Microsoft YaHei UI", 9F);
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(950, 490);
            MinimumSize = new Size(700, 320);
            grid.Dock = DockStyle.Fill;
            grid.ReadOnly = true; grid.AllowUserToAddRows = false; grid.AllowUserToDeleteRows = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.MultiSelect = false; grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.RowHeadersVisible = false;
            grid.Columns.Add("time", "时间"); grid.Columns.Add("op", "操作");
            grid.Columns.Add("from", "原位置"); grid.Columns.Add("to", "目标位置");
            grid.Columns.Add("status", "状态");
            grid.Columns[0].FillWeight = 25; grid.Columns[1].FillWeight = 12;
            grid.Columns[2].FillWeight = 65; grid.Columns[3].FillWeight = 65; grid.Columns[4].FillWeight = 12;
            Panel bottom = new Panel(); bottom.Dock = DockStyle.Bottom; bottom.Height = 54;
            refresh.Text = "刷新"; refresh.Location = new Point(12, 10); refresh.Size = new Size(78, 28);
            refresh.Click += delegate { LoadRows(); };
            Button open = new Button(); open.Text = "打开记录文件夹"; open.Location = new Point(105, 10); open.Size = new Size(130, 28);
            open.Click += delegate { try { System.Diagnostics.Process.Start(Path.GetDirectoryName(FileTransfers.HistoryPath)); } catch (Exception ex) { MessageBox.Show(ex.Message, "NewDesk"); } };
            location.Location = new Point(245, 13); location.Size = new Size(650, 25);
            location.Text = FileTransfers.HistoryPath; location.AutoEllipsis = true;
            bottom.Controls.Add(refresh); bottom.Controls.Add(open); bottom.Controls.Add(location);
            Controls.Add(grid); Controls.Add(bottom);
            LoadRows();
        }

        void LoadRows()
        {
            grid.Rows.Clear();
            try
            {
                TransferHistory history = FileTransfers.ReadHistory();
                for (int i = history.Batches.Count - 1; i >= 0; i--)
                {
                    TransferBatch batch = history.Batches[i];
                    for (int j = batch.Entries.Count - 1; j >= 0; j--)
                    {
                        TransferReceipt r = batch.Entries[j];
                        int index = grid.Rows.Add(batch.When.ToString("yyyy-MM-dd HH:mm:ss"), r.Operation == "Move" ? "移动" : "复制", r.Source, r.Destination, State(r.Status));
                        grid.Rows[index].Cells[4].ToolTipText = r.Error ?? "";
                        if (!string.IsNullOrEmpty(r.Backup))
                            grid.Rows[index].Cells[3].ToolTipText = "旧文件的撤销备份：" + r.Backup;
                    }
                }
            }
            catch (Exception ex) { MessageBox.Show("读取移动历史失败：\n" + ex.Message, "NewDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        static string State(string s)
        {
            if (s == "Done") return "成功";
            if (s == "Undone") return "已撤销";
            if (s == "Pending") return "待确认";
            if (s == "PendingBackup") return "备份待恢复";
            if (s == "Skipped") return "已跳过";
            return "失败";
        }
    }
}
