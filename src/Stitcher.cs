// 滾動長截圖的拼接核心（不碰螢幕、不碰視窗，只吃像素陣列，方便單獨測試）
//
// 做法（自己寫的）：
//   1. 每張畫面切成「格子」：每一列再橫切成 8 段，每段算雜湊值（精確比對用）和亮度輪廓（近似比對用）。
//   2. 先找「固定不動的格子」：跟上一張同位置完全相同的格子＝標題列、頁尾、浮動視窗、聊天按鈕、捲軸……
//      這些不拿來比對（它們不會跟著捲，拿來比只會把位移拉向 0）。
//   3. 找位移 dy：新畫面第 r 列 ＝ 舊畫面第 r+dy 列，在整個重疊區逐格比對，對上的比例最高者勝。
//      - 先用雜湊精確比對（大部分程式捲動時像素是整塊平移，完全一樣）。
//      - 對不上才用亮度輪廓近似比對（顯示比例 125%／150% 時文字可能重新描邊，像素有微小差異）。
//   4. 單色格子（空白處）可以跟任何空白對上，不算分，避免在空白處接錯。
//   5. 重複內容（一模一樣的表格列）會讓好幾個位移都對得上：選最接近「上一次步距」的那個。
//   6. 上下整列固定的區塊（標題列、頁尾）第一次捲動時偵測，長圖裡只在最上面／最下面出現一次。
//   7. 捲太快（重疊太少）或往回捲：這張不用，繼續拿「上一張被採用的畫面」當基準，
//      使用者往回捲一點就能接回去，不必重來。
using System;
using System.Collections.Generic;

namespace QuickOCR
{
    // 一張畫面：ARGB 像素，一列接一列
    sealed class Frame
    {
        public int W, H;
        public int[] Px;
        public Frame(int w, int h, int[] px) { W = w; H = h; Px = px; }
    }

    enum StitchStatus { First, Appended, NoChange, Lost, Backward }

    sealed class StitchResult
    {
        public StitchStatus Status;
        public int Dy;            // 這張比上一張往上移了幾列
        public bool Ambiguous;    // 有好幾個位移都對得上（重複內容），用預估值挑的
        public bool Approximate;  // 用亮度輪廓近似比對接上的
        public double Score;      // 對上的格子比例
    }

    sealed class ScrollStitcher
    {
        // 比對時略過的左右寬度（捲軸會一直變）
        public int IgnoreLeft = 0, IgnoreRight = 24;
        public int MinOverlap = 24;          // 至少要重疊這麼多列才算接得上
        public int MaxHeight = 40000;        // 長圖高度上限（記憶體）
        const long MaxPixels = 32L * 1024 * 1024; // 總像素上限（避免寬螢幕耗盡記憶體）
        public int PredictDy;                // 自動捲動時可給預估位移；0＝用上一次的位移
        public string LastDebug = "";        // 最後一次比對的最佳候選（除錯用，只有數字）

        const int Strips = 8;                // 每列切幾段
        const int BinsPerStrip = 8;          // 每段的亮度輪廓有幾格
        const double Accept = 0.75;          // 有資訊的格子至少這個比例對上，才算接上（錯的位移實測多在 0.4 以下）
        const int SameTol = 1;               // 「同一格沒變」：平均亮度差（0–255）不超過這個
        const int CellTol = 4;               // 近似比對時「這格對上」：平均亮度差不超過這個
        const int MinInfoCells = 16;         // 重疊區至少要有幾格「不是單色、不是固定物」才敢下判斷
        const double MovingMin = 0.03;       // 會動的格子少於 3%＝當作沒捲動（例如只有游標停留變色）

        int w, h;
        Frame first, last;
        CellSig lastSig;
        int header = -1, footer = -1;        // 固定不動的上下整列高度（-1＝還沒偵測）
        readonly List<int[]> chunks = new List<int[]>();
        int appendedRows;
        int lastDy;
        bool limitReached;

