using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Threading;

namespace PixCakeMemExport
{
    /// <summary>
    /// D-free fallback. A canonical watermark-alpha field is learned offline at 3000x4500
    /// (2000x3000 reference scaled by 1.5). For a new photo we estimate alpha from C-A,
    /// register the template over scale and translation, then invert the overlay.
    /// </summary>
    public static class UniversalWatermarkFallback
    {
        private const int TW = 3000;
        private const int TH = 4500;
        private const int HALF_W = 1500;
        private const int HALF_H = 2250;
        private const int TrustedMaxDiff = 20;
        private const double AlphaMax = 0.25;
        private const double MinCoverage = 0.80;
        private const double MinConfidence = 0.16;
        private const double CleanCorrelationThreshold = 0.04;
        // Post-inversion residue must be much smaller than the "already clean" gate:
        // a 0.011 correlation can still be a visible faint logo.
        private const double ResidualCorrelationThreshold = 0.01;
        private const string TemplateResource = "PixCakeMemExport.watermark_alpha_3000x4500.png";
        private const string GridTemplateResource = "PixCakeMemExport.watermark_alpha_grid_3000x4500.png";
        private static readonly Style[] Styles = CreateStyles();
        private static readonly object TemplateGate = new object();
        private static readonly object CacheGate = new object();
        private static readonly Dictionary<string, Transform> Cache = new Dictionary<string, Transform>();
        private static readonly Dictionary<string, DateTime> FailedUntil = new Dictionary<string, DateTime>();
        // These describe the style currently being processed; UseStyle fills them.
        private static double[] Tint = new double[] { 190.80288696289062, 188.46664428710938, 186.76123046875 };
        private static Dictionary<string, Transform> KnownTransforms = new Dictionary<string, Transform>();
        private static float[] templateHigh;
        private static float[] templateHalf;
        private static Style currentStyle;
        private static string currentStyleKey = "";

        private sealed class Style
        {
            public string Name;
            public string ResourceName;
            public string TemplateFileName;
            public double[] Tint;
            public Dictionary<string, Transform> KnownTransforms;
            public double LoadAlphaMax;
            // Minimum registration NCC for the standalone blind path. The grid
            // watermark's thin, low-opacity overlay reaches lower genuine scores than
            // the legacy icon; this is separate from the memory-scan confidence gate.
            public double BlindMinConfidence;
            public float[] TemplateHigh;
            public float[] TemplateHalf;
            public bool LoadAttempted;
        }

        private static Style[] CreateStyles()
        {
            Style legacy = new Style();
            legacy.Name = "legacy";
            legacy.ResourceName = TemplateResource;
            legacy.TemplateFileName = "generic_watermark_alpha_3000x4500.png";
            legacy.Tint = new double[] { 190.80288696289062, 188.46664428710938, 186.76123046875 };
            legacy.KnownTransforms = CreateKnownTransforms();
            legacy.LoadAlphaMax = AlphaMax;
            legacy.BlindMinConfidence = MinConfidence;
            Style grid = new Style();
            grid.Name = "grid";
            grid.ResourceName = GridTemplateResource;
            grid.TemplateFileName = "generic_watermark_alpha_grid_3000x4500.png";
            grid.Tint = new double[] { 243.38380432128906, 231.62486267089844, 215.93228149414062 };
            grid.KnownTransforms = new Dictionary<string, Transform>();
            grid.LoadAlphaMax = 0.5;
            grid.BlindMinConfidence = 0.13;
            return new Style[] { legacy, grid };
        }

        private static void UseStyle(Style style)
        {
            lock (TemplateGate)
            {
                if (style.TemplateHigh == null && !style.LoadAttempted)
                {
                    style.LoadAttempted = true;
                    try
                    {
                        byte[] rgb = null;
                        int w = 0, h = 0;
                        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(style.ResourceName))
                        {
                            if (stream != null) rgb = PixelMath.LoadRgb24(stream, out w, out h);
                        }
                        if (rgb == null)
                        {
                            string path = Path.Combine(WatermarkStore.TemplatesDirectory, style.TemplateFileName);
                            if (File.Exists(path)) rgb = PixelMath.LoadRgb24(path, out w, out h);
                        }
                        if (rgb != null && w == TW && h == TH)
                        {
                            float[] high = new float[TW * TH];
                            float scale = (float)(style.LoadAlphaMax / 255.0);
                            for (int i = 0; i < high.Length; i++)
                            {
                                float value = rgb[i * 3] * scale;
                                high[i] = value > 0.5f ? 0.5f : value;
                            }
                            style.TemplateHigh = high;
                            style.TemplateHalf = ResizeArea(high, TW, TH, HALF_W, HALF_H);
                        }
                    }
                    catch { }
                }
                currentStyle = style;
                Tint = style.Tint;
                KnownTransforms = style.KnownTransforms;
                templateHigh = style.TemplateHigh;
                templateHalf = style.TemplateHalf;
                currentStyleKey = style.Name;
            }
        }

        private static string StyleKey(int width, int height)
        {
            return currentStyleKey + "|" + width.ToString() + "x" + height.ToString();
        }

        private sealed class Transform
        {
            public double Scale, Tx, Ty, Confidence;
        }

        private sealed class SampleSet
        {
            public int[] X, Y;
            public float[] F;
            public int Count;
        }

        private sealed class ShiftResult
        {
            public bool Found;
            public double Ncc;
            public int Tx, Ty;
        }

        private static Dictionary<string, Transform> CreateKnownTransforms()
        {
            Dictionary<string, Transform> known = new Dictionary<string, Transform>();
            known["3000x2234"] = MakeTransform(1.36175, 492.6875, -545.125);
            known["2160x2880"] = MakeTransform(1.0798125, 150.375, -182.625);
            known["2000x3000"] = MakeTransform(1.0, -25.0, -45.0);
            known["1440x2176"] = MakeTransform(0.7193360879943111, -12.447893736503017, -6.351809214803974);
            known["3000x2000"] = MakeTransform(1.35798, 203.07, -1886.52);
            known["1992x3000"] = MakeTransform(0.99573, -30.03, -39.24);
            known["1080x1668"] = MakeTransform(0.53999, -23.44, 15.96);
            return known;
        }

