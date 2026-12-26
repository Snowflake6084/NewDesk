using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace NewDesk
{
    static class Program
    {
        public const string Version = "1.4.3";
        public const string SingleInstanceName = "newDesk_SingleInstance_5C1A3E";
        public const string ShowTrayEventName = "newDesk_ShowTray_5C1A3E";

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 1 && args[0] == "--watchdog")
            {
                int pid;
                if (int.TryParse(args[1], out pid)) Watchdog.Run(pid);
                return;
            }
            if (args.Length > 0 && args[0] == "--selftest")
            {
                Environment.ExitCode = SelfTest.Run();
                return;
            }

#if PREVIEW
            if (args.Length > 1 && args[0] == "--preview")
            {
                Preview.Make(args[1]);
                return;
            }
#endif

            bool created;
            using (Mutex mutex = new Mutex(true, SingleInstanceName, out created))
            {
                if (!created)
                {
                    // 已经在运行：通知它把托盘图标显示出来（托盘被隐藏时靠这个找回来）
                    try
                    {
                        EventWaitHandle ev;
                        if (EventWaitHandle.TryOpenExisting(ShowTrayEventName, out ev)) { ev.Set(); ev.Dispose(); return; }
                    }
                    catch { }
                    try { T.Set(AppConfig.Load(Paths.ConfigFile).Language); } catch { }
                    MessageBox.Show(T.S("alreadyRunning"), "NewDesk");
                    return;
                }
                if (Controller.DeskFenceRunning())
                {
                    try { T.Set(AppConfig.Load(Paths.ConfigFile).Language); } catch { }
                    MessageBox.Show(T.S("deskFenceRunning"), "NewDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                try { Native.SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log.Write("未处理异常: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Log.Write("严重错误: " + e.ExceptionObject); };
                Application.Run(new Controller());
            }
        }
    }

    class InputDialog : Form
    {
        TextBox box;

        InputDialog(string prompt, string value)
        {
            Text = "NewDesk";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9f);
            ClientSize = new Size(300, 108);

            Label lb = new Label();
            lb.Text = prompt; lb.AutoSize = true; lb.Location = new Point(12, 12);
            box = new TextBox();
            box.Text = value; box.Location = new Point(12, 36); box.Width = 276;
            Button ok = new Button();
            ok.Text = T.S("ok"); ok.DialogResult = DialogResult.OK; ok.Location = new Point(132, 72); ok.Width = 75;
            Button cancel = new Button();
            cancel.Text = T.S("cancel"); cancel.DialogResult = DialogResult.Cancel; cancel.Location = new Point(213, 72); cancel.Width = 75;
            Controls.Add(lb); Controls.Add(box); Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;
            Shown += delegate { Activate(); box.Focus(); box.SelectAll(); };
        }

        public static string Ask(string prompt, string value, Point at)
        {
            using (InputDialog d = new InputDialog(prompt, value))
            {
                d.StartPosition = FormStartPosition.Manual;
                Rectangle wa = Screen.FromPoint(at).WorkingArea;
                int x = Math.Min(Math.Max(wa.X, at.X), wa.Right - d.Width);
                int y = Math.Min(Math.Max(wa.Y, at.Y), wa.Bottom - d.Height);
                d.Location = new Point(x, y);
                return d.ShowDialog() == DialogResult.OK ? d.box.Text : null;
            }
        }
    }