        public Frame LastFrame { get { return last; } }
        public int FrameCount { get; private set; }
        public int Header { get { return header; } }
        public int Footer { get { return footer; } }
        public int TotalHeight
        {
            get
            {
                if (first == null) return 0;
                int f = footer < 0 ? 0 : footer;
                return (h - f) + appendedRows + f;
            }
        }
        public bool Full
        {
            get
            {
                return limitReached || TotalHeight >= MaxHeight || (long)w * TotalHeight >= MaxPixels;
            }
        }

        public StitchResult Add(Frame f)
        {
            StitchResult res = new StitchResult();
            if (first == null)
            {
                if (f.W <= 0 || f.H <= 0 || f.H > MaxHeight || (long)f.W * f.H > MaxPixels)
                    throw new ArgumentException("截圖範圍超過記憶體預算");
                w = f.W; h = f.H;
                first = f; last = f;
                lastSig = CellSig.Of(f, IgnoreLeft, IgnoreRight);
                FrameCount = 1;
                res.Status = StitchStatus.First;
                return res;
            }
            if (f.W != w || f.H != h) throw new ArgumentException("畫面大小不一致");

            CellSig cur = CellSig.Of(f, IgnoreLeft, IgnoreRight);

            // 固定不動的格子；會動的太少＝沒捲動
            bool[] still = new bool[h * Strips];
            int informative = 0, moving = 0;
            for (int i = 0; i < still.Length; i++)
            {
                still[i] = SameCell(cur, lastSig, i);
                if (cur.Flat[i] && lastSig.Flat[i]) continue;
                informative++;
                if (!still[i]) moving++;
            }
            if (moving < Math.Max(MinInfoCells, (int)(informative * MovingMin))) { res.Status = StitchStatus.NoChange; return res; }

            int top = header, bot = footer;
            if (top < 0)
            {
                // 還沒定上下固定區：找頂端／底端「整列都沒動」的列；剩餘區域不足比對就不拼
                top = 0;
                while (top < h && RowStill(still, top)) top++;
                bot = 0;
                while (bot < h - top && RowStill(still, h - 1 - bot)) bot++;
                if (h - top - bot <= MinOverlap)
                {
                    res.Status = StitchStatus.Lost;
                    return res;
                }
            }

            Match m = FindOffset(lastSig, cur, still, top, h - bot);
            if (m == null) { res.Status = StitchStatus.Lost; return res; }
            res.Score = m.Score; res.Ambiguous = m.Ambiguous; res.Approximate = m.Approximate;
            if (m.Ambiguous) { res.Status = StitchStatus.Lost; return res; }
            if (m.Dy == 0) { res.Status = StitchStatus.NoChange; return res; }
            if (m.Dy < 0) { res.Status = StitchStatus.Backward; res.Dy = m.Dy; return res; }

            long nextHeight = (long)TotalHeight + m.Dy;
            if (nextHeight > MaxHeight || (long)w * nextHeight > MaxPixels)
            {
                limitReached = true;
                res.Status = StitchStatus.NoChange;
                return res;
            }

            if (header < 0) { header = top; footer = bot; }
            int bodyBot = h - footer;
            int[] rows = new int[m.Dy * w];
            Array.Copy(f.Px, (bodyBot - m.Dy) * w, rows, 0, rows.Length);
            chunks.Add(rows);
            appendedRows += m.Dy;
            lastDy = m.Dy;
            last = f; lastSig = cur;
            FrameCount++;
            res.Status = StitchStatus.Appended;
            res.Dy = m.Dy;
            return res;
        }

        // 組出整張長圖：第一張（去掉底部固定區）＋每次新增的列＋最後一張的底部固定區
        public Frame Result()
        {
            if (first == null) return null;
            int f = footer < 0 ? 0 : footer;
            int total = TotalHeight;
            int[] px = new int[w * total];
            int y = 0;
            Array.Copy(first.Px, 0, px, 0, (h - f) * w); y += h - f;
            foreach (int[] c in chunks) { Array.Copy(c, 0, px, y * w, c.Length); y += c.Length / w; }
            Array.Copy(last.Px, (h - f) * w, px, y * w, f * w);
            return new Frame(w, total, px);
        }

