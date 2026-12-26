using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace NewDesk
{
    /// <summary>
    /// 用和 Windows 桌面完全相同的方式画图标下面的文字：
    /// 字体取系统"图标标题字体"，用系统的 DrawText 规则断行和加省略号，用系统的 DrawShadowText 画柔和阴影
    /// （和资源管理器桌面图标列表用的是同一个函数）。
    /// 这些系统函数不支持透明背景，所以同一段文字在黑底、白底上各画一次，算出每个像素的透明度。
    /// </summary>
    class LabelRenderer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct LOGFONT
        {
            public int lfHeight, lfWidth, lfEscapement, lfOrientation, lfWeight;
            public byte lfItalic, lfUnderline, lfStrikeOut, lfCharSet, lfOutPrecision, lfClipPrecision, lfQuality, lfPitchAndFamily;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string lfFaceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; } }

        [StructLayout(LayoutKind.Sequential)]
        struct TEXTMETRIC
        {
            public int tmHeight, tmAscent, tmDescent, tmInternalLeading, tmExternalLeading, tmAveCharWidth, tmMaxCharWidth,
                tmWeight, tmOverhang, tmDigitizedAspectX, tmDigitizedAspectY;
            public char tmFirstChar, tmLastChar, tmDefaultChar, tmBreakChar;
            public byte tmItalic, tmUnderlined, tmStruckOut, tmPitchAndFamily, tmCharSet;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfo(uint action, uint param, ref LOGFONT lf, uint winIni);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFontIndirect(ref LOGFONT lf);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int DrawText(IntPtr hdc, string text, int len, ref RECT rc, uint flags);
        [DllImport("gdi32.dll")] static extern int SetBkMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] static extern uint SetTextColor(IntPtr hdc, int color);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] static extern bool GetTextMetrics(IntPtr hdc, out TEXTMETRIC tm);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref Native.BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibrary(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr module, string name);

        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
        delegate int DrawShadowTextFn(IntPtr hdc, [MarshalAs(UnmanagedType.LPWStr)] string text, uint cch, ref RECT rc, uint flags, int crText, int crShadow, int ixOffset, int iyOffset);

        const uint DT_SINGLELINE = 0x20, DT_CENTER = 0x1, DT_WORDBREAK = 0x10, DT_CALCRECT = 0x400, DT_NOPREFIX = 0x800, DT_EDITCONTROL = 0x2000, DT_END_ELLIPSIS = 0x8000;
        public const int Pad = 3;   // 阴影会超出文字范围一点

        IntPtr hfont = IntPtr.Zero;
        IntPtr measureDc = IntPtr.Zero, measureOldFont = IntPtr.Zero;
        int color = 0xFFFFFF;
        public int LineHeight { get; private set; }
        readonly Dictionary<string, Bitmap> cache = new Dictionary<string, Bitmap>();

        static DrawShadowTextFn shadowFn;
        static bool shadowLooked;

        /// <summary>能用系统的方式画（不能用时调用方退回 .NET 自己画）</summary>
        public static LabelRenderer TryCreate(string face, float pt, bool bold, int brightness, float scale)
        {
            try
            {
                LabelRenderer r = new LabelRenderer();
                r.SetStyle(face, pt, bold, brightness, scale);
                return r;
            }
            catch (Exception ex) { Log.Write("系统文字绘制不可用，改用备用方式: " + ex.Message); return null; }
        }

        /// <summary>字体：face 为空、pt 为 0 时和系统桌面一样</summary>
        public void SetStyle(string face, float pt, bool bold, int brightness, float scale)
        {
            LOGFONT lf = new LOGFONT();
            if (!SystemParametersInfo(0x1F /*SPI_GETICONTITLELOGFONT*/, (uint)Marshal.SizeOf(typeof(LOGFONT)), ref lf, 0))
                throw new InvalidOperationException("SPI_GETICONTITLELOGFONT");
            if (!string.IsNullOrEmpty(face)) lf.lfFaceName = face;
            if (pt > 0) lf.lfHeight = -(int)Math.Round(pt * 96f * scale / 72f);
            if (bold) lf.lfWeight = 700;
            IntPtr f = CreateFontIndirect(ref lf);
            if (f == IntPtr.Zero) throw new InvalidOperationException("CreateFontIndirect");
            FreeFont();
            hfont = f;
            int lv = (int)Math.Round(255 * Math.Max(30, Math.Min(100, brightness)) / 100.0);
            color = lv | (lv << 8) | (lv << 16);
            ClearCache();
            EnsureMeasureDc();
            TEXTMETRIC tm;
            LineHeight = GetTextMetrics(measureDc, out tm) && tm.tmHeight > 0 ? tm.tmHeight : 16;
            LookUpShadow();
        }

        void EnsureMeasureDc()
        {
            if (measureDc == IntPtr.Zero)
            {
                IntPtr screen = Native.GetDC(IntPtr.Zero);
                try { measureDc = Native.CreateCompatibleDC(screen); }
                finally { Native.ReleaseDC(IntPtr.Zero, screen); }
            }
            IntPtr old = Native.SelectObject(measureDc, hfont);
            if (measureOldFont == IntPtr.Zero) measureOldFont = old;
        }

        /// <summary>全名显示需要多高（宽度固定，按系统规则断行）</summary>
        public int Measure(string text, int width)
        {
            if (string.IsNullOrEmpty(text)) return LineHeight;
            RECT r = new RECT(0, 0, Math.Max(1, width), 0);
            DrawText(measureDc, text, text.Length, ref r, DT_CENTER | DT_WORDBREAK | DT_NOPREFIX | DT_EDITCONTROL | DT_CALCRECT);
            return Math.Max(LineHeight, r.Bottom - r.Top);
        }

        /// <summary>
        /// 画好的文字（含阴影，带透明度，预乘格式）。图像比文字区域四周各大 Pad 像素。
        /// clamp=true：只显示 height 高的几行，放不下的末尾加"..."（和桌面没选中时一样）。
        /// </summary>
        public Bitmap Render(string text, int width, int height, bool clamp) { return Render(text, width, height, clamp, false); }

        /// <summary>单行（格子列表模式）：靠左，放不下末尾加"..."</summary>
        public Bitmap RenderLine(string text, int width) { return Render(text, width, LineHeight, true, true); }

        /// <summary>单行要多宽（判断是不是显示不下）</summary>
        public int MeasureLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            RECT r = new RECT(0, 0, 0, 0);
            DrawText(measureDc, text, text.Length, ref r, DT_SINGLELINE | DT_NOPREFIX | DT_CALCRECT);
            return r.Right - r.Left;
        }

        Bitmap Render(string text, int width, int height, bool clamp, bool single)
        {
            string key = (single ? "s|" : clamp ? "1|" : "0|") + width + "|" + height + "|" + text;
            Bitmap b;
            if (cache.TryGetValue(key, out b)) return b;
            if (cache.Count > 600) ClearCache();
            b = RenderNow(text ?? "", Math.Max(1, width), Math.Max(1, height), clamp, single);
            cache[key] = b;
            return b;
        }

        Bitmap RenderNow(string text, int width, int height, bool clamp, bool single)
        {
            int w = width + Pad * 2, h = height + Pad * 2;
            int[] onBlack = DrawOn(text, w, h, width, height, clamp, single, false);
            int[] onWhite = DrawOn(text, w, h, width, height, clamp, single, true);
            int[] px = new int[w * h];
            for (int i = 0; i < px.Length; i++) px[i] = Matte(onBlack[i], onWhite[i]);
            Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try { for (int y = 0; y < h; y++) Marshal.Copy(px, y * w, new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), w); }
            finally { bmp.UnlockBits(data); }
            return bmp;
        }

        int[] DrawOn(string text, int w, int h, int width, int height, bool clamp, bool single, bool white)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr dc = IntPtr.Zero, dib = IntPtr.Zero, oldBmp = IntPtr.Zero, oldFont = IntPtr.Zero;
            try
            {
                dc = Native.CreateCompatibleDC(screen);
                Native.BITMAPINFOHEADER bh = new Native.BITMAPINFOHEADER();
                bh.biSize = Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                bh.biWidth = w; bh.biHeight = -h; bh.biPlanes = 1; bh.biBitCount = 32;
                IntPtr bits;
                dib = CreateDIBSection(screen, ref bh, 0, out bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero) throw new InvalidOperationException("CreateDIBSection");
                oldBmp = Native.SelectObject(dc, dib);
                int[] px = new int[w * h];
                if (white) { for (int i = 0; i < px.Length; i++) px[i] = unchecked((int)0xFFFFFFFF); Marshal.Copy(px, 0, bits, px.Length); }
                oldFont = Native.SelectObject(dc, hfont);
                SetBkMode(dc, 1 /*TRANSPARENT*/);
                RECT r = new RECT(Pad, Pad, Pad + width, Pad + height);
                uint flags = single ? DT_SINGLELINE | DT_NOPREFIX | DT_END_ELLIPSIS
                                    : DT_CENTER | DT_WORDBREAK | DT_NOPREFIX | DT_EDITCONTROL | (clamp ? DT_END_ELLIPSIS : 0);
                bool done = false;
                if (shadowFn != null)
                {
                    try { done = shadowFn(dc, text, (uint)text.Length, ref r, flags, color, 0, 1, 1) > 0; }
                    catch { shadowFn = null; }
                }
                if (!done)
                {
                    // 备用：自己画一层偏移的阴影
                    RECT rs = new RECT(r.Left + 1, r.Top + 1, r.Right + 1, r.Bottom + 1);
                    SetTextColor(dc, 0);
                    DrawText(dc, text, text.Length, ref rs, flags);
                    SetTextColor(dc, color);
                    DrawText(dc, text, text.Length, ref r, flags);
                }
                GdiFlush();
                Marshal.Copy(bits, px, 0, px.Length);
                return px;
            }
            finally
            {
                if (oldFont != IntPtr.Zero) Native.SelectObject(dc, oldFont);
                if (oldBmp != IntPtr.Zero) Native.SelectObject(dc, oldBmp);
                if (dib != IntPtr.Zero) Native.DeleteObject(dib);
                if (dc != IntPtr.Zero) Native.DeleteDC(dc);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        /// <summary>
        /// 同一个像素在黑底、白底上画出来的颜色 → 带透明度的预乘颜色。
        /// 黑底上的结果就是"预乘颜色"；白底比黑底亮多少，就说明有多透明。纯计算，自测里有用例。
        /// </summary>
        public static int Matte(int black, int white)
        {
            int br = (black >> 16) & 0xFF, bg = (black >> 8) & 0xFF, bb = black & 0xFF;
            int wr = (white >> 16) & 0xFF, wg = (white >> 8) & 0xFF, wb = white & 0xFF;
            int a = Math.Max(255 - (wr - br), Math.Max(255 - (wg - bg), 255 - (wb - bb)));
            a = Math.Max(a, Math.Max(br, Math.Max(bg, bb)));
            if (a < 0) a = 0; if (a > 255) a = 255;
            return (a << 24) | (Math.Min(br, a) << 16) | (Math.Min(bg, a) << 8) | Math.Min(bb, a);
        }

        /// <summary>找系统的 DrawShadowText（在新版通用控件库 comctl32 6.x 里）</summary>
        static void LookUpShadow()
        {
            if (shadowLooked) return;
            shadowLooked = true;
            try
            {
                IntPtr mod = IntPtr.Zero;
                foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                {
                    if (!string.Equals(m.ModuleName, "comctl32.dll", StringComparison.OrdinalIgnoreCase)) continue;
                    try { if (m.FileVersionInfo.FileMajorPart >= 6) { mod = m.BaseAddress; break; } } catch { }
                }
                if (mod == IntPtr.Zero)
                {
                    string dll = FindComctl6();
                    if (dll != null) mod = LoadLibrary(dll);
                }
                if (mod == IntPtr.Zero) { Log.Write("没找到 comctl32 6.x，文字阴影用备用方式"); return; }
                IntPtr p = GetProcAddress(mod, "DrawShadowText");
                if (p == IntPtr.Zero) { Log.Write("没找到 DrawShadowText，文字阴影用备用方式"); return; }
                shadowFn = (DrawShadowTextFn)Marshal.GetDelegateForFunctionPointer(p, typeof(DrawShadowTextFn));
            }
            catch (Exception ex) { Log.Write("查找 DrawShadowText 失败: " + ex.Message); }
        }

        static string FindComctl6()
        {
            try
            {
                string sxs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "WinSxS");
                string arch = IntPtr.Size == 8 ? "amd64" : "x86";
                string[] dirs = Directory.GetDirectories(sxs, arch + "_microsoft.windows.common-controls_6595b64144ccf1df_6.*");
                string best = null; Version bestV = null;
                foreach (string d in dirs)
                {
                    string f = Path.Combine(d, "comctl32.dll");
                    if (!File.Exists(f)) continue;
                    string[] parts = Path.GetFileName(d).Split(new char[] { '_' });
                    Version v = null;
                    foreach (string s in parts) { Version t; if (s.StartsWith("6.") && Version.TryParse(s, out t)) { v = t; break; } }
                    if (v != null && (bestV == null || v > bestV)) { bestV = v; best = f; }
                }
                return best;
            }
            catch { return null; }
        }

        public void ClearCache()
        {
            foreach (Bitmap b in cache.Values) { try { b.Dispose(); } catch { } }
            cache.Clear();
        }

        void FreeFont()
        {
            if (hfont == IntPtr.Zero) return;
            if (measureDc != IntPtr.Zero && measureOldFont != IntPtr.Zero) { Native.SelectObject(measureDc, measureOldFont); measureOldFont = IntPtr.Zero; }
            Native.DeleteObject(hfont);
            hfont = IntPtr.Zero;
        }

        public void Dispose()
        {
            ClearCache();
            FreeFont();
            if (measureDc != IntPtr.Zero) { Native.DeleteDC(measureDc); measureDc = IntPtr.Zero; }
        }
    }
}
