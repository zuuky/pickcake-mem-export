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
        public bool WatermarkRemoved;
        public string WatermarkSource;
    }

    public sealed class ScanOutcome
    {
        public bool Edited;
        public bool FoundOriginal;
        public bool Cancelled;
        public ScannedImage Image;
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
        public bool Dewatermarked;
        public double BeforeCorrelation;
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
        private struct SeamStats
        {
            public double AvgGradient;
            public double MaxColumn;
            public double Prominence;
            public double Mean;
            public double Std;
        }

        private const ulong ScanGrid = 1024UL * 1024UL;
        private const long MaxBufferBytes = 400L * 1024 * 1024;

        public static ScanOutcome Scan(MemorySession memory, OriginalImage original, PreviewSize size, double thresholdPercent,
            Action<int, string> progress, Func<bool> cancelled, string[] allowedFormats = null, bool relaxedOnly = false,
            bool autoThreshold = false, bool skipWatermarkRemoval = false)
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
                    ScanOutcome result = Analyze(allHits, original, width, height, skipWatermarkRemoval);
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
                            // A low threshold can first surface a nearly-original cleaned frame.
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
                        if (levelOriginalOnly == null) levelOriginalOnly = result;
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
                Report(progress, 100, prefix + "：全部 " + formats.Count.ToString() + " 个检索线程已完成，正在匹配编辑无水印结果...");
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
            int maxIndex = 0;
            for (int x = 0; x < width - 1; x++)
            {
                double value = colSums[x] / totalRows;
                colSums[x] = value;
                if (value > maxValue) { maxValue = value; maxIndex = x; }
            }
            stats.MaxColumn = maxValue;
            List<double> neighbours = new List<double>();
            int lo = Math.Max(0, maxIndex - 20), hi = Math.Min(width - 2, maxIndex + 20);
            for (int x = lo; x <= hi; x++)
                if (Math.Abs(x - maxIndex) > 2) neighbours.Add(colSums[x]);
            double median = 0;
            if (neighbours.Count > 0) { neighbours.Sort(); median = neighbours[neighbours.Count / 2]; }
            stats.Prominence = maxValue - median;
            if (relaxed)
                return stats.AvgGradient < 20.0 && stats.MaxColumn < 120.0 && stats.Prominence < 110.0 && stats.Std > 10.0 && stats.Mean > 15.0 && stats.Mean < 245.0;
            return stats.AvgGradient < 9.0 && stats.MaxColumn < 55.0 && stats.Prominence < 35.0 && stats.Std > 10.0 && stats.Mean > 15.0 && stats.Mean < 245.0;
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

        private static ScanOutcome Analyze(List<CandidateHit> hits, OriginalImage original, int width, int height, bool skipWatermarkRemoval)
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
            if (skipWatermarkRemoval) return AnalyzeHookClean(variants, cleanBase, width, height, original);
            string fallbackInfo = "";
            if (variants.Count == 1) return OriginalOnly(cleanBase, width, height);

            ImageVariant liveReference = null;
            foreach (ImageVariant v in variants)
            {
                if (v == cleanBase) continue;
                PixelDiff diff = PixelMath.ComputeDiff(cleanBase.Rgb, v.Rgb, width, height);
                if (!WatermarkCleaner.IsWatermarkDifference(diff)) continue;
                if (liveReference == null || v.OriginalError < liveReference.OriginalError) liveReference = v;
            }

            ImageVariant reference = liveReference;
            string watermarkSource = liveReference != null ? "live" : null;
            if (liveReference != null)
            {
                // Replace a poisoned cache before SaveIfMissing refuses to overwrite it.
                byte[] existing = WatermarkStore.Load(original.Sha256, width, height);
                if (existing != null)
                {
                    PixelDiff existingDiff = PixelMath.ComputeDiff(cleanBase.Rgb, existing, width, height);
                    if (!WatermarkCleaner.IsWatermarkDifference(existingDiff))
                        WatermarkStore.Delete(original.Sha256, width, height);
                }
                WatermarkStore.SaveIfMissing(original.Sha256, width, height, liveReference.Rgb);
            }
            else
            {
                byte[] cached = WatermarkStore.Load(original.Sha256, width, height);
                if (cached != null)
                {
                    // The cache belongs to the original file, not to the current edit stage.
                    // Validate it against this round's clean original before use; an earlier
                    // bad cache must not veto every clean edit candidate.
                    PixelDiff cachedDiff = PixelMath.ComputeDiff(cleanBase.Rgb, cached, width, height);
                    if (WatermarkCleaner.IsWatermarkDifference(cachedDiff))
                    {
                        reference = new ImageVariant();
                        reference.Hash = PixelMath.Sha256Hex(cached);
                        reference.Format = "cached";
                        reference.Rgb = cached;
                        reference.OriginalError = double.MaxValue;
                        watermarkSource = "cache";
                    }
                    else
                    {
                        WatermarkStore.Delete(original.Sha256, width, height);
                        fallbackInfo = "已忽略并移除与当前原图不一致的 D 缓存；";
                    }
                }
            }

            WatermarkModel model = null;
            if (reference != null) model = WatermarkModel.Fit(cleanBase.Rgb, reference.Rgb);
            foreach (ImageVariant v in variants)
            {
                if (v == cleanBase || v == reference) continue;
                if (model != null)
                {
                    v.BeforeCorrelation = WatermarkCleaner.Correlation(v.Rgb, cleanBase.Rgb, reference.Rgb);
                    byte[] cleaned = model.Invert(v.Rgb, cleanBase.Rgb, reference.Rgb);
                    double after = WatermarkCleaner.Correlation(cleaned, cleanBase.Rgb, reference.Rgb);
                    if (Math.Abs(after) < Math.Abs(v.BeforeCorrelation) - 0.02)
                    {
                        v.Rgb = cleaned;
                        v.Hash = PixelMath.Sha256Hex(cleaned);
                        v.Dewatermarked = true;
                        v.OriginalError = original.MatchScore(PixelMath.PhotoSignature(cleaned, width, height));
                    }
                }
            }

            List<ImageVariant> eligible = new List<ImageVariant>();
            if (reference != null)
            {
                foreach (ImageVariant v in variants)
                {
                    if (v == cleanBase || v == reference) continue;
                    // A genuinely clean edit stage has no watermark correlation. A failed
                    // inverse (correlation still high) must not be offered as clean output.
                    if (v.Dewatermarked || Math.Abs(v.BeforeCorrelation) < 0.25) eligible.Add(v);
                }
            }
            else
            {
                List<ImageVariant> ordered = new List<ImageVariant>(variants);
                ordered.Sort(delegate(ImageVariant x, ImageVariant y)
                {
                    int byError = y.OriginalError.CompareTo(x.OriginalError);
                    if (byError != 0) return byError;
                    return y.MaxAddress.CompareTo(x.MaxAddress);
                });

                // The highest match-error generation is the recent edit. PixCake can
                // retain several near-equal variants (clean/watermarked pairs or successive
                // local retouches) at adjacent allocations. Process that whole recent
                // generation with the precisely known watermark geometry, then use the
                // highest buffer address to pick the newest variant in the generation.
                const double recentTie = 0.10;
                ImageVariant newest = null;
                int cursor = 0;
                while (cursor < ordered.Count && newest == null)
                {
                    while (cursor < ordered.Count && (ordered[cursor] == cleanBase || IsTorn(ordered[cursor], width, height))) cursor++;
                    if (cursor >= ordered.Count) break;
                    double tierTop = ordered[cursor].OriginalError;
                    int end = cursor;
                    while (end < ordered.Count && ordered[end].OriginalError >= tierTop - recentTie) end++;
                    for (int i = cursor; i < end; i++)
                    {
                        ImageVariant v = ordered[i];
                        if (v == cleanBase || IsTorn(v, width, height)) continue;
                        bool wasWatermarked;
                        double watermarkCorrelation;
                        string cleanInfo;
                        byte[] processed = UniversalWatermarkFallback.TryCleanWithKnownTransform(v.Rgb, cleanBase.Rgb,
                            width, height, out wasWatermarked, out watermarkCorrelation, out cleanInfo);
                        if (processed == null) continue;
                        if (wasWatermarked)
                        {
                            v.Rgb = processed;
                            v.Hash = PixelMath.Sha256Hex(processed);
                            v.Dewatermarked = true;
                            v.OriginalError = original.MatchScore(PixelMath.PhotoSignature(processed, width, height));
                        }
                        else v.Dewatermarked = false;
                        if (newest == null || v.MaxAddress > newest.MaxAddress) newest = v;
                    }
                    // If this whole error tier failed its watermark checks, keep trying lower
                    // error candidates instead of falling through to a guessed cleanup.
                    cursor = end;
                }
                if (newest != null)
                {
                    watermarkSource = newest.Dewatermarked ? "template" : "none";
                    eligible.Add(newest);
                }
                else
                {
                    // No precise geometry: allow the universal template to register from
                    // unchanged pixels. If it cannot prove the watermark, wait rather than
                    // applying a legacy black-box mask that may keep or invent artifacts.
                    ImageVariant genericCandidate = null;
                    foreach (ImageVariant v in ordered)
                    {
                        if (v == cleanBase) continue;
                        if (IsTorn(v, width, height)) continue;
                        genericCandidate = v;
                        break;
                    }
                    if (genericCandidate != null)
                    {
                        string info;
                        byte[] generic = UniversalWatermarkFallback.TryRemove(genericCandidate.Rgb, cleanBase.Rgb, width, height, out info);
                        if (generic == null) fallbackInfo = info;
                        else
                        {
                            watermarkSource = "template";
                            genericCandidate.Rgb = generic;
                            genericCandidate.Hash = PixelMath.Sha256Hex(generic);
                            genericCandidate.Dewatermarked = true;
                            genericCandidate.OriginalError = original.MatchScore(PixelMath.PhotoSignature(generic, width, height));
                            eligible.Add(genericCandidate);
                        }
                    }
                }
            }

            if (eligible.Count == 0)
            {
                ScanOutcome stuck = new ScanOutcome();
                stuck.FoundOriginal = true;
                stuck.Summary = reference == null
                    ? "已找到编辑候选，但自动去水印未通过：" + fallbackInfo
                    : "已找到候选，但没有任何版本通过水印还原校验；继续检测中...";
                return stuck;
            }

            eligible.Sort(delegate(ImageVariant x, ImageVariant y)
            {
                int byError = y.OriginalError.CompareTo(x.OriginalError);
                if (byError != 0) return byError;
                return y.MaxAddress.CompareTo(x.MaxAddress);
            });
            ImageVariant chosen = null;
            foreach (ImageVariant v in eligible)
            {
                if (IsTorn(v, width, height)) continue;
                chosen = v;
                break;
            }
            if (chosen == null)
            {
                ScanOutcome incomplete = new ScanOutcome();
                incomplete.FoundOriginal = true;
                incomplete.Summary = "找到的编辑帧出现大面积黑带/横向撕裂，尚未渲染完整；继续检测中...";
                return incomplete;
            }
            chosen.Addresses.Sort();
            ScannedImage image = new ScannedImage();
            image.Rgb = chosen.Rgb;
            image.Width = width; image.Height = height;
            image.Sha256 = PixelMath.Sha256Hex(chosen.Rgb);
            image.Format = chosen.Format;
            List<string> addresses = new List<string>();
            foreach (ulong address in chosen.Addresses) addresses.Add("0x" + address.ToString("X", CultureInfo.InvariantCulture));
            image.Addresses = addresses.ToArray();
            image.OriginalErrorPercent = chosen.OriginalError * 100.0 / 255.0;
            image.WatermarkRemoved = chosen.Dewatermarked;
            image.WatermarkSource = chosen.Dewatermarked ? (watermarkSource ?? "none") : "none";

            ScanOutcome outcome = new ScanOutcome();
            outcome.Edited = true;
            outcome.FoundOriginal = true;
            outcome.Image = image;
            outcome.Summary = chosen.Dewatermarked
                ? "已提取编辑版本并去除水印（" + image.WatermarkSource + "，原图误差 " + image.OriginalErrorPercent.ToString("F2", CultureInfo.InvariantCulture) + "%）。"
                : "已提取无预览水印的编辑缓存（原图误差 " + image.OriginalErrorPercent.ToString("F2", CultureInfo.InvariantCulture) + "%）。";
            return outcome;
        }

        /// <summary>
        /// With the runtime hook active, PixCake's preview buffers no longer contain
        /// a watermark. Do not apply any in-process removal. Pick the newest complete
        /// edited buffer by its allocation address; the original preview (near-zero
        /// signature error) is excluded from the edited candidates.
        /// </summary>
        private static ScanOutcome AnalyzeHookClean(List<ImageVariant> variants, ImageVariant cleanBase, int width, int height, OriginalImage original)
        {
            bool cleanBaseIsOriginal = cleanBase.OriginalError * 100.0 / 255.0 < 0.5;
            ImageVariant chosen = null;
            foreach (ImageVariant variant in variants)
            {
                if (cleanBaseIsOriginal && variant == cleanBase) continue;
                if (IsTorn(variant, width, height)) continue;
                if (chosen == null || variant.MaxAddress > chosen.MaxAddress) chosen = variant;
            }
            if (chosen == null)
            {
                if (cleanBaseIsOriginal) return OriginalOnly(cleanBase, width, height);
                ScanOutcome incomplete = new ScanOutcome();
                incomplete.FoundOriginal = true;
                incomplete.Summary = "已找到编辑候选，但完整帧校验未通过（疑似渲染中间帧）；继续检测中...";
                return incomplete;
            }
            chosen.Addresses.Sort();
            ScannedImage image = new ScannedImage();
            image.Rgb = chosen.Rgb;
            image.Width = width; image.Height = height;
            image.Sha256 = PixelMath.Sha256Hex(chosen.Rgb);
            image.Format = chosen.Format;
            List<string> addresses = new List<string>();
            foreach (ulong address in chosen.Addresses) addresses.Add("0x" + address.ToString("X", CultureInfo.InvariantCulture));
            image.Addresses = addresses.ToArray();
            image.OriginalErrorPercent = chosen.OriginalError * 100.0 / 255.0;
            image.WatermarkRemoved = false;
            image.WatermarkSource = "hook";
            ScanOutcome outcome = new ScanOutcome();
            outcome.Edited = true;
            outcome.FoundOriginal = true;
            outcome.Image = image;
            outcome.Summary = "已提取 Hook 后的最新完整编辑缓存（PixCake 原生 Hook 生效，内存中无预览水印，原图误差 "
                + image.OriginalErrorPercent.ToString("F2", CultureInfo.InvariantCulture) + "%）。";
            return outcome;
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
            image.WatermarkRemoved = false;
            image.WatermarkSource = "none";
            ScanOutcome outcome = new ScanOutcome();
            outcome.Edited = false;
            outcome.FoundOriginal = true;
            outcome.Image = image;
            outcome.Summary = "只确认到未编辑原图缓存，等待 PixCake 生成编辑版本。如果 PixCake 已完成编辑却一直停在这里，可能是匹配阈值偏低，可提高匹配阈值后重试。";
            return outcome;
        }
    }
}