        sealed class Match
        {
            public int Dy;
            public double Score;
            public bool Ambiguous, Approximate;
        }

        static bool RowStill(bool[] still, int y)
        {
            for (int k = 0; k < Strips; k++) if (!still[y * Strips + k]) return false;
            return true;
        }

        // 在 [bodyTop, bodyBot) 之間找位移：新畫面第 r 列 ＝ 舊畫面第 r+dy 列
        // dy > 0 往下捲、dy < 0 往上捲
        Match FindOffset(CellSig prev, CellSig cur, bool[] still, int bodyTop, int bodyBot)
        {
            int bodyH = bodyBot - bodyTop;
            // 重疊太少容易對錯；這裡放寬到 30%，手動捲動比較不會一直「捲太快」
            int maxDy = Math.Min(bodyH - MinOverlap, bodyH * 7 / 10);
            if (maxDy < 1) return null;
            int predict = PredictDy > 0 ? PredictDy : lastDy;

            for (int pass = 0; pass < 2; pass++)
            {
                bool approx = pass == 1;
                double[] scores = new double[2 * maxDy + 1];
                for (int dy = -maxDy; dy <= maxDy; dy++)
                    scores[dy + maxDy] = dy == 0 ? double.NegativeInfinity : Score(prev, cur, still, bodyTop, bodyBot, dy, approx);
                Match m = Pick(scores, maxDy, predict);
                LastDebug = (approx ? "approx" : "exact") + (m == null ? " none" : " best dy=" + m.Dy + " score=" + m.Score.ToString("0.000"));
                if (m != null && m.Score >= Accept) { m.Approximate = approx; return m; }
            }
            return null;
        }

        // 挑最高分；跟最高分幾乎一樣的位移有好幾個時（重複內容），挑最接近預估的
        static Match Pick(double[] scores, int maxDy, int predict)
        {
            double best = double.NegativeInfinity;
            for (int i = 0; i < scores.Length; i++) if (scores[i] > best) best = scores[i];
            if (double.IsNegativeInfinity(best)) return null;
            const double tol = 0.005;
            int chosen = int.MinValue, ties = 0;
            for (int i = 0; i < scores.Length; i++)
            {
                if (scores[i] < best - tol) continue;
                int dy = i - maxDy;
                // 近似比對時，相鄰一兩列本來就分數接近，不算「重複內容」
                if (chosen != int.MinValue && Math.Abs(dy - chosen) > 2) ties++;
                if (chosen == int.MinValue || Closer(dy, chosen, predict, scores[i], scores[chosen + maxDy]))
                    chosen = dy;
            }
            Match m = new Match();
            m.Dy = chosen;
            m.Score = scores[chosen + maxDy];
            m.Ambiguous = ties > 0;
            return m;
        }

        // 分數幾乎一樣時的取捨：最接近預估；沒有預估就選位移小的（重疊多）；再不行看分數
        static bool Closer(int dy, int other, int predict, double sDy, double sOther)
        {
            if (predict > 0)
            {
                int a = Math.Abs(dy - predict), b = Math.Abs(other - predict);
                if (a != b) return a < b;
            }
            else if (Math.Abs(dy) != Math.Abs(other)) return Math.Abs(dy) < Math.Abs(other);
            return sDy > sOther;
        }

