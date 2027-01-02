// QuickOCR — 框選螢幕上的文字，直接變成可貼上的文字（Windows 版）
//
// 設計原則：
//   1. 完全離線：只用 Windows 內建的文字辨識（Windows.Media.Ocr），程式裡沒有任何網路功能。
//   2. 免安裝：.NET Framework 4.x 內建的 csc.exe 就能編譯（只用 C# 5 語法）。
//   3. 不記錄辨識內容：log 只寫錯誤訊息，不寫任何辨識出來的文字（病人資料不落地）。
//
// 快捷鍵（右下角圖示 →「設定快捷鍵」可直接改）：
//   Alt+Shift+1  框選 → 保留換行
//   Alt+Shift+2  框選 → 合成一行
//   Alt+Shift+3  累加模式開／關（連續框好幾塊，文字接在一起）
//   Alt+Shift+4  清空累加內容
//   Alt+Shift+5  框選截圖（圖片複製到剪貼簿＋編輯視窗：大小、裁切、馬賽克、標註、文字辨識）
//   Alt+Shift+6  滾動長截圖（框好範圍後慢慢往下捲，或按「自動捲動」）

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace QuickOCR
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool created;
            using (Mutex mutex = new Mutex(true, "Kiwi.QuickOCR.SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("QuickOCR 已經在執行中（看右下角工作列的圖示）。", "QuickOCR");
                    return;
                }
                Native.EnableDpiAwareness();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log.Error("ThreadException", e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Log.Error("UnhandledException", e.ExceptionObject as Exception); };
                Application.Run(new MainForm());
                GC.KeepAlive(mutex);
            }
        }
    }

    // ------------------------------------------------------------------
    // 主控：隱藏視窗（接快捷鍵）＋工作列圖示
    // ------------------------------------------------------------------
    class MainForm : Form
    {
        const int WM_HOTKEY = 0x0312;
        const int HK_KEEP = 1, HK_ONELINE = 2, HK_ADDITIVE = 3, HK_CLEAR = 4, HK_SNAP = 5, HK_SCROLL = 6; // 對應 config.Hotkeys[0..5]

        NotifyIcon tray;
        ToolStripMenuItem additiveItem, keepItem, oneLineItem, clearItem, snapItem, scrollItem;
        Toast toast;
        OcrService ocr;
        Snapper snap;
        Config config;
        bool busy;
        bool additive;
        IntPtr lastExternalWindow = IntPtr.Zero; // 最近一個「不是本程式」的前景視窗（通常是病歷）
        System.Windows.Forms.Timer focusWatch;
        string accum = "";
        int accumCount;
        bool rapidWarned;
        bool editingHotkeys;

        public MainForm()
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            Opacity = 0;

            config = Config.Load();
            TextFix.Enabled = config.AutoFix;
            toast = new Toast();
            ocr = new OcrService();
            ocr.StartRapidLoad(config.Engine, config.RapidThreads);
            snap = new Snapper(ocr, config);
            BuildTray();
            IntPtr h = Handle; // 先建立視窗 handle，才能註冊快捷鍵
            RegisterHotkeys();

            // 從右鍵選單觸發時，前景會是本程式自己；所以平常就記住最後一個外部視窗，框完把焦點還給它
            focusWatch = new System.Windows.Forms.Timer();
            focusWatch.Interval = 300;
            focusWatch.Tick += delegate { RememberExternalWindow(); };
            focusWatch.Start();

            string startMsg = config.Hotkeys[0] + " 框選（保留換行）\n" + config.Hotkeys[1] + " 框選（合成一行）"
                + "\n" + config.Hotkeys[4] + " 截圖　" + config.Hotkeys[5] + " 長截圖";
            startMsg += ocr.RapidExpected ? "\n辨識引擎：高精度（RapidOCR）" : "\n辨識引擎：Windows 內建";
            if (!ocr.HasChinese)
                startMsg += "\n⚠ 找不到中文辨識語言，目前只能辨識英文";
            if (!ocr.HasAny)
                startMsg = "⚠ 這台電腦沒有可用的辨識語言，請點圖示選「辨識語言檢查」";
            if (config.HotkeysMigrated)
                startMsg = "快捷鍵已改成新的 Alt+Shift+1～4（要換可點圖示 →「設定快捷鍵…」）\n" + startMsg;
            if (config.SnapKeysAdded)
                startMsg = "新功能：" + config.Hotkeys[4] + " 截圖、" + config.Hotkeys[5] + " 滾動長截圖\n" + startMsg;
            toast.Flash("QuickOCR 已啟動", startMsg, config.HotkeysMigrated || config.SnapKeysAdded ? 7000 : 4000);
        }

        protected override void SetVisibleCore(bool value)
        {
            // 主視窗永遠不顯示
            if (!IsHandleCreated) CreateHandle();
            base.SetVisibleCore(false);
        }

        void BuildTray()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            keepItem = new ToolStripMenuItem("", null, delegate { StartCaptureFromMenu(true); });
            menu.Items.Add(keepItem);
            oneLineItem = new ToolStripMenuItem("", null, delegate { StartCaptureFromMenu(false); });
            menu.Items.Add(oneLineItem);
            menu.Items.Add(new ToolStripSeparator());
            additiveItem = new ToolStripMenuItem("", null, delegate { ToggleAdditive(); });
            menu.Items.Add(additiveItem);
            clearItem = new ToolStripMenuItem("", null, delegate { ClearAccum(true); });
            menu.Items.Add(clearItem);
            menu.Items.Add(new ToolStripSeparator());
            snapItem = new ToolStripMenuItem("", null, delegate { StartSnapFromMenu(false); });
            menu.Items.Add(snapItem);
            scrollItem = new ToolStripMenuItem("", null, delegate { StartSnapFromMenu(true); });
            menu.Items.Add(scrollItem);
            UpdateMenuText();
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("設定快捷鍵…", null, delegate { EditHotkeys(); }));
            menu.Items.Add(new ToolStripMenuItem("辨識語言檢查", null, delegate { ShowLanguageInfo(); }));
            menu.Items.Add(new ToolStripMenuItem("開啟設定檔（進階設定，改完要重開程式）", null, delegate { OpenConfig(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(new ToolStripMenuItem("結束 QuickOCR", null, delegate { ExitApp(); }));

            tray = new NotifyIcon();
            tray.Icon = MakeIcon();
            tray.Text = "QuickOCR 框選複製文字";
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate { StartCaptureFromMenu(true); };
        }

        void UpdateMenuText()
        {
            keepItem.Text = "框選擷取（保留換行）    " + config.Hotkeys[0];
            oneLineItem.Text = "框選擷取（合成一行）    " + config.Hotkeys[1];
            additiveItem.Text = "累加模式（連續框選接在一起）    " + config.Hotkeys[2];
            clearItem.Text = "清空累加內容    " + config.Hotkeys[3];
            snapItem.Text = "框選截圖    " + config.Hotkeys[4];
            scrollItem.Text = "滾動長截圖    " + config.Hotkeys[5];
        }

        void RegisterHotkeys()
        {
            List<string> failed = RegisterAll(config.Hotkeys);
            if (failed.Count > 0)
            {
                MessageBox.Show("下列快捷鍵無法使用（格式不對，或被其他程式佔用）：\n\n" + string.Join("\n", failed.ToArray())
                    + "\n\n請點右下角圖示 →「設定快捷鍵…」換一組。\n（右鍵選單裡的功能照樣能用）",
                    "QuickOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // 註冊全部快捷鍵，回傳失敗的清單（失敗的那幾個就不註冊，其他照樣能用）
        List<string> RegisterAll(string[] combos)
        {
            List<string> failed = new List<string>();
            for (int i = 0; i < combos.Length; i++) TryRegister(i + 1, combos[i], failed);
            return failed;
        }

        void UnregisterAll()
        {
            for (int i = 0; i < Config.HotkeyNames.Length; i++) Native.UnregisterHotKey(Handle, i + 1);
        }

        void EditHotkeys()
        {
            if (editingHotkeys) return;
            editingHotkeys = true;
            try { EditHotkeysCore(); }
            finally { editingHotkeys = false; }
        }

        void EditHotkeysCore()
        {
            // 對話框開著時先放掉快捷鍵，否則按下現有的組合會直接觸發框選，錄不到
            UnregisterAll();
            string[] saved = null;
            using (HotkeyDialog dlg = new HotkeyDialog(config.Hotkeys, delegate (string[] combos)
            {
                List<string> failed = RegisterAll(combos);
                UnregisterAll();
                if (failed.Count == 0) return null;
                return "下列組合無法使用（被其他程式佔用）：\n\n" + string.Join("\n", failed.ToArray()) + "\n\n請換一組。";
            }))
            {
                if (dlg.ShowDialog() == DialogResult.OK) saved = dlg.Result;
            }
            if (saved != null)
            {
                config.Hotkeys = saved;
                if (!Config.SaveHotkeys(saved))
                    MessageBox.Show("快捷鍵已經生效，但寫不進設定檔（" + Config.FilePath + "），下次開程式會變回原本的。", "QuickOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                UpdateMenuText();
            }
            List<string> f = RegisterAll(config.Hotkeys);
            if (f.Count > 0)
                toast.Flash("有快捷鍵無法使用", string.Join("、", f.ToArray()), 4000);
            else if (saved != null)
                toast.Flash("快捷鍵已更新", config.Hotkeys[0] + " 框選（保留換行）\n" + config.Hotkeys[1] + " 框選（合成一行）", 3000);
        }

        void TryRegister(int id, string combo, List<string> failed)
        {
            uint mods, vk;
            if (!Hotkey.TryParse(combo, out mods, out vk))
            {
                failed.Add(combo + "（看不懂這個寫法）");
                return;
            }
            if (!Native.RegisterHotKey(Handle, id, mods | Native.MOD_NOREPEAT, vk))
                failed.Add(combo + "（被其他程式佔用）");
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == HK_KEEP) StartCapture(true, false);
                else if (id == HK_ONELINE) StartCapture(false, false);
                else if (id == HK_ADDITIVE) ToggleAdditive();
                else if (id == HK_CLEAR) ClearAccum(true);
                else if (id == HK_SNAP && !busy) snap.StartRegion(false);
                else if (id == HK_SCROLL && !busy) snap.StartScroll(false);
                return;
            }
            base.WndProc(ref m);
        }

        void StartCaptureFromMenu(bool keepBreaks)
        {
            StartCapture(keepBreaks, true);
        }

        void StartSnapFromMenu(bool scroll)
        {
            if (busy) return;
            if (scroll) snap.StartScroll(true); else snap.StartRegion(true);
        }

        static bool IsOwnWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return true;
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            return pid == (uint)Process.GetCurrentProcess().Id;
        }

        void RememberExternalWindow()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (!IsOwnWindow(fg)) lastExternalWindow = fg;
        }

        async void StartCapture(bool keepBreaks, bool fromMenu)
        {
            if (busy || snap.Busy) return;
            busy = true;
            Bitmap shot = null;
            Bitmap crop = null;
            try
            {
                IntPtr prevWindow = Native.GetForegroundWindow();
                if (IsOwnWindow(prevWindow)) prevWindow = lastExternalWindow;
                bool toastWasVisible = toast.Visible;
                toast.HideNow();
                if (fromMenu) await Task.Delay(200);         // 等右鍵選單淡出，免得被截進去
                else if (toastWasVisible) await Task.Delay(120); // 等提示框真的從畫面消失

                Rectangle vs = SystemInformation.VirtualScreen;
                shot = new Bitmap(vs.Width, vs.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(shot))
                {
                    g.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
                }

                Rectangle sel;
                using (OverlayForm ov = new OverlayForm(shot, vs))
                {
                    ov.ShowDialog();
                    sel = ov.Selection;
                }
                if (prevWindow != IntPtr.Zero) Native.SetForegroundWindow(prevWindow);

                if (sel.Width < 4 || sel.Height < 4) return; // 取消或框太小

                crop = shot.Clone(sel, shot.PixelFormat);
                shot.Dispose();
                shot = null;

                if (!ocr.HasAny)
                {
                    toast.Flash("無法辨識", "這台電腦沒有可用的辨識語言（點圖示 →「辨識語言檢查」）", 4000);
                    return;
                }

                string text = await ocr.RecognizeAsync(crop, keepBreaks, config.Scale);
                if (string.IsNullOrEmpty(text) || text.Trim().Length == 0)
                {
                    toast.Flash("沒有辨識到文字", "可以框大一點，或把畫面放大再試", 2500);
                    return;
                }

                string toCopy;
                string title;
                if (additive)
                {
                    if (accum.Length == 0) accum = text;
                    else if (keepBreaks) accum = accum + "\r\n" + text;
                    else accum = TextJoin.JoinLines(new List<string>(new string[] { accum, text }), false);
                    accumCount++;
                    toCopy = accum;
                    title = "已累加第 " + accumCount + " 段（貼上會是全部）";
                }
                else
                {
                    toCopy = text;
                    title = keepBreaks ? "已複製（保留換行）" : "已複製（合成一行）";
                }

                string body = Preview(text);
                if (ocr.LastEngine == "Windows" && ocr.RapidFailed && !rapidWarned)
                {
                    body += "\n⚠ 高精度引擎沒有載入成功，這次用 Windows 內建引擎（點圖示 →「辨識語言檢查」看原因）";
                    rapidWarned = true;
                }
                if (ocr.LastFixes.Count > 0)
                    body += "\n已自動校正：" + string.Join("、", ocr.LastFixes.ToArray());
                if (SetClipboard(toCopy))
                    toast.Flash(title, body, ocr.LastFixes.Count > 0 ? 3500 : 2200);
                else
                    toast.Flash("複製失敗", "剪貼簿被其他程式鎖住，請再試一次", 3000);
            }
            catch (Exception ex)
            {
                Log.Error("StartCapture", ex);
                toast.Flash("辨識失敗", ex.Message, 4000);
            }
            finally
            {
                if (shot != null) shot.Dispose();
                if (crop != null) crop.Dispose();
                busy = false;
            }
        }

        public static bool SetClipboard(string text)
        {
            try
            {
                // 標記「不要進剪貼簿記錄、不要同步到雲端」（Windows 官方剪貼簿格式），避免病人資料被 Win+V 記錄或上傳
                DataObject data = new DataObject();
                data.SetData(DataFormats.UnicodeText, true, text);
                byte[] zero = BitConverter.GetBytes(0);
                data.SetData("CanIncludeInClipboardHistory", false, new MemoryStream(zero));
                data.SetData("CanUploadToCloudClipboard", false, new MemoryStream(zero));
                Clipboard.SetDataObject(data, true, 10, 100); // 被鎖住時最多重試 10 次
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("SetClipboard", ex);
                return false;
            }
        }

        static string Preview(string text)
        {
            string p = text.Replace("\r\n", " ⏎ ").Replace("\n", " ⏎ ");
            if (p.Length > 90) p = p.Substring(0, 90) + "…";
            return p;
        }

        void ToggleAdditive()
        {
            additive = !additive;
            additiveItem.Checked = additive;
            if (additive)
            {
                ClearAccum(false);
                toast.Flash("累加模式：開", "接下來框的文字會接在一起，貼上一次全部貼出", 2500);
            }
            else
            {
                ClearAccum(false);
                toast.Flash("累加模式：關", "已清空累加內容", 2000);
            }
        }

        void ClearAccum(bool notify)
        {
            accum = "";
            accumCount = 0;
            if (notify) toast.Flash("已清空累加內容", additive ? "累加模式仍開著" : "", 1800);
        }

        void ShowLanguageInfo()
        {
            MessageBox.Show(ocr.Describe(), "QuickOCR 辨識語言", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void OpenConfig()
        {
            try { Process.Start("notepad.exe", "\"" + Config.FilePath + "\""); }
            catch (Exception ex) { Log.Error("OpenConfig", ex); MessageBox.Show("打不開設定檔：" + Config.FilePath); }
        }

        void ExitApp()
        {
            tray.Visible = false;
            UnregisterAll();
            snap.Cancel();
            accum = "";
            Application.Exit();
        }

        static Icon MakeIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    using (Brush bg = new SolidBrush(Color.FromArgb(0, 120, 212)))
                        g.FillRectangle(bg, 1, 1, 30, 30);
                    using (Pen dash = new Pen(Color.White, 2f))
                    {
                        dash.DashStyle = DashStyle.Dash;
                        g.DrawRectangle(dash, 4, 4, 23, 23);
                    }
                    using (Font f = new Font("Arial", 13f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (Brush fg = new SolidBrush(Color.White))
                    {
                        StringFormat sf = new StringFormat();
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawString("Aa", f, fg, new RectangleF(0, 0, 32, 32), sf);
                    }
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    // ------------------------------------------------------------------
    // 全螢幕框選層：先截好整個畫面，變暗，拖曳的地方恢復亮度
    // ------------------------------------------------------------------
    class OverlayForm : Form
    {
        readonly Bitmap shot;
        readonly Bitmap dim;
        readonly Rectangle virtualScreen;
        bool dragging;
        Point start;
        Rectangle current = Rectangle.Empty;
        public Rectangle Selection = Rectangle.Empty;

        public OverlayForm(Bitmap shot, Rectangle virtualScreen) : this(shot, virtualScreen, "拖曳框選要複製的文字　　Esc 或右鍵取消") { }

        public OverlayForm(Bitmap shot, Rectangle virtualScreen, string hint)
        {
            this.shot = shot;
            this.virtualScreen = virtualScreen;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
            Bounds = virtualScreen;

            dim = new Bitmap(shot.Width, shot.Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(dim))
            {
                g.DrawImageUnscaled(shot, 0, 0);
                using (Brush b = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                    g.FillRectangle(b, 0, 0, shot.Width, shot.Height);
                using (Font f = new Font("Microsoft JhengHei UI", 15f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (Brush tb = new SolidBrush(Color.White))
                {
                    // 在滑鼠所在螢幕的上方中央放提示
                    Rectangle scr = Screen.FromPoint(Cursor.Position).Bounds;
                    SizeF sz = g.MeasureString(hint, f);
                    float x = scr.Left - virtualScreen.Left + (scr.Width - sz.Width) / 2f;
                    float y = scr.Top - virtualScreen.Top + 24;
                    using (Brush pill = new SolidBrush(Color.FromArgb(200, 30, 30, 30)))
                        g.FillRectangle(pill, x - 14, y - 8, sz.Width + 28, sz.Height + 16);
                    g.DrawString(hint, f, tb, x, y);
                }
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Bounds = virtualScreen; // 某些多螢幕設定下，顯示後要再設一次位置
            Activate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImage(dim, e.ClipRectangle, e.ClipRectangle, GraphicsUnit.Pixel);
            if (current.Width > 0 && current.Height > 0)
            {
                g.DrawImage(shot, current, current, GraphicsUnit.Pixel);
                using (Pen p = new Pen(Color.FromArgb(0, 150, 255), 2f))
                    g.DrawRectangle(p, current.X, current.Y, current.Width - 1, current.Height - 1);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right) { Cancel(); return; }
            if (e.Button != MouseButtons.Left) return;
            dragging = true;
            start = e.Location;
            current = new Rectangle(start, Size.Empty);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!dragging) return;
            Rectangle old = current;
            current = Normalize(start, e.Location);
            Rectangle dirty = Rectangle.Union(old, current);
            dirty.Inflate(4, 4);
            Invalidate(dirty);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (!dragging || e.Button != MouseButtons.Left) return;
            dragging = false;
            Rectangle r = Normalize(start, e.Location);
            r.Intersect(new Rectangle(0, 0, shot.Width, shot.Height));
            Selection = r;
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Cancel();
            base.OnKeyDown(e);
        }

        void Cancel()
        {
            Selection = Rectangle.Empty;
            Close();
        }

        static Rectangle Normalize(Point a, Point b)
        {
            int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
            return new Rectangle(x, y, Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) dim.Dispose();
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------
    // 文字辨識：Windows 內建 OCR。中文、英文兩個引擎都跑，
    // 沒有中文字的行改用英文引擎的結果（英文引擎認藥名、數字比較準）。
    // ------------------------------------------------------------------
    class WordInfo
    {
        public string Text;
        public RectangleF Box;
    }

    class LineInfo
    {
        public string Text;
        public RectangleF Box;
        public List<WordInfo> Words = new List<WordInfo>();
    }

    class OcrService
    {
        OcrEngine zh;
        OcrEngine en;
        string zhTag = "", enTag = "";
        List<string> available = new List<string>();

        // 高精度引擎（RapidOCR，放在 exe 旁邊的 ocr_model 資料夾）；沒有或載入失敗就用 Windows 內建引擎
        RapidEngine rapid;
        Task rapidLoad;
        string rapidStatus = "";
        public bool RapidExpected;   // 設定要用、資料夾也在
        public string LastEngine = "";

        public static string RapidDir { get { return Path.Combine(Application.StartupPath, "ocr_model"); } }

        public bool HasChinese { get { return zh != null || RapidExpected; } }
        public bool HasAny { get { return zh != null || en != null || (RapidExpected && !RapidFailed); } }

        // 在背景載入模型（約 1 秒），不擋住程式啟動
        public void StartRapidLoad(string mode, int threads)
        {
            if (threads <= 0) threads = AutoThreads();
            if (mode == "windows") { rapidStatus = "設定檔指定只用 Windows 內建引擎（engine=windows）"; return; }
            if (!File.Exists(Path.Combine(RapidDir, "onnxruntime.dll"))) { rapidStatus = "沒有 ocr_model 資料夾"; return; }
            RapidExpected = true;
            rapidStatus = "載入中";
            rapidLoad = Task.Run(new Action(delegate
            {
                try
                {
                    rapid = RapidEngine.Load(RapidDir, threads);
                    rapidStatus = rapid.Info;
                }
                catch (Exception ex)
                {
                    rapidStatus = "載入失敗：" + ex.Message;
                    Log.Error("RapidEngine.Load", ex);
                }
            }));
        }

        // 自動執行緒數：邏輯處理器 8 個以上通常有超執行緒，取一半（≈實體核心數）；最多 8
        // （4090 實測：8 比 4 快約 25%；全開 32 個反而慢 3–4 倍）
        public static int AutoThreads()
        {
            int n = Environment.ProcessorCount;
            return n >= 8 ? Math.Min(8, n / 2) : Math.Max(1, n);
        }

        public void WaitRapidLoaded()
        {
            if (rapidLoad != null) rapidLoad.Wait();
        }

        public bool RapidFailed { get { return RapidExpected && rapidLoad != null && rapidLoad.IsCompleted && rapid == null; } }

        public OcrService()
        {
            try
            {
                foreach (Language lang in OcrEngine.AvailableRecognizerLanguages)
                    available.Add(lang.LanguageTag);

                zh = Pick(new string[] { "zh-hant", "zh-tw", "zh-hk", "zh-mo" }, out zhTag);
                if (zh == null) zh = Pick(new string[] { "zh" }, out zhTag); // 退而求其次：簡體
                en = Pick(new string[] { "en" }, out enTag);
                if (zh == null && en == null)
                {
                    OcrEngine any = OcrEngine.TryCreateFromUserProfileLanguages();
                    if (any != null) { en = any; enTag = any.RecognizerLanguage.LanguageTag; }
                }
            }
            catch (Exception ex)
            {
                Log.Error("OcrService init", ex);
            }
        }

        OcrEngine Pick(string[] prefixes, out string tag)
        {
            tag = "";
            foreach (Language lang in OcrEngine.AvailableRecognizerLanguages)
            {
                string t = lang.LanguageTag.ToLowerInvariant();
                foreach (string p in prefixes)
                {
                    if (t == p || t.StartsWith(p + "-"))
                    {
                        OcrEngine e = OcrEngine.TryCreateFromLanguage(lang);
                        if (e != null) { tag = lang.LanguageTag; return e; }
                    }
                }
            }
            return null;
        }

        public string Describe()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("這台電腦可用的辨識語言：");
            if (available.Count == 0) sb.AppendLine("　（沒有）");
            foreach (string t in available) sb.AppendLine("　• " + t);
            sb.AppendLine();
            sb.AppendLine("高精度引擎（RapidOCR）：");
            sb.AppendLine("　" + (rapidStatus.Length > 0 ? rapidStatus : "未使用"));
            sb.AppendLine();
            sb.AppendLine("Windows 內建引擎（高精度引擎不能用時的備援）：");
            sb.AppendLine("　中文：" + (zh != null ? zhTag : "沒有"));
            sb.AppendLine("　英文：" + (en != null ? enTag : "沒有"));
            if (zh == null && !RapidExpected)
            {
                sb.AppendLine();
                sb.AppendLine("沒有中文引擎：要在「設定 → 時間與語言 → 語言」裝「中文（繁體，台灣）」語言套件，");
                sb.AppendLine("並勾選其中的「光學字元辨識」。醫院電腦若沒權限，需請資訊室協助。");
            }
            return sb.ToString();
        }

        // 最近一次辨識自動校正了哪些字（給提示框顯示；不寫進 log）
        public List<string> LastFixes = new List<string>();

        public async Task<string> RecognizeAsync(Bitmap bmp, bool keepBreaks, int scale)
        {
            if (rapidLoad != null && !rapidLoad.IsCompleted) await rapidLoad; // 剛開程式就框：等模型載完

            // 很高的圖（長截圖）整張丟會被縮小、小字糊掉：在空白列切成一段段分別辨識
            List<string> lines = new List<string>();
            List<Rectangle> parts = TallParts(bmp);
            foreach (Rectangle part in parts)
            {
                if (parts.Count == 1) { lines.AddRange(await RecognizeLinesAsync(bmp, scale)); break; }
                using (Bitmap piece = bmp.Clone(part, PixelFormat.Format32bppArgb))
                    lines.AddRange(await RecognizeLinesAsync(piece, scale));
            }

            LastFixes = new List<string>();
            for (int i = 0; i < lines.Count; i++) lines[i] = TextFix.Apply(lines[i], TextFix.Enabled ? LastFixes : null);
            return TextJoin.JoinLines(lines, keepBreaks);
        }

        async Task<List<string>> RecognizeLinesAsync(Bitmap bmp, int scale)
        {
            List<string> lines = null;
            if (rapid != null)
            {
                RapidEngine engine = rapid;
                Task<List<string>> job = Task.Run(() => engine.Recognize(BgrImage.FromBitmap(bmp))); // 在背景執行緒跑，畫面不卡
                try
                {
                    lines = await job;
                    LastEngine = "RapidOCR";
                    if (lines.Count == 0) lines = null; // 什麼都沒認到（例如低對比畫面）：再用 Windows 內建引擎試一次
                }
                catch (Exception ex)
                {
                    Log.Error("RapidEngine.Recognize", ex); // 出錯就退回 Windows 內建引擎
                    lines = null;
                }
            }
            if (lines == null)
            {
                if (zh == null && en == null) return new List<string>();
                lines = await RecognizeWindowsAsync(bmp, scale);
                LastEngine = "Windows";
            }
            return lines;
        }

        // 高度超過 PartH＋Slack 才切；切點找「整列同色」的空白列，避免把一行字切成兩半
        const int PartH = 1200, PartSlack = 400;
        static List<Rectangle> TallParts(Bitmap bmp)
        {
            List<Rectangle> parts = new List<Rectangle>();
            if (bmp.Height <= PartH + PartSlack) { parts.Add(new Rectangle(0, 0, bmp.Width, bmp.Height)); return parts; }
            int w = bmp.Width, h = bmp.Height;
            int[] px = new int[w * h];
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < h; y++) Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), px, y * w, w);
            }
            finally { bmp.UnlockBits(bd); }
            int top = 0;
            while (top < h)
            {
                int end = h;
                if (h - top > PartH + PartSlack)
                {
                    end = BlankRow(px, w, top + PartH, top + PartH + PartSlack);
                    if (end < 0) end = BlankRow(px, w, top + PartH - PartSlack, top + PartH);
                    if (end < 0) end = top + PartH; // 找不到空白列只好硬切
                }
                parts.Add(new Rectangle(0, top, w, end - top));
                top = end;
            }
            return parts;
        }

        static int BlankRow(int[] px, int w, int from, int to)
        {
            for (int y = from; y < to; y++)
            {
                int o = y * w, c0 = px[o];
                bool same = true;
                for (int x = 1; x < w && same; x++)
                {
                    int c = px[o + x];
                    if (Math.Abs(((c >> 16) & 255) - ((c0 >> 16) & 255)) > 12 || Math.Abs(((c >> 8) & 255) - ((c0 >> 8) & 255)) > 12 || Math.Abs((c & 255) - (c0 & 255)) > 12) same = false;
                }
                if (same) return y;
            }
            return -1;
        }

        async Task<List<string>> RecognizeWindowsAsync(Bitmap bmp, int scale)
        {
            using (Bitmap work = Prepare(bmp, scale))
            {
                SoftwareBitmap sb = await ToSoftwareBitmap(work);
                try
                {
                    List<LineInfo> zhLines = null, enLines = null;
                    if (zh != null) zhLines = Extract(await WinRT.Await(zh.RecognizeAsync(sb)), true);
                    if (en != null) enLines = Extract(await WinRT.Await(en.RecognizeAsync(sb)), false);
                    return Merge(zhLines, enLines);
                }
                finally
                {
                    sb.Dispose();
                }
            }
        }

        // 放大（小字比較認得出來）＋四周留白邊（字貼邊時容易漏認）
        // 2026-11-06 4090 實測：平滑放大 2 倍最好；「整數倍不模糊放大」「灰階」對新細明體點陣小字也沒有幫助，已撤掉
        static Bitmap Prepare(Bitmap src, int scale)
        {
            int max = (int)OcrEngine.MaxImageDimension;
            const int pad = 16;
            int s = Math.Max(1, scale);
            while (s > 1 && (src.Width * s + pad * 2 > max || src.Height * s + pad * 2 > max)) s--;
            int w = src.Width * s, h = src.Height * s;
            if (w + pad * 2 > max || h + pad * 2 > max)
            {
                // 框得非常大：不放大也不留邊，直接縮到上限內
                double f = Math.Min((double)max / src.Width, (double)max / src.Height);
                Bitmap shrunk = new Bitmap(Math.Max(1, (int)(src.Width * f)), Math.Max(1, (int)(src.Height * f)), PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(shrunk))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, 0, 0, shrunk.Width, shrunk.Height);
                }
                return shrunk;
            }

            Bitmap dst = new Bitmap(w + pad * 2, h + pad * 2, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.Clear(EdgeColor(src)); // 用邊緣最常見的顏色當白邊（深色底的系統也適用）
                g.InterpolationMode = s > 1 ? InterpolationMode.HighQualityBicubic : InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(pad, pad, w, h), new Rectangle(0, 0, src.Width, src.Height), GraphicsUnit.Pixel);
            }
            return dst;
        }

        // 取上下左右四條邊上出現最多次的顏色（避免起點剛好落在表格格線上，整圈被塗成深色）
        static Color EdgeColor(Bitmap src)
        {
            Dictionary<int, int> counts = new Dictionary<int, int>();
            int stepX = Math.Max(1, src.Width / 64), stepY = Math.Max(1, src.Height / 64);
            for (int x = 0; x < src.Width; x += stepX)
            {
                CountColor(counts, src.GetPixel(x, 0));
                CountColor(counts, src.GetPixel(x, src.Height - 1));
            }
            for (int y = 0; y < src.Height; y += stepY)
            {
                CountColor(counts, src.GetPixel(0, y));
                CountColor(counts, src.GetPixel(src.Width - 1, y));
            }
            int best = Color.White.ToArgb(), bestN = -1;
            foreach (KeyValuePair<int, int> kv in counts)
                if (kv.Value > bestN) { best = kv.Key; bestN = kv.Value; }
            return Color.FromArgb(best);
        }

        static void CountColor(Dictionary<int, int> counts, Color c)
        {
            int key = Color.FromArgb(255, c.R, c.G, c.B).ToArgb();
            int n;
            counts.TryGetValue(key, out n);
            counts[key] = n + 1;
        }

        static async Task<SoftwareBitmap> ToSoftwareBitmap(Bitmap bmp)
        {
            byte[] png;
            using (MemoryStream ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                png = ms.ToArray();
            }
            using (InMemoryRandomAccessStream ras = new InMemoryRandomAccessStream())
            {
                using (DataWriter writer = new DataWriter(ras.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(png);
                    await WinRT.Await<uint>(writer.StoreAsync());
                    await WinRT.Await(writer.FlushAsync());
                }
                ras.Seek(0);
                BitmapDecoder decoder = await WinRT.Await(BitmapDecoder.CreateAsync(ras));
                return await WinRT.Await(decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied));
            }
        }

        // 中文引擎：把「一個一個字詞」重新拼回一行，中文字之間不加空格，英文／數字依實際間距判斷要不要空格
        // 英文引擎：本身就切好字了，直接用它的整行文字
        static List<LineInfo> Extract(OcrResult result, bool rebuildSpacing)
        {
            List<LineInfo> list = new List<LineInfo>();
            foreach (OcrLine line in result.Lines)
            {
                LineInfo info = new LineInfo();
                float l = float.MaxValue, t = float.MaxValue, r = float.MinValue, b = float.MinValue;
                foreach (OcrWord w in line.Words)
                {
                    WordInfo wi = new WordInfo();
                    wi.Text = w.Text;
                    wi.Box = new RectangleF((float)w.BoundingRect.X, (float)w.BoundingRect.Y, (float)w.BoundingRect.Width, (float)w.BoundingRect.Height);
                    info.Words.Add(wi);
                    l = Math.Min(l, wi.Box.Left); t = Math.Min(t, wi.Box.Top);
                    r = Math.Max(r, wi.Box.Right); b = Math.Max(b, wi.Box.Bottom);
                }
                if (info.Words.Count == 0) continue;
                info.Box = RectangleF.FromLTRB(l, t, r, b);
                info.Text = rebuildSpacing ? BuildText(info.Words) : line.Text;
                list.Add(info);
            }
            return list;
        }

        static string BuildText(List<WordInfo> words)
        {
            float lineH = 0;
            foreach (WordInfo w in words) lineH = Math.Max(lineH, w.Box.Height);
            StringBuilder sb = new StringBuilder();
            WordInfo prev = null;
            foreach (WordInfo w in words)
            {
                if (prev != null && TextJoin.NeedSpaceByGap(prev.Text, w.Text, w.Box.Left - prev.Box.Right, lineH)) sb.Append(' ');
                sb.Append(w.Text);
                prev = w;
            }
            return sb.ToString();
        }

        static List<string> Merge(List<LineInfo> zhLines, List<LineInfo> enLines)
        {
            List<string> outLines = new List<string>();
            if (zhLines == null || zhLines.Count == 0)
            {
                if (enLines != null) foreach (LineInfo e in enLines) outLines.Add(e.Text);
                return outLines;
            }
            if (enLines == null) enLines = new List<LineInfo>();

            List<WordInfo> enWords = new List<WordInfo>();
            foreach (LineInfo e in enLines) foreach (WordInfo w in e.Words) if (!TextJoin.ContainsCjk(w.Text)) enWords.Add(w);

            List<LineInfo> merged = new List<LineInfo>();
            HashSet<LineInfo> usedEn = new HashSet<LineInfo>();
            foreach (LineInfo z in zhLines)
            {
                LineInfo pick = z;
                if (!TextJoin.ContainsCjk(z.Text))
                {
                    // 1) 整行都沒有中文 → 換成位置幾乎完全重疊、還沒被用過的英文引擎行
                    LineInfo best = null;
                    float bestScore = 0;
                    foreach (LineInfo e in enLines)
                    {
                        if (usedEn.Contains(e) || TextJoin.ContainsCjk(e.Text)) continue;
                        float zCover, eCover;
                        Overlap(z.Box, e.Box, out zCover, out eCover);
                        if (zCover >= 0.6f && eCover >= 0.6f && zCover + eCover > bestScore) { bestScore = zCover + eCover; best = e; }
                    }
                    if (best != null) { pick = best; usedEn.Add(best); }
                }
                else
                {
                    // 2) 中英混合行 → 中文字保留中文引擎，英文片段換成英文引擎在同一位置認到的字
                    pick = ReplaceLatinRuns(z, enWords);
                }
                merged.Add(pick);
            }

            // 3) 英文引擎有、中文引擎完全漏掉的行 → 依高度插回去（其餘行維持引擎原本的閱讀順序）
            foreach (LineInfo e in enLines)
            {
                if (usedEn.Contains(e)) continue;
                bool overlapsAny = false;
                foreach (LineInfo z in zhLines)
                {
                    float zCover, eCover;
                    Overlap(z.Box, e.Box, out zCover, out eCover);
                    if (eCover > 0.2f) { overlapsAny = true; break; }
                }
                if (overlapsAny) continue;
                float mid = e.Box.Top + e.Box.Height / 2f;
                int at = merged.Count;
                for (int i = 0; i < merged.Count; i++)
                {
                    if (merged[i].Box.Top + merged[i].Box.Height / 2f > mid) { at = i; break; }
                }
                merged.Insert(at, e);
            }

            foreach (LineInfo m in merged) outLines.Add(m.Text);
            return outLines;
        }

        static LineInfo ReplaceLatinRuns(LineInfo z, List<WordInfo> enWords)
        {
            List<WordInfo> outWords = new List<WordInfo>();
            List<WordInfo> zw = z.Words;
            int i = 0;
            while (i < zw.Count)
            {
                if (TextJoin.ContainsCjk(zw[i].Text)) { outWords.Add(zw[i]); i++; continue; }
                int j = i;
                RectangleF run = zw[i].Box;
                while (j + 1 < zw.Count && !TextJoin.ContainsCjk(zw[j + 1].Text)) { j++; run = RectangleF.Union(run, zw[j].Box); }

                // 找中心點落在這段英文範圍內、且上下對齊的英文引擎字
                List<WordInfo> hits = new List<WordInfo>();
                float tol = run.Height * 0.3f;
                foreach (WordInfo e in enWords)
                {
                    float cx = e.Box.Left + e.Box.Width / 2f;
                    if (cx < run.Left - tol || cx > run.Right + tol) continue;
                    float vOverlap = Math.Min(run.Bottom, e.Box.Bottom) - Math.Max(run.Top, e.Box.Top);
                    if (vOverlap < 0.5f * Math.Min(run.Height, e.Box.Height)) continue;
                    hits.Add(e);
                }
                bool ok = hits.Count > 0;
                if (ok)
                {
                    hits.Sort(delegate(WordInfo a, WordInfo b) { return a.Box.Left.CompareTo(b.Box.Left); });
                    RectangleF hb = hits[0].Box;
                    foreach (WordInfo h in hits) hb = RectangleF.Union(hb, h.Box);
                    // 兩邊範圍要大致吻合，避免把英文引擎亂認中文產生的雜字換進來
                    float inter = Math.Min(run.Right, hb.Right) - Math.Max(run.Left, hb.Left);
                    ok = inter > 0 && inter >= 0.7f * run.Width && inter >= 0.7f * hb.Width;
                }
                if (ok) outWords.AddRange(hits);
                else for (int k = i; k <= j; k++) outWords.Add(zw[k]);
                i = j + 1;
            }
            LineInfo res = new LineInfo();
            res.Words = outWords;
            res.Box = z.Box;
            res.Text = BuildText(outWords);
            return res;
        }

        // 兩個框的重疊面積各佔自己多少比例
        static void Overlap(RectangleF a, RectangleF b, out float aCover, out float bCover)
        {
            aCover = 0; bCover = 0;
            RectangleF inter = RectangleF.Intersect(a, b);
            if (inter.Width <= 0 || inter.Height <= 0) return;
            float ia = inter.Width * inter.Height;
            float aa = a.Width * a.Height, ba = b.Width * b.Height;
            if (aa > 0) aCover = ia / aa;
            if (ba > 0) bCover = ia / ba;
        }
    }

    // 等 Windows 辨識引擎的非同步結果。
    // 不用 .NET 的 AsTask()：醫院電腦內建的 csc.exe 搭配 System32\WinMetadata 編譯時認不得它（2026-11-06 在 4090 實測）
    static class WinRT
    {
        public static Task<T> Await<T>(Windows.Foundation.IAsyncOperation<T> op)
        {
            TaskCompletionSource<T> tcs = new TaskCompletionSource<T>();
            op.Completed = delegate(Windows.Foundation.IAsyncOperation<T> o, Windows.Foundation.AsyncStatus status)
            {
                if (status == Windows.Foundation.AsyncStatus.Completed)
                {
                    try { tcs.TrySetResult(o.GetResults()); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                }
                else if (status == Windows.Foundation.AsyncStatus.Error)
                    tcs.TrySetException(o.ErrorCode ?? new Exception("Windows 辨識引擎回報錯誤"));
                else
                    tcs.TrySetCanceled();
            };
            return tcs.Task;
        }
    }

    // 辨識後的文字整理。原則（醫療安全）：
    //   1. 排版整理（空格、全半形標點）不改內容，永遠執行
    //   2. 固定替換清單：只換「整段完全相符、而且錯的寫法不可能是真的詞」的字；不碰任何數字與小數點
    //   3. 清單上沒有的錯誤一律不猜（不做模糊比對，避免把藥名或單位換成另一個）
    static class TextFix
    {
        public static bool Enabled = true;

        const string NotAlnumBefore = "(?<![A-Za-z0-9])";
        const string NotAlnumAfter = "(?![A-Za-z0-9])";
        const string Cjk = "[\u3400-\u9fff\uf900-\ufaff]";

        static readonly Regex[] FixPatterns = new Regex[]
        {
            new Regex(NotAlnumBefore + "[Ss][Pp][Oo0]2" + NotAlnumAfter),                       // sp02 → SpO2
            new Regex(NotAlnumBefore + "([Tt]roponin) [l|]" + NotAlnumAfter),                  // Troponin l → Troponin I
            new Regex(NotAlnumBefore + "(ng|pg|mg|g|mmol|mEq|IU|mIU|U)/rnL" + NotAlnumAfter),  // ng/rnL → ng/mL
            new Regex(NotAlnumBefore + "x10A([0-9])" + NotAlnumAfter),                         // x10A3 → x10^3
        };
        static readonly string[] FixReplacements = new string[] { "SpO2", "$1 I", "$1/mL", "x10^$1" };

        // 高精度引擎偶爾會把繁體字認成簡體字形（4090 實測：内、给、压、约）。只收「一對一、不會改變意思」的常見字
        // 不收「术」：中藥名「白朮」會被誤改成「白術」
        const string S2tSimplified = "给压内们这个为时间医药疗检验诊热烧无体头颈肾呕泻晕软红肿伤应该进处观测计现记录单开关门静脉输剂约";
        const string S2tTraditional = "給壓內們這個為時間醫藥療檢驗診熱燒無體頭頸腎嘔瀉暈軟紅腫傷應該進處觀測計現記錄單開關門靜脈輸劑約";

        static string ToTraditional(string t, List<string> changes)
        {
            StringBuilder sb = null;
            for (int i = 0; i < t.Length; i++)
            {
                int k = S2tSimplified.IndexOf(t[i]);
                if (k < 0) continue;
                if (sb == null) sb = new StringBuilder(t);
                sb[i] = S2tTraditional[k];
                string note = t[i] + "→" + S2tTraditional[k];
                if (!changes.Contains(note)) changes.Add(note);
            }
            return sb == null ? t : sb.ToString();
        }

        public static string Apply(string line, List<string> changes)
        {
            if (string.IsNullOrEmpty(line)) return line;

            // 排版：標點前面不留空格；中文旁邊的半形「: , ;」改回全形
            string t = Regex.Replace(line, "\\s+([,:;)\\]])", "$1");
            t = Regex.Replace(t, "([(\\[])\\s+", "$1");
            t = Regex.Replace(t, "(?<=" + Cjk + ")\\s*:\\s*", "：");
            t = Regex.Replace(t, "\\s*:\\s*(?=" + Cjk + ")", "：");
            t = Regex.Replace(t, "(?<=" + Cjk + ")\\s*,\\s*", "，");
            t = Regex.Replace(t, "\\s*,\\s*(?=" + Cjk + ")", "，");
            t = Regex.Replace(t, "(?<=" + Cjk + ")\\s*;\\s*", "；");
            t = Regex.Replace(t, "\\s+(?=[：，；。、])|(?<=[：，；。、])\\s+", "");

            if (changes == null) return t;

            t = ToTraditional(t, changes);

            for (int i = 0; i < FixPatterns.Length; i++)
            {
                int k = i;
                t = FixPatterns[i].Replace(t, delegate(Match m)
                {
                    string fixedText = m.Result(FixReplacements[k]);
                    if (fixedText != m.Value)
                    {
                        string note = m.Value + "→" + fixedText;
                        if (!changes.Contains(note)) changes.Add(note);
                    }
                    return fixedText;
                });
            }
            return t;
        }
    }

    static class TextJoin
    {
        public static bool IsCjk(char c)
        {
            return (c >= 0x2E80 && c <= 0x9FFF)   // 部首、注音、中日韓統一表意文字、全形標點
                || (c >= 0xAC00 && c <= 0xD7AF)   // 韓文
                || (c >= 0xF900 && c <= 0xFAFF)   // 相容表意文字
                || (c >= 0xFE30 && c <= 0xFE4F)   // 直排標點
                || (c >= 0xFF00 && c <= 0xFFEF);  // 全形英數與標點
        }

        public static bool ContainsCjk(string s)
        {
            foreach (char c in s) if (IsCjk(c)) return true;
            return false;
        }

        // 間距超過「行高 × 這個比例」才算有空格（數值依 4090 實測調整）
        public static float CjkLatinGap = 0.15f;
        public static float LatinGap = 0.18f;

        // 同一行兩個字詞之間要不要空格
        public static bool NeedSpaceByGap(string prev, string next, float gap, float lineHeight)
        {
            if (string.IsNullOrEmpty(prev) || string.IsNullOrEmpty(next)) return false;
            bool cjkPrev = IsCjk(prev[prev.Length - 1]), cjkNext = IsCjk(next[0]);
            if (cjkPrev && cjkNext) return false; // 中文接中文永遠不加空格
            float ratio = (cjkPrev || cjkNext) ? CjkLatinGap : LatinGap;
            return gap > ratio * Math.Max(1f, lineHeight);
        }

        // 行與行接起來：保留換行 → 每行一列；合成一行 → 中文接中文不加空格，其餘（含中英交界）補一個空格
        public static string JoinLines(List<string> lines, bool keepBreaks)
        {
            if (keepBreaks) return string.Join("\r\n", lines.ToArray());
            StringBuilder sb = new StringBuilder();
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (sb.Length > 0)
                {
                    char last = sb[sb.Length - 1];
                    if (!(IsCjk(last) && IsCjk(line[0]))) sb.Append(' '); // 中文接中文才不加空格
                }
                sb.Append(line);
            }
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------
    // 右下角小提示：不搶焦點，游標留在原本的病歷視窗
    // ------------------------------------------------------------------
    class Toast : Form
    {
        readonly Label titleLabel;
        readonly Label bodyLabel;
        readonly System.Windows.Forms.Timer timer;

        public Toast()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            BackColor = Color.FromArgb(32, 32, 32);
            Padding = new Padding(14, 10, 14, 12);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            FlowLayoutPanel panel = new FlowLayoutPanel();
            panel.FlowDirection = FlowDirection.TopDown;
            panel.AutoSize = true;
            panel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            panel.BackColor = BackColor;
            panel.Margin = new Padding(0);
            panel.WrapContents = false;

            titleLabel = new Label();
            titleLabel.AutoSize = true;
            titleLabel.ForeColor = Color.White;
            titleLabel.Font = new Font("Microsoft JhengHei UI", 10.5f, FontStyle.Bold);
            titleLabel.MaximumSize = new Size(520, 0);

            bodyLabel = new Label();
            bodyLabel.AutoSize = true;
            bodyLabel.ForeColor = Color.FromArgb(210, 210, 210);
            bodyLabel.Font = new Font("Microsoft JhengHei UI", 9.5f);
            bodyLabel.MaximumSize = new Size(520, 0);
            bodyLabel.Margin = new Padding(0, 4, 0, 0);

            panel.Controls.Add(titleLabel);
            panel.Controls.Add(bodyLabel);
            Controls.Add(panel);

            timer = new System.Windows.Forms.Timer();
            timer.Tick += delegate { timer.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE：不搶焦點
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW：不出現在 Alt+Tab
                cp.ExStyle |= 0x00000008; // WS_EX_TOPMOST
                return cp;
            }
        }

        public void Flash(string title, string body, int ms)
        {
            titleLabel.Text = title;
            bodyLabel.Text = body;
            bodyLabel.Visible = !string.IsNullOrEmpty(body);
            if (!Visible) Show();
            PerformLayout();
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(wa.Right - Width - 16, wa.Bottom - Height - 16);
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            timer.Stop();
            timer.Interval = Math.Max(500, ms);
            timer.Start();
        }

        public void HideNow()
        {
            timer.Stop();
            if (Visible) Hide();
        }
    }

    // ------------------------------------------------------------------
    // 設定檔 config.ini（放在 exe 旁邊）
    // ------------------------------------------------------------------
    class Config
    {
        // 順序：保留換行、合成一行、累加模式、清空累加、框選截圖、滾動長截圖
        public static readonly string[] HotkeyNames = { "hotkey_keep", "hotkey_oneline", "hotkey_additive", "hotkey_clear", "hotkey_snap", "hotkey_scroll" };
        public static readonly string[] DefaultHotkeys = { "Alt+Shift+1", "Alt+Shift+2", "Alt+Shift+3", "Alt+Shift+4", "Alt+Shift+5", "Alt+Shift+6" };
        // v1.4 以前的預設值：跟 Ctrl+Q（關程式）、Ctrl+W（關分頁）只差一個鍵，容易誤觸 → 舊設定檔若還是這組就自動換成新預設
        static readonly string[] OldDefaultHotkeys = { "Ctrl+Alt+Q", "Ctrl+Alt+W", "Ctrl+Alt+A", "Ctrl+Alt+Z" };
        public string[] Hotkeys = (string[])DefaultHotkeys.Clone();
        public bool HotkeysMigrated; // 這次啟動把舊預設換成了新預設（啟動提示會說一聲）
        public bool SnapKeysAdded;   // 舊設定檔沒有截圖快捷鍵，這次補上了（啟動提示會說一聲）
        public int Scale = 2;
        public bool AutoFix = true;
        public string Engine = "auto";
        public int RapidThreads = 0; // 0＝自動

        public static string FilePath { get { return Path.Combine(Application.StartupPath, "config.ini"); } }

        const string DefaultText =
            "; QuickOCR 設定檔 —— 改完存檔，再把 QuickOCR 結束後重開才會生效\r\n" +
            "; 快捷鍵建議從右下角圖示 →「設定快捷鍵…」直接改（馬上生效，不用重開）\r\n" +
            "; 手動改的寫法：Ctrl / Alt / Shift / Win 加上一個按鍵，用 + 連接，例如 Alt+Shift+1、Ctrl+Shift+F9\r\n" +
            "\r\n" +
            "; 框選後保留換行（適合檢驗數值、表格）\r\n" +
            "hotkey_keep=Alt+Shift+1\r\n" +
            "; 框選後合成一行（適合整段文字）\r\n" +
            "hotkey_oneline=Alt+Shift+2\r\n" +
            "; 累加模式開／關\r\n" +
            "hotkey_additive=Alt+Shift+3\r\n" +
            "; 清空累加內容\r\n" +
            "hotkey_clear=Alt+Shift+4\r\n" +
            "; 框選截圖（圖片複製到剪貼簿，並開編輯視窗）\r\n" +
            "hotkey_snap=Alt+Shift+5\r\n" +
            "; 滾動長截圖\r\n" +
            "hotkey_scroll=Alt+Shift+6\r\n" +
            "\r\n" +
            "; 辨識前把圖放大幾倍（1～3）。小字認不準可試 3；框很大覺得慢可改 1\r\n" +
            "scale=2\r\n" +
            "\r\n" +
            "; 自動校正固定的辨識錯誤（例如 sp02→SpO2、ng/rnL→ng/mL）。只改清單上的字，不改任何數字；改過會在提示框列出。0＝關閉\r\n" +
            "autofix=1\r\n" +
            "\r\n" +
            "; 辨識引擎：auto＝有 ocr_model 資料夾就用高精度引擎（RapidOCR），沒有就用 Windows 內建；windows＝只用 Windows 內建\r\n" +
            "engine=auto\r\n" +
            "; 高精度引擎用幾個 CPU 執行緒：auto＝依這台電腦的核心數自動決定（最多 8）；也可以填 1～8\r\n" +
            "rapid_threads=auto\r\n";

        public static Config Load()
        {
            Config c = new Config();
            bool[] seen = new bool[HotkeyNames.Length];
            bool fresh = false;
            try
            {
                if (!File.Exists(FilePath))
                {
                    File.WriteAllText(FilePath, DefaultText, new UTF8Encoding(true));
                    fresh = true;
                }
                else foreach (string raw in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string val = line.Substring(eq + 1).Trim();
                    int hk = Array.IndexOf(HotkeyNames, key);
                    if (hk >= 0) { c.Hotkeys[hk] = val; seen[hk] = true; }
                    else if (key == "autofix") c.AutoFix = val != "0";
                    else if (key == "engine") c.Engine = val.ToLowerInvariant() == "windows" ? "windows" : "auto";
                    else if (key == "rapid_threads")
                    {
                        int n;
                        if (val.ToLowerInvariant() == "auto") c.RapidThreads = 0;
                        else if (int.TryParse(val, out n)) c.RapidThreads = n <= 0 ? 0 : Math.Min(8, n);
                    }
                    else if (key == "scale")
                    {
                        int s;
                        if (int.TryParse(val, out s)) c.Scale = Math.Max(1, Math.Min(3, s));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Config.Load", ex); // 讀不到就用預設值
            }
            bool migrated = false;
            bool allOld = true;
            for (int i = 0; i < OldDefaultHotkeys.Length; i++)
            {
                if (!string.Equals(c.Hotkeys[i].Replace(" ", ""), OldDefaultHotkeys[i], StringComparison.OrdinalIgnoreCase))
                    allOld = false;
            }
            if (allOld)
            {
                string[] candidate = (string[])c.Hotkeys.Clone();
                Array.Copy(DefaultHotkeys, candidate, OldDefaultHotkeys.Length);
                HashSet<string> seenCombos = new HashSet<string>();
                bool valid = true;
                foreach (string combo in candidate)
                {
                    uint mods, vk;
                    if (!Hotkey.TryParse(combo, out mods, out vk) || !seenCombos.Add(mods.ToString() + ":" + vk.ToString()))
                        valid = false;
                }
                if (valid)
                {
                    c.Hotkeys = candidate;
                    migrated = true;
                }
            }
            // v1.5 以前的設定檔沒有截圖快捷鍵：補進設定檔（用預設值）
            bool added = !fresh && File.Exists(FilePath) && (!seen[4] || !seen[5]);
            if (migrated || added) SaveHotkeys(c.Hotkeys);
            c.HotkeysMigrated = migrated;
            c.SnapKeysAdded = added;
            return c;
        }

        // 只改設定檔裡的快捷鍵那幾行，其他設定與註解原封不動
        public static bool SaveHotkeys(string[] combos)
        {
            try
            {
                List<string> lines = File.Exists(FilePath)
                    ? new List<string>(File.ReadAllLines(FilePath, Encoding.UTF8))
                    : new List<string>(DefaultText.Replace("\r\n", "\n").TrimEnd('\n').Split('\n'));
                bool[] found = new bool[HotkeyNames.Length];
                for (int n = 0; n < lines.Count; n++)
                {
                    string line = lines[n].Trim();
                    if (line.StartsWith(";") || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    int i = Array.IndexOf(HotkeyNames, line.Substring(0, eq).Trim().ToLowerInvariant());
                    if (i < 0) continue;
                    lines[n] = HotkeyNames[i] + "=" + combos[i];
                    found[i] = true;
                }
                for (int i = 0; i < HotkeyNames.Length; i++)
                    if (!found[i]) lines.Add(HotkeyNames[i] + "=" + combos[i]);
                File.WriteAllText(FilePath, string.Join("\r\n", lines.ToArray()) + "\r\n", new UTF8Encoding(true));
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Config.SaveHotkeys", ex);
                return false;
            }
        }
    }

    static class Hotkey
    {
        public static bool TryParse(string combo, out uint mods, out uint vk)
        {
            mods = 0;
            vk = 0;
            if (string.IsNullOrEmpty(combo)) return false;
            string[] parts = combo.Split('+');
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i].Trim();
                string u = p.ToUpperInvariant();
                bool isLast = i == parts.Length - 1;
                if (!isLast)
                {
                    if (u == "CTRL" || u == "CONTROL") mods |= Native.MOD_CONTROL;
                    else if (u == "ALT") mods |= Native.MOD_ALT;
                    else if (u == "SHIFT") mods |= Native.MOD_SHIFT;
                    else if (u == "WIN" || u == "WINDOWS") mods |= Native.MOD_WIN;
                    else return false;
                    continue;
                }
                if (u.Length == 1 && ((u[0] >= 'A' && u[0] <= 'Z') || (u[0] >= '0' && u[0] <= '9')))
                {
                    vk = u[0];
                }
                else if (u.Length >= 2 && u[0] == 'F')
                {
                    int n;
                    if (!int.TryParse(u.Substring(1), out n) || n < 1 || n > 24) return false;
                    vk = (uint)(0x70 + n - 1);
                }
                else
                {
                    Keys k;
                    if (!Enum.TryParse<Keys>(p, true, out k)) return false;
                    if (k == Keys.Shift || k == Keys.ShiftKey || k == Keys.Control || k == Keys.ControlKey
                        || k == Keys.Alt || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return false; // 最後一個不能也是修飾鍵
                    if ((k & Keys.Modifiers) != 0) return false;
                    vk = (uint)k;
                }
            }
            return vk != 0 && mods != 0; // 一定要有修飾鍵，避免單一按鍵被整台電腦攔截
        }

        // 對話框裡按下的組合 → "Alt+Shift+1" 這種寫法；只按修飾鍵時回傳 null
        public static string FromKeys(Keys keyData)
        {
            Keys code = keyData & Keys.KeyCode;
            if (code == Keys.None || code == Keys.ShiftKey || code == Keys.ControlKey || code == Keys.Menu
                || code == Keys.LWin || code == Keys.RWin) return null;
            string s = "";
            if ((keyData & Keys.Control) != 0) s += "Ctrl+";
            if ((keyData & Keys.Alt) != 0) s += "Alt+";
            if ((keyData & Keys.Shift) != 0) s += "Shift+";
            if (code >= Keys.D0 && code <= Keys.D9) s += (char)('0' + (code - Keys.D0));
            else if (code >= Keys.A && code <= Keys.Z) s += (char)code;
            else s += code.ToString();
            return s;
        }

        // 會跟日常操作打架的組合：回傳原因；沒問題回傳 null
        public static string Problem(string combo)
        {
            uint mods, vk;
            if (!TryParse(combo, out mods, out vk)) return "要按住 Ctrl、Alt、Shift 其中至少一個，再加一個按鍵";
            bool fkey = vk >= 0x70 && vk <= 0x87;
            bool letter = vk >= 'A' && vk <= 'Z';
            if (mods == Native.MOD_SHIFT && !fkey) return "只按 Shift 加這個鍵，整台電腦會打不出這個字";
            if (mods == Native.MOD_CONTROL && letter) return "Ctrl＋單一字母是各程式的常用快捷鍵（複製、貼上、關閉…）";
            if (mods == Native.MOD_ALT && letter) return "Alt＋單一字母是各程式開選單用的";
            if (mods == Native.MOD_ALT && vk == 0x73) return "Alt+F4 是關閉視窗";
            return null;
        }
    }

    // ------------------------------------------------------------------
    // 設定快捷鍵：點欄位、直接按下想要的組合，存檔後馬上生效
    // ------------------------------------------------------------------
    class HotkeyBox : System.Windows.Forms.TextBox
    {
        public string Combo;

        public HotkeyBox(string combo)
        {
            Combo = combo;
            Text = combo;
            ReadOnly = true;
            BackColor = SystemColors.Window;
            ShortcutsEnabled = false;
            Width = 200;
            TextAlign = HorizontalAlignment.Center;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            // Tab／Esc／Enter 照常用來切欄位、取消、儲存
            if (keyData == Keys.Tab || keyData == (Keys.Shift | Keys.Tab) || keyData == Keys.Escape || keyData == Keys.Enter)
                return base.ProcessCmdKey(ref msg, keyData);
            string s = Hotkey.FromKeys(keyData);
            if (s != null)
            {
                Combo = s;
                Text = s;
                SelectAll();
            }
            return true; // 其他按鍵都吃掉（也避免 Alt 去開選單）
        }
    }

    delegate string HotkeyApply(string[] combos);

    class HotkeyDialog : Form
    {
        public string[] Result;
        static readonly string[] Labels = { "框選（保留換行）", "框選（合成一行）", "累加模式 開／關", "清空累加內容", "框選截圖", "滾動長截圖" };
        HotkeyBox[] boxes = new HotkeyBox[Labels.Length];
        HotkeyApply tryApply;

        public HotkeyDialog(string[] current, HotkeyApply apply)
        {
            tryApply = apply;
            Text = "QuickOCR 設定快捷鍵";
            Font = new Font("Microsoft JhengHei UI", 10f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(12);

            TableLayoutPanel t = new TableLayoutPanel();
            t.AutoSize = true;
            t.ColumnCount = 2;
            t.Dock = DockStyle.Fill;

            Label hint = new Label();
            hint.AutoSize = true;
            hint.MaximumSize = new Size(420, 0);
            hint.Text = "點一下右邊的欄位，直接按下想用的組合鍵（例如按住 Alt＋Shift 再按 1）。\n建議用 Alt+Shift 或 Ctrl+Alt 加數字或 F 鍵。";
            hint.Margin = new Padding(3, 3, 3, 10);
            t.Controls.Add(hint, 0, 0);
            t.SetColumnSpan(hint, 2);

            for (int i = 0; i < Labels.Length; i++)
            {
                Label l = new Label();
                l.Text = Labels[i];
                l.AutoSize = true;
                l.Anchor = AnchorStyles.Left;
                l.Margin = new Padding(3, 6, 12, 6);
                boxes[i] = new HotkeyBox(current[i]);
                boxes[i].Margin = new Padding(3, 4, 3, 4);
                t.Controls.Add(l, 0, i + 1);
                t.Controls.Add(boxes[i], 1, i + 1);
            }

            FlowLayoutPanel btns = new FlowLayoutPanel();
            btns.AutoSize = true;
            btns.FlowDirection = FlowDirection.RightToLeft;
            btns.Anchor = AnchorStyles.Right;
            btns.Margin = new Padding(0, 12, 0, 0);
            Button cancel = MakeButton("取消");
            cancel.DialogResult = DialogResult.Cancel;
            Button save = MakeButton("儲存");
            save.Click += delegate { Save(); };
            Button reset = MakeButton("恢復預設");
            reset.Click += delegate
            {
                for (int i = 0; i < Labels.Length; i++) { boxes[i].Combo = Config.DefaultHotkeys[i]; boxes[i].Text = Config.DefaultHotkeys[i]; }
            };
            btns.Controls.Add(cancel);
            btns.Controls.Add(save);
            btns.Controls.Add(reset);
            t.Controls.Add(btns, 0, Labels.Length + 1);
            t.SetColumnSpan(btns, 2);

            Controls.Add(t);
            AcceptButton = save;
            CancelButton = cancel;
        }

        static Button MakeButton(string text)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.Padding = new Padding(8, 2, 8, 2);
            return b;
        }

        void Save()
        {
            string[] combos = new string[Labels.Length];
            for (int i = 0; i < Labels.Length; i++)
            {
                combos[i] = boxes[i].Combo;
                string why = Hotkey.Problem(combos[i]);
                if (why != null)
                {
                    MessageBox.Show(this, Labels[i] + "：" + combos[i] + "\n\n" + why + "，請換一組。", "QuickOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    boxes[i].Focus();
                    return;
                }
                for (int j = 0; j < i; j++)
                {
                    if (string.Equals(combos[i], combos[j], StringComparison.OrdinalIgnoreCase))
                    {
                        MessageBox.Show(this, "「" + Labels[j] + "」和「" + Labels[i] + "」用了同一組 " + combos[i] + "，請換一組。", "QuickOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        boxes[i].Focus();
                        return;
                    }
                }
            }
            string err = tryApply(combos);
            if (err != null)
            {
                MessageBox.Show(this, err, "QuickOCR", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Result = combos;
            DialogResult = DialogResult.OK;
        }
    }

    static class Log
    {
        // 只記錯誤種類與訊息，絕不記錄辨識到的文字
        public static void Error(string where, Exception ex)
        {
            try
            {
                string path = Path.Combine(Application.StartupPath, "QuickOCR.log");
                FileInfo fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                string msg = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + where + "] "
                    + (ex == null ? "(null)" : ex.GetType().Name + ": " + ex.Message) + "\r\n";
                File.AppendAllText(path, msg, Encoding.UTF8);
            }
            catch { }
        }
    }

    static class Native
    {
        public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("shcore.dll")]
        static extern int SetProcessDpiAwareness(int value);

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        // 讓截圖座標＝實際螢幕像素（螢幕縮放 125%／150%、多螢幕時框選位置才不會偏）
        public static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch { } // Win10 1703+：每台螢幕各自 DPI
            try { if (SetProcessDpiAwareness(2) == 0) return; } catch { }               // Win8.1+
            try { SetProcessDPIAware(); } catch { }                                     // Win7
        }
    }
}
