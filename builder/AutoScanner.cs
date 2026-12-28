using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PixCakeMemExport
{
    public class ScanResult
    {
        public List<Candidate> Candidates = new List<Candidate>();
        public List<ImageGroup> Groups = new List<ImageGroup>();
        public ImageGroup Best;
        public ImageGroup Original;
        public ImageGroup CleanCandidate;
        public ImageGroup WatermarkReference;
        public DiffInfo BestOriginalDiff;
        public string Summary = "";
        public bool AutoSucceeded;
        public double ScreenScore = double.MaxValue;
        public bool ScreenMatched;
        public double OriginalScore = double.MaxValue;
        public bool OriginalMatched;
        public string Diagnostics = "";
    }

    public static class AutoScanner
    {
        private struct SeamStats
        {
            public double AvgGradient;
            public double MaxColumn;
            public double Prominence;
            public double Mean;
            public double Std;
        }

        public static ScanResult Scan(MemorySession mem, int width, int height, Action<string, int, int> progress, Func<bool> cancelled, ScreenReference screenRef = null, OriginalReference originalRef = null, double originalThresholdPercent = 10.0)
        {
            // The UI/CLI threshold is a percentage of the 0..255 channel scale.
            double originalThreshold = originalThresholdPercent * 255.0 / 100.0;
            progress("正在枚举可读内存区域...", 1, 100);
            ScanResult fallback = null;
            ScanResult originalOnlyFallback = null;
            StringBuilder diag = new StringBuilder();
            diag.AppendLine("扫描目标: " + width.ToString() + "×" + height.ToString() + "，阈值 " + originalThresholdPercent.ToString("0.##", CultureInfo.InvariantCulture) + "%，原图: " + (originalRef != null ? originalRef.FilePath : "(null)"));
            // Current supported PixCake (10.0.5.x) normally stores previews as RGB24.
            // If that layout only contains the unedited original, also check the
            // 32-bit layouts used by some versions/tools of the same 10.0.5 series.
            string[] formatNames = new string[] { "RGB24", "RGBA32", "BGRA32", "RGBX32", "BGRX32", "ARGB32" };
            // Pass 0 uses the strict seam limits. On the second computer the relaxed
            // filter let shifted windows with very large seam errors through; those then
            // outranked the real edited preview purely by having a larger original error.
            // Use strict first, always. Only if strict finds no photo cache at all do we
            // retry relaxed for detailed night/city photos.
            int firstPass = 0;
            for (int pass = firstPass; pass < 2; pass++)
            {
                bool relaxed = pass == 1;
                if (relaxed)
                {
                    if (cancelled()) { ScanResult cr = new ScanResult(); cr.Summary = "扫描已取消。"; return cr; }
                    progress("常规阈值未找到可用照片，正在按高细节照片阈值重试...", 1, 100);
                }
                for (int fi = 0; fi < formatNames.Length; fi++)
                {
                    if (cancelled()) { ScanResult cr = new ScanResult(); cr.Summary = "扫描已取消。"; return cr; }
                    PixelFormatSpec fmt = ImageMath.GetFormat(formatNames[fi]);
                    progress((relaxed ? "正在按高细节照片阈值搜索 " : "正在搜索 ") + fmt.Name + " 编辑缓存...", 2, 100);
                    List<Candidate> cands = ScanFormat(mem, width, height, fmt, false, relaxed, progress, cancelled);
                    if (cancelled()) { ScanResult cr = new ScanResult(); cr.Summary = "扫描已取消。"; return cr; }
                    diag.AppendLine("布局 " + fmt.Name + ": 快速筛选命中 " + cands.Count.ToString() + " 个候选地址");
                    if (cands.Count == 0) continue;
                    ScanResult r = new ScanResult();
                    r.Candidates = cands;
                    if (originalRef != null && cands.Count > 0)
                    {
                        List<KeyValuePair<double, Candidate>> rawScores = new List<KeyValuePair<double, Candidate>>();
                        foreach (Candidate rc in cands)
                        {
                            float[] rsig = SamplePhotoSignature(rc.Rgb, width, height);
                            rawScores.Add(new KeyValuePair<double, Candidate>(originalRef.MatchScore(rsig), rc));
                            double rmean, rstd;
                            SignatureMeanStd(rsig, out rmean, out rstd);
                            rc.MeanValue = rmean;
                            rc.StdValue = rstd;
                        }
                        rawScores.Sort(delegate(KeyValuePair<double, Candidate> a, KeyValuePair<double, Candidate> b) { return a.Key.CompareTo(b.Key); });
                        diag.AppendLine("  快速命中候选中原图误差最小的前 " + Math.Min(15, rawScores.Count).ToString() + "/" + rawScores.Count.ToString() + " 个（含最终未入组）:");
                        for (int ri = 0; ri < rawScores.Count && ri < 15; ri++)
                        {
                            Candidate rc = rawScores[ri].Value;
                            diag.AppendLine("    " + rc.AddressHex + " | 原图误差 " + (rawScores[ri].Key * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "% | mean=" + rc.MeanValue.ToString("F1", CultureInfo.InvariantCulture) + " std=" + rc.StdValue.ToString("F1", CultureInfo.InvariantCulture) + " | SeamMax=" + rc.SeamMaxColumn.ToString("F1", CultureInfo.InvariantCulture) + " Prom=" + rc.SeamProminence.ToString("F1", CultureInfo.InvariantCulture) + " Grad=" + rc.SeamAvgGradient.ToString("F2", CultureInfo.InvariantCulture));
                        }
                    }
                    progress("正在分析 " + fmt.Name + " 候选...", 94, 100);
                    // The strict pass uses the long-standing statistical selector; the actual
                    // high-detail image may only enter the relaxed candidate set. Use the
                    // screen only in that fallback where all genuine candidates are present.
                    GroupAndClassify(r, width, height, relaxed ? screenRef : null, originalRef, originalThreshold, progress);
                    diag.AppendLine("  分组 " + r.Groups.Count.ToString() + "，OriginalMatched=" + r.OriginalMatched.ToString() + "，AutoSucceeded=" + r.AutoSucceeded.ToString() + "，原图误差=" + (r.OriginalScore < double.MaxValue ? (r.OriginalScore * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "%" : "无"));
                    int diagPrinted = 0;
                    foreach (ImageGroup dg in r.Groups)
                    {
                        if (diagPrinted++ >= 20) { diag.AppendLine("  ... 其余分组略"); break; }
                        string dgErr = dg.OriginalError < double.MaxValue ? (dg.OriginalError * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "%" : "无";
                        diag.AppendLine("  " + dg.Role + " | " + dg.AddressText + " | " + dg.FormatText + " | 原图误差 " + dgErr + " | 副本 " + dg.Members.Count.ToString() + " | " + dg.Note);
                    }
                    bool hasReference = originalRef != null || screenRef != null;
                    bool trusted = !hasReference || r.OriginalMatched || r.ScreenMatched;
                    if (r.AutoSucceeded && trusted)
                    {
                        // A trusted result with no edited candidate only confirms the original
                        // cache. Keep it, but inspect the other pixel layouts before giving up.
                        if (originalRef != null && r.Original == null && fi < formatNames.Length - 1)
                        {
                            if (originalOnlyFallback == null) originalOnlyFallback = r;
                            else ReleaseCandidateData(r);
                            progress("已找到原图；当前布局未发现可确认的编辑版本，继续检查其它像素布局...", 96, 100);
                            continue;
                        }
                        progress("分析完成。", 100, 100);
                        if (fallback != null) ReleaseCandidateData(fallback);
                        if (originalOnlyFallback != null && originalOnlyFallback != r) ReleaseCandidateData(originalOnlyFallback);
                        r.Diagnostics = diag.ToString();
                        return r;
                    }
                    if (r.AutoSucceeded && !trusted)
                    {
                        // An uploaded original / screen window did NOT confirm this candidate.
                        // Do not let a statistical guess stop scanning the other pixel layout;
                        // keep it only as a non-successful fallback for inspection.
                        progress("参照图未确认此候选...", 95, 100);
                        if (r.Best != null) r.Best.IsBest = false;
                        r.Best = null; r.Original = null; r.CleanCandidate = null; r.AutoSucceeded = false;
                        r.Summary = "内存中找到了候选，但没有候选通过上传原图/当前屏幕画面确认。";
                    }

                    // Keep the fallback candidate list for diagnosis when the reference was not confirmed.
                    if (fallback == null || r.Groups.Count > fallback.Groups.Count)
                    {
                        if (fallback != null) ReleaseCandidateData(fallback);
                        fallback = r;
                    }
                    else ReleaseCandidateData(r);
                }
                // Strict pass already confirmed the original. Do not run the relaxed pass:
                // it is only a fallback for images the strict seam filter could not find.
                if (originalOnlyFallback != null) break;
            }
            if (originalOnlyFallback != null)
            {
                originalOnlyFallback.Summary += "（RGB24、RGBA32、BGRA32、RGBX32、BGRX32、ARGB32 布局中只确认到未编辑原图，未找到当前编辑版本）";
                if (fallback != null) ReleaseCandidateData(fallback);
                originalOnlyFallback.Diagnostics = diag.ToString();
                progress("分析完成。", 100, 100);
                return originalOnlyFallback;
            }
            if (fallback != null)
            {
                fallback.Summary += "（当前版本各 RGB 像素布局未自动匹配）";
                fallback.Diagnostics = diag.ToString();
                progress("分析完成。", 100, 100);
                return fallback;
            }
            ScanResult empty = new ScanResult();
            empty.Summary = "未在内存中找到符合 " + width.ToString() + "×" + height.ToString() + " 的完整图像缓存。请确认 PixCake 已打开图片并完成预览加载。";
            return empty;
        }


        private static void ReleaseCandidateData(ScanResult r)
        {
            if (r == null) return;
            if (r.Candidates != null)
            {
                foreach (Candidate c in r.Candidates) { c.Rgb = null; c.Group = null; }
                r.Candidates.Clear();
            }
            if (r.Groups != null) r.Groups.Clear();
            r.Best = null; r.Original = null; r.CleanCandidate = null;
        }

        private static List<Candidate> ScanFormat(MemorySession mem, int width, int height, PixelFormatSpec fmt, bool headerScan, bool relaxed, Action<string, int, int> progress, Func<bool> cancelled)
        {
            List<Candidate> found = new List<Candidate>();
            long needLong = (long)width * height * fmt.Bpp;
            if (needLong <= 0 || needLong > 400L * 1024 * 1024)
            {
                progress("宽高过大，自动扫描已跳过；请使用手动参数。", 100, 100);
                return found;
            }
            int need = (int)needLong;
            List<MemoryRegion> regions = mem.EnumReadableRegions();
            HashSet<ulong> addressSet = new HashSet<ulong>();
            const ulong grid = 1024UL * 1024UL;
            foreach (MemoryRegion r in regions)
            {
                if (r.Size < (ulong)need) continue;
                if (headerScan)
                {
                    addressSet.Add(r.Base);
                    ulong maxOff = Math.Min((ulong)0x2000, r.Size - (ulong)need);
                    for (ulong off = 0x40; off <= maxOff; off += 0x40) addressSet.Add(r.Base + off);
                }
                else
                {
                    addressSet.Add(r.Base);
                    ulong first = (r.Base + grid - 1) / grid * grid;
                    ulong last = r.Base + r.Size - (ulong)need;
                    for (ulong a = first; a <= last; a += grid) addressSet.Add(a);
                }
            }
            List<ulong> addresses = new List<ulong>(addressSet);
            addresses.Sort();
            progress("已枚举 " + addresses.Count.ToString() + " 个对齐候选地址，正在快速筛选...", 4, 100);
            int total = addresses.Count;
            int checkedCount = 0;
            for (int i = 0; i < total; i++)
            {
                if (cancelled()) return found;
                ulong addr = addresses[i];
                checkedCount++;
                SeamStats st;
                if (TrySampleSeam(mem, addr, width, height, fmt.Bpp, fmt.R, fmt.G, fmt.B, relaxed, out st))
                {
                    byte[] raw = mem.ReadChunked(addr, need);
                    if (raw == null) continue;
                    byte[] rgb;
                    if (fmt.Name == "RGB24")
                    {
                        rgb = raw;
                    }
                    else
                    {
                        rgb = new byte[width * height * 3];
                        int so = 0, dof = 0;
                        for (int p = 0; p < width * height; p++, so += fmt.Bpp, dof += 3)
                        {
                            rgb[dof] = raw[so + fmt.R];
                            rgb[dof + 1] = raw[so + fmt.G];
                            rgb[dof + 2] = raw[so + fmt.B];
                        }
                    }
                    Candidate c = new Candidate();
                    c.Address = addr;
                    c.Width = width;
                    c.Height = height;
                    c.Format = fmt.Name;
                    c.Bpp = fmt.Bpp;
                    c.Stride = width * fmt.Bpp;
                    c.Rgb = rgb;
                    c.Hash = ImageMath.Sha256Hex(rgb);
                    c.FromManual = false;
                    c.SeamMaxColumn = st.MaxColumn;
                    c.SeamProminence = st.Prominence;
                    c.SeamAvgGradient = st.AvgGradient;
                    found.Add(c);
                }
                if (checkedCount % 24 == 0 || checkedCount == total)
                {
                    int pct = 4 + (int)(88.0 * checkedCount / Math.Max(1, total));
                    progress("内存筛选 " + checkedCount.ToString() + "/" + total.ToString() + "，合格 " + found.Count.ToString() + " 个", pct, 100);
                }
            }
            return found;
        }

        private static bool TrySampleSeam(MemorySession mem, ulong addr, int width, int height, int bpp, int rOff, int gOff, int bOff, bool relaxed, out SeamStats stats)
        {
            stats = new SeamStats();
            int rowBytes = checked(width * bpp);
            double[] colSums = new double[width - 1];
            double sumGrad = 0;
            double sumPix = 0;
            double sumSq = 0;
            long pixCount = 0;
            int totalRows = 0;
            // Spread the sampled rows across the whole image. A real buffer start has row-aligned
            // content at every height; a misaligned window has a persistent wrap seam at one column.
            int step = Math.Max(1, height / 32);
            for (int y = 0; y < height; y += step)
            {
                ulong start = addr + (ulong)y * (ulong)rowBytes;
                byte[] data = mem.Read(start, rowBytes);
                if (data == null) return false;
                int ro = 0;
                int pr = data[ro + rOff];
                int pg = data[ro + gOff];
                int pb = data[ro + bOff];
                sumPix += pr + pg + pb;
                sumSq += pr * pr + pg * pg + pb * pb;
                pixCount += 3;
                for (int x = 1; x < width; x++)
                {
                    int o = x * bpp;
                    int nr = data[o + rOff];
                    int ng = data[o + gOff];
                    int nb = data[o + bOff];
                    int d = Math.Abs(nr - pr) + Math.Abs(ng - pg) + Math.Abs(nb - pb);
                    colSums[x - 1] += d;
                    sumGrad += d;
                    sumPix += nr + ng + nb;
                    sumSq += nr * nr + ng * ng + nb * nb;
                    pixCount += 3;
                    pr = nr; pg = ng; pb = nb;
                }
                totalRows++;
            }
            if (totalRows == 0 || pixCount == 0) return false;
            double mean = sumPix / pixCount;
            double variance = sumSq / pixCount - mean * mean;
            if (variance < 0) variance = 0;
            stats.Mean = mean;
            stats.Std = Math.Sqrt(variance);
            stats.AvgGradient = sumGrad / (width - 1) / totalRows;
            double maxV = -1;
            int maxI = 0;
            for (int x = 0; x < width - 1; x++)
            {
                double v = colSums[x] / totalRows;
                colSums[x] = v;
                if (v > maxV) { maxV = v; maxI = x; }
            }
            stats.MaxColumn = maxV;
            List<double> neigh = new List<double>();
            int lo = Math.Max(0, maxI - 20);
            int hi = Math.Min(width - 2, maxI + 20);
            for (int x = lo; x <= hi; x++)
            {
                if (Math.Abs(x - maxI) <= 2) continue;
                neigh.Add(colSums[x]);
            }
            double med = 0;
            if (neigh.Count > 0)
            {
                neigh.Sort();
                med = neigh[neigh.Count / 2];
            }
            stats.Prominence = maxV - med;
            // True buffer starts in PixCake show an average horizontal gradient near 5 and
            // no row-wrap seam. Misaligned windows show a strong seam around 80-130.
            if (relaxed)
            {
                // Detailed night/city photos legitimately have a much higher average
                // gradient than studio portraits; their real buffer has no row-wrap seam.
                // Admit them only in the second pass, after the normal scan failed.
                return stats.AvgGradient < 20.0 && stats.MaxColumn < 120.0 && stats.Prominence < 110.0 && stats.Std > 10.0 && stats.Mean > 15.0 && stats.Mean < 245.0;
            }
            return stats.AvgGradient < 9.0 && stats.MaxColumn < 55.0 && stats.Prominence < 35.0 && stats.Std > 10.0 && stats.Mean > 15.0 && stats.Mean < 245.0;
        }

        private static bool QuickTooDifferent(byte[] a, byte[] b, int width, int height)
        {
            int stepY = Math.Max(1, height / 125);
            int stepX = Math.Max(1, width / 160);
            int samples = 0, changed = 0;
            long sumAbs = 0;
            for (int y = 0; y < height; y += stepY)
            {
                int row = y * width * 3;
                for (int x = 0; x < width; x += stepX)
                {
                    int o = row + x * 3;
                    int dr = Math.Abs(a[o] - b[o]);
                    int dg = Math.Abs(a[o + 1] - b[o + 1]);
                    int db = Math.Abs(a[o + 2] - b[o + 2]);
                    samples++;
                    if (dr > 2 || dg > 2 || db > 2) changed++;
                    sumAbs += dr + dg + db;
                }
            }
            double frac = (double)changed / Math.Max(1, samples);
            double meanAbs = (double)sumAbs / Math.Max(1, samples * 3);
            return frac > 0.40 || meanAbs > 12.0;
        }

        private static bool IsFullSparse(DiffInfo d)
        {
            return d != null && d.HasAny && d.FracGt2 >= 0.001 && d.FracGt2 <= 0.05 && d.CovX >= 0.85 && d.CovY >= 0.85;
        }

        private static bool IsLocalizedDiff(DiffInfo d)
        {
            return d != null && d.HasAny && d.FracGt2 <= 0.05 && !IsFullSparse(d);
        }

        // PixCake 10.2.x keeps several clean edit stages, several watermarked previews and
        // applies more extensive skin edits to the current preview. Its watermark diff is
        // still spread across the whole frame, but the old 5% cap rejected it because the
        // watermark and the dense face edit together cover about 7% of the pixels.
        private static bool IsWideWatermarkDiff(DiffInfo d)
        {
            return d != null && d.HasAny && d.FracGt2 >= 0.001 && d.FracGt2 <= 0.35
                && d.CovX >= 0.85 && d.CovY >= 0.85;
        }

        private static bool TryClassifyWidePreview(ScanResult res, DiffInfo[,] diffs, int n)
        {
            int[] deg = new int[n];
            double[] sum = new double[n];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    if (IsWideWatermarkDiff(diffs[i, j])) { deg[i]++; sum[i] += diffs[i, j].FracGt2; }
                }
            }
            int maxDeg = 0;
            for (int i = 0; i < n; i++) if (deg[i] > maxDeg) maxDeg = deg[i];
            // A two-version picture has one full-frame edge per side (degree 1);
            // accept that fallback too, choosing the newer/higher-address singleton on the tie.
            if (maxDeg < 1) return false;
            // The larger bipartite family is the family of clean edit stages; the smaller
            // family (the one with the larger spread degree) is the watermarked preview family.
            // Within the preview family, the newest/current edit carries the largest average
            // distance to the clean stages. Address is only a deterministic final tie-break.
            int bestIdx = -1; double bestAvg = -1;
            for (int i = 0; i < n; i++)
            {
                if (deg[i] != maxDeg) continue;
                double avg = sum[i] / deg[i];
                if (bestIdx < 0 || avg > bestAvg + 1e-12 || (Math.Abs(avg - bestAvg) <= 1e-12 && res.Groups[i].Rep.Address > res.Groups[bestIdx].Rep.Address)) { bestIdx = i; bestAvg = avg; }
            }
            if (bestIdx < 0) return false;
            int nearestIdx = -1;
            for (int i = 0; i < n; i++)
            {
                // Only groups that have the full-frame watermark relation to the preview
                // family are clean edit stages. Seam-passing shifted masks/gradients that
                // have no such relation must not be offered as clean candidates.
                if (deg[i] <= 0 || deg[i] >= maxDeg) continue;
                DiffInfo dc = diffs[bestIdx, i];
                if (dc == null) continue;
                if (nearestIdx < 0 || dc.FracGt2 < diffs[bestIdx, nearestIdx].FracGt2 - 1e-12
                    || (Math.Abs(dc.FracGt2 - diffs[bestIdx, nearestIdx].FracGt2) <= 1e-12 && res.Groups[i].Rep.Address > res.Groups[nearestIdx].Rep.Address)) nearestIdx = i;
            }
            res.Best = res.Groups[bestIdx];
            res.Best.IsBest = true;
            res.AutoSucceeded = true;
            if (nearestIdx >= 0) res.CleanCandidate = res.Groups[nearestIdx];
            for (int i = 0; i < n; i++)
            {
                ImageGroup g = res.Groups[i];
                g.SpreadDegree = deg[i];
                g.AvgSpreadDiff = deg[i] > 0 ? sum[i] / deg[i] : double.MaxValue;
                string note;
                if (i == bestIdx)
                {
                    g.Role = "带水印当前预览（推荐）";
                    note = "新版 10.2.5 最新编辑状态只保存在水印叠加预览中；输出含预览水印";
                    if (nearestIdx >= 0) note += "；最接近的干净阶段差 " + (diffs[bestIdx, nearestIdx].FracGt2 * 100).ToString("F2") + "%";
                }
                else if (deg[i] == maxDeg)
                {
                    g.Role = "带水印预览（其他编辑阶段）";
                    note = "与当前预览局部编辑不同；含预览水印";
                }
                else if (i == nearestIdx)
                {
                    g.Role = "干净缓存（最接近当前预览，非完整当前状态）";
                    note = "无预览水印；" + (diffs[bestIdx, i].FracGt2 * 100).ToString("F2") + "% 像素与当前预览不同（局部编辑阶段差异）";
                }
                else if (deg[i] > 0)
                {
                    g.Role = "干净缓存（其他编辑阶段）";
                    note = "无预览水印；与当前预览局部编辑不同";
                }
                else
                {
                    g.Role = "其他缓存图像";
                    note = "无满幅水印关系，非可用的干净编辑阶段";
                }
                if (g.Members.Count > 1) note += "；逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                g.Note = note;
            }
            res.Groups.Sort(delegate(ImageGroup a, ImageGroup b)
            {
                int ra = a.IsBest ? 0 : (a == res.CleanCandidate ? 1 : (a.Role.StartsWith("带水印") ? 2 : (a.Role.StartsWith("干净") ? 3 : 4)));
                int rb = b.IsBest ? 0 : (b == res.CleanCandidate ? 1 : (b.Role.StartsWith("带水印") ? 2 : (b.Role.StartsWith("干净") ? 3 : 4)));
                if (ra != rb) return ra.CompareTo(rb);
                return a.Rep.Address.CompareTo(b.Rep.Address);
            });
            res.Summary = "自动识别成功（新版缓存）：推荐当前编辑预览 " + res.Best.Rep.AddressHex + "（" + res.Best.Rep.DimensionText + "）。注意：该层是含预览水印的当前预览。";
            if (res.CleanCandidate != null) res.Summary += "另找到最接近的干净缓存 " + res.CleanCandidate.Rep.AddressHex + "（不含水印，但不是当前完整编辑状态），可用 --prefer-clean 或从界面候选列表选择。";
            return true;
        }

        private const int SigW = 48;
        private const int SigH = 36;

        private static void SignatureMeanStd(float[] s, out double mean, out double std)
        {
            double sum = 0, sumSq = 0;
            for (int i = 0; i < s.Length; i++) { double v = s[i]; sum += v; sumSq += v * v; }
            mean = sum / s.Length;
            std = Math.Sqrt(Math.Max(0, sumSq / s.Length - mean * mean));
        }

        private static float[] SamplePhotoSignature(byte[] rgb, int width, int height)
        {
            float[] s = new float[SigW * SigH * 3];
            int idx = 0;
            for (int yy = 0; yy < SigH; yy++)
            {
                int y = (int)(((long)yy * height + height / 2) / SigH);
                if (y >= height) y = height - 1;
                for (int xx = 0; xx < SigW; xx++)
                {
                    int x = (int)(((long)xx * width + width / 2) / SigW);
                    if (x >= width) x = width - 1;
                    int o = (y * width + x) * 3;
                    s[idx++] = rgb[o];
                    s[idx++] = rgb[o + 1];
                    s[idx++] = rgb[o + 2];
                }
            }
            return s;
        }

        private static int FindRoot(int[] parent, int x)
        {
            while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
            return x;
        }

        // Large smooth images produce many seam-passing but malformed windows (shifted masks,
        // RGBA read as RGB and other partial copies). Genuine edit stages of the open photo
        // cluster together by small thumbnail difference; choose the largest photo-like
        // cluster and discard the unrelated seam-passing windows before version analysis.
        private static bool SelectDominantPhotoCluster(ScanResult res, int width, int height, ScreenReference screenRef, OriginalReference originalRef, double originalThreshold)
        {
            List<ImageGroup> groups = res.Groups;
            int n = groups.Count;
            float[][] sigs = new float[n][];
            for (int i = 0; i < n; i++) sigs[i] = SamplePhotoSignature(groups[i].Rep.Rgb, width, height);
            if (originalRef != null)
            {
                // With an uploaded original there is no need for the old similarity
                // clustering, brightness/contrast gates or dominant-cluster weighting.
                // Keep EVERY individually hash-grouped buffer confirmed by the original
                // (score < the user-set threshold). Seam quality was already checked.
                bool[] keep = new bool[n];
                double best = double.MaxValue;
                int keptCount = 0;
                for (int i = 0; i < n; i++)
                {
                    if (groups[i].Members.Count == 0) continue;
                    double score = originalRef.MatchScore(sigs[i]);
                    if (score < best) best = score;
                    if (score < originalThreshold) { keep[i] = true; keptCount++; }
                }
                res.OriginalScore = best;
                if (keptCount == 0) return false;
                res.OriginalMatched = true;
                List<ImageGroup> originalKept = new List<ImageGroup>();
                List<Candidate> originalKeptCandidates = new List<Candidate>();
                for (int i = 0; i < n; i++)
                {
                    if (keep[i])
                    {
                        originalKept.Add(groups[i]);
                        originalKeptCandidates.AddRange(groups[i].Members);
                    }
                    else
                    {
                        foreach (Candidate c in groups[i].Members) { c.Rgb = null; c.Group = null; }
                    }
                }
                originalKept.Sort(delegate(ImageGroup a, ImageGroup b) { return a.Rep.Address.CompareTo(b.Rep.Address); });
                res.Groups = originalKept;
                res.Candidates = originalKeptCandidates;
                return true;
            }
            int[] parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    float[] a = sigs[i], b = sigs[j];
                    double sum = 0;
                    for (int k = 0; k < a.Length; k++) sum += Math.Abs(a[k] - b[k]);
                    if (sum / a.Length < 25.0)
                    {
                        int ri = FindRoot(parent, i), rj = FindRoot(parent, j);
                        if (ri != rj) parent[rj] = ri;
                    }
                }
            }
            int[] count = new int[n];
            double[] meanSum = new double[n], stdSum = new double[n];
            for (int i = 0; i < n; i++)
            {
                int r = FindRoot(parent, i);
                float[] a = sigs[i];
                double m = 0, sq = 0;
                for (int k = 0; k < a.Length; k++) { double v = a[k]; m += v; sq += v * v; }
                m /= a.Length;
                double sd = Math.Sqrt(Math.Max(0, sq / a.Length - m * m));
                // Weight by all byte-identical copies, not only distinct hashes: after an image
                // switch the old picture may leave several colour-shifted clusters while the
                // current picture has fewer distinct hashes but more duplicate cache buffers.
                int weight = groups[i].Members.Count;
                count[r] += weight; meanSum[r] += m * weight; stdSum[r] += sd * weight;
            }
            int pick = -1, pickCount = 0; double pickScore = -1;
            bool originalPicked = false;
            HashSet<int> confirmedRoots = null;
            if (originalRef != null)
            {
                // The uploaded original identifies the photo FAMILY. Keep every cluster
                // whose coarse signature is close enough to it: the unedited original
                // cache (score ~0) and the edited/current preview are often separate
                // clusters. Picking only the minimum score would always return the
                // unedited c_p_f_o and hide the edited c_p_f_e the user wants.
                double bestOriginal = double.MaxValue;
                int bestRoot = -1;
                HashSet<int> confirmed = new HashSet<int>();
                for (int i = 0; i < n; i++)
                {
                    if (count[i] == 0) continue;
                    // Do not apply the historical brightness/contrast gate here.
                    // On the second computer the genuine edited copies (original error
                    // 10.34%–10.37%, normal seam metrics) were dropped by that gate,
                    // leaving only the unedited original. A strict-seam, low-error match
                    // to the uploaded original is stronger evidence than avgMean/avgStd.
                    double score = originalRef.MatchScore(sigs[i]);
                    if (score < bestOriginal) { bestOriginal = score; bestRoot = i; }
                    if (score < originalThreshold) confirmed.Add(i);
                }
                res.OriginalScore = bestOriginal;
                if (bestRoot >= 0 && confirmed.Count > 0)
                {
                    originalPicked = true;
                    confirmedRoots = confirmed;
                    pick = bestRoot;
                    pickCount = count[bestRoot];
                    pickScore = meanSum[bestRoot] / Math.Max(1, count[bestRoot]);
                }
                else pick = -1;
            }
            bool screenPicked = false;
            if (!originalPicked && originalRef == null && screenRef != null)
            {
                // Screen matching is only a tie-break when no uploaded original was supplied.
                // If the user uploaded an original and it did not confirm any cluster
                // (e.g. only smeared RGBA leftovers matched the window at low precision), do
                // not let the screen shortcut skip the RGB24 search for the real photo.
                // cluster to the pixels currently shown in the PixCake window.
                double bestScreen = double.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    if (count[i] == 0) continue;
                    double avgMean = meanSum[i] / count[i], avgStd = stdSum[i] / count[i];
                    if (avgMean < 50 || avgMean > 210 || avgStd < 45) continue;
                    double score = screenRef.MatchScore(sigs[i], width, height);
                    if (score < bestScreen) { bestScreen = score; pick = i; }
                }
                res.ScreenScore = bestScreen;
                if (pick >= 0 && bestScreen < 55.0)
                {
                    screenPicked = true;
                    pickCount = count[pick];
                    pickScore = meanSum[pick] / Math.Max(1, count[pick]);
                }
                else pick = -1;
            }
            if (!originalPicked && !screenPicked)
            {
                for (int i = 0; i < n; i++)
                {
                    if (count[i] == 0) continue;
                    double avgMean = meanSum[i] / count[i], avgStd = stdSum[i] / count[i];
                    if (avgMean < 50 || avgMean > 210 || avgStd < 45) continue;
                    // For equal weights prefer the brighter photo-like cluster.
                    if (count[i] > pickCount || (count[i] == pickCount && avgMean > pickScore)) { pick = i; pickCount = count[i]; pickScore = avgMean; }
                }
            }
            res.OriginalMatched = originalPicked;
            res.ScreenMatched = screenPicked;
            if (pick < 0) return false;

            List<ImageGroup> kept = new List<ImageGroup>();
            List<Candidate> keptCandidates = new List<Candidate>();
            for (int i = 0; i < n; i++)
            {
                bool keepGroup = confirmedRoots != null ? confirmedRoots.Contains(FindRoot(parent, i)) : FindRoot(parent, i) == pick;
                if (keepGroup)
                {
                    kept.Add(groups[i]);
                    keptCandidates.AddRange(groups[i].Members);
                }
                else
                {
                    foreach (Candidate c in groups[i].Members) { c.Rgb = null; c.Group = null; }
                }
            }
            kept.Sort(delegate(ImageGroup a, ImageGroup b) { return a.Rep.Address.CompareTo(b.Rep.Address); });
            res.Groups = kept;
            res.Candidates = keptCandidates;
            return true;
        }

        // PixCake 10.0.5.x stores the current edited preview with a tiled, ~3% white
        // preview watermark. Its decoded RGB24 cache therefore includes that overlay.
        // When memory also has (a) the clean original and (b) a watermarked copy of the
        // original, the white-alpha blend can be inverted exactly using the three frames:
        //   W(x) = 255 - (255-x)*(1-alpha)
        //   E = 255 - (255-C)*(255-A)/(255-D)
        // A = clean original, D = watermarked original, C = watermarked edited preview.
        public static byte[] RemoveWhiteWatermark(byte[] edited, byte[] cleanOriginal, byte[] watermarkedOriginal)
        {
            if (edited == null || cleanOriginal == null || watermarkedOriginal == null) return null;
            if (edited.Length != cleanOriginal.Length || edited.Length != watermarkedOriginal.Length) return null;
            // The new PC watermark is a translucent gray logo (with both brighter and darker
            // strokes), not a white overlay. For a linear alpha blend D = (1-a)A + tint,
            // C = (1-a)B + tint, and per-channel m = 1-a can be estimated from D versus A.
            // Then B = A + (C-D)/m. This cancels the logo in edited areas without the
            // uncontrolled division of the old white-only formula (which made color blocks).
            double[] slope = new double[3];
            for (int ch = 0; ch < 3; ch++)
            {
                double sx = 0, sy = 0, sxx = 0, sxy = 0; long n = 0;
                for (int i = ch; i < edited.Length; i += 3)
                {
                    int a = cleanOriginal[i], d = watermarkedOriginal[i];
                    if (Math.Abs(d - a) < 3) continue;
                    sx += a; sy += d; sxx += (double)a * a; sxy += (double)d * a; n++;
                }
                double den = n * sxx - sx * sx;
                double m = n > 1000 && den > 0 ? (n * sxy - sx * sy) / den : 1.0;
                if (double.IsNaN(m) || m < 0.5 || m > 1.05) m = 1.0;
                slope[ch] = m;
            }
            byte[] result = new byte[edited.Length];
            for (int i = 0; i < edited.Length; i++)
            {
                int c = edited[i], a = cleanOriginal[i], d = watermarkedOriginal[i];
                double v = a + (c - d) / slope[i % 3];
                if (v < 0.0) v = 0.0; else if (v > 255.0) v = 255.0;
                result[i] = (byte)(int)Math.Floor(v + 0.5);
            }
            return result;
        }

        private static bool TryRestoreUnwatermarkedGroups(ScanResult res, OriginalReference originalRef, int width, int height, out ImageGroup cleanBase, out ImageGroup watermarkReference)
        {
            cleanBase = null; watermarkReference = null;
            if (res == null || originalRef == null || res.Groups.Count < 3) return false;
            foreach (ImageGroup g in res.Groups)
            {
                if (cleanBase == null || g.OriginalError < cleanBase.OriginalError) cleanBase = g;
            }
            ImageGroup editedBeforeClean = null;
            foreach (ImageGroup g in res.Groups)
            {
                if (g == cleanBase) continue;
                if (editedBeforeClean == null || g.OriginalError > editedBeforeClean.OriginalError) editedBeforeClean = g;
            }
            if (editedBeforeClean == null || editedBeforeClean == cleanBase) return false;
            // Find the watermarked copy of the original. The mask is learned from the
            // reference frames themselves, never from the amount of the user edit.
            foreach (ImageGroup g in res.Groups)
            {
                if (g == cleanBase || g == editedBeforeClean) continue;
                if (g.OriginalError >= editedBeforeClean.OriginalError) continue;
                DiffInfo d = ImageMath.ComputeDiff(cleanBase.Rep.Rgb, g.Rep.Rgb, width, height);
                if (d == null || !IsFullSparse(d) || d.MaxDiff <= 0 || d.MaxDiff > 96) continue;
                if (watermarkReference == null || g.OriginalError < watermarkReference.OriginalError) watermarkReference = g;
            }
            if (watermarkReference == null) return false;
            return ApplyWatermarkRestoration(res, originalRef, width, height, cleanBase, watermarkReference);
        }

        private static bool ApplyWatermarkRestoration(ScanResult res, OriginalReference originalRef, int width, int height, ImageGroup cleanBase, ImageGroup watermarkReference)
        {
            bool restored = false;
            foreach (ImageGroup g in res.Groups)
            {
                if (g == cleanBase || g == watermarkReference) continue;
                byte[] cleaned = RemoveWhiteWatermark(g.Rep.Rgb, cleanBase.Rep.Rgb, watermarkReference.Rep.Rgb);
                if (cleaned == null) continue;
                // Decide only by whether the watermark-shaped correlation disappears.
                // Do not use edit area, changed-pixel count, or edit magnitude as a gate:
                // those describe the user edit, not whether the watermark layer is present.
                double beforeCorr = WatermarkCorrelation(g.Rep.Rgb, cleanBase.Rep.Rgb, watermarkReference.Rep.Rgb);
                double afterCorr = WatermarkCorrelation(cleaned, cleanBase.Rep.Rgb, watermarkReference.Rep.Rgb);
                if (Math.Abs(afterCorr) >= Math.Abs(beforeCorr) - 0.02) continue;
                string newHash = ImageMath.Sha256Hex(cleaned);
                foreach (Candidate c in g.Members) { c.Rgb = cleaned; c.Hash = newHash; c.Dewatermarked = true; }
                g.Hash = newHash;
                g.OriginalError = originalRef.MatchScore(SamplePhotoSignature(cleaned, width, height));
                restored = true;
            }
            return restored;
        }

        private static string GetWatermarkTemplatePath(OriginalReference originalRef, int width, int height)
        {
            try
            {
                string hash;
                using (FileStream fs = File.OpenRead(originalRef.FilePath))
                using (SHA256 sha = SHA256.Create())
                    hash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "watermark_templates");
                return Path.Combine(dir, hash + "_" + width.ToString() + "x" + height.ToString() + ".png");
            }
            catch { return null; }
        }

        private static void TrySaveWatermarkReference(ImageGroup reference, OriginalReference originalRef, int width, int height)
        {
            try
            {
                if (reference == null || reference.Rep == null || reference.Rep.Rgb == null) return;
                string path = GetWatermarkTemplatePath(originalRef, width, height);
                if (string.IsNullOrEmpty(path) || File.Exists(path)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (Bitmap bmp = ImageMath.CreateBitmapFromRgb(reference.Rep.Rgb, width, height))
                    bmp.Save(path, ImageFormat.Png);
            }
            catch { }
        }

        private static Bitmap LoadCachedWatermarkBitmap(string path)
        {
            try
            {
                if (File.Exists(path)) return new Bitmap(path);
                // The exe embeds D templates we have already learned. This keeps the
                // no-live-D fallback working on another PC without copying the folder.
                string name = Path.GetFileName(path);
                Stream s = typeof(AutoScanner).Assembly.GetManifestResourceStream("PixCakeMemExport.cached_" + name);
                if (s == null) return null;
                using (s) return new Bitmap(s);
            }
            catch { return null; }
        }

        private static ImageGroup TryLoadCachedWatermarkReference(OriginalReference originalRef, int width, int height)
        {
            try
            {
                string path = GetWatermarkTemplatePath(originalRef, width, height);
                if (string.IsNullOrEmpty(path)) return null;
                byte[] rgb;
                using (Bitmap loaded = LoadCachedWatermarkBitmap(path))
                {
                    if (loaded == null) return null;
                    if (loaded.Width != width || loaded.Height != height) return null;
                    using (Bitmap bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb))
                    {
                        using (Graphics gr = Graphics.FromImage(bmp)) gr.DrawImage(loaded, new Rectangle(0, 0, width, height));
                        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                        try
                        {
                            byte[] data = new byte[bd.Stride * height];
                            Marshal.Copy(bd.Scan0, data, 0, data.Length);
                            rgb = new byte[checked(width * height * 3)];
                            for (int y = 0; y < height; y++)
                            {
                                int si = y * bd.Stride;
                                int di = y * width * 3;
                                for (int x = 0; x < width; x++)
                                {
                                    rgb[di + x * 3] = data[si + x * 3 + 2];
                                    rgb[di + x * 3 + 1] = data[si + x * 3 + 1];
                                    rgb[di + x * 3 + 2] = data[si + x * 3];
                                }
                            }
                        }
                        finally { bmp.UnlockBits(bd); }
                    }
                }
                Candidate c = new Candidate();
                c.Address = 0; c.Width = width; c.Height = height; c.Bpp = 3; c.Stride = width * 3;
                c.Format = "RGB24"; c.Rgb = rgb; c.Hash = ImageMath.Sha256Hex(rgb);
                ImageGroup g = new ImageGroup();
                g.Rep = c; g.Hash = c.Hash; g.Members.Add(c); c.Group = g;
                g.Role = "水印参照（已保存的本地模板）";
                return g;
            }
            catch { return null; }
        }

        // Pearson correlation of a candidate's per-channel difference from the clean
        // original against the reference watermark difference (also on mask pixels only).
        // Watermarked candidates correlate positively; clean originals do not improve
        // when the inverse is applied.
        private static double WatermarkCorrelation(byte[] candidate, byte[] cleanOriginal, byte[] watermarkedOriginal)
        {
            long n = 0; double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0;
            for (int i = 0; i < candidate.Length; i++)
            {
                int w = watermarkedOriginal[i] - cleanOriginal[i];
                if (Math.Abs(w) < 2) continue;
                int d = candidate[i] - cleanOriginal[i];
                sx += d; sy += w; sxx += (double)d * d; syy += (double)w * w; sxy += (double)d * w; n++;
            }
            if (n < 1000) return 0;
            double vx = n * sxx - sx * sx, vy = n * syy - sy * sy;
            if (vx <= 0 || vy <= 0) return 0;
            return (n * sxy - sx * sy) / Math.Sqrt(vx * vy);
        }

        private static bool HasNearIdenticalSpreadNeighbours(DiffInfo[,] diffs, int n, int bestIdx)
        {
            int first = -1, count = 0;
            for (int i = 0; i < n; i++)
            {
                if (i == bestIdx || !IsFullSparse(diffs[bestIdx, i])) continue;
                if (first < 0) first = i;
                else
                {
                    DiffInfo d = diffs[first, i];
                    if (d == null || d.FracGt2 > 0.002) return false;
                }
                count++;
            }
            return count >= 2;
        }

        private static void GroupAndClassify(ScanResult res, int width, int height, ScreenReference screenRef, OriginalReference originalRef, double originalThreshold, Action<string, int, int> progress)
        {
            Dictionary<string, ImageGroup> map = new Dictionary<string, ImageGroup>();
            foreach (Candidate c in res.Candidates)
            {
                ImageGroup g;
                if (!map.TryGetValue(c.Hash, out g))
                {
                    g = new ImageGroup();
                    g.Rep = c;
                    g.Hash = c.Hash;
                    map[c.Hash] = g;
                }
                g.Members.Add(c);
                c.Group = g;
            }
            res.Groups = new List<ImageGroup>(map.Values);
            res.Groups.Sort(delegate(ImageGroup a, ImageGroup b) { int k = a.Rep.Address.CompareTo(b.Rep.Address); if (k != 0) return k; return string.CompareOrdinal(a.Hash, b.Hash); });
            if (!SelectDominantPhotoCluster(res, width, height, screenRef, originalRef, originalThreshold))
            {
                res.Summary = "扫描到 " + res.Groups.Count.ToString() + " 个图像缓存，但没有找到完整照片候选。请确认 PixCake 预览已加载后重试。";
                return;
            }
            int n = res.Groups.Count;
            if (originalRef != null && res.OriginalMatched)
            {
                // PixCake 10.0.5.x keeps its current preview in RGB24. The edited preview may
                // carry its tiled preview watermark even when the original cache is clean.
                // Score every cluster against the uploaded original first, then restore the
                // clean edited pixels from the watermark references held in the same memory.
                foreach (ImageGroup g in res.Groups)
                    g.OriginalError = originalRef.MatchScore(SamplePhotoSignature(g.Rep.Rgb, width, height));
                ImageGroup cleanBase = null;
                foreach (ImageGroup g in res.Groups)
                    if (cleanBase == null || g.OriginalError < cleanBase.OriginalError) cleanBase = g;
                ImageGroup watermarkReference = null;
                ImageGroup helperBase = null;
                bool restored = TryRestoreUnwatermarkedGroups(res, originalRef, width, height, out helperBase, out watermarkReference);
                if (helperBase != null) cleanBase = helperBase;
                bool usedStoredTemplate = false;
                if (watermarkReference != null)
                {
                    // The app can briefly hold D and later reuse that address for a newer edit.
                    // Persist the exact A/D pair now so removal still works after D disappears.
                    TrySaveWatermarkReference(watermarkReference, originalRef, width, height);
                }
                else if (cleanBase != null)
                {
                    ImageGroup cached = TryLoadCachedWatermarkReference(originalRef, width, height);
                    if (cached != null)
                    {
                        watermarkReference = cached;
                        usedStoredTemplate = true;
                        restored = ApplyWatermarkRestoration(res, originalRef, width, height, cleanBase, watermarkReference) || restored;
                    }
                }
                res.WatermarkReference = watermarkReference;
                ImageGroup chosen = null;
                foreach (ImageGroup g in res.Groups)
                {
                    if (g == watermarkReference || g == cleanBase) continue;
                    if (chosen == null || g.OriginalError > chosen.OriginalError) chosen = g;
                }
                if (chosen == null) chosen = cleanBase;
                bool hasEdited = chosen != null && cleanBase != null && chosen != cleanBase;
                bool genericFallback = false;
                if (hasEdited && chosen != null && !chosen.Rep.Dewatermarked)
                {
                    // No live D and no cached/embedded watermark reference: remove the
                    // built-in generic watermark style directly from the chosen image.
                    string genericInfo;
                    byte[] generic = GenericWatermarkRemover.TryRemove(chosen.Rep.Rgb, width, height, out genericInfo);
                    if (generic != null)
                    {
                        string genericHash = ImageMath.Sha256Hex(generic);
                        foreach (Candidate c in chosen.Members) { c.Rgb = generic; c.Hash = genericHash; c.Dewatermarked = true; }
                        chosen.Hash = genericHash;
                        chosen.OriginalError = originalRef.MatchScore(SamplePhotoSignature(generic, width, height));
                        restored = true;
                        genericFallback = true;
                    }
                }
                res.Best = chosen;
                if (chosen != null) chosen.IsBest = true;
                res.Original = hasEdited ? cleanBase : null;
                if (cleanBase != null) cleanBase.IsOriginal = hasEdited;
                if (hasEdited) res.BestOriginalDiff = ImageMath.ComputeDiff(chosen.Rep.Rgb, cleanBase.Rep.Rgb, width, height);
                foreach (ImageGroup g in res.Groups)
                {
                    string pct = (g.OriginalError * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "%";
                    if (g == chosen)
                    {
                        if (!hasEdited)
                        {
                            g.Role = "当前缓存（推荐）";
                            g.Note = "当前图片的完整照片缓存；逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                        }
                        else if (g.Rep.Dewatermarked)
                        {
                            g.Role = "已编辑（已去水印，推荐）";
                            g.Note = genericFallback
                                ? "改动最大的编辑版本；未检测到 A/D 水印参照，已用主程序内置通用水印模板去除预览水印；原图误差 " + pct + "，逐字节一致副本 " + g.Members.Count.ToString() + " 个"
                                : "改动最大的编辑版本；已用无水印原图与带水印原图自动还原并去除预览水印；原图误差 " + pct + "，逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                        }
                        else
                        {
                            g.Role = "已编辑（原图确认，推荐）";
                            g.Note = "改动最大的编辑版本；原图误差 " + pct + "，逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                        }
                    }
                    else if (g == watermarkReference)
                    {
                        g.Role = "水印参照（仅用于还原，不导出）";
                        g.Note = "原图＋预览水印；用于从带水印编辑预览中还原无水印像素，原图误差 " + pct + "；逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                    }
                    else if (g == cleanBase)
                    {
                        g.Role = "编辑前原图（无水印）";
                        g.Note = "编辑前对照；逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                    }
                    else
                    {
                        g.Role = g.Rep.Dewatermarked ? "其他编辑阶段（已去水印）" : "其他编辑阶段";
                        g.Note = "同样接近上传原图；原图误差 " + pct + "，按改动量排在下方；逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                    }
                }
                res.Groups.Sort(delegate(ImageGroup a, ImageGroup b)
                {
                    if (a == watermarkReference) return b == watermarkReference ? 0 : 1;
                    if (b == watermarkReference) return -1;
                    if (a == cleanBase) return b == cleanBase ? 0 : 1;
                    if (b == cleanBase) return -1;
                    int k = b.OriginalError.CompareTo(a.OriginalError);
                    if (k != 0) return k;
                    return a.Rep.Address.CompareTo(b.Rep.Address);
                });
                res.AutoSucceeded = true;
                if (!hasEdited)
                    res.Summary = "自动识别成功：找到当前图片的完整照片缓存 " + chosen.Rep.AddressHex + "（" + chosen.Rep.DimensionText + "）。";
                else if (restored)
                    res.Summary = "自动识别成功：已按改动量选择编辑版本并还原无水印预览 " + chosen.Rep.AddressHex + "（" + chosen.Rep.DimensionText + "）" + (genericFallback ? "（未找到D，使用内置通用水印模板）" : (usedStoredTemplate ? "（使用已保存或内置的水印参照模板）" : "")) + "。" ;
                else
                    res.Summary = "自动识别成功（原图确认的编辑版本）：推荐 " + chosen.Rep.AddressHex + "（" + chosen.Rep.DimensionText + "）；候选按原图误差从大到小排列。";
                return;
            }
            if (n == 1 && res.Groups[0].Members.Count >= 2)
            {
                // c_p_f_o original-only pictures often have one byte-identical cache
                // group with two or more copies. There is nothing to compare it with;
                // if the cluster filter kept it, it is the full photo cache to recommend.
                // Requiring duplicates avoids accepting a lone old/misaligned RGBA cluster;
                // in that case scanning continues and RGB24 can still find the real photo.
                ImageGroup only = res.Groups[0];
                res.Best = only;
                only.IsBest = true;
                only.Role = "当前缓存（推荐）";
                only.Note = "当前图片的完整照片缓存；逐字节一致副本 " + only.Members.Count.ToString() + " 个";
                res.AutoSucceeded = true;
                res.Summary = "自动识别成功：找到当前图片的完整照片缓存 " + only.Rep.AddressHex + "（" + width.ToString() + "×" + height.ToString() + " " + only.Rep.Format + "）。";
                return;
            }
            DiffInfo[,] diffs = new DiffInfo[n, n];
            int totalPairs = n * (n - 1) / 2;
            int donePairs = 0;
            for (int i = 0; i < n; i++)
            {
                for (int j = i + 1; j < n; j++)
                {
                    DiffInfo d = null;
                    if (!QuickTooDifferent(res.Groups[i].Rep.Rgb, res.Groups[j].Rep.Rgb, width, height))
                        d = ImageMath.ComputeDiff(res.Groups[i].Rep.Rgb, res.Groups[j].Rep.Rgb, width, height);
                    diffs[i, j] = d;
                    diffs[j, i] = d;
                    donePairs++;
                    if (donePairs % 24 == 0 || donePairs == totalPairs) progress("比较候选版本 " + donePairs.ToString() + "/" + totalPairs.ToString() + "...", 94 + (int)(5.0 * donePairs / Math.Max(1, totalPairs)), 100);
                }
            }
            for (int i = 0; i < n; i++)
            {
                int deg = 0; double sum = 0;
                for (int j = 0; j < n; j++)
                {
                    if (i == j) continue;
                    if (IsFullSparse(diffs[i, j])) { deg++; sum += diffs[i, j].FracGt2; }
                }
                res.Groups[i].SpreadDegree = deg;
                res.Groups[i].AvgSpreadDiff = deg > 0 ? sum / deg : double.MaxValue;
            }
            int bestIdx = -1;
            for (int i = 0; i < n; i++)
            {
                ImageGroup g = res.Groups[i];
                if (g.SpreadDegree <= 0) continue;
                if (bestIdx < 0) { bestIdx = i; continue; }
                ImageGroup cur = res.Groups[bestIdx];
                if (g.SpreadDegree > cur.SpreadDegree || (g.SpreadDegree == cur.SpreadDegree && g.AvgSpreadDiff < cur.AvgSpreadDiff - 1e-12)) bestIdx = i;
            }
            if (bestIdx >= 0)
            {
                // If the legacy best has two or more full-frame neighbours which are themselves
                // identical apart from 1-level rounding, the outlier is the watermarked preview
                // and those neighbours are the clean stages. Route this topology through the
                // wide classifier so roles and watermarked/clean labels remain accurate.
                if (bestIdx >= 0 && HasNearIdenticalSpreadNeighbours(diffs, n, bestIdx))
                {
                    if (TryClassifyWidePreview(res, diffs, n)) return;
                }
                res.Best = res.Groups[bestIdx];
                res.Best.IsBest = true;
                res.AutoSucceeded = true;
                int origIdx = -1;
                for (int i = 0; i < n; i++)
                {
                    if (i == bestIdx) continue;
                    DiffInfo d = diffs[bestIdx, i];
                    if (!IsLocalizedDiff(d)) continue;
                    if (origIdx < 0) { origIdx = i; continue; }
                    ImageGroup a = res.Groups[origIdx];
                    ImageGroup b = res.Groups[i];
                    // Prefer a pre-edit version that also explains the watermarked previews, then the closest local diff.
                    if (b.SpreadDegree > a.SpreadDegree || (b.SpreadDegree == a.SpreadDegree && d.FracGt2 < diffs[bestIdx, origIdx].FracGt2 - 1e-12)) origIdx = i;
                }
                if (origIdx >= 0)
                {
                    res.Original = res.Groups[origIdx];
                    res.Original.IsOriginal = true;
                    res.BestOriginalDiff = diffs[bestIdx, origIdx];
                }
            }
            if (bestIdx < 0 && TryClassifyWidePreview(res, diffs, n)) return;
            if (bestIdx < 0 && res.OriginalMatched)
            {
                // Some current pictures (often a c_p_f_o-only street/portrait shot)
                // have two variants but no watermarked-neighbour topology. The uploaded
                // original is stronger evidence than the old watermark heuristic, so
                // recommend the largest confirmed cluster instead of reporting failure.
                ImageGroup chosen = null;
                double chosenOriginalScore = double.MinValue;
                foreach (ImageGroup g in res.Groups)
                {
                    // Among variants that all still resemble the original, the edited
                    // preview is the outlier (e.g. a localized 换头部 edit has a noticeably
                    // higher original error than the near-identical c_p_f_o copies).
                    double sc = originalRef.MatchScore(SamplePhotoSignature(g.Rep.Rgb, width, height));
                    if (sc < originalThreshold && sc > chosenOriginalScore) { chosen = g; chosenOriginalScore = sc; }
                }
                if (chosen == null)
                {
                    foreach (ImageGroup g in res.Groups)
                    {
                        if (chosen == null || g.Members.Count > chosen.Members.Count) chosen = g;
                    }
                }
                if (chosen != null)
                {
                    res.Best = chosen;
                    chosen.IsBest = true;
                    chosen.Role = "已编辑（原图确认，推荐）";
                    chosen.Note = "原图确认范围内的最新编辑预览；原图误差 " + (chosenOriginalScore * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "%，逐字节一致副本 " + chosen.Members.Count.ToString() + " 个";
                    foreach (ImageGroup g in res.Groups)
                    {
                        if (g == chosen) continue;
                        g.Role = "原图/其他编辑阶段";
                        g.Note = "同样接近上传原图，但不是当前编辑预览";
                    }
                    res.AutoSucceeded = true;
                    res.Summary = "自动识别成功（原图确认的编辑版本）：推荐 " + chosen.Rep.AddressHex + "（" + chosen.Rep.DimensionText + "）。";
                    return;
                }
            }
            for (int i = 0; i < n; i++)
            {
                ImageGroup g = res.Groups[i];
                string note = "";
                if (g == res.Best)
                {
                    g.Role = "已编辑（推荐）";
                    note = "干净编辑层；" + g.SpreadDegree.ToString() + " 个水印近邻";
                }
                else if (g == res.Original)
                {
                    g.Role = "编辑前版本";
                    DiffInfo d = diffs[bestIdx, i];
                    note = string.Format("差 {0:N0} 像素({1:P2})，局部区域", d.CountAny, d.DiffFrac);
                }
                else if (bestIdx >= 0 && IsFullSparse(diffs[bestIdx, i]))
                {
                    g.Role = "带水印/近邻预览";
                    DiffInfo d = diffs[bestIdx, i];
                    note = string.Format("差 {0:N0} 像素({1:P2})，满幅零散", d.CountAny, d.DiffFrac);
                }
                else if (bestIdx >= 0 && IsLocalizedDiff(diffs[bestIdx, i]))
                {
                    g.Role = "其他编辑阶段";
                    DiffInfo d = diffs[bestIdx, i];
                    note = string.Format("差 {0:N0} 像素({1:P2})，局部区域", d.CountAny, d.DiffFrac);
                }
                else
                {
                    g.Role = "其他缓存图像";
                    if (bestIdx >= 0) note = "内容明显无关，非当前版本";
                    else note = "尚未确认当前版本";
                }
                if (g.Members.Count > 1) note += "；逐字节一致副本 " + g.Members.Count.ToString() + " 个";
                g.Note = note;
            }
            res.Groups.Sort(delegate(ImageGroup a, ImageGroup b)
            {
                int ra = a.IsBest ? 0 : (a.IsOriginal ? 1 : (a.Role == "带水印/近邻预览" ? 2 : 3));
                int rb = b.IsBest ? 0 : (b.IsOriginal ? 1 : (b.Role == "带水印/近邻预览" ? 2 : 3));
                if (ra != rb) return ra.CompareTo(rb);
                return a.Rep.Address.CompareTo(b.Rep.Address);
            });
            if (res.Best != null)
            {
                res.Summary = "自动识别成功：推荐干净编辑层 " + res.Best.Rep.AddressHex + "（" + res.Best.Rep.DimensionText + "），发现 " + res.Best.SpreadDegree.ToString() + " 个带水印近邻。";
            }
            else
            {
                res.Summary = "找到 " + res.Groups.Count.ToString() + " 个候选版本，但未形成水印近邻关系，无法自动确认当前编辑版。请在列表中选择候选并导出。";
            }
        }
    }
}