        // 同時算兩種分數，取高的：
        //   全部格子都算：重複表格區正確（重複內容在原位看起來「沒動」，但它其實有跟著捲）
        //   排除固定物：浮動視窗、聊天按鈕蓋住內容時正確
        static double Score(CellSig prev, CellSig cur, bool[] still, int bodyTop, int bodyBot, int dy, bool approx)
        {
            int matchAll = 0, totalAll = 0, match = 0, total = 0, candidates = 0;
            int r0 = Math.Max(bodyTop, bodyTop - dy), r1 = Math.Min(bodyBot, bodyBot - dy);
            for (int r = r0; r < r1; r++)
            {
                int ci = r * Strips, pi = (r + dy) * Strips;
                for (int k = 0; k < Strips; k++, ci++, pi++)
                {
                    if (cur.Flat[ci] && prev.Flat[pi]) continue;
                    bool ok = approx ? CellDiff(cur, ci, prev, pi) <= CellTol : cur.Hash[ci] == prev.Hash[pi];
                    totalAll++;
                    if (ok) matchAll++;
                    if (still[ci]) continue;      // 新畫面這格是固定物
                    candidates++;
                    if (still[pi]) continue;      // 對到舊畫面的固定物
                    total++;
                    if (ok) match++;
                }
            }
            double all = totalAll < MinInfoCells ? double.NegativeInfinity : (double)matchAll / totalAll;
            // 大部分格子都對到舊畫面的固定物＝只剩零星幾格在比，分數不可信
            double ex = (total < MinInfoCells || total * 2 < candidates) ? double.NegativeInfinity : (double)match / total;
            return Math.Max(all, ex);
        }

        static bool SameCell(CellSig a, CellSig b, int i)
        {
            return a.Hash[i] == b.Hash[i] || CellDiff(a, i, b, i) <= SameTol;
        }

        // 兩格的平均亮度差（0–255）
        static int CellDiff(CellSig a, int i, CellSig b, int j)
        {
            int s = 0, oa = i * BinsPerStrip, ob = j * BinsPerStrip;
            for (int k = 0; k < BinsPerStrip; k++) s += Math.Abs(a.Prof[oa + k] - b.Prof[ob + k]);
            return s / BinsPerStrip;
        }

        // 每一格的指紋（格子編號＝列 × Strips ＋段）
        sealed class CellSig
        {
            public ulong[] Hash;
            public bool[] Flat;
            public byte[] Prof;

            public static CellSig Of(Frame f, int ignoreLeft, int ignoreRight)
            {
                int x0 = Math.Min(ignoreLeft, f.W - 1);
                int x1 = Math.Max(x0 + Strips * BinsPerStrip, f.W - ignoreRight);
                x1 = Math.Min(x1, f.W);
                int span = x1 - x0;
                int bins = Strips * BinsPerStrip;
                CellSig s = new CellSig();
                s.Hash = new ulong[f.H * Strips];
                s.Flat = new bool[f.H * Strips];
                s.Prof = new byte[f.H * bins];
                int[] sum = new int[bins], cnt = new int[bins];
                for (int y = 0; y < f.H; y++)
                {
                    int row = y * f.W;
                    Array.Clear(sum, 0, bins); Array.Clear(cnt, 0, bins);
                    for (int k = 0; k < Strips; k++)
                    {
                        int sx0 = x0 + span * k / Strips, sx1 = x0 + span * (k + 1) / Strips;
                        ulong hash = 14695981039346656037UL;
                        int firstPx = f.Px[row + sx0] & 0xFFFFFF;
                        bool flat = true;
                        for (int x = sx0; x < sx1; x++)
                        {
                            int c = f.Px[row + x] & 0xFFFFFF;
                            hash = (hash ^ (uint)c) * 1099511628211UL;
                            if (c != firstPx) flat = false;
                            int lum = (((c >> 16) & 255) * 77 + ((c >> 8) & 255) * 150 + (c & 255) * 29) >> 8;
                            int bin = (x - x0) * bins / span;
                            sum[bin] += lum; cnt[bin]++;
                        }
                        s.Hash[y * Strips + k] = hash;
                        s.Flat[y * Strips + k] = flat;
                    }
                    for (int b = 0; b < bins; b++) s.Prof[y * bins + b] = (byte)(cnt[b] == 0 ? 0 : sum[b] / cnt[b]);
                }
                return s;
            }
        }
    }
}
