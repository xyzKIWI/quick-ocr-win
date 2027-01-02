// QuickOCR 的 RapidOCR 引擎（PP-OCRv6 small 模型，用微軟的 onnxruntime.dll 在本機 CPU 執行，完全離線）
//
// 前後處理照 RapidOCR 3.10（Python）的做法逐步移植：
//   rapidocr/main.py、utils/process_img.py、ch_ppocr_det/utils.py、ch_ppocr_rec/main.py、ch_ppocr_rec/utils.py
// 與原版的差異（螢幕文字都是水平的，所以簡化）：
//   - 不用方向分類（4090 實測關掉準確度不變、速度更快），也不把直立的框轉 90 度
//   - 尺寸限制只等比縮放、不另外取整到 32 的倍數（避免扁長圖被拉變形），放大最多 3 倍
//   - 大圖不縮到 736／960 再偵測（整頁病歷的小字縮了會認不出來），只在超過 2000 px 時縮
//   - 偵測框用「連通區塊的外接矩形」代替 OpenCV 的最小外接旋轉矩形
//   - v1.4：偵測模型改用 INT8 量化版（快約 3 倍，準確度實測不變），辨識模型仍是原版 FP32
// 只用 C# 5 語法，醫院電腦內建的 csc.exe 可以編譯。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickOCR
{
    // ------------------------------------------------------------------
    // ONNX Runtime C API（透過函式表呼叫，不需要任何 .NET 套件）
    // 函式表位置取自 onnxruntime_c_api.h（v1.22），ORT 保證只往後加、不改既有位置
    // （v1.4 用腳本從標頭重新數過一次，全部吻合）
    // ------------------------------------------------------------------
    sealed class Ort : IDisposable
    {
        const int I_GetErrorMessage = 2, I_CreateEnv = 3, I_CreateSession = 7, I_Run = 9, I_CreateSessionOptions = 10,
            I_SetGraphOpt = 23, I_SetIntraOp = 24, I_SetInterOp = 25,
            I_SessionGetInputCount = 30, I_SessionGetOutputCount = 31, I_SessionGetInputName = 36, I_SessionGetOutputName = 37,
            I_CreateTensorWithData = 49, I_GetTensorMutableData = 51, I_GetDimensionsCount = 61, I_GetDimensions = 62,
            I_GetTensorTypeAndShape = 65, I_CreateCpuMemoryInfo = 69, I_AllocatorFree = 76, I_GetAllocatorWithDefaultOptions = 78,
            I_ReleaseEnv = 92, I_ReleaseStatus = 93, I_ReleaseMemoryInfo = 94, I_ReleaseSession = 95, I_ReleaseValue = 96,
            I_ReleaseRunOptions = 97, I_ReleaseTensorTypeAndShapeInfo = 99, I_ReleaseSessionOptions = 100,
            I_CreateRunOptions = 39, I_AddRunConfigEntry = 165;
        const uint RequestedApiVersion = 17; // 用到的函式都在 v1.17 以前就有

        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr GetApiBaseFn();
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr GetApiFn(uint version);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr GetErrorMessageFn(IntPtr status);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr CreateEnvFn(int level, [MarshalAs(UnmanagedType.LPStr)] string logid, out IntPtr env);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr CreateSessionFn(IntPtr env, [MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr options, out IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr RunFn(IntPtr session, IntPtr runOptions, [In] IntPtr[] inputNames, [In] IntPtr[] inputs, UIntPtr inputLen, [In] IntPtr[] outputNames, UIntPtr outputLen, [In, Out] IntPtr[] outputs);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr OutPtrFn(out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr PtrIntFn(IntPtr p, int value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr PtrOutSizeFn(IntPtr p, out UIntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr GetNameFn(IntPtr session, UIntPtr index, IntPtr allocator, out IntPtr name);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr CreateTensorFn(IntPtr memInfo, IntPtr data, UIntPtr dataBytes, [In] long[] shape, UIntPtr shapeLen, int elementType, out IntPtr value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr PtrOutPtrFn(IntPtr p, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr GetDimsFn(IntPtr info, [Out] long[] dims, UIntPtr len);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr CreateCpuMemInfoFn(int allocatorType, int memType, out IntPtr info);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr AllocatorFreeFn(IntPtr allocator, IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] internal delegate void ReleaseFn(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate IntPtr AddConfigFn(IntPtr options, [MarshalAs(UnmanagedType.LPStr)] string key, [MarshalAs(UnmanagedType.LPStr)] string value);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryExW(string path, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll")]
        static extern bool FreeLibrary(IntPtr module);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);
        const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x8; // 讓 onnxruntime.dll 先在自己的資料夾找 VC++ 執行元件

        IntPtr module;
        IntPtr api;
        GetErrorMessageFn getErrorMessage;
        ReleaseFn releaseStatus;
        public IntPtr Env;
        public IntPtr CpuMemInfo;
        public IntPtr Allocator;

        IntPtr runOptions; // 每次跑完把記憶體池還回去

        public Ort(string dllPath)
        {
            module = LoadLibraryExW(dllPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH);
            if (module == IntPtr.Zero)
                throw new Exception("載入 onnxruntime.dll 失敗（錯誤碼 " + Marshal.GetLastWin32Error() + "，可能缺 VC++ 執行元件）");
            try
            {
                IntPtr baseFn = GetProcAddress(module, "OrtGetApiBase");
                if (baseFn == IntPtr.Zero) throw new Exception("onnxruntime.dll 裡找不到 OrtGetApiBase");
                IntPtr apiBase = Fn<GetApiBaseFn>(baseFn)();
                GetApiFn getApi = Fn<GetApiFn>(Marshal.ReadIntPtr(apiBase, 0));
                api = getApi(RequestedApiVersion);
                if (api == IntPtr.Zero) throw new Exception("onnxruntime.dll 版本太舊");
                getErrorMessage = Api<GetErrorMessageFn>(I_GetErrorMessage);
                releaseStatus = Api<ReleaseFn>(I_ReleaseStatus);

                Check(Api<CreateEnvFn>(I_CreateEnv)(3 /* ERROR */, "QuickOCR", out Env));
                Check(Api<CreateCpuMemInfoFn>(I_CreateCpuMemoryInfo)(0 /* OrtDeviceAllocator */, 0 /* OrtMemTypeDefault */, out CpuMemInfo));
                Check(Api<OutPtrFn>(I_GetAllocatorWithDefaultOptions)(out Allocator));
                // 記憶體池：一次推論裡的暫存區重複使用（4090 實測整頁快約 7%），
                // 但每次推論結束就還給系統，閒置時不會一直佔著幾百 MB
                Check(Api<OutPtrFn>(I_CreateRunOptions)(out runOptions));
                Check(Api<AddConfigFn>(I_AddRunConfigEntry)(runOptions, "memory.enable_memory_arena_shrinkage", "cpu:0"));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void ReleaseModel(OrtModel model)
        {
            if (model == null || model.Session == IntPtr.Zero) return;
            Api<ReleaseFn>(I_ReleaseSession)(model.Session);
            model.Session = IntPtr.Zero;
        }

        public void Dispose()
        {
            if (api != IntPtr.Zero)
            {
                if (runOptions != IntPtr.Zero) { Api<ReleaseFn>(I_ReleaseRunOptions)(runOptions); runOptions = IntPtr.Zero; }
                if (CpuMemInfo != IntPtr.Zero) { Api<ReleaseFn>(I_ReleaseMemoryInfo)(CpuMemInfo); CpuMemInfo = IntPtr.Zero; }
                if (Env != IntPtr.Zero) { Api<ReleaseFn>(I_ReleaseEnv)(Env); Env = IntPtr.Zero; }
                api = IntPtr.Zero;
            }
            if (module != IntPtr.Zero) { FreeLibrary(module); module = IntPtr.Zero; }
        }

        static T Fn<T>(IntPtr p) where T : class { return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T)); }
        T Api<T>(int index) where T : class { return Fn<T>(Marshal.ReadIntPtr(api, index * IntPtr.Size)); }

        void Check(IntPtr status)
        {
            if (status == IntPtr.Zero) return;
            string msg = PtrToUtf8(getErrorMessage(status));
            releaseStatus(status);
            throw new Exception("onnxruntime：" + msg);
        }

        // ORT 的字串是 UTF-8（路徑含中文時，用 ANSI 解會變亂碼）
        public static string PtrToUtf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int len = 0;
            while (Marshal.ReadByte(p, len) != 0) len++;
            byte[] b = new byte[len];
            Marshal.Copy(p, b, 0, len);
            return Encoding.UTF8.GetString(b);
        }

        public OrtModel Load(string modelPath, int threads)
        {
            IntPtr opts;
            Check(Api<OutPtrFn>(I_CreateSessionOptions)(out opts));
            try
            {
                Check(Api<PtrIntFn>(I_SetIntraOp)(opts, threads));
                Check(Api<PtrIntFn>(I_SetInterOp)(opts, 1));
                Check(Api<PtrIntFn>(I_SetGraphOpt)(opts, 99 /* ORT_ENABLE_ALL */));
                IntPtr session;
                Check(Api<CreateSessionFn>(I_CreateSession)(Env, modelPath, opts, out session));
                try
                {
                    OrtModel m = new OrtModel();
                    m.Session = session;
                    m.InputName = GetName(session, true);
                    m.OutputName = GetName(session, false);
                    return m;
                }
                catch
                {
                    Api<ReleaseFn>(I_ReleaseSession)(session);
                    throw;
                }
            }
            finally
            {
                Api<ReleaseFn>(I_ReleaseSessionOptions)(opts);
            }
        }

        string GetName(IntPtr session, bool input)
        {
            UIntPtr count;
            Check(Api<PtrOutSizeFn>(input ? I_SessionGetInputCount : I_SessionGetOutputCount)(session, out count));
            if (count.ToUInt64() != 1) throw new Exception("模型的" + (input ? "輸入" : "輸出") + "數量不是 1");
            IntPtr namePtr;
            Check(Api<GetNameFn>(input ? I_SessionGetInputName : I_SessionGetOutputName)(session, UIntPtr.Zero, Allocator, out namePtr));
            string name = PtrToUtf8(namePtr);
            Check(Api<AllocatorFreeFn>(I_AllocatorFree)(Allocator, namePtr));
            return name;
        }

        static IntPtr AllocUtf8(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
            IntPtr p = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            return p;
        }

        // 跑一次推論：輸入一個 float 張量，回傳輸出張量（呼叫端要 Release）
        public OrtOutput Run(OrtModel model, float[] input, long[] shape)
        {
            GCHandle pin = GCHandle.Alloc(input, GCHandleType.Pinned);
            IntPtr inValue = IntPtr.Zero;
            IntPtr inName = IntPtr.Zero;
            IntPtr outName = IntPtr.Zero;
            try
            {
                inName = AllocUtf8(model.InputName);
                outName = AllocUtf8(model.OutputName);
                Check(Api<CreateTensorFn>(I_CreateTensorWithData)(CpuMemInfo, pin.AddrOfPinnedObject(), new UIntPtr((ulong)input.Length * 4),
                    shape, new UIntPtr((ulong)shape.Length), 1 /* FLOAT */, out inValue));
                IntPtr[] outputs = new IntPtr[1];
                Check(Api<RunFn>(I_Run)(model.Session, runOptions, new IntPtr[] { inName }, new IntPtr[] { inValue }, new UIntPtr(1),
                    new IntPtr[] { outName }, new UIntPtr(1), outputs));

                OrtOutput result = new OrtOutput();
                result.Value = outputs[0];
                result.ReleaseValue = Api<ReleaseFn>(I_ReleaseValue);
                try
                {
                IntPtr info;
                Check(Api<PtrOutPtrFn>(I_GetTensorTypeAndShape)(outputs[0], out info));
                try
                {
                    UIntPtr dimCount;
                    Check(Api<PtrOutSizeFn>(I_GetDimensionsCount)(info, out dimCount));
                    long[] dims = new long[(int)dimCount.ToUInt64()];
                    Check(Api<GetDimsFn>(I_GetDimensions)(info, dims, dimCount));
                    result.Shape = dims;
                }
                finally
                {
                    Api<ReleaseFn>(I_ReleaseTensorTypeAndShapeInfo)(info);
                }
                IntPtr data;
                Check(Api<PtrOutPtrFn>(I_GetTensorMutableData)(outputs[0], out data));
                result.Data = data;
                return result;
                }
                catch
                {
                    result.Dispose(); // 讀輸出失敗也要釋放
                    throw;
                }
            }
            finally
            {
                if (inValue != IntPtr.Zero) Api<ReleaseFn>(I_ReleaseValue)(inValue);
                if (inName != IntPtr.Zero) Marshal.FreeHGlobal(inName);
                if (outName != IntPtr.Zero) Marshal.FreeHGlobal(outName);
                pin.Free();
            }
        }
    }

    sealed class OrtModel
    {
        public IntPtr Session;
        public string InputName;
        public string OutputName;
    }

    sealed class OrtOutput : IDisposable
    {
        public IntPtr Value;
        public IntPtr Data;
        public long[] Shape;
        public Ort.ReleaseFn ReleaseValue;
        public void Dispose()
        {
            if (Value != IntPtr.Zero) { ReleaseValue(Value); Value = IntPtr.Zero; }
        }
    }

    // 簡單的 BGR 影像（和 OpenCV 讀進來的順序相同）
    sealed class BgrImage
    {
        public int W, H;
        public byte[] Px; // H*W*3，順序 B,G,R

        public BgrImage(int w, int h) { W = w; H = h; Px = new byte[w * h * 3]; }

        public static BgrImage FromBitmap(Bitmap bmp)
        {
            BgrImage img = new BgrImage(bmp.Width, bmp.Height);
            Rectangle r = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData bd = bmp.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] row = new byte[bd.Stride];
                for (int y = 0; y < bmp.Height; y++)
                {
                    Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), row, 0, bd.Stride);
                    int o = y * img.W * 3;
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        img.Px[o + x * 3] = row[x * 4];         // B
                        img.Px[o + x * 3 + 1] = row[x * 4 + 1]; // G
                        img.Px[o + x * 3 + 2] = row[x * 4 + 2]; // R
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }
            return img;
        }

        // 雙線性縮放（同 OpenCV INTER_LINEAR 的取樣方式）
        public BgrImage Resize(int nw, int nh)
        {
            BgrImage dst = new BgrImage(nw, nh);
            if (nw == W && nh == H) { Buffer.BlockCopy(Px, 0, dst.Px, 0, Px.Length); return dst; }
            int[] x0 = new int[nw], x1 = new int[nw]; float[] ax = new float[nw];
            for (int x = 0; x < nw; x++)
            {
                double fx = (x + 0.5) * W / nw - 0.5;
                int ix = (int)Math.Floor(fx); float a = (float)(fx - ix);
                if (ix < 0) { ix = 0; a = 0; }
                if (ix >= W - 1) { ix = W - 1; a = 0; }
                x0[x] = ix; x1[x] = Math.Min(ix + 1, W - 1); ax[x] = a;
            }
            for (int y = 0; y < nh; y++)
            {
                double fy = (y + 0.5) * H / nh - 0.5;
                int iy = (int)Math.Floor(fy); float b = (float)(fy - iy);
                if (iy < 0) { iy = 0; b = 0; }
                if (iy >= H - 1) { iy = H - 1; b = 0; }
                int iy1 = Math.Min(iy + 1, H - 1);
                int r0 = iy * W * 3, r1 = iy1 * W * 3, ro = y * nw * 3;
                for (int x = 0; x < nw; x++)
                {
                    int p00 = r0 + x0[x] * 3, p01 = r0 + x1[x] * 3, p10 = r1 + x0[x] * 3, p11 = r1 + x1[x] * 3;
                    float a = ax[x];
                    for (int c = 0; c < 3; c++)
                    {
                        float top = Px[p00 + c] + (Px[p01 + c] - Px[p00 + c]) * a;
                        float bot = Px[p10 + c] + (Px[p11 + c] - Px[p10 + c]) * a;
                        int v = (int)Math.Round(top + (bot - top) * b);
                        dst.Px[ro + x * 3 + c] = (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));
                    }
                }
            }
            return dst;
        }

        public BgrImage Crop(int x, int y, int w, int h)
        {
            BgrImage dst = new BgrImage(w, h);
            for (int j = 0; j < h; j++)
            {
                int sy = Math.Min(Math.Max(y + j, 0), H - 1);
                for (int i = 0; i < w; i++)
                {
                    int sx = Math.Min(Math.Max(x + i, 0), W - 1);
                    int s = (sy * W + sx) * 3, d = (j * w + i) * 3;
                    dst.Px[d] = Px[s]; dst.Px[d + 1] = Px[s + 1]; dst.Px[d + 2] = Px[s + 2];
                }
            }
            return dst;
        }

        public BgrImage PadVertical(int pad)
        {
            BgrImage dst = new BgrImage(W, H + pad * 2); // 補黑邊
            Buffer.BlockCopy(Px, 0, dst.Px, pad * W * 3, Px.Length);
            return dst;
        }
    }

    sealed class TextBox
    {
        public int X0, Y0, X1, Y1;
        public string Text;
        public float Score;
    }

    sealed class RapidEngine : IDisposable
    {
        readonly object runLock = new object();
        Ort ort;
        OrtModel det, rec;
        string[] chars; // 0＝blank、最後一個＝空白

        public void Dispose()
        {
            if (ort == null) return;
            ort.ReleaseModel(rec);
            ort.ReleaseModel(det);
            ort.Dispose();
            ort = null;
        }

        public string Info = "";

        // 測速用：各階段累計的 Stopwatch ticks（偵測前處理、偵測模型、偵測後處理、辨識前處理、辨識模型、解碼）
        public static readonly long[] Prof = new long[6];
        static void Tick(int i, ref long t) { long now = Stopwatch.GetTimestamp(); Prof[i] += now - t; t = now; }

        // 照 RapidOCR 預設值；偵測尺寸規則見檔頭說明
        public static int DetLimitSide = 2000; // 偵測前最長邊上限（大於這個才縮）
        const double MaxUpscale = 3.0;
        const float DetThresh = 0.3f, DetBoxThresh = 0.5f, DetUnclipRatio = 1.6f;
        const int MinSideLen = 30, MaxSideLen = 2000, PadMinHeight = 30, PadWidthHeightRatio = 8;
        const int RecH = 48, RecW = 320, RecBatch = 6, RecWidthBudget = 6 * 1280;
        const float TextScore = 0.5f;

        public static RapidEngine Load(string dir, int threads)
        {
            if (IntPtr.Size != 8) throw new Exception("需要 64 位元執行");
            RapidEngine e = new RapidEngine();
            try
            {
                e.ort = new Ort(Path.Combine(dir, "onnxruntime.dll"));
                e.det = e.ort.Load(Path.Combine(dir, "det.onnx"), threads);
                e.rec = e.ort.Load(Path.Combine(dir, "rec.onnx"), threads);
                string raw = Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir, "rec_dict.txt")));
                if (raw.Length > 0 && raw[0] == '\uFEFF') raw = raw.Substring(1);         // 被存成有 BOM
                List<string> lines = new List<string>(raw.Split('\n'));
                for (int i = 0; i < lines.Count; i++) lines[i] = lines[i].TrimEnd('\r');   // 被轉成 CRLF
                if (lines.Count > 0 && lines[lines.Count - 1].Length == 0) lines.RemoveAt(lines.Count - 1);
                string[] dict = lines.ToArray();
                e.chars = new string[dict.Length + 2];
                e.chars[0] = "";
                Array.Copy(dict, 0, e.chars, 1, dict.Length);
                e.chars[dict.Length + 1] = " ";
                e.Info = "RapidOCR PP-OCRv6 small（" + threads + " 執行緒、字典 " + dict.Length + " 字）";
                return e;
            }
            catch
            {
                e.Dispose();
                throw;
            }
        }

        // 辨識一張圖，回傳由上到下的文字行（同一行的多個片段用空白接起來）
        public List<string> Recognize(BgrImage src)
        {
            // 1. 尺寸限制（同 resize_image_within_bounds）
            BgrImage img = src;
            if (Math.Max(img.W, img.H) > MaxSideLen)
            {
                double r = (double)MaxSideLen / Math.Max(img.W, img.H);
                img = img.Resize(Math.Max(1, (int)(img.W * r)), Math.Max(1, (int)(img.H * r)));
            }
            if (Math.Min(img.W, img.H) < MinSideLen)
            {
                double r = Math.Min(MaxUpscale, (double)MinSideLen / Math.Min(img.W, img.H));
                if (Math.Max(img.W, img.H) * r > MaxSideLen) r = Math.Max(1.0, (double)MaxSideLen / Math.Max(img.W, img.H));
                img = img.Resize(Math.Max(1, (int)(img.W * r)), Math.Max(1, (int)(img.H * r)));
            }
            // 2. 扁長圖上下補黑邊（同 apply_vertical_padding）
            if (img.H <= PadMinHeight || (double)img.W / img.H > PadWidthHeightRatio)
            {
                int newH = Math.Max(img.W / PadWidthHeightRatio, PadMinHeight) * 2;
                int pad = Math.Abs(newH - img.H) / 2;
                img = img.PadVertical(pad);
            }

            lock (runLock)
            {
                List<TextBox> boxes = Detect(img);
                if (boxes.Count == 0) return new List<string>();
                RecognizeBoxes(img, boxes);

                List<TextBox> kept = new List<TextBox>();
                foreach (TextBox b in boxes) if (b.Score >= TextScore && b.Text.Trim().Length > 0) kept.Add(b);
                return GroupLines(kept);
            }
        }

        List<TextBox> Detect(BgrImage img)
        {
            double ratio = Math.Max(img.W, img.H) > DetLimitSide ? (double)DetLimitSide / Math.Max(img.W, img.H) : 1.0;
            // 取整到 32 的倍數（模型需要）；Python round＝四捨六入五成雙，同 C# Math.Round 預設
            int rw = Math.Max(32, (int)(Math.Round((int)(img.W * ratio) / 32.0) * 32));
            int rh = Math.Max(32, (int)(Math.Round((int)(img.H * ratio) / 32.0) * 32));
            if (rw <= 0 || rh <= 0) return new List<TextBox>();
            long tp = Stopwatch.GetTimestamp();
            BgrImage rs = img.Resize(rw, rh);

            float[] input = new float[3 * rw * rh];
            int plane = rw * rh;
            for (int i = 0; i < plane; i++)
                for (int c = 0; c < 3; c++)
                    input[c * plane + i] = (rs.Px[i * 3 + c] / 255f - 0.5f) / 0.5f;

            float[] pred;
            int ph, pw;
            Tick(0, ref tp);
            using (OrtOutput o = ort.Run(det, input, new long[] { 1, 3, rh, rw }))
            {
                ph = (int)o.Shape[2]; pw = (int)o.Shape[3];
                pred = new float[ph * pw];
                Marshal.Copy(o.Data, pred, 0, pred.Length);
            }
            Tick(1, ref tp);

            // DB 後處理：二值化 → 2x2 膨脹 → 連通區塊 → 分數過濾 → 外擴
            byte[] mask = new byte[ph * pw];
            for (int i = 0; i < mask.Length; i++) mask[i] = (byte)(pred[i] > DetThresh ? 1 : 0);
            byte[] dil = new byte[mask.Length];
            for (int y = 0; y < ph; y++)
                for (int x = 0; x < pw; x++)
                {
                    int i = y * pw + x;
                    bool on = mask[i] == 1 || (x > 0 && mask[i - 1] == 1) || (y > 0 && mask[i - pw] == 1) || (x > 0 && y > 0 && mask[i - pw - 1] == 1);
                    dil[i] = (byte)(on ? 1 : 0);
                }

            List<TextBox> result = new List<TextBox>();
            int[] stack = new int[ph * pw];
            for (int start = 0; start < dil.Length && result.Count < 1000; start++)
            {
                if (dil[start] != 1) continue;
                int sp = 0; stack[sp++] = start; dil[start] = 2;
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
                while (sp > 0)
                {
                    int p = stack[--sp];
                    int px = p % pw, py = p / pw;
                    if (px < x0) x0 = px; if (px > x1) x1 = px;
                    if (py < y0) y0 = py; if (py > y1) y1 = py;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int ny = py + dy;
                        if (ny < 0 || ny >= ph) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int nx = px + dx;
                            if (nx < 0 || nx >= pw) continue;
                            int q = ny * pw + nx;
                            if (dil[q] == 1) { dil[q] = 2; stack[sp++] = q; }
                        }
                    }
                }
                int bw = x1 - x0, bh = y1 - y0;
                if (Math.Min(bw, bh) < 3) continue;

                double sum = 0;
                for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) sum += pred[y * pw + x];
                float score = (float)(sum / ((bw + 1) * (bh + 1)));
                if (score < DetBoxThresh) continue;

                double d = (double)bw * bh * DetUnclipRatio / (2.0 * (bw + bh));
                double ex0 = x0 - d, ey0 = y0 - d, ex1 = x1 + d, ey1 = y1 + d;
                if (Math.Min(ex1 - ex0, ey1 - ey0) < 5) continue;

                TextBox tb = new TextBox();
                tb.X0 = Clamp((int)Math.Round(ex0 / pw * img.W), 0, img.W - 1);
                tb.X1 = Clamp((int)Math.Round(ex1 / pw * img.W), 0, img.W - 1);
                tb.Y0 = Clamp((int)Math.Round(ey0 / ph * img.H), 0, img.H - 1);
                tb.Y1 = Clamp((int)Math.Round(ey1 / ph * img.H), 0, img.H - 1);
                if (tb.X1 - tb.X0 <= 3 || tb.Y1 - tb.Y0 <= 3) continue;
                result.Add(tb);
            }

            // 排序：先依上緣由上到下，上緣相差不到 10 px 視為同一行，再由左到右（同 sorted_boxes）
            result.Sort(delegate(TextBox a, TextBox b) { return a.Y0.CompareTo(b.Y0); });
            int[] lineId = new int[result.Count];
            for (int i = 1; i < result.Count; i++) lineId[i] = lineId[i - 1] + (result[i].Y0 - result[i - 1].Y0 >= 10 ? 1 : 0);
            List<int> order = new List<int>();
            for (int i = 0; i < result.Count; i++) order.Add(i);
            order.Sort(delegate(int a, int b)
            {
                int c = lineId[a].CompareTo(lineId[b]);
                if (c != 0) return c;
                c = result[a].X0.CompareTo(result[b].X0);
                return c != 0 ? c : a.CompareTo(b);
            });
            List<TextBox> sorted = new List<TextBox>();
            foreach (int i in order) sorted.Add(result[i]);
            Tick(2, ref tp);
            return sorted;
        }

        static int Clamp(int v, int lo, int hi) { return v < lo ? lo : (v > hi ? hi : v); }

        void RecognizeBoxes(BgrImage img, List<TextBox> boxes)
        {
            long tp = Stopwatch.GetTimestamp();
            List<BgrImage> crops = new List<BgrImage>();
            foreach (TextBox b in boxes)
            {
                // 螢幕文字都是橫的：不像原版那樣把「高大於寬」的框轉 90 度（單獨一個數字的小框會被轉錯）
                crops.Add(img.Crop(b.X0, b.Y0, b.X1 - b.X0, b.Y1 - b.Y0));
            }
            List<int> idx = new List<int>();
            for (int i = 0; i < crops.Count; i++) idx.Add(i);
            idx.Sort(delegate(int a, int b) { return ((double)crops[a].W / crops[a].H).CompareTo((double)crops[b].W / crops[b].H); });

            int classes = chars.Length;
            float[] row = new float[classes];
            int beg = 0;
            while (beg < idx.Count)
            {
                // 一批最多 6 個框，而且「框數 × 批內最寬」不超過預算，避免很長的行一次吃掉幾百 MB 記憶體
                double maxRatio = (double)RecW / RecH;
                int end = beg;
                while (end < idx.Count && end - beg < RecBatch)
                {
                    double r2 = Math.Max(maxRatio, (double)crops[idx[end]].W / crops[idx[end]].H);
                    if (end > beg && (end - beg + 1) * r2 * RecH > RecWidthBudget) break;
                    maxRatio = r2;
                    end++;
                }
                int imgW = (int)(RecH * maxRatio);
                int n = end - beg;
                float[] input = new float[n * 3 * RecH * imgW]; // 右側補 0（正規化後的 0）
                for (int k = 0; k < n; k++)
                {
                    BgrImage c = crops[idx[beg + k]];
                    double r = (double)c.W / c.H;
                    int rw = (int)Math.Ceiling(RecH * r) > imgW ? imgW : (int)Math.Ceiling(RecH * r);
                    BgrImage rs = c.Resize(rw, RecH);
                    int baseOff = k * 3 * RecH * imgW;
                    for (int ch = 0; ch < 3; ch++)
                        for (int y = 0; y < RecH; y++)
                            for (int x = 0; x < rw; x++)
                                input[baseOff + (ch * RecH + y) * imgW + x] = (rs.Px[(y * rw + x) * 3 + ch] / 255f - 0.5f) / 0.5f;
                }

                Tick(3, ref tp);
                using (OrtOutput o = ort.Run(rec, input, new long[] { n, 3, RecH, imgW }))
                {
                    Tick(4, ref tp);
                    int steps = (int)o.Shape[1];
                    int outClasses = (int)o.Shape[2];
                    if (outClasses != classes) throw new Exception("字典字數（" + classes + "）和模型輸出（" + outClasses + "）不符");
                    for (int k = 0; k < n; k++)
                    {
                        StringBuilder sb = new StringBuilder();
                        double confSum = 0; int confN = 0;
                        int prev = -1;
                        for (int t = 0; t < steps; t++)
                        {
                            long off = ((long)k * steps + t) * classes * 4;
                            Marshal.Copy(new IntPtr(o.Data.ToInt64() + off), row, 0, classes);
                            int best = 0; float bestP = row[0];
                            for (int ci = 1; ci < classes; ci++) if (row[ci] > bestP) { bestP = row[ci]; best = ci; }
                            if (best != prev && best != 0)
                            {
                                sb.Append(chars[best]);
                                confSum += bestP; confN++;
                            }
                            prev = best;
                        }
                        TextBox tb = boxes[idx[beg + k]];
                        tb.Text = sb.ToString();
                        tb.Score = confN > 0 ? (float)(confSum / confN) : 0f;
                    }
                }
                Tick(5, ref tp);
                beg = end;
            }
        }

        // 同一行的片段接起來：依中心高度分行，行內由左到右，片段之間補一個空白
        static List<string> GroupLines(List<TextBox> boxes)
        {
            List<TextBox> items = new List<TextBox>(boxes);
            items.Sort(delegate(TextBox a, TextBox b) { return (a.Y0 + a.Y1).CompareTo(b.Y0 + b.Y1); });
            List<float> mids = new List<float>();
            List<List<TextBox>> lines = new List<List<TextBox>>();
            foreach (TextBox b in items)
            {
                float mid = (b.Y0 + b.Y1) / 2f;
                if (lines.Count > 0 && Math.Abs(mid - mids[mids.Count - 1]) < (b.Y1 - b.Y0) * 0.5f)
                    lines[lines.Count - 1].Add(b);
                else
                {
                    lines.Add(new List<TextBox>(new TextBox[] { b }));
                    mids.Add(mid);
                }
            }
            List<string> outLines = new List<string>();
            foreach (List<TextBox> line in lines)
            {
                line.Sort(delegate(TextBox a, TextBox b) { return a.X0.CompareTo(b.X0); });
                StringBuilder sb = new StringBuilder();
                foreach (TextBox b in line)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(b.Text);
                }
                outLines.Add(sb.ToString());
            }
            return outLines;
        }
    }
}
