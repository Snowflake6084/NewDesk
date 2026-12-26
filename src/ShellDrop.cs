using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace NewDesk
{
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
    }

    /// <summary>
    /// 处理文件夹、任意扩展名的文件夹快捷方式、回收站和程序拖放目标。
    /// 文件夹快捷方式先解析为真实目录；本地目录及 UNC 网络共享均可作为目标。
    /// 默认移动，按住 Ctrl 复制，Alt 或 Ctrl+Shift 创建快捷方式。
    /// </summary>
    class ShellDrop
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHParseDisplayName(string name, IntPtr pbc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
        [DllImport("shell32.dll")]
        static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr ppv, out IntPtr ppidlLast);

        const uint SFGAO_LINK = 0x00010000;
        const string FolderShortcutClsid = "{0AFACED1-E828-11D1-9187-B532F1E9575D}";

        // Shortcut classification is used repeatedly while enumerating desktop items.
        // Cache by path + file length + last-write time to avoid reopening the same files.
        sealed class ShortcutProbe
        {
            public long Length;
            public long LastWriteTicks;
            public bool IsShortcut;
        }
        static readonly object shortcutCacheGate = new object();
        static readonly Dictionary<string, ShortcutProbe> shortcutCache =
            new Dictionary<string, ShortcutProbe>(StringComparer.OrdinalIgnoreCase);

        // Injectable resolver used only by the built-in self-tests. Production uses IShellLinkW.
        internal static Func<string, string> TestResolveLink { get; set; }

        IDropTarget target;
        string folder;   // 放进去的实际文件夹（文件夹快捷方式解析出的目标）；不是文件夹时为空
        public string Key { get; private set; }

        public bool Active { get { return target != null; } }

        // 仅作为整理框拖放后的收据使用：不能只凭来源消失就认定移动成功。
        // UI 拖放在同一 STA 线程上串行执行，序号用于排除上一次拖放留下的状态。
        static long folderMoveSerial;
        static string movedSource, movedTarget;
        static bool movedTargetExisted;
        public static long FolderMoveSerial { get { return folderMoveSerial; } }

        public static string ExpectedMoveTargetSince(long serial, string source)
        {
            if (folderMoveSerial == serial || !DesktopHelper.SamePath(source, movedSource ?? "")) return null;
            // 目标已有同名文件时，Shell 可能自动重命名；无法可靠校验就不删除整理框记录。
            return movedTargetExisted ? null : movedTarget;
        }

        public static bool WasAmbiguousMoveSince(long serial, string source)
        {
            return folderMoveSerial != serial && DesktopHelper.SamePath(source, movedSource ?? "") && movedTargetExisted;
        }

        /// <summary>原文件消失、目标文件存在，才允许自动从整理框移除。</summary>
        public static bool MoveVerified(string source, string destination)
        {
            return !string.IsNullOrEmpty(source) && !string.IsNullOrEmpty(destination) &&
                   !DesktopHelper.Exists(source) && DesktopHelper.Exists(destination);
        }

        // ---------- 规则（纯计算，自测里有用例） ----------

        /// <summary>
        /// 资源管理器的规则：返回这次应该用的效果（只留一种，交给系统执行）。
        /// keyState：4 = Shift，8 = Ctrl，32 = Alt。sources 为空（不是文件）时不干预。
        /// </summary>
        public static DragDropEffects Wanted(string targetFolder, string[] sources, int keyState, DragDropEffects allowed)
        {
            if (string.IsNullOrEmpty(targetFolder) || sources == null || sources.Length == 0) return allowed;
            bool ctrl = (keyState & 8) != 0, shift = (keyState & 4) != 0, alt = (keyState & 32) != 0;
            foreach (string source in sources)
            {
                if (string.IsNullOrEmpty(source)) continue;
                if (DesktopHelper.SamePath(source, targetFolder)) return DragDropEffects.None;
                // 目标处于源路径下面时不允许投放（文件夹不能移动到自己的子目录）。
                // 不在高频 DragOver 中访问文件系统，避免网络盘检查造成卡顿。
                try
                {
                    string from = Path.GetFullPath(source).TrimEnd('\\', '/');
                    string to = Path.GetFullPath(targetFolder).TrimEnd('\\', '/');
                    if (to.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return DragDropEffects.None;
                }
                catch { }
            }
            DragDropEffects want;
            if (alt || (ctrl && shift)) want = DragDropEffects.Link;
            else if (ctrl) want = DragDropEffects.Copy;
            else want = DragDropEffects.Move;   // 放到文件夹 / 文件夹快捷方式上：默认移动
            if ((allowed & want) != 0) return want;
            if ((allowed & DragDropEffects.Copy) != 0) return DragDropEffects.Copy;
            return allowed;
        }

        public static bool SameDrive(string target, string[] sources)
        {
            try
            {
                string root = Path.GetPathRoot(target);
                if (string.IsNullOrEmpty(root)) return false;
                foreach (string s in sources)
                    if (!string.Equals(Path.GetPathRoot(s), root, StringComparison.OrdinalIgnoreCase)) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Windows“网络位置”不是一个 .lnk 文件，而是带 desktop.ini + target.lnk 的特殊文件夹。
        /// desktop.ini 中 CLSID2={0AFACED1-E828-11D1-9187-B532F1E9575D} 表示 Folder Shortcut。
        /// 不能把这个外层文件夹当作真实投放目录，否则文件会被移入本机的快捷方式容器。
        /// </summary>
        public static bool IsFolderShortcutDirectory(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!Directory.Exists(path)) return false;
                string ini = Path.Combine(path, "desktop.ini");
                if (!File.Exists(ini)) return false;
                string content = File.ReadAllText(ini, Encoding.Default).Replace(" ", "").Replace("\t", "");
                if (content.IndexOf("CLSID2=" + FolderShortcutClsid, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                // 少数创建工具会写 CLSID 而不是 CLSID2；只接受同一个 Windows Folder Shortcut CLSID。
                return content.IndexOf("CLSID=" + FolderShortcutClsid, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        /// <summary>判断是不是快捷方式文件，或 Windows Network Shortcuts 形式的文件夹快捷方式。</summary>
        public static bool IsShortcutFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (IsFolderShortcutDirectory(path)) return true;
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                FileInfo info = new FileInfo(path);
                if (!info.Exists) return false;
                long length = info.Length, writeTicks = info.LastWriteTimeUtc.Ticks;
                lock (shortcutCacheGate)
                {
                    ShortcutProbe cached;
                    if (shortcutCache.TryGetValue(path, out cached) &&
                        cached.Length == length && cached.LastWriteTicks == writeTicks)
                        return cached.IsShortcut;
                }

                bool result = HasShellLinkHeader(path) || HasShellLinkAttribute(path);
                lock (shortcutCacheGate)
                {
                    if (shortcutCache.Count > 512) shortcutCache.Clear();
                    shortcutCache[path] = new ShortcutProbe {
                        Length = length, LastWriteTicks = writeTicks, IsShortcut = result
                    };
                }
                return result;
            }
            catch { return false; }
        }

        static bool HasShellLinkAttribute(string path)
        {
            IntPtr pidl = IntPtr.Zero;
            try
            {
                uint attrs = 0;
                int hr = SHParseDisplayName(path, IntPtr.Zero, out pidl, SFGAO_LINK, out attrs);
                return hr == 0 && pidl != IntPtr.Zero && (attrs & SFGAO_LINK) != 0;
            }
            catch { return false; }
            finally { if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl); }
        }

        static bool HasShellLinkHeader(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                byte[] header = new byte[20];
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    int offset = 0;
                    while (offset < header.Length)
                    {
                        int read = fs.Read(header, offset, header.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                }
                // SHELL_LINK_HEADER_SIZE = 0x4C；LinkCLSID = 00021401-0000-0000-C000-000000000046
                byte[] clsid = new byte[] { 0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00,
                    0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46 };
                if (header[0] != 0x4C || header[1] != 0 || header[2] != 0 || header[3] != 0) return false;
                for (int i = 0; i < clsid.Length; i++)
                    if (header[i + 4] != clsid[i]) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>文件夹本身、普通 .lnk，或 Windows 文件夹快捷方式最终指向的真实文件夹。</summary>
        public static string FolderOf(string path)
        {
            return ResolveFolderObject(path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
        }

        static string ResolveFolderObject(string path, HashSet<string> visited, int depth)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith("::") || depth > 5) return null;
            path = NormalizeLinkTarget(path);
            if (string.IsNullOrEmpty(path) || !visited.Add(path)) return null;
            try
            {
                // 关键：必须先识别 Folder Shortcut，再判断 Directory.Exists。
                // Network Shortcuts 外层容器本身就是目录，但真正目标保存在其中的 target.lnk。
                if (IsFolderShortcutDirectory(path))
                {
                    string targetLink = Path.Combine(path, "target.lnk");
                    if (!File.Exists(targetLink)) return null;
                    string target = ResolveLink(targetLink);
                    // 这是 Windows 明确标记为 Folder Shortcut 的对象，target.lnk 的目标就是文件夹。
                    // 即使 NAS 离线也保留 UNC，真正 Drop 时再由 Execute 检查可访问性。
                    if (IsUncPath(target)) return target;
                    return ResolveFolderObject(target, visited, depth + 1);
                }
                if (Directory.Exists(path)) return path;
                if (File.Exists(path) && IsShortcutFile(path))
                {
                    string target = ResolveLink(path);
                    // 桌面 .lnk 可能先指向 Network Shortcuts 下的 Folder Shortcut 容器。
                    if (IsFolderShortcutDirectory(target)) return ResolveFolderObject(target, visited, depth + 1);
                    // 普通 .lnk 仍需确认目标是目录，避免把 UNC 文件误当成文件夹。
                    if (!string.IsNullOrEmpty(target) && Directory.Exists(target)) return target;
                }
            }
            catch { }
            return null;
        }

        /// <summary>本地快捷方式目标失效时返回目标路径；UNC 网络目标留到真正 Drop 时检查。</summary>
        public static string BrokenShortcut(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (IsFolderShortcutDirectory(path))
            {
                string targetLink = Path.Combine(path, "target.lnk");
                if (!File.Exists(targetLink)) return "网络位置快捷方式缺少 target.lnk：" + targetLink;
                string target = ResolveLink(targetLink);
                if (string.IsNullOrEmpty(target)) return "网络位置快捷方式的 target.lnk 无法解析：" + targetLink;
                if (IsUncPath(target)) return null; // NAS 在线检查延迟到真正松开鼠标时执行
                if (IsFolderShortcutDirectory(target)) return BrokenShortcut(target);
                return Directory.Exists(target) ? null : target;
            }
            if (!IsShortcutFile(path)) return null;
            if (!File.Exists(path)) return "快捷方式文件不存在：" + path;
            string linkTarget = ResolveLink(path);
            if (string.IsNullOrEmpty(linkTarget)) return "快捷方式的目标无法解析";
            // 普通 .lnk 可能指向一个 Network Shortcuts 文件夹；继续检查其内部 target.lnk。
            if (IsFolderShortcutDirectory(linkTarget)) return BrokenShortcut(linkTarget);
            // UNC 网络目标在真正 Drop 时检查，避免网络断开时鼠标悬停卡住。
            if (IsUncPath(linkTarget)) return null;
            return !File.Exists(linkTarget) && !Directory.Exists(linkTarget) ? linkTarget : null;
        }

        /// <summary>UNC 网络共享路径，例如 \\\\192.168.1.100\\shared。</summary>
        public static bool IsUncPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return true;
            if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) return false;
            return path.StartsWith(@"\\", StringComparison.Ordinal);
        }

        static string NormalizeLinkTarget(string target)
        {
            if (string.IsNullOrEmpty(target)) return target;
            target = Environment.ExpandEnvironmentVariables(target.Trim());
            // 将 Shell 返回的扩展 UNC / DOS 设备路径转为普通 Win32 路径，便于 .NET 和资源管理器访问。
            if (target.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + target.Substring(8);
            if (target.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                return target.Substring(4);
            return target;
        }

        /// <summary>外部文件拖放包含的实际文件路径。</summary>
        public static string[] ReadSources(DragEventArgs e) { return Sources(e); }

        static string ResolveLink(string lnk)
        {
            object o = null;
            try
            {
                if (TestResolveLink != null) return NormalizeLinkTarget(TestResolveLink(lnk));
                o = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046")));
                ((System.Runtime.InteropServices.ComTypes.IPersistFile)o).Load(lnk, 0);
                // UNC 路径可能较长，不能只用 1024 字符缓冲区。
                StringBuilder sb = new StringBuilder(32768);
                if (((IShellLinkW)o).GetPath(sb, sb.Capacity, IntPtr.Zero, 0x4 /*SLGP_RAWPATH*/) != 0) return null;
                return NormalizeLinkTarget(sb.ToString());
            }
            catch { return null; }
            finally { if (o != null) try { Marshal.ReleaseComObject(o); } catch { } }
        }

        static string[] Sources(DragEventArgs e)
        {
            try { return e.Data.GetData(DataFormats.FileDrop) as string[]; } catch { return null; }
        }

        // ---------- 和系统的接收方打交道 ----------

        /// <summary>这一项能不能接收拖放（文件夹、快捷方式、程序、回收站）</summary>
        public static bool CanDrop(IShellFolder parent, IntPtr child)
        {
            uint attr = 0x100; // SFGAO_DROPTARGET
            try { parent.GetAttributesOf(1, new IntPtr[] { child }, ref attr); } catch { return false; }
            return (attr & 0x100) != 0;
        }

        /// <summary>路径对应的项目能不能接收拖放</summary>
        public static bool CanDropPath(string path)
        {
            // 文件夹快捷方式（扩展名可能不是 .lnk）的接收方必须是真实目标文件夹。
            string realFolder = FolderOf(path);
            string bindPath = realFolder ?? path;
            IntPtr pidl = IntPtr.Zero, parentPtr = IntPtr.Zero;
            try
            {
                IShellFolder parent; IntPtr child;
                if (!Bind(bindPath, out pidl, out parentPtr, out parent, out child)) return false;
                return CanDrop(parent, child);
            }
            finally { Free(pidl, parentPtr); }
        }

        static bool Bind(string path, out IntPtr pidl, out IntPtr parentPtr, out IShellFolder parent, out IntPtr child)
        {
            parent = null; child = IntPtr.Zero; parentPtr = IntPtr.Zero;
            uint attrs;
            if (SHParseDisplayName(path, IntPtr.Zero, out pidl, 0, out attrs) != 0 || pidl == IntPtr.Zero) return false;
            Guid iid = typeof(IShellFolder).GUID;
            if (SHBindToParent(pidl, ref iid, out parentPtr, out child) != 0 || parentPtr == IntPtr.Zero) return false;
            parent = (IShellFolder)Marshal.GetObjectForIUnknown(parentPtr);
            return true;
        }

        static void Free(IntPtr pidl, IntPtr parentPtr)
        {
            if (parentPtr != IntPtr.Zero) Marshal.Release(parentPtr);
            if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl);
        }

        /// <summary>开始对某一项拖放（key 一样时什么都不做）</summary>
        public bool Enter(string key, IShellFolder parent, IntPtr child, string path, IntPtr owner, DragEventArgs e)
        {
            if (target != null && string.Equals(key, Key, StringComparison.OrdinalIgnoreCase)) return true;
            Leave();
            string realFolder = FolderOf(path);
            // 对任意扩展名的文件夹快捷方式，都绑定到真实目标目录，避免投放到快捷方式文件本身。
            if (!string.IsNullOrEmpty(realFolder) && IsShortcutFile(path))
            {
                IntPtr pidl = IntPtr.Zero, parentPtr = IntPtr.Zero;
                try
                {
                    IShellFolder realParent; IntPtr realChild;
                    if (!Bind(realFolder, out pidl, out parentPtr, out realParent, out realChild)) return false;
                    return EnterCore(key, realParent, realChild, realFolder, owner, e);
                }
                finally { Free(pidl, parentPtr); }
            }
            return EnterCore(key, parent, child, realFolder, owner, e);
        }

        bool EnterCore(string key, IShellFolder parent, IntPtr child, string realFolder, IntPtr owner, DragEventArgs e)
        {
            ComDataObject com = e.Data as ComDataObject;
            if (com == null) return false;
            try
            {
                Guid iid = typeof(IDropTarget).GUID;
                IntPtr p;
                if (parent.GetUIObjectOf(owner, 1, new IntPtr[] { child }, ref iid, IntPtr.Zero, out p) != 0 || p == IntPtr.Zero) return false;
                try { target = (IDropTarget)Marshal.GetObjectForIUnknown(p); }
                finally { Marshal.Release(p); }
                Key = key;
                folder = realFolder;
                int eff = (int)Wanted(folder, Sources(e), e.KeyState, e.AllowedEffect);
                if (eff == 0 || target.DragEnter(com, e.KeyState, new POINTL(e.X, e.Y), ref eff) < 0)
                {
                    Release();
                    return false;
                }
                return true;
            }
            catch (Exception ex) { Log.Write("进入拖放目标 " + key + " 失败: " + ex.Message); Release(); return false; }
        }

        /// <summary>按路径开始（格子里的项目用）</summary>
        public bool EnterPath(string path, IntPtr owner, DragEventArgs e)
        {
            if (target != null && path == Key) return true;
            IntPtr pidl = IntPtr.Zero, parentPtr = IntPtr.Zero;
            try
            {
                IShellFolder parent; IntPtr child;
                string actual = FolderOf(path);
                string bindPath = actual ?? path;
                if (!Bind(bindPath, out pidl, out parentPtr, out parent, out child)) { Leave(); return false; }
                // Enter 仍使用原始路径作为 Key，但已将 COM 接收目标指向实际目录。
                return EnterCoreForPath(path, parent, child, actual, owner, e);
            }
            finally { Free(pidl, parentPtr); }
        }

        bool EnterCoreForPath(string key, IShellFolder parent, IntPtr child, string realFolder, IntPtr owner, DragEventArgs e)
        {
            if (target != null && string.Equals(key, Key, StringComparison.OrdinalIgnoreCase)) return true;
            Leave();
            return EnterCore(key, parent, child, realFolder, owner, e);
        }

        public DragDropEffects Over(DragEventArgs e)
        {
            if (target == null) return DragDropEffects.None;
            int eff = (int)Wanted(folder, Sources(e), e.KeyState, e.AllowedEffect);
            try { if (eff == 0 || target.DragOver(e.KeyState, new POINTL(e.X, e.Y), ref eff) < 0) eff = 0; }
            catch (Exception ex) { Log.Write("拖放悬停失败: " + ex.Message); eff = 0; }
            return (DragDropEffects)eff & e.AllowedEffect;
        }

        public DragDropEffects Drop(DragEventArgs e)
        {
            if (target == null) return DragDropEffects.None;
            ComDataObject com = e.Data as ComDataObject;
            string[] sources = Sources(e);
            string realFolder = folder;
            int eff = (int)Wanted(realFolder, sources, e.KeyState, e.AllowedEffect);
            IDropTarget t = target;
            target = null; Key = null; folder = null;
            bool targetExisted = false;
            string dest = null;
            if (!string.IsNullOrEmpty(realFolder) && sources != null && sources.Length == 1)
            {
                dest = Path.Combine(realFolder, Path.GetFileName(sources[0].TrimEnd('\\', '/')));
                targetExisted = DesktopHelper.Exists(dest);
            }
            try
            {
                if (com == null || eff == 0 || t.Drop(com, e.KeyState, new POINTL(e.X, e.Y), ref eff) < 0) eff = 0;
            }
            catch (Exception ex) { Log.Write("放下失败: " + ex.Message); eff = 0; }
            finally { try { Marshal.ReleaseComObject(t); } catch { } }
            DragDropEffects result = (DragDropEffects)eff & e.AllowedEffect;
            // 将预期目标提供给整理框的完成回调；最终由源路径+目标路径双重验证。
            if (dest != null && result == DragDropEffects.Move)
            {
                folderMoveSerial++;
                movedSource = sources[0]; movedTarget = dest;
                movedTargetExisted = targetExisted;
                Log.Write("文件夹拖放已交给 Shell: " + movedSource + " -> " + dest);
            }
            return result;
        }

        public void Leave()
        {
            if (target != null) { try { target.DragLeave(); } catch { } }
            Release();
        }

        void Release()
        {
            if (target != null) { try { Marshal.ReleaseComObject(target); } catch { } }
            target = null; Key = null; folder = null;
        }
    }
}
