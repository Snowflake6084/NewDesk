using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace NewDesk
{
    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr pchEaten, out IntPtr ppidl, IntPtr pdwAttributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, int flags, out IntPtr ppenum);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwndOwner, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref uint rgfInOut);
        [PreserveSig] int GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref Guid riid, IntPtr rgfReserved, out IntPtr ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref ShellMenu.CMINVOKECOMMANDINFO pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, StringBuilder pszName, uint cchMax);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref ShellMenu.CMINVOKECOMMANDINFO pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, StringBuilder pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(int uMsg, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
        [PreserveSig] int InvokeCommand(ref ShellMenu.CMINVOKECOMMANDINFO pici);
        [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, StringBuilder pszName, uint cchMax);
        [PreserveSig] int HandleMenuMsg(int uMsg, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(int uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
    }

    /// <summary>
    /// 弹出 Windows 资源管理器里那种文件右键菜单（打开方式、发送到、复制、属性、压缩……），
    /// 并在最上面加上本程序自己的几项。
    /// </summary>
    class ShellMenu : IDisposable
    {
        public const uint FirstShellId = 0x100;

        [StructLayout(LayoutKind.Sequential)]
        public struct CMINVOKECOMMANDINFO
        {
            public int cbSize;
            public int fMask;
            public IntPtr hwnd;
            public IntPtr lpVerb;
            public IntPtr lpParameters;
            public IntPtr lpDirectory;
            public int nShow;
            public int dwHotKey;
            public IntPtr hIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);
        [DllImport("shell32.dll")]
        static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);
        [DllImport("ole32.dll")] static extern void CoTaskMemFree(IntPtr pv);
        [DllImport("user32.dll")] public static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] public static extern bool DestroyMenu(IntPtr hMenu);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool AppendMenu(IntPtr hMenu, uint flags, UIntPtr id, string text);
        [DllImport("user32.dll")] public static extern int GetMenuItemCount(IntPtr hMenu);
        [DllImport("user32.dll")] public static extern uint TrackPopupMenuEx(IntPtr hmenu, uint flags, int x, int y, IntPtr hwnd, IntPtr lptpm);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        public const uint MF_STRING = 0x0, MF_SEPARATOR = 0x800, MF_GRAYED = 0x1;
        const uint TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 0x2;
        const uint CMF_NORMAL = 0x0, CMF_CANRENAME = 0x10, CMF_EXTENDEDVERBS = 0x100;
        const uint GCS_VERBW = 0x4;

        IntPtr pidl = IntPtr.Zero;
        IntPtr folderPtr = IntPtr.Zero, menuPtr = IntPtr.Zero;
        IContextMenu menu;
        public IContextMenu2 Menu2;
        public IContextMenu3 Menu3;
        public IntPtr HMenu = IntPtr.Zero;

        /// <summary>为文件创建外壳菜单。失败时抛异常，调用方退回到简单菜单。</summary>
        public ShellMenu(string path, IntPtr owner, bool extended)
        {
            uint attrs;
            int hr = SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out attrs);
            if (hr != 0) throw new COMException("SHParseDisplayName", hr);
            Guid iidFolder = typeof(IShellFolder).GUID;
            IntPtr child;
            hr = SHBindToParent(pidl, ref iidFolder, out folderPtr, out child);
            if (hr != 0) throw new COMException("SHBindToParent", hr);
            IShellFolder folder = (IShellFolder)Marshal.GetObjectForIUnknown(folderPtr);
            Guid iidMenu = typeof(IContextMenu).GUID;
            hr = folder.GetUIObjectOf(owner, 1, new IntPtr[] { child }, ref iidMenu, IntPtr.Zero, out menuPtr);
            if (hr != 0) throw new COMException("GetUIObjectOf", hr);
            menu = (IContextMenu)Marshal.GetObjectForIUnknown(menuPtr);
            try { Menu3 = (IContextMenu3)menu; } catch { Menu3 = null; }
            if (Menu3 == null) { try { Menu2 = (IContextMenu2)menu; } catch { Menu2 = null; } }

            HMenu = CreatePopupMenu();
            this.extended = extended;
        }

        ShellMenu() { }

        void Init(IntPtr contextMenuPtr, bool ext)
        {
            menuPtr = contextMenuPtr;
            menu = (IContextMenu)Marshal.GetObjectForIUnknown(menuPtr);
            try { Menu3 = (IContextMenu3)menu; } catch { Menu3 = null; }
            if (Menu3 == null) { try { Menu2 = (IContextMenu2)menu; } catch { Menu2 = null; } }
            HMenu = CreatePopupMenu();
            extended = ext;
        }

        /// <summary>桌面上一个或多个项目的右键菜单（children 是相对桌面的 pidl）</summary>
        public static ShellMenu ForItems(IShellFolder desktop, IntPtr[] children, IntPtr owner, bool ext)
        {
            Guid iidMenu = typeof(IContextMenu).GUID;
            IntPtr p;
            int hr = desktop.GetUIObjectOf(owner, (uint)children.Length, children, ref iidMenu, IntPtr.Zero, out p);
            if (hr != 0 || p == IntPtr.Zero) throw new COMException("GetUIObjectOf", hr);
            ShellMenu m = new ShellMenu();
            m.Init(p, ext);
            return m;
        }

        /// <summary>桌面空白处的右键菜单（新建、粘贴、显示设置、个性化……）</summary>
        public static ShellMenu ForBackground(IShellFolder desktop, IntPtr owner, bool ext)
        {
            Guid iidMenu = typeof(IContextMenu).GUID;
            IntPtr p;
            int hr = desktop.CreateViewObject(owner, ref iidMenu, out p);
            if (hr != 0 || p == IntPtr.Zero) throw new COMException("CreateViewObject", hr);
            ShellMenu m = new ShellMenu();
            m.Init(p, ext);
            return m;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DEFCONTEXTMENU
        {
            public IntPtr hwnd, pcmcb, pidlFolder, psf;
            public uint cidl;
            public IntPtr apidl, punkAssociationInfo;
            public uint cKeys;
            public IntPtr aKeys;
        }
        [DllImport("shell32.dll")] static extern int SHCreateDefaultContextMenu(ref DEFCONTEXTMENU pdcm, ref Guid riid, out IntPtr ppv);
        [DllImport("shell32.dll")] static extern int SHGetSpecialFolderLocation(IntPtr hwnd, int csidl, out IntPtr ppidl);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern int RegOpenKeyEx(IntPtr hKey, string subKey, int options, int sam, out IntPtr result);
        [DllImport("advapi32.dll")] static extern int RegCloseKey(IntPtr hKey);

        IntPtr[] regKeys;

        /// <summary>
        /// 和系统桌面一样的空白处菜单内容：按注册表 Directory\Background 和 DesktopBackground 里登记的项目生成
        /// （新建、显示设置、个性化，以及显卡驱动等软件加进来的项，带各自的图标）。
        /// </summary>
        public static ShellMenu ForDesktopBackground(IShellFolder desktop, IntPtr owner, bool ext)
        {
            IntPtr hkcr = new IntPtr(unchecked((int)0x80000000));
            List<IntPtr> keys = new List<IntPtr>();
            foreach (string k in new string[] { @"Directory\Background", "DesktopBackground" })
            {
                IntPtr h;
                if (RegOpenKeyEx(hkcr, k, 0, 0x20019 /*KEY_READ*/, out h) == 0) keys.Add(h);
            }
            IntPtr pidl = IntPtr.Zero, psf = IntPtr.Zero, arr = IntPtr.Zero;
            try
            {
                if (keys.Count == 0) throw new COMException("RegOpenKeyEx", -1);
                if (SHGetSpecialFolderLocation(IntPtr.Zero, 0 /*CSIDL_DESKTOP*/, out pidl) != 0) throw new COMException("SHGetSpecialFolderLocation", -1);
                psf = Marshal.GetComInterfaceForObject(desktop, typeof(IShellFolder));
                arr = Marshal.AllocHGlobal(IntPtr.Size * keys.Count);
                for (int i = 0; i < keys.Count; i++) Marshal.WriteIntPtr(arr, i * IntPtr.Size, keys[i]);
                DEFCONTEXTMENU d = new DEFCONTEXTMENU();
                d.hwnd = owner; d.pidlFolder = pidl; d.psf = psf; d.cidl = 0;
                d.cKeys = (uint)keys.Count; d.aKeys = arr;
                Guid iid = typeof(IContextMenu).GUID;
                IntPtr p;
                int hr = SHCreateDefaultContextMenu(ref d, ref iid, out p);
                if (hr != 0 || p == IntPtr.Zero) throw new COMException("SHCreateDefaultContextMenu", hr);
                ShellMenu m = new ShellMenu();
                m.Init(p, ext);
                m.regKeys = keys.ToArray();
                m.pidl = pidl; pidl = IntPtr.Zero;   // 菜单用完再释放
                keys.Clear();
                return m;
            }
            finally
            {
                foreach (IntPtr h in keys) RegCloseKey(h);
                if (arr != IntPtr.Zero) Marshal.FreeHGlobal(arr);
                if (psf != IntPtr.Zero) Marshal.Release(psf);
                if (pidl != IntPtr.Zero) CoTaskMemFree(pidl);
            }
        }

        bool extended;

        /// <summary>在已经加好自己菜单项之后，把系统菜单项追加进来</summary>
        public void AddShellItems()
        {
            uint flags = CMF_NORMAL | CMF_CANRENAME | (extended ? CMF_EXTENDEDVERBS : 0);
            menu.QueryContextMenu(HMenu, (uint)GetMenuItemCount(HMenu), FirstShellId, 0x7FFF, flags);
        }

        [DllImport("user32.dll")] public static extern bool DeleteMenu(IntPtr hMenu, uint uPosition, uint uFlags);
        [DllImport("user32.dll")] static extern int GetMenuItemID(IntPtr hMenu, int nPos);
        [DllImport("user32.dll")] static extern uint GetMenuState(IntPtr hMenu, uint uId, uint uFlags);

        /// <summary>系统加进来的菜单项的命令号</summary>
        public List<uint> ShellCommandIds()
        {
            List<uint> l = new List<uint>();
            int n = GetMenuItemCount(HMenu);
            for (int i = 0; i < n; i++)
            {
                int id = GetMenuItemID(HMenu, i);
                if (id >= (int)FirstShellId) l.Add((uint)id);
            }
            return l;
        }

        /// <summary>去掉开头、结尾和连续的分隔线</summary>
        public static void TidySeparators(IntPtr h)
        {
            const uint MF_BYPOSITION = 0x400;
            bool prevSep = true;
            for (int i = 0; i < GetMenuItemCount(h); )
            {
                bool sep = (GetMenuState(h, (uint)i, MF_BYPOSITION) & MF_SEPARATOR) != 0 && GetMenuItemID(h, i) == 0;
                if (sep && prevSep) { DeleteMenu(h, (uint)i, MF_BYPOSITION); continue; }
                prevSep = sep;
                i++;
            }
            int last = GetMenuItemCount(h) - 1;
            if (last >= 0 && (GetMenuState(h, (uint)last, MF_BYPOSITION) & MF_SEPARATOR) != 0 && GetMenuItemID(h, last) == 0)
                DeleteMenu(h, (uint)last, MF_BYPOSITION);
        }

        public uint Track(IntPtr owner, int x, int y)
        {
            SetForegroundWindow(owner); // 否则点菜单外面时菜单不会关闭
            uint cmd = TrackPopupMenuEx(HMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, x, y, owner, IntPtr.Zero);
            PostMessage(owner, 0, IntPtr.Zero, IntPtr.Zero);
            return cmd;
        }

        public string VerbOf(uint cmd)
        {
            try
            {
                StringBuilder sb = new StringBuilder(256);
                if (menu.GetCommandString(new UIntPtr(cmd - FirstShellId), GCS_VERBW, IntPtr.Zero, sb, (uint)sb.Capacity) == 0)
                    return sb.ToString();
            }
            catch { }
            return "";
        }

        public void Invoke(uint cmd, IntPtr owner, string directory)
        {
            CMINVOKECOMMANDINFO ci = new CMINVOKECOMMANDINFO();
            ci.cbSize = Marshal.SizeOf(typeof(CMINVOKECOMMANDINFO));
            ci.hwnd = owner;
            ci.lpVerb = new IntPtr((int)(cmd - FirstShellId));
            ci.nShow = 1; // SW_SHOWNORMAL
            IntPtr dir = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrEmpty(directory)) { dir = Marshal.StringToHGlobalAnsi(directory); ci.lpDirectory = dir; }
                menu.InvokeCommand(ref ci);
            }
            finally { if (dir != IntPtr.Zero) Marshal.FreeHGlobal(dir); }
        }

        /// <summary>按命令名执行（键盘快捷键用：delete、copy、cut、paste、properties）。要先调用过 AddShellItems。</summary>
        public void InvokeVerb(string verb, IntPtr owner, string directory, bool shift)
        {
            CMINVOKECOMMANDINFO ci = new CMINVOKECOMMANDINFO();
            ci.cbSize = Marshal.SizeOf(typeof(CMINVOKECOMMANDINFO));
            ci.hwnd = owner;
            ci.nShow = 1;
            if (shift) ci.fMask |= 0x10000000; // CMIC_MASK_SHIFT_DOWN：Shift+Delete = 直接删除，不进回收站
            IntPtr v = IntPtr.Zero, dir = IntPtr.Zero;
            try
            {
                v = Marshal.StringToHGlobalAnsi(verb);
                ci.lpVerb = v;
                if (!string.IsNullOrEmpty(directory)) { dir = Marshal.StringToHGlobalAnsi(directory); ci.lpDirectory = dir; }
                menu.InvokeCommand(ref ci);
            }
            finally
            {
                if (v != IntPtr.Zero) Marshal.FreeHGlobal(v);
                if (dir != IntPtr.Zero) Marshal.FreeHGlobal(dir);
            }
        }

        /// <summary>子菜单（打开方式、发送到等）需要把这些消息转给系统菜单</summary>
        public bool HandleMessage(ref System.Windows.Forms.Message m)
        {
            int msg = m.Msg;
            if (msg != 0x0117 /*WM_INITMENUPOPUP*/ && msg != 0x002B /*WM_DRAWITEM*/ && msg != 0x002C /*WM_MEASUREITEM*/ && msg != 0x0120 /*WM_MENUCHAR*/)
                return false;
            try
            {
                if (Menu3 != null)
                {
                    IntPtr result;
                    if (Menu3.HandleMenuMsg2(msg, m.WParam, m.LParam, out result) == 0) { m.Result = result; return true; }
                }
                else if (Menu2 != null)
                {
                    if (Menu2.HandleMenuMsg(msg, m.WParam, m.LParam) == 0) { m.Result = IntPtr.Zero; return true; }
                }
            }
            catch { }
            return false;
        }

        public void Dispose()
        {
            if (HMenu != IntPtr.Zero) { DestroyMenu(HMenu); HMenu = IntPtr.Zero; }
            try { if (menu != null) Marshal.ReleaseComObject(menu); } catch { }
            menu = null; Menu2 = null; Menu3 = null;
            if (menuPtr != IntPtr.Zero) { Marshal.Release(menuPtr); menuPtr = IntPtr.Zero; }
            if (folderPtr != IntPtr.Zero) { Marshal.Release(folderPtr); folderPtr = IntPtr.Zero; }
            if (pidl != IntPtr.Zero) { CoTaskMemFree(pidl); pidl = IntPtr.Zero; }
            if (regKeys != null) { foreach (IntPtr h in regKeys) RegCloseKey(h); regKeys = null; }
        }
    }
}