#if PREVIEW
    static class Preview
    {
        public static void Make(string outFile)
        {
            AppConfig cfg = new AppConfig();
            float sc = 1f;
            Controller app = new Controller(cfg, sc);
            string[] names = { "笔记.md", "待办.md", "草稿.txt", "表格.xlsx", "会议记录.txt", "一个特别特别长的文件名用来测试换行.txt", "聊天.lnk", "编辑器.lnk", "丢失的文件.xlsx" };
            FenceData a = new FenceData(); a.Title = "desktop"; a.W = 200; a.H = 300; a.ListMode = true;
            FenceData b = new FenceData(); b.Title = "exe"; b.W = 300; b.H = 300; b.ListMode = false;
            FenceData c = new FenceData(); c.Title = "空格子"; c.W = 220; c.H = 160;
            FenceData d = new FenceData(); d.Title = "折叠的格子"; d.W = 220; d.H = 160; d.Collapsed = true; d.Locked = true;
            foreach (string n in names)
            {
                ItemData x = new ItemData(); x.Path = "/tmp/pv/" + n; a.Items.Add(x);
                ItemData y = new ItemData(); y.Path = "/tmp/pv/" + n; b.Items.Add(y);
            }
            cfg.Fences.Add(a); cfg.Fences.Add(b); cfg.Fences.Add(c); cfg.Fences.Add(d);
            Directory.CreateDirectory("/tmp/pv");
            foreach (string n in names) if (n != "丢失的文件.xlsx") File.WriteAllText("/tmp/pv/" + n, "x");

            using (Bitmap canvas = new Bitmap(980, 360))
            using (Graphics g = Graphics.FromImage(canvas))
            {
                using (System.Drawing.Drawing2D.LinearGradientBrush br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 980, 360), Color.FromArgb(70, 110, 60), Color.FromArgb(150, 160, 170), 90f))
                    g.FillRectangle(br, 0, 0, 980, 360);
                using (Brush w = new SolidBrush(Color.FromArgb(240, 240, 240))) g.FillRectangle(w, 0, 0, 980, 60);
                int x = 10;
                int[] hov = { 2, 4, -1, -1 };
                int[] drop = { -1, -1, 0, -1 };
                for (int i = 0; i < 4; i++)
                {
                    FenceForm f = new FenceForm(app, cfg.Fences[i]);
                    using (Bitmap bm = f.Preview(hov[i], drop[i])) { g.DrawImage(bm, x, 20); x += bm.Width + 15; }
                    bool[] tf = f.TruncatedFlags();
                    for (int k = 0; k < tf.Length; k++) Console.WriteLine("fence" + i + (cfg.Fences[i].ListMode ? "(列表) " : "(图标) ") + DesktopHelper.DisplayName(cfg.Fences[i].Items[k].Path) + " => " + (tf[k] ? "显示全名提示" : "完整显示"));
                }
                canvas.Save(outFile, System.Drawing.Imaging.ImageFormat.Png);
            }
            // 自绘桌面图标层
            {
                string[] dn = { "此电脑", "回收站", "工作文件夹", "一个特别特别长的文件名用来测试选中时完整显示.docx", "报表.xlsx", "照片.jpg", "说明.txt", "新建文件夹", "笔记.md", "Project Plan Final Version 2.pptx" };
                Rectangle fence = new Rectangle(70, 0, 300, 260);
                using (Bitmap surf = SurfaceForm.PreviewSurface(app, 900, 560, dn, fence))
                using (Bitmap bg = new Bitmap(900, 560))
                using (Graphics g = Graphics.FromImage(bg))
                {
                    using (System.Drawing.Drawing2D.LinearGradientBrush br = new System.Drawing.Drawing2D.LinearGradientBrush(new Rectangle(0, 0, 900, 560), Color.FromArgb(40, 90, 150), Color.FromArgb(200, 210, 220), 60f))
                        g.FillRectangle(br, 0, 0, 900, 560);
                    using (Pen p = new Pen(Color.Yellow, 2)) g.DrawRectangle(p, fence);
                    g.DrawImage(surf, 0, 0);
                    bg.Save(outFile + ".surface.png", System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            foreach (string lc in new string[] { "zh", "en", "ja" })
            {
                T.Set(lc);
                using (TextStyleDialog td = new TextStyleDialog(app, null))
                {
                    td.CreateControl();
                    foreach (Control ctl in td.Controls) Console.WriteLine("TS " + lc + " " + ctl.GetType().Name + " '" + ctl.Text + "' x=" + ctl.Left + " y=" + ctl.Top + " w=" + ctl.Width + " h=" + ctl.Height + " right=" + ctl.Right + " / client " + td.ClientSize.Width + "x" + td.ClientSize.Height);
                }
                using (TextStyleDialog td = new TextStyleDialog(app, null))
                using (Bitmap bm = new Bitmap(td.Width, td.Height)) { td.DrawToBitmap(bm, new Rectangle(0, 0, td.Width, td.Height)); bm.Save(outFile + ".text." + lc + ".png"); }
            }
            foreach (string lc in new string[] { "zh", "en", "ja" })
            {
                T.Set(lc);
                using (OpacityDialog od = new OpacityDialog(app))
                {
                    foreach (Control ctl in od.Controls) Console.WriteLine(lc + " " + ctl.GetType().Name + " '" + ctl.Text + "' x=" + ctl.Left + " w=" + ctl.Width + " right=" + ctl.Right + " / client " + od.ClientSize.Width);
                    using (Bitmap bm = new Bitmap(od.Width, od.Height)) { od.DrawToBitmap(bm, new Rectangle(0, 0, od.Width, od.Height)); bm.Save(outFile + "." + lc + ".png"); }
                }
            }
        }
    }

#endif

    /// <summary>不依赖 Win32 的逻辑自测：NewDesk.exe --selftest</summary>
    static class SelfTest
    {
        static int fails;

        static void Check(bool ok, string name)
        {
            Console.WriteLine((ok ? "  通过  " : "  失败  ") + name);
            if (!ok) fails++;
        }

        public static int Run()
        {
            fails = 0;
            Console.WriteLine("NewDesk 自测");

            // 1. 配置保存/读取
            string dir = Path.Combine(Path.GetTempPath(), "newdesk_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "config.xml");
            AppConfig c = new AppConfig();
            c.BgAlphaPercent = 60;
            c.Language = "ja";
            c.AllAlphaPercent = 80;
            c.HideTray = true;
            FenceData f = new FenceData();
            f.Title = "测试 格子<&>";
            f.X = -1500; f.Y = 20; f.W = 333; f.H = 444; f.Locked = true; f.ListMode = true; f.Collapsed = true;
            ItemData a = new ItemData(); a.Path = Path.Combine(dir, "a.txt"); a.HiddenByUs = true; a.AddedSystem = true;
            ItemData b = new ItemData(); b.Path = Path.Combine(dir, "文件夹 b");
            f.Items.Add(a); f.Items.Add(b);
            c.Fences.Add(f);
            c.Save(file);
            c.Save(file); // 第二次走替换路径
            AppConfig c2 = AppConfig.Load(file);
            Check(c2.BgAlphaPercent == 60 && c2.Fences.Count == 1, "配置读写：基本字段");
            Check(c2.Language == "ja" && c2.AllAlphaPercent == 80, "配置读写：语言和整体透明度");
            Check(c2.HideTray, "配置读写：隐藏托盘");
            string savedText = File.ReadAllText(file);
            Check(savedText.Contains("<!--") && savedText.Contains(Storage.Root) && savedText.StartsWith("<?xml") && savedText.Contains("encoding=\"utf-8\""), "配置文件：开头有存放位置说明");
            FenceData f2 = c2.Fences[0];
            Check(f2.Title == f.Title && f2.X == -1500 && f2.W == 333 && f2.H == 444, "配置读写：位置/名称(含特殊字符)");
            Check(f2.Locked && f2.ListMode && f2.Collapsed && f2.Id == f.Id, "配置读写：锁定/模式/折叠/Id");
            Check(f2.Items[0].AddedSystem && !f2.Items[1].AddedSystem, "配置读写：系统属性标记");
            Check(f2.Items.Count == 2 && f2.Items[0].HiddenByUs && !f2.Items[1].HiddenByUs && f2.Items[1].Path == b.Path, "配置读写：项目");
            File.WriteAllText(file, "<<<坏文件");
            AppConfig c3 = AppConfig.Load(file);
            Check(c3 != null && c3.Fences.Count == 0, "损坏的配置文件不会崩溃");
            Check(Directory.GetFiles(dir, "config.xml.bad_*").Length == 1, "损坏的配置被备份");

            // 2. 排序移动
            FenceData m = new FenceData();
            foreach (string s in new string[] { "0", "1", "2", "3" }) { ItemData it = new ItemData(); it.Path = Path.Combine(dir, s); m.Items.Add(it); }
            m.MoveItem(0, 3);
            Check(Names(m) == "1,2,0,3", "移动：0 插到 3 之前");
            m.MoveItem(3, 0);
            Check(Names(m) == "3,1,2,0", "移动：末尾移到开头");
            m.MoveItem(1, 4);
            Check(Names(m) == "3,2,0,1", "移动：移到末尾");
            m.MoveItem(2, 2);
            Check(Names(m) == "3,2,0,1", "移动：原地不变");
            Check(m.IndexOf(Path.Combine(dir, "0").ToUpperInvariant()) == 2, "查找：路径不区分大小写");

            // 3. 名称显示
            Check(DesktopHelper.DisplayName(@"C:\Users\x\Desktop\聊天.lnk") == "聊天" || Path.DirectorySeparatorChar != '\\', "名称：快捷方式去掉 .lnk");
            Check(DesktopHelper.DisplayName(Path.Combine(dir, "表格.xlsx")) == "表格.xlsx", "名称：普通文件保留扩展名");
            Check(DesktopHelper.DisplayName(Path.Combine(dir, "网站.url")) == "网站", "名称：.url 去掉扩展名");
            Check(DesktopHelper.SamePath(dir + Path.DirectorySeparatorChar, dir), "路径比较：末尾斜杠");

            // 4. 隐藏属性（Linux 下 mono 只是模拟，不报错即可）
            string tf = Path.Combine(dir, "h.txt");
            File.WriteAllText(tf, "x");
            bool r1 = DesktopHelper.SetHidden(tf, true);
            bool r2 = DesktopHelper.SetHidden(tf, true);
            if (Path.DirectorySeparatorChar == '\\') Check(r1 && !r2 && DesktopHelper.IsHidden(tf) && DesktopHelper.SetHidden(tf, false) && !DesktopHelper.IsHidden(tf), "隐藏：设置/重复/取消");

            // 5. 布局
            FenceLayout L = new FenceLayout();
            L.S = 1f; L.Width = 300; L.Height = 320; L.Count = 10; L.ListMode = false;
            Check(L.Cols == 3, "布局：300 宽图标模式 3 列 (实际 " + L.Cols + ")");
            Rectangle r0 = L.ItemRect(0), r4 = L.ItemRect(4);
            Check(L.HitItem(Center(r0)) == 0 && L.HitItem(Center(r4)) == 4, "布局：点中图标");
            Check(L.HitItem(new Point(150, 10)) == -1, "布局：标题栏不算点中项目");
            Check(L.ContentHeight > L.Content.Height && L.MaxScroll > 0, "布局：10 个图标需要滚动");
            L.Scroll = 99999; L.ClampScroll();
            Check(L.Scroll == L.MaxScroll, "布局：滚动不越界");
            Rectangle last = L.ItemRect(9);
            Check(last.Bottom <= L.Content.Bottom + L.R(4) && last.Bottom > L.Content.Top, "布局：滚到底最后一个可见");
            L.Scroll = 0;
            Check(L.InsertIndex(new Point(r0.Left + 2, r0.Top + 5)) == 0, "拖放：放在第一个左边 → 0");
            Check(L.InsertIndex(new Point(r0.Right - 2, r0.Top + 5)) == 1, "拖放：放在第一个右半边 → 1");
            Check(L.InsertIndex(new Point(150, 5000)) == 10, "拖放：拖到最下面 → 末尾");
            Rectangle mk = L.InsertMarker(10);
            Check(mk.Width > 0 && mk.Height > 0, "拖放：末尾指示线有效");
            L.ListMode = true;
            Check(L.Cols == 1 && L.ItemRect(1).Y - L.ItemRect(0).Y == L.RowH, "布局：列表模式单列");
            Check(L.InsertIndex(new Point(50, L.Content.Top + L.RowH * 3 + 2)) == 3, "拖放：列表模式插入位置");
            L.S = 1.5f;
            Check(L.TitleH == 45 && L.RowH == 39, "布局：150% 缩放");
            L.Width = 50; L.Height = 30; L.S = 1f; L.Count = 0;
            Check(L.Content.Width >= 1 && L.Content.Height >= 1 && L.MaxScroll == 0, "布局：极小尺寸不出负数");

            // 7. 收纳 / 放回（移动文件）
            string desk = Path.Combine(dir, "桌面");
            string store = Path.Combine(dir, "store");
            Directory.CreateDirectory(desk);
            Storage.Root = store;
            string fa = Path.Combine(desk, "report.xlsx");
            File.WriteAllText(fa, "内容A");
            string fd = Path.Combine(desk, "文件夹 X");
            Directory.CreateDirectory(fd);
            File.WriteAllText(Path.Combine(fd, "inner.txt"), "in");
            ItemData ia = new ItemData(); ia.Path = fa;
            ItemData idd = new ItemData(); idd.Path = fd;
            Check(Storage.Collect(ia) == null && !File.Exists(fa) && ia.IsStored() && File.ReadAllText(ia.CurrentPath()) == "内容A", "收纳文件：桌面上消失，内容不变");
            Check(Path.GetFileName(ia.StoredPath) == "report.xlsx", "收纳文件：保留原文件名");
            Check(Storage.Collect(idd) == null && !Directory.Exists(fd) && File.Exists(Path.Combine(idd.CurrentPath(), "inner.txt")), "收纳文件夹：整个文件夹移走");
            Check(Storage.Collect(ia) == null && ia.IsStored(), "重复收纳不出错");
            File.WriteAllText(ia.CurrentPath(), "改过的内容");
            AppConfig sc = new AppConfig();
            FenceData sf = new FenceData(); sf.Items.Add(ia); sf.Items.Add(idd); sc.Fences.Add(sf);
            List<string> sfail = Storage.RestoreAll(sc);
            Check(sfail.Count == 0 && File.ReadAllText(fa) == "改过的内容" && Directory.Exists(fd) && !ia.IsStored() && ia.StoredPath == null, "全部放回：文件和修改都回到桌面");
            Check(Directory.GetFileSystemEntries(store).Length == 0, "放回后存放目录清空");
            Storage.Collect(ia);
            File.WriteAllText(fa, "桌面上新建的同名文件");
            Check(Storage.Restore(ia) == null && File.Exists(Path.Combine(desk, "report (2).xlsx")) && ia.Path.EndsWith("report (2).xlsx")
                  && File.ReadAllText(fa) == "桌面上新建的同名文件", "放回时同名：自动改成 (2)，不覆盖");
            ItemData gone = new ItemData(); gone.Path = Path.Combine(desk, "不存在.txt");
            Check(Storage.Collect(gone) != null && !gone.IsStored() && gone.CurrentPath() == gone.Path, "收纳不存在的文件：报错不崩溃");
            ItemData lost = new ItemData(); lost.Path = Path.Combine(desk, "a.txt"); lost.StoredPath = Path.Combine(store, "x", "a.txt");
            Check(Storage.Restore(lost) == null && lost.StoredPath == null, "存放文件丢失：记录自动清掉");
            AppConfig cx = new AppConfig();
            Check(cx.CleanExit, "新配置默认已正常退出");
            FenceData rf = new FenceData(); ItemData ri = new ItemData(); ri.Path = "p"; ri.StoredPath = "q"; rf.Items.Add(ri); cx.Fences.Add(rf); cx.CleanExit = false;
            cx.Save(file);
            AppConfig cy = AppConfig.Load(file);
            Check(!cy.CleanExit && cy.Fences[0].Items[0].StoredPath == "q", "配置读写：收纳位置和退出状态");

            // 12. 屏幕变化时不改保存的位置
            {
                Rectangle big = new Rectangle(0, 0, 1920, 1040), small = new Rectangle(0, 0, 1024, 728);
                Rectangle fA = new Rectangle(1500, 100, 300, 400), fB = new Rectangle(1500, 600, 300, 300), fC = new Rectangle(100, 100, 300, 400);
                Check(Placement.Compute(fA, new Rectangle[] { big }, big, 30, 60) == fA, "布局：屏幕正常时就在保存的位置");
                Rectangle a1 = Placement.Compute(fA, new Rectangle[] { small }, small, 30, 60);
                Rectangle b1 = Placement.Compute(fB, new Rectangle[] { small }, small, 30, 60);
                Check(small.Contains(new Point(a1.X + 10, a1.Y + 10)) && a1.Size == fA.Size, "布局：屏幕变小时临时挪进屏幕，大小不变");
                Check(a1.Location != b1.Location, "布局：屏幕变小时多个格子不会叠在同一个位置");
                Check(Placement.Compute(fC, new Rectangle[] { small }, small, 30, 60) == fC, "布局：本来就在小屏范围内的格子不动");
                Check(Placement.Compute(fA, new Rectangle[] { big }, big, 30, 60) == fA, "布局：屏幕恢复后回到原位");
                Rectangle two = new Rectangle(1920, 0, 1920, 1040);
                Rectangle fD = new Rectangle(2500, 200, 300, 300);
                Check(Placement.Compute(fD, new Rectangle[] { big, two }, big, 30, 60) == fD, "布局：副屏上的格子在副屏还在时不动");
                Check(big.Contains(Placement.Compute(fD, new Rectangle[] { big }, big, 30, 60).Location), "布局：拔掉副屏时临时挪到主屏");
            }

            // 14. 桌面图标网格（NewDesk 自己画桌面图标）
            {
                Rectangle wa = new Rectangle(0, 0, 1920, 1040);
                DesktopGrid g0 = new DesktopGrid(new Point(2, 2), new Size(80, 100), new Rectangle[] { wa }, null);
                Check(g0.CellAt(new Point(2, 2)) == new Point(0, 0) && g0.CellAt(new Point(81, 101)) == new Point(0, 0) && g0.CellAt(new Point(82, 102)) == new Point(1, 1), "网格：点落在正确的格子");
                Check(g0.CellAt(new Point(-5, -5)) == new Point(-1, -1), "网格：原点左上方是负数格子");
                Check(g0.CellAt(new Point(g0.CellRect(new Point(5, 3)).X + 40, g0.CellRect(new Point(5, 3)).Y + 50)) == new Point(5, 3), "网格：格子中心算回同一格");
                Check(g0.OnScreen(new Point(0, 0)) && !g0.OnScreen(new Point(0, 10)) && !g0.OnScreen(new Point(-1, 0)), "网格：超出屏幕的格子不可用");
                HashSet<Point> occ = new HashSet<Point>();
                Check(g0.FirstFree(occ) == new Point(0, 0), "网格：第一个空格在左上角");
                occ.Add(new Point(0, 0)); occ.Add(new Point(0, 1));
                Check(g0.FirstFree(occ) == new Point(0, 2), "网格：先往下排（和系统桌面一样）");
                Check(g0.NearestFree(new Point(0, 0), occ) == new Point(1, 0), "网格：就近找空格");
                // 被格子（围栏）挡住
                DesktopGrid g1 = new DesktopGrid(new Point(2, 2), new Size(80, 100), new Rectangle[] { wa }, new Rectangle[] { new Rectangle(0, 0, 170, 215) });
                Check(!g1.Usable(new Point(0, 0)) && !g1.Usable(new Point(1, 1)) && g1.Usable(new Point(2, 0)) && g1.Usable(new Point(0, 2)), "网格：被格子挡住的位置不可用");
                Check(g1.Usable(new Point(2, 2)), "网格：只压到一点边的不算挡住");
                Dictionary<string, Point> sv = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
                sv["a"] = new Point(0, 0); sv["b"] = new Point(5, 5); sv["c"] = new Point(5, 5);
                Dictionary<string, Point> ar = g1.Arrange(new List<string> { "a", "b", "c", "d" }, sv);
                Check(ar["b"] == new Point(5, 5), "网格：保存的位置能用就用");
                Check(ar["c"] != new Point(5, 5) && Math.Abs(ar["c"].X - 5) <= 1 && Math.Abs(ar["c"].Y - 5) <= 1, "网格：位置重复的放到旁边");
                Check(g1.Usable(ar["a"]) && sv["a"] == new Point(0, 0), "网格：被格子挡住的临时挪开，保存的位置不变");
                Check(g1.Usable(ar["d"]) && ar["d"] != ar["a"] && ar["d"] != ar["b"] && ar["d"] != ar["c"], "网格：新图标放到空位");
                HashSet<Point> uniq = new HashSet<Point>(ar.Values);
                Check(uniq.Count == 4, "网格：不会两个图标叠在一起");
                // 副屏在主屏左边
                Rectangle left = new Rectangle(-1280, 0, 1280, 1000);
                DesktopGrid g2 = new DesktopGrid(new Point(2, 2), new Size(80, 100), new Rectangle[] { wa, left }, null);
                Check(g2.Usable(new Point(-3, 2)) && g2.OnScreen(g2.CellAt(new Point(-600, 500))), "网格：左边副屏上的格子可用");
                // 主屏满了去副屏
                HashSet<Point> full = new HashSet<Point>();
                for (int gx = 0; gx < 24; gx++) for (int gy = 0; gy < 11; gy++) full.Add(new Point(gx, gy));
                Point spill = g2.FirstFree(full);
                Check(spill.X < 0 && g2.Usable(spill), "网格：主屏放满了放到副屏");
                // 保存的坐标（格子中心）读回同一格
                Rectangle cr = g0.CellRect(new Point(7, 4));
                Check(g0.CellAt(new Point(cr.X + cr.Width / 2, cr.Y + cr.Height / 2)) == new Point(7, 4), "网格：保存的位置读回同一格");
            }

            // 15. 按系统桌面原来的网格（间距、起点）导入图标位置
            {
                Rectangle pa = new Rectangle(0, 0, 1920, 1040);
                Dictionary<string, Point> nat = new Dictionary<string, Point>();
                int[,] pos = { { 0, 0 }, { 0, 1 }, { 0, 2 }, { 0, 3 }, { 1, 0 }, { 3, 5 }, { 7, 2 }, { 12, 9 } };
                for (int i = 0; i < pos.GetLength(0); i++) nat["k" + i] = new Point(8 + pos[i, 0] * 76, 3 + pos[i, 1] * 102);
                Size cell; Point off;
                SurfaceForm.DeriveGrid(nat, new Size(75, 75), pa, new Size(70, 95), out cell, out off);
                Check(cell == new Size(76, 102), "导入：间距和系统桌面一样（" + cell.Width + "x" + cell.Height + "）");
                Check(off == new Point(8, 3), "导入：起点和系统桌面一样（" + off.X + "," + off.Y + "）");
                DesktopGrid ng = new DesktopGrid(new Point(pa.X + off.X, pa.Y + off.Y), cell, new Rectangle[] { pa }, null);
                bool same = true;
                for (int i = 0; i < pos.GetLength(0); i++)
                {
                    Point p = nat["k" + i];
                    if (ng.CellAt(new Point(p.X + cell.Width / 4, p.Y + cell.Height / 4)) != new Point(pos[i, 0], pos[i, 1])) same = false;
                    if (ng.CellRect(new Point(pos[i, 0], pos[i, 1])).Location != p) same = false;
                }
                Check(same, "导入：每个图标都在原来的位置");
                Dictionary<string, Point> one = new Dictionary<string, Point>(); one["a"] = new Point(10, 10);
                SurfaceForm.DeriveGrid(one, new Size(80, 110), pa, new Size(70, 95), out cell, out off);
                Check(cell == new Size(80, 110), "导入：只有一个图标时用系统报告的间距");
                SurfaceForm.DeriveGrid(new Dictionary<string, Point>(), Size.Empty, pa, new Size(70, 95), out cell, out off);
                Check(cell == new Size(70, 95), "导入：什么都读不到时用默认间距");
            }

            // 16. DeskFence 的配置能直接读（格子、文件、布局）
            {
                string df = Path.Combine(dir, "deskfence_config.xml");
                File.WriteAllText(df, "<?xml version=\"1.0\" encoding=\"utf-8\"?><AppConfig><BgAlphaPercent>40</BgAlphaPercent><Language>zh</Language><HideTray>true</HideTray>" +
                    "<Fences><FenceData><Id>f1</Id><Title>工作</Title><X>100</X><Y>120</Y><W>300</W><H>320</H><Items><ItemData><Path>C:\\Desk\\a.txt</Path></ItemData></Items></FenceData></Fences>" +
                    "<Layouts><LayoutSnapshot><Name>家里</Name><Time>2026-10-01T10:00:00</Time><Auto>false</Auto><Fences><FencePos><Id>f1</Id><X>5</X><Y>6</Y><W>300</W><H>320</H></FencePos></Fences></LayoutSnapshot>" +
                    "<LayoutSnapshot><Name></Name><Time>2026-10-02T10:00:00</Time><Auto>true</Auto><Fences/></LayoutSnapshot></Layouts></AppConfig>");
                AppConfig dc = AppConfig.Load(df);
                Check(dc.Fences.Count == 1 && dc.Fences[0].Title == "工作" && dc.Fences[0].Items.Count == 1 && dc.Fences[0].X == 100, "DeskFence 导入：格子和里面的文件");
                Check(dc.Layouts.Count == 2 && dc.Layouts[0].Name == "家里" && dc.Layouts[0].Fences[0].X == 5 && dc.Layouts[1].Auto, "DeskFence 导入：保存的布局和自动备份");
                Check(dc.BgAlphaPercent == 40 && dc.Language == "zh" && dc.HideTray, "DeskFence 导入：透明度、语言、托盘设置");
                Check(dc.Icons != null && dc.Icons.Count == 0 && dc.GridCellW == 0, "DeskFence 导入：桌面网格从系统桌面重新读取");
            }

            // 17. 桌面上只显示桌面文件夹里的东西（不显示挂在桌面命名空间里的别处文件夹）
            {
                char ds = Path.DirectorySeparatorChar;
                string dk = ds + "u" + ds + "Desktop";
                Check(DesktopItems.IsDirectChildOf(dk + ds + "a.txt", dk), "桌面项目：桌面上的文件显示");
                Check(DesktopItems.IsDirectChildOf(dk + ds + "文件夹" + ds, dk), "桌面项目：桌面上的文件夹显示");
                Check(!DesktopItems.IsDirectChildOf(ds + "u" + ds + "Creative Cloud Files", dk), "桌面项目：别处的文件夹（云盘入口）不显示");
                Check(!DesktopItems.IsDirectChildOf(dk + ds + "sub" + ds + "b.txt", dk), "桌面项目：桌面子文件夹里的文件不显示");
                Check(!DesktopItems.IsDirectChildOf(dk + "2" + ds + "c.txt", dk), "桌面项目：名字相近的文件夹不算");
            }

            // 18. 系统方式画的文字：黑底/白底两次结果算出透明度
            {
                Check(LabelRenderer.Matte(0x000000, 0xFFFFFF) == 0, "文字透明度：没有文字的地方完全透明");
                Check(LabelRenderer.Matte(0xFFFFFF, 0xFFFFFF) == unchecked((int)0xFFFFFFFF), "文字透明度：白字不透明");
                Check(LabelRenderer.Matte(0x000000, 0x000000) == unchecked((int)0xFF000000), "文字透明度：阴影最深处是不透明黑色");
                int half = LabelRenderer.Matte(0x404040, 0xBFBFBF);   // 半透明的白（a≈0.5，颜色≈0x40）
                int ha = (half >> 24) & 0xFF;
                Check(ha >= 126 && ha <= 130 && (half & 0xFF) == 0x40, "文字透明度：边缘半透明（" + ha + "）");
                int sh = LabelRenderer.Matte(0x000000, 0x808080);      // 半透明的黑影
                Check(((sh >> 24) & 0xFF) >= 126 && ((sh >> 24) & 0xFF) <= 128 && (sh & 0xFFFFFF) == 0, "文字透明度：阴影半透明黑");
            }

            // 19. 拖到文件夹 / 文件夹快捷方式上：和资源管理器一样决定移动还是复制
            {
                DragDropEffects all = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link;
                Check(ShellDrop.Wanted("/w", new string[] { "/a" }, 0, all) == DragDropEffects.Move, "拖放：放到文件夹快捷方式上默认移动");
                Check(ShellDrop.Wanted(@"C:\\Work", new string[] { @"D:\\x\\b.txt" }, 0, all) == DragDropEffects.Move, "拖放：不同盘也默认移动");
                Check(ShellDrop.Wanted("/w", new string[] { "/w" }, 0, all) == DragDropEffects.None, "拖放：文件夹不能放进自己");
                Check(ShellDrop.Wanted("/w", new string[] { "/a" }, 8, all) == DragDropEffects.Copy, "拖放：按住 Ctrl 复制");
                Check(ShellDrop.Wanted("/w", new string[] { "/a" }, 4, all) == DragDropEffects.Move, "拖放：按住 Shift 移动");
                Check(ShellDrop.Wanted("/w", new string[] { "/a" }, 32, all) == DragDropEffects.Link, "拖放：按住 Alt 创建快捷方式");
                Check(ShellDrop.Wanted("/w", new string[] { "/a" }, 0, DragDropEffects.Copy | DragDropEffects.Link) == DragDropEffects.Copy, "拖放：来源不允许移动时改为复制");
                Check(ShellDrop.Wanted(null, new string[] { "/a" }, 0, all) == all, "拖放：放到程序/回收站上不干预");
                Check(ShellDrop.SameDrive("/w", new string[] { "/a", "/b" }), "拖放：同盘判断");

                // v1.3.6：移动到文件夹快捷方式的保护性回归测试（不依赖 Shell UI）。
                string destFolder = Path.Combine(dir, "target-folder");
                string sourceFolder = Path.Combine(dir, "source-folder");
                Directory.CreateDirectory(destFolder);
                Directory.CreateDirectory(sourceFolder);
                Directory.CreateDirectory(Path.Combine(sourceFolder, "child"));
                Check(DesktopHelper.SamePath(ShellDrop.FolderOf(destFolder), destFolder), "拖放：真实文件夹的目标路径可识别");
                Check(ShellDrop.Wanted(Path.Combine(sourceFolder, "child"), new string[] { sourceFolder }, 0, all) == DragDropEffects.None,
                    "拖放：不能移动文件夹到自己的子目录");
                string sourceFile = Path.Combine(dir, "drop-source.txt");
                string destFile = Path.Combine(destFolder, "drop-source.txt");
                File.WriteAllText(sourceFile, "newdesk-drop-136");
                Check(!ShellDrop.MoveVerified(sourceFile, destFile), "拖放：原文件还在时不能判定成功");
                File.Copy(sourceFile, destFile);
                Check(!ShellDrop.MoveVerified(sourceFile, destFile), "拖放：仅复制成功不能删除源整理框记录");
                File.Delete(sourceFile);
                Check(ShellDrop.MoveVerified(sourceFile, destFile), "拖放：原文件消失且目标存在才能确认移动");
                File.Delete(destFile);
                Check(!ShellDrop.MoveVerified(sourceFile, destFile), "拖放：目标不存在时必须保留整理框记录");
            }

            // 13. 保存/恢复布局
            {
                AppConfig lc = new AppConfig();
                FenceData l1 = new FenceData(); l1.X = 10; l1.Y = 20; l1.W = 300; l1.H = 400;
                FenceData l2 = new FenceData(); l2.X = 500; l2.Y = 20; l2.W = 200; l2.H = 300; l2.Collapsed = true;
                lc.Fences.Add(l1); lc.Fences.Add(l2);
                LayoutSnapshot snap = Layouts.Capture(lc, "工作", false);
                lc.Layouts.Add(snap);
                l1.X = 80; l1.Y = 80; l2.X = 80; l2.Y = 80; l2.Collapsed = false; // 模拟布局被打乱
                FenceData l3 = new FenceData(); lc.Fences.Add(l3);                // 之后新建的格子
                int applied = Layouts.Apply(lc, snap);
                Check(applied == 2 && l1.X == 10 && l1.Y == 20 && l2.X == 500 && l2.Collapsed, "布局：恢复后位置/折叠还原");
                Check(l3.X == 100, "布局：恢复时不影响之后新建的格子");
                Check(Layouts.AddAuto(lc, Layouts.Capture(lc, "", true)) && !Layouts.AddAuto(lc, Layouts.Capture(lc, "", true)), "布局：相同布局不重复自动备份");
                for (int k = 0; k < 10; k++) { l1.X = 1000 + k; Layouts.AddAuto(lc, Layouts.Capture(lc, "", true)); }
                Check(lc.Layouts.FindAll(delegate(LayoutSnapshot x) { return x.Auto; }).Count == Layouts.MaxAuto && lc.Layouts.Contains(snap), "布局：自动备份最多 5 个，手动保存的不删");
                string lf = Path.Combine(dir, "layout.xml");
                lc.Save(lf);
                AppConfig lr = AppConfig.Load(lf);
                Check(lr.Layouts.Count == lc.Layouts.Count && lr.Layouts.Find(delegate(LayoutSnapshot x) { return x.Name == "工作"; }).Fences[1].X == 500, "布局：保存后能读回");
            }

            // 11. 移动文件夹（旧版存放文件夹搬回桌面时用）
            {
                string cpSrc = Path.Combine(dir, "cp_src"), cpDst = Path.Combine(dir, "cp_dst");
                Directory.CreateDirectory(Path.Combine(cpSrc, "a", "b"));
                File.WriteAllText(Path.Combine(cpSrc, "a", "b", "c.txt"), "deep");
                Storage.MoveAny(cpSrc, cpDst);
                Check(!Directory.Exists(cpSrc) && File.ReadAllText(Path.Combine(cpDst, "a", "b", "c.txt")) == "deep", "移动文件夹：多层内容完整");
            }

            // 10. 配置文件开头说明：保存成功（旧版这里用了 .NET Framework 没有的方法，保存直接失败）
            {
                string f10 = Path.Combine(dir, "c10.xml");
                AppConfig c10 = new AppConfig(); c10.BgAlphaPercent = 33;
                c10.Save(f10);
                Check(AppConfig.Load(f10).BgAlphaPercent == 33, "保存：带说明的配置能写入并读回");
            }

            // 9. 找回"已不存在"的项目
            {
                string rdesk = Path.Combine(dir, "rdesk"), rstore = Path.Combine(dir, "rstore");
                Directory.CreateDirectory(Path.Combine(rstore, "g1"));
                Directory.CreateDirectory(Path.Combine(rstore, "g2"));
                Directory.CreateDirectory(rdesk);
                File.WriteAllText(Path.Combine(rstore, "g1", "a.md"), "a");          // 在存放夹里，但记录丢了
                Directory.CreateDirectory(Path.Combine(rstore, "g2", "文件夹"));       // 文件夹也能找回
                File.WriteAllText(Path.Combine(rdesk, "b (2).xlsx"), "b");           // 被放回桌面时改了名
                AppConfig rc = new AppConfig(); FenceData rf2 = new FenceData(); rc.Fences.Add(rf2);
                ItemData x1 = new ItemData(); x1.Path = Path.Combine(rdesk, "a.md"); x1.StoredPath = Path.Combine(rstore, "gone", "a.md");
                ItemData x2 = new ItemData(); x2.Path = Path.Combine(rdesk, "文件夹");
                ItemData x3 = new ItemData(); x3.Path = Path.Combine(rdesk, "b.xlsx");
                ItemData x4 = new ItemData(); x4.Path = Path.Combine(rdesk, "真的没了.txt");
                rf2.Items.Add(x1); rf2.Items.Add(x2); rf2.Items.Add(x3); rf2.Items.Add(x4);
                List<string> miss = new List<string>();
                int got = Storage.Relink(rc, new string[] { rdesk }, new string[] { rstore }, miss);
                Check(got == 3 && miss.Count == 1 && miss[0] == "真的没了.txt", "找回：3 个找到，1 个确实没了");
                Check(x1.IsStored() && File.ReadAllText(x1.CurrentPath()) == "a", "找回：存放夹里的文件重新关联");
                Check(x2.IsStored() && Directory.Exists(x2.CurrentPath()), "找回：存放夹里的文件夹重新关联");
                Check(!x3.IsStored() && x3.Path.EndsWith("b (2).xlsx"), "找回：桌面上改了名的 (2)");
                Check(Storage.Relink(rc, new string[] { rdesk }, new string[] { rstore }, null) == 0, "找回：再跑一次不会乱关联");
            }

            // 8. 程序本身不能收进格子
            string appDir = Path.Combine(dir, "工具");
            Directory.CreateDirectory(appDir);
            string fakeExe = Path.Combine(appDir, "NewDesk.exe");
            File.WriteAllText(fakeExe, "x");
            string savedExe = Controller.ExePath;
            Controller.ExePath = fakeExe;
            Check(Controller.IsSelf(fakeExe), "识别自身：exe 本身");
            Check(Controller.IsSelf(appDir), "识别自身：包含 exe 的文件夹");
            Check(Controller.IsSelf(Path.Combine(desk, "NEWDESK.EXE")), "识别自身：同名 exe（不区分大小写）");
            Check(!Controller.IsSelf(Path.Combine(desk, "report (2).xlsx")) && !Controller.IsSelf(desk + "_none"), "识别自身：普通文件不误判");
            Check(!Controller.IsSelf(Path.Combine(desk, "NewDesk.lnk")), "识别自身：快捷方式可以放进格子");
            string sep = Path.DirectorySeparatorChar.ToString();
            Check(Controller.Relocate(fakeExe, fakeExe, desk + sep + "NewDesk.exe") == desk + sep + "NewDesk.exe", "移动后路径：exe 本身");
            Check(Controller.Relocate(fakeExe, appDir, desk + sep + "工具") == Path.Combine(desk + sep + "工具", "NewDesk.exe"), "移动后路径：所在文件夹");
            Check(Controller.Relocate(fakeExe, desk, store) == fakeExe, "移动后路径：无关移动不变");
            Controller.ExePath = savedExe;

            // 6. 多语言
            Check(T.CountIncomplete() == 0, "语言：所有词条中英日齐全");
            T.Set("en"); string en = T.S("newFence");
            T.Set("ja"); string ja = T.S("newFence");
            T.Set("zh"); string zh = T.S("newFence");
            Check(en == "New fence" && ja == "新しいボックス" && zh == "新建格子", "语言：切换生效");
            T.Set("xx");
            Check(T.Current == "en", "语言：未知代码回退英文");
            T.Set("zh");
            Check(T.F("deleteAskItems", "A", 3).Contains("3"), "语言：带参数文字");
            // 旧配置文件（没有新字段）能读
            File.WriteAllText(file, "<?xml version=\"1.0\"?><AppConfig><BgAlphaPercent>30</BgAlphaPercent><HideDesktopIcons>true</HideDesktopIcons><Fences/></AppConfig>");
            AppConfig legacyConfig = AppConfig.Load(file);
            Check(legacyConfig.BgAlphaPercent == 30 && legacyConfig.AllAlphaPercent == 100 && legacyConfig.Language == "", "旧版配置兼容");

            // v1.4.0：Windows Network Location 是 desktop.ini + target.lnk 的文件夹快捷方式，不是 .100 文件。
            {
                string networkFolder = Path.Combine(dir, "shared (192.168.1.100)");
                Directory.CreateDirectory(networkFolder);
                File.WriteAllText(Path.Combine(networkFolder, "desktop.ini"),
                    "[.ShellClassInfo]\r\nCLSID2={0AFACED1-E828-11D1-9187-B532F1E9575D}\r\nFlags=2\r\n");
                string targetLink = Path.Combine(networkFolder, "target.lnk");
                File.WriteAllText(targetLink, "test link placeholder");
                string desktopLink = Path.Combine(dir, "shared-desktop.lnk");
                File.WriteAllText(desktopLink, "test link placeholder");
                string unc = @"\\192.168.1.100\shared";
                ShellDrop.TestResolveLink = delegate(string linkPath)
                {
                    if (DesktopHelper.SamePath(linkPath, targetLink)) return unc;
                    if (DesktopHelper.SamePath(linkPath, desktopLink)) return networkFolder;
                    return null;
                };
                Check(ShellDrop.IsFolderShortcutDirectory(networkFolder), "v1.4.0：通过 desktop.ini CLSID2 识别 Windows 网络位置文件夹");
                Check(ShellDrop.IsShortcutFile(networkFolder), "v1.4.0：网络位置文件夹识别为 Folder Shortcut");
                Check(DesktopHelper.SamePath(ShellDrop.FolderOf(networkFolder), unc), "v1.4.0：从 target.lnk 解析真实 UNC 共享目录");
                Check(DesktopHelper.DisplayName(networkFolder) == "shared (192.168.1.100)", "v1.4.0：网络位置名称保留 IP 最后一段，不误删 .100");
                Check(ShellDrop.BrokenShortcut(networkFolder) == null, "v1.4.0：UNC 目标在拖动悬停阶段不做 SMB 阻塞探测");
                Check(DesktopHelper.SamePath(ShellDrop.FolderOf(desktopLink), unc), "v1.4.0：桌面普通 .lnk 指向网络位置时递归解析 target.lnk");
                Check(ShellDrop.BrokenShortcut(desktopLink) == null, "v1.4.0：桌面快捷方式指向有效网络位置时不误报损坏");
                string brokenFolder = Path.Combine(dir, "broken-network-shortcut");
                Directory.CreateDirectory(brokenFolder);
                File.WriteAllText(Path.Combine(brokenFolder, "desktop.ini"),
                    "[.ShellClassInfo]\r\nCLSID2={0AFACED1-E828-11D1-9187-B532F1E9575D}\r\nFlags=2\r\n");
                Check(ShellDrop.IsFolderShortcutDirectory(brokenFolder) && ShellDrop.FolderOf(brokenFolder) == null,
                    "v1.4.0：缺失 target.lnk 的网络位置不作为真实目录");
                Check(ShellDrop.BrokenShortcut(brokenFolder) != null, "v1.4.0：缺失 target.lnk 时提示快捷方式损坏");
                ShellDrop.TestResolveLink = null;
                Check(ShellDrop.IsUncPath(unc), "v1.4.0：识别 UNC 网络共享路径");
                Check(ShellDrop.IsUncPath(@"\\?\UNC\192.168.1.100\shared"), "v1.4.0：识别扩展 UNC 网络共享路径");
                Check(!ShellDrop.IsUncPath(@"\\?\C:\NewDesk"), "v1.4.0：不把扩展本地磁盘路径误判为 UNC");
            }

            // v1.4.0：文件夹拖放、历史、同名冲突、批量、撤销。全部在临时目录运行。
            {
                string tr = Path.Combine(dir, "transfer-tests");
                string dst = Path.Combine(tr, "target");
                string src = Path.Combine(tr, "source");
                Directory.CreateDirectory(src);
                Directory.CreateDirectory(dst);
                FileTransfers.TestHistoryPath = Path.Combine(tr, "file-moves.xml");
                FileTransfers.TestSilent = true;
                try
                {
                    Check(FileTransfers.ValidDestination(src, dst), "v1.4.0：普通目标文件夹允许移动");
                    Check(!FileTransfers.ValidDestination(src, Path.Combine(src, "child")), "v1.4.0：文件夹不能进入自己的子目录");
                    string one = Path.Combine(src, "one.txt");
                    File.WriteAllText(one, "new");
                    List<TransferReceipt> moved = FileTransfers.Execute(dst, new string[] { one }, false, null, null);
                    Check(moved.Count == 1 && moved[0].Status == "Done" && !File.Exists(one) && File.ReadAllText(Path.Combine(dst, "one.txt")) == "new", "v1.4.0：移动成功后来源消失，目标完整");
                    Check(FileTransfers.ReadHistory().Batches.Count == 1 && FileTransfers.CanUndo(FileTransfers.ReadHistory()), "v1.4.0：移动历史持久化并可撤销");
                    List<TransferReceipt> undone = FileTransfers.UndoLast(null);
                    Check(undone.Count == 1 && File.Exists(one) && !File.Exists(Path.Combine(dst, "one.txt")), "v1.4.0：撤销回到原路径");
                    Check(!FileTransfers.CanUndo(FileTransfers.ReadHistory()), "v1.4.0：同一笔移动不会重复撤销");

                    string two = Path.Combine(src, "same.txt");
                    string existingTargetPath = Path.Combine(dst, "same.txt");
                    File.WriteAllText(two, "new2");
                    File.WriteAllText(existingTargetPath, "old2");
                    FileTransfers.TestChooseConflict = delegate(string sourcePath, string targetPath) { return ConflictChoice.KeepBoth; };
                    moved = FileTransfers.Execute(dst, new string[] { two }, false, null, null);
                    Check(moved.Count == 1 && !File.Exists(two) && File.ReadAllText(existingTargetPath) == "old2" && File.ReadAllText(Path.Combine(dst, "same (2).txt")) == "new2", "v1.4.0：冲突默认保留两个，不覆盖旧文件");
                    FileTransfers.UndoLast(null);
                    Check(File.Exists(two) && !File.Exists(Path.Combine(dst, "same (2).txt")) && File.ReadAllText(existingTargetPath) == "old2", "v1.4.0：保留两个后撤销不影响原有文件");

                    FileTransfers.TestChooseConflict = delegate(string sourcePath, string targetPath) { return ConflictChoice.Replace; };
                    moved = FileTransfers.Execute(dst, new string[] { two }, false, null, null);
                    Check(moved.Count == 1 && File.ReadAllText(existingTargetPath) == "new2" && !File.Exists(two) && File.Exists(moved[0].Backup), "v1.4.0：替换前备份旧目标");
                    FileTransfers.UndoLast(null);
                    Check(File.ReadAllText(two) == "new2" && File.ReadAllText(existingTargetPath) == "old2", "v1.4.0：替换撤销恢复两边原文件");

                    string dirSrc = Path.Combine(src, "tree");
                    Directory.CreateDirectory(Path.Combine(dirSrc, "nested"));
                    File.WriteAllText(Path.Combine(dirSrc, "nested", "inner.txt"), "deep");
                    moved = FileTransfers.Execute(dst, new string[] { dirSrc }, false, null, null);
                    Check(moved.Count == 1 && !Directory.Exists(dirSrc) && File.ReadAllText(Path.Combine(dst, "tree", "nested", "inner.txt")) == "deep", "v1.4.0：文件夹递归内容移动完整");
                    FileTransfers.UndoLast(null);
                    Check(File.Exists(Path.Combine(dirSrc, "nested", "inner.txt")), "v1.4.0：文件夹移动可撤销");

                    string copySrc = Path.Combine(src, "copy.txt");
                    File.WriteAllText(copySrc, "copy-data");
                    moved = FileTransfers.Execute(dst, new string[] { copySrc }, true, null, null);
                    Check(moved.Count == 1 && File.Exists(copySrc) && File.ReadAllText(Path.Combine(dst, "copy.txt")) == "copy-data", "v1.4.0：Ctrl 复制保留原文件");

                    string missing = Path.Combine(src, "missing.txt");
                    string batchFile = Path.Combine(src, "batch.txt");
                    File.WriteAllText(batchFile, "batch");
                    moved = FileTransfers.Execute(dst, new string[] { missing, batchFile }, false, null, null);
                    TransferHistory hist = FileTransfers.ReadHistory();
                    TransferBatch lastBatch = hist.Batches[hist.Batches.Count - 1];
                    Check(moved.Count == 1 && lastBatch.Entries.Count == 2 && lastBatch.Entries[0].Status == "Failed" && lastBatch.Entries[1].Status == "Done", "v1.4.0：批量部分失败逐项留痕");
                    File.WriteAllText(batchFile, "collision");
                    FileTransfers.UndoLast(null);
                    Check(File.Exists(Path.Combine(dst, "batch.txt")) && File.ReadAllText(batchFile) == "collision", "v1.4.0：撤销发现原路径冲突，拒绝覆盖");
                    File.Delete(batchFile);
                    FileTransfers.UndoLast(null);
                    Check(File.ReadAllText(batchFile) == "batch" && !File.Exists(Path.Combine(dst, "batch.txt")), "v1.4.0：解决冲突后可重试撤销");
                }
                finally
                {
                    FileTransfers.TestChooseConflict = null;
                    FileTransfers.TestHistoryPath = null;
                    FileTransfers.TestSilent = false;
                }
            }

            // v1.4.3：Office / WPS 原子保存临时文件识别（不能误伤含 ~ 的正常中文表格）
            {
                Check(DesktopHelper.IsTempSaveFile(Path.Combine(dir, "~$report.xlsx")), "v1.4.3：识别 Office 锁文件 ~$");
                Check(DesktopHelper.IsTempSaveFile(Path.Combine(dir, "~WRL0001.tmp")), "v1.4.3：识别 ~ 开头的临时文件");
                Check(DesktopHelper.IsTempSaveFile(Path.Combine(dir, "report~06C0A1")), "v1.4.3：识别 WPS 原子保存改名临时文件");
                Check(DesktopHelper.IsTempSaveFile(Path.Combine(dir, "report~4AC9F2")), "v1.4.3：识别 WPS 备份临时文件");
                Check(DesktopHelper.IsTempSaveFile(Path.Combine(dir, "A1B2C3D4")), "v1.4.3：识别 Excel 8 位十六进制临时文件");
                Check(DesktopHelper.IsTempSaveFile(Path.Combine(dir, "download.crdownload")), "v1.4.3：识别浏览器下载临时文件");
                Check(!DesktopHelper.IsTempSaveFile(Path.Combine(dir, "report.xls")), "v1.4.3：普通 xls 不误判");
                Check(!DesktopHelper.IsTempSaveFile(Path.Combine(dir, "1月~3月销量.xlsx")), "v1.4.3：含 ~ 的正常中文表格不误判");
                Check(!DesktopHelper.IsTempSaveFile(Path.Combine(dir, "2026~2027.xlsx")), "v1.4.3：含 ~ 的年份表格不误判");
                string dateDir = Path.Combine(dir, "20261219");
                Directory.CreateDirectory(dateDir);
                Check(!DesktopHelper.IsTempSaveFile(dateDir), "v1.4.3：8 位纯数字文件夹不误判");
            }

            try { Directory.Delete(dir, true); } catch { }
            Console.WriteLine(fails == 0 ? "全部通过" : ("失败 " + fails + " 项"));
            return fails == 0 ? 0 : 1;
        }

        static Point Center(Rectangle r) { return new Point(r.X + r.Width / 2, r.Y + r.Height / 2); }

        static string Names(FenceData f)
        {
            List<string> l = new List<string>();
            foreach (ItemData it in f.Items) l.Add(Path.GetFileName(it.Path));
            return string.Join(",", l.ToArray());
        }
    }
}
