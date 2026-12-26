using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace NewDesk
{
    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDropTarget
    {
        [PreserveSig] int DragEnter([In, MarshalAs(UnmanagedType.Interface)] ComDataObject pDataObj, int grfKeyState, POINTL pt, ref int pdwEffect);
        [PreserveSig] int DragOver(int grfKeyState, POINTL pt, ref int pdwEffect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop([In, MarshalAs(UnmanagedType.Interface)] ComDataObject pDataObj, int grfKeyState, POINTL pt, ref int pdwEffect);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINTL { public int x, y; public POINTL(int x, int y) { this.x = x; this.y = y; } }

    /// <summary>
    /// 自绘的桌面图标层：NewDesk 运行时把系统的桌面图标列表藏起来，由这个窗口画出桌面上的所有图标
    /// （放进格子的不画），并处理点击、框选、双击打开、右键菜单、拖动、键盘快捷键。
    /// 文件本身一直在桌面文件夹里，从不移动；NewDesk 退出或崩溃时系统图标列表重新显示。
    /// </summary>
    class SurfaceForm : Form
    {
        public const string DragFormat = "NewDeskSurfaceItems";

        readonly Controller app;
        float S;
        int R(float v) { return (int)Math.Round(v * S); }

        // ---- 数据 ----
        List<DesktopItem> items = new List<DesktopItem>();
        Dictionary<string, DesktopItem> byKey = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Point> cellOf = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Point> saved = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, ItemBox> boxes = new Dictionary<string, ItemBox>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> known;     // 上次扫描时桌面上有的（用来判断哪些是新出现的）
        readonly HashSet<string> selection = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> hiddenAttr = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        class Pending { public Point Cell; public DateTime Until; }
        readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>(StringComparer.OrdinalIgnoreCase);
        Point pendingNewCell; DateTime pendingNewUntil = DateTime.MinValue;

        class ItemBox
        {
            public Rectangle Cell, Icon, Text, TextFull, Hit, HitFull;
        }

        DesktopGrid grid;
        Size nativeSpacing = Size.Empty;
        int iconPx;
        Font font;
        LabelRenderer labels;   // 用系统方式画文字（和 Windows 桌面一样）；为空时用 .NET 画（备用）
        int lineH, twoLineH;
        Rectangle vs;

        string hoverKey, dropKey;
        string focusKey;

        // ---- 画布（一直存在的 DIB，只重画变化的区域） ----
        IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero, oldBmp = IntPtr.Zero, bits = IntPtr.Zero;
        Bitmap canvas;
        Graphics cg;
        bool pushedOnce;

        public bool Busy;          // 菜单/拖动/执行命令期间不重新扫描（pidl 还在用）
        bool rescanPending;
        public bool ClosingByApp;

        public SurfaceForm(Controller app)
        {
            this.app = app;
            S = app.Scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "NewDesk";
            AllowDrop = true;
            MinimizeBox = false;
            MaximizeBox = false;
            KeyPreview = true;
            vs = SystemInformation.VirtualScreen;
            Bounds = vs;
            MakeFont();
            Disposed += delegate { dropPathTip.Dispose(); };
        }

        void MakeFont()
        {
            if (font != null) font.Dispose();
            string family; float pt;
            SystemIconFont(out family, out pt);
            AppConfig c = app.Config;
            if (!string.IsNullOrEmpty(c.IconFont)) family = c.IconFont;
            if (c.IconFontSize > 0) pt = c.IconFontSize;
            FontStyle st = c.IconFontBold ? FontStyle.Bold : FontStyle.Regular;
            try { font = new Font(family, pt * 96f / 72f * S, st, GraphicsUnit.Pixel); }
            catch { SystemIconFont(out family, out pt); font = new Font(family, pt * 96f / 72f * S, st, GraphicsUnit.Pixel); }
            int lv = (int)Math.Round(255 * Math.Max(30, Math.Min(100, c.IconTextBrightness)) / 100.0);
            textColor = Color.FromArgb(255, lv, lv, lv);
            lineH = font.Height;
            twoLineH = lineH * 2;
            MeasureLines();
            if (labels == null && !labelsFailed)
            {
                labels = LabelRenderer.TryCreate(c.IconFont, c.IconFontSize, c.IconFontBold, c.IconTextBrightness, S);
                if (labels == null) labelsFailed = true;
            }
            else if (labels != null)
            {
                try { labels.SetStyle(c.IconFont, c.IconFontSize, c.IconFontBold, c.IconTextBrightness, S); }
                catch (Exception ex) { Log.Write("文字设置失败: " + ex.Message); labels.Dispose(); labels = null; labelsFailed = true; }
            }
            if (labels != null) { lineH = labels.LineHeight; twoLineH = lineH * 2; }
        }

        bool labelsFailed;

        Color textColor = Color.White;

        /// <summary>系统桌面图标用的字体和字号</summary>
        public static void SystemIconFont(out string family, out float pt)
        {
            family = "Microsoft YaHei UI"; pt = 9f;
            try { Font f = SystemFonts.IconTitleFont; family = f.FontFamily.Name; pt = f.SizeInPoints; } catch { }
        }

        /// <summary>改了文字设置：马上重画</summary>
        public void ApplyTextStyle()
        {
            MakeFont();
            MeasureAll();
            RedrawAll();
        }

        /// <summary>
        /// 右键"刷新"/F5：和系统桌面一样，图标先消失一下再重新出现；图标、缩略图全部重新读取，桌面上的文件重新扫描。
        /// </summary>
        public void HardRefresh()
        {
            try { DesktopIcons.RefreshNativeView(); } catch { }
            if (labels != null) labels.ClearCache();
            DesktopItems.ForgetAll();
            List<DesktopItem> keepItems = items;
            items = new List<DesktopItem>();
            RedrawAll();                      // 先清空（看得出刷新了）
            items = keepItems;
            Timer t = new Timer();
            t.Interval = 120;
            t.Tick += delegate
            {
                t.Stop(); t.Dispose();
                if (IsDisposed) return;
                Rescan(true);
                app.RenderAll();              // 格子里的图标也重新读
            };
            t.Start();
        }

        /// <summary>实际画出来的一行、两行有多高（和 font.Height 可能差一两个像素，差了"最多两行"就会只剩一行）</summary>
        void MeasureLines()
        {
            try
            {
                using (Bitmap b = new Bitmap(4, 4))
                using (Graphics g = Graphics.FromImage(b))
                using (StringFormat sf = NameFormat(true))
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    int one = (int)Math.Ceiling(g.MeasureString("国Ag", font, 1000, sf).Height);
                    int two = (int)Math.Ceiling(g.MeasureString("国Ag\n国Ag", font, 1000, sf).Height);
                    if (one > 0) lineH = one;
                    if (two > one) twoLineH = two + 1;
                }
            }
            catch { }
        }

        static int SystemIconSize()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("IconSize");
                        if (v is int && (int)v >= 16 && (int)v <= 256) return (int)v;
                    }
                }
            }
            catch { }
            return 48;
        }

        /// <summary>当前的图标大小（未缩放的值：32 小 / 48 中 / 96 大）</summary>
        int LogicalIconSize
        {
            get
            {
                if (app.Config.IconSize > 0) return app.Config.IconSize;
                // 和系统桌面现在的大小一样（读不到再看注册表）
                if (nativeIconPx < 0) { try { nativeIconPx = DesktopIcons.NativeIconSize(); } catch { nativeIconPx = 0; } }
                if (nativeIconPx > 0) return (int)Math.Round(nativeIconPx / S);
                return SystemIconSize();
            }
        }
        int nativeIconPx = -1;

        // ================= 初始化 =================

        /// <summary>
        /// 第一次显示前调用：读取系统桌面原来的图标位置和间距（必须在藏起系统图标列表之前），
        /// 网格的间距、起点和系统桌面完全一致，所以图标都在原来的位置上。
        /// </summary>
        public void Prepare()
        {
            Dictionary<string, Point> native = new Dictionary<string, Point>();
            try { native = DesktopItems.NativePositions(out nativeSpacing); }
            catch (Exception ex) { Log.Write("读取系统桌面图标位置出错: " + ex.Message); }
            iconPx = Math.Max(16, Math.Min(256, (int)Math.Round(LogicalIconSize * S)));
            AppConfig c = app.Config;
            if (c.GridCellW <= 0 || c.GridCellH <= 0)
            {
                // 第一次（或 1.0.0 留下的配置）：按系统桌面的网格来，图标位置重新从系统桌面读
                c.Icons.Clear();
                Rectangle pa = Screen.PrimaryScreen.WorkingArea;
                Size cell; Point off;
                DeriveGrid(native, nativeSpacing, pa, MinCell(), out cell, out off);
                c.GridCellW = cell.Width; c.GridCellH = cell.Height;
                c.GridOffX = off.X; c.GridOffY = off.Y;
                c.GridIconSize = LogicalIconSize;
                if (!c.IconsImported) c.HideIcons = SystemHidesIcons();
                Log.Write("桌面网格：间距 " + cell.Width + "x" + cell.Height + "，起点偏移 " + off.X + "," + off.Y + "（系统间距 " + nativeSpacing.Width + "x" + nativeSpacing.Height + "，读到 " + native.Count + " 个图标位置）");
            }
            grid = MakeGrid();
            foreach (IconPos p in c.Icons)
                if (p != null && !string.IsNullOrEmpty(p.Key) && !saved.ContainsKey(p.Key))
                    saved[p.Key] = grid.CellAt(new Point(p.X, p.Y));
            int imported = 0;
            foreach (KeyValuePair<string, Point> kv in native)
            {
                if (saved.ContainsKey(kv.Key)) continue;
                // 系统图标的左上角就是它那一格的左上角；往里挪一点再算，避免正好压在格线上
                saved[kv.Key] = grid.CellAt(new Point(kv.Value.X + grid.Cell.Width / 4, kv.Value.Y + grid.Cell.Height / 4));
                imported++;
            }
            if (imported > 0) Log.Write("导入系统桌面图标位置 " + imported + " 个");
            Rescan();
        }

        /// <summary>能放下图标和两行名字的最小格子</summary>
        Size MinCell()
        {
            return new Size(Math.Max(iconPx + R(20), R(70)), iconPx + R(2) + R(3) + twoLineH + R(4));
        }

        /// <summary>
        /// 从系统桌面的图标位置推算网格：间距 = 相邻两列/两行图标的最小距离（读不到就用系统报告的间距），
        /// 起点 = 大多数图标对齐的那条格线。纯计算，自测里有用例。
        /// </summary>
        public static void DeriveGrid(Dictionary<string, Point> native, Size reported, Rectangle primary, Size min, out Size cell, out Point off)
        {
            List<int> xs = new List<int>(), ys = new List<int>();
            foreach (Point p in native.Values)
            {
                if (!primary.Contains(p)) continue;
                if (!xs.Contains(p.X)) xs.Add(p.X);
                if (!ys.Contains(p.Y)) ys.Add(p.Y);
            }
            int sx = MinGap(xs, min.Width / 2), sy = MinGap(ys, min.Height / 2);
            if (sx <= 0) sx = reported.Width >= min.Width / 2 && reported.Width <= min.Width * 4 ? reported.Width : min.Width;
            if (sy <= 0) sy = reported.Height >= min.Height / 2 && reported.Height <= min.Height * 4 ? reported.Height : min.Height;
            cell = new Size(sx, sy);
            off = new Point(MostCommonMod(native, primary, true, sx), MostCommonMod(native, primary, false, sy));
        }

        static int MinGap(List<int> v, int atLeast)
        {
            v.Sort();
            int best = 0;
            for (int i = 1; i < v.Count; i++)
            {
                int d = v[i] - v[i - 1];
                if (d >= Math.Max(8, atLeast) && (best == 0 || d < best)) best = d;
            }
            return best;
        }

        static int MostCommonMod(Dictionary<string, Point> native, Rectangle primary, bool horizontal, int step)
        {
            Dictionary<int, int> count = new Dictionary<int, int>();
            foreach (Point p in native.Values)
            {
                if (!primary.Contains(p)) continue;
                int d = horizontal ? p.X - primary.X : p.Y - primary.Y;
                int m = ((d % step) + step) % step;
                int n; count.TryGetValue(m, out n); count[m] = n + 1;
            }
            int best = -1, bestN = 0;
            foreach (KeyValuePair<int, int> kv in count) if (kv.Value > bestN) { bestN = kv.Value; best = kv.Key; }
            return best < 0 ? 2 : best;
        }

        Size CellSize()
        {
            AppConfig c = app.Config;
            Size min = MinCell();
            if (c.GridCellW <= 0 || c.GridCellH <= 0) return min;
            // 改了图标大小：间距跟着同样加减（和系统桌面切换大/中/小图标一样）
            int diff = (int)Math.Round((LogicalIconSize - (c.GridIconSize > 0 ? c.GridIconSize : LogicalIconSize)) * S);
            return new Size(Math.Max(min.Width / 2, c.GridCellW + diff), Math.Max(min.Height / 2, c.GridCellH + diff));
        }

        DesktopGrid MakeGrid()
        {
            Screen[] all = Screen.AllScreens;
            List<Rectangle> areas = new List<Rectangle>();
            areas.Add(Screen.PrimaryScreen.WorkingArea);
            foreach (Screen s in all) if (!s.Primary) areas.Add(s.WorkingArea);
            Rectangle pa = Screen.PrimaryScreen.WorkingArea;
            AppConfig c = app.Config;
            Point origin = c.GridCellW > 0 ? new Point(pa.X + c.GridOffX, pa.Y + c.GridOffY) : new Point(pa.X + R(2), pa.Y + R(2));
            return new DesktopGrid(origin, CellSize(), areas.ToArray(), app.FenceRects());
        }

        /// <summary>右键 → 查看 → 大/中/小图标</summary>
        public void SetIconSize(int logical)
        {
            app.Config.IconSize = logical;
            iconPx = Math.Max(16, Math.Min(256, (int)Math.Round(logical * S)));
            try { DesktopIcons.SetNativeIconSize(iconPx); } catch { }
            app.Save();
            Relayout(null);
        }

        // ================= 扫描、排列 =================

        string lastSignature;

        /// <summary>force=false 时：桌面上的东西没变化就只更新系统图标（回收站空/满），不整屏重画</summary>
        public void Rescan() { Rescan(true); }

        public void Rescan(bool force)
        {
            if (IsDisposed) return;
            if (Busy) { rescanPending = true; return; }
            rescanPending = false;
            List<DesktopItem> fresh;
            try { fresh = DesktopItems.Enumerate(); }
            catch (Exception ex) { Log.Write("读取桌面项目出错: " + ex.Message); return; }
            HashSet<string> fenced = app.FencedKeys();
            bool hideAll = HideIconsSetting();
            if (!force)
            {
                System.Text.StringBuilder sig = new System.Text.StringBuilder();
                sig.Append(hideAll).Append('|');
                foreach (DesktopItem it in fresh) sig.Append(it.Key).Append('*').Append(it.Name).Append('|');
                foreach (string k in fenced) sig.Append(k).Append('#');
                string ss = sig.ToString();
                if (ss == lastSignature && pending.Count == 0 && DateTime.Now > pendingNewUntil)
                {
                    foreach (DesktopItem it in fresh) it.Dispose();
                    List<string> virt = new List<string>();
                    foreach (DesktopItem it in items) if (it.IsVirtual) { DesktopItems.ForgetIcon(it.Key); virt.Add(it.Key); }
                    if (virt.Count > 0) RedrawKeys(virt.ToArray());
                    return;
                }
                lastSignature = ss;
            }
            else lastSignature = null;
            List<DesktopItem> keep = new List<DesktopItem>();
            foreach (DesktopItem it in fresh)
            {
                if (hideAll || fenced.Contains(Norm(it.Key)) || byKeyContains(keep, it.Key)) { it.Dispose(); continue; }
                keep.Add(it);
            }
            foreach (DesktopItem old in items) old.Dispose();
            items = keep;
            byKey = new Dictionary<string, DesktopItem>(StringComparer.OrdinalIgnoreCase);
            hiddenAttr.Clear();
            foreach (DesktopItem it in items)
            {
                byKey[it.Key] = it;
                if (it.IsVirtual) DesktopItems.ForgetIcon(it.Key);   // 回收站空/满图标会变
                else
                {
                    try { if ((File.GetAttributes(it.Key) & FileAttributes.Hidden) != 0) hiddenAttr.Add(it.Key); } catch { }
                }
            }
            // 新出现的项目（右键新建、粘贴）放到刚才右键的位置
            if (known != null && DateTime.Now < pendingNewUntil)
            {
                foreach (DesktopItem it in items)
                    if (!known.Contains(it.Key) && !saved.ContainsKey(it.Key) && !pending.ContainsKey(it.Key))
                    {
                        pending[it.Key] = new Pending { Cell = pendingNewCell, Until = DateTime.Now.AddSeconds(5) };
                        pendingNewCell = new Point(pendingNewCell.X, pendingNewCell.Y + 1);
                    }
            }
            known = new HashSet<string>(byKey.Keys, StringComparer.OrdinalIgnoreCase);
            selection.RemoveWhere(delegate(string k) { return !byKey.ContainsKey(k); });
            if (hoverKey != null && !byKey.ContainsKey(hoverKey)) hoverKey = null;
            if (focusKey != null && !byKey.ContainsKey(focusKey)) focusKey = null;
            Relayout(null);
        }

        static bool byKeyContains(List<DesktopItem> l, string key)
        {
            foreach (DesktopItem d in l) if (string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static string Norm(string p) { return string.IsNullOrEmpty(p) ? "" : p.TrimEnd('\\', '/'); }

        /// <summary>右键 → 查看 → "显示桌面图标"关掉了</summary>
        bool HideIconsSetting() { return app.Config.HideIcons; }

        /// <summary>系统桌面里"显示桌面图标"是否关着（第一次运行时沿用）</summary>
        static bool SystemHidesIcons()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"))
                {
                    if (k != null) { object v = k.GetValue("HideIcons"); if (v is int) return (int)v != 0; }
                }
            }
            catch { }
            return false;
        }

        /// <summary>重新排列并整体重画。moved = 这次被用户挪动的项目（遇到占用时由它们让开）</summary>
        public void Relayout(ICollection<string> moved)
        {
            if (IsDisposed || grid == null) return;
            grid = MakeGrid();
            // 等待放置的（拖进来、新建的）
            List<string> expired = new List<string>();
            List<string> placedNow = new List<string>();
            foreach (KeyValuePair<string, Pending> kv in pending)
            {
                if (byKey.ContainsKey(kv.Key)) { saved[kv.Key] = kv.Value.Cell; placedNow.Add(kv.Key); expired.Add(kv.Key); }
                else if (DateTime.Now > kv.Value.Until) expired.Add(kv.Key);
            }
            foreach (string k in expired) pending.Remove(k);
            HashSet<string> last = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (moved != null) foreach (string k in moved) last.Add(k);
            foreach (string k in placedNow) last.Add(k);
            if (app.Config.AutoArrange) Compact();
            List<string> keys = new List<string>();
            foreach (DesktopItem it in items) if (!last.Contains(it.Key)) keys.Add(it.Key);
            foreach (DesktopItem it in items) if (last.Contains(it.Key)) keys.Add(it.Key);
            Dictionary<string, Point> res = grid.Arrange(keys, saved);
            bool changed = placedNow.Count > 0 || (moved != null && moved.Count > 0);
            foreach (KeyValuePair<string, Point> kv in res)
            {
                Point s;
                if (!saved.TryGetValue(kv.Key, out s)) { saved[kv.Key] = kv.Value; changed = true; }
                else if (s != kv.Value && grid.Usable(s))
                {
                    // 保存的位置被别的图标占了（不是被格子挡住）：以实际位置为准，避免下次来回跳
                    saved[kv.Key] = kv.Value; changed = true;
                }
            }
            cellOf = res;
            MeasureAll();
            if (changed) SavePositions();
            RedrawAll();
        }

        void MeasureAll()
        {
            boxes.Clear();
            if (cg == null) return;
            using (StringFormat sf = NameFormat(true))
            {
                foreach (DesktopItem it in items)
                {
                    Point c;
                    if (!cellOf.TryGetValue(it.Key, out c)) continue;
                    ItemBox b = new ItemBox();
                    b.Cell = grid.CellRect(c);
                    b.Icon = new Rectangle(b.Cell.X + (b.Cell.Width - iconPx) / 2, b.Cell.Y + R(2), iconPx, iconPx);
                    int tw = b.Cell.Width - R(6);
                    int fh, h2;
                    if (labels != null)
                    {
                        fh = Math.Min(lineH * 8, labels.Measure(it.Name ?? "", tw));
                        h2 = Math.Min(fh, twoLineH);
                    }
                    else
                    {
                        SizeF full = cg.MeasureString(it.Name ?? "", font, tw, sf);
                        fh = Math.Max(lineH, Math.Min(lineH * 8, (int)Math.Ceiling(full.Height) + 1));
                        h2 = Math.Min(fh + 1, twoLineH);
                    }
                    int tx = b.Cell.X + R(3), ty = b.Icon.Bottom + R(3);
                    b.Text = new Rectangle(tx, ty, tw, h2);
                    b.TextFull = new Rectangle(tx, ty, tw, fh);
                    int hx = b.Cell.X + R(1), hy = b.Cell.Y + R(1), hw = b.Cell.Width - R(2);
                    b.Hit = new Rectangle(hx, hy, hw, b.Text.Bottom + R(3) - hy);
                    b.HitFull = new Rectangle(hx, hy, hw, b.TextFull.Bottom + R(3) - hy);
                    boxes[it.Key] = b;
                }
            }
        }

        void SavePositions()
        {
            if (grid == null) return;
            HashSet<string> fenced = app.FencedKeys();
            List<IconPos> list = new List<IconPos>();
            foreach (KeyValuePair<string, Point> kv in saved)
            {
                // 只留现在桌面上的，和放在格子里的（移出格子时回到原来的位置）
                if (!byKey.ContainsKey(kv.Key) && !fenced.Contains(Norm(kv.Key))) continue;
                Rectangle r = grid.CellRect(kv.Value);
                IconPos p = new IconPos();
                p.Key = kv.Key; p.X = r.X + r.Width / 2; p.Y = r.Y + r.Height / 2;
                list.Add(p);
            }
            list.Sort(delegate(IconPos a, IconPos b) { return string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase); });
            app.Config.Icons = list;
            app.Config.IconsImported = true;
            app.Save();
        }

        public enum SortMode { Name, Size, Type, Date }

        static long SizeOf(DesktopItem it)
        {
            if (it.IsVirtual || it.IsFolder) return -1;
            try { return new FileInfo(it.Key).Length; } catch { return 0; }
        }

        static DateTime DateOf(DesktopItem it)
        {
            if (it.IsVirtual) return DateTime.MaxValue;
            try { return File.GetLastWriteTime(it.Key); } catch { return DateTime.MinValue; }
        }

        /// <summary>右键 → 排序方式：和系统桌面一样，系统图标在最前，然后文件夹，再按选的方式排</summary>
        public void ArrangeBy(SortMode mode)
        {
            // 和系统桌面一样：换一种排序方式时从小到大；再点一次同一种，顺序反过来
            AppConfig cf = app.Config;
            if (cf.LastSort == (int)mode) cf.SortDesc = !cf.SortDesc;
            else cf.SortDesc = false;
            cf.LastSort = (int)mode;
            cf.SortMode = (int)mode;
            bool desc = cf.SortDesc;
            List<DesktopItem> l = new List<DesktopItem>(items);
            Dictionary<string, long> size = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, DateTime> date = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (DesktopItem it in l)
            {
                if (mode == SortMode.Size) size[it.Key] = SizeOf(it);
                if (mode == SortMode.Date) date[it.Key] = DateOf(it);
            }
            l.Sort(delegate(DesktopItem a, DesktopItem b)
            {
                int ra = a.IsVirtual ? 0 : a.IsFolder ? 1 : 2, rb = b.IsVirtual ? 0 : b.IsFolder ? 1 : 2;
                if (ra != rb) return ra.CompareTo(rb);
                int r = 0;
                if (mode == SortMode.Size) r = size[a.Key].CompareTo(size[b.Key]);
                else if (mode == SortMode.Type)
                    r = string.Compare(a.IsVirtual ? "" : Path.GetExtension(a.Key), b.IsVirtual ? "" : Path.GetExtension(b.Key), StringComparison.OrdinalIgnoreCase);
                else if (mode == SortMode.Date) r = date[a.Key].CompareTo(date[b.Key]);   // 递增 = 旧的在前
                if (r == 0) r = StrCmpLogicalW(a.Name ?? "", b.Name ?? "");
                return desc ? -r : r;
            });
            foreach (DesktopItem it in l) saved.Remove(it.Key);
            HashSet<Point> used = new HashSet<Point>();
            foreach (DesktopItem it in l)
            {
                Point c = grid.FirstFree(used);
                used.Add(c);
                saved[it.Key] = c;
            }
            Relayout(null);
            SavePositions();
        }

        /// <summary>自动排列：按现在的先后顺序（先列后行）从左上角依次排紧</summary>
        void Compact()
        {
            List<DesktopItem> l = new List<DesktopItem>(items);
            l.Sort(delegate(DesktopItem a, DesktopItem b)
            {
                Point ca, cb;
                bool ha = saved.TryGetValue(a.Key, out ca), hb = saved.TryGetValue(b.Key, out cb);
                if (ha != hb) return ha ? -1 : 1;
                if (!ha) return 0;
                return ca.X != cb.X ? ca.X.CompareTo(cb.X) : ca.Y.CompareTo(cb.Y);
            });
            HashSet<Point> used = new HashSet<Point>();
            foreach (DesktopItem it in l)
            {
                Point c = grid.FirstFree(used);
                used.Add(c);
                saved[it.Key] = c;
            }
        }

        public void SetAutoArrange(bool on)
        {
            app.Config.AutoArrange = on;
            Relayout(null);
            SavePositions();
        }

        public void SetHideIcons(bool hide)
        {
            app.Config.HideIcons = hide;
            app.Save();
            Rescan();
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrCmpLogicalW(string a, string b);

        /// <summary>文件改名：位置跟着走</summary>
        public void OnRenamed(string oldPath, string newPath)
        {
            Point c;
            if (saved.TryGetValue(oldPath, out c)) { saved.Remove(oldPath); saved[newPath] = c; }
            if (selection.Remove(oldPath)) selection.Add(newPath);
            DesktopItems.ForgetIcon(oldPath);
        }

        public void OnFileChanged(string path)
        {
            DesktopItems.ForgetIcon(path);
            ItemBox b;
            if (boxes.TryGetValue(path, out b)) Redraw(b.HitFull);
        }

        /// <summary>某个文件（从格子里移出来、拖进来的）要放到指定位置</summary>
        public void PlaceAt(string key, Point screenPt)
        {
            if (grid == null) return;
            pending[key] = new Pending { Cell = grid.CellAt(screenPt), Until = DateTime.Now.AddSeconds(30) };
        }

        public Point CellAtScreen(Point p) { return grid == null ? Point.Empty : grid.CellAt(p); }

        // ================= 窗口 =================

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        IntPtr desktopHost = IntPtr.Zero;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            CreateCanvas();
            AttachToDesktop();
            Native.AllowDarkMenus(Handle);
        }

        public bool AttachToDesktop()
        {
            try
            {
                IntPtr host = Native.FindDesktopHost();
                if (host == IntPtr.Zero) return false;
                Native.SetWindowLongPtr(Handle, Native.GWL_HWNDPARENT, host);
                desktopHost = host;
                PlaceAboveDesktop();
                return true;
            }
            catch (Exception ex) { Log.Write("图标层挂载桌面失败: " + ex.Message); return false; }
        }

        void PlaceAboveDesktop()
        {
            if (desktopHost == IntPtr.Zero) return;
            IntPtr prev = Native.GetWindow(desktopHost, Native.GW_HWNDPREV);
            if (prev == Handle) return;
            Native.SetWindowPos(Handle, prev == IntPtr.Zero ? IntPtr.Zero : prev, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        /// <summary>定时自检：桌面窗口换了就重新挂上；被压到桌面下面就提上来；屏幕范围变了就跟着变</summary>
        public void Guard()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                if (!Native.IsWindowVisible(Handle) || Native.IsIconic(Handle)) Native.ShowWindow(Handle, 4 /*SW_SHOWNOACTIVATE*/);
                IntPtr host = Native.FindDesktopHost();
                if (host != IntPtr.Zero && host != desktopHost) AttachToDesktop();
                else if (desktopHost != IntPtr.Zero && Native.GetWindow(desktopHost, Native.GW_HWNDPREV) != Handle) PlaceAboveDesktop();
                if (SystemInformation.VirtualScreen != vs) OnDisplayChanged();
            }
            catch (Exception ex) { Log.Write("图标层自检出错: " + ex.Message); }
        }

        public void OnDisplayChanged()
        {
            Rectangle nv = SystemInformation.VirtualScreen;
            if (nv != vs)
            {
                vs = nv;
                Bounds = vs;
                CreateCanvas();
            }
            Relayout(null);
        }

        protected override void WndProc(ref Message m)
        {
            if (activeShellMenu != null && activeShellMenu.HandleMessage(ref m)) return;
            switch (m.Msg)
            {
                case Native.WM_WINDOWPOSCHANGING:
                    try
                    {
                        Native.WINDOWPOS wp = (Native.WINDOWPOS)Marshal.PtrToStructure(m.LParam, typeof(Native.WINDOWPOS));
                        bool dirty = false;
                        if ((wp.flags & Native.SWP_NOZORDER) == 0)
                        {
                            // 永远紧贴在桌面窗口上面（格子在它上面，普通窗口更上面）
                            if (desktopHost == IntPtr.Zero) wp.hwndInsertAfter = Native.HWND_BOTTOM;
                            else
                            {
                                IntPtr prev = Native.GetWindow(desktopHost, Native.GW_HWNDPREV);
                                if (prev == Handle) wp.flags |= Native.SWP_NOZORDER;
                                else wp.hwndInsertAfter = prev;
                            }
                            dirty = true;
                        }
                        if (dirty) Marshal.StructureToPtr(wp, m.LParam, false);
                    }
                    catch { }
                    break;
                case 0x0112: /*WM_SYSCOMMAND*/
                    {
                        int cmd = m.WParam.ToInt32() & 0xFFF0;
                        if (cmd == 0xF020 || cmd == 0xF030) return;   // 不允许最小化/最大化
                        if (cmd == 0xF060 /*SC_CLOSE*/)
                        {
                            // 在桌面上按 Alt+F4：和系统桌面一样弹出"关闭 Windows"
                            IntPtr progman = Native.FindWindow("Progman", null);
                            if (progman != IntPtr.Zero) Native.PostMessage(progman, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
                            return;
                        }
                        break;
                    }
                case 0x0011: /*WM_QUERYENDSESSION*/
                    app.OnSessionEnding();
                    break;
                case 0x0016: /*WM_ENDSESSION*/
                    if (m.WParam != IntPtr.Zero) app.OnSessionEnding();
                    break;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!ClosingByApp && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                FreeCanvas();
                if (font != null) { font.Dispose(); font = null; }
                if (labels != null) { labels.Dispose(); labels = null; }
                foreach (DesktopItem it in items) it.Dispose();
                items.Clear();
            }
            base.Dispose(disposing);
        }

        // ================= 画布 =================

        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref Native.BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);

        [StructLayout(LayoutKind.Sequential)]
        struct ULWINFO
        {
            public int cbSize; public IntPtr hdcDst; public IntPtr pptDst; public IntPtr psize; public IntPtr hdcSrc;
            public IntPtr pptSrc; public uint crKey; public IntPtr pblend; public uint dwFlags; public IntPtr prcDirty;
        }
        [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindowIndirect(IntPtr hwnd, ref ULWINFO info);

        void FreeCanvas()
        {
            if (cg != null) { cg.Dispose(); cg = null; }
            if (canvas != null) { canvas.Dispose(); canvas = null; }
            if (memDc != IntPtr.Zero)
            {
                if (oldBmp != IntPtr.Zero) Native.SelectObject(memDc, oldBmp);
                Native.DeleteDC(memDc); memDc = IntPtr.Zero; oldBmp = IntPtr.Zero;
            }
            if (dib != IntPtr.Zero) { Native.DeleteObject(dib); dib = IntPtr.Zero; }
            bits = IntPtr.Zero;
            pushedOnce = false;
        }

        void CreateCanvas()
        {
            FreeCanvas();
            int w = Math.Max(1, vs.Width), h = Math.Max(1, vs.Height);
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            try
            {
                Native.BITMAPINFOHEADER bh = new Native.BITMAPINFOHEADER();
                bh.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                bh.biWidth = w; bh.biHeight = -h; bh.biPlanes = 1; bh.biBitCount = 32;
                dib = CreateDIBSection(screen, ref bh, 0, out bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero) { Log.Write("创建图标层画布失败（" + w + "x" + h + "）"); dib = IntPtr.Zero; return; }
                memDc = Native.CreateCompatibleDC(screen);
                oldBmp = Native.SelectObject(memDc, dib);
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screen); }
            canvas = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, bits);
            cg = Graphics.FromImage(canvas);
            cg.TranslateTransform(-vs.X, -vs.Y);
            cg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            cg.SmoothingMode = SmoothingMode.None;
        }

        public void RedrawAll() { Redraw(vs); }

        static readonly Color Bg = Color.FromArgb(1, 0, 0, 0);   // 几乎透明，但能接收鼠标点击

        void Redraw(Rectangle dirty)
        {
            if (cg == null || IsDisposed) return;
            dirty.Intersect(vs);
            if (dirty.Width <= 0 || dirty.Height <= 0) return;
            try
            {
                cg.ResetClip();
                cg.SetClip(dirty);
                cg.CompositingMode = CompositingMode.SourceCopy;
                using (SolidBrush clear = new SolidBrush(Color.FromArgb(0, 0, 0, 0))) cg.FillRectangle(clear, dirty);
                using (SolidBrush bg = new SolidBrush(Bg))
                    foreach (Rectangle a in grid == null ? new Rectangle[0] : grid.Areas)
                    {
                        Rectangle r = Rectangle.Intersect(a, dirty);
                        if (r.Width > 0 && r.Height > 0) cg.FillRectangle(bg, r);
                    }
                cg.CompositingMode = CompositingMode.SourceOver;
                // 先画没选中的，再画选中的（选中时名字完整显示，可能盖住下面一格）
                for (int pass = 0; pass < 2; pass++)
                    foreach (DesktopItem it in items)
                    {
                        bool sel = selection.Contains(it.Key);
                        if ((pass == 1) != sel) continue;
                        ItemBox b;
                        if (!boxes.TryGetValue(it.Key, out b)) continue;
                        bool expand = sel && selection.Count == 1;
                        if (!(expand ? b.HitFull : b.Hit).IntersectsWith(dirty)) continue;
                        DrawItem(it, b, sel, expand);
                    }
                if (band != Rectangle.Empty)
                {
                    using (SolidBrush f = new SolidBrush(Color.FromArgb(70, 51, 153, 255)))
                    using (Pen p = new Pen(Color.FromArgb(200, 51, 153, 255)))
                    {
                        cg.FillRectangle(f, band);
                        cg.DrawRectangle(p, band.X, band.Y, band.Width - 1, band.Height - 1);
                    }
                }
                if (ghostVisible) DrawGhost();
                cg.Flush(FlushIntention.Sync);
                Push(new Rectangle(dirty.X - vs.X, dirty.Y - vs.Y, dirty.Width, dirty.Height));
            }
            catch (Exception ex) { Log.Write("图标层绘制失败: " + ex.Message); }
        }

        static StringFormat NameFormat(bool wrap)
        {
            StringFormat sf = new StringFormat();
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Near;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            sf.FormatFlags = StringFormatFlags.LineLimit;
            if (!wrap) sf.FormatFlags |= StringFormatFlags.NoWrap;
            return sf;
        }

        void DrawItem(DesktopItem it, ItemBox b, bool sel, bool expand)
        {
            bool hov = string.Equals(hoverKey, it.Key, StringComparison.OrdinalIgnoreCase);
            bool drop = string.Equals(dropKey, it.Key, StringComparison.OrdinalIgnoreCase);
            Rectangle hit = expand ? b.HitFull : b.Hit;
            if (expand && b.HitFull.Height > b.Hit.Height)
            {
                // 名字完整显示时会盖住下面的图标：先垫一层深色底，免得文字叠在一起看不清
                using (SolidBrush under = new SolidBrush(Color.FromArgb(215, 28, 70, 128))) cg.FillRectangle(under, hit);
            }
            if (sel || hov || drop)
            {
                int fa = sel ? (hov ? 110 : 85) : drop ? 90 : 40;
                int ba = sel ? 170 : drop ? 170 : 75;
                Color fc = sel || drop ? Color.FromArgb(fa, 120, 180, 255) : Color.FromArgb(fa, 255, 255, 255);
                Color bc = sel || drop ? Color.FromArgb(ba, 150, 200, 255) : Color.FromArgb(ba, 255, 255, 255);
                using (SolidBrush f = new SolidBrush(fc)) cg.FillRectangle(f, hit);
                using (Pen p = new Pen(bc)) cg.DrawRectangle(p, hit.X, hit.Y, hit.Width - 1, hit.Height - 1);
            }
            else if (string.Equals(focusKey, it.Key, StringComparison.OrdinalIgnoreCase) && keyboardFocusShown)
            {
                using (Pen p = new Pen(Color.FromArgb(120, 255, 255, 255))) { p.DashStyle = DashStyle.Dot; cg.DrawRectangle(p, hit.X, hit.Y, hit.Width - 1, hit.Height - 1); }
            }
            Bitmap icon = null;
            try { icon = DesktopItems.Icon(it, iconPx); } catch { }
            if (icon != null)
            {
                bool faded = hiddenAttr.Contains(it.Key) || (cutKeys.Contains(it.Key));
                try { DrawIcon(icon, b.Icon, faded ? 0.5f : 1f); }
                catch (Exception ex) { DesktopItems.ForgetIcon(it.Key); Log.Write("画图标失败 " + it.Key + ": " + ex.Message); }
            }
            Rectangle tr = expand ? b.TextFull : b.Text;
            if (labels != null)
            {
                try
                {
                    Bitmap lb = labels.Render(it.Name ?? "", tr.Width, tr.Height, !expand);
                    cg.InterpolationMode = InterpolationMode.NearestNeighbor;
                    cg.PixelOffsetMode = PixelOffsetMode.Half;
                    cg.DrawImage(lb, new Rectangle(tr.X - LabelRenderer.Pad, tr.Y - LabelRenderer.Pad, lb.Width, lb.Height), 0, 0, lb.Width, lb.Height, GraphicsUnit.Pixel);
                    cg.InterpolationMode = InterpolationMode.Default;
                    cg.PixelOffsetMode = PixelOffsetMode.Default;
                    return;
                }
                catch (Exception ex) { Log.Write("画文字失败，改用备用方式: " + ex.Message); labels.Dispose(); labels = null; labelsFailed = true; }
            }
            using (StringFormat sf = NameFormat(true))
            {
                if (!expand) sf.Trimming = StringTrimming.EllipsisCharacter;
                RectangleF rf = tr;
                RectangleF rs = rf; rs.Offset(1, 1);
                using (SolidBrush sh = new SolidBrush(Color.FromArgb(190, 0, 0, 0))) cg.DrawString(it.Name ?? "", font, sh, rs, sf);
                using (SolidBrush w = new SolidBrush(textColor)) cg.DrawString(it.Name ?? "", font, w, rf, sf);
            }
        }

        void DrawIcon(Bitmap b, Rectangle r, float alpha)
        {
            // 图标靠下居中（缩略图可能不是正方形）
            Rectangle dst = r;
            if (b.Width != r.Width || b.Height != r.Height)
            {
                float s = Math.Min((float)r.Width / b.Width, (float)r.Height / b.Height);
                int w = (int)(b.Width * s), h = (int)(b.Height * s);
                dst = new Rectangle(r.X + (r.Width - w) / 2, r.Bottom - h, w, h);
            }
            bool exact = dst.Width == b.Width && dst.Height == b.Height;
            cg.InterpolationMode = exact ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
            cg.PixelOffsetMode = exact ? PixelOffsetMode.Half : PixelOffsetMode.HighQuality;
            if (alpha >= 1f) cg.DrawImage(b, dst, 0, 0, b.Width, b.Height, GraphicsUnit.Pixel);
            else
            {
                using (ImageAttributes ia = new ImageAttributes())
                {
                    ColorMatrix cm = new ColorMatrix(); cm.Matrix33 = alpha;
                    ia.SetColorMatrix(cm);
                    cg.DrawImage(b, dst, 0, 0, b.Width, b.Height, GraphicsUnit.Pixel, ia);
                }
            }
            cg.InterpolationMode = InterpolationMode.Default;
            cg.PixelOffsetMode = PixelOffsetMode.Default;
        }

        void Push(Rectangle client)
        {
            if (!IsHandleCreated || memDc == IntPtr.Zero) return;
            Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION();
            blend.SourceConstantAlpha = 255;
            blend.AlphaFormat = Native.AC_SRC_ALPHA;
            if (pushedOnce && TryPushDirty(client, blend)) return;
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            try
            {
                Native.POINT top = new Native.POINT(vs.X, vs.Y), src = new Native.POINT(0, 0);
                Native.SIZE size = new Native.SIZE(vs.Width, vs.Height);
                pushedOnce = Native.UpdateLayeredWindow(Handle, screen, ref top, ref size, memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
            }
            finally { Native.ReleaseDC(IntPtr.Zero, screen); }
        }

        bool dirtyUnsupported;

        /// <summary>只把变化的那一块交给系统（全屏更新太慢）</summary>
        bool TryPushDirty(Rectangle client, Native.BLENDFUNCTION blend)
        {
            if (dirtyUnsupported) return false;
            IntPtr mem = Marshal.AllocHGlobal(64);
            try
            {
                IntPtr pSize = mem, pSrc = new IntPtr(mem.ToInt64() + 8), pBlend = new IntPtr(mem.ToInt64() + 16), pRect = new IntPtr(mem.ToInt64() + 24);
                Marshal.WriteInt32(pSize, vs.Width); Marshal.WriteInt32(pSize, 4, vs.Height);
                Marshal.WriteInt32(pSrc, 0); Marshal.WriteInt32(pSrc, 4, 0);
                Marshal.StructureToPtr(blend, pBlend, false);
                Marshal.WriteInt32(pRect, client.Left); Marshal.WriteInt32(pRect, 4, client.Top);
                Marshal.WriteInt32(pRect, 8, client.Right); Marshal.WriteInt32(pRect, 12, client.Bottom);
                ULWINFO info = new ULWINFO();
                info.cbSize = Marshal.SizeOf(typeof(ULWINFO));
                info.psize = pSize; info.hdcSrc = memDc; info.pptSrc = pSrc; info.pblend = pBlend;
                info.dwFlags = (uint)Native.ULW_ALPHA; info.prcDirty = pRect;
                if (UpdateLayeredWindowIndirect(Handle, ref info)) return true;
                dirtyUnsupported = true;
                Log.Write("局部刷新不可用，改为整屏刷新（错误 " + Marshal.GetLastWin32Error() + "）");
                return false;
            }
            catch (Exception) { dirtyUnsupported = true; return false; }
            finally { Marshal.FreeHGlobal(mem); }
        }

        Rectangle BoxOf(string key)
        {
            ItemBox b;
            if (key == null || !boxes.TryGetValue(key, out b)) return Rectangle.Empty;
            return b.HitFull;
        }

        void RedrawKeys(params string[] keys)
        {
            Rectangle u = Rectangle.Empty;
            foreach (string k in keys)
            {
                Rectangle r = BoxOf(k);
                if (r == Rectangle.Empty) continue;
                r.Inflate(2, 2);
                u = u == Rectangle.Empty ? r : Rectangle.Union(u, r);
            }
            if (u != Rectangle.Empty) Redraw(u);
        }

        void RedrawSelectionChange(ICollection<string> before)
        {
            Rectangle u = Rectangle.Empty;
            List<string> all = new List<string>(before);
            all.AddRange(selection);
            if (all.Count > 40) { RedrawAll(); return; }
            foreach (string k in all)
            {
                Rectangle r = BoxOf(k);
                if (r == Rectangle.Empty) continue;
                r.Inflate(2, 2);
                u = u == Rectangle.Empty ? r : Rectangle.Union(u, r);
            }
            if (u != Rectangle.Empty) Redraw(u);
        }

        // ================= 命中测试 =================

        string HitTest(Point screen)
        {
            // 选中的画在上面，先测
            foreach (string k in selection)
            {
                ItemBox b;
                if (boxes.TryGetValue(k, out b) && (selection.Count == 1 ? b.HitFull : b.Hit).Contains(screen)) return k;
            }
            foreach (DesktopItem it in items)
            {
                ItemBox b;
                if (boxes.TryGetValue(it.Key, out b) && b.Hit.Contains(screen)) return it.Key;
            }
            return null;
        }

        Point ToScreen(Point client) { return new Point(client.X + vs.X, client.Y + vs.Y); }

        // ================= 鼠标 =================

        enum Mode { None, Pending, Band }
        Mode mode = Mode.None;
        Point downAt;
        string downKey;
        bool downCtrl, downWasSelected;
        Rectangle band = Rectangle.Empty;
        HashSet<string> bandBase;
        bool keyboardFocusShown;

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Point p = ToScreen(e.Location);
            string k = HitTest(p);
            bool ctrl = (ModifierKeys & Keys.Control) != 0;
            bool shift = (ModifierKeys & Keys.Shift) != 0;
            List<string> before = new List<string>(selection);
            keyboardFocusShown = false;
            if (e.Button == MouseButtons.Left)
            {
                downAt = p; downKey = k; downCtrl = ctrl;
                if (k != null)
                {
                    downWasSelected = selection.Contains(k);
                    if (shift && focusKey != null) SelectRange(focusKey, k, ctrl);
                    else if (!ctrl && !downWasSelected) { selection.Clear(); selection.Add(k); }
                    else if (ctrl && !downWasSelected) selection.Add(k);
                    if (!shift) focusKey = k;
                    mode = Mode.Pending;
                }
                else
                {
                    if (!ctrl) selection.Clear();
                    bandBase = new HashSet<string>(selection, StringComparer.OrdinalIgnoreCase);
                    mode = Mode.Band;
                    Capture = true;
                }
            }
            else if (e.Button == MouseButtons.Right)
            {
                if (k != null) { if (!selection.Contains(k)) { selection.Clear(); selection.Add(k); } focusKey = k; }
                else if (!ctrl) selection.Clear();
            }
            RedrawSelectionChange(before);
        }

        void SelectRange(string from, string to, bool add)
        {
            // 按列优先的顺序（和桌面排列方向一致）选中一段
            List<DesktopItem> l = new List<DesktopItem>(items);
            l.Sort(delegate(DesktopItem a, DesktopItem b)
            {
                Point ca = cellOf[a.Key], cb = cellOf[b.Key];
                return ca.X != cb.X ? ca.X.CompareTo(cb.X) : ca.Y.CompareTo(cb.Y);
            });
            int i = l.FindIndex(delegate(DesktopItem d) { return string.Equals(d.Key, from, StringComparison.OrdinalIgnoreCase); });
            int j = l.FindIndex(delegate(DesktopItem d) { return string.Equals(d.Key, to, StringComparison.OrdinalIgnoreCase); });
            if (i < 0 || j < 0) return;
            if (!add) selection.Clear();
            for (int x = Math.Min(i, j); x <= Math.Max(i, j); x++) selection.Add(l[x].Key);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point p = ToScreen(e.Location);
            if (mode == Mode.Pending && (e.Button & MouseButtons.Left) != 0)
            {
                Size ds = SystemInformation.DragSize;
                if (Math.Abs(p.X - downAt.X) > ds.Width || Math.Abs(p.Y - downAt.Y) > ds.Height)
                {
                    mode = Mode.None;
                    StartDrag();
                }
                return;
            }
            if (mode == Mode.Band && (e.Button & MouseButtons.Left) != 0)
            {
                Rectangle old = band;
                band = Rectangle.FromLTRB(Math.Min(downAt.X, p.X), Math.Min(downAt.Y, p.Y), Math.Max(downAt.X, p.X) + 1, Math.Max(downAt.Y, p.Y) + 1);
                List<string> before = new List<string>(selection);
                selection.Clear();
                foreach (string k in bandBase) selection.Add(k);
                foreach (DesktopItem it in items)
                {
                    ItemBox b;
                    if (!boxes.TryGetValue(it.Key, out b)) continue;
                    if (b.Icon.IntersectsWith(band) || b.Text.IntersectsWith(band))
                    {
                        if (downCtrl && bandBase.Contains(it.Key)) selection.Remove(it.Key);
                        else selection.Add(it.Key);
                    }
                }
                Rectangle u = old == Rectangle.Empty ? band : Rectangle.Union(old, band);
                foreach (string k in before) { Rectangle r = BoxOf(k); if (r != Rectangle.Empty) u = Rectangle.Union(u, r); }
                foreach (string k in selection) { Rectangle r = BoxOf(k); if (r != Rectangle.Empty) u = Rectangle.Union(u, r); }
                u.Inflate(2, 2);
                Redraw(u);
                return;
            }
            string h = HitTest(p);
            if (!string.Equals(h, hoverKey, StringComparison.OrdinalIgnoreCase))
            {
                string old = hoverKey;
                hoverKey = h;
                RedrawKeys(old, h);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            Point p = ToScreen(e.Location);
            Mode m = mode;
            mode = Mode.None;
            if (e.Button == MouseButtons.Left)
            {
                if (m == Mode.Band)
                {
                    Capture = false;
                    Rectangle old = band;
                    band = Rectangle.Empty;
                    if (old != Rectangle.Empty) { old.Inflate(2, 2); Redraw(old); }
                }
                else if (m == Mode.Pending && downKey != null)
                {
                    // 点了已选中的项目（没有拖动）：只留它；Ctrl+点已选中的：取消选中
                    List<string> before = new List<string>(selection);
                    if (downCtrl && downWasSelected) selection.Remove(downKey);
                    else if (!downCtrl && (ModifierKeys & Keys.Shift) == 0) { selection.Clear(); selection.Add(downKey); }
                    RedrawSelectionChange(before);
                }
            }
            else if (e.Button == MouseButtons.Right)
            {
                string k = HitTest(p);
                if (k != null && selection.Count > 0) ShowItemsMenu(p);
                else ShowBackgroundMenu(p);
            }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            string k = HitTest(ToScreen(e.Location));
            if (k == null) return;
            mode = Mode.None;
            OpenSelection(k);
        }

        void OpenSelection(string clicked)
        {
            List<string> keys = new List<string>(selection);
            if (clicked != null && !selection.Contains(clicked)) keys = new List<string> { clicked };
            if (keys.Count > 15) keys = keys.GetRange(0, 15);
            foreach (string k in keys)
            {
                DesktopItem it;
                if (byKey.TryGetValue(k, out it))
                {
                    try { DesktopItems.Open(it, Handle); } catch (Exception ex) { Log.Write("打开失败: " + ex.Message); }
                }
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverKey != null) { string old = hoverKey; hoverKey = null; RedrawKeys(old); }
        }

        // ================= 键盘 =================

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (HandleKey(keyData)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }

        bool HandleKey(Keys k)
        {
            Keys code = k & Keys.KeyCode;
            bool ctrl = (k & Keys.Control) != 0, shift = (k & Keys.Shift) != 0, alt = (k & Keys.Alt) != 0;
            if (alt) return false;
            switch (code)
            {
                case Keys.Enter: if (selection.Count > 0) OpenSelection(null); return true;
                case Keys.Delete: if (selection.Count > 0) RunVerb("delete", shift); return true;
                case Keys.F2: if (selection.Count == 1) RenameSelected(); return true;
                case Keys.F5: HardRefresh(); return true;
                case Keys.A: if (ctrl) { List<string> b = new List<string>(selection); foreach (DesktopItem it in items) selection.Add(it.Key); RedrawSelectionChange(b); return true; } break;
                case Keys.C: if (ctrl && selection.Count > 0) { RunVerb("copy", false); return true; } break;
                case Keys.X: if (ctrl && selection.Count > 0) { RunVerb("cut", false); return true; } break;
                case Keys.V: if (ctrl) { Paste(Point.Empty); return true; } break;
                case Keys.Escape:
                    if (selection.Count > 0) { List<string> b = new List<string>(selection); selection.Clear(); RedrawSelectionChange(b); }
                    return true;
                case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
                    MoveFocus(code, shift); return true;
            }
            return false;
        }

        void MoveFocus(Keys dir, bool extend)
        {
            if (items.Count == 0) return;
            string from = focusKey;
            if (from == null || !cellOf.ContainsKey(from)) { from = items[0].Key; }
            Point c = cellOf[from];
            string best = null; int bestD = int.MaxValue;
            foreach (DesktopItem it in items)
            {
                Point o = cellOf[it.Key];
                int dx = o.X - c.X, dy = o.Y - c.Y;
                bool ok = dir == Keys.Left ? dx < 0 : dir == Keys.Right ? dx > 0 : dir == Keys.Up ? dy < 0 : dy > 0;
                if (!ok) continue;
                // 主方向上最近，其次另一个方向偏得最少
                int main = (dir == Keys.Left || dir == Keys.Right) ? Math.Abs(dx) : Math.Abs(dy);
                int side = (dir == Keys.Left || dir == Keys.Right) ? Math.Abs(dy) : Math.Abs(dx);
                int d = main * 1000 + side;
                if (d < bestD) { bestD = d; best = it.Key; }
            }
            if (focusKey == null) best = from;
            if (best == null) return;
            List<string> before = new List<string>(selection);
            string oldFocus = focusKey;
            if (extend && oldFocus != null) SelectRange(oldFocus, best, true);
            else { selection.Clear(); selection.Add(best); }
            focusKey = best;
            keyboardFocusShown = true;
            before.Add(oldFocus ?? best);
            RedrawSelectionChange(before);
        }

        // ================= 右键菜单、命令 =================

        ShellMenu activeShellMenu;
        readonly HashSet<string> cutKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IntPtr[] SelectedPidls(out List<DesktopItem> sel)
        {
            sel = new List<DesktopItem>();
            foreach (DesktopItem it in items) if (selection.Contains(it.Key)) sel.Add(it);
            IntPtr[] p = new IntPtr[sel.Count];
            for (int i = 0; i < sel.Count; i++) p[i] = sel[i].Pidl;
            return p;
        }

        void EndBusy()
        {
            Busy = false;
            if (rescanPending) app.RefreshDesktopItemsSoon();
        }

        void ShowItemsMenu(Point pt)
        {
            List<DesktopItem> sel;
            IntPtr[] pidls = SelectedPidls(out sel);
            if (pidls.Length == 0) return;
            Busy = true;
            try
            {
                bool shift = (ModifierKeys & Keys.Shift) != 0;
                using (ShellMenu sm = ShellMenu.ForItems(DesktopItems.Desktop, pidls, Handle, shift))
                {
                    sm.AddShellItems();
                    activeShellMenu = sm;
                    uint cmd;
                    try { cmd = sm.Track(Handle, pt.X, pt.Y); }
                    finally { activeShellMenu = null; }
                    if (cmd < ShellMenu.FirstShellId) return;
                    string verb = sm.VerbOf(cmd).ToLowerInvariant();
                    if (verb == "rename") { if (sel.Count == 1) RenameItem(sel[0]); return; }
                    if (verb == "cut") MarkCut(sel);
                    else if (verb == "copy") ClearCut();
                    try { sm.Invoke(cmd, Handle, DesktopHelper.UserDesktop); }
                    catch (Exception ex) { Log.Write("执行菜单命令失败: " + ex.Message); }
                }
            }
            catch (Exception ex) { Log.Write("桌面项目右键菜单失败: " + ex.Message); }
            finally { EndBusy(); app.RefreshDesktopItemsSoon(); }
        }

        /// <summary>
        /// 桌面空白处右键：和系统桌面一样的布局 ——
        /// 查看 / 排序方式 / 刷新 | 系统的粘贴、新建等 | 显示设置 / 个性化 | NewDesk（新建格子、设置）
        /// </summary>
        void ShowBackgroundMenu(Point pt)
        {
            const uint ID_LARGE = 1, ID_MEDIUM = 2, ID_SMALL = 3, ID_AUTO = 4, ID_ALIGN = 5, ID_SHOW = 6;
            const uint ID_SNAME = 10, ID_SSIZE = 11, ID_STYPE = 12, ID_SDATE = 13;
            const uint ID_REFRESH = 20, ID_PASTE = 21, ID_PASTELINK = 22, ID_DISPLAY = 30, ID_PERSONALIZE = 31;
            const uint MF_CHECKED = 0x8, MF_POPUP = 0x10;
            Busy = true;
            try
            {
                bool shift = (ModifierKeys & Keys.Shift) != 0;
                ShellMenu created = null;
                try { created = ShellMenu.ForDesktopBackground(DesktopItems.Desktop, Handle, shift); }
                catch (Exception ex) { Log.Write("按系统方式生成桌面菜单失败，改用备用方式: " + ex.Message); }
                if (created == null) created = ShellMenu.ForBackground(DesktopItems.Desktop, Handle, shift);
                using (ShellMenu sm = created)
                {
                    IntPtr h = sm.HMenu;
                    int size = LogicalIconSize;
                    IntPtr view = ShellMenu.CreatePopupMenu();
                    ShellMenu.AppendMenu(view, ShellMenu.MF_STRING | (size >= 72 ? MF_CHECKED : 0), new UIntPtr(ID_LARGE), T.S("mLarge"));
                    ShellMenu.AppendMenu(view, ShellMenu.MF_STRING | (size >= 40 && size < 72 ? MF_CHECKED : 0), new UIntPtr(ID_MEDIUM), T.S("mMedium"));
                    ShellMenu.AppendMenu(view, ShellMenu.MF_STRING | (size < 40 ? MF_CHECKED : 0), new UIntPtr(ID_SMALL), T.S("mSmall"));
                    ShellMenu.AppendMenu(view, ShellMenu.MF_SEPARATOR, UIntPtr.Zero, null);
                    ShellMenu.AppendMenu(view, ShellMenu.MF_STRING | (app.Config.AutoArrange ? MF_CHECKED : 0), new UIntPtr(ID_AUTO), T.S("mAutoArrange"));
                    ShellMenu.AppendMenu(view, ShellMenu.MF_STRING | MF_CHECKED | ShellMenu.MF_GRAYED, new UIntPtr(ID_ALIGN), T.S("mAlign"));
                    ShellMenu.AppendMenu(view, ShellMenu.MF_SEPARATOR, UIntPtr.Zero, null);
                    ShellMenu.AppendMenu(view, ShellMenu.MF_STRING | (app.Config.HideIcons ? 0 : MF_CHECKED), new UIntPtr(ID_SHOW), T.S("mShowIcons"));
                    ShellMenu.AppendMenu(h, MF_POPUP, new UIntPtr((ulong)view.ToInt64()), T.S("mView"));
                    IntPtr sort = ShellMenu.CreatePopupMenu();
                    ShellMenu.AppendMenu(sort, ShellMenu.MF_STRING, new UIntPtr(ID_SNAME), T.S("mSortName"));
                    ShellMenu.AppendMenu(sort, ShellMenu.MF_STRING, new UIntPtr(ID_SSIZE), T.S("mSortSize"));
                    ShellMenu.AppendMenu(sort, ShellMenu.MF_STRING, new UIntPtr(ID_STYPE), T.S("mSortType"));
                    ShellMenu.AppendMenu(sort, ShellMenu.MF_STRING, new UIntPtr(ID_SDATE), T.S("mSortDate"));
                    ShellMenu.AppendMenu(h, MF_POPUP, new UIntPtr((ulong)sort.ToInt64()), T.S("mSortBy"));
                    ShellMenu.AppendMenu(h, ShellMenu.MF_STRING, new UIntPtr(ID_REFRESH), T.S("mRefresh"));
                    ShellMenu.AppendMenu(h, ShellMenu.MF_SEPARATOR, UIntPtr.Zero, null);
                    // 粘贴、粘贴快捷方式：和系统一样，剪贴板里没有文件时是灰的
                    uint pasteState = ClipboardHasFiles() ? 0 : ShellMenu.MF_GRAYED;
                    ShellMenu.AppendMenu(h, ShellMenu.MF_STRING | pasteState, new UIntPtr(ID_PASTE), T.S("mPaste"));
                    ShellMenu.AppendMenu(h, ShellMenu.MF_STRING | pasteState, new UIntPtr(ID_PASTELINK), T.S("mPasteLink"));
                    ShellMenu.AppendMenu(h, ShellMenu.MF_SEPARATOR, UIntPtr.Zero, null);
                    sm.AddShellItems();
                    // 系统菜单里和上面重复的去掉；没有"显示设置""个性化"就补上
                    bool hasDisplay = false, hasPersonalize = false;
                    foreach (uint id in sm.ShellCommandIds())
                    {
                        string verb = sm.VerbOf(id).ToLowerInvariant();
                        if (verb == "properties" || verb == "refresh" || verb == "view" || verb == "arrange" || verb == "paste" || verb == "pastelink")
                            ShellMenu.DeleteMenu(h, id, 0 /*MF_BYCOMMAND*/);
                        else if (verb == "display") hasDisplay = true;
                        else if (verb == "personalize") hasPersonalize = true;
                    }
                    if (!hasDisplay || !hasPersonalize)
                    {
                        ShellMenu.AppendMenu(h, ShellMenu.MF_SEPARATOR, UIntPtr.Zero, null);
                        if (!hasDisplay) ShellMenu.AppendMenu(h, ShellMenu.MF_STRING, new UIntPtr(ID_DISPLAY), T.S("mDisplay"));
                        if (!hasPersonalize) ShellMenu.AppendMenu(h, ShellMenu.MF_STRING, new UIntPtr(ID_PERSONALIZE), T.S("mPersonalize"));
                    }
                    ShellMenu.TidySeparators(h);
                    activeShellMenu = sm;
                    uint cmd;
                    try { cmd = sm.Track(Handle, pt.X, pt.Y); }
                    finally { activeShellMenu = null; }
                    if (cmd == 0) return;
                    switch (cmd)
                    {
                        case ID_LARGE: SetIconSize(96); return;
                        case ID_MEDIUM: SetIconSize(48); return;
                        case ID_SMALL: SetIconSize(32); return;
                        case ID_AUTO: SetAutoArrange(!app.Config.AutoArrange); return;
                        case ID_SHOW: SetHideIcons(!app.Config.HideIcons); return;
                        case ID_SNAME: ArrangeBy(SortMode.Name); return;
                        case ID_SSIZE: ArrangeBy(SortMode.Size); return;
                        case ID_STYPE: ArrangeBy(SortMode.Type); return;
                        case ID_SDATE: ArrangeBy(SortMode.Date); return;
                        case ID_REFRESH: BeginInvoke((MethodInvoker)delegate { HardRefresh(); }); return;
                        case ID_PASTE: { Point at = pt; BeginInvoke((MethodInvoker)delegate { Paste(at, "paste"); }); return; }
                        case ID_PASTELINK: { Point at = pt; BeginInvoke((MethodInvoker)delegate { Paste(at, "pastelink"); }); return; }
                        case ID_DISPLAY: OpenSettingsPage("ms-settings:display"); return;
                        case ID_PERSONALIZE: OpenSettingsPage("ms-settings:personalization"); return;
                    }
                    if (cmd < ShellMenu.FirstShellId) return;
                    // 新建、粘贴出来的东西放在右键的位置
                    pendingNewCell = grid.CellAt(pt);
                    pendingNewUntil = DateTime.Now.AddSeconds(20);
                    try { sm.Invoke(cmd, Handle, DesktopHelper.UserDesktop); }
                    catch (Exception ex) { Log.Write("执行桌面菜单命令失败: " + ex.Message); }
                }
            }
            catch (Exception ex) { Log.Write("桌面右键菜单失败: " + ex.Message); }
            finally { EndBusy(); app.RefreshDesktopItemsSoon(); }
        }

        static void OpenSettingsPage(string uri)
        {
            try { System.Diagnostics.Process.Start(uri); }
            catch (Exception ex) { Log.Write("打开系统设置失败: " + ex.Message); }
        }

        void RunVerb(string verb, bool shift)
        {
            List<DesktopItem> sel;
            IntPtr[] pidls = SelectedPidls(out sel);
            if (pidls.Length == 0) return;
            Busy = true;
            try
            {
                using (ShellMenu sm = ShellMenu.ForItems(DesktopItems.Desktop, pidls, Handle, false))
                {
                    sm.AddShellItems();
                    if (verb == "cut") MarkCut(sel);
                    else if (verb == "copy") ClearCut();
                    sm.InvokeVerb(verb, Handle, DesktopHelper.UserDesktop, shift);
                }
            }
            catch (Exception ex) { Log.Write("执行 " + verb + " 失败: " + ex.Message); }
            finally { EndBusy(); app.RefreshDesktopItemsSoon(); }
        }

        static bool ClipboardHasFiles()
        {
            try { return Clipboard.ContainsFileDropList() || Clipboard.ContainsData("Shell IDList Array"); }
            catch { return false; }
        }

        void Paste(Point at) { Paste(at, "paste"); }

        void Paste(Point at, string verb)
        {
            Busy = true;
            try
            {
                Point p = at == Point.Empty ? Cursor.Position : at;
                pendingNewCell = grid.CellAt(p);
                pendingNewUntil = DateTime.Now.AddSeconds(20);
                using (ShellMenu sm = ShellMenu.ForBackground(DesktopItems.Desktop, Handle, false))
                {
                    sm.AddShellItems();
                    sm.InvokeVerb(verb, Handle, DesktopHelper.UserDesktop, false);
                }
                ClearCut();
            }
            catch (Exception ex) { Log.Write("粘贴失败: " + ex.Message); }
            finally { EndBusy(); app.RefreshDesktopItemsSoon(); }
        }

        void MarkCut(List<DesktopItem> sel)
        {
            cutKeys.Clear();
            foreach (DesktopItem it in sel) cutKeys.Add(it.Key);
            RedrawAll();
        }

        void ClearCut()
        {
            if (cutKeys.Count == 0) return;
            cutKeys.Clear();
            RedrawAll();
        }

        void RenameSelected()
        {
            foreach (DesktopItem it in items) if (selection.Contains(it.Key)) { RenameItem(it); return; }
        }

        /// <summary>和系统桌面一样：在名字的位置直接编辑（F2、右键"重命名"）</summary>
        void RenameItem(DesktopItem it)
        {
            ItemBox b;
            if (!boxes.TryGetValue(it.Key, out b)) return;
            // 编辑时完整显示（和系统一样，长名字的编辑框会往下长）
            string oldKey = it.Key;
            Rectangle label = b.Text;
            Point c;
            Point oldCell = saved.TryGetValue(oldKey, out c) ? c : (cellOf.ContainsKey(oldKey) ? cellOf[oldKey] : Point.Empty);
            try
            {
                InlineRename.Begin(this, label, DesktopItems.Desktop, it.Pidl, delegate(string newKey)
                {
                    if (!string.IsNullOrEmpty(newKey) && !string.Equals(newKey, oldKey, StringComparison.OrdinalIgnoreCase))
                    {
                        pending[newKey] = new Pending { Cell = oldCell, Until = DateTime.Now.AddSeconds(30) };
                        selection.Clear(); selection.Add(newKey);
                        focusKey = newKey;
                    }
                    DesktopItems.ForgetIcon(oldKey);
                    app.RefreshDesktopItemsSoon();
                });
            }
            catch (Exception ex) { Log.Write("重命名失败: " + ex.Message); }
        }

        // ================= 拖动 =================

        bool ownDrag;
        List<string> dragKeys = new List<string>();
        Point dragAnchorCell;
        Point dragGrab;            // 按下的点相对于按下那一项格子左上角的偏移
        bool ghostVisible;
        Point ghostAt;             // 当前鼠标位置
        Rectangle ghostRect = Rectangle.Empty;

        void StartDrag()
        {
            List<DesktopItem> sel;
            SelectedPidls(out sel);
            if (sel.Count == 0 || downKey == null || !cellOf.ContainsKey(downKey)) return;
            dragKeys = new List<string>();
            List<string> files = new List<string>();
            foreach (DesktopItem it in sel)
            {
                dragKeys.Add(it.Key);
                if (it.IsFile) files.Add(it.Key);
            }
            DataObject d = new DataObject();
            d.SetData(DragFormat, string.Join("\n", dragKeys.ToArray()));
            if (files.Count > 0) d.SetData(DataFormats.FileDrop, files.ToArray());
            dragAnchorCell = cellOf[downKey];
            Rectangle ac = grid.CellRect(dragAnchorCell);
            dragGrab = new Point(downAt.X - ac.X, downAt.Y - ac.Y);
            ownDrag = true;
            Busy = true;
            DragDropEffects allowed = files.Count > 0 ? DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link : DragDropEffects.Move;
            try { DoDragDrop(d, allowed); }
            catch (Exception ex) { Log.Write("拖动失败: " + ex.Message); }
            finally
            {
                ownDrag = false;
                HideGhost();
                EndBusy();
                app.RefreshDesktopItemsSoon();
            }
        }

        void ShowGhost(Point screen)
        {
            ghostVisible = true;
            ghostAt = screen;
            Rectangle nr = GhostBounds();
            Rectangle u = ghostRect == Rectangle.Empty ? nr : Rectangle.Union(ghostRect, nr);
            ghostRect = nr;
            u.Inflate(2, 2);
            Redraw(u);
        }

        void HideGhost()
        {
            if (!ghostVisible) return;
            ghostVisible = false;
            Rectangle r = ghostRect;
            ghostRect = Rectangle.Empty;
            r.Inflate(2, 2);
            Redraw(r);
        }

        Point GhostOffset()
        {
            Rectangle ac = grid.CellRect(dragAnchorCell);
            return new Point(ghostAt.X - dragGrab.X - ac.X, ghostAt.Y - dragGrab.Y - ac.Y);
        }

        Rectangle GhostBounds()
        {
            Point off = GhostOffset();
            Rectangle u = Rectangle.Empty;
            int n = 0;
            foreach (string k in dragKeys)
            {
                ItemBox b;
                if (!boxes.TryGetValue(k, out b)) continue;
                Rectangle r = b.Hit; r.Offset(off);
                u = u == Rectangle.Empty ? r : Rectangle.Union(u, r);
                if (++n >= 30) break;
            }
            return u;
        }

        void DrawGhost()
        {
            Point off = GhostOffset();
            int n = 0;
            foreach (string k in dragKeys)
            {
                ItemBox b; DesktopItem it;
                if (!boxes.TryGetValue(k, out b) || !byKey.TryGetValue(k, out it)) continue;
                Rectangle ir = b.Icon; ir.Offset(off);
                Bitmap icon = null;
                try { icon = DesktopItems.Icon(it, iconPx); } catch { }
                if (icon != null) DrawIcon(icon, ir, 0.55f);
                if (++n >= 30) break;
            }
        }

        // ---- 放下 ----

        readonly ShellDrop shellDrop = new ShellDrop();
        readonly DropPathTip dropPathTip = new DropPathTip();

        static bool HasFormat(IDataObject d, string f) { try { return d != null && d.GetDataPresent(f); } catch { return false; } }

        /// <summary>鼠标下面能接收文件的项目（文件夹、文件夹快捷方式、回收站、程序）</summary>
        string DropTargetKeyAt(Point screen)
        {
            string k = HitTest(screen);
            if (k == null || (ownDrag && dragKeys.Contains(k))) return null;
            DesktopItem it;
            if (!byKey.TryGetValue(k, out it)) return null;
            // .lnk 指向的实际文件夹可能没有在快捷方式本身声明 DROPTARGET，
            // 但真实文件夹可以接收拖放，不能因此漏掉命中。
            if (ShellDrop.FolderOf(it.Key) != null) return k;
            return ShellDrop.CanDrop(DesktopItems.Desktop, it.Pidl) ? k : null;
        }

        bool EnsureShellTarget(string key, DragEventArgs e)
        {
            DesktopItem it;
            if (key == null || !byKey.TryGetValue(key, out it)) { shellDrop.Leave(); return false; }
            return shellDrop.Enter(key, DesktopItems.Desktop, it.Pidl, it.Key, Handle, e);
        }

        void SetDropKey(string k)
        {
            if (string.Equals(k, dropKey, StringComparison.OrdinalIgnoreCase)) return;
            string old = dropKey;
            dropKey = k;
            RedrawKeys(old, k);
        }

        DragDropEffects EmptyAreaEffect(DragEventArgs e)
        {
            if (ownDrag) return DragDropEffects.Move;
            if (HasFormat(e.Data, FenceForm.DragFormat))
                return (e.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : e.AllowedEffect & (DragDropEffects.Move | DragDropEffects.Link);
            string[] files = null;
            try { files = e.Data.GetData(DataFormats.FileDrop) as string[]; } catch { }
            if (files == null || files.Length == 0) return DragDropEffects.None;
            if (AllOnDesktop(files)) return (e.AllowedEffect & DragDropEffects.Move) != 0 ? DragDropEffects.Move : e.AllowedEffect & DragDropEffects.Copy;
            bool move = WantMove(files, e.KeyState);
            DragDropEffects want = move ? DragDropEffects.Move : DragDropEffects.Copy;
            if ((e.AllowedEffect & want) != 0) return want;
            if ((e.AllowedEffect & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
            return DragDropEffects.None;
        }

        static bool AllOnDesktop(string[] files)
        {
            foreach (string f in files)
            {
                string dir = null;
                try { dir = Path.GetDirectoryName(f.TrimEnd('\\', '/')); } catch { }
                if (dir == null || !(DesktopHelper.SamePath(dir, DesktopHelper.UserDesktop) || DesktopHelper.SamePath(dir, DesktopHelper.CommonDesktop))) return false;
            }
            return true;
        }

        /// <summary>和资源管理器一样：同一个盘默认移动，不同盘默认复制；按住 Ctrl 复制、Shift 移动</summary>
        static bool WantMove(string[] files, int keyState)
        {
            if ((keyState & 8) != 0) return false;   // Ctrl
            if ((keyState & 4) != 0) return true;    // Shift
            try
            {
                string root = Path.GetPathRoot(DesktopHelper.UserDesktop);
                foreach (string f in files)
                    if (!string.Equals(Path.GetPathRoot(f), root, StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            catch { return false; }
        }

        void UpdateDrag(DragEventArgs e)
        {
            Point p = new Point(e.X, e.Y);
            string hit = HitTest(p);
            string folder = hit == null ? null : ShellDrop.FolderOf(hit);
            string broken = hit == null ? null : ShellDrop.BrokenShortcut(hit);
            string[] sources = ShellDrop.ReadSources(e);
            bool selectedTarget = ownDrag && hit != null && dragKeys.Contains(hit);
            if (!selectedTarget && broken != null)
            {
                shellDrop.Leave();
                SetDropKey(hit);
                e.Effect = DragDropEffects.None;
                dropPathTip.ShowLater(this, hit, "快捷方式目标不可访问：\n" + broken, PointToClient(p));
                if (ownDrag) ShowGhost(p);
                return;
            }
            if (!selectedTarget && folder != null && sources != null && sources.Length > 0)
            {
                DragDropEffects desired = ShellDrop.Wanted(folder, sources, e.KeyState, e.AllowedEffect);
                if (desired == DragDropEffects.Move || desired == DragDropEffects.Copy)
                {
                    shellDrop.Leave();
                    e.Effect = desired;
                    SetDropKey(hit);
                    dropPathTip.ShowLater(this, hit, (desired == DragDropEffects.Copy ? "复制到：\n" : "移动到：\n") + folder, PointToClient(p));
                    if (ownDrag) ShowGhost(p);
                    return;
                }
            }
            string tk = DropTargetKeyAt(p);
            if (tk != null && EnsureShellTarget(tk, e))
            {
                e.Effect = shellDrop.Over(e);
                if (e.Effect != DragDropEffects.None)
                {
                    SetDropKey(tk);
                    if (folder != null) dropPathTip.ShowLater(this, tk, "目标：\n" + folder, PointToClient(p));
                    else dropPathTip.Hide();
                    if (ownDrag) ShowGhost(p);
                    return;
                }
            }
            shellDrop.Leave();
            SetDropKey(null);
            dropPathTip.Hide();
            DesktopItem hovered;
            e.Effect = hit != null && byKey.TryGetValue(hit, out hovered) &&
                (folder != null || ShellDrop.IsShortcutFile(hovered.Key)) ?
                DragDropEffects.None : EmptyAreaEffect(e);
            if (ownDrag) ShowGhost(p);
        }

        protected override void OnDragEnter(DragEventArgs e) { base.OnDragEnter(e); UpdateDrag(e); }
        protected override void OnDragOver(DragEventArgs e) { base.OnDragOver(e); UpdateDrag(e); }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            shellDrop.Leave();
            SetDropKey(null);
            dropPathTip.Hide();
            HideGhost();
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            Point p = new Point(e.X, e.Y);
            SetDropKey(null);
            dropPathTip.Hide();
            HideGhost();
            try
            {
                string hoveredKey = HitTest(p);
                bool selectedTarget = ownDrag && hoveredKey != null && dragKeys.Contains(hoveredKey);
                string realFolder = !selectedTarget && hoveredKey != null ? ShellDrop.FolderOf(hoveredKey) : null;
                string broken = !selectedTarget && hoveredKey != null ? ShellDrop.BrokenShortcut(hoveredKey) : null;
                if (broken != null)
                {
                    shellDrop.Leave(); e.Effect = DragDropEffects.None;
                    MessageBox.Show(this, "快捷方式目标不存在或无法访问：\n" + broken + "\n\n源文件保留。", "NewDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                string[] sources = ShellDrop.ReadSources(e);
                if (realFolder != null && sources != null && sources.Length > 0)
                {
                    DragDropEffects desired = ShellDrop.Wanted(realFolder, sources, e.KeyState, e.AllowedEffect);
                    if (desired == DragDropEffects.Move || desired == DragDropEffects.Copy)
                    {
                        shellDrop.Leave();
                        List<TransferReceipt> receipts = FileTransfers.Execute(realFolder, sources, desired == DragDropEffects.Copy, this, app);
                        app.CompleteFolderTransfers(receipts);
                        e.Effect = receipts.Count > 0 && (e.AllowedEffect & DragDropEffects.Copy) != 0 ?
                            DragDropEffects.Copy : DragDropEffects.None;
                        app.RefreshDesktopItemsSoon();
                        return;
                    }
                }
                string tk = DropTargetKeyAt(p);
                if (tk != null && EnsureShellTarget(tk, e) && shellDrop.Over(e) != DragDropEffects.None)
                {
                    // 放到文件夹、文件夹快捷方式、回收站、程序上：交给系统处理（和系统桌面完全一样）
                    e.Effect = shellDrop.Drop(e);
                    app.RefreshDesktopItemsSoon();
                    return;
                }
                shellDrop.Leave();
                string hit = HitTest(p);
                DesktopItem hovered;
                if (hit != null && byKey.TryGetValue(hit, out hovered) &&
                    (ShellDrop.FolderOf(hovered.Key) != null ||
                     ShellDrop.IsShortcutFile(hovered.Key)))
                {
                    // 无法取得文件夹投放目标时不允许重新排列 / 收纳，源文件原样保留。
                    e.Effect = DragDropEffects.None;
                    Log.Write("桌面文件夹拖放失败，文件未移动: " + hovered.Key);
                    return;
                }
                if (ownDrag) { MoveDragged(p); e.Effect = DragDropEffects.Move; return; }
                if (HasFormat(e.Data, FenceForm.DragFormat))
                {
                    string s = e.Data.GetData(FenceForm.DragFormat) as string;
                    int bar = s == null ? -1 : s.IndexOf('|');
                    if (bar > 0)
                    {
                        string path = s.Substring(bar + 1);
                        PlaceAt(path, CellCenterFor(p));
                        app.ReleaseToDesktop(s.Substring(0, bar), path);
                    }
                    e.Effect = DragDropEffects.Copy;
                    return;
                }
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null || files.Length == 0) { e.Effect = DragDropEffects.None; return; }
                DropFiles(files, p, e.KeyState);
                e.Effect = DragDropEffects.Copy;   // 已经由这里处理，来源程序不要再删除
            }
            catch (Exception ex) { Log.Write("放到桌面失败: " + ex); }
        }

        /// <summary>放下点对应的格子中心（以按下时抓住的位置为准）</summary>
        Point CellCenterFor(Point p)
        {
            Point c = grid.CellAt(p);
            Rectangle r = grid.CellRect(c);
            return new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        }

        void MoveDragged(Point drop)
        {
            // 按抓住的位置算出"被按下那一项"的新格子，其余保持相对位置
            Point topLeft = new Point(drop.X - dragGrab.X + grid.Cell.Width / 2, drop.Y - dragGrab.Y + grid.Cell.Height / 2);
            Point target = grid.CellAt(topLeft);
            int dx = target.X - dragAnchorCell.X, dy = target.Y - dragAnchorCell.Y;
            if (dx == 0 && dy == 0) return;
            HashSet<Point> occupied = new HashSet<Point>();
            HashSet<string> moving = new HashSet<string>(dragKeys, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, Point> kv in cellOf) if (!moving.Contains(kv.Key)) occupied.Add(kv.Value);
            foreach (string k in dragKeys)
            {
                Point c;
                if (!cellOf.TryGetValue(k, out c)) continue;
                Point want = new Point(c.X + dx, c.Y + dy);
                Point got = grid.NearestFree(want, occupied);
                occupied.Add(got);
                saved[k] = got;
            }
            Relayout(dragKeys);
        }

        void DropFiles(string[] files, Point at, int keyState)
        {
            Point cell = grid.CellAt(at);
            if (AllOnDesktop(files))
            {
                // 从资源管理器里打开的"桌面"文件夹拖过来：只是挪位置
                List<string> moved = new List<string>();
                int i = 0;
                foreach (string f in files)
                {
                    string k = f.TrimEnd('\\', '/');
                    saved[k] = new Point(cell.X, cell.Y + i++);
                    moved.Add(k);
                }
                Relayout(moved);
                return;
            }
            bool move = WantMove(files, keyState);
            int n = 0;
            foreach (string f in files)
            {
                string name = Path.GetFileName(f.TrimEnd('\\', '/'));
                if (string.IsNullOrEmpty(name)) continue;
                pending[Path.Combine(DesktopHelper.UserDesktop, name)] = new Pending { Cell = new Point(cell.X, cell.Y + n++), Until = DateTime.Now.AddSeconds(60) };
            }
            // 复制/移动可能要很久（有进度条），放到拖放结束之后做，不让来源程序一直等
            string[] copy = (string[])files.Clone();
            BeginInvoke((MethodInvoker)delegate
            {
                try { DesktopItems.CopyOrMoveToDesktop(copy, move, Handle); }
                catch (Exception ex) { Log.Write("复制/移动到桌面失败: " + ex.Message); }
                app.RefreshDesktopItemsSoon();
            });
        }

#if PREVIEW
        /// <summary>仅用于生成预览图：不建窗口，用假数据画一块桌面</summary>
        public static Bitmap PreviewSurface(Controller app, int w, int h, string[] names, Rectangle fence)
        {
            SurfaceForm f = new SurfaceForm(app);
            f.vs = new Rectangle(0, 0, w, h);
            f.canvas = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            f.cg = Graphics.FromImage(f.canvas);
            f.cg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            f.iconPx = 48;
            f.grid = new DesktopGrid(new Point(2, 2), f.CellSize(), new Rectangle[] { new Rectangle(0, 0, w, h - 40) }, new Rectangle[] { fence });
            foreach (string n in names)
            {
                DesktopItem it = new DesktopItem();
                it.Key = "/tmp/pv/" + n; it.Name = n;
                f.items.Add(it); f.byKey[it.Key] = it;
            }
            f.saved["/tmp/pv/" + names[0]] = new Point(0, 0);
            f.saved["/tmp/pv/" + names[1]] = new Point(1, 0);   // 被格子挡住 → 临时挪开
            List<string> keys = new List<string>();
            foreach (DesktopItem it in f.items) keys.Add(it.Key);
            f.cellOf = f.grid.Arrange(keys, f.saved);
            f.MeasureAll();
            f.selection.Add("/tmp/pv/" + names[3]);
            f.hoverKey = "/tmp/pv/" + names[2];
            f.band = new Rectangle(f.grid.CellRect(new Point(1, 3)).X + 10, f.grid.CellRect(new Point(1, 3)).Y + 10, 120, 90);
            f.Redraw(f.vs);
            Bitmap outB = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(outB)) g.DrawImage(f.canvas, 0, 0);
            return outB;
        }
#endif
    }
}