        private static Transform MakeTransform(double scale, double tx, double ty)
        {
            Transform transform = new Transform();
            transform.Scale = scale; transform.Tx = tx; transform.Ty = ty;
            return transform;
        }

        public static byte[] TryRemove(byte[] edited, byte[] cleanOriginal, int width, int height, out string info)
        {
            info = "";
            string failures = "";
            foreach (Style style in Styles)
            {
                UseStyle(style);
                string one;
                byte[] cleaned = TryRemoveSingleStyle(edited, cleanOriginal, width, height, out one);
                if (cleaned != null)
                {
                    info = "[" + style.Name + "] " + one;
                    return cleaned;
                }
                if (!string.IsNullOrEmpty(one))
                {
                    if (failures.Length > 0) failures += " ";
                    failures += "[" + style.Name + "] " + one;
                }
            }
            info = failures;
            return null;
        }

        private static byte[] TryRemoveSingleStyle(byte[] edited, byte[] cleanOriginal, int width, int height, out string info)
        {
            info = "";
            string key = StyleKey(width, height);
            try
            {
                int n = checked(width * height);
                if (edited == null || cleanOriginal == null || edited.Length != n * 3 || cleanOriginal.Length != n * 3)
                    return Fail(key, "通用模板输入尺寸不正确。", out info);
                DateTime failedUntil;
                lock (CacheGate)
                {
                    if (FailedUntil.TryGetValue(key, out failedUntil) && DateTime.UtcNow < failedUntil)
                        return FailNoCooldown("通用模板注册刚失败，稍后重试。", out info);
                }
                if (!EnsureTemplates()) return Fail(key, "通用模板资源缺失。", out info);

                // Preferred path: edits are local, so most pixels are still the original.
                byte[] trusted;
                float[] observed;
                int trustedCount;
                BuildObservation(edited, cleanOriginal, width, height, out observed, out trusted, out trustedCount);
                string rawReason = "";
                if ((long)trustedCount * 100 >= (long)n * 25)
                {
                    Transform usedTransform; double usedScore;
                    byte[] rawCleaned = TryWithObservation(edited, cleanOriginal, width, height, observed, trusted,
                        false, key, out usedTransform, out usedScore, out rawReason);
                    if (rawCleaned != null)
                    {
                        lock (CacheGate) { usedTransform.Confidence = usedScore; Cache[key] = usedTransform; FailedUntil.Remove(key); }
                        info = "通用模板去水印成功（scale=" + usedTransform.Scale.ToString("F4") + ", tx=" + usedTransform.Tx.ToString("F1") + ", ty=" + usedTransform.Ty.ToString("F1") + ", NCC=" + usedScore.ToString("F3") + "）。";
                        return rawCleaned;
                    }
                }
                else rawReason = "未改动像素不足 25%，跳过原始注册。";

                // Arbitrary-size / globally graded fallback: model the per-channel color map,
                // then register the template on its residual. No size-specific coordinates.
                float[] compObserved;
                byte[] compTrusted;
                int compTrustedCount;
                BuildCompensatedObservation(edited, cleanOriginal, width, height, out compObserved, out compTrusted, out compTrustedCount);
                string compReason = "";
                if ((long)compTrustedCount * 100 >= (long)n * 25)
                {
                    Transform usedTransform; double usedScore;
                    byte[] compCleaned = TryWithObservation(edited, cleanOriginal, width, height, compObserved, compTrusted,
                        true, key, out usedTransform, out usedScore, out compReason);
                    if (compCleaned != null)
                    {
                        lock (CacheGate) { usedTransform.Confidence = usedScore; Cache[key] = usedTransform; FailedUntil.Remove(key); }
                        info = "通用模板去水印成功（全局调色补偿，scale=" + usedTransform.Scale.ToString("F4") + ", tx=" + usedTransform.Tx.ToString("F1") + ", ty=" + usedTransform.Ty.ToString("F1") + ", NCC=" + usedScore.ToString("F3") + "）。";
                        return compCleaned;
                    }
                }
                else compReason = "调色补偿后可信像素不足 25%。";
                return Fail(key, "通用模板未通过校验：" + rawReason + " " + compReason, out info);
            }
            catch (Exception error)
            {
                return Fail(key, "通用模板异常：" + error.Message, out info);
            }
        }

        private static byte[] TryWithObservation(byte[] edited, byte[] cleanOriginal, int width, int height,
            float[] observed, byte[] trusted, bool compensated, string key,
            out Transform usedTransform, out double usedScore, out string reason)
        {
            usedTransform = null; usedScore = 0.0; reason = "";
            Transform transform = null;
            lock (CacheGate) Cache.TryGetValue(key, out transform);
            if (transform != null)
            {
                SampleSet cachedSamples = BuildSamples(observed, trusted, width, height);
                usedScore = NccAtTransform(transform.Scale, transform.Tx, transform.Ty, cachedSamples);
                if (usedScore < MinConfidence) transform = null;
            }
            if (transform == null)
            {
                transform = Register(observed, trusted, width, height, out usedScore);
                if (transform == null || usedScore < MinConfidence)
                {
                    reason = "通用模板注册置信度不足（NCC " + usedScore.ToString("F3") + "）。";
                    return null;
                }
            }
            if (compensated)
            {
                bool beforeValid;
                double before = CompensatedCorrelation(edited, cleanOriginal, width, height, transform, out beforeValid);
                if (!beforeValid || Math.Abs(before) < CleanCorrelationThreshold)
                {
                    reason = "调色补偿后没有足够的水印相关性，拒绝当作已去除。";
                    return null;
                }
                byte[] cleaned = InvertWithKnownTransform(edited, width, height, transform);
                bool afterValid;
                double after = CompensatedCorrelation(cleaned, cleanOriginal, width, height, transform, out afterValid);
                if (!afterValid || Math.Abs(after) >= ResidualCorrelationThreshold)
                {
                    reason = "调色补偿去水印残留过高（" + before.ToString("F3") + " -> " + after.ToString("F3") + "）。";
                    return null;
                }
                usedTransform = transform;
                return cleaned;
            }
            double beforeSum, afterSum;
            byte[] rawCleaned = InvertAndMeasure(edited, cleanOriginal, trusted, width, height, transform, out beforeSum, out afterSum);
            if (beforeSum <= 1.0 || afterSum > beforeSum * 0.80)
            {
                reason = "通用模板去水印校验未通过（前后误差比 " + (afterSum / Math.Max(1.0, beforeSum)).ToString("F2") + "）。";
                return null;
            }
            usedTransform = transform;
            return rawCleaned;
        }

