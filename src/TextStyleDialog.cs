using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;

namespace NewDesk
{
    /// <summary>桌面图标文字：字体、字号、粗体、文字亮度。改动实时显示在桌面上，取消则恢复。</summary>
    class TextStyleDialog : Form
    {
        static TextStyleDialog openOne;

        readonly Controller app;
        readonly SurfaceForm surface;
        readonly string oldFont; readonly float oldSize; readonly bool oldBold; readonly int oldBright;
        ComboBox fontBox;
        NumericUpDown sizeBox;
        CheckBox boldBox;
        TrackBar bright;
        Label brightVal;
        bool loading;

        internal TextStyleDialog(Controller app, SurfaceForm surface)
        {
            this.app = app;
            this.surface = surface;
            AppConfig c = app.Config;
            oldFont = c.IconFont; oldSize = c.IconFontSize; oldBold = c.IconFontBold; oldBright = c.IconTextBrightness;

            Text = T.S("tsTitle");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9f);
            ClientSize = new Size(400, 214);

            string sysFamily; float sysPt;
            SurfaceForm.SystemIconFont(out sysFamily, out sysPt);

            AddLabel(T.S("tsFont"), 14, 17);
            fontBox = new ComboBox();
            fontBox.DropDownStyle = ComboBoxStyle.DropDownList;
            fontBox.Location = new Point(116, 13); fontBox.Width = 270;
            fontBox.MaxDropDownItems = 20;
            List<string> names = new List<string>();
            try
            {
                using (InstalledFontCollection ifc = new InstalledFontCollection())
                    foreach (FontFamily f in ifc.Families)
                        if (f.IsStyleAvailable(FontStyle.Regular)) names.Add(f.Name);
            }
            catch { }
            if (!names.Contains(sysFamily)) names.Insert(0, sysFamily);
            names.Sort(StringComparer.CurrentCulture);
            foreach (string n in names) fontBox.Items.Add(n);
            Controls.Add(fontBox);

            AddLabel(T.S("tsSize"), 14, 55);
            sizeBox = new NumericUpDown();
            sizeBox.Location = new Point(116, 51); sizeBox.Width = 70;
            sizeBox.Minimum = 6; sizeBox.Maximum = 24; sizeBox.DecimalPlaces = 1; sizeBox.Increment = 0.5m;
            Controls.Add(sizeBox);

            boldBox = new CheckBox();
            boldBox.Text = T.S("tsBold"); boldBox.AutoSize = true; boldBox.Location = new Point(206, 54);
            Controls.Add(boldBox);

            AddLabel(T.S("tsBright"), 14, 95);
            bright = new TrackBar();
            bright.Minimum = 30; bright.Maximum = 100; bright.TickFrequency = 10; bright.SmallChange = 1; bright.LargeChange = 5;
            bright.Location = new Point(110, 88); bright.Width = 226;
            Controls.Add(bright);
            brightVal = new Label(); brightVal.AutoSize = true; brightVal.Location = new Point(340, 95);
            Controls.Add(brightVal);

            Button def = new Button();
            def.Text = T.S("tsDefault"); def.Location = new Point(14, 172); def.Width = 120;
            def.Click += delegate { LoadValues(sysFamily, (decimal)sysPt, false, 100); Apply(); };
            Button ok = new Button();
            ok.Text = T.S("ok"); ok.DialogResult = DialogResult.OK; ok.Location = new Point(230, 172); ok.Width = 75;
            Button cancel = new Button();
            cancel.Text = T.S("cancel"); cancel.DialogResult = DialogResult.Cancel; cancel.Location = new Point(311, 172); cancel.Width = 75;
            Controls.Add(def); Controls.Add(ok); Controls.Add(cancel);
            AcceptButton = ok; CancelButton = cancel;

            LoadValues(string.IsNullOrEmpty(c.IconFont) ? sysFamily : c.IconFont,
                       (decimal)(c.IconFontSize > 0 ? c.IconFontSize : sysPt), c.IconFontBold, c.IconTextBrightness);

            fontBox.SelectedIndexChanged += delegate { Apply(); };
            sizeBox.ValueChanged += delegate { Apply(); };
            boldBox.CheckedChanged += delegate { Apply(); };
            bright.ValueChanged += delegate { Apply(); };
        }

        void AddLabel(string text, int x, int y)
        {
            Label l = new Label(); l.Text = text; l.AutoSize = true; l.Location = new Point(x, y);
            Controls.Add(l);
        }

        void LoadValues(string family, decimal size, bool bold, int brightness)
        {
            loading = true;
            int i = fontBox.Items.IndexOf(family);
            if (i < 0) { fontBox.Items.Insert(0, family); i = 0; }
            fontBox.SelectedIndex = i;
            sizeBox.Value = Math.Max(sizeBox.Minimum, Math.Min(sizeBox.Maximum, Math.Round(size * 2) / 2));
            boldBox.Checked = bold;
            bright.Value = Math.Max(30, Math.Min(100, brightness));
            brightVal.Text = bright.Value + "%";
            loading = false;
        }

        void Apply()
        {
            brightVal.Text = bright.Value + "%";
            if (loading) return;
            string sysFamily; float sysPt;
            SurfaceForm.SystemIconFont(out sysFamily, out sysPt);
            AppConfig c = app.Config;
            string fam = fontBox.SelectedItem as string ?? sysFamily;
            float size = (float)sizeBox.Value;
            // 和系统一样的就存成"跟随系统"（以后系统改了字体也跟着变）
            c.IconFont = fam == sysFamily ? "" : fam;
            c.IconFontSize = Math.Abs(size - Math.Round(sysPt * 2) / 2) < 0.01 ? 0 : size;
            c.IconFontBold = boldBox.Checked;
            c.IconTextBrightness = bright.Value;
            if (surface != null && !surface.IsDisposed) surface.ApplyTextStyle();
            app.TextStyleChanged();
        }

        public static void Open(Controller app, SurfaceForm surface)
        {
            if (openOne != null && !openOne.IsDisposed) { openOne.Activate(); return; }
            using (TextStyleDialog d = new TextStyleDialog(app, surface))
            {
                openOne = d;
                if (d.ShowDialog() == DialogResult.OK) app.Save();
                else
                {
                    app.Config.IconFont = d.oldFont; app.Config.IconFontSize = d.oldSize;
                    app.Config.IconFontBold = d.oldBold; app.Config.IconTextBrightness = d.oldBright;
                    if (surface != null && !surface.IsDisposed) surface.ApplyTextStyle();
                    app.TextStyleChanged();
                }
                openOne = null;
            }
        }
    }
}
