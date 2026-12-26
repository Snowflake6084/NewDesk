using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace NewDesk
{
    // ---- 取桌面视图用到的 COM 接口（只声明用到的方法，其余按顺序占位） ----

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    interface IShellWindows
    {
        void _get_Count();
        void _Item();
        void _NewEnum();
        void _Register();
        void _RegisterPending();
        void _Revoke();
        void _OnNavigate();
        void _OnActivated();
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object pvarLoc,
                            [In, MarshalAs(UnmanagedType.Struct)] ref object pvarLocRoot,
                            int swClass, out int pHWND, int swfwOptions);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowser
    {
        void _GetWindow();
        void _ContextSensitiveHelp();
        void _InsertMenusSB();
        void _SetMenuSB();
        void _RemoveMenusSB();
        void _SetStatusTextSB();
        void _EnableModelessSB();
        void _TranslateAcceleratorSB();
        void _BrowseObject();
        void _GetViewStateStream();
        void _GetControlWindow();
        void _SendControlMsg();
        [PreserveSig] int QueryActiveShellView(out IntPtr ppshv);
    }

    [ComImport, Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView
    {
        void _GetCurrentViewMode();
        void _SetCurrentViewMode();
        [PreserveSig] int GetFolder(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
        [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
        void _Items();
        void _GetSelectionMarkedItem();
        void _GetFocusedItem();
        [PreserveSig] int GetItemPosition(IntPtr pidl, out Native.POINT ppt);
        [PreserveSig] int GetSpacing(out Native.POINT ppt);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellView
    {
        void _GetWindow();
        void _ContextSensitiveHelp();
        void _TranslateAccelerator();
        void _EnableModeless();
        void _UIActivate();
        [PreserveSig] int Refresh();
    }

    /// <summary>只用到读写图标大小（前面的方法按顺序占位）</summary>
    [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView2
    {
        // IFolderView
        void _GetCurrentViewMode(); void _SetCurrentViewMode(); void _GetFolder(); void _Item(); void _ItemCount(); void _Items();
        void _GetSelectionMarkedItem(); void _GetFocusedItem(); void _GetItemPosition(); void _GetSpacing(); void _GetDefaultSpacing();
        void _GetAutoArrange(); void _SelectItem(); void _SelectAndPositionItems();
        // IFolderView2
        void _SetGroupBy(); void _GetGroupBy(); void _SetViewProperty(); void _GetViewProperty(); void _SetTileViewProperties();
        void _SetExtendedTileViewProperties(); void _SetText(); void _SetCurrentFolderFlags(); void _GetCurrentFolderFlags();
        void _GetSortColumnCount(); void _SetSortColumns(); void _GetSortColumns(); void _GetItem(); void _GetVisibleItem();
        void _GetSelectedItem(); void _GetSelection(); void _GetSelectionState(); void _InvokeVerbOnSelection();
        [PreserveSig] int SetViewModeAndIconSize(int uViewMode, int iImageSize);
        [PreserveSig] int GetViewModeAndIconSize(out int puViewMode, out int piImageSize);
    }

    /// <summary>
    /// 像 QQ 桌面整理那样：文件留在桌面文件夹里，只是不在桌面上显示。
    /// 做法：从桌面图标列表里删掉对应的那一项（只是不显示，文件不动）。
    /// 不注入代码、不往资源管理器进程里写内存，只用普通窗口消息和系统 COM 接口。
    /// 资源管理器刷新桌面（F5、文件变化、重启）时会把图标重新显示出来，由调用方再藏一次；
    /// 本程序退出或没运行时，桌面一刷新就全部恢复。
    /// </summary>
    static class DesktopIcons
    {
        const int LVM_GETITEMCOUNT = 0x1004;
        const int LVM_DELETEITEM = 0x1008;
        const int SWC_DESKTOP = 8;
        const int SWFO_NEEDDISPATCH = 1;
        const uint SVGIO_ALLVIEW = 2;
        const uint SHGDN_FORPARSING = 0x8000;

        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("ole32.dll")] static extern void CoTaskMemFree(IntPtr pv);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int StrRetToBufW(IntPtr pstr, IntPtr pidl, StringBuilder pszBuf, int cchBuf);

        static DateTime lastErrLog = DateTime.MinValue;

        /// <summary>最近一次的情况（写日志排查用）</summary>
        public static string LastInfo = "";
        /// <summary>最近一次执行前列表里的图标数</summary>
        public static int LastListCount = -1;

        static void LogOnce(string msg)
        {
            if ((DateTime.Now - lastErrLog).TotalMinutes < 10) return;
            lastErrLog = DateTime.Now;
            Log.Write(msg + "（10 分钟内不再重复记录）");
        }

        /// <summary>桌面图标列表（SysListView32）</summary>
        public static IntPtr ListView()
        {
            IntPtr dv = Native.FindDesktopView();
            if (dv == IntPtr.Zero) return IntPtr.Zero;
            return Native.FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
        }

        /// <summary>当前桌面上显示的图标数（不需要跨进程内存，开销很小）</summary>
        public static int ShownCount()
        {
            IntPtr lv = ListView();
            if (lv == IntPtr.Zero) return -1;
            return SendMessage(lv, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero).ToInt32();
        }

        // 桌面视图对象缓存起来，避免每次都重新取（刷新时要尽快处理）
        static IFolderView cFv;
        static IShellFolder cFolder;
        static IntPtr cLv = IntPtr.Zero;

        static void ResetCache()
        {
            try { if (cFv != null) Marshal.ReleaseComObject(cFv); } catch { }
            try { if (cFolder != null) Marshal.ReleaseComObject(cFolder); } catch { }
            cFv = null; cFolder = null; cLv = IntPtr.Zero;
        }

        static bool GetView(IntPtr lv, out IFolderView fv, out IShellFolder folder)
        {
            fv = null; folder = null;
            if (cFv != null && cLv == lv) { fv = cFv; folder = cFolder; return true; }
            ResetCache();
            object sw = null, disp = null;
            IntPtr browserPtr = IntPtr.Zero, viewPtr = IntPtr.Zero, fvPtr = IntPtr.Zero, sfPtr = IntPtr.Zero;
            try
            {
                Type t = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"));
                sw = Activator.CreateInstance(t);
                IShellWindows windows = (IShellWindows)sw;
                object loc = null, root = null;
                int hwnd;
                disp = windows.FindWindowSW(ref loc, ref root, SWC_DESKTOP, out hwnd, SWFO_NEEDDISPATCH);
                if (disp == null) { LogOnce("取桌面视图失败：FindWindowSW 返回空"); return false; }
                IServiceProvider sp = (IServiceProvider)disp;
                Guid sidTop = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");   // SID_STopLevelBrowser
                Guid iidBrowser = typeof(IShellBrowser).GUID;
                if (sp.QueryService(ref sidTop, ref iidBrowser, out browserPtr) != 0 || browserPtr == IntPtr.Zero) { LogOnce("取桌面视图失败：QueryService"); return false; }
                IShellBrowser browser = (IShellBrowser)Marshal.GetObjectForIUnknown(browserPtr);
                if (browser.QueryActiveShellView(out viewPtr) != 0 || viewPtr == IntPtr.Zero) { LogOnce("取桌面视图失败：QueryActiveShellView"); return false; }
                Guid iidFv = typeof(IFolderView).GUID;
                if (Marshal.QueryInterface(viewPtr, ref iidFv, out fvPtr) != 0 || fvPtr == IntPtr.Zero) { LogOnce("取桌面视图失败：IFolderView"); return false; }
                fv = (IFolderView)Marshal.GetObjectForIUnknown(fvPtr);
                Guid iidSf = typeof(IShellFolder).GUID;
                if (fv.GetFolder(ref iidSf, out sfPtr) != 0 || sfPtr == IntPtr.Zero) { LogOnce("取桌面视图失败：GetFolder"); fv = null; return false; }
                folder = (IShellFolder)Marshal.GetObjectForIUnknown(sfPtr);
                cFv = fv; cFolder = folder; cLv = lv;
                return true;
            }
            catch (Exception ex) { LogOnce("取桌面视图出错: " + ex.Message); fv = null; folder = null; return false; }
            finally
            {
                if (sfPtr != IntPtr.Zero) Marshal.Release(sfPtr);
                if (fvPtr != IntPtr.Zero) Marshal.Release(fvPtr);
                if (viewPtr != IntPtr.Zero) Marshal.Release(viewPtr);
                if (browserPtr != IntPtr.Zero) Marshal.Release(browserPtr);
                try { if (disp != null) Marshal.ReleaseComObject(disp); } catch { }
                try { if (sw != null) Marshal.ReleaseComObject(sw); } catch { }
            }
        }

        /// <summary>让系统桌面真正刷新一次（和在系统桌面上按 F5 一样）</summary>
        public static bool RefreshNativeView()
        {
            IFolderView fv; IShellFolder folder;
            if (!TryGetView(out fv, out folder)) return false;
            try
            {
                IShellView sv = (IShellView)fv;
                return sv.Refresh() == 0;
            }
            catch (Exception ex) { ResetCache(); LogOnce("刷新系统桌面失败: " + ex.Message); return false; }
        }

        /// <summary>系统桌面现在的图标大小（像素，按当前缩放）。读不到返回 0。</summary>
        public static int NativeIconSize()
        {
            IFolderView fv; IShellFolder folder;
            if (!TryGetView(out fv, out folder)) return 0;
            try
            {
                IFolderView2 f2 = (IFolderView2)fv;
                int mode, size;
                if (f2.GetViewModeAndIconSize(out mode, out size) != 0) return 0;
                // 先确认读到的值像样（接口顺序对得上）再用
                if (mode < 1 || mode > 8 || size < 16 || size > 256) return 0;
                return size;
            }
            catch { return 0; }
        }

        /// <summary>系统桌面也改成同样的图标大小（这样退出 NewDesk 后系统桌面也是这个大小）</summary>
        public static void SetNativeIconSize(int px)
        {
            if (NativeIconSize() <= 0) return;   // 读都读不对就不写
            IFolderView fv; IShellFolder folder;
            if (!TryGetView(out fv, out folder)) return;
            try { ((IFolderView2)fv).SetViewModeAndIconSize(1 /*FVM_ICON*/, px); }
            catch (Exception ex) { LogOnce("设置系统桌面图标大小失败: " + ex.Message); }
        }

        /// <summary>取桌面视图（给读取原图标位置用）</summary>
        public static bool TryGetView(out IFolderView fv, out IShellFolder folder)
        {
            fv = null; folder = null;
            IntPtr lv = ListView();
            if (lv == IntPtr.Zero) return false;
            try { return GetView(lv, out fv, out folder); }
            catch { ResetCache(); return false; }
        }

        static string NameAt(IFolderView fv, IShellFolder folder, int i, IntPtr strret)
        {
            IntPtr pidl;
            if (fv.Item(i, out pidl) != 0 || pidl == IntPtr.Zero) return null;
            try
            {
                if (folder.GetDisplayNameOf(pidl, SHGDN_FORPARSING, strret) != 0) return null;
                StringBuilder sb = new StringBuilder(1024);
                if (StrRetToBufW(strret, pidl, sb, sb.Capacity) != 0) return null;
                return Norm(sb.ToString());
            }
            finally { CoTaskMemFree(pidl); }
        }

        /// <summary>
        /// 只看第 index 项（刚加进来的那个图标）：是格子里的就马上删掉。比整表检查快很多，减少闪现。
        /// 返回 true 表示删掉了。
        /// </summary>
        public static bool HideOne(int index, ICollection<string> hide)
        {
            if (index < 0 || hide == null || hide.Count == 0) return false;
            IntPtr lv = ListView();
            if (lv == IntPtr.Zero) return false;
            IFolderView fv; IShellFolder folder;
            if (!GetView(lv, out fv, out folder)) return false;
            IntPtr strret = Marshal.AllocCoTaskMem(1024);
            try
            {
                int n;
                if (fv.ItemCount(SVGIO_ALLVIEW, out n) != 0) return false;
                int lvCount = SendMessage(lv, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero).ToInt32();
                if (n != lvCount || index >= n) return false;
                string name = NameAt(fv, folder, index, strret);
                if (name == null) return false;
                foreach (string p in hide)
                    if (string.Equals(Norm(p), name, StringComparison.OrdinalIgnoreCase))
                        return SendMessage(lv, LVM_DELETEITEM, new IntPtr(index), IntPtr.Zero) != IntPtr.Zero;
                return false;
            }
            catch (Exception ex) { ResetCache(); LogOnce("隐藏单个桌面图标出错: " + ex.Message); return false; }
            finally { Marshal.FreeCoTaskMem(strret); }
        }

        /// <summary>
        /// 把 hide 里的文件从桌面图标列表里删掉。返回删掉的个数；-1 表示这次没法做（下次再试）。
        /// </summary>
        public static int Hide(ICollection<string> hide)
        {
            if (hide == null || hide.Count == 0) return 0;
            IntPtr lv = ListView();
            if (lv == IntPtr.Zero) { LogOnce("找不到桌面图标列表"); return -1; }
            IFolderView fv; IShellFolder folder;
            if (!GetView(lv, out fv, out folder)) return -1;
            IntPtr strret = Marshal.AllocCoTaskMem(1024);
            try
            {
                int n;
                if (fv.ItemCount(SVGIO_ALLVIEW, out n) != 0) { LastInfo = "ItemCount 失败"; ResetCache(); return -1; }
                int lvCount = SendMessage(lv, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero).ToInt32();
                LastListCount = lvCount;
                if (n != lvCount)
                {
                    // 视图和列表数量对不上（资源管理器正在刷新），这次不动，避免删错
                    LastInfo = "视图 " + n + " 项，列表 " + lvCount + " 项，对不上";
                    return -1;
                }
                HashSet<string> want = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string p in hide) want.Add(Norm(p));
                List<int> idx = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    string name = NameAt(fv, folder, i, strret);
                    if (name != null && want.Contains(name)) idx.Add(i);
                }
                LastInfo = "桌面 " + n + " 项，其中要隐藏 " + idx.Count + " 项";
                if (idx.Count == 0) return 0;
                int removed = 0;
                for (int k = idx.Count - 1; k >= 0; k--) // 从后往前删，前面的序号不会变
                    if (SendMessage(lv, LVM_DELETEITEM, new IntPtr(idx[k]), IntPtr.Zero) != IntPtr.Zero) removed++;
                LastInfo += "，已隐藏 " + removed + " 项";
                return removed;
            }
            catch (Exception ex)
            {
                ResetCache();   // 资源管理器重启等：下次重新取
                LogOnce("隐藏桌面图标出错: " + ex.Message);
                return -1;
            }
            finally { Marshal.FreeCoTaskMem(strret); }
        }

        static string Norm(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            return p.TrimEnd('\\', '/');
        }

        /// <summary>让桌面重新显示所有图标（图标列表若被临时遮住也一并恢复）</summary>
        public static void ShowAll()
        {
            SetListVisible(true);
            Native.RefreshDesktop();
        }

        /// <summary>临时把整个桌面图标列表藏起来/显示（只改显示状态，不动任何图标和文件）</summary>
        public static void SetListVisible(bool visible)
        {
            IntPtr lv = ListView();
            if (lv == IntPtr.Zero) return;
            if (Native.IsWindowVisible(lv) == visible) return;
            Native.ShowWindow(lv, visible ? 5 /*SW_SHOW*/ : 0 /*SW_HIDE*/);
        }
    }
}