        private static void BuildCompensatedObservation(byte[] edited, byte[] cleanOriginal, int w, int h,
            out float[] observed, out byte[] trusted, out int trustedCount)
        {
            int n = w * h;
            observed = new float[n];
            trusted = new byte[n];
            trustedCount = 0;
            double[][] luts = BuildChannelLuts(edited, cleanOriginal, n);
            for (int p = 0, o = 0; p < n; p++, o += 3)
            {
                double r0 = edited[o] - luts[0][cleanOriginal[o]];
                double r1 = edited[o + 1] - luts[1][cleanOriginal[o + 1]];
                double r2 = edited[o + 2] - luts[2][cleanOriginal[o + 2]];
                double mag = Math.Max(Math.Abs(r0), Math.Max(Math.Abs(r1), Math.Abs(r2)));
                if (mag > TrustedMaxDiff) continue;
                trusted[p] = 1; trustedCount++;
                double v0 = Tint[0] - luts[0][cleanOriginal[o]];
                double v1 = Tint[1] - luts[1][cleanOriginal[o + 1]];
                double v2 = Tint[2] - luts[2][cleanOriginal[o + 2]];
                double den = v0 * v0 + v1 * v1 + v2 * v2;
                if (den <= 3000.0) continue;
                double alpha = (v0 * r0 + v1 * r1 + v2 * r2) / den;
                if (alpha < 0.0) alpha = 0.0; else if (alpha > AlphaMax) alpha = AlphaMax;
                observed[p] = (float)alpha;
            }
        }

        /// <summary>
        /// Apply a precisely known watermark geometry. The candidate is either already a
        /// clean composed edit (returned unchanged) or is watermarked and is inverted here.
        /// The returned result is validated with the globally compensated residual metric;
        /// no uncertain guess is allowed to be labelled as a successful removal.
        /// </summary>
        public static byte[] TryCleanWithKnownTransform(byte[] candidate, byte[] cleanOriginal, int width, int height,
            out bool wasWatermarked, out double correlation, out string info)
        {
            wasWatermarked = false; correlation = 0.0; info = "";
            string sizeKey = width.ToString() + "x" + height.ToString();
            bool anyKnown = false, anyFailure = false;
            byte[] bestCleaned = null; double bestCorr = 0.0; string bestInfo = "", cleanInfo = "", failInfo = "";
            Style bestStyle = null;
            foreach (Style style in Styles)
            {
                if (!style.KnownTransforms.ContainsKey(sizeKey)) continue;
                anyKnown = true;
                UseStyle(style);
                bool oneRemoved; double oneCorr; string oneInfo;
                byte[] processed = TryCleanWithKnownTransformSingleStyle(candidate, cleanOriginal, width, height,
                    out oneRemoved, out oneCorr, out oneInfo);
                if (processed == null)
                {
                    anyFailure = true;
                    if (failInfo.Length > 0) failInfo += " ";
                    failInfo += "[" + style.Name + "] " + oneInfo;
                    continue;
                }
                if (oneRemoved)
                {
                    if (bestCleaned == null || Math.Abs(oneCorr) > Math.Abs(bestCorr))
                    {
                        bestCleaned = processed; bestCorr = oneCorr; bestInfo = oneInfo; bestStyle = style;
                    }
                }
                else
                {
                    if (cleanInfo.Length > 0) cleanInfo += " ";
                    cleanInfo += "[" + style.Name + "] " + oneInfo;
                }
            }
            if (bestCleaned != null)
            {
                wasWatermarked = true; correlation = bestCorr;
                info = "[" + bestStyle.Name + "] " + bestInfo;
                return bestCleaned;
            }
            if (anyFailure) { info = failInfo; return null; }
            if (anyKnown) { info = cleanInfo; return candidate; }
            return null;
        }

        private static byte[] TryCleanWithKnownTransformSingleStyle(byte[] candidate, byte[] cleanOriginal, int width, int height,
            out bool wasWatermarked, out double correlation, out string info)
        {
            wasWatermarked = false; correlation = 0.0; info = "";
            try
            {
                int n = checked(width * height);
                if (candidate == null || cleanOriginal == null || candidate.Length != n * 3 || cleanOriginal.Length != n * 3)
                    return null;
                string key = width.ToString() + "x" + height.ToString();
                Transform transform = null;
                lock (CacheGate)
                {
                    KnownTransforms.TryGetValue(key, out transform);
                }
                if (transform == null) return null;
                if (!EnsureTemplates()) return null;
                bool valid;
                double before = CompensatedCorrelation(candidate, cleanOriginal, width, height, transform, out valid);
                correlation = before;
                if (!valid) { info = "可信像素不足，无法判断水印状态。"; return null; }
                if (Math.Abs(before) < CleanCorrelationThreshold)
                {
                    info = "无水印（泛化水印相关性=" + before.ToString("F3") + "）。";
                    return candidate;
                }
                byte[] cleaned = InvertWithKnownTransform(candidate, width, height, transform);
                bool afterValid;
                double after = CompensatedCorrelation(cleaned, cleanOriginal, width, height, transform, out afterValid);
                if (!afterValid) { info = "去水印后可信像素不足。"; return null; }
                // Only accept when the watermark correlation actually falls below the
                // clean threshold. A merely partial reduction can leave a visible logo
                // (a 0.29 -> 0.074 residue is still visibly watermarked); in that case
                // prefer the already-clean composed candidate from the same generation.
                if (Math.Abs(after) < ResidualCorrelationThreshold)
                {
                    wasWatermarked = true;
                    info = "已知几何去水印成功（去水印前相关性=" + before.ToString("F3") + "，之后=" + after.ToString("F3") + "）。";
                    return cleaned;
                }
                info = "已知几何去水印未通过相关性校验（" + before.ToString("F3") + " -> " + after.ToString("F3") + "）。";
                return null;
            }
            catch (Exception error)
            {
                info = error.Message;
                return null;
            }
        }

