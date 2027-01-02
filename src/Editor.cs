// 截圖編輯視窗：調整大小、裁切、馬賽克、塗黑、方框、箭頭、文字、文字辨識
//
// 每次編輯完都自動更新剪貼簿：避免「打了馬賽克，剪貼簿裡卻還是沒遮的原圖」。
// 單鍵快捷鍵：C 裁切、M 馬賽克、B 塗黑、R 方框、A 箭頭、T 文字、S 調整大小、O 文字辨識、
//             Ctrl+Z 復原、Ctrl+C 複製、Ctrl+S 另存、Esc 取消工具／關閉
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace QuickOCR
{
    enum EditTool { None, Crop, Mosaic, Black, Box, Arrow, Text }

    class EditorForm : Form
    {
        const long UndoBudget = 400L * 1024 * 1024; // 復原用的記憶體上限（長截圖一張可能上百 MB）
        static readonly Color Ink = Color.FromArgb(230, 30, 30);

        Bitmap image;
        readonly List<Bitmap> undo = new List<Bitmap>();
        readonly OcrService ocr;
        readonly Config config;
        readonly Panel scroller;
        readonly Canvas canvas;
        readonly Label info;
        readonly Dictionary<EditTool, ToolStripButton> toolButtons = new Dictionary<EditTool, ToolStripButton>();
        ToolStripButton undoBtn, ocrBtn;
        EditTool tool = EditTool.None;
        float zoom = 1f;
        bool dragging;
        Point dragStart, dragNow; // 圖片座標
        bool ocrRunning, editorClosed;
        int imageRevision;

        public static void Open(Bitmap img, OcrService ocr, Config config, string message)
        {
            EditorForm f = null;
            try
            {
                f = new EditorForm(img, ocr, config, message);
                f.Show();
                f.Activate();
            }
            catch
            {
                try { if (f != null) f.Dispose(); }
                finally { img.Dispose(); }
                throw;
            }
        }

        EditorForm(Bitmap img, OcrService ocr, Config config, string message)
        {
            image = img;
            this.ocr = ocr;
            this.config = config;
            Text = "QuickOCR 截圖";
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft JhengHei UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            KeyPreview = true;

            ToolStrip bar = new ToolStrip();
            bar.GripStyle = ToolStripGripStyle.Hidden;
            bar.ImageScalingSize = new Size(1, 1);
            AddTool(bar, EditTool.Crop, "裁切 C", "拖曳框出要留下的範圍");
            AddTool(bar, EditTool.Mosaic, "馬賽克 M", "拖曳框出要打馬賽克的地方（病人姓名、病歷號建議用塗黑）");
            AddTool(bar, EditTool.Black, "塗黑 B", "拖曳框出要塗黑的地方（最保險的遮蔽方式）");
            AddTool(bar, EditTool.Box, "方框 R", "拖曳畫紅色方框");
            AddTool(bar, EditTool.Arrow, "箭頭 A", "從起點拖到箭頭要指的地方");
            AddTool(bar, EditTool.Text, "文字 T", "點一下要放文字的位置");
            bar.Items.Add(new ToolStripSeparator());
            AddAction(bar, "調整大小… S", "依百分比縮放", delegate { ResizeDialog(); });
            undoBtn = AddAction(bar, "復原 Ctrl+Z", "", delegate { Undo(); });
            bar.Items.Add(new ToolStripSeparator());
            AddAction(bar, "複製 Ctrl+C", "", delegate { Copy("已複製到剪貼簿"); });
            AddAction(bar, "另存 PNG… Ctrl+S", "", delegate { SaveAs(); });
            ocrBtn = AddAction(bar, "文字辨識 O", "把圖上的文字複製到剪貼簿（保留換行）", delegate { RunOcr(); });

            info = new Label();
            info.Dock = DockStyle.Bottom;
            info.Height = 24;
            info.Padding = new Padding(8, 4, 0, 0);

            scroller = new Panel();
            scroller.Dock = DockStyle.Fill;
            scroller.AutoScroll = true;
            scroller.BackColor = Color.FromArgb(60, 60, 60);
            canvas = new Canvas(this);
            canvas.Name = "canvas"; // 給自動測試找（UI Automation 的 AutomationId）
            canvas.Location = new Point(0, 0);
            scroller.Controls.Add(canvas);

            Controls.Add(scroller);
            Controls.Add(info);
            Controls.Add(bar);

            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int w = Math.Min(Math.Max(image.Width + 60, 760), wa.Width * 3 / 4);
            int h = Math.Min(image.Height + 140, wa.Height * 3 / 4);
            ClientSize = new Size(w, Math.Max(h, 320));
            scroller.Resize += delegate { Relayout(); };
            Relayout();
            UpdateUi(message);
        }

        void AddTool(ToolStrip bar, EditTool t, string text, string tip)
        {
            ToolStripButton b = new ToolStripButton(text);
            b.ToolTipText = tip;
            b.Click += delegate { SetTool(tool == t ? EditTool.None : t); };
            bar.Items.Add(b);
            toolButtons[t] = b;
        }

        static ToolStripButton AddAction(ToolStrip bar, string text, string tip, EventHandler click)
        {
            ToolStripButton b = new ToolStripButton(text);
            if (tip.Length > 0) b.ToolTipText = tip;
            b.Click += click;
            bar.Items.Add(b);
            return b;
        }

        void SetTool(EditTool t)
        {
            tool = t;
            dragging = false;
            foreach (KeyValuePair<EditTool, ToolStripButton> kv in toolButtons) kv.Value.Checked = kv.Key == t;
            canvas.Cursor = t == EditTool.None ? Cursors.Default : (t == EditTool.Text ? Cursors.IBeam : Cursors.Cross);
            canvas.Invalidate();
        }

        // 圖比視窗寬就縮到剛好放得下（長截圖常見）；控制項最高 32000 像素
        void Relayout()
        {
            int avail = Math.Max(100, scroller.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 4);
            zoom = Math.Min(1f, (float)avail / image.Width);
            if (image.Height * zoom > 32000) zoom = 32000f / image.Height;
            canvas.Size = new Size(Math.Max(1, (int)(image.Width * zoom)), Math.Max(1, (int)(image.Height * zoom)));
            canvas.Invalidate();
        }

        void UpdateUi(string message)
        {
            info.Text = image.Width + " × " + image.Height + (zoom < 0.999f ? "（顯示 " + (int)Math.Round(zoom * 100) + "%）" : "") + (message.Length > 0 ? "　　" + message : "");
            undoBtn.Enabled = undo.Count > 0;
        }

        // ---------- 編輯 ----------

        void PushUndo()
        {
            long bytes = (long)image.Width * image.Height * 4;
            long used = 0;
            foreach (Bitmap b in undo) used += (long)b.Width * b.Height * 4;
            while (undo.Count > 0 && (undo.Count >= 15 || used + bytes > UndoBudget))
            {
                Bitmap old = undo[0];
                used -= (long)old.Width * old.Height * 4;
                undo.RemoveAt(0);
                old.Dispose();
            }
            if (bytes <= UndoBudget)
                undo.Add((Bitmap)image.Clone());
        }

        void Replace(Bitmap next)
        {
            imageRevision++;
            Bitmap old = image;
            image = next;
            old.Dispose();
            Relayout();
        }

        void Edited(string what)
        {
            imageRevision++;
            canvas.Invalidate();
            Copy(what + "，剪貼簿已更新");
        }

        void Undo()
        {
            if (undo.Count == 0) return;
            Bitmap prev = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
            Replace(prev);
            Copy("已復原，剪貼簿已更新");
        }

        void Apply(Rectangle r, Point a, Point b)
        {
            if (tool == EditTool.Arrow)
            {
                if (Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < 6) return;
                PushUndo();
                using (Graphics g = Graphics.FromImage(image))
                using (Pen p = new Pen(Ink, ArrowWidth()))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (AdjustableArrowCap cap = new AdjustableArrowCap(4f, 4f))
                    {
                        p.CustomEndCap = cap;
                        g.DrawLine(p, a, b);
                    }
                }
                Edited("已畫箭頭");
                return;
            }
            r.Intersect(new Rectangle(0, 0, image.Width, image.Height));
            if (r.Width < 3 || r.Height < 3) return;
            PushUndo();
            switch (tool)
            {
                case EditTool.Crop:
                    Replace(image.Clone(r, PixelFormat.Format32bppArgb));
                    SetTool(EditTool.None);
                    Edited("已裁切");
                    return;
                case EditTool.Mosaic:
                    Pixelate(image, r, Math.Min(r.Width, r.Height) >= 96 ? 16 : 10); // 格子太小可能還看得出字
                    Edited("已打馬賽克");
                    return;
                case EditTool.Black:
                    using (Graphics g = Graphics.FromImage(image)) g.FillRectangle(Brushes.Black, r);
                    Edited("已塗黑");
                    return;
                case EditTool.Box:
                    using (Graphics g = Graphics.FromImage(image))
                    using (Pen p = new Pen(Ink, ArrowWidth()))
                    {
                        p.Alignment = PenAlignment.Inset;
                        g.DrawRectangle(p, r);
                    }
                    Edited("已畫方框");
                    return;
            }
        }

        float ArrowWidth() { return Math.Max(3f, Math.Min(image.Width, 2000) / 300f); }

        // 馬賽克：每格填該格的平均色（直接改像素，貼出去的圖無法還原）
        static void Pixelate(Bitmap bmp, Rectangle r, int block)
        {
            BitmapData bd = bmp.LockBits(r, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int[] px = new int[r.Width * r.Height];
                for (int y = 0; y < r.Height; y++) Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), px, y * r.Width, r.Width);
                for (int by = 0; by < r.Height; by += block)
                    for (int bx = 0; bx < r.Width; bx += block)
                    {
                        int bw = Math.Min(block, r.Width - bx), bh = Math.Min(block, r.Height - by);
                        long sr = 0, sg = 0, sb = 0;
                        for (int y = by; y < by + bh; y++)
                            for (int x = bx; x < bx + bw; x++)
                            {
                                int c = px[y * r.Width + x];
                                sr += (c >> 16) & 255; sg += (c >> 8) & 255; sb += c & 255;
                            }
                        int n = bw * bh;
                        int avg = unchecked((int)0xFF000000) | (int)(sr / n) << 16 | (int)(sg / n) << 8 | (int)(sb / n);
                        for (int y = by; y < by + bh; y++)
                            for (int x = bx; x < bx + bw; x++) px[y * r.Width + x] = avg;
                    }
                for (int y = 0; y < r.Height; y++) Marshal.Copy(px, y * r.Width, new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), r.Width);
            }
            finally { bmp.UnlockBits(bd); }
        }

        void PlaceText(Point at)
        {
            string text = TextPrompt.Ask(this, "要放在圖上的文字：");
            if (string.IsNullOrEmpty(text)) return;
            PushUndo();
            float size = Math.Max(18f, Math.Min(image.Width, 2000) / 40f);
            using (Graphics g = Graphics.FromImage(image))
            using (Font f = new Font("Microsoft JhengHei UI", size, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Brush bg = new SolidBrush(Color.FromArgb(220, 255, 255, 255)))
            using (Brush fg = new SolidBrush(Ink))
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                SizeF sz = g.MeasureString(text, f);
                g.FillRectangle(bg, at.X - 4, at.Y - 2, sz.Width + 8, sz.Height + 4);
                g.DrawString(text, f, fg, at.X, at.Y);
            }
            Edited("已加文字");
        }

        void ResizeDialog()
        {
            const long MaxEditPixels = 32L * 1024 * 1024;
            int pct = ResizePrompt.Ask(this, image.Width, image.Height);
            if (pct <= 0 || pct == 100) return;
            long nw64 = Math.Max(1L, (long)image.Width * pct / 100);
            long nh64 = Math.Max(1L, (long)image.Height * pct / 100);
            if (nw64 > int.MaxValue || nh64 > int.MaxValue || nw64 > MaxEditPixels / nh64)
            {
                MessageBox.Show(this, "調整後圖片太大，請降低比例。", "QuickOCR");
                return;
            }
            Bitmap next = null;
            try
            {
                next = new Bitmap((int)nw64, (int)nh64, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(next))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    using (ImageAttributes ia = new ImageAttributes())
                    {
                        ia.SetWrapMode(WrapMode.TileFlipXY); // 邊緣不會出現半透明黑邊
                        g.DrawImage(image, new Rectangle(0, 0, next.Width, next.Height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, ia);
                    }
                }
                PushUndo();
                Bitmap committed = next;
                next = null;
                Replace(committed);
                Edited("已調整為 " + pct + "%");
            }
            catch (OutOfMemoryException)
            {
                UpdateUi("記憶體不足，未完成調整");
            }
            finally
            {
                if (next != null) next.Dispose();
            }
        }

        // ---------- 輸出 ----------

        void Copy(string message)
        {
            UpdateUi(ClipImage.Set(image) ? message : "複製失敗：剪貼簿被其他程式鎖住，請再按一次複製");
        }

        void SaveAs()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Filter = "PNG 圖片|*.png";
                d.FileName = "截圖_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { image.Save(d.FileName, ImageFormat.Png); UpdateUi("已存檔：" + d.FileName); }
                catch (Exception ex) { MessageBox.Show(this, "存檔失敗：" + ex.Message, "QuickOCR"); }
            }
        }

        async void RunOcr()
        {
            if (ocrRunning || editorClosed || IsDisposed || Disposing) return;
            if (!ocr.HasAny) { MessageBox.Show(this, "這台電腦沒有可用的辨識語言（點右下角圖示 →「辨識語言檢查」）", "QuickOCR"); return; }
            ocrRunning = true;
            ocrBtn.Enabled = false;
            int revision = imageRevision;
            UpdateUi("辨識中…");
            try
            {
                string text;
                using (Bitmap copy = (Bitmap)image.Clone()) text = await ocr.RecognizeAsync(copy, true, config.Scale);
                if (editorClosed || IsDisposed || Disposing) return;
                if (revision != imageRevision)
                {
                    UpdateUi("圖片已變更，已捨棄舊辨識結果");
                    return;
                }
                if (string.IsNullOrEmpty(text) || text.Trim().Length == 0) UpdateUi("沒有辨識到文字");
                else if (MainForm.SetClipboard(text)) UpdateUi("文字已複製到剪貼簿（" + text.Split('\n').Length + " 行）");
                else UpdateUi("複製失敗：剪貼簿被其他程式鎖住");
            }
            catch (Exception ex)
            {
                Log.Error("Editor.RunOcr", ex);
                if (!editorClosed && !IsDisposed && !Disposing)
                    UpdateUi("辨識失敗：" + ex.Message);
            }
            finally
            {
                ocrRunning = false;
                if (!editorClosed && !IsDisposed && !Disposing)
                    ocrBtn.Enabled = true;
            }
        }

        // ---------- 鍵盤 ----------

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            switch (keyData)
            {
                case Keys.C: SetTool(tool == EditTool.Crop ? EditTool.None : EditTool.Crop); return true;
                case Keys.M: SetTool(tool == EditTool.Mosaic ? EditTool.None : EditTool.Mosaic); return true;
                case Keys.B: SetTool(tool == EditTool.Black ? EditTool.None : EditTool.Black); return true;
                case Keys.R: SetTool(tool == EditTool.Box ? EditTool.None : EditTool.Box); return true;
                case Keys.A: SetTool(tool == EditTool.Arrow ? EditTool.None : EditTool.Arrow); return true;
                case Keys.T: SetTool(tool == EditTool.Text ? EditTool.None : EditTool.Text); return true;
                case Keys.S: ResizeDialog(); return true;
                case Keys.O: RunOcr(); return true;
                case Keys.Control | Keys.Z: Undo(); return true;
                case Keys.Control | Keys.C: Copy("已複製到剪貼簿"); return true;
                case Keys.Control | Keys.S: SaveAs(); return true;
                case Keys.Escape:
                    if (dragging) { dragging = false; canvas.Invalidate(); }
                    else if (tool != EditTool.None) SetTool(EditTool.None);
                    else Close();
                    return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            editorClosed = true;
            foreach (Bitmap b in undo) b.Dispose();
            undo.Clear();
            image.Dispose();
            base.OnFormClosed(e);
        }

        // ---------- 畫布 ----------

        Point ToImage(Point p)
        {
            return new Point(Math.Max(0, Math.Min(image.Width - 1, (int)(p.X / zoom))), Math.Max(0, Math.Min(image.Height - 1, (int)(p.Y / zoom))));
        }

        static Rectangle Norm(Point a, Point b)
        {
            return new Rectangle(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X) + 1, Math.Abs(a.Y - b.Y) + 1);
        }

        class Canvas : Control
        {
            readonly EditorForm f;

            public Canvas(EditorForm owner)
            {
                f = owner;
                DoubleBuffered = true;
                SetStyle(ControlStyles.Selectable, false);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.InterpolationMode = f.zoom < 0.999f ? InterpolationMode.HighQualityBilinear : InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                // 只畫看得到的那一段（長截圖整張畫會很慢）
                RectangleF src = new RectangleF(e.ClipRectangle.X / f.zoom, e.ClipRectangle.Y / f.zoom, e.ClipRectangle.Width / f.zoom, e.ClipRectangle.Height / f.zoom);
                g.DrawImage(f.image, e.ClipRectangle, src, GraphicsUnit.Pixel);
                if (!f.dragging) return;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Point ds = f.dragStart, dn = f.dragNow; // 先複製出來（Form 欄位直接取成員會有警告）
                PointF a = new PointF(ds.X * f.zoom, ds.Y * f.zoom), b = new PointF(dn.X * f.zoom, dn.Y * f.zoom);
                if (f.tool == EditTool.Arrow)
                {
                    using (Pen p = new Pen(Ink, Math.Max(2f, f.ArrowWidth() * f.zoom)))
                    using (AdjustableArrowCap cap = new AdjustableArrowCap(4f, 4f))
                    {
                        p.CustomEndCap = cap;
                        g.DrawLine(p, a, b);
                    }
                    return;
                }
                RectangleF r = RectangleF.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
                using (Pen p = new Pen(f.tool == EditTool.Box ? Ink : Color.FromArgb(0, 150, 255), 2f))
                {
                    if (f.tool != EditTool.Box) p.DashStyle = DashStyle.Dash;
                    g.DrawRectangle(p, r.X, r.Y, r.Width, r.Height);
                }
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left || f.tool == EditTool.None) return;
                Point p = f.ToImage(e.Location);
                if (f.tool == EditTool.Text) { f.PlaceText(p); return; }
                f.dragging = true;
                f.dragStart = f.dragNow = p;
                Capture = true;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                if (!f.dragging) return;
                f.dragNow = f.ToImage(e.Location);
                Invalidate();
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                if (!f.dragging || e.Button != MouseButtons.Left) return;
                f.dragging = false;
                Capture = false;
                f.dragNow = f.ToImage(e.Location);
                f.Apply(Norm(f.dragStart, f.dragNow), f.dragStart, f.dragNow);
                Invalidate();
            }
        }
    }

    // 輸入文字的小對話框
    static class TextPrompt
    {
        public static string Ask(IWin32Window owner, string label)
        {
            using (Form d = SmallDialog("加文字"))
            {
                Label l = new Label(); l.Text = label; l.AutoSize = true; l.Location = new Point(12, 12);
                System.Windows.Forms.TextBox t = new System.Windows.Forms.TextBox(); t.SetBounds(12, 36, 320, 24);
                Button ok = DialogButton("確定", DialogResult.OK, 176, 70), cancel = DialogButton("取消", DialogResult.Cancel, 256, 70);
                d.Controls.AddRange(new Control[] { l, t, ok, cancel });
                d.AcceptButton = ok; d.CancelButton = cancel;
                d.ClientSize = new Size(344, 108);
                return d.ShowDialog(owner) == DialogResult.OK ? t.Text.Trim() : null;
            }
        }

        public static Form SmallDialog(string title)
        {
            Form d = new Form();
            d.Text = title;
            d.Font = new Font("Microsoft JhengHei UI", 9f);
            d.AutoScaleMode = AutoScaleMode.Dpi;
            d.FormBorderStyle = FormBorderStyle.FixedDialog;
            d.MaximizeBox = false; d.MinimizeBox = false;
            d.ShowInTaskbar = false;
            d.TopMost = true;
            d.StartPosition = FormStartPosition.CenterParent;
            return d;
        }

        public static Button DialogButton(string text, DialogResult r, int x, int y)
        {
            Button b = new Button(); b.Text = text; b.DialogResult = r; b.SetBounds(x, y, 76, 28);
            return b;
        }
    }

    // 調整大小對話框：百分比，即時顯示結果尺寸
    static class ResizePrompt
    {
        public static int Ask(IWin32Window owner, int w, int h)
        {
            using (Form d = TextPrompt.SmallDialog("調整大小"))
            {
                Label l = new Label(); l.Text = "縮放比例（%）："; l.AutoSize = true; l.Location = new Point(12, 16);
                NumericUpDown n = new NumericUpDown(); n.Minimum = 10; n.Maximum = 400; n.Increment = 5; n.Value = 50; n.SetBounds(130, 12, 80, 24);
                Label result = new Label(); result.AutoSize = true; result.Location = new Point(12, 48);
                EventHandler upd = delegate { int p = (int)n.Value; result.Text = "目前 " + w + " × " + h + "　→　" + Math.Max(1, w * p / 100) + " × " + Math.Max(1, h * p / 100); };
                n.ValueChanged += upd; upd(null, EventArgs.Empty);
                FlowLayoutPanel quick = new FlowLayoutPanel(); quick.SetBounds(12, 74, 330, 32);
                foreach (int p in new int[] { 25, 50, 75, 150, 200 })
                {
                    int v = p;
                    Button b = new Button(); b.Text = v + "%"; b.Width = 58; b.Click += delegate { n.Value = v; };
                    quick.Controls.Add(b);
                }
                Button ok = TextPrompt.DialogButton("確定", DialogResult.OK, 176, 114), cancel = TextPrompt.DialogButton("取消", DialogResult.Cancel, 256, 114);
                d.Controls.AddRange(new Control[] { l, n, result, quick, ok, cancel });
                d.AcceptButton = ok; d.CancelButton = cancel;
                d.ClientSize = new Size(344, 152);
                d.Shown += delegate { n.Select(0, n.Text.Length); n.Focus(); };
                return d.ShowDialog(owner) == DialogResult.OK ? (int)n.Value : 0;
            }
        }
    }
}
