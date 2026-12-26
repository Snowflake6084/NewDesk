using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace NewDesk
{
    /// <summary>
    /// 和系统桌面一样的"原地重命名"：在图标名字的位置出现一个白底编辑框，
    /// 文件名（不含扩展名）预先选中；回车或点别处 = 确定，Esc = 取消；
    /// 输入 \ / : * ? " < > | 时弹出提示并且不接受。
    /// 改名交给系统（IShellFolder.SetNameOf）：重名、扩展名隐藏、"此电脑""回收站"改名等都和资源管理器一样处理。
    /// </summary>
    class InlineRename : Form
    {
        [DllImport("shell32.dll")] static extern IntPtr ILClone(IntPtr pidl);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrRetToBufW(IntPtr pstr, IntPtr pidl, StringBuilder buf, int cch);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        const uint SHGDN_INFOLDER = 0x1, SHGDN_FOREDITING = 0x1000, SHGDN_FORPARSING = 0x8000;
        static InlineRename current;

        readonly IShellFolder parent;
        IntPtr child;
        readonly IntPtr ownerHandle;
        readonly Action<string> done;
        readonly TextBox box;
        readonly ToolTip tip = new ToolTip();
        readonly string original;
        readonly int minWidth, centerX, top, maxBottom;
        bool finished;

        /// <summary>
        /// 开始重命名。labelRect：名字所在的位置（屏幕坐标）。
        /// done：改名成功后回调新的完整路径（解析名）；取消或失败时不回调。
        /// </summary>
        public static void Begin(IWin32Window owner, Rectangle labelRect, IShellFolder parent, IntPtr childPidl, Action<string> done)
        {
            if (current != null && !current.IsDisposed) current.Commit();
            string name = NameOf(parent, childPidl, SHGDN_INFOLDER | SHGDN_FOREDITING);
            if (name == null) return;
            InlineRename r = new InlineRename(owner, labelRect, parent, childPidl, name, done);
            current = r;
            r.Show(owner);
            r.Activate();
            r.box.Focus();
        }

        public static bool Active { get { return current != null && !current.IsDisposed; } }

        InlineRename(IWin32Window owner, Rectangle labelRect, IShellFolder parent, IntPtr childPidl, string name, Action<string> done)
        {
            this.parent = parent;
            child = ILClone(childPidl);
            ownerHandle = owner.Handle;
            this.done = done;
            original = name;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = SystemColors.Window;

            box = new TextBox();
            box.Multiline = true;
            box.WordWrap = true;
            box.AcceptsReturn = false;
            box.ScrollBars = ScrollBars.None;
            box.BorderStyle = BorderStyle.FixedSingle;
            box.TextAlign = HorizontalAlignment.Center;
            try { box.Font = SystemFonts.IconTitleFont; } catch { }
            box.Text = name;
            box.Dock = DockStyle.Fill;
            Controls.Add(box);

            minWidth = Math.Max(labelRect.Width + 8, 40);
            centerX = labelRect.X + labelRect.Width / 2;
            top = labelRect.Y - 2;
            maxBottom = Screen.FromRectangle(labelRect).WorkingArea.Bottom;
            FitSize();

            // 和资源管理器一样：显示了扩展名的文件，只选中扩展名前面的部分
            int dot = name.LastIndexOf('.');
            bool isFolder = false;
            uint attr = 0x20000000; // SFGAO_FOLDER
            try { parent.GetAttributesOf(1, new IntPtr[] { child }, ref attr); isFolder = (attr & 0x20000000) != 0; } catch { }
            if (!isFolder && dot > 0) box.Select(0, dot); else box.SelectAll();

            box.TextChanged += delegate { FitSize(); };
            box.KeyDown += OnKeyDown;
            box.KeyPress += OnKeyPress;
            Deactivate += delegate { if (!finished && IsHandleCreated && !IsDisposed) BeginInvoke((MethodInvoker)delegate { if (!IsDisposed) Commit(); }); };
        }

        protected override bool ShowWithoutActivation { get { return false; } }

        /// <summary>编辑框随文字变高（和系统一样往下长），宽度至少是名字区域的宽度</summary>
        void FitSize()
        {
            int w = minWidth;
            Size one = TextRenderer.MeasureText(box.Text.Length == 0 ? " " : box.Text, box.Font, new Size(w - 6, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix);
            int lineH = TextRenderer.MeasureText("国Ag", box.Font).Height;
            int h = Math.Max(lineH, one.Height) + 6;
            if (top + h > maxBottom) h = Math.Max(lineH + 6, maxBottom - top);
            Bounds = new Rectangle(centerX - w / 2, top, w, h);
        }

        void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Commit(); }
            else if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Cancel(); }
            else if (e.KeyCode == Keys.A && e.Control) { e.SuppressKeyPress = true; box.SelectAll(); }
        }

        void OnKeyPress(object sender, KeyPressEventArgs e)
        {
            if ("\\/:*?\"<>|".IndexOf(e.KeyChar) < 0) return;
            e.Handled = true;
            System.Media.SystemSounds.Beep.Play();
            tip.ToolTipTitle = "";
            tip.IsBalloon = true;
            tip.Show(T.S("renameBadName"), box, box.Width / 2, box.Height, 3000);
        }

        void Cancel()
        {
            if (finished) return;
            finished = true;
            Close();
        }

        void Commit()
        {
            if (finished) return;
            finished = true;
            string s = box.Text.Replace("\r", "").Replace("\n", "").Trim();
            Hide();
            string result = null;
            if (s.Length > 0 && s != original)
            {
                try
                {
                    IntPtr newPidl;
                    // 交给系统改名（重名会弹出系统的提示）
                    int hr = parent.SetNameOf(ownerHandle, child, s, SHGDN_INFOLDER | SHGDN_FOREDITING, out newPidl);
                    if (hr == 0)
                    {
                        if (newPidl != IntPtr.Zero)
                        {
                            result = NameOf(parent, newPidl, SHGDN_FORPARSING);
                            Marshal.FreeCoTaskMem(newPidl);
                        }
                        else result = "";
                    }
                }
                catch (Exception ex) { Log.Write("重命名失败: " + ex.Message); }
            }
            Close();
            if (result != null && done != null) done(result);
        }

        static string NameOf(IShellFolder f, IntPtr pidl, uint flags)
        {
            IntPtr strret = Marshal.AllocCoTaskMem(1024);
            try
            {
                if (f.GetDisplayNameOf(pidl, flags, strret) != 0) return null;
                StringBuilder sb = new StringBuilder(1024);
                if (StrRetToBufW(strret, pidl, sb, sb.Capacity) != 0) return null;
                return sb.ToString();
            }
            catch { return null; }
            finally { Marshal.FreeCoTaskMem(strret); }
        }

        protected override void Dispose(bool disposing)
        {
            if (child != IntPtr.Zero) { Marshal.FreeCoTaskMem(child); child = IntPtr.Zero; }
            if (ownedParent != IntPtr.Zero) { Marshal.Release(ownedParent); ownedParent = IntPtr.Zero; }
            if (ownedPidl != IntPtr.Zero) { Marshal.FreeCoTaskMem(ownedPidl); ownedPidl = IntPtr.Zero; }
            if (disposing) tip.Dispose();
            if (current == this) current = null;
            base.Dispose(disposing);
        }

        // ---------- 按路径（格子里的项目） ----------

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
        [DllImport("shell32.dll")]
        static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

        IntPtr ownedPidl = IntPtr.Zero, ownedParent = IntPtr.Zero;

        public static void BeginForPath(IWin32Window owner, Rectangle labelRect, string path, Action<string> done)
        {
            IntPtr pidl, parentPtr, last;
            uint a;
            if (SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out a) != 0 || pidl == IntPtr.Zero) return;
            Guid iid = typeof(IShellFolder).GUID;
            if (SHBindToParent(pidl, ref iid, out parentPtr, out last) != 0 || parentPtr == IntPtr.Zero) { Marshal.FreeCoTaskMem(pidl); return; }
            IShellFolder parent = (IShellFolder)Marshal.GetObjectForIUnknown(parentPtr);
            Begin(owner, labelRect, parent, last, done);
            if (current != null && current.parent == parent) { current.ownedPidl = pidl; current.ownedParent = parentPtr; }
            else { Marshal.Release(parentPtr); Marshal.FreeCoTaskMem(pidl); }
        }
    }
}