        /// <summary>
        /// Remove a supported preview watermark from a single image without a clean A/D
        /// reference. The style template locates the watermark; the per-pixel opacity is
        /// estimated from a morphological background (bright overlays) and the same tint and
        /// inverse blend used by the memory-scan path is applied inside the template support.
        /// </summary>
        public static byte[] TryRemoveBlind(byte[] input, int width, int height, out bool removed, out string info)
        {
            removed = false; info = "";
            int n = checked(width * height);
            if (input == null || input.Length != n * 3)
            {
                info = "输入图片像素尺寸不正确。";
                return input;
            }
            int radius = Math.Max(2, Math.Min(8, (int)Math.Round(width / 230.0)));
            string sizeKey = width.ToString() + "x" + height.ToString();
            Style bestStyle = null;
            Transform bestTransform = null;
            float[] bestObserved = null;
            byte[] bestTrusted = null;
            double bestScore = 0.0, bestMean = 0.0;
            string diagnostics = "";
            try
            {
                foreach (Style style in Styles)
                {
                    UseStyle(style);
                    if (!EnsureTemplates()) continue;
                    float[] observed;
                    byte[] trusted;
                    BuildBlindObservation(input, width, height, style.Tint, radius, out observed, out trusted);
                    Transform chosen = null;
                    double score = -1.0;
                    double registeredScore = double.NaN;
                    Transform known;
                    if (style.KnownTransforms.TryGetValue(sizeKey, out known))
                    {
                        chosen = known;
                        SampleSet samples = BuildSamples(observed, trusted, width, height);
                        score = NccAtTransform(known.Scale, known.Tx, known.Ty, samples);
                    }
                    if (score < style.BlindMinConfidence)
                    {
                        Transform registered = Register(observed, trusted, width, height, out registeredScore);
                        if (registered != null && registeredScore > score)
                        {
                            chosen = registered;
                            score = registeredScore;
                        }
                    }
                    if (chosen == null || score < style.BlindMinConfidence)
                    {
                        double shownScore = chosen != null ? score : (double.IsNaN(registeredScore) ? score : registeredScore);
                        if (diagnostics.Length > 0) diagnostics += "；";
                        diagnostics += style.Name + " NCC=" + shownScore.ToString("F3") + "（阈值 " + style.BlindMinConfidence.ToString("F2") + "）";
                        continue;
                    }
                    double mean = MeanBlindAlphaOnSupport(observed, trusted, width, height, chosen);
                    if (mean < 0.02)
                    {
                        if (diagnostics.Length > 0) diagnostics += "；";
                        diagnostics += style.Name + " 支撑区alpha均值=" + mean.ToString("F3") + "（阈值 0.020）";
                        continue;
                    }
                    if (bestStyle == null || score > bestScore)
                    {
                        bestStyle = style; bestTransform = chosen; bestObserved = observed; bestTrusted = trusted;
                        bestScore = score; bestMean = mean;
                    }
                }
            }
            catch (Exception error)
            {
                info = "盲去水印异常：" + error.Message;
                return input;
            }
            if (bestStyle == null)
            {
                info = "未检测到受支持的水印样式（旧图标 / 新网格未达到注册阈值：" + diagnostics + "）。";
                return input;
            }
            UseStyle(bestStyle);
            byte[] result = InvertBlind(input, width, height, bestObserved, bestTransform);
            removed = true;
            info = "已按 " + bestStyle.Name + " 样式盲去水印（scale=" + bestTransform.Scale.ToString("F4")
                + ", tx=" + bestTransform.Tx.ToString("F1") + ", ty=" + bestTransform.Ty.ToString("F1")
                + ", NCC=" + bestScore.ToString("F3") + "，alpha均值=" + bestMean.ToString("F3") + "）。";
            return result;
        }

