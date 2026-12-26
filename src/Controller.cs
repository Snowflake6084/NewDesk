using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace NewDesk
{
    class Controller : ApplicationContext
    {
        public const string RestoreMutexName = "newDesk_Restore_5C1A3E";

        public AppConfig Config;
        public float Scale = 1f;
        string configFile;
        readonly List<FenceForm> forms = new List<FenceForm>();
        readonly Control ui;
        NotifyIcon tray;
        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        Timer retryTimer;
        bool exiting;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>仅用于生成预览图</summary>
        public Controller(AppConfig cfg, float scale)
        {
            Config = cfg; Scale = scale; configFile = Path.Combine(Path.GetTempPath(), "newdesk_preview.xml"); ui = new Control();
        }

        public Controller()
        {
            configFile = Paths.ConfigFile;
            ui = new Control();
            ui.CreateControl();
            IntPtr h = ui.Handle; // 确保句柄在 UI 线程创建

            try
            {
                IntPtr dc = Native.GetDC(IntPtr.Zero);
                int dpi = Native.GetDeviceCaps(dc, 88 /*LOGPIXELSX*/);
                Native.ReleaseDC(IntPtr.Zero, dc);
                if (dpi > 0) Scale = dpi / 96f;
            }
            catch { }

            // 如果上次崩溃后守护进程正在把文件放回桌面，等它做完
            using (Mutex rm = new Mutex(false, RestoreMutexName))
            {
                bool got = false;
                try { got = rm.WaitOne(30000); } catch (AbandonedMutexException) { got = true; }
                try
                {
                    bool firstRun = !File.Exists(configFile);
                    Config = AppConfig.Load(configFile);
                    // 第一次运行（或之前的 1.0.0 只建了个空格子）：导入 DeskFence 的格子和布局
                    if (!Config.DeskFenceChecked)
                    {
                        if (firstRun || NothingYet(Config)) ImportDeskFence();
                        Config.DeskFenceChecked = true;
                    }
                    T.Set(Config.Language);
                    if (Config.Fences.Count == 0)
                    {
                        FenceData f = new FenceData();
                        f.Title = T.S("defaultFirst");
                        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                        f.X = wa.X + (int)(60 * Scale); f.Y = wa.Y + (int)(60 * Scale);
                        f.W = (int)(300 * Scale); f.H = (int)(320 * Scale);
                        Config.Fences.Add(f);
                    }
                    MigrateAndReconcile();
                    RelinkMissing(false);
                    Layouts.AddAuto(Config, Layouts.Capture(Config, "", true)); // 每次启动自动备份一次布局
                    // 新版不再移动文件：旧版收进存放文件夹的，全部搬回桌面
                    MoveStoredBack(false);
                    Config.CleanExit = false;
                    Save();
                    if (firstRun || IsAutoStart()) SetAutoStart(true, true);
                }
                finally { if (got) rm.ReleaseMutex(); }
            }

            foreach (FenceData f in Config.Fences) ShowFence(f);
            BuildTray();
            StartWatchers();
            // 守护进程：主程序崩溃/被结束时刷新桌面，让藏起来的图标重新显示
            StartWatchdog();
            if (importedFromDeskFence) OfferDisableDeskFenceAutostart();
            if (pendingNotice != null)
            {
                if (Config.HideTray) MessageBox.Show(pendingNotice, "NewDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
                else Notify(pendingNotice);
                pendingNotice = null;
            }
            ListenShowTray();
            // 关机/注销由格子窗口收到 WM_QUERYENDSESSION 时调用 OnSessionEnding（在界面线程里，安全）

            // 旧版存放文件夹里没搬回来的（正被占用），每 20 秒再试
            retryTimer = new Timer();
            retryTimer.Interval = 20000;
            retryTimer.Tick += delegate { if (!sessionEnding) MoveStoredBack(true); };
            retryTimer.Start();

            // 接管桌面图标层：系统的桌面图标列表藏起来，由 NewDesk 自己画（格子里的文件不画）
            StartSurface();

            // 尽量少占内存：启动完 5 秒后释放一次，之后每 2 分钟、鼠标不在桌面上操作时释放一次
            Timer trim = new Timer();
            trim.Interval = 5000;
            trim.Tick += delegate
            {
                trim.Interval = 120000;
                if (exiting) return;
                if (Control.MouseButtons != MouseButtons.None) return;
                Native.TrimMemory();
            };
            trim.Start();

            // 每 2 秒检查格子是否还在桌面上（防止被最小化、被压到桌面下面、跑到屏幕外）
            Timer guard = new Timer();
            guard.Interval = 2000;
            guard.Tick += delegate
            {
                if (exiting) return;
                if (SurfaceActive) surface.Guard();
                foreach (FenceForm ff in forms.ToArray()) ff.Guard();
            };
            guard.Start();
            // 前台窗口变化（按 Win+D 显示桌面、点桌面等）时立刻自检，不用等 2 秒
            HookForeground();
            // 分辨率变化（远程桌面连接/断开、拔插显示器）：等 3 秒稳定后，按保存的位置重新摆放
            SystemEvents.DisplaySettingsChanged += delegate
            {
                try { ui.BeginInvoke((MethodInvoker)delegate { OnDisplayChanged(); }); } catch { }
            };
        }

        Timer displayTimer;
        // ================= 桌面图标层 =================
        // NewDesk 运行时，系统的桌面图标列表一直是隐藏的，桌面上的图标全部由 SurfaceForm 画出来；
        // 格子里的文件不画，所以刷新桌面时也不会冒出来。退出/崩溃时系统图标列表重新显示。

        SurfaceForm surface;
        Timer surfaceTimer, rescanTimer;
        int surfaceTick;
        DateTime lastReHideLog = DateTime.MinValue;

        public bool SurfaceActive { get { return surface != null && !surface.IsDisposed && surface.IsHandleCreated; } }

        /// <summary>图标层窗口（格子要放在它上面）</summary>
        public IntPtr SurfaceHandle { get { return SurfaceActive ? surface.Handle : IntPtr.Zero; } }

        void StartSurface()
        {
            try
            {
                surface = new SurfaceForm(this);
                surface.HandleDestroyed += OnSurfaceDestroyed;
                surface.Show();
                surface.Prepare();
            }
            catch (Exception ex)
            {
                Log.Write("创建桌面图标层失败，改用系统桌面图标: " + ex);
                try { if (surface != null) { surface.ClosingByApp = true; surface.Close(); surface.Dispose(); } } catch { }
                surface = null;
                DesktopIcons.SetListVisible(true);
                return;
            }
            DesktopIcons.SetListVisible(false);
            HookListShow();
            foreach (FenceForm ff in forms.ToArray()) ff.Guard();   // 格子要在图标层上面
            if (surfaceTimer == null)
            {
                surfaceTimer = new Timer();
                surfaceTimer.Interval = 500;
                surfaceTimer.Tick += delegate { SurfaceTick(); };
                surfaceTimer.Start();
            }
        }

        /// <summary>每 0.5 秒：系统图标列表又出现了（资源管理器重启等）就再藏起来；每 15 秒重新读一次桌面</summary>
        void SurfaceTick()
        {
            if (exiting || sessionEnding || !SurfaceActive) return;
            surfaceTick++;
            IntPtr lv = DesktopIcons.ListView();
            if (lv != IntPtr.Zero && Native.IsWindowVisible(lv))
            {
                DesktopIcons.SetListVisible(false);
                if ((DateTime.Now - lastReHideLog).TotalMinutes > 10) { lastReHideLog = DateTime.Now; Log.Write("系统桌面图标列表重新出现，已再次隐藏（10 分钟内不再重复记录）"); }
            }
            if (surfaceTick % 30 == 0) surface.Rescan(false);
        }

        // 系统图标列表一显示出来（资源管理器重启、刷新时重建）就立刻再藏起来，不等 0.5 秒的定时检查
        const uint EVENT_OBJECT_SHOW = 0x8002;
        Native.WinEventProc showProc;   // 必须保存引用，否则会被回收
        IntPtr showHook = IntPtr.Zero;

        void HookListShow()
        {
            if (showHook != IntPtr.Zero) return;
            try
            {
                showProc = delegate(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
                {
                    if (idObject != 0 /*OBJID_WINDOW*/ || exiting || sessionEnding || !SurfaceActive) return;
                    try
                    {
                        if (Native.ClassOf(hwnd) != "SysListView32") return;
                        if (hwnd != DesktopIcons.ListView()) return;
                        DesktopIcons.SetListVisible(false);
                    }
                    catch { }
                };
                showHook = Native.SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, showProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
                if (showHook == IntPtr.Zero) Log.Write("监听系统图标列表显示失败，只靠 0.5 秒定时检查");
            }
            catch (Exception ex) { Log.Write("监听系统图标列表显示出错: " + ex.Message); }
        }

        void OnSurfaceDestroyed(object sender, EventArgs e)
        {
            SurfaceForm s = sender as SurfaceForm;
            if (s == null || exiting || s.ClosingByApp || s.RecreatingHandle) return;
            // 资源管理器重启时，挂在桌面上的窗口会被一起销毁：稍后重建
            Log.Write("桌面图标层窗口被系统销毁（可能是资源管理器重启），将自动重建");
            if (surface == s) surface = null;
            DesktopIcons.SetListVisible(true);
            Timer t = new Timer();
            t.Interval = 2000;
            t.Tick += delegate
            {
                t.Stop(); t.Dispose();
                try { s.Dispose(); } catch { }
                if (!exiting && surface == null) StartSurface();
            };
            t.Start();
        }

        // ---------- 格子列表模式的文字（和桌面图标文字共用一套设置，用系统方式画，清晰） ----------
        LabelRenderer fenceLabels;
        bool fenceLabelsFailed;

        /// <summary>格子用的文字绘制；不能用时返回空（格子退回原来的画法）</summary>
        public LabelRenderer FenceLabels
        {
            get
            {
                if (fenceLabels == null && !fenceLabelsFailed)
                {
                    fenceLabels = LabelRenderer.TryCreate(Config.IconFont, Config.IconFontSize, Config.IconFontBold, Config.IconTextBrightness, Scale);
                    if (fenceLabels == null) fenceLabelsFailed = true;
                }
                return fenceLabels;
            }
        }

        /// <summary>"桌面图标文字"改了：格子里的字也跟着变</summary>
        public void TextStyleChanged()
        {
            if (fenceLabels != null)
            {
                try { fenceLabels.SetStyle(Config.IconFont, Config.IconFontSize, Config.IconFontBold, Config.IconTextBrightness, Scale); }
                catch (Exception ex) { Log.Write("格子文字设置失败: " + ex.Message); fenceLabels.Dispose(); fenceLabels = null; fenceLabelsFailed = true; }
            }
            RenderAll();
        }

        /// <summary>马上重新读取桌面上的项目</summary>
        public void RefreshDesktopItems()
        {
            InvalidateAllExistsCaches();
            if (SurfaceActive) surface.Rescan();
            else if (!exiting) DesktopIcons.ShowAll();
        }

        /// <summary>稍后（合并短时间内的多次变化）重新读取桌面上的项目</summary>
        public void RefreshDesktopItemsSoon()
        {
            if (rescanTimer == null)
            {
                rescanTimer = new Timer();
                rescanTimer.Interval = 300;
                rescanTimer.Tick += delegate { rescanTimer.Stop(); if (!exiting) RefreshDesktopItems(); };
            }
            rescanTimer.Stop();
            rescanTimer.Start();
        }

        /// <summary>格子挪动、改大小、新建、删除之后：被格子挡住的桌面图标让开</summary>
        public void FencesChanged()
        {
            if (SurfaceActive) surface.Relayout(null);
        }

        /// <summary>格子里所有文件（规范化路径）：这些不在桌面上画</summary>
        public HashSet<string> FencedKeys()
        {
            HashSet<string> h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FenceData f in Config.Fences)
                foreach (ItemData it in f.Items)
                {
                    string p = it.CurrentPath();
                    if (!string.IsNullOrEmpty(p)) h.Add(p.TrimEnd('\\', '/'));
                }
            return h;
        }

        /// <summary>各个格子在屏幕上的位置（桌面图标不放在这些地方）</summary>
        public Rectangle[] FenceRects()
        {
            List<Rectangle> l = new List<Rectangle>();
            foreach (FenceForm f in forms) if (!f.IsDisposed && f.Visible) l.Add(f.Bounds);
            return l.ToArray();
        }

        /// <summary>从格子里拖到桌面空白处：移出格子，在放下的位置显示</summary>
        public void ReleaseToDesktop(string fenceId, string path)
        {
            foreach (FenceData f in Config.Fences)
            {
                if (f.Id != fenceId) continue;
                int i = f.IndexOf(path);
                if (i < 0) return;
                ItemData it = f.Items[i];
                if (!ReleaseItem(it, false)) { MessageBox.Show(T.F("cantRelease", DesktopHelper.DisplayName(it.Path)), "NewDesk"); return; }
                f.Items.RemoveAt(i);
                FenceForm ff = FormOf(f);
                if (ff != null) { ff.ResetHover(); ff.Render(); }
                Save();
                RefreshDesktopItems();
                return;
            }
        }

        /// <summary>让某个文件在桌面上重新显示（移出格子时）</summary>
        void ReshowDesktop()
        {
            RefreshDesktopItemsSoon();
        }

        /// <summary>旧版"移动到存放文件夹"留下的文件，搬回桌面</summary>
        void MoveStoredBack(bool quiet)
        {
            bool any = false;
            foreach (FenceData f in Config.Fences)
                foreach (ItemData it in f.Items)
                    if (it.IsStored()) { any = true; break; }
            if (!any) return;
            List<string> failed = Storage.RestoreAll(Config);
            Save();
            RefreshDesktopItemsSoon();
            RenderAll();
            if (failed.Count > 0 && !quiet) Log.Write("旧版存放文件夹里还有文件没能搬回桌面（正被占用），稍后重试：" + string.Join(", ", failed.ToArray()));
            if (failed.Count == 0) Log.Write("已把旧版存放文件夹里的文件全部搬回桌面");
        }

        void OnDisplayChanged()
        {
            if (displayTimer == null)
            {
                displayTimer = new Timer();
                displayTimer.Interval = 3000;
                displayTimer.Tick += delegate
                {
                    displayTimer.Stop();
                    if (exiting) return;
                    Rectangle wa = Screen.PrimaryScreen.Bounds;
                    Log.Write("显示设置变化：主屏 " + wa.Width + "x" + wa.Height + "，共 " + Screen.AllScreens.Length + " 个屏幕；格子按保存的位置重新摆放");
                    foreach (FenceForm ff in forms.ToArray()) ff.ApplyPlacement();
                    if (SurfaceActive) surface.OnDisplayChanged();
                };
            }
            displayTimer.Stop();
            displayTimer.Start();
        }

        // ================= 布局 =================

        void FillLayoutMenu(ToolStripMenuItem root)
        {
            root.DropDownItems.Add(T.S("saveLayout"), null, delegate { SaveLayoutAs(); });
            root.DropDownItems.Add(new ToolStripSeparator());
            List<LayoutSnapshot> list = new List<LayoutSnapshot>(Config.Layouts);
            list.Sort(delegate(LayoutSnapshot a, LayoutSnapshot b)
            {
                if (a.Auto != b.Auto) return a.Auto ? 1 : -1;   // 手动保存的在前
                return b.Time.CompareTo(a.Time);                   // 新的在前
            });
            if (list.Count == 0)
            {
                ToolStripMenuItem none = new ToolStripMenuItem(T.S("noLayouts")); none.Enabled = false;
                root.DropDownItems.Add(none);
            }
            foreach (LayoutSnapshot snap in list)
            {
                LayoutSnapshot s = snap;
                string text = s.Auto ? T.S("autoLayout") + s.Time.ToString("MM-dd HH:mm")
                                     : s.Name + "   (" + s.Time.ToString("MM-dd HH:mm") + ")";
                ToolStripMenuItem item = new ToolStripMenuItem(text);
                item.DropDownItems.Add(T.S("restoreLayout"), null, delegate { RestoreLayout(s); });
                item.DropDownItems.Add(T.S("deleteLayout"), null, delegate { Config.Layouts.Remove(s); Save(); });
                root.DropDownItems.Add(item);
            }
        }

        void SaveLayoutAs()
        {
            string name = InputDialog.Ask(T.S("layoutName"), DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Cursor.Position);
            if (name == null) return;
            name = name.Trim();
            if (name.Length == 0) name = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            Config.Layouts.RemoveAll(delegate(LayoutSnapshot x) { return !x.Auto && x.Name == name; }); // 同名覆盖
            Config.Layouts.Add(Layouts.Capture(Config, name, false));
            Save();
            Notify(T.F("layoutSaved", name));
        }

        void RestoreLayout(LayoutSnapshot s)
        {
            // 先把当前布局存一份自动备份，恢复错了还能退回来
            Layouts.AddAuto(Config, Layouts.Capture(Config, "", true));
            int n = Layouts.Apply(Config, s);
            foreach (FenceForm ff in forms.ToArray()) { ff.FixSize(); ff.ApplyPlacement(); ff.Render(); }
            Save();
            Log.Write("恢复布局「" + (s.Auto ? "自动备份 " + s.Time.ToString("MM-dd HH:mm") : s.Name) + "」：" + n + " 个格子");
        }

        Native.WinEventProc winEventProc; // 必须保存引用，否则会被回收导致崩溃
        IntPtr winEventHook = IntPtr.Zero;
        bool guardPending;

        void HookForeground()
        {
            try
            {
                winEventProc = delegate(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
                {
                    if (exiting || guardPending) return;
                    try
                    {
                        uint fgPid;
                        Native.GetWindowThreadProcessId(hwnd, out fgPid);
                        if (fgPid == (uint)Process.GetCurrentProcess().Id) return; // 自己的菜单/对话框，不用自检
                    }
                    catch { }
                    guardPending = true;
                    // 等系统把"显示桌面"的动作做完再检查
                    Timer t = new Timer();
                    t.Interval = 150;
                    t.Tick += delegate
                    {
                        t.Stop(); t.Dispose();
                        guardPending = false;
                        if (exiting) return;
                        if (SurfaceActive) surface.Guard();
                        foreach (FenceForm ff in forms.ToArray()) ff.Guard();
                    };
                    t.Start();
                };
                winEventHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero, winEventProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
                if (winEventHook == IntPtr.Zero) Log.Write("前台窗口监听失败，只靠 2 秒自检");
            }
            catch (Exception ex) { Log.Write("前台窗口监听失败: " + ex.Message); }
        }

        bool sessionEnding;

        /// <summary>
        /// 关机/注销/重启：把收纳的文件全部放回桌面。
        /// 这样下次开机如果 NewDesk 没启动，文件就在桌面上；启动了会再自动收回格子。
        /// </summary>
        public void OnSessionEnding()
        {
            // 关机/重启/注销：文件留在格子里（存放文件夹），开机后 NewDesk 自动启动照常显示
            if (sessionEnding || exiting) return;
            sessionEnding = true;
            Save();
        }

        /// <summary>旧版（隐藏属性方式）迁移；修正记录与实际文件不一致的地方</summary>
        void MigrateAndReconcile()
        {
            foreach (FenceData f in Config.Fences)
                foreach (ItemData it in f.Items)
                {
                    if (it.HiddenByUs)
                    {
                        if (DesktopHelper.Exists(it.Path)) DesktopHelper.UnhideForFence(it.Path, it.AddedSystem);
                        it.HiddenByUs = false;
                        it.AddedSystem = false;
                    }
                    // 注意：存放位置找不到时不再清空记录（留给"查找丢失的文件"用）
                }
            // 程序自己被收进了格子（旧版允许这样做）：放回桌面并移出格子，否则开机自启找不到它
            foreach (FenceData f in Config.Fences)
                for (int i = f.Items.Count - 1; i >= 0; i--)
                {
                    ItemData it = f.Items[i];
                    if (!IsSelf(it.CurrentPath())) continue;
                    string before = it.CurrentPath();
                    if (it.IsStored() && Storage.Restore(it) != null) continue; // 放不回去就先留着，下次再试
                    ExePath = Relocate(ExePath, before, it.Path);
                    f.Items.RemoveAt(i);
                    pendingNotice = T.S("selfReleased");
                }
            Native.RefreshDesktop();
        }

        // ================= 从 DeskFence 导入 =================

        /// <summary>DeskFence 的配置文件位置（自定义过就用自定义的）</summary>
        static string DeskFenceConfigFile()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\DeskFence"))
                {
                    string d = k == null ? null : k.GetValue("ConfigDir") as string;
                    if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "config.xml"))) return Path.Combine(d, "config.xml");
                }
            }
            catch { }
            return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeskFence"), "config.xml");
        }

        /// <summary>第一次运行：把 DeskFence 的格子、格子里的文件、保存的布局和自动备份、透明度、语言等设置导入进来</summary>
        void ImportDeskFence()
        {
            string f = DeskFenceConfigFile();
            if (!File.Exists(f)) return;
            try
            {
                AppConfig old = AppConfig.Load(f);
                if (old.Fences.Count == 0 && old.Layouts.Count == 0) return;
                Config = old;
                Config.DeskFenceChecked = true;
                Config.Icons = new List<IconPos>();
                Config.IconsImported = false;
                int items = 0;
                foreach (FenceData fd in Config.Fences) items += fd.Items.Count;
                Log.Write("已从 DeskFence 导入：" + Config.Fences.Count + " 个格子、" + items + " 个文件、" + Config.Layouts.Count + " 个布局");
                pendingNotice = T.F("importedDeskFence", Config.Fences.Count, items, Config.Layouts.Count);
                importedFromDeskFence = true;
            }
            catch (Exception ex) { Log.Write("导入 DeskFence 设置失败: " + ex.Message); }
        }

        bool importedFromDeskFence;

        /// <summary>还没有自己的数据：格子都是空的，也没有手动保存的布局</summary>
        static bool NothingYet(AppConfig c)
        {
            foreach (FenceData f in c.Fences) if (f.Items.Count > 0) return false;
            foreach (LayoutSnapshot l in c.Layouts) if (!l.Auto) return false;
            return true;
        }

        /// <summary>DeskFence 是否正在运行</summary>
        public static bool DeskFenceRunning()
        {
            try
            {
                bool created;
                using (Mutex m = new Mutex(false, "DeskFence_SingleInstance_9F2B7C", out created)) { }
                return !created;
            }
            catch { return false; }
        }

        /// <summary>导入后：问一次要不要取消 DeskFence 的开机启动（两个同时运行会出现两套格子）</summary>
        void OfferDisableDeskFenceAutostart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null || k.GetValue("DeskFence") == null) return;
                    if (MessageBox.Show(T.S("disableDeskFenceAuto"), "NewDesk", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        k.DeleteValue("DeskFence");
                }
            }
            catch (Exception ex) { Log.Write("取消 DeskFence 开机启动失败: " + ex.Message); }
        }

        /// <summary>找回"已不存在"的项目。showResult=true 时弹窗告诉结果。</summary>
        void RelinkMissing(bool showResult)
        {
            List<string> missing = new List<string>();
            int found = 0;
            try
            {
                found = Storage.Relink(Config, new string[] { DesktopHelper.UserDesktop, DesktopHelper.CommonDesktop }, Storage.AllStoreRoots(), missing);
            }
            catch (Exception ex) { Log.Write("查找丢失文件出错: " + ex); }
            if (found > 0 || missing.Count > 0)
                Log.Write("查找丢失文件：找回 " + found + " 个，仍找不到 " + missing.Count + " 个" + (missing.Count > 0 ? "：" + string.Join(", ", missing.ToArray()) : ""));
            if (found > 0) { Save(); RefreshDesktopItemsSoon(); if (forms.Count > 0) RenderAll(); }
            if (showResult)
            {
                string msg = T.F("findResult", found, missing.Count, Storage.Root);
                if (missing.Count > 0) msg += "\n\n" + string.Join("\n", missing.ToArray());
                MessageBox.Show(msg, "NewDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        /// <summary>本程序 exe 当前的真实路径（启动后如果被挪动过，会在这里更新）</summary>
        public static string ExePath = Application.ExecutablePath;
        string pendingNotice;

        /// <summary>这个路径是不是本程序（exe 本身，或包含 exe 的文件夹，或同名的 exe）</summary>
        public static bool IsSelf(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            try
            {
                string exe = ExePath;
                string exeName = Path.GetFileName(exe);
                if (DesktopHelper.SamePath(p, exe)) return true;
                if (Directory.Exists(p))
                {
                    string dir = Path.GetFullPath(p).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                    if (exe.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return true;
                    if (File.Exists(Path.Combine(p, exeName))) return true;
                    return false;
                }
                return string.Equals(Path.GetFileName(p), exeName, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>文件或其所在文件夹从 from 移到 to 之后，exe 的新路径</summary>
        internal static string Relocate(string exe, string from, string to)
        {
            if (DesktopHelper.SamePath(exe, from)) return to;
            string prefix = from.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return Path.Combine(to, exe.Substring(prefix.Length));
            return exe;
        }

        void StartWatchdog()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(ExePath, "--watchdog " + Process.GetCurrentProcess().Id);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
            }
            catch (Exception ex) { Log.Write("启动守护进程失败: " + ex.Message); }
        }

        // ================= 格子 =================

        FenceForm ShowFence(FenceData f)
        {
            FenceForm form = new FenceForm(this, f);
            form.HandleDestroyed += OnFenceHandleDestroyed;
            forms.Add(form);
            form.Show();
            return form;
        }

        void OnFenceHandleDestroyed(object sender, EventArgs e)
        {
            FenceForm f = sender as FenceForm;
            if (f == null || exiting || f.ClosingByApp || f.RecreatingHandle) return;
            // 资源管理器重启时，挂在桌面下的窗口会被一起销毁；稍后重新创建
            forms.Remove(f);
            FenceData data = f.Data;
            Timer t = new Timer();
            t.Interval = 2000;
            t.Tick += delegate
            {
                t.Stop(); t.Dispose();
                try { f.Dispose(); } catch { }
                if (!exiting && Config.Fences.Contains(data)) ShowFence(data);
            };
            t.Start();
        }

        public void CreateFence(Point at)
        {
            FenceData f = new FenceData();
            f.Title = T.S("defaultNew");
            f.W = (int)(260 * Scale);
            f.H = (int)(280 * Scale);
            f.X = at.X; f.Y = at.Y;
            Rectangle wa = Screen.FromPoint(at).WorkingArea;
            if (f.X + f.W > wa.Right) f.X = Math.Max(wa.X, wa.Right - f.W - 20);
            if (f.Y + f.H > wa.Bottom) f.Y = Math.Max(wa.Y, wa.Bottom - f.H - 20);
            Config.Fences.Add(f);
            Save();
            ShowFence(f);
            FencesChanged();
        }

        public void DeleteFence(FenceForm form)
        {
            string msg = form.Data.Items.Count > 0
                ? T.F("deleteAskItems", form.Data.Title, form.Data.Items.Count)
                : T.F("deleteAsk", form.Data.Title);
            if (MessageBox.Show(msg, "NewDesk", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            List<string> failed = new List<string>();
            foreach (ItemData it in form.Data.Items)
                if (!ReleaseItem(it, false)) failed.Add(DesktopHelper.DisplayName(it.Path));
            if (failed.Count > 0)
            {
                MessageBox.Show(T.F("cantRelease", string.Join("\n", failed.ToArray())), "NewDesk");
                Save();
                return;
            }
            Config.Fences.Remove(form.Data);
            forms.Remove(form);
            if (Config.Fences.Count == 0 && Config.HideTray)
            {
                Config.HideTray = false; // 最后一个格子删掉了，托盘图标必须回来，否则找不到设置
                if (tray != null) tray.Visible = true;
            }
            form.ClosingByApp = true;
            form.Close();
            form.Dispose();
            Save();
            FencesChanged();
            if (form.Data.Items.Count > 0) ReshowDesktop();   // 一次刷新，让这个格子里的文件回到桌面
        }

        public void Save()
        {
            try { Config.Save(configFile); }
            catch (Exception ex) { Log.Write("保存配置失败: " + ex.Message); }
        }

        public void RenderAll()
        {
            foreach (FenceForm f in forms) f.Render();
        }

        FenceForm FormOf(FenceData d)
        {
            foreach (FenceForm f in forms) if (f.Data == d) return f;
            return null;
        }

        void Notify(string text)
        {
            try { if (tray != null) tray.ShowBalloonTip(5000, "NewDesk", text, ToolTipIcon.Info); } catch { }
        }

        // ================= 项目 =================

        /// <summary>移出格子：把收纳的文件放回桌面。返回 false 表示文件正被占用、没放回去。</summary>
        public bool ReleaseItem(ItemData it) { return ReleaseItem(it, true); }

        /// <summary>refresh=false 时不刷新桌面（批量移出时最后统一刷新一次）</summary>
        public bool ReleaseItem(ItemData it, bool refresh)
        {
            if (it.IsStored())
            {
                string err = Storage.Restore(it);
                if (err != null) return false;
                IconCache.Invalidate(it.Path);
            }
            it.StoredPath = null;
            if (refresh && DesktopHelper.IsOnDesktop(it.Path)) ReshowDesktop();
            return true;
        }

        /// <summary>移出格子并从列表删除（失败时提示，保留在格子里）</summary>
        public void RemoveItem(FenceForm src, ItemData it)
        {
            if (!src.Data.Items.Contains(it)) return;
            if (!ReleaseItem(it))
            {
                MessageBox.Show(T.F("cantRelease", DesktopHelper.DisplayName(it.Path)), "NewDesk");
                return;
            }
            src.Data.Items.Remove(it);
            src.ResetHover();
            Save();
            src.Render();
        }

        /// <summary>在移动前保存原整理框位置，供撤销时恢复格子成员。</summary>
        public void CaptureTransferPlacement(string source, TransferReceipt receipt)
        {
            foreach (FenceData f in Config.Fences)
            {
                for (int i = 0; i < f.Items.Count; i++)
                {
                    ItemData it = f.Items[i];
                    if (!DesktopHelper.SamePath(it.CurrentPath(), source) &&
                        !DesktopHelper.SamePath(it.Path, source) && !it.IsStoredPathOf(source)) continue;
                    receipt.FromFenceId = f.Id;
                    receipt.FromFenceIndex = i;
                    receipt.OriginalPath = it.Path;
                    receipt.StoredPath = it.StoredPath;
                    receipt.HiddenByUs = it.HiddenByUs;
                    receipt.AddedSystem = it.AddedSystem;
                    return;
                }
            }
        }

        /// <summary>只有文件确实移动成功才从格子里移除；复制绝不移除项目。</summary>
        public void CompleteFolderTransfers(List<TransferReceipt> completed)
        {
            if (completed == null || completed.Count == 0) return;
            bool changed = false;
            foreach (TransferReceipt receipt in completed)
            {
                if (receipt.Operation != "Move" || receipt.Status != "Done") continue;
                foreach (FenceData f in Config.Fences)
                {
                    for (int i = f.Items.Count - 1; i >= 0; i--)
                    {
                        ItemData it = f.Items[i];
                        if (!DesktopHelper.SamePath(it.Path, receipt.Source) &&
                            !it.IsStoredPathOf(receipt.Source)) continue;
                        f.Items.RemoveAt(i);
                        changed = true;
                    }
                }
                IconCache.Invalidate(receipt.Source);
            }
            if (changed)
            {
                foreach (FenceForm form in forms) form.ResetHover();
                Save();
                RenderAll();
            }
            RefreshDesktopItemsSoon();
        }

        void UndoLastFileMove()
        {
            List<TransferReceipt> restored = FileTransfers.UndoLast(null);
            bool changed = false;
            foreach (TransferReceipt receipt in restored)
            {
                if (string.IsNullOrEmpty(receipt.FromFenceId) ||
                    (receipt.Status != "Undone" && receipt.Status != "PendingBackup")) continue;
                foreach (FenceData fence in Config.Fences)
                {
                    if (fence.Id != receipt.FromFenceId) continue;
                    string originalPath = string.IsNullOrEmpty(receipt.OriginalPath) ? receipt.Source : receipt.OriginalPath;
                    if (fence.IndexOf(originalPath) >= 0) break;
                    ItemData item = new ItemData();
                    item.Path = originalPath;
                    item.StoredPath = receipt.StoredPath;
                    item.HiddenByUs = receipt.HiddenByUs;
                    item.AddedSystem = receipt.AddedSystem;
                    int index = Math.Max(0, Math.Min(receipt.FromFenceIndex, fence.Items.Count));
                    fence.Items.Insert(index, item);
                    changed = true;
                    break;
                }
            }
            if (changed) { Save(); RenderAll(); }
            if (restored.Count > 0) RefreshDesktopItemsSoon();
        }

        void ShowFileMoveHistory()
        {
            using (TransferHistoryDialog dialog = new TransferHistoryDialog()) dialog.ShowDialog();
        }

        /// <summary>格子之间 / 格子内部拖动</summary>
        public void DropItem(string srcFenceId, string path, FenceForm target, int index)
        {
            FenceData src = null;
            foreach (FenceData f in Config.Fences) if (f.Id == srcFenceId) { src = f; break; }
            if (src == null) return;
            int from = src.IndexOf(path);
            if (from < 0) return;
            if (src == target.Data)
            {
                src.MoveItem(from, index);
            }
            else
            {
                ItemData it = src.Items[from];
                src.Items.RemoveAt(from);
                if (index > target.Data.Items.Count) index = target.Data.Items.Count;
                target.Data.Items.Insert(index, it);
                FenceForm sf = FormOf(src);
                if (sf != null) { sf.ResetHover(); sf.Render(); }
            }
            target.ResetHover();
            Save();
        }

        /// <summary>从桌面/资源管理器拖进来的文件</summary>
        public void DropFiles(string[] files, FenceForm target, int index)
        {
            if (index < 0 || index > target.Data.Items.Count) index = target.Data.Items.Count;
            foreach (string raw in files)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string p = raw;
                if (DesktopHelper.SamePath(p, Storage.Root) || DesktopHelper.SamePath(p, AppConfig.DataDir)) continue;
                ItemData it = null;
                // 已在某个格子里：移过来
                foreach (FenceData f in Config.Fences)
                {
                    int i = f.IndexOf(p);
                    if (i >= 0)
                    {
                        it = f.Items[i];
                        if (f == target.Data && i < index) index--;
                        f.Items.RemoveAt(i);
                        if (f != target.Data) { FenceForm sf = FormOf(f); if (sf != null) { sf.ResetHover(); sf.Render(); } }
                        break;
                    }
                }
                if (it == null)
                {
                    it = new ItemData();
                    it.Path = p;
                }
                target.Data.Items.Insert(index, it);
                index++;

            }
            target.ResetHover();
            Save();
            RefreshDesktopItems();   // 马上从桌面上去掉
        }

        // ================= 文件变化 =================

        readonly Dictionary<string, DateTime> lastFileChangeAt = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        void StartWatchers()
        {
            foreach (string dir in new string[] { DesktopHelper.UserDesktop, DesktopHelper.CommonDesktop })
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                try
                {
                    FileSystemWatcher w = new FileSystemWatcher(dir);
                    w.IncludeSubdirectories = false;
                    w.InternalBufferSize = 65536; // 64KB，防止批量解压时缓冲区溢出丢事件
                    w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite;
                    w.SynchronizingObject = ui;
                    w.Renamed += OnRenamed;
                    w.Deleted += OnChanged;
                    w.Created += OnChanged;
                    w.Changed += OnChanged;
                    w.Error += OnWatcherError;
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                catch (Exception ex) { Log.Write("监视桌面失败: " + ex.Message); }
            }
        }

        void OnWatcherError(object sender, ErrorEventArgs e)
        {
            Exception ex = e.GetException();
            Log.Write("桌面文件监视缓冲区溢出或出错，触发全量刷新: " + (ex == null ? "" : ex.Message));
            InvalidateAllExistsCaches();
            RefreshDesktopItemsSoon();
            RenderAll();
        }

        public void InvalidateAllExistsCaches()
        {
            foreach (FenceForm f in forms) f.InvalidateExistsCache();
        }

        void OnRenamed(object sender, RenamedEventArgs e)
        {
            bool oldTemp = DesktopHelper.IsTempSaveFile(e.OldFullPath);
            bool newTemp = DesktopHelper.IsTempSaveFile(e.FullPath);

            // 1. 临时文件之间的改名，或原文件被改名为临时备份（Excel/WPS 原子保存第 2 步）：
            // 直接忽略，保住整理框和桌面原本的坑位，避免残留灰色临时文件。
            if (newTemp) return;

            // 2. 临时文件转正为正式文件（Excel/WPS 原子保存第 3 步）：
            // 坑位本来就绑在 e.FullPath 上，只需刷新图标和重绘，不走改名逻辑。
            if (oldTemp)
            {
                IconCache.Invalidate(e.FullPath);
                InvalidateAllExistsCaches();
                foreach (FenceData f in Config.Fences)
                    foreach (ItemData it in f.Items)
                        if (!it.IsStored() && DesktopHelper.SamePath(it.Path, e.FullPath))
                        {
                            FenceForm ff = FormOf(f);
                            if (ff != null) ff.Render();
                        }
                if (SurfaceActive) surface.OnFileChanged(e.FullPath);
                RefreshDesktopItemsSoon();
                return;
            }

            // 3. 用户正常的重命名
            bool changed = false;
            foreach (FenceData f in Config.Fences)
                foreach (ItemData it in f.Items)
                    if (!it.IsStored() && DesktopHelper.SamePath(it.Path, e.OldFullPath))
                    {
                        IconCache.Invalidate(it.Path);
                        it.Path = e.FullPath;
                        changed = true;
                    }
            InvalidateAllExistsCaches();
            if (changed) { Save(); RenderAll(); }
            if (SurfaceActive) surface.OnRenamed(e.OldFullPath, e.FullPath);
            RefreshDesktopItemsSoon();
        }

        void OnChanged(object sender, FileSystemEventArgs e)
        {
            // 忽略临时文件创建/修改/删除，减少无谓扫描
            if (DesktopHelper.IsTempSaveFile(e.FullPath)) return;

            if (e.ChangeType != WatcherChangeTypes.Changed)
            {
                InvalidateAllExistsCaches();
                RefreshDesktopItemsSoon();   // 桌面上新建/删除了文件
            }
            else
            {
                // 高频写入（如下载大文件）节流：同一文件 800ms 内只处理一次
                DateTime now = DateTime.UtcNow;
                DateTime prev;
                if (lastFileChangeAt.TryGetValue(e.FullPath, out prev) && (now - prev).TotalMilliseconds < 800)
                    return;
                if (lastFileChangeAt.Count > 256) lastFileChangeAt.Clear();
                lastFileChangeAt[e.FullPath] = now;

                if (SurfaceActive) surface.OnFileChanged(e.FullPath);
            }

            foreach (FenceData f in Config.Fences)
                foreach (ItemData it in f.Items)
                    if (DesktopHelper.SamePath(it.Path, e.FullPath))
                    {
                        IconCache.Invalidate(it.Path);
                        FenceForm ff = FormOf(f);
                        if (ff != null) ff.Render();
                    }
        }

        // ================= 托盘 =================

        void BuildTray()
        {
            tray = new NotifyIcon();
            tray.Icon = AppIcon();
            tray.Text = T.S("trayTip") + " v" + Program.Version;
            if (Config.Fences.Count == 0) Config.HideTray = false; // 没有格子时必须留个入口
            tray.Visible = !Config.HideTray;
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Opening += delegate { FillTrayMenu(tray.ContextMenuStrip); };
            FillTrayMenu(tray.ContextMenuStrip);
            tray.DoubleClick += delegate { CreateFence(Cursor.Position); };
        }

        void FillTrayMenu(ContextMenuStrip m)
        {
            m.Items.Clear();
            m.Items.Add(T.S("newFence"), null, delegate
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                int n = Config.Fences.Count;
                CreateFence(new Point(wa.X + (int)((120 + n * 30) * Scale), wa.Y + (int)((120 + n * 30) * Scale)));
            });

            bool allLocked = Config.Fences.Count > 0 && Config.Fences.TrueForAll(delegate(FenceData f) { return f.Locked; });
            m.Items.Add(allLocked ? T.S("unlockAll") : T.S("lockAll"), null, delegate
            {
                foreach (FenceData f in Config.Fences) f.Locked = !allLocked;
                Save(); RenderAll();
            });

            m.Items.Add(T.S("opacity"), null, delegate { ShowOpacityDialog(); });
            if (SurfaceActive) m.Items.Add(T.S("textStyle"), null, delegate { TextStyleDialog.Open(this, surface); });
            ToolStripMenuItem layoutMenu = new ToolStripMenuItem(T.S("layouts"));
            FillLayoutMenu(layoutMenu);
            m.Items.Add(layoutMenu);

            ToolStripMenuItem auto = new ToolStripMenuItem(T.S("autostart"));
            auto.Checked = IsAutoStart();
            auto.Click += delegate { SetAutoStart(!IsAutoStart(), false); };
            m.Items.Add(auto);

            ToolStripMenuItem lang = new ToolStripMenuItem(T.S("language"));
            for (int i = 0; i < T.Codes.Length; i++)
            {
                string code = T.Codes[i];
                ToolStripMenuItem li = new ToolStripMenuItem(T.NativeNames[i]);
                li.Checked = T.Current == code;
                li.Click += delegate { SetLanguage(code); };
                lang.DropDownItems.Add(li);
            }
            m.Items.Add(lang);

            ToolStripMenuItem hideTray = new ToolStripMenuItem(T.S("hideTray"));
            hideTray.Checked = Config.HideTray;
            hideTray.Click += delegate { SetTrayHidden(!Config.HideTray); };
            m.Items.Add(hideTray);

            ToolStripMenuItem undoMove = new ToolStripMenuItem(T.S("undoLastMove"));
            try { undoMove.Enabled = FileTransfers.CanUndo(FileTransfers.ReadHistory()); }
            catch { undoMove.Enabled = false; }
            undoMove.Click += delegate { UndoLastFileMove(); };
            m.Items.Add(undoMove);
            m.Items.Add(T.S("fileMoveHistory"), null, delegate { ShowFileMoveHistory(); });
            m.Items.Add(T.S("findMissing"), null, delegate { RelinkMissing(true); });
            ToolStripMenuItem loc = new ToolStripMenuItem(T.S("locations"));
            ToolStripMenuItem cfgInfo = new ToolStripMenuItem(T.S("configDir") + Paths.ConfigDir); cfgInfo.Enabled = false;
            loc.DropDownItems.Add(cfgInfo);
            loc.DropDownItems.Add(T.S("openConfig"), null, delegate { OpenFolder(Paths.ConfigDir); });
            loc.DropDownItems.Add(T.S("changeConfig"), null, delegate { ChangeConfigDir(); });
            loc.DropDownItems.Add(new ToolStripSeparator());
            loc.DropDownItems.Add(T.S("openLog"), null, delegate { OpenFolder(AppConfig.DataDir); });
            loc.DropDownItems.Add(T.S("resetLocations"), null, delegate { ResetLocations(); });
            m.Items.Add(loc);

            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(T.S("exit"), null, delegate { Exit(true); });
        }

        /// <summary>格子标题栏的齿轮按钮：弹出和托盘右键一样的设置菜单</summary>
        public void ShowSettingsMenu(Point screenPt)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            FillTrayMenu(m);
            m.Closed += delegate { ui.BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };
            m.Show(screenPt);
            try { ShellMenu.SetForegroundWindow(m.Handle); } catch { } // 格子不抢焦点，让菜单自己成为前台，点别处才会关
        }

        void SetTrayHidden(bool hide)
        {
            if (hide && Config.Fences.Count == 0) hide = false;
            Config.HideTray = hide;
            if (tray != null) tray.Visible = !hide;
            Save();
            if (hide) MessageBox.Show(T.S("trayHiddenInfo"), "NewDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>再次运行 NewDesk.exe 时：恢复托盘图标</summary>
        void ListenShowTray()
        {
            try
            {
                EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowTrayEventName);
                Thread th = new Thread(delegate()
                {
                    while (true)
                    {
                        ev.WaitOne();
                        try
                        {
                            ui.BeginInvoke((MethodInvoker)delegate
                            {
                                if (exiting) return;
                                Config.HideTray = false;
                                if (tray != null) { tray.Visible = true; Notify(T.S("trayRestored")); }
                                Save();
                            });
                        }
                        catch { }
                    }
                });
                th.IsBackground = true;
                th.Start();
            }
            catch (Exception ex) { Log.Write("监听恢复托盘失败: " + ex.Message); }
        }

        static void OpenFolder(string d)
        {
            try { Directory.CreateDirectory(d); Process.Start("explorer.exe", "\"" + d + "\""); } catch { }
        }

        static string PickFolder(string title, string start)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = title;
                dlg.ShowNewFolderButton = true;
                try { if (Directory.Exists(start)) dlg.SelectedPath = start; } catch { }
                return dlg.ShowDialog() == DialogResult.OK ? dlg.SelectedPath : null;
            }
        }

        /// <summary>更改配置文件位置：把当前配置写到新位置，旧文件删掉</summary>
        void ChangeConfigDir()
        {
            string d = PickFolder(T.S("pickConfig"), Paths.ConfigDir);
            if (d == null) return;
            ApplyConfigDir(d);
        }

        void ApplyConfigDir(string d)
        {
            string newFile = Path.Combine(d ?? AppConfig.DataDir, "config.xml");
            if (DesktopHelper.SamePath(newFile, configFile)) return;
            if (File.Exists(newFile) && MessageBox.Show(T.F("configExists", newFile), "NewDesk", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            string oldFile = configFile;
            try { Config.Save(newFile); }
            catch (Exception ex) { MessageBox.Show(T.S("moveFailed") + ex.Message, "NewDesk"); return; }
            try { Paths.SetConfigDir(d); }
            catch (Exception ex) { MessageBox.Show(T.S("moveFailed") + ex.Message, "NewDesk"); return; }
            configFile = newFile;
            try { if (File.Exists(oldFile)) File.Delete(oldFile); } catch { }
            MessageBox.Show(T.F("configChanged", newFile), "NewDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void ResetLocations()
        {
            if (!DesktopHelper.SamePath(configFile, AppConfig.DefaultFile)) ApplyConfigDir(null);
        }

        public void ShowOpacityDialog()
        {
            OpacityDialog.Open(this);
        }

        void SetLanguage(string code)
        {
            Config.Language = code;
            T.Set(code);
            if (tray != null) tray.Text = T.S("trayTip") + " v" + Program.Version;
            Save();
            RenderAll();
        }

        public bool IsOverFence(Point p)
        {
            foreach (FenceForm f in forms) if (f.Visible && f.Bounds.Contains(p)) return true;
            return false;
        }

        /// <summary>该点下面是不是桌面（包括挂在桌面上的其他整理软件的窗口）</summary>
        public static bool IsDesktopAt(Point p)
        {
            try
            {
                IntPtr h = Native.WindowFromPoint(new Native.POINT(p.X, p.Y));
                if (h == IntPtr.Zero) return false;
                IntPtr root = Native.GetAncestor(h, 2 /*GA_ROOT*/);
                if (root == IntPtr.Zero) root = h;
                string cls = Native.ClassOf(root);
                if (cls == "Progman" || cls == "WorkerW") return true;
                IntPtr progman = Native.FindWindow("Progman", null);
                IntPtr owner = Native.GetWindow(root, 4 /*GW_OWNER*/);
                if (owner != IntPtr.Zero && owner == progman) return true;
                Log.Write("拖出位置不是桌面，窗口类名: " + cls + " / " + Native.ClassOf(h));
                return false;
            }
            catch { return false; }
        }

        bool IsAutoStart()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                    return k != null && k.GetValue("NewDesk") != null;
            }
            catch { return false; }
        }

        void SetAutoStart(bool on, bool silent)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue("NewDesk", "\"" + ExePath + "\"");
                    else if (k.GetValue("NewDesk") != null) k.DeleteValue("NewDesk");
                }
            }
            catch (Exception ex)
            {
                Log.Write("设置开机启动失败: " + ex.Message);
                if (!silent) MessageBox.Show(T.S("autostartFailed") + ex.Message, "NewDesk");
            }
        }

        /// <summary>退出。restore=true：收纳的文件放回桌面（下次启动再收回来）；false：文件留在存放文件夹</summary>
        void Exit(bool restore)
        {
            exiting = true;
            if (retryTimer != null) retryTimer.Stop();
            if (winEventHook != IntPtr.Zero) { try { Native.UnhookWinEvent(winEventHook); } catch { } winEventHook = IntPtr.Zero; }
            foreach (FileSystemWatcher w in watchers) { try { w.EnableRaisingEvents = false; w.Dispose(); } catch { } }
            if (surfaceTimer != null) surfaceTimer.Stop();
            if (showHook != IntPtr.Zero) { try { Native.UnhookWinEvent(showHook); } catch { } showHook = IntPtr.Zero; }
            if (rescanTimer != null) rescanTimer.Stop();
            if (surface != null) { surface.ClosingByApp = true; try { surface.Close(); surface.Dispose(); } catch { } surface = null; }
            List<string> failed = Storage.RestoreAll(Config); // 旧版遗留的存放文件（一般已经没有了）
            DesktopIcons.ShowAll();                            // 让藏起来的图标重新显示
            Config.CleanExit = true;
            Save();
            if (failed.Count > 0)
                MessageBox.Show(T.F("restoreLater", string.Join("\n", failed.ToArray())), "NewDesk");
            foreach (FenceForm f in forms.ToArray()) { f.ClosingByApp = true; try { f.Close(); f.Dispose(); } catch { } }
            forms.Clear();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            ExitThread();
        }

        /// <summary>托盘用和 exe 一样的图标（取不到时用画的）</summary>
        static Icon AppIcon()
        {
            try
            {
                Icon ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ic != null) return new Icon(ic, SystemInformation.SmallIconSize);
            }
            catch { }
            return MakeTrayIcon();
        }

        static Icon MakeTrayIcon()
        {
            using (Bitmap b = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (Brush bg = new SolidBrush(Color.FromArgb(255, 40, 120, 220)))
                        g.FillRectangle(bg, 1, 1, 30, 30);
                    using (Brush w = new SolidBrush(Color.White))
                    {
                        g.FillRectangle(w, 5, 5, 10, 10);
                        g.FillRectangle(w, 17, 5, 10, 10);
                        g.FillRectangle(w, 5, 17, 10, 10);
                        g.FillRectangle(w, 17, 17, 10, 10);
                    }
                }
                return Icon.FromHandle(b.GetHicon());
            }
        }
    }

    /// <summary>
    /// 守护进程：主程序崩溃、卡死被结束时，刷新桌面，让藏起来的图标重新显示。不移动任何文件。
    /// </summary>
    static class Watchdog
    {
        public static void Run(int pid)
        {
            try
            {
                try
                {
                    using (Process p = Process.GetProcessById(pid)) { Native.TrimMemory(); p.WaitForExit(); }
                }
                catch (ArgumentException) { } // 主程序已经不在了
                Thread.Sleep(500);
                if (MainRunning()) return;    // 主程序又被打开了
                DesktopIcons.ShowAll();       // 图标列表若正被遮住，先显示出来，再刷新桌面
            }
            catch (Exception ex) { Log.Write("守护进程出错: " + ex); }
        }

        static bool MainRunning()
        {
            bool created;
            using (Mutex m = new Mutex(false, Program.SingleInstanceName, out created)) { }
            return !created;
        }
    }
}
