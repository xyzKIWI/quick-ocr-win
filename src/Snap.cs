// 截圖功能：框選截圖、滾動長截圖（拼接核心在 Stitcher.cs，編輯視窗在 Editor.cs）
//
// 隱私原則同 QuickOCR：截圖只放剪貼簿（標記不進剪貼簿記錄、不上雲），不自動存檔；
// 除錯紀錄要 exe 旁邊有 debug.txt 才寫，而且只寫位移數字與狀態。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace QuickOCR
{
    class Snapper
    {
        readonly OcrService ocr;
        readonly Config config;
        ScrollSession session;
        bool selecting;

        public Snapper(OcrService ocr, Config config) { this.ocr = ocr; this.config = config; }

        public bool Busy { get { return selecting || session != null; } }

        public async void StartRegion(bool fromMenu)
        {
            if (Busy) return;
            selecting = true;
            try
            {
                if (fromMenu) await Task.Delay(250); // 等右鍵選單淡出，免得被截進去
                Rectangle vs = SystemInformation.VirtualScreen;
                Rectangle sel;
                using (Bitmap shot = ScreenGrab.Grab(vs))
                {
                    using (OverlayForm f = new OverlayForm(shot, vs, "拖曳框選要截圖的範圍　　Esc 或右鍵取消"))
                    {
                        f.ShowDialog();
                        sel = f.Selection;
                    }
                    if (sel.Width < 2 || sel.Height < 2) return;
                    Bitmap crop = shot.Clone(sel, PixelFormat.Format32bppArgb);
                    bool copied = ClipImage.Set(crop);
                    EditorForm.Open(crop, ocr, config, copied ? "已複製到剪貼簿" : "複製失敗：請按「複製」重試");
                }
            }
            catch (Exception ex) { Log.Error("Snap.StartRegion", ex); MessageBox.Show("截圖失敗：" + ex.Message, "QuickOCR"); }
            finally { selecting = false; }
        }

        public async void StartScroll(bool fromMenu)
        {
            if (Busy) return;
            selecting = true;
            Rectangle sel;
            Rectangle vs = SystemInformation.VirtualScreen;
            try
            {
                if (fromMenu) await Task.Delay(250);
                using (Bitmap shot = ScreenGrab.Grab(vs))
                using (OverlayForm f = new OverlayForm(shot, vs, "框選要長截圖的範圍（只框會捲動的內容最穩）　　Esc 取消"))
                {
                    f.ShowDialog();
                    sel = f.Selection;
                }
            }
            catch (Exception ex) { Log.Error("Snap.StartScroll", ex); return; }
            finally { selecting = false; }
            if (sel.Width < 40 || sel.Height < 80)
            {
                if (sel.Width > 0) MessageBox.Show("範圍太小了，長截圖至少要 40×80 像素。", "QuickOCR");
                return;
            }
            sel.Offset(vs.Location); // 換成螢幕座標
            ScrollSession started = new ScrollSession(sel, ocr, config);
            session = started;
            started.Finished += delegate
            {
                if (object.ReferenceEquals(session, started)) session = null;
            };
            try
            {
                started.Start();
            }
            catch (Exception ex)
            {
                started.Abort();
                Log.Error("ScrollSession.Start", ex);
                MessageBox.Show("長截圖啟動失敗：" + ex.Message, "QuickOCR");
            }
        }

        public void Cancel()
        {
            if (session != null) session.Abort();
        }
    }

    // 圖片放剪貼簿：同 QuickOCR 文字，標記「不要進剪貼簿記錄、不要同步到雲端」
    static class ClipImage
    {
        public static bool Set(Bitmap bmp)
        {
            try
            {
                DataObject data = new DataObject();
                data.SetData(DataFormats.Bitmap, true, bmp);
                byte[] zero = BitConverter.GetBytes(0);
                data.SetData("CanIncludeInClipboardHistory", false, new MemoryStream(zero));
                data.SetData("CanUploadToCloudClipboard", false, new MemoryStream(zero));
                Clipboard.SetDataObject(data, true, 10, 100);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("ClipImage.Set", ex);
                return false;
            }
        }
    }

    // ------------------------------------------------------------------
    // 截螢幕：GDI BitBlt（含 CAPTUREBLT，分層視窗也截得到）
    // ------------------------------------------------------------------
    static class ScreenGrab
    {
        public static Bitmap Grab(Rectangle r)
        {
            Bitmap bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    IntPtr dst = g.GetHdc();
                    IntPtr src = IntPtr.Zero;
                    try
                    {
                        src = SnapNative.GetDC(IntPtr.Zero);
                        if (src == IntPtr.Zero)
                            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                        if (!SnapNative.BitBlt(dst, 0, 0, r.Width, r.Height, src, r.X, r.Y, SnapNative.SRCCOPY | SnapNative.CAPTUREBLT))
                            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    }
                    finally
                    {
                        if (src != IntPtr.Zero) SnapNative.ReleaseDC(IntPtr.Zero, src);
                        g.ReleaseHdc(dst);
                    }
                }
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }

        public static Frame ToFrame(Bitmap bmp)
        {
            int[] px = new int[bmp.Width * bmp.Height];
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < bmp.Height; y++)
                    Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), px, y * bmp.Width, bmp.Width);
            }
            finally { bmp.UnlockBits(bd); }
            return new Frame(bmp.Width, bmp.Height, px);
        }

        public static Bitmap ToBitmap(Frame f)
        {
            Bitmap bmp = new Bitmap(f.W, f.H, PixelFormat.Format32bppArgb);
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, f.W, f.H), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < f.H; y++)
                    Marshal.Copy(f.Px, y * f.W, new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), f.W);
            }
            finally { bmp.UnlockBits(bd); }
            return bmp;
        }

        // 整張畫面的快速指紋（判斷「畫面還在動嗎」）
        public static ulong Fingerprint(Frame f)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < f.Px.Length; i += 3) h = (h ^ (uint)f.Px[i]) * 1099511628211UL;
            return h;
        }
    }

    // ------------------------------------------------------------------
    // 滾動長截圖：範圍外框＋控制面板＋定時截圖拼接
    //   手動模式：使用者自己捲，畫面停下來（或每 0.3 秒）就拿去拼
    //   自動模式：每次送一格滾輪，等畫面停穩再拼；連續幾次沒變化＝到底了
    // ------------------------------------------------------------------
    class ScrollSession
    {
        const int GrabMs = 50;            // 截圖間隔
        const int ForceMs = 300;          // 手動捲動時，畫面一直在動也至少這麼久拼一次
        const int SettleMaxMs = 1500;     // 自動捲動：等畫面停穩最多這麼久
        const int MinWheelMs = 120;       // 自動捲動：送滾輪後至少等這麼久才看畫面
        const int NoChangeWaitMs = 600;   // 自動捲動：畫面沒變要等這麼久才算「到底了」
        const int EndAfterNoChange = 3;   // 自動捲動：連續幾次沒變化就當作到底

        static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        readonly Rectangle area;          // 螢幕座標
        readonly OcrService ocr;
        readonly Config config;
        readonly ScrollStitcher stitcher = new ScrollStitcher();
        readonly List<Form> borders = new List<Form>();
        ControlPanel panel;
        HotkeySink keys;
        System.Windows.Forms.Timer timer;
        ulong lastGrabPrint;
        long lastProcessTick;
        bool auto;
        int autoNoChange;
        long autoWheelTick;
        int lostStreak;
        bool closed;
        public event EventHandler Finished;

        public ScrollSession(Rectangle area, OcrService ocr, Config config)
        {
            this.area = area;
            this.ocr = ocr;
            this.config = config;
            // 範圍很窄時，捲軸那一條佔比太大；寬度不到 200 就只略過 8 像素
            stitcher.IgnoreRight = area.Width >= 200 ? 24 : 8;
        }

        public void Start()
        {
            foreach (Rectangle r in BorderRects(area, 3)) { Form b = new BorderBar(r); b.Show(); borders.Add(b); }
            panel = new ControlPanel(area);
            panel.AutoClicked += delegate { ToggleAuto(); };
            panel.DoneClicked += delegate { Finish(true); };
            panel.CancelClicked += delegate { Finish(false); };
            panel.Show();
            keys = new HotkeySink();
            keys.Pressed += delegate(Keys k) { if (k == Keys.Escape) Finish(false); else if (k == Keys.Enter) Finish(true); };

            Grab(); // 第一張
            timer = new System.Windows.Forms.Timer();
            timer.Interval = GrabMs;
            timer.Tick += delegate { Tick(); };
            timer.Start();
        }

        public void Abort() { Finish(false); }

        static Rectangle[] BorderRects(Rectangle a, int t)
        {
            // 外框畫在範圍「外面」，不會被截進去
            return new Rectangle[] {
                new Rectangle(a.Left - t, a.Top - t, a.Width + 2 * t, t),
                new Rectangle(a.Left - t, a.Bottom, a.Width + 2 * t, t),
                new Rectangle(a.Left - t, a.Top, t, a.Height),
                new Rectangle(a.Right, a.Top, t, a.Height) };
        }

        Frame Grab()
        {
            Frame f;
            using (Bitmap b = ScreenGrab.Grab(area)) f = ScreenGrab.ToFrame(b);
            if (stitcher.FrameCount == 0)
            {
                Report(stitcher.Add(f));
                lastProcessTick = Clock.ElapsedMilliseconds;
            }
            return f;
        }

        void Tick()
        {
            if (closed) return;
            try
            {
                Frame f = Grab();
                ulong print = ScreenGrab.Fingerprint(f);
                bool settled = print == lastGrabPrint;
                lastGrabPrint = print;
                long now = Clock.ElapsedMilliseconds;

                if (auto)
                {
                    // 送滾輪後等畫面停穩（或等太久）才拼；剛送出時程式可能還沒重畫，至少等 MinWheelMs
                    long since = now - autoWheelTick;
                    if (since < MinWheelMs) return;
                    if (!settled && since < SettleMaxMs) return;
                    StitchResult r = stitcher.Add(f);
                    // 「沒變化」可能只是程式反應慢（平滑捲動動畫還沒開始），等夠久才算數
                    if (r.Status == StitchStatus.NoChange && since < NoChangeWaitMs) return;
                    Report(r);
                    if (r.Status == StitchStatus.NoChange) autoNoChange++; else autoNoChange = 0;
                    if (autoNoChange >= EndAfterNoChange) { Finish(true); return; }
                    if (r.Status == StitchStatus.Lost) { SetAuto(false); panel.SetStatus("自動捲動一次捲太多，接不上；請往回捲一點再繼續", true); return; }
                    if (stitcher.Full) { Finish(true); return; }
                    Wheel();
                    return;
                }

                if (!settled && now - lastProcessTick < ForceMs) return;
                if (settled && stitcher.FrameCount > 0 && now - lastProcessTick < GrabMs) return;
                lastProcessTick = now;
                StitchResult res = stitcher.Add(f);
                Report(res);
                if (stitcher.Full) Finish(true);
            }
            catch (Exception ex)
            {
                Log.Error("ScrollSession.Tick", ex);
                panel.SetStatus("發生錯誤：" + ex.Message, true);
            }
        }

        void Report(StitchResult r)
        {
            SnapLog.Debug("stitch " + (auto ? "auto " : "manual ") + r.Status + " dy=" + r.Dy + (r.Approximate ? " approx" : "") + (r.Ambiguous ? " ambiguous" : "")
                + " score=" + r.Score.ToString("0.000") + " frames=" + stitcher.FrameCount + " h=" + stitcher.TotalHeight + " head=" + stitcher.Header + " foot=" + stitcher.Footer);
            if (panel == null) return;
            switch (r.Status)
            {
                case StitchStatus.First:
                    panel.SetStatus(auto ? "自動捲動中…" : "請慢慢往下捲（滑鼠移到框內捲動），或按「自動捲動」", false);
                    break;
                case StitchStatus.Appended:
                    lostStreak = 0;
                    panel.SetStatus((auto ? "自動捲動中… " : "") + "已拼 " + stitcher.FrameCount + " 張，高 " + stitcher.TotalHeight + " px"
                        + (r.Ambiguous ? "（重複內容，請放慢）" : ""), false);
                    panel.SetPreview(stitcher);
                    break;
                case StitchStatus.Lost:
                    lostStreak++;
                    if (lostStreak >= 2) panel.SetStatus("捲太快了，接不上 → 請往回捲一點", true);
                    break;
                case StitchStatus.Backward:
                    panel.SetStatus("往上捲的部分不會加入；請繼續往下捲", true);
                    break;
            }
        }

        void ToggleAuto() { SetAuto(!auto); if (auto) Wheel(); }

        void SetAuto(bool on)
        {
            auto = on;
            autoNoChange = 0;
            panel.SetAutoText(on ? "停止自動" : "自動捲動");
            if (on)
            {
                // 滾輪事件會送到游標底下的視窗，所以先把游標移到框的中間
                SnapNative.SetCursorPos(area.Left + area.Width / 2, area.Top + area.Height / 2);
                stitcher.PredictDy = 0;
            }
        }

        void Wheel()
        {
            SnapNative.WheelDown();
            autoWheelTick = Clock.ElapsedMilliseconds;
            lastGrabPrint = 0; // 強制等到「送滾輪之後」的兩張相同畫面
        }

        void Finish(bool keep)
        {
            if (closed) return;
            closed = true;
            try
            {
                if (timer != null) { timer.Stop(); timer.Dispose(); }
                if (keys != null) keys.Dispose();
                foreach (Form b in borders) b.Close();
                if (panel != null) panel.Close();
                if (keep && stitcher.FrameCount > 0)
                {
                    Bitmap bmp = ScreenGrab.ToBitmap(stitcher.Result());
                    bool copied = ClipImage.Set(bmp);
                    EditorForm.Open(bmp, ocr, config,
                        copied ? "長截圖已複製到剪貼簿（共 " + stitcher.FrameCount + " 張）"
                               : "複製失敗：請按「複製」重試（共 " + stitcher.FrameCount + " 張）");
                }
            }
            catch (Exception ex)
            {
                Log.Error("ScrollSession.Finish", ex);
                MessageBox.Show("長截圖結束失敗：" + ex.Message, "QuickOCR");
            }
            finally
            {
                if (Finished != null) Finished(this, EventArgs.Empty);
            }
        }
    }

    // 不搶焦點、滑鼠穿透的細條（範圍外框）
    class BorderBar : Form
    {
        public BorderBar(Rectangle r)
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(0, 150, 255);
            Bounds = r;
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= SnapNative.WS_EX_TOOLWINDOW | SnapNative.WS_EX_NOACTIVATE | SnapNative.WS_EX_TOPMOST | SnapNative.WS_EX_TRANSPARENT | SnapNative.WS_EX_LAYERED;
                return cp;
            }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SnapNative.SetLayeredWindowAttributes(Handle, 0, 255, SnapNative.LWA_ALPHA);
            SnapNative.ExcludeFromCapture(Handle);
        }
    }

    // 長截圖控制面板：即時預覽＋狀態＋按鈕；放在範圍旁邊，不搶焦點（使用者的捲動照樣送到原本的視窗）
    class ControlPanel : Form
    {
        readonly PictureBox preview;
        readonly Label status;
        readonly Button autoBtn;
        public event EventHandler AutoClicked, DoneClicked, CancelClicked;

        public ControlPanel(Rectangle area)
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(40, 40, 40);
            Font = new Font("Microsoft JhengHei UI", 12f, GraphicsUnit.Pixel);
            Size = new Size(240, 420);
            Text = "QuickOCR 長截圖"; // 無邊框不會顯示；給自動測試找視窗用

            preview = new PictureBox();
            preview.SetBounds(10, 10, 220, 260);
            preview.BackColor = Color.FromArgb(25, 25, 25);
            preview.SizeMode = PictureBoxSizeMode.Zoom;
            Controls.Add(preview);

            status = new Label();
            status.SetBounds(10, 276, 220, 58);
            status.ForeColor = Color.White;
            Controls.Add(status);

            autoBtn = MakeButton("自動捲動", 10, 340, 220);
            autoBtn.Click += delegate { if (AutoClicked != null) AutoClicked(this, EventArgs.Empty); };
            Button done = MakeButton("完成 (Enter)", 10, 378, 106);
            done.Click += delegate { if (DoneClicked != null) DoneClicked(this, EventArgs.Empty); };
            Button cancel = MakeButton("取消 (Esc)", 124, 378, 106);
            cancel.Click += delegate { if (CancelClicked != null) CancelClicked(this, EventArgs.Empty); };

            // 位置：範圍右邊放得下就放右邊，否則左邊，再不行放範圍內右上角（反正不會被截進去）
            Rectangle scr = Screen.FromRectangle(area).WorkingArea;
            int x = area.Right + 12;
            if (x + Width > scr.Right) x = area.Left - 12 - Width;
            if (x < scr.Left) x = area.Right - Width - 8;
            int y = Math.Max(scr.Top, Math.Min(area.Top, scr.Bottom - Height));
            Location = new Point(x, y);
        }

        Button MakeButton(string text, int x, int y, int w)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, 32);
            b.FlatStyle = FlatStyle.Flat;
            b.ForeColor = Color.White;
            b.BackColor = Color.FromArgb(70, 70, 70);
            b.TabStop = false;
            Controls.Add(b);
            return b;
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= SnapNative.WS_EX_TOOLWINDOW | SnapNative.WS_EX_NOACTIVATE | SnapNative.WS_EX_TOPMOST;
                return cp;
            }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SnapNative.ExcludeFromCapture(Handle);
        }
        protected override void WndProc(ref Message m)
        {
            // 點按鈕時也不要搶走焦點（不然使用者要再點一次原本的視窗才能捲）
            if (m.Msg == SnapNative.WM_MOUSEACTIVATE) { m.Result = (IntPtr)SnapNative.MA_NOACTIVATE; return; }
            base.WndProc(ref m);
        }

        public void SetStatus(string text, bool warn)
        {
            status.Text = text;
            status.ForeColor = warn ? Color.FromArgb(255, 190, 90) : Color.White;
        }

        public void SetAutoText(string text) { autoBtn.Text = text; }

        // 預覽只畫最後一張畫面（避免每次 append 都重組整張長圖）
        public void SetPreview(ScrollStitcher st)
        {
            Frame full = st.LastFrame;
            if (full == null) return;
            Image old = preview.Image;
            preview.Image = ScreenGrab.ToBitmap(full);
            if (old != null) old.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && preview.Image != null) preview.Image.Dispose();
            base.Dispose(disposing);
        }
    }

    // 長截圖進行中的 Esc／Enter（面板不搶焦點，所以用全域快捷鍵，結束就放掉）
    class HotkeySink : NativeWindow, IDisposable
    {
        public delegate void KeyHandler(Keys k);
        public event KeyHandler Pressed;

        public HotkeySink()
        {
            CreateHandle(new CreateParams());
            if (!Native.RegisterHotKey(Handle, 1, Native.MOD_NOREPEAT, (uint)Keys.Escape))
            {
                int error = Marshal.GetLastWin32Error();
                DestroyHandle();
                throw new System.ComponentModel.Win32Exception(error);
            }
            if (!Native.RegisterHotKey(Handle, 2, Native.MOD_NOREPEAT, (uint)Keys.Enter))
            {
                int error = Marshal.GetLastWin32Error();
                Native.UnregisterHotKey(Handle, 1);
                DestroyHandle();
                throw new System.ComponentModel.Win32Exception(error);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && Pressed != null)
            {
                int id = m.WParam.ToInt32();
                Pressed(id == 1 ? Keys.Escape : Keys.Enter);
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle == IntPtr.Zero) return;
            Native.UnregisterHotKey(Handle, 1);
            Native.UnregisterHotKey(Handle, 2);
            DestroyHandle();
        }
    }

    // 除錯紀錄：exe 旁邊有 debug.txt 才寫；只寫數字與狀態，不寫畫面內容
    static class SnapLog
    {
        static readonly bool on = File.Exists(Path.Combine(Application.StartupPath, "debug.txt"));
        public static void Debug(string msg)
        {
            if (!on) return;
            try { File.AppendAllText(Path.Combine(Application.StartupPath, "snap_debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + "\r\n"); }
            catch { }
        }
    }

    static class SnapNative
    {
        public const int SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;
        public const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000;
        public const int WM_MOUSEACTIVATE = 0x21, MA_NOACTIVATE = 3;
        public const uint LWA_ALPHA = 2;
        const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
        const uint INPUT_MOUSE = 0, MOUSEEVENTF_WHEEL = 0x0800;

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);
        [DllImport("gdi32.dll", SetLastError = true)] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT { public int dx, dy; public int mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint type; public MOUSEINPUT mi; } // 只用到滑鼠；MOUSEINPUT 是 union 裡最大的，大小正確

        public static void WheelDown()
        {
            INPUT[] input = new INPUT[1];
            input[0].type = INPUT_MOUSE;
            input[0].mi.mouseData = -120; // 往下一格
            input[0].mi.dwFlags = MOUSEEVENTF_WHEEL;
            SendInput(1, input, Marshal.SizeOf(typeof(INPUT)));
        }

        // Win10 2004 以後：這個視窗不會出現在任何截圖裡（舊版 Windows 失敗就算了，外框本來就在範圍外）
        public static void ExcludeFromCapture(IntPtr hwnd)
        {
            try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
        }
    }
}