        private static byte[] InvertBlind(byte[] input, int width, int height, float[] observed, Transform transform)
        {
            byte[] result = (byte[])input.Clone();
            double xmul = 1.5 / transform.Scale;
            double xh0 = -xmul * transform.Tx;
            for (int y = 0; y < height; y++)
            {
                double yh = xmul * (y - transform.Ty);
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    double support = SampleAlpha(templateHigh, TW, TH, xh0 + xmul * x, yh);
                    if (support <= 0.002) continue;
                    int p = row + x, o = p * 3;
                    double alpha = observed[p];
                    if (alpha <= 0.0002) continue;
                    if (alpha > 0.6) alpha = 0.6;
                    double inv = 1.0 / (1.0 - alpha);
                    for (int c = 0; c < 3; c++)
                    {
                        double value = (input[o + c] - alpha * Tint[c]) * inv;
                        if (value < 0.0) value = 0.0; else if (value > 255.0) value = 255.0;
                        result[o + c] = (byte)(int)Math.Floor(value + 0.5);
                    }
                }
            }
            return result;
        }

        private static double MeanBlindAlphaOnSupport(float[] observed, byte[] trusted, int width, int height, Transform transform)
        {
            double xmul = 1.5 / transform.Scale;
            double xh0 = -xmul * transform.Tx;
            double sum = 0.0;
            long count = 0;
            for (int y = 0; y < height; y++)
            {
                double yh = xmul * (y - transform.Ty);
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    double support = SampleAlpha(templateHigh, TW, TH, xh0 + xmul * x, yh);
                    if (support <= 0.002) continue;
                    sum += observed[row + x];
                    count++;
                }
            }
            return count > 0 ? sum / count : 0.0;
        }

        private static void BuildBlindObservation(byte[] rgb, int width, int height, double[] tint, int radius,
            out float[] observed, out byte[] trusted)
        {
            int n = checked(width * height);
            observed = new float[n];
            trusted = new byte[n];
            byte[][] backgrounds = new byte[3][];
            byte[] plane = new byte[n];
            byte[] opened = new byte[n];
            for (int c = 0; c < 3; c++)
            {
                for (int p = 0, o = c; p < n; p++, o += 3) plane[p] = rgb[o];
                MorphOpen(plane, opened, width, height, radius);
                byte[] background = new byte[n];
                Buffer.BlockCopy(opened, 0, background, 0, n);
                backgrounds[c] = background;
            }
            for (int p = 0, o = 0; p < n; p++, o += 3)
            {
                double num = 0.0, den = 0.0;
                for (int c = 0; c < 3; c++)
                {
                    double background = backgrounds[c][p];
                    double v = tint[c] - background;
                    den += v * v;
                    num += v * (rgb[o + c] - background);
                }
                if (den <= 500.0) continue;
                trusted[p] = 1;
                double alpha = num / den;
                if (alpha < 0.0) alpha = 0.0; else if (alpha > 0.6) alpha = 0.6;
                observed[p] = (float)alpha;
            }
        }

        private static void MorphOpen(byte[] source, byte[] destination, int width, int height, int radius)
        {
            byte[] a = new byte[source.Length];
            byte[] b = new byte[source.Length];
            MinFilterH(source, a, width, height, radius);
            MinFilterV(a, b, width, height, radius);
            MaxFilterH(b, a, width, height, radius);
            MaxFilterV(a, destination, width, height, radius);
        }

        private static void MinFilterH(byte[] source, byte[] destination, int width, int height, int radius)
        {
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int x0 = x - radius; if (x0 < 0) x0 = 0;
                    int x1 = x + radius; if (x1 >= width) x1 = width - 1;
                    byte minimum = 255;
                    for (int xx = x0; xx <= x1; xx++)
                    {
                        byte value = source[row + xx];
                        if (value < minimum) minimum = value;
                    }
                    destination[row + x] = minimum;
                }
            }
        }

        private static void MinFilterV(byte[] source, byte[] destination, int width, int height, int radius)
        {
            for (int y = 0; y < height; y++)
            {
                int y0 = y - radius; if (y0 < 0) y0 = 0;
                int y1 = y + radius; if (y1 >= height) y1 = height - 1;
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte minimum = 255;
                    for (int yy = y0; yy <= y1; yy++)
                    {
                        byte value = source[yy * width + x];
                        if (value < minimum) minimum = value;
                    }
                    destination[row + x] = minimum;
                }
            }
        }

        private static void MaxFilterH(byte[] source, byte[] destination, int width, int height, int radius)
        {
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int x0 = x - radius; if (x0 < 0) x0 = 0;
                    int x1 = x + radius; if (x1 >= width) x1 = width - 1;
                    byte maximum = 0;
                    for (int xx = x0; xx <= x1; xx++)
                    {
                        byte value = source[row + xx];
                        if (value > maximum) maximum = value;
                    }
                    destination[row + x] = maximum;
                }
            }
        }

        private static void MaxFilterV(byte[] source, byte[] destination, int width, int height, int radius)
        {
            for (int y = 0; y < height; y++)
            {
                int y0 = y - radius; if (y0 < 0) y0 = 0;
                int y1 = y + radius; if (y1 >= height) y1 = height - 1;
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte maximum = 0;
                    for (int yy = y0; yy <= y1; yy++)
                    {
                        byte value = source[yy * width + x];
                        if (value > maximum) maximum = value;
                    }
                    destination[row + x] = maximum;
                }
            }
        }
        private static byte[] InvertWithKnownTransform(byte[] edited, int width, int height, Transform transform)
        {
            int n = checked(width * height);
            byte[] result = (byte[])edited.Clone();
            double xmul = 1.5 / transform.Scale;
            double xh0 = -xmul * transform.Tx;
            for (int y = 0; y < height; y++)
            {
                double yh = xmul * (y - transform.Ty);
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    double alpha = SampleAlpha(templateHigh, TW, TH, xh0 + xmul * x, yh);
                    if (alpha <= 0.0002) continue;
                    if (alpha > 0.5) alpha = 0.5;
                    int o = (row + x) * 3;
                    double inv = 1.0 / (1.0 - alpha);
                    for (int c = 0; c < 3; c++)
                    {
                        double value = (edited[o + c] - alpha * Tint[c]) * inv;
                        if (value < 0.0) value = 0.0; else if (value > 255.0) value = 255.0;
                        result[o + c] = (byte)(int)Math.Floor(value + 0.5);
                    }
                }
            }
            return result;
        }

        private static double[][] BuildChannelLuts(byte[] candidate, byte[] original, int n)
        {
            double[][] luts = new double[3][];
            for (int c = 0; c < 3; c++)
            {
                double[] sums = new double[256];
                int[] counts = new int[256];
                for (int p = 0, o = c; p < n; p++, o += 3)
                {
                    int value = original[o];
                    sums[value] += candidate[o];
                    counts[value]++;
                }
                double[] lut = new double[256];
                int first = -1, last = -1;
                for (int i = 0; i < 256; i++)
                {
                    if (counts[i] == 0) continue;
                    lut[i] = sums[i] / counts[i];
                    if (first < 0) first = i;
                    last = i;
                }
                if (first < 0) { luts[c] = lut; continue; }
                int previous = first;
                for (int i = first + 1; i <= last; i++)
                {
                    if (counts[i] == 0) continue;
                    if (i > previous + 1)
                    {
                        for (int k = previous + 1; k < i; k++)
                            lut[k] = lut[previous] + (lut[i] - lut[previous]) * (k - previous) / (double)(i - previous);
                    }
                    previous = i;
                }
                for (int i = 0; i < first; i++) lut[i] = lut[first];
                for (int i = last + 1; i < 256; i++) lut[i] = lut[last];
                luts[c] = lut;
            }
            return luts;
        }

        private static double CompensatedCorrelation(byte[] candidate, byte[] original, int w, int h,
            Transform transform, out bool valid)
        {
            valid = false;
            int n = checked(w * h);
            double[][] luts = BuildChannelLuts(candidate, original, n);
            double xmul = 1.5 / transform.Scale;
            double xh0 = -xmul * transform.Tx;
            double sf = 0, sf2 = 0, sg = 0, sg2 = 0, sfg = 0;
            long count = 0;
            for (int y = 0; y < h; y++)
            {
                double yh = xmul * (y - transform.Ty);
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    int o = (row + x) * 3;
                    double r0 = candidate[o] - luts[0][original[o]];
                    double r1 = candidate[o + 1] - luts[1][original[o + 1]];
                    double r2 = candidate[o + 2] - luts[2][original[o + 2]];
                    double mag = Math.Max(Math.Abs(r0), Math.Max(Math.Abs(r1), Math.Abs(r2)));
                    if (mag > 20.0) continue;
                    double v0 = Tint[0] - luts[0][original[o]];
                    double v1 = Tint[1] - luts[1][original[o + 1]];
                    double v2 = Tint[2] - luts[2][original[o + 2]];
                    double den = v0 * v0 + v1 * v1 + v2 * v2;
                    double alpha = 0.0;
                    if (den > 3000.0) { alpha = (v0 * r0 + v1 * r1 + v2 * r2) / den; if (alpha < 0) alpha = 0; else if (alpha > AlphaMax) alpha = AlphaMax; }
                    double g = SampleAlpha(templateHigh, TW, TH, xh0 + xmul * x, yh);
                    sf += alpha; sf2 += alpha * alpha; sg += g; sg2 += g * g; sfg += alpha * g;
                    count++;
                }
            }
            if (count < (long)n / 5) return 0.0;
            double vf = sf2 - sf * sf / count, vg = sg2 - sg * sg / count;
            if (vf <= 1e-12 || vg <= 1e-12) return 0.0;
            valid = true;
            return (sfg - sf * sg / count) / Math.Sqrt(vf * vg);
        }

        private static byte[] Fail(string key, string reason, out string info)
        {
            lock (CacheGate) FailedUntil[key] = DateTime.UtcNow.AddSeconds(25);
            info = reason;
            return null;
        }

        private static byte[] FailNoCooldown(string reason, out string info)
        {
            info = reason;
            return null;
        }

        private static bool EnsureTemplates()
        {
            if (templateHigh != null) return true;
            UseStyle(currentStyle ?? Styles[0]);
            return templateHigh != null;
        }

        private static void BuildObservation(byte[] edited, byte[] clean, int w, int h, out float[] observed, out byte[] trusted, out int trustedCount)
        {
            int n = w * h;
            observed = new float[n];
            trusted = new byte[n];
            trustedCount = 0;
            for (int p = 0, o = 0; p < n; p++, o += 3)
            {
                int dr = Math.Abs(edited[o] - clean[o]), dg = Math.Abs(edited[o + 1] - clean[o + 1]), db = Math.Abs(edited[o + 2] - clean[o + 2]);
                if (Math.Max(dr, Math.Max(dg, db)) > TrustedMaxDiff) continue;
                trusted[p] = 1; trustedCount++;
                double num = 0.0, den = 0.0;
                for (int c = 0; c < 3; c++)
                {
                    double v = Tint[c] - clean[o + c];
                    den += v * v;
                    num += v * (edited[o + c] - clean[o + c]);
                }
                if (den <= 3000.0) continue;
                double alpha = num / den;
                if (alpha < 0.0) alpha = 0.0; else if (alpha > AlphaMax) alpha = AlphaMax;
                observed[p] = (float)alpha;
            }
        }

        private static Transform Register(float[] observed, byte[] trusted, int width, int height, out double score)
        {
            score = 0.0;
            int workW = Math.Min(256, width);
            double f = (double)workW / width;
            int workH = Math.Max(8, (int)Math.Round(height * f));
            float[] work = ResizeArea(observed, width, height, workW, workH);
            double bestRel = 0.0, bestCoarse = -2.0; int bestTx = 0, bestTy = 0;
            Dictionary<long, Complex[]> spectra = new Dictionary<long, Complex[]>();
            for (double rel = 0.72; rel <= 1.0001; rel += 0.02)
            {
                int tw = Math.Max(8, (int)Math.Round(workW * rel));
                int th = Math.Max(8, (int)Math.Round(workW * rel * 1.5));
                float[] g = ResizeArea(templateHalf, HALF_W, HALF_H, tw, th);
                ShiftResult shift;
                if (!BestShiftFFT(work, workW, workH, g, tw, th, spectra, out shift)) continue;
                if (shift.Ncc > bestCoarse) { bestCoarse = shift.Ncc; bestRel = rel; bestTx = shift.Tx; bestTy = shift.Ty; }
            }
            if (bestCoarse < 0.08) return null;
            double fineRel = bestRel, fineNcc = -2.0; int fineTx = bestTx, fineTy = bestTy;
            for (double rel = Math.Max(0.5, bestRel - 0.02); rel <= bestRel + 0.0201; rel += 0.005)
            {
                int tw = Math.Max(8, (int)Math.Round(workW * rel));
                int th = Math.Max(8, (int)Math.Round(workW * rel * 1.5));
                float[] g = ResizeArea(templateHalf, HALF_W, HALF_H, tw, th);
                double minArea = MinCoverage * Math.Min((double)workW * workH, (double)tw * th);
                for (int dy = -5; dy <= 5; dy++)
                {
                    for (int dx = -5; dx <= 5; dx++)
                    {
                        double ncc;
                        if (!ShiftNcc(work, workW, workH, g, tw, th, bestTx + dx, bestTy + dy, minArea, out ncc)) continue;
                        if (ncc > fineNcc) { fineNcc = ncc; fineRel = rel; fineTx = bestTx + dx; fineTy = bestTy + dy; }
                    }
                }
            }
            if (fineNcc < 0.09) return null;

            Transform result = new Transform();
            result.Scale = (width / 2000.0) * fineRel;
            result.Tx = fineTx / f;
            result.Ty = fineTy / f;
            SampleSet samples = BuildSamples(observed, trusted, width, height);
            if (samples.Count < 1000) return null;
            score = NccAtTransform(result.Scale, result.Tx, result.Ty, samples);
            double ds = 0.003, dt = 6.0;
            for (int iteration = 0; iteration < 36; iteration++)
            {
                double bestS = result.Scale, bestX = result.Tx, bestY = result.Ty, bestScore = score;
                for (int a = -1; a <= 1; a++)
                {
                    for (int b = -1; b <= 1; b++)
                    {
                        for (int c = -1; c <= 1; c++)
                        {
                            if (a == 0 && b == 0 && c == 0) continue;
                            double ns = result.Scale + a * ds, ntx = result.Tx + b * dt, nty = result.Ty + c * dt;
                            if (ns < 0.2 || ns > 3.0) continue;
                            double nsScore = NccAtTransform(ns, ntx, nty, samples);
                            if (nsScore > bestScore + 1e-11) { bestScore = nsScore; bestS = ns; bestX = ntx; bestY = nty; }
                        }
                    }
                }
                if (bestScore > score + 1e-11)
                {
                    result.Scale = bestS; result.Tx = bestX; result.Ty = bestY; score = bestScore;
                }
                else
                {
                    ds *= 0.5; dt *= 0.5;
                    if (ds < 0.00012 && dt < 0.15) break;
                }
            }
            return result;
        }

        private static SampleSet BuildSamples(float[] observed, byte[] trusted, int w, int h)
        {
            int step = Math.Max(2, (int)Math.Round(Math.Sqrt((double)w * h / 120000.0)));
            List<int> xs = new List<int>(), ys = new List<int>();
            List<float> fs = new List<float>();
            for (int y = 0; y < h; y += step)
            {
                int row = y * w;
                for (int x = 0; x < w; x += step)
                {
                    int p = row + x;
                    if (trusted[p] == 0) continue;
                    xs.Add(x); ys.Add(y); fs.Add(observed[p]);
                }
            }
            SampleSet samples = new SampleSet();
            samples.Count = xs.Count;
            samples.X = xs.ToArray(); samples.Y = ys.ToArray(); samples.F = fs.ToArray();
            return samples;
        }

        private static double NccAtTransform(double scale, double tx, double ty, SampleSet samples)
        {
            int n = samples.Count;
            double sf = 0, sf2 = 0, sg = 0, sg2 = 0, sfg = 0;
            double xmul = 1.5 / scale;
            for (int i = 0; i < n; i++)
            {
                double f = samples.F[i];
                double xh = xmul * (samples.X[i] - tx);
                double yh = xmul * (samples.Y[i] - ty);
                double g = SampleAlpha(templateHigh, TW, TH, xh, yh);
                sf += f; sf2 += f * f; sg += g; sg2 += g * g; sfg += f * g;
            }
            if (n == 0) return -2.0;
            double vf = sf2 - sf * sf / n, vg = sg2 - sg * sg / n;
            if (vf <= 1e-14 || vg <= 1e-14) return -2.0;
            return (sfg - sf * sg / n) / Math.Sqrt(vf * vg);
        }

        private static bool BestShiftFFT(float[] f, int fw, int fh, float[] g, int gw, int gh, Dictionary<long, Complex[]> spectra, out ShiftResult result)
        {
            result = new ShiftResult();
            int nx = NextPow2(fw + gw - 1), ny = NextPow2(fh + gh - 1);
            long key = ((long)nx << 32) ^ (uint)ny;
            Complex[] target;
            if (!spectra.TryGetValue(key, out target))
            {
                target = new Complex[nx * ny];
                for (int y = 0; y < fh; y++) for (int x = 0; x < fw; x++) target[y * nx + x] = new Complex(f[y * fw + x], 0.0);
                Fft2D(target, nx, ny, false);
                spectra[key] = target;
            }
            Complex[] corr = new Complex[nx * ny];
            for (int y = 0; y < gh; y++)
                for (int x = 0; x < gw; x++) corr[(gh - 1 - y) * nx + (gw - 1 - x)] = new Complex(g[y * gw + x], 0.0);
            Fft2D(corr, nx, ny, false);
            for (int i = 0; i < corr.Length; i++) corr[i] *= target[i];
            Fft2D(corr, nx, ny, true);

            double[] iiF = Integral(f, fw, fh, false), iiF2 = Integral(f, fw, fh, true);
            double[] iiG = Integral(g, gw, gh, false), iiG2 = Integral(g, gw, gh, true);
            double minArea = MinCoverage * Math.Min((double)fw * fh, (double)gw * gh);
            double best = -2.0; int bestX = 0, bestY = 0; bool found = false;
            for (int ty = -gh + 1; ty < fh; ty++)
            {
                int y0 = Math.Max(0, ty), y1 = Math.Min(fh, ty + gh);
                if (y1 <= y0) continue;
                for (int tx = -gw + 1; tx < fw; tx++)
                {
                    int x0 = Math.Max(0, tx), x1 = Math.Min(fw, tx + gw);
                    double area = (double)(y1 - y0) * (x1 - x0);
                    if (area < minArea) continue;
                    double sf = Rect(iiF, fw + 1, x0, y0, x1, y1);
                    double sf2 = Rect(iiF2, fw + 1, x0, y0, x1, y1);
                    int gy0 = y0 - ty, gy1 = y1 - ty, gx0 = x0 - tx, gx1 = x1 - tx;
                    double sg = Rect(iiG, gw + 1, gx0, gy0, gx1, gy1);
                    double sg2 = Rect(iiG2, gw + 1, gx0, gy0, gx1, gy1);
                    double vf = sf2 - sf * sf / area, vg = sg2 - sg * sg / area;
                    if (vf <= 1e-14 || vg <= 1e-14) continue;
                    double raw = corr[(ty + gh - 1) * nx + (tx + gw - 1)].Real;
                    double ncc = (raw - sf * sg / area) / Math.Sqrt(vf * vg);
                    if (ncc > best) { best = ncc; bestX = tx; bestY = ty; found = true; }
                }
            }
            result.Found = found; result.Ncc = best; result.Tx = bestX; result.Ty = bestY;
            return found;
        }

        private static bool ShiftNcc(float[] f, int fw, int fh, float[] g, int gw, int gh, int tx, int ty, double minArea, out double ncc)
        {
            ncc = -2.0;
            int x0 = Math.Max(0, tx), x1 = Math.Min(fw, tx + gw);
            int y0 = Math.Max(0, ty), y1 = Math.Min(fh, ty + gh);
            if (x1 <= x0 || y1 <= y0) return false;
            double area = (double)(x1 - x0) * (y1 - y0);
            if (area < minArea) return false;
            double sf = 0, sf2 = 0, sg = 0, sg2 = 0, sfg = 0;
            for (int y = y0; y < y1; y++)
            {
                int fi = y * fw + x0, gi = (y - ty) * gw + (x0 - tx);
                int count = x1 - x0;
                for (int i = 0; i < count; i++, fi++, gi++)
                {
                    double a = f[fi], b = g[gi];
                    sf += a; sf2 += a * a; sg += b; sg2 += b * b; sfg += a * b;
                }
            }
            double vf = sf2 - sf * sf / area, vg = sg2 - sg * sg / area;
            if (vf <= 1e-14 || vg <= 1e-14) return false;
            ncc = (sfg - sf * sg / area) / Math.Sqrt(vf * vg);
            return true;
        }

        private static byte[] InvertAndMeasure(byte[] edited, byte[] clean, byte[] trusted, int w, int h, Transform transform, out double beforeSum, out double afterSum)
        {
            beforeSum = 0.0; afterSum = 0.0;
            byte[] result = (byte[])edited.Clone();
            double xmul = 1.5 / transform.Scale;
            double xh0 = -xmul * transform.Tx;
            for (int y = 0; y < h; y++)
            {
                double yh = xmul * (y - transform.Ty);
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    double xh = xh0 + xmul * x;
                    double a = SampleAlpha(templateHigh, TW, TH, xh, yh);
                    if (a <= 0.0002) continue;
                    if (a > 0.5) a = 0.5;
                    int p = row + x, o = p * 3;
                    double inv = 1.0 / (1.0 - a);
                    for (int c = 0; c < 3; c++)
                    {
                        double v = (edited[o + c] - a * Tint[c]) * inv;
                        if (v < 0.0) v = 0.0; else if (v > 255.0) v = 255.0;
                        result[o + c] = (byte)(int)Math.Floor(v + 0.5);
                    }
                    if (trusted[p] != 0 && a > 0.005)
                    {
                        beforeSum += (Math.Abs(edited[o] - clean[o]) + Math.Abs(edited[o + 1] - clean[o + 1]) + Math.Abs(edited[o + 2] - clean[o + 2])) / 3.0;
                        afterSum += (Math.Abs(result[o] - clean[o]) + Math.Abs(result[o + 1] - clean[o + 1]) + Math.Abs(result[o + 2] - clean[o + 2])) / 3.0;
                    }
                }
            }
            return result;
        }

        private static double SampleAlpha(float[] template, int tw, int th, double xh, double yh)
        {
            if (xh < 0.0 || yh < 0.0 || xh > tw - 1.0 || yh > th - 1.0) return 0.0;
            int x0 = (int)xh, y0 = (int)yh;
            double fx = xh - x0, fy = yh - y0;
            int x1 = x0 + 1, y1 = y0 + 1;
            if (x1 >= tw) x1 = tw - 1; if (y1 >= th) y1 = th - 1;
            double top = template[y0 * tw + x0] * (1.0 - fx) + template[y0 * tw + x1] * fx;
            double bottom = template[y1 * tw + x0] * (1.0 - fx) + template[y1 * tw + x1] * fx;
            return top * (1.0 - fy) + bottom * fy;
        }

        private static float[] ResizeArea(float[] src, int sw, int sh, int dw, int dh)
        {
            float[] temp = new float[dw * sh];
            double rx = (double)sw / dw;
            for (int dx = 0; dx < dw; dx++)
            {
                double sx0 = dx * rx, sx1 = Math.Min(sw, (dx + 1) * rx);
                int ix0 = (int)Math.Floor(sx0), ix1 = (int)Math.Ceiling(sx1);
                for (int y = 0; y < sh; y++)
                {
                    double sum = 0.0, weight = 0.0; int row = y * sw;
                    for (int ix = ix0; ix < ix1 && ix < sw; ix++)
                    {
                        double a = Math.Max(sx0, ix), b = Math.Min(sx1, ix + 1);
                        double wgt = b - a; if (wgt <= 0.0) continue;
                        sum += src[row + ix] * wgt; weight += wgt;
                    }
                    temp[y * dw + dx] = weight > 0.0 ? (float)(sum / weight) : 0f;
                }
            }
            float[] dst = new float[dw * dh];
            double ry = (double)sh / dh;
            for (int dy = 0; dy < dh; dy++)
            {
                double sy0 = dy * ry, sy1 = Math.Min(sh, (dy + 1) * ry);
                int iy0 = (int)Math.Floor(sy0), iy1 = (int)Math.Ceiling(sy1);
                for (int x = 0; x < dw; x++)
                {
                    double sum = 0.0, weight = 0.0;
                    for (int iy = iy0; iy < iy1 && iy < sh; iy++)
                    {
                        double a = Math.Max(sy0, iy), b = Math.Min(sy1, iy + 1);
                        double wgt = b - a; if (wgt <= 0.0) continue;
                        sum += temp[iy * dw + x] * wgt; weight += wgt;
                    }
                    dst[dy * dw + x] = weight > 0.0 ? (float)(sum / weight) : 0f;
                }
            }
            return dst;
        }

        private static double[] Integral(float[] a, int w, int h, bool square)
        {
            int stride = w + 1; double[] ii = new double[stride * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                double row = 0.0; int src = y * w; int top = y * stride; int bottom = (y + 1) * stride;
                for (int x = 0; x < w; x++)
                {
                    double v = a[src + x]; if (square) v *= v;
                    row += v; ii[bottom + x + 1] = ii[top + x + 1] + row;
                }
            }
            return ii;
        }

        private static double Rect(double[] ii, int stride, int x0, int y0, int x1, int y1)
        {
            return ii[y1 * stride + x1] - ii[y0 * stride + x1] - ii[y1 * stride + x0] + ii[y0 * stride + x0];
        }

        private static int NextPow2(int n) { int v = 1; while (v < n) v <<= 1; return v; }

        private static void Fft2D(Complex[] data, int w, int h, bool inverse)
        {
            Complex[] row = new Complex[w];
            for (int y = 0; y < h; y++)
            {
                Array.Copy(data, y * w, row, 0, w);
                Fft1D(row, inverse);
                Array.Copy(row, 0, data, y * w, w);
            }
            Complex[] col = new Complex[h];
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++) col[y] = data[y * w + x];
                Fft1D(col, inverse);
                for (int y = 0; y < h; y++) data[y * w + x] = col[y];
            }
        }

        private static void Fft1D(Complex[] a, bool inverse)
        {
            int n = a.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j) { Complex t = a[i]; a[i] = a[j]; a[j] = t; }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double angle = 2.0 * Math.PI / len * (inverse ? 1.0 : -1.0);
                Complex wlen = new Complex(Math.Cos(angle), Math.Sin(angle));
                for (int i = 0; i < n; i += len)
                {
                    Complex w = Complex.One;
                    int half = len >> 1;
                    for (int j = 0; j < half; j++)
                    {
                        Complex u = a[i + j];
                        Complex v = a[i + j + half] * w;
                        a[i + j] = u + v;
                        a[i + j + half] = u - v;
                        w *= wlen;
                    }
                }
            }
            if (inverse) for (int i = 0; i < n; i++) a[i] /= n;
        }
    }
}
