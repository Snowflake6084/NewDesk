using System;
using System.Collections.Generic;
using System.Drawing;

namespace NewDesk
{
    /// <summary>
    /// 桌面图标网格（纯计算，不依赖 Win32，方便测试）。
    /// 坐标都是虚拟屏幕坐标；格子原点在主屏工作区左上角，副屏在左/上方时列号、行号可以是负数。
    /// </summary>
    public class DesktopGrid
    {
        public Point Origin;          // 第 (0,0) 格左上角
        public Size Cell;             // 一格的宽高
        public Rectangle[] Areas;     // 各屏幕工作区
        public Rectangle[] Blocked;   // 格子（围栏）占用的区域，新图标不放在这里

        public DesktopGrid(Point origin, Size cell, Rectangle[] areas, Rectangle[] blocked)
        {
            Origin = origin;
            Cell = new Size(Math.Max(16, cell.Width), Math.Max(16, cell.Height));
            Areas = areas ?? new Rectangle[0];
            Blocked = blocked ?? new Rectangle[0];
        }

        public Rectangle CellRect(Point c)
        {
            return new Rectangle(Origin.X + c.X * Cell.Width, Origin.Y + c.Y * Cell.Height, Cell.Width, Cell.Height);
        }

        static int FloorDiv(int a, int b) { return a >= 0 ? a / b : -((-a + b - 1) / b); }

        /// <summary>某个点落在哪一格</summary>
        public Point CellAt(Point p)
        {
            return new Point(FloorDiv(p.X - Origin.X, Cell.Width), FloorDiv(p.Y - Origin.Y, Cell.Height));
        }

        /// <summary>这一格是否完整位于某个屏幕的工作区内</summary>
        public bool OnScreen(Point c)
        {
            Rectangle r = CellRect(c);
            foreach (Rectangle a in Areas) if (a.Contains(r)) return true;
            return false;
        }

        /// <summary>这一格是否被格子（围栏）挡住</summary>
        public bool IsBlocked(Point c)
        {
            Rectangle r = CellRect(c);
            r.Inflate(-Cell.Width / 4, -Cell.Height / 4);   // 只压到一点边不算
            foreach (Rectangle b in Blocked) if (b.IntersectsWith(r)) return true;
            return false;
        }

        public bool Usable(Point c) { return OnScreen(c) && !IsBlocked(c); }

        /// <summary>所有屏幕范围内的格子范围（列、行的最小最大值）</summary>
        void Bounds(out int c0, out int c1, out int r0, out int r1)
        {
            c0 = int.MaxValue; c1 = int.MinValue; r0 = int.MaxValue; r1 = int.MinValue;
            foreach (Rectangle a in Areas)
            {
                Point tl = CellAt(a.Location);
                Point br = CellAt(new Point(a.Right - 1, a.Bottom - 1));
                c0 = Math.Min(c0, tl.X); c1 = Math.Max(c1, br.X);
                r0 = Math.Min(r0, tl.Y); r1 = Math.Max(r1, br.Y);
            }
            if (c0 > c1) { c0 = c1 = r0 = r1 = 0; }
        }

        /// <summary>主屏上按"从上到下、再从左到右"找第一个空格（和 Windows 自动排列一样）</summary>
        public Point FirstFree(HashSet<Point> occupied)
        {
            if (Areas.Length == 0) return Point.Empty;
            Rectangle main = Areas[0];
            Point tl = CellAt(main.Location);
            Point br = CellAt(new Point(main.Right - 1, main.Bottom - 1));
            for (int col = tl.X; col <= br.X; col++)
                for (int row = tl.Y; row <= br.Y; row++)
                {
                    Point c = new Point(col, row);
                    if (!occupied.Contains(c) && Usable(c)) return c;
                }
            // 主屏放满了：去其他屏幕找
            int c0, c1, r0, r1;
            Bounds(out c0, out c1, out r0, out r1);
            for (int col = c0; col <= c1; col++)
                for (int row = r0; row <= r1; row++)
                {
                    Point c = new Point(col, row);
                    if (!occupied.Contains(c) && Usable(c)) return c;
                }
            // 真的满了：叠在左上角
            return tl;
        }

        /// <summary>离 target 最近的空格（拖放、被格子挡住时用）</summary>
        public Point NearestFree(Point target, HashSet<Point> occupied)
        {
            if (!occupied.Contains(target) && Usable(target)) return target;
            for (int d = 1; d < 200; d++)
            {
                Point best = Point.Empty; double bestDist = double.MaxValue; bool found = false;
                for (int dx = -d; dx <= d; dx++)
                    for (int dy = -d; dy <= d; dy++)
                    {
                        if (Math.Abs(dx) != d && Math.Abs(dy) != d) continue; // 只看这一圈
                        Point c = new Point(target.X + dx, target.Y + dy);
                        if (occupied.Contains(c) || !Usable(c)) continue;
                        double dist = dx * dx + dy * dy;
                        if (dist < bestDist) { bestDist = dist; best = c; found = true; }
                    }
                if (found) return best;
            }
            return FirstFree(occupied);
        }

        /// <summary>
        /// 给一组图标排位置：有保存位置且可用的就用保存的位置（被格子挡住只是临时挪到旁边，不改保存的位置）；
        /// 没有位置的按顺序找空格。返回 key → 格子。
        /// </summary>
        public Dictionary<string, Point> Arrange(IList<string> keys, IDictionary<string, Point> saved)
        {
            Dictionary<string, Point> result = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
            HashSet<Point> used = new HashSet<Point>();
            List<string> later = new List<string>();
            // 先放有保存位置、而且那一格能用的
            foreach (string k in keys)
            {
                Point c;
                if (saved != null && saved.TryGetValue(k, out c) && Usable(c) && !used.Contains(c))
                {
                    result[k] = c; used.Add(c);
                }
                else later.Add(k);
            }
            // 再放：保存位置被挡住/重复的（就近找），以及新的（找第一个空格）
            foreach (string k in later)
            {
                Point c;
                Point pos = (saved != null && saved.TryGetValue(k, out c)) ? NearestFree(c, used) : FirstFree(used);
                result[k] = pos; used.Add(pos);
            }
            return result;
        }
    }
}
