using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace PixCakeMemExport
{
    public sealed class ImageArtifact
    {
        public byte[] Png;
        public int Pid;
        public int Width;
        public int Height;
        public string Sha256;
        public string Format;
        public string[] Addresses;
        public double OriginalErrorPercent;
        public DateTime CapturedUtc;
        public string ETag { get { return "\"" + Sha256 + "\""; } }

        public Dictionary<string, object> ToJson(string sessionId)
        {
            Dictionary<string, object> image = new Dictionary<string, object>();
            image["url"] = "/v1/sessions/" + sessionId + "/image";
            image["pid"] = Pid;
            image["etag"] = ETag;
            image["sha256"] = Sha256;
            image["width"] = Width;
            image["height"] = Height;
            image["byteLength"] = Png.Length;
            image["format"] = Format;
            image["address"] = Addresses != null && Addresses.Length > 0 ? Addresses[0] : null;
            image["addresses"] = Addresses;
            image["originalErrorPercent"] = Math.Round(OriginalErrorPercent, 4);
            image["capturedAt"] = TimeText(CapturedUtc);
            return image;
        }

        public static string TimeText(DateTime utc)
        {
            return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>One original photo monitored by a continuously retrying, cancellable worker.</summary>
    public sealed class ExtractionSession
    {
        private readonly object sync = new object();
        private readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
        private readonly ExtractionManager manager;
        private readonly string id;
        private readonly string originalPath;
        private readonly OriginalImage original;
        private readonly PreviewSize preview;
        private readonly double thresholdPercent;
        private double activeThresholdPercent;
        private readonly int intervalMs;
        private readonly int requestedPid;
        private readonly bool singleShot;
        private readonly DateTime createdUtc;
        private DateTime updatedUtc;
        private DateTime? lastScanUtc;
        private Thread worker;
        private volatile bool stopping;
        private bool scanning;
        private ImageArtifact image;
        private List<ImageArtifact> imageCandidates;
        private readonly Dictionary<string, byte[]> candidatePngCache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private string lastError;
        private string message = "等待首次扫描...";
        private string scanProgressText = "等待检索";
        private int scanProgress;
        private int lastPid;
        private bool lastHookActive;
        private int missStreak;
        private string[] preferredFormats;
        private int restrictedSinceFull;
        private bool relaxedOnly;
        private bool completed;
        private string lastLiveMatchKey;
        private string lastLiveMatchSha;
        private bool lastLiveMatchApplied;
        private bool lastLiveMatchRejected;
        private string lastLiveMatchNote;
        private string lastLiveMatchSummary;
        private DateTime lastLiveMatchAttemptUtc = DateTime.MinValue;
        private const int FullScanEvery = 10;

        internal ExtractionSession(ExtractionManager manager, string id, string originalPath,
            OriginalImage original, PreviewSize preview, double thresholdPercent, int intervalMs, int requestedPid, bool singleShot)
        {
            this.manager = manager;
            this.id = id;
            this.originalPath = originalPath;
            this.original = original;
            this.preview = preview;
            this.thresholdPercent = thresholdPercent;
            this.activeThresholdPercent = thresholdPercent;
            this.intervalMs = intervalMs;
            this.requestedPid = requestedPid;
            this.singleShot = singleShot;
            createdUtc = DateTime.UtcNow;
            updatedUtc = createdUtc;
        }

        public string Id { get { return id; } }

        public void Start()
        {
            worker = new Thread(SafeWorkerLoop);
            worker.IsBackground = true;
            worker.Name = "PixCakeExtract-" + id.Substring(0, 8);
            worker.Start();
        }

        public void Stop()
        {
            lock (sync)
            {
                if (stopping) return;
                stopping = true;
                message = "已停止";
                updatedUtc = DateTime.UtcNow;
                Monitor.PulseAll(sync);
            }
            try { stopEvent.Set(); } catch { }
        }

        public ImageArtifact WaitForImage(int waitMs)
        {
            lock (sync)
            {
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, waitMs));
                while (image == null && !stopping)
                {
                    int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remaining <= 0) break;
                    Monitor.Wait(sync, Math.Min(remaining, 1000));
                }
                return image;
            }
        }

        public List<ImageArtifact> WaitForCandidates(int waitMs)
        {
            lock (sync)
            {
                DateTime deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, waitMs));
                while ((imageCandidates == null || imageCandidates.Count == 0) && !stopping)
                {
                    int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remaining <= 0) break;
                    Monitor.Wait(sync, Math.Min(remaining, 1000));
                }
                return imageCandidates == null ? null : new List<ImageArtifact>(imageCandidates);
            }
        }

        public Dictionary<string, object> Snapshot()
        {
            lock (sync)
            {
                Dictionary<string, object> data = new Dictionary<string, object>();
                data["id"] = id;
                data["state"] = stopping ? "stopped" : (image != null ? "ready" : (lastError != null ? "error" : "waiting"));
                data["scanning"] = scanning;
                data["originalPath"] = originalPath;
                data["previewWidth"] = preview.Width;
                data["previewHeight"] = preview.Height;
                data["thresholdPercent"] = thresholdPercent;
                data["effectiveThresholdPercent"] = activeThresholdPercent;
                data["intervalMs"] = intervalMs;
                data["pid"] = lastPid > 0 ? lastPid : requestedPid;
                data["hookActive"] = lastHookActive;
                data["createdAt"] = ImageArtifact.TimeText(createdUtc);
                data["updatedAt"] = ImageArtifact.TimeText(updatedUtc);
                data["lastScanAt"] = lastScanUtc.HasValue ? ImageArtifact.TimeText(lastScanUtc.Value) : null;
                data["lastError"] = lastError;
                data["message"] = message;
                data["scanProgress"] = scanProgress;
                data["scanProgressText"] = scanProgressText;
                data["scanOnce"] = singleShot;
                data["completed"] = completed;
                data["image"] = image != null ? image.ToJson(id) : null;
                data["candidateCount"] = imageCandidates != null ? imageCandidates.Count : 0;
                return data;
            }
        }

        private void UpdateScanProgress(int percent, string text)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            lock (sync)
            {
                scanProgress = percent;
                scanProgressText = text ?? "";
                if (!string.IsNullOrEmpty(text)) message = text;
                updatedUtc = DateTime.UtcNow;
            }
        }

        private void WorkerLoop()
        {
            int errorStreak = 0;
            while (!stopping)
            {
                bool hadError = false;
                int delay = intervalMs;
                manager.ScanGate.Wait();
                try
                {
                    if (stopping) break;
                    lock (sync)
                    {
                        scanning = true;
                        scanProgress = 0;
                        scanProgressText = "准备连接 PixCake...";
                        message = "正在连接 PixCake...";
                        updatedUtc = DateTime.UtcNow;
                    }
                    int pid = MemorySession.ResolvePixcakePid(requestedPid);
                    bool hookActive = RuntimeWatermarkHook.IsHooked(pid);
                    lock (sync)
                    {
                        if (lastPid > 0 && lastPid != pid)
                        {
                            image = null;
                            imageCandidates = null;
                            missStreak = 0;
                            preferredFormats = null;
                            restrictedSinceFull = 0;
                            lastLiveMatchKey = null;
                            lastLiveMatchSha = null;
                            lastLiveMatchApplied = false;
                            lastLiveMatchRejected = false;
                            lastLiveMatchNote = null;
                            lastLiveMatchSummary = null;
                            lastLiveMatchAttemptUtc = DateTime.MinValue;
                            message = "PixCake 进程已更换，等待新进程结果...";
                            Monitor.PulseAll(sync);
                        }
                        lastPid = pid;
                        lastHookActive = hookActive;
                        scanProgress = 0;
                        scanProgressText = "准备并行检索内存...";
                        message = "已连接 PID " + pid.ToString() + (hookActive
                            ? "，PixCake 原生 Hook 已生效，准备并行检索内存..."
                            : "，原生 Hook 未生效，提取结果可能仍带预览水印...");
                        updatedUtc = DateTime.UtcNow;
                    }
                    ScanOutcome outcome;
                    bool fullScan = preferredFormats == null || preferredFormats.Length == 0 || restrictedSinceFull >= FullScanEvery;
                    string[] scanFormats = fullScan ? null : preferredFormats;
                    using (MemorySession memory = MemorySession.Open(pid))
                    {
                        outcome = ImageScanner.Scan(memory, original, preview, activeThresholdPercent, UpdateScanProgress,
                            delegate { return stopping; }, scanFormats, relaxedOnly, true);
                    }
                    if (outcome.Cancelled || stopping) break;
                    if (outcome.ThresholdAutoRaised && outcome.EffectiveThresholdPercent > activeThresholdPercent)
                        activeThresholdPercent = outcome.EffectiveThresholdPercent;
                    if (outcome.UsedRelaxed) relaxedOnly = true;
                    else if (outcome.Edited || outcome.FoundOriginal) relaxedOnly = false;
                    // CPU optimisation: once a round finds which pixel layouts actually
                    // hold this photo, scan only those layouts for the next few rounds;
                    // perform a full all-layout scan periodically to discover layout changes.
                    if (outcome.HitFormats != null && outcome.HitFormats.Length > 0)
                    {
                        preferredFormats = outcome.HitFormats;
                        if (fullScan) restrictedSinceFull = 0; else restrictedSinceFull++;
                    }
                    else if (fullScan)
                    {
                        if (preferredFormats == null || preferredFormats.Length == 0)
                            preferredFormats = new string[] { "RGB24", "RGBA32" };
                        restrictedSinceFull = 0;
                    }
                    else
                    {
                        restrictedSinceFull++;
                    }
                    ImageArtifact artifact = null;
                    List<ImageArtifact> artifacts = null;
                    if (outcome.Edited && outcome.Image != null)
                    {
                        List<ScannedImage> scannedCandidates = outcome.Candidates != null && outcome.Candidates.Count > 0
                            ? outcome.Candidates
                            : new List<ScannedImage>(new ScannedImage[] { outcome.Image });
                        ApplyLiveViewMatch(scannedCandidates, pid, outcome);
                        if (outcome.Edited && outcome.Image != null && outcome.Candidates != null
                            && outcome.Candidates.Count > 0)
                        {
                            artifacts = BuildArtifacts(scannedCandidates, pid, DateTime.UtcNow);
                            if (artifacts.Count > 0) artifact = artifacts[0];
                        }
                    }
                    errorStreak = 0;
                    lock (sync)
                    {
                        lastScanUtc = DateTime.UtcNow;
                        updatedUtc = DateTime.UtcNow;
                        lastError = null;
                        scanProgress = 100;
                        scanProgressText = "本轮检索完成";
                        message = outcome.Summary;
                        if (artifact != null && artifacts != null && artifacts.Count > 0)
                        {
                            missStreak = 0;
                            imageCandidates = artifacts;
                            image = artifact;
                        }
                        else
                        {
                            // Two consecutive clean scans are needed before withdrawing the
                            // last image. A single race during a memory rewrite stays harmless.
                            missStreak++;
                            if (missStreak >= 2) { image = null; imageCandidates = null; }
                        }
                        scanning = false;
                        Monitor.PulseAll(sync);
                    }
                }
                catch (Exception ex)
                {
                    hadError = true;
                    errorStreak++;
                    delay = Backoff(intervalMs, errorStreak);
                    lock (sync)
                    {
                        lastScanUtc = DateTime.UtcNow;
                        updatedUtc = DateTime.UtcNow;
                        lastError = ex.Message;
                        message = ex.Message;
                        scanProgress = 0;
                        scanProgressText = "本轮检索异常，稍后重试";
                        missStreak = 0;
                        if (errorStreak >= 3) { image = null; imageCandidates = null; }
                        scanning = false;
                        Monitor.PulseAll(sync);
                    }
                }
                finally
                {
                    try { manager.ScanGate.Release(); } catch { }
                }
                if (stopping) break;
                if (singleShot) break;
                if (!hadError) delay = intervalMs;
                try { WaitHandle.WaitAny(new WaitHandle[] { stopEvent }, delay); } catch { }
            }
            lock (sync)
            {
                scanning = false;
                completed = true;
                if (stopping || !singleShot) message = "已停止";
                updatedUtc = DateTime.UtcNow;
                Monitor.PulseAll(sync);
            }
        }

        private void SafeWorkerLoop()
        {
            try { WorkerLoop(); }
            catch (Exception error)
            {
                // A bug or an unexpected OS error must never tear down the whole API process.
                lock (sync)
                {
                    scanning = false;
                    completed = true;
                    lastError = error.Message;
                    message = "工作线程异常：" + error.Message;
                    updatedUtc = DateTime.UtcNow;
                    Monitor.PulseAll(sync);
                }
            }
        }

        private void ApplyLiveViewMatch(List<ScannedImage> candidates, int pid, ScanOutcome outcome)
        {
            if (candidates == null || candidates.Count == 0) return;
            string key = BuildLiveMatchKey(candidates);
            // Capture and image matching are not free. Re-run only when the candidate
            // set changes, or retry periodically after a failed capture (for example
            // while PixCake was minimized) so a later visible window can still win.
            bool retryFailed = !lastLiveMatchApplied && string.IsNullOrEmpty(lastLiveMatchSha)
                && (DateTime.UtcNow - lastLiveMatchAttemptUtc).TotalSeconds >= 5.0;
            if (key != lastLiveMatchKey || retryFailed)
            {
                lastLiveMatchKey = key;
                lastLiveMatchAttemptUtc = DateTime.UtcNow;
                LivePreviewMatch match;
                bool matched = LivePreviewMatcher.TryRank(candidates, pid, original.Signature, out match);
                lastLiveMatchApplied = matched;
                lastLiveMatchSha = matched ? match.ChosenSha256 : null;
                lastLiveMatchNote = match.Note;
                lastLiveMatchRejected = !matched;
                if (matched)
                {
                    lastLiveMatchSummary = null;
                    outcome.Image = candidates[0];
                }
                else
                {
                    // The live window was read (or could not be read) and no memory
                    // frame could be confirmed as the current view. Never publish
                    // those frames: misaligned windows of a larger buffer can look
                    // like a full photo but are not what PixCake is displaying.
                    lastLiveMatchSummary = BuildRejectedSummary(match);
                    ApplyRejectedOutcome(outcome, lastLiveMatchSummary);
                }
            }
            else if (lastLiveMatchApplied && !string.IsNullOrEmpty(lastLiveMatchSha))
            {
                int index = -1;
                for (int i = 0; i < candidates.Count; i++)
                    if (string.Equals(candidates[i].Sha256, lastLiveMatchSha, StringComparison.Ordinal)) { index = i; break; }
                if (index > 0)
                {
                    ScannedImage chosen = candidates[index];
                    candidates.RemoveAt(index);
                    candidates.Insert(0, chosen);
                }
                if (index >= 0) outcome.Image = candidates[0];
            }
            else if (lastLiveMatchRejected && !string.IsNullOrEmpty(lastLiveMatchSummary))
            {
                ApplyRejectedOutcome(outcome, lastLiveMatchSummary);
            }
            // Keep the same explanation on every scan, including cached matches, so
            // the status line does not alternate between address-order and view-match text.
            if (outcome.Edited && !string.IsNullOrEmpty(lastLiveMatchNote))
                outcome.Summary = outcome.Summary + " " + lastLiveMatchNote;
        }

        private static string BuildRejectedSummary(LivePreviewMatch match)
        {
            if (!match.Captured)
                return "无法读取 PixCake 当前窗口画面，无法确认内存中的候选是否为当前画面，因此未输出结果。请恢复 PixCake 窗口（不要最小化）后重新扫描。";
            if (!match.PhotoLocated)
                return "已读取 PixCake 窗口，但未能定位当前照片，无法确认内存候选。请保持 PixCake 窗口可见，并点击 PixCake 的“合适”让整张照片显示后重新扫描。";
            if (match.DisplayIsOriginal)
                return "PixCake 当前显示的是未编辑的原图（画面与原图签名误差 "
                    + match.DisplayOriginalErrorPercent.ToString("0.00", CultureInfo.InvariantCulture)
                    + "%），尚未生成编辑预览。请在 PixCake 中应用一次编辑（调整滑块或选择预设）后重新扫描。";
            return "已读取 PixCake 当前画面，但内存中找到的帧与当前画面不一致，未采用这些帧。请确认 PixCake 已完成渲染后重新扫描；若照片被放大或裁切，请点击 PixCake 的“合适”让整张照片可见；若当前尚未编辑，请先应用一次编辑。";
        }

        private static void ApplyRejectedOutcome(ScanOutcome outcome, string summary)
        {
            outcome.Edited = false;
            outcome.FoundOriginal = true;
            outcome.Image = null;
            outcome.Candidates = null;
            outcome.Summary = summary;
        }

        private static string BuildLiveMatchKey(List<ScannedImage> candidates)
        {
            List<string> hashes = new List<string>();
            foreach (ScannedImage candidate in candidates)
                if (candidate != null && !string.IsNullOrEmpty(candidate.Sha256)) hashes.Add(candidate.Sha256);
            hashes.Sort(StringComparer.Ordinal);
            return string.Join("|", hashes.ToArray());
        }

        private List<ImageArtifact> BuildArtifacts(List<ScannedImage> scannedCandidates, int pid, DateTime capturedUtc)
        {
            List<ImageArtifact> result = new List<ImageArtifact>();
            HashSet<string> activeHashes = new HashSet<string>(StringComparer.Ordinal);
            foreach (ScannedImage candidate in scannedCandidates)
            {
                if (candidate == null || candidate.Rgb == null || string.IsNullOrEmpty(candidate.Sha256)) continue;
                if (!activeHashes.Add(candidate.Sha256)) continue;
                byte[] png;
                if (!candidatePngCache.TryGetValue(candidate.Sha256, out png))
                {
                    png = PixelMath.EncodePng(candidate.Rgb, candidate.Width, candidate.Height);
                    candidatePngCache[candidate.Sha256] = png;
                }
                ImageArtifact artifact = new ImageArtifact();
                artifact.Pid = pid;
                artifact.Png = png;
                artifact.Width = candidate.Width;
                artifact.Height = candidate.Height;
                artifact.Sha256 = candidate.Sha256;
                artifact.Format = candidate.Format;
                artifact.Addresses = candidate.Addresses;
                artifact.OriginalErrorPercent = candidate.OriginalErrorPercent;
                artifact.CapturedUtc = capturedUtc;
                result.Add(artifact);
            }
            if (candidatePngCache.Count > 24)
            {
                List<string> stale = new List<string>();
                foreach (string key in candidatePngCache.Keys)
                    if (!activeHashes.Contains(key)) stale.Add(key);
                foreach (string key in stale) candidatePngCache.Remove(key);
            }
            return result;
        }

        private static int Backoff(int intervalMs, int errorStreak)
        {
            int shift = Math.Min(Math.Max(0, errorStreak - 1), 4);
            long value = (long)intervalMs << shift;
            if (value > 30000) value = 30000;
            if (value < intervalMs) value = intervalMs;
            return (int)value;
        }
    }

    public sealed class ExtractionManager
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, ExtractionSession> sessions = new Dictionary<string, ExtractionSession>();
        private bool stopping;
        internal readonly SemaphoreSlim ScanGate = new SemaphoreSlim(1, 1);

        public ExtractionSession Create(string originalPath, double thresholdPercent, int intervalMs, int requestedPid, bool singleShot = false)
        {
            if (string.IsNullOrWhiteSpace(originalPath)) throw new ArgumentException("originalPath 不能为空。");
            if (thresholdPercent < 0.1 || thresholdPercent > 100.0) throw new ArgumentException("thresholdPercent 必须在 0.1 到 100 之间。");
            if (intervalMs < 200 || intervalMs > 60000) throw new ArgumentException("intervalMs 必须在 200 到 60000 之间。");
            if (requestedPid < 0) throw new ArgumentException("pid 不能为负数。");
            OriginalImage original = OriginalImage.Load(originalPath);
            PreviewSize preview = original.InferPreviewSize();
            ExtractionSession session = null;
            lock (gate)
            {
                if (stopping) throw new InvalidOperationException("服务正在停止。");
                string id = Guid.NewGuid().ToString("N");
                session = new ExtractionSession(this, id, original.FilePath, original, preview, thresholdPercent, intervalMs, requestedPid, singleShot);
                sessions[id] = session;
                session.Start();
            }
            return session;
        }

        public ExtractionSession Get(string id)
        {
            lock (gate)
            {
                ExtractionSession session;
                return sessions.TryGetValue(id, out session) ? session : null;
            }
        }

        public List<Dictionary<string, object>> ListSnapshots()
        {
            List<ExtractionSession> copy;
            lock (gate) copy = new List<ExtractionSession>(sessions.Values);
            List<Dictionary<string, object>> result = new List<Dictionary<string, object>>();
            foreach (ExtractionSession session in copy) result.Add(session.Snapshot());
            return result;
        }

        public int Count { get { lock (gate) return sessions.Count; } }

        public bool Delete(string id)
        {
            ExtractionSession session;
            lock (gate)
            {
                if (!sessions.TryGetValue(id, out session)) return false;
                sessions.Remove(id);
            }
            session.Stop();
            return true;
        }

        public void StopAll()
        {
            List<ExtractionSession> copy;
            lock (gate)
            {
                stopping = true;
                copy = new List<ExtractionSession>(sessions.Values);
                sessions.Clear();
            }
            foreach (ExtractionSession session in copy) session.Stop();
        }
    }
}
