using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace PixCakeMemExport
{
    /// <summary>The selected edited cache, with all information required by the HTTP layer.</summary>
    public sealed class ScannedImage
    {
        public byte[] Rgb;
        public int Width;
        public int Height;
        public string Sha256;
        public string Format;
        public string[] Addresses;
        public double OriginalErrorPercent;
    }

    public sealed class ScanOutcome
    {
        public bool Edited;
        public bool FoundOriginal;
        public bool Cancelled;
        public ScannedImage Image;
        public List<ScannedImage> Candidates;
        public string Summary = "";
        public string[] HitFormats;
        public bool UsedRelaxed;
        public double EffectiveThresholdPercent;
        public bool ThresholdAutoRaised;
    }

    internal sealed class CandidateHit
    {
        public ulong Address;
        public string Format;
        public byte[] Rgb;
        public string Hash;
        public double OriginalError;
    }

    internal sealed class ImageVariant
    {
        public string Hash;
        public string Format;
        public List<ulong> Addresses = new List<ulong>();
        public byte[] Rgb;
        public double OriginalError;
        public bool TornChecked;
        public bool Torn;
        public ulong MaxAddress { get { ulong m = 0; foreach (ulong a in Addresses) if (a > m) m = a; return m; } }
    }

    /// <summary>
    /// Finds PixCake preview buffers entirely from the original photo's signature. Every
    /// pass walks committed readable memory linearly, rejects row-wrap windows with a
    /// seam test, pre-scores 48x36 signatures, then reads only matching full buffers.
    /// </summary>
    public static class ImageScanner
    {
        internal struct SeamStats
        {
            public double AvgGradient;
            public double MaxColumn;
            public double Prominence;
            public double Mean;
            public double Std;
        }

        private const ulong ScanGrid = 1024UL * 1024UL;
        private const long MaxBufferBytes = 400L * 1024 * 1024;
        internal const int MaxCandidateImages = 8;

        public static ScanOutcome Scan(MemorySession memory, OriginalImage original, PreviewSize size, double thresholdPercent,
            Action<int, string> progress, Func<bool> cancelled, string[] allowedFormats = null, bool relaxedOnly = false,
            bool autoThreshold = false)
        {
            if (memory == null || original == null || size == null) throw new ArgumentNullException();
            if (thresholdPercent < 0.1 || thresholdPercent > 100.0) throw new ArgumentOutOfRangeException("thresholdPercent");
            int width = size.Width, height = size.Height;
            HashSet<string> allowedSet = null;
            if (allowedFormats != null && allowedFormats.Length > 0) allowedSet = new HashSet<string>(allowedFormats);
            // Auto-threshold is a safety net for a starting value set too low. It must never
            // escalate past the normal default and pull in unrelated high-error junk.
            const double AutoCeilingPercent = 15.0;
            const int MaxAutoRounds = 6;
            double currentThresholdPercent = thresholdPercent;
            bool autoRaised = false;
            int autoRounds = 0;
            ScanOutcome originalOnly = null;
            ScanOutcome bestEdited = null;
            List<string> observedFormats = new List<string>();

            while (true)
            {
                double threshold = currentThresholdPercent * 255.0 / 100.0;
                double bestNearMiss = double.MaxValue;
                ScanOutcome levelOriginalOnly = null;
                for (int pass = relaxedOnly ? 1 : 0; pass < 2; pass++)
                {
                    bool relaxed = pass == 1;
                    if (cancelled()) return Cancelled();
                    if (relaxed) Report(progress, 0, relaxedOnly
                        ? "继续使用高细节照片阈值并行检索（自适应）..."
                        : "严格阈值未确认原图，改用高细节照片阈值重试；下一次检索仍会并行执行...");

                    List<PixelFormatSpec> formats = new List<PixelFormatSpec>();
                    foreach (PixelFormatSpec candidateFormat in PixelMath.AutoFormats)
                    {
                        long needed = (long)width * height * candidateFormat.Bpp;
                        if (needed <= 0 || needed > MaxBufferBytes) continue;
                        if (allowedSet != null && !allowedSet.Contains(candidateFormat.Name)) continue;
                        formats.Add(candidateFormat);
                    }
                    if (formats.Count == 0 && allowedSet != null)
                    {
                        // A stale hint must never hide a valid format set.
                        foreach (PixelFormatSpec candidateFormat in PixelMath.AutoFormats)
                        {
                            long needed = (long)width * height * candidateFormat.Bpp;
                            if (needed > 0 && needed <= MaxBufferBytes) formats.Add(candidateFormat);
                        }
                    }
                    if (formats.Count == 0)
                    {
                        Report(progress, 100, "没有可检索的缓存格式（单张缓冲超过上限）。");
                        continue;
                    }

                    string prefix = autoRaised
                        ? "自动阈值 " + currentThresholdPercent.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                        : (relaxed ? "高细节阈值" : "严格阈值");
                    ParallelProgress tracker = new ParallelProgress(progress, formats, prefix);
                    tracker.Start();
                    List<MemoryRegion> regions = memory.EnumReadableRegions();
                    Task<List<CandidateHit>>[] tasks = new Task<List<CandidateHit>>[formats.Count];
                    double[][] nearMiss = new double[formats.Count][];
                    for (int fi = 0; fi < formats.Count; fi++)
                    {
                        int job = fi;
                        PixelFormatSpec fmt = formats[fi];
                        nearMiss[fi] = new double[] { double.MaxValue };
                        double[] nearSlot = nearMiss[fi];
                        tasks[fi] = Task.Factory.StartNew<List<CandidateHit>>(delegate
                        {
                            return ScanFormat(memory, width, height, fmt, relaxed, original, threshold, regions,
                                delegate(double fraction) { tracker.Job(job, fraction); }, cancelled, nearSlot);
                        }, TaskCreationOptions.LongRunning);
                    }

                    // Wait for every layout thread before classifying candidates. A clean edit
                    // found by one layout must not race ahead of another layout still reading.
                    Task.WaitAll(tasks);
                    tracker.Complete();
                    if (cancelled()) return Cancelled();
                    for (int fi = 0; fi < formats.Count; fi++)
                        if (nearMiss[fi][0] < bestNearMiss) bestNearMiss = nearMiss[fi][0];
                    List<CandidateHit> allHits = new List<CandidateHit>();
                    for (int fi = 0; fi < tasks.Length; fi++) allHits.AddRange(tasks[fi].Result);
                    if (allHits.Count == 0) continue;
                    allHits = ResolveChannelAliases(allHits);
                    List<string> hitFormats = new List<string>();
                    foreach (CandidateHit hit in allHits) if (!hitFormats.Contains(hit.Format)) hitFormats.Add(hit.Format);
                    foreach (string format in hitFormats) if (!observedFormats.Contains(format)) observedFormats.Add(format);
                    ScanOutcome result = Analyze(allHits, width, height);
                    result.HitFormats = observedFormats.ToArray();
                    result.UsedRelaxed = relaxed;
                    result.EffectiveThresholdPercent = currentThresholdPercent;
                    result.ThresholdAutoRaised = autoRaised;
                    if (result.Edited)
                    {
                        bool shouldTryHigher = false;
                        if (autoThreshold && autoRounds < MaxAutoRounds && bestNearMiss != double.MaxValue && result.Image != null)
                        {
                            double candidateNearPercent = bestNearMiss * 100.0 / 255.0;
                            // A low threshold can first surface a nearly-original frame.
                            // If a larger near miss exists, try to include that real edit too.
                            if (result.Image.OriginalErrorPercent < 0.5
                                && candidateNearPercent < AutoCeilingPercent - 0.01
                                && candidateNearPercent > result.Image.OriginalErrorPercent + 0.8
                                && candidateNearPercent > currentThresholdPercent + 0.005) shouldTryHigher = true;
                        }
                        if (!shouldTryHigher)
                        {
                            if (autoRaised)
                                result.Summary = "已自动将匹配阈值从 " + thresholdPercent.ToString("0.0", CultureInfo.InvariantCulture)
                                    + "% 提高到 " + currentThresholdPercent.ToString("0.0", CultureInfo.InvariantCulture)
                                    + "% 后找到结果。" + result.Summary;
                            return result;
                        }
                        if (bestEdited == null || result.Image.OriginalErrorPercent > bestEdited.Image.OriginalErrorPercent) bestEdited = result;
                        break;
                    }
                    if (result.FoundOriginal)
                    {
                        if (result.Image == null)
                        {
                            // The strict pass found only rejected partial frames. The
                            // high-detail pass may still recover the finished frame, so do
                            // not let an incomplete strict result end the search early.
                            if (levelOriginalOnly == null) levelOriginalOnly = result;
                            continue;
                        }
                        levelOriginalOnly = result;
                        break;
                    }
                }

                if (levelOriginalOnly != null && originalOnly == null) originalOnly = levelOriginalOnly;

                // Smart threshold: only raise it when a seam-valid frame was actually just
                // above the current signature gate. This avoids blind rescanning at high
                // thresholds while an edit does not yet exist.
                if (!autoThreshold || cancelled() || autoRounds >= MaxAutoRounds) break;
                if (bestNearMiss == double.MaxValue) break;
                double nearPercent = bestNearMiss * 100.0 / 255.0;
                if (nearPercent >= AutoCeilingPercent - 0.01) break;
                double nextPercent = Math.Min(AutoCeilingPercent, nearPercent + 1.0);
                if (nextPercent <= currentThresholdPercent + 0.005) break;
                currentThresholdPercent = nextPercent;
                autoRaised = true;
                autoRounds++;
                Report(progress, 0, "发现接近匹配的编辑候选（签名误差 " + nearPercent.ToString("F2", CultureInfo.InvariantCulture)
                    + "%），自动将匹配阈值提高到 " + nextPercent.ToString("F1", CultureInfo.InvariantCulture) + "% 并重试...");
            }

            if (bestEdited != null)
            {
                bestEdited.EffectiveThresholdPercent = currentThresholdPercent;
                bestEdited.ThresholdAutoRaised = autoRaised;
                bestEdited.HitFormats = observedFormats.ToArray();
                if (autoRaised)
                    bestEdited.Summary = "已自动将匹配阈值从 " + thresholdPercent.ToString("0.0", CultureInfo.InvariantCulture)
                        + "% 提高到 " + currentThresholdPercent.ToString("0.0", CultureInfo.InvariantCulture)
                        + "% 后找到结果。" + bestEdited.Summary;
                return bestEdited;
            }
            if (originalOnly != null)
            {
                originalOnly.EffectiveThresholdPercent = currentThresholdPercent;
                originalOnly.ThresholdAutoRaised = autoRaised;
                originalOnly.HitFormats = observedFormats.ToArray();
                if (autoRaised)
                    originalOnly.Summary = "已自动将匹配阈值提高到 " + currentThresholdPercent.ToString("0.0", CultureInfo.InvariantCulture)
                        + "% 仍未找到编辑版本。" + originalOnly.Summary;
                return originalOnly;
            }
            ScanOutcome empty = new ScanOutcome();
            empty.Summary = "未在内存中找到 " + width.ToString() + "×" + height.ToString() + " 的完整照片缓存。请确认 PixCake 当前图片与该原图一致，且预览已加载；如果已确认一致且编辑预览已加载，也可能是匹配阈值偏低，可提高匹配阈值后重试。";
            empty.EffectiveThresholdPercent = currentThresholdPercent;
            empty.ThresholdAutoRaised = autoRaised;
            empty.HitFormats = observedFormats.ToArray();
            return empty;
        }

        private static ScanOutcome Cancelled()
        {
            ScanOutcome outcome = new ScanOutcome();
            outcome.Cancelled = true;
            outcome.Summary = "扫描已取消。";
            return outcome;
        }

        private static void Report(Action<int, string> progress, int percent, string message)
        {
            if (progress == null) return;
            try { progress(percent, message); } catch { }
        }

        /// <summary>Aggregates one fraction from each layout thread into a single 0..100 value.</summary>
        private sealed class ParallelProgress
        {
            private readonly object gate = new object();
            private readonly Action<int, string> progress;
            private readonly List<PixelFormatSpec> formats;
            private readonly double[] fractions;
            private readonly int[] percents;
            private readonly string prefix;
            private int lastPercent = 0;

            public ParallelProgress(Action<int, string> progress, List<PixelFormatSpec> formats, string prefix)
            {
                this.progress = progress;
                this.formats = formats;
                this.prefix = prefix;
                fractions = new double[formats.Count];
                percents = new int[formats.Count];
            }

            public void Start()
            {
                Report(progress, 0, prefix + "：并行检索 " + formats.Count.ToString() + " 种缓存格式（每种 1 个线程）...");
            }

            public void Job(int index, double fraction)
            {
                if (fraction < 0.0) fraction = 0.0;
                if (fraction > 1.0) fraction = 1.0;
                int overall = 0;
                string text = null;
                lock (gate)
                {
                    fractions[index] = fraction;
                    percents[index] = Math.Min(100, (int)Math.Floor(fraction * 100.0));
                    double sum = 0.0;
                    for (int i = 0; i < fractions.Length; i++) sum += fractions[i];
                    overall = (int)Math.Floor(sum * 100.0 / fractions.Length);
                    if (overall > 99) overall = 99;
                    if (overall > lastPercent)
                    {
                        lastPercent = overall;
                        StringBuilder builder = new StringBuilder();
                        builder.Append(prefix).Append("：并行检索 ").Append(formats.Count).Append(" 线程");
                        for (int i = 0; i < formats.Count; i++)
                        {
                            builder.Append(i == 0 ? "：" : " · ").Append(formats[i].Name).Append(' ').Append(percents[i]).Append('%');
                        }
                        text = builder.ToString();
                    }
                }
                if (text != null) Report(progress, overall, text);
            }

            public void Complete()
            {
                lock (gate)
                {
                    for (int i = 0; i < fractions.Length; i++) { fractions[i] = 1.0; percents[i] = 100; }
                    lastPercent = 100;
                }
                Report(progress, 100, prefix + "：全部 " + formats.Count.ToString() + " 个检索线程已完成，正在匹配编辑结果...");
            }
        }

        private static List<CandidateHit> ScanFormat(MemorySession memory, int width, int height, PixelFormatSpec fmt,
            bool relaxed, OriginalImage original, double threshold, List<MemoryRegion> regions,
            Action<double> reportFraction, Func<bool> cancelled, double[] nearMiss)
        {
            List<CandidateHit> found = new List<CandidateHit>();
            long needLong = (long)width * height * fmt.Bpp;
            if (needLong <= 0 || needLong > MaxBufferBytes)
            {
                if (reportFraction != null) reportFraction(1.0);
                return found;
            }
            int need = (int)needLong;
            HashSet<ulong> addressSet = new HashSet<ulong>();
            foreach (MemoryRegion region in regions)
            {
                if (region.Size < (ulong)need) continue;
                addressSet.Add(region.Base);
                ulong first = (region.Base + ScanGrid - 1) / ScanGrid * ScanGrid;
                if (first < region.Base) first = region.Base;
                ulong last = region.Base + region.Size - (ulong)need;
                ulong address = first;
                while (address <= last)
                {
                    addressSet.Add(address);
                    if (last - address < ScanGrid) break;
                    address += ScanGrid;
                }
            }
            List<ulong> addresses = new List<ulong>(addressSet);
            addresses.Sort();
            if (addresses.Count == 0)
            {
                if (reportFraction != null) reportFraction(1.0);
                return found;
            }
            if (reportFraction != null) reportFraction(0.0);

            int[] xs, ys;
            BuildSignatureCoordinates(width, height, out xs, out ys);
            int rowBytes = checked(width * fmt.Bpp);
            for (int i = 0; i < addresses.Count; i++)
            {
                if (cancelled()) break;
                ulong address = addresses[i];
                SeamStats stats;
                if (!TrySampleSeam(memory, address, width, height, fmt, relaxed, out stats)) continue;
                bool readOkay;
                double score = MemoryMatchScore(memory, address, rowBytes, fmt, xs, ys, original, out readOkay);
                if (!readOkay) continue;
                if (score >= threshold)
                {
                    // Remember near misses without reading the full frame. They let the
                    // scanner raise its threshold only when there is real evidence of an edit.
                    if (nearMiss != null && score < nearMiss[0]) nearMiss[0] = score;
                    continue;
                }
                byte[] raw = memory.ReadChunked(address, need);
                if (raw == null) continue;
                byte[] rgb = PixelMath.ConvertToRgb24(raw, width, height, fmt);
                CandidateHit hit = new CandidateHit();
                hit.Address = address;
                hit.Format = fmt.Name;
                hit.Rgb = rgb;
                hit.Hash = PixelMath.Sha256Hex(rgb);
                hit.OriginalError = score;
                found.Add(hit);
                if (reportFraction != null && (i & 15) == 0)
                    reportFraction((double)i / addresses.Count);
            }
            if (reportFraction != null) reportFraction(1.0);
            return found;
        }

        private static void BuildSignatureCoordinates(int width, int height, out int[] xs, out int[] ys)
        {
            ys = new int[OriginalImage.SigH];
            xs = new int[OriginalImage.SigW];
            for (int yy = 0; yy < ys.Length; yy++)
            {
                int y = (int)(((long)yy * height + height / 2) / OriginalImage.SigH);
                ys[yy] = Math.Min(height - 1, y);
            }
            for (int xx = 0; xx < xs.Length; xx++)
            {
                int x = (int)(((long)xx * width + width / 2) / OriginalImage.SigW);
                xs[xx] = Math.Min(width - 1, x);
            }
        }

        /// <summary>Score a candidate before allocating its full RGB buffer.</summary>
        private static double MemoryMatchScore(MemorySession memory, ulong address, int rowBytes, PixelFormatSpec fmt,
            int[] xs, int[] ys, OriginalImage original, out bool readOkay)
        {
            readOkay = false;
            double sum = 0;
            int index = 0;
            byte[] row = null;
            int lastY = -1;
            for (int yy = 0; yy < ys.Length; yy++)
            {
                if (ys[yy] != lastY)
                {
                    row = memory.Read(address + (ulong)ys[yy] * (ulong)rowBytes, rowBytes);
                    if (row == null) return double.MaxValue;
                    lastY = ys[yy];
                }
                for (int xx = 0; xx < xs.Length; xx++)
                {
                    int offset = xs[xx] * fmt.Bpp;
                    sum += Math.Abs((double)row[offset + fmt.R] - original.Signature[index++]);
                    sum += Math.Abs((double)row[offset + fmt.G] - original.Signature[index++]);
                    sum += Math.Abs((double)row[offset + fmt.B] - original.Signature[index++]);
                }
            }
            readOkay = true;
            return sum / original.Signature.Length;
        }

        private static bool TrySampleSeam(MemorySession memory, ulong address, int width, int height,
            PixelFormatSpec fmt, bool relaxed, out SeamStats stats)
        {
            stats = new SeamStats();
            if (width < 16 || height < 16) return false;
            int rowBytes = checked(width * fmt.Bpp);
            double[] colSums = new double[width - 1];
            double sumGrad = 0, sumPix = 0, sumSq = 0;
            long pixCount = 0;
            int totalRows = 0;
            int step = Math.Max(1, height / 32);
            for (int y = 0; y < height; y += step)
            {
                byte[] data = memory.Read(address + (ulong)y * (ulong)rowBytes, rowBytes);
                if (data == null) return false;
                int pr = data[fmt.R], pg = data[fmt.G], pb = data[fmt.B];
                sumPix += pr + pg + pb;
                sumSq += pr * pr + pg * pg + pb * pb;
                pixCount += 3;
                for (int x = 1; x < width; x++)
                {
                    int o = x * fmt.Bpp;
                    int nr = data[o + fmt.R], ng = data[o + fmt.G], nb = data[o + fmt.B];
                    int diff = Math.Abs(nr - pr) + Math.Abs(ng - pg) + Math.Abs(nb - pb);
                    colSums[x - 1] += diff;
                    sumGrad += diff;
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
            double maxValue = -1;
            // A real photo may have a dark border on its outer edge (the source PNG
            // here has one on the right). A border gradient is not a wrap seam, so
            // evaluate the maximum column and its prominence only inside a small
            // edge margin. The average gradient and frame checks still use the whole frame.
            int margin = SeamEdgeMargin(width);
            int searchStart = margin;
            int searchEnd = width - 2 - margin;
            if (searchEnd < searchStart) { searchStart = 0; searchEnd = width - 2; }
            int maxIndex = searchStart;
            for (int x = searchStart; x <= searchEnd; x++)
            {
                double value = colSums[x] / totalRows;
                colSums[x] = value;
                if (value > maxValue) { maxValue = value; maxIndex = x; }
            }
            stats.MaxColumn = maxValue;
            List<double> neighbours = new List<double>();
            int lo = Math.Max(searchStart, maxIndex - 20), hi = Math.Min(searchEnd, maxIndex + 20);
            for (int x = lo; x <= hi; x++)
                if (Math.Abs(x - maxIndex) > 2) neighbours.Add(colSums[x]);
            double median = 0;
            if (neighbours.Count > 0) { neighbours.Sort(); median = neighbours[neighbours.Count / 2]; }
            stats.Prominence = maxValue - median;
            return SeamWithinLimits(stats, relaxed);
        }

        /// <summary>
        /// Seam-prefilter limits. The average horizontal gradient is only a detail guard:
        /// a finished high-detail photo (thatch, foliage, fabric) can legitimately have an
        /// average neighbour difference above 20/255. The actual wrap detection relies on
        /// the maximum column gradient and its prominence over nearby columns.
        /// </summary>
        internal static bool SeamWithinLimits(SeamStats stats, bool relaxed)
        {
            if (relaxed)
                return stats.AvgGradient < 80.0 && stats.MaxColumn < 120.0 && stats.Prominence < 110.0 && stats.Std > 10.0 && stats.Mean > 15.0 && stats.Mean < 245.0;
            return stats.AvgGradient < 25.0 && stats.MaxColumn < 55.0 && stats.Prominence < 35.0 && stats.Std > 10.0 && stats.Mean > 15.0 && stats.Mean < 245.0;
        }

        /// <summary>Outer columns ignored when looking for a vertical wrap seam.</summary>
        internal static int SeamEdgeMargin(int width)
        {
            return Math.Max(4, width / 100);
        }

        private static bool IsTorn(ImageVariant v, int width, int height)
        {
            if (!v.TornChecked)
            {
                v.Torn = IsTornFrame(v.Rgb, width, height);
                v.TornChecked = true;
            }
            return v.Torn;
        }

        /// <summary>
        /// A finished photo's row statistics vary smoothly. Reject partial/compositor frames:
        /// all-uniform or all-repeated readback, black/low-variance bands with abrupt jumps,
        /// hard switches between solid colour bands, and many medium motion bands.
        /// </summary>
        internal static bool IsTornFrame(byte[] rgb, int width, int height)
        {
            int bytesPerRow = checked(width * 3);
            int flatRows = 0;      // mixed-RGB variance < 4 (legacy, calibrated against black/grey bands)
            int uniformRows = 0;   // each channel is nearly constant across the row (includes saturated bands)
            int bigJumps = 0;
            int mediumJumps = 0;
            int identicalRows = 0;
            int bandSwitches = 0;
            double maxJump = 0.0;
            double previousMean = -1.0;
            bool previousUniform = false;
            byte[] previous = new byte[bytesPerRow];
            for (int y = 0; y < height; y++)
            {
                int start = y * bytesPerRow;
                long sum = 0, squares = 0, rowDifference = 0;
                long rSum = 0, gSum = 0, bSum = 0, rSquares = 0, gSquares = 0, bSquares = 0;
                for (int x = 0; x < bytesPerRow; x += 3)
                {
                    int r = rgb[start + x], g = rgb[start + x + 1], b = rgb[start + x + 2];
                    sum += r + g + b;
                    squares += (long)r * r + (long)g * g + (long)b * b;
                    rSum += r; gSum += g; bSum += b;
                    rSquares += (long)r * r; gSquares += (long)g * g; bSquares += (long)b * b;
                    if (y > 0)
                        rowDifference += Math.Abs(r - previous[x]) + Math.Abs(g - previous[x + 1]) + Math.Abs(b - previous[x + 2]);
                }
                double mean = sum / (double)bytesPerRow;
                double variance = squares / (double)bytesPerRow - mean * mean;
                if (variance < 4.0) flatRows++;
                // A solid green/cyan/magenta band has high mixed-RGB variance because its
                // channels differ, but zero spatial variance inside each channel. Testing
                // channels separately is what lets colour-band junk be recognised.
                double mr = rSum / (double)width, mg = gSum / (double)width, mb = bSum / (double)width;
                bool uniform = rSquares / (double)width - mr * mr < 4.0
                    && gSquares / (double)width - mg * mg < 4.0
                    && bSquares / (double)width - mb * mb < 4.0;
                if (uniform) uniformRows++;
                if (y > 0)
                {
                    double jump = Math.Abs(mean - previousMean);
                    if (jump > maxJump) maxJump = jump;
                    if (jump >= 40.0) bigJumps++;
                    if (jump >= 20.0) mediumJumps++;
                    double pixelDiff = rowDifference / (double)bytesPerRow;
                    if (pixelDiff < 0.01) identicalRows++;
                    // A hard cut between two whole solid-colour bands is a compositor/
                    // readback artifact even when both bands have similar luminance.
                    if (pixelDiff >= 15.0 && uniform && previousUniform) bandSwitches++;
                }
                previousMean = mean;
                previousUniform = uniform;
                Buffer.BlockCopy(rgb, start, previous, 0, bytesPerRow);
            }
            double flatFraction = flatRows / (double)height;
            double uniformFraction = uniformRows / (double)height;
            // An almost entirely flat or entirely repeated frame is not a usable preview;
            // this catches all-zero / untouched readback without rejecting studio photos
            // that legitimately have a large uniform background.
            if (uniformFraction >= 0.98) return true;
            if (identicalRows >= (int)(height * 0.98)) return true;
            // Abrupt cuts need low-variance bands to count as torn. Screenshots, wallpapers
            // and graphics with crisp horizontal edges can legitimately have many row cuts.
            if (flatFraction >= 0.02 && bigJumps >= 3 && maxJump >= 40.0) return true;
            if (flatFraction >= 0.10 && bigJumps >= 2) return true;
            if (flatFraction >= 0.05 && maxJump >= 60.0) return true;
            // Many medium jumps with smooth row content: motion blur / compositor bands.
            if (mediumJumps >= Math.Max(4, height / 20) && maxJump >= 20.0) return true;
            // Several hard switches between solid bands (e.g. grey -> green -> magenta)
            // remain suspicious even when the band luminances are almost identical.
            if (bandSwitches >= 2 && uniformFraction >= 0.05) return true;
            return false;
        }

        /// <summary>
        /// The same 4-byte buffer is visible as RGBA32/RGBX32 and as BGRA32/BGRX32.
        /// Reading it both ways produces an extra RGB-swapped image (e.g. a blue cast).
        /// At one address only one channel order can be real: prefer the interpretation
        /// that also exists as a native RGB24 buffer, then the one with the lower
        /// original-photo signature error.
        /// </summary>
        private static List<CandidateHit> ResolveChannelAliases(List<CandidateHit> hits)
        {
            HashSet<string> rgb24Hashes = new HashSet<string>();
            Dictionary<string, int> hashCounts = new Dictionary<string, int>();
            foreach (CandidateHit hit in hits)
            {
                if (hit.Format == "RGB24") rgb24Hashes.Add(hit.Hash);
                int count; hashCounts.TryGetValue(hit.Hash, out count); hashCounts[hit.Hash] = count + 1;
            }
            Dictionary<ulong, List<CandidateHit>> byAddress = new Dictionary<ulong, List<CandidateHit>>();
            foreach (CandidateHit hit in hits)
            {
                List<CandidateHit> group;
                if (!byAddress.TryGetValue(hit.Address, out group)) { group = new List<CandidateHit>(); byAddress[hit.Address] = group; }
                group.Add(hit);
            }
            HashSet<CandidateHit> losing = new HashSet<CandidateHit>();
            foreach (List<CandidateHit> group in byAddress.Values)
            {
                if (group.Count <= 1) continue;
                CandidateHit keep = group[0];
                for (int i = 1; i < group.Count; i++)
                {
                    CandidateHit candidate = group[i];
                    bool candidateRgb = rgb24Hashes.Contains(candidate.Hash);
                    bool keepRgb = rgb24Hashes.Contains(keep.Hash);
                    if (candidateRgb != keepRgb) { if (candidateRgb) keep = candidate; continue; }
                    if (Math.Abs(candidate.OriginalError - keep.OriginalError) > 1e-9)
                    {
                        if (candidate.OriginalError < keep.OriginalError) keep = candidate;
                        continue;
                    }
                    if (hashCounts[candidate.Hash] > hashCounts[keep.Hash]) keep = candidate;
                }
                foreach (CandidateHit hit in group)
                    if (hit.Hash != keep.Hash) losing.Add(hit);
            }
            if (losing.Count == 0) return hits;
            List<CandidateHit> resolved = new List<CandidateHit>(hits.Count - losing.Count);
            foreach (CandidateHit hit in hits) if (!losing.Contains(hit)) resolved.Add(hit);
            return resolved;
        }

        /// <summary>
        /// Groups identical buffers, rejects the untouched original and unfinished
        /// in-progress frames, prefers the pixel format that best matches the edit, then
        /// returns the newest complete frame by allocation address. When that newest frame
        /// is a sparse-overlay watermark copy, its cleaner twin from the same edit state is
        /// returned instead. No pixels are modified after reading.
        /// </summary>
        internal static ScanOutcome Analyze(List<CandidateHit> hits, int width, int height)
        {
            if (hits == null || hits.Count == 0) return new ScanOutcome();
            Dictionary<string, ImageVariant> map = new Dictionary<string, ImageVariant>();
            foreach (CandidateHit hit in hits)
            {
                ImageVariant variant;
                if (!map.TryGetValue(hit.Hash, out variant))
                {
                    variant = new ImageVariant();
                    variant.Hash = hit.Hash;
                    variant.Format = hit.Format;
                    variant.Rgb = hit.Rgb;
                    variant.OriginalError = hit.OriginalError;
                    map[hit.Hash] = variant;
                }
                variant.Addresses.Add(hit.Address);
            }
            List<ImageVariant> variants = new List<ImageVariant>(map.Values);
            ImageVariant cleanBase = variants[0];
            foreach (ImageVariant v in variants)
                if (v.OriginalError < cleanBase.OriginalError) cleanBase = v;
            cleanBase.Addresses.Sort();
            bool cleanBaseIsOriginal = cleanBase.OriginalError * 100.0 / 255.0 < 0.5;
            List<ImageVariant> valid = new List<ImageVariant>();
            foreach (ImageVariant variant in variants)
            {
                if (cleanBaseIsOriginal && variant == cleanBase) continue;
                if (IsTorn(variant, width, height)) continue;
                valid.Add(variant);
            }
            ImageVariant chosen = null;
            string preferredFormat = null;
            ImageVariant preview = null;
            if (valid.Count > 0)
            {
                // The app can expose the same frame in multiple pixel formats. Pick the
                // format whose best variant is closest to the original; a higher-address
                // RGBA/RGBX buffer can be a stale compositor atlas.
                double bestFormatError = double.MaxValue;
                ulong bestFormatAddress = 0;
                foreach (ImageVariant variant in valid)
                {
                    bool better = variant.OriginalError < bestFormatError - 1e-12
                        || (Math.Abs(variant.OriginalError - bestFormatError) <= 1e-12 && variant.MaxAddress > bestFormatAddress);
                    if (!better) continue;
                    bestFormatError = variant.OriginalError;
                    bestFormatAddress = variant.MaxAddress;
                    preferredFormat = variant.Format;
                }
                // The newest buffer in that format is the frame PixCake just rendered for
                // display. If it carries a sparse watermark overlay, the app also keeps the
                // clean frame it was made from; prefer that cleaner twin. Only the newest
                // frame's twin is considered so a real, subtle newer edit is never mistaken
                // for (and replaced by) an older clean state.
                foreach (ImageVariant variant in valid)
                {
                    if (!string.Equals(variant.Format, preferredFormat, StringComparison.Ordinal)) continue;
                    if (preview == null || variant.MaxAddress > preview.MaxAddress) preview = variant;
                }
                if (preview != null)
                {
                    chosen = preview;
                    foreach (ImageVariant variant in valid)
                    {
                        if (!string.Equals(variant.Format, preferredFormat, StringComparison.Ordinal)) continue;
                        if (ReferenceEquals(variant, preview)) continue;
                        if (!AreWatermarkTwins(preview, variant, width, height)) continue;
                        if (variant.OriginalError < chosen.OriginalError - 1e-9) chosen = variant;
                    }
                }
            }
            if (chosen == null)
            {
                if (cleanBaseIsOriginal) return OriginalOnly(cleanBase, width, height);
                ScanOutcome incomplete = new ScanOutcome();
                incomplete.FoundOriginal = true;
                incomplete.Summary = "已找到编辑候选，但完整帧校验未通过（疑似渲染中间帧）；继续检测中...";
                return incomplete;
            }
            List<ScannedImage> candidates = BuildCandidates(chosen, preferredFormat, cleanBase,
                cleanBaseIsOriginal, valid, width, height);
            ScannedImage image = candidates[0];
            ScanOutcome outcome = new ScanOutcome();
            outcome.Edited = true;
            outcome.FoundOriginal = true;
            outcome.Image = image;
            outcome.Candidates = candidates;
            outcome.Summary = "已提取 " + candidates.Count.ToString(CultureInfo.InvariantCulture)
                + " 个不同完整候选（已合并近似重复帧）。";
            return outcome;
        }

        private static List<ScannedImage> BuildCandidates(ImageVariant chosen, string preferredFormat,
            ImageVariant cleanBase, bool cleanBaseIsOriginal, List<ImageVariant> valid, int width, int height)
        {
            List<ImageVariant> alternatives = new List<ImageVariant>();
            foreach (ImageVariant variant in valid)
            {
                if (ReferenceEquals(variant, chosen)) continue;
                if (cleanBaseIsOriginal && ReferenceEquals(variant, cleanBase)) continue;
                alternatives.Add(variant);
            }
            alternatives.Sort(delegate(ImageVariant a, ImageVariant b)
            {
                bool aPreferred = string.Equals(a.Format, preferredFormat, StringComparison.Ordinal);
                bool bPreferred = string.Equals(b.Format, preferredFormat, StringComparison.Ordinal);
                if (aPreferred != bPreferred) return aPreferred ? -1 : 1;
                int compare = b.MaxAddress.CompareTo(a.MaxAddress);
                if (compare != 0) return compare;
                compare = a.OriginalError.CompareTo(b.OriginalError);
                if (compare != 0) return compare;
                return string.CompareOrdinal(a.Hash, b.Hash);
            });
            List<ImageVariant> ordered = new List<ImageVariant>();
            if (chosen != null) ordered.Add(chosen);
            ordered.AddRange(alternatives);
            List<ScannedImage> result = new List<ScannedImage>();
            HashSet<string> hashes = new HashSet<string>(StringComparer.Ordinal);
            List<ImageVariant> keptVariants = new List<ImageVariant>();
            foreach (ImageVariant variant in ordered)
            {
                if (!hashes.Add(variant.Hash)) continue;
                bool nearDuplicate = false;
                foreach (ImageVariant kept in keptVariants)
                {
                    if (variant.MaxAddress <= kept.MaxAddress
                        && IsNearDuplicate(kept, variant, width, height)) { nearDuplicate = true; break; }
                }
                if (nearDuplicate) continue;
                keptVariants.Add(variant);
                result.Add(ToScannedImage(variant, width, height));
                if (result.Count >= MaxCandidateImages) break;
            }
            return result;
        }

        // Multiple buffers often hold older near-identical copies of the same rendered
        // effect. Merge only an older frame (address not above the kept representative)
        // that is visually near-identical; a newer frame is always retained even if it is
        // similar, so a subtle latest edit can never be merged away.
        private static bool IsNearDuplicate(ImageVariant a, ImageVariant b, int width, int height)
        {
            if (a == null || b == null || ReferenceEquals(a, b)) return false;
            if (a.Rgb == null || b.Rgb == null || a.Rgb.Length != b.Rgb.Length) return false;
            long pixels = (long)width * height;
            if (pixels <= 0 || a.Rgb.Length != pixels * 3) return false;
            const int maxPerChannel = 48;
            const double maxMeanMaxChannel = 0.75;
            long totalMax = 0;
            int offset = 0;
            for (long i = 0; i < pixels; i++, offset += 3)
            {
                int dr = Math.Abs((int)a.Rgb[offset] - b.Rgb[offset]);
                int dg = Math.Abs((int)a.Rgb[offset + 1] - b.Rgb[offset + 1]);
                int db = Math.Abs((int)a.Rgb[offset + 2] - b.Rgb[offset + 2]);
                int max = Math.Max(dr, Math.Max(dg, db));
                if (max > maxPerChannel) return false;
                totalMax += max;
            }
            return (double)totalMax / pixels <= maxMeanMaxChannel;
        }

        private static ScannedImage ToScannedImage(ImageVariant variant, int width, int height)
        {
            variant.Addresses.Sort();
            ScannedImage image = new ScannedImage();
            image.Rgb = variant.Rgb;
            image.Width = width; image.Height = height;
            image.Sha256 = variant.Hash;
            image.Format = variant.Format;
            List<string> addresses = new List<string>();
            foreach (ulong address in variant.Addresses) addresses.Add("0x" + address.ToString("X", CultureInfo.InvariantCulture));
            image.Addresses = addresses.ToArray();
            image.OriginalErrorPercent = variant.OriginalError * 100.0 / 255.0;
            return image;
        }

        private static bool AreWatermarkTwins(ImageVariant a, ImageVariant b, int width, int height)
        {
            if (a == null || b == null || ReferenceEquals(a, b)) return false;
            if (!string.Equals(a.Format, b.Format, StringComparison.Ordinal)) return false;
            if (a.Rgb == null || b.Rgb == null || a.Rgb.Length != b.Rgb.Length) return false;
            int bytesPerRow = checked(width * 3);
            if (a.Rgb.Length != checked(bytesPerRow * height)) return false;
            if (Math.Abs(a.OriginalError - b.OriginalError) > 8.0) return false;
            long changed = 0, brighter = 0, darker = 0, totalAbs = 0;
            int[] quadrants = new int[4];
            int halfWidth = width / 2, halfHeight = height / 2;
            for (int y = 0; y < height; y++)
            {
                int row = y * bytesPerRow;
                int quadrantRow = y >= halfHeight ? 2 : 0;
                for (int x = 0; x < width; x++)
                {
                    int p = row + x * 3;
                    int dr = (int)b.Rgb[p] - a.Rgb[p];
                    int dg = (int)b.Rgb[p + 1] - a.Rgb[p + 1];
                    int db = (int)b.Rgb[p + 2] - a.Rgb[p + 2];
                    int ar = Math.Abs(dr), ag = Math.Abs(dg), ab = Math.Abs(db);
                    totalAbs += ar + ag + ab;
                    if (Math.Max(ar, Math.Max(ag, ab)) < 8) continue;
                    changed++;
                    quadrants[quadrantRow + (x >= halfWidth ? 1 : 0)]++;
                    int luminanceDelta = dr + dg + db;
                    if (luminanceDelta > 0) brighter++;
                    else if (luminanceDelta < 0) darker++;
                }
            }
            double totalPixels = (double)width * height;
            double changedFraction = changed / totalPixels;
            if (changedFraction < 0.005 || changedFraction > 0.12) return false;
            if (totalAbs / (totalPixels * 3.0) > 2.0) return false;
            long minimumPerQuadrant = (long)(totalPixels / 4.0 * 0.001);
            for (int i = 0; i < 4; i++) if (quadrants[i] < minimumPerQuadrant) return false;
            long signed = brighter + darker;
            if (signed == 0) return false;
            if (Math.Max(brighter, darker) / (double)signed < 0.85) return false;
            return true;
        }

        private static ScanOutcome OriginalOnly(ImageVariant cleanBase, int width, int height)
        {
            ScannedImage image = new ScannedImage();
            image.Rgb = cleanBase.Rgb;
            image.Width = width; image.Height = height;
            image.Sha256 = PixelMath.Sha256Hex(cleanBase.Rgb);
            image.Format = cleanBase.Format;
            List<string> addresses = new List<string>();
            foreach (ulong address in cleanBase.Addresses) addresses.Add("0x" + address.ToString("X", CultureInfo.InvariantCulture));
            image.Addresses = addresses.ToArray();
            image.OriginalErrorPercent = cleanBase.OriginalError * 100.0 / 255.0;
            ScanOutcome outcome = new ScanOutcome();
            outcome.Edited = false;
            outcome.FoundOriginal = true;
            outcome.Image = image;
            outcome.Summary = "只确认到未编辑原图缓存，等待 PixCake 生成编辑版本。如果 PixCake 已完成编辑却一直停在这里，可能是匹配阈值偏低，可提高匹配阈值后重试。";
            return outcome;
        }
    }
}
