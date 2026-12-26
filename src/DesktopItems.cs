using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NewDesk
{
    [ComImport, Guid("000214F2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumIDList
    {
        [PreserveSig] int Next(uint celt, out IntPtr rgelt, out uint pceltFetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IntPtr ppenum);
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; public SIZE(int x, int y) { cx = x; cy = y; } }

    /// <summary>桌面上的一个项目（文件、文件夹、快捷方式，或"此电脑""回收站"这类系统图标）</summary>
    public class DesktopItem : IDisposable
    {
        public string Key;        // 解析名：文件是完整路径，系统图标是 ::{CLSID}
        public string Name;       // 显示名
        public IntPtr Pidl;       // 相对桌面的 pidl（桌面是根，所以也是绝对 pidl）
        public bool IsFolder;
        public bool IsVirtual { get { return Key.StartsWith("::"); } }
        public bool IsFile { get { return !IsVirtual && (File.Exists(Key) || Directory.Exists(Key)); } }

        public void Dispose()
        {
            if (Pidl != IntPtr.Zero) { Marshal.FreeCoTaskMem(Pidl); Pidl = IntPtr.Zero; }
        }
    }

    /// <summary>读取桌面上的项目、图标，打开文件，导入系统桌面原来的图标位置</summary>
    static class DesktopItems
    {
        [DllImport("shell32.dll")] static extern int SHGetDesktopFolder(out IntPtr ppshf);
        [DllImport("shell32.dll")] static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid riid, out IntPtr ppv);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrRetToBufW(IntPtr pstr, IntPtr pidl, StringBuilder pszBuf, int cchBuf);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool ShellExecuteEx(ref SHELLEXECUTEINFO info);
        [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref Native.POINT pt);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHELLEXECUTEINFO
        {
            public int cbSize; public uint fMask; public IntPtr hwnd;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpVerb;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpFile;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpParameters;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpDirectory;
            public int nShow; public IntPtr hInstApp; public IntPtr lpIDList;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpClass;
            public IntPtr hkeyClass; public uint dwHotKey; public IntPtr hIcon; public IntPtr hProcess;
        }

        const uint SHCONTF_FOLDERS = 0x20, SHCONTF_NONFOLDERS = 0x40, SHCONTF_INCLUDEHIDDEN = 0x80;
        const uint SHGDN_NORMAL = 0, SHGDN_FORPARSING = 0x8000;
        const uint SFGAO_FOLDER = 0x20000000, SFGAO_FILESYSTEM = 0x40000000;

        static IShellFolder desktop;

        public static IShellFolder Desktop
        {
            get
            {
                if (desktop == null)
                {
                    IntPtr p;
                    if (SHGetDesktopFolder(out p) == 0 && p != IntPtr.Zero)
                    {
                        desktop = (IShellFolder)Marshal.GetObjectForIUnknown(p);
                        Marshal.Release(p);
                    }
                }
                return desktop;
            }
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
            finally { Marshal.FreeCoTaskMem(strret); }
        }

        /// <summary>系统图标（此电脑、回收站等）是否设置为在桌面上显示</summary>
        static bool VirtualVisible(string key)
        {
            string clsid = key.Substring(2);
            int slash = clsid.IndexOf('\\');
            if (slash >= 0) return false;              // 更深层的虚拟项目不显示
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel"))
                {
                    if (k != null)
                    {
                        object v = k.GetValue(clsid);
                        if (v is int) return (int)v == 0;
                    }
                }
            }
            catch { }
            // 没设置过：Windows 默认只显示回收站
            return string.Equals(clsid, "{645FF040-5081-101B-9F08-00AA002F954E}", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 桌面上真正要显示的：桌面文件夹（自己的 + 公共的）里的文件，和设置为显示的系统图标（此电脑、回收站等）。
        /// 桌面命名空间里还挂着一些别处的文件夹（Creative Cloud Files、Synology Drive、OneDrive 之类的导航栏快捷入口），
        /// 系统桌面不显示它们，这里也不显示。
        /// </summary>
        public static bool ShouldShow(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (key.StartsWith("::")) return VirtualVisible(key);
            if (!IsDirectChildOf(key, DesktopHelper.UserDesktop) && !IsDirectChildOf(key, DesktopHelper.CommonDesktop))
                return false;
            return !DesktopHelper.IsTempSaveFile(key);
        }

        public static bool IsDirectChildOf(string path, string dir)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(dir)) return false;
            try
            {
                string parent = Path.GetDirectoryName(path.TrimEnd('\\', '/'));
                return parent != null && string.Equals(parent.TrimEnd('\\', '/'), dir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>列出桌面上应该显示的所有项目</summary>
        public static List<DesktopItem> Enumerate()
        {
            List<DesktopItem> list = new List<DesktopItem>();
            IShellFolder d = Desktop;
            if (d == null) return list;
            uint flags = SHCONTF_FOLDERS | SHCONTF_NONFOLDERS;
            if (DesktopHelper.ExplorerShowsHidden()) flags |= SHCONTF_INCLUDEHIDDEN;
            IntPtr enumPtr;
            if (d.EnumObjects(IntPtr.Zero, (int)flags, out enumPtr) != 0 || enumPtr == IntPtr.Zero) return list;
            IEnumIDList en = (IEnumIDList)Marshal.GetObjectForIUnknown(enumPtr);
            Marshal.Release(enumPtr);
            try
            {
                IntPtr pidl; uint got;
                while (en.Next(1, out pidl, out got) == 0 && got == 1)
                {
                    string key = NameOf(d, pidl, SHGDN_FORPARSING);
                    if (!ShouldShow(key))
                    {
                        Marshal.FreeCoTaskMem(pidl);
                        continue;
                    }
                    DesktopItem it = new DesktopItem();
                    it.Key = key;
                    it.Name = NameOf(d, pidl, SHGDN_NORMAL) ?? Path.GetFileName(key);
                    it.Pidl = pidl;
                    uint attr = SFGAO_FOLDER;
                    try { d.GetAttributesOf(1, new IntPtr[] { pidl }, ref attr); it.IsFolder = (attr & SFGAO_FOLDER) != 0; } catch { }
                    list.Add(it);
                }
            }
            finally { try { Marshal.ReleaseComObject(en); } catch { } }
            return list;
        }

        /// <summary>打开（相当于双击）</summary>
        public static void Open(DesktopItem it, IntPtr owner)
        {
            SHELLEXECUTEINFO info = new SHELLEXECUTEINFO();
            info.cbSize = Marshal.SizeOf(typeof(SHELLEXECUTEINFO));
            info.fMask = 0x0000000C;   // SEE_MASK_INVOKEIDLIST
            info.hwnd = owner;
            info.lpIDList = it.Pidl;
            info.nShow = 1;
            if (it.IsFile)
            {
                try { info.lpDirectory = Path.GetDirectoryName(it.Key); } catch { }
            }
            if (!ShellExecuteEx(ref info))
                Log.Write("打开失败 " + it.Key + "：错误 " + Marshal.GetLastWin32Error());
        }

        // ---------- 图标 ----------

        static readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<Bitmap> owned = new HashSet<Bitmap>();   // 缩略图是这里生成的，其余属于 IconCache

        /// <summary>所有图标都重新读取（刷新）</summary>
        public static void ForgetAll()
        {
            foreach (Bitmap b in owned) { try { b.Dispose(); } catch { } }
            owned.Clear();
            icons.Clear();
            IconCache.Clear();
        }

        public static void ForgetIcon(string key)
        {
            List<string> drop = new List<string>();
            foreach (string k in icons.Keys) if (k.EndsWith("|" + key, StringComparison.OrdinalIgnoreCase)) drop.Add(k);
            foreach (string k in drop)
            {
                Bitmap b = icons[k]; icons.Remove(k);
                if (b != null && owned.Contains(b)) { owned.Remove(b); b.Dispose(); }
            }
            IconCache.Invalidate(key);
        }

        /// <summary>桌面上看到的图标：图片等有缩略图的用缩略图，其余用系统图标（带快捷方式小箭头）</summary>
        public static Bitmap Icon(DesktopItem it, int px)
        {
            string cacheKey = px + "|" + it.Key;
            Bitmap b;
            if (icons.TryGetValue(cacheKey, out b))
            {
                // 图标缓存里的图可能已被别处释放（文件变化时），用之前检查一下
                bool ok = b != null;
                if (ok) { try { ok = b.Width > 0; } catch { ok = false; } }
                if (ok) return b;
                icons.Remove(cacheKey);
                if (b != null) owned.Remove(b);
            }
            b = null;
            string ext = it.IsVirtual ? "" : Path.GetExtension(it.Key).ToLowerInvariant();
            bool useThumb = !it.IsVirtual && !it.IsFolder && ext != ".lnk" && ext != ".url" && ext != ".exe";
            if (useThumb) { b = Thumbnail(it.Pidl, px); if (b != null) owned.Add(b); }
            if (b == null) b = SystemIcon(it, px);
            icons[cacheKey] = b;
            return b;
        }

        /// <summary>只从缩略图缓存里取（资源管理器显示过的图片都有），不现场生成，避免卡</summary>
        static Bitmap Thumbnail(IntPtr pidl, int px)
        {
            IntPtr fp = IntPtr.Zero, hbm = IntPtr.Zero;
            try
            {
                Guid iid = typeof(IShellItemImageFactory).GUID;
                if (SHCreateItemFromIDList(pidl, ref iid, out fp) != 0 || fp == IntPtr.Zero) return null;
                IShellItemImageFactory f = (IShellItemImageFactory)Marshal.GetObjectForIUnknown(fp);
                const int SIIGBF_THUMBNAILONLY = 0x8, SIIGBF_INCACHEONLY = 0x10;
                if (f.GetImage(new SIZE(px, px), SIIGBF_THUMBNAILONLY | SIIGBF_INCACHEONLY, out hbm) != 0 || hbm == IntPtr.Zero) return null;
                return FromHBitmap(hbm, px);
            }
            catch { return null; }
            finally
            {
                if (hbm != IntPtr.Zero) Native.DeleteObject(hbm);
                if (fp != IntPtr.Zero) Marshal.Release(fp);
            }
        }

        /// <summary>32 位 HBITMAP（带透明）→ Bitmap，并居中放进 px×px</summary>
        static Bitmap FromHBitmap(IntPtr hbm, int px)
        {
            Native.BITMAP bm = new Native.BITMAP();
            Native.GetObject(hbm, Marshal.SizeOf(typeof(Native.BITMAP)), ref bm);
            int w = bm.bmWidth, h = Math.Abs(bm.bmHeight);
            if (w <= 0 || h <= 0) return null;
            int[] bits = new int[w * h];
            Native.BITMAPINFO bi = new Native.BITMAPINFO();
            bi.bmiColors = new uint[256];
            bi.bmiHeader.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            bi.bmiHeader.biWidth = w; bi.bmiHeader.biHeight = -h; bi.bmiHeader.biPlanes = 1; bi.bmiHeader.biBitCount = 32;
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            try { if (Native.GetDIBits(dc, hbm, 0, (uint)h, bits, ref bi, 0) == 0) return null; }
            finally { Native.ReleaseDC(IntPtr.Zero, dc); }
            bool hasAlpha = false;
            foreach (int v in bits) if ((v & unchecked((int)0xFF000000)) != 0) { hasAlpha = true; break; }
            if (!hasAlpha) for (int i = 0; i < bits.Length; i++) bits[i] |= unchecked((int)0xFF000000);
            using (Bitmap raw = new Bitmap(w, h, PixelFormat.Format32bppArgb))
            {
                BitmapData data = raw.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try { for (int y = 0; y < h; y++) Marshal.Copy(bits, y * w, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), w); }
                finally { raw.UnlockBits(data); }
                Bitmap outB = new Bitmap(px, px, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(outB))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    float s = Math.Min((float)px / w, (float)px / h);
                    if (s > 1) s = 1;
                    int dw = (int)(w * s), dh = (int)(h * s);
                    g.DrawImage(raw, new Rectangle((px - dw) / 2, px - dh, dw, dh)); // 靠下对齐，和系统桌面一样
                }
                return outB;
            }
        }

        static Bitmap SystemIcon(DesktopItem it, int px)
        {
            // 文件/文件夹用现有的图标缓存（按路径）；系统图标按 pidl 取
            if (!it.IsVirtual) return IconCache.Get(it.Key, px);
            return IconCache.GetByPidl(it.Pidl, it.Key, px);
        }

        // ---------- 导入系统桌面原来的图标位置（第一次运行时用） ----------

        /// <summary>
        /// 读系统桌面上每个图标的位置（屏幕坐标，图标左上角）。读不到返回空表。
        /// 用的是资源管理器公开的 IFolderView 接口，不读写它的内存。
        /// </summary>
        public static Dictionary<string, Point> NativePositions(out Size spacing)
        {
            Dictionary<string, Point> result = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
            spacing = Size.Empty;
            IntPtr lv = DesktopIcons.ListView();
            if (lv == IntPtr.Zero) return result;
            IFolderView fv; IShellFolder folder;
            if (!DesktopIcons.TryGetView(out fv, out folder)) return result;
            try
            {
                Native.POINT sp;
                if (fv.GetSpacing(out sp) == 0 && sp.x > 0 && sp.y > 0) spacing = new Size(sp.x, sp.y);
                int n;
                if (fv.ItemCount(2 /*SVGIO_ALLVIEW*/, out n) != 0) return result;
                for (int i = 0; i < n; i++)
                {
                    IntPtr pidl;
                    if (fv.Item(i, out pidl) != 0 || pidl == IntPtr.Zero) continue;
                    try
                    {
                        string key = NameOf(folder, pidl, SHGDN_FORPARSING);
                        Native.POINT pt;
                        if (key == null || fv.GetItemPosition(pidl, out pt) != 0) continue;
                        ClientToScreen(lv, ref pt);
                        result[key] = new Point(pt.x, pt.y);
                    }
                    finally { Marshal.FreeCoTaskMem(pidl); }
                }
            }
            catch (Exception ex) { Log.Write("读取系统桌面图标位置失败: " + ex.Message); }
            return result;
        }

        // ---------- 把别处的文件放到桌面上（从资源管理器拖进来） ----------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd; public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
            public ushort fFlags; public bool fAnyOperationsAborted; public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        /// <summary>用系统的复制/移动（有进度条、重名会询问、可撤销）</summary>
        public static bool CopyOrMoveToDesktop(string[] files, bool move, IntPtr owner)
        {
            SHFILEOPSTRUCT op = new SHFILEOPSTRUCT();
            op.hwnd = owner;
            op.wFunc = move ? 1u /*FO_MOVE*/ : 2u /*FO_COPY*/;
            op.pFrom = string.Join("\0", files) + "\0\0";
            op.pTo = DesktopHelper.UserDesktop + "\0\0";
            op.fFlags = 0x0040; // FOF_ALLOWUNDO
            return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
        }
    }
}
