using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace PixCakeMemExport
{
    public partial class MainForm
    {
        private class ProcessItem
        {
            public int Pid;
            public long WorkingSet;
            public string Label;
            public override string ToString() { return Label; }
        }

        private MemorySession session;
        private int connectedPid;
        private PreviewMeta meta;
        private OriginalReference originalRef;
        private ScanResult scanResult;
        private Candidate activeImage;
        private Candidate activeOriginal;
        private DiffInfo activeDiff;
        private string activeSource = "";
        private Thread scanThread;
        private volatile bool cancelScan;
        private bool suppressSelection;
        private bool startupDone;
        private readonly string exeDir = AppDomain.CurrentDomain.BaseDirectory;

        private void ApplyDpiLayout()
        {
            if (splitMain != null)
            {
                int desired = (int)Math.Round(splitMain.Width * 0.55);
                if (desired >= splitMain.Panel1MinSize && desired <= splitMain.Width - splitMain.Panel2MinSize - splitMain.SplitterWidth)
                    splitMain.SplitterDistance = desired;
            }
            if (lvCandidates != null && lvCandidates.Columns.Count >= 4)
            {
                int total = Math.Max(400, lvCandidates.Width - 26);
                int[] weights = new int[] { 21, 31, 17, 31 };
                int used = 0;
                for (int i = 0; i < 4; i++)
                {
                    int w = i == 3 ? total - used : total * weights[i] / 100;
                    lvCandidates.Columns[i].Width = w;
                    used += w;
                }
            }
        }

        private void OnFormShown()
        {
            if (startupDone) return;
            startupDone = true;
            txtOutDir.Text = Path.Combine(exeDir, "导出结果");
            Log("PixCake 内存图片导出器已启动。");
            RefreshProcesses(true);
        }

        private void OnClosingCleanup()
        {
            cancelScan = true;
            try { if (picOriginal != null && picOriginal.Image != null) { Image im = picOriginal.Image; picOriginal.Image = null; im.Dispose(); } } catch { }
            if (session != null)
            {
                try { session.Dispose(); } catch { }
                session = null;
            }
        }

        private void Log(string message)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(Log), message); } catch { }
                return;
            }
            txtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message + Environment.NewLine);
        }

        private void RefreshProcesses(bool autoConnect)
        {
            List<ProcessItem> items = new List<ProcessItem>();
            Process[] processes = Process.GetProcessesByName("pixcake");
            foreach (Process p in processes)
            {
                try
                {
                    ProcessItem it = new ProcessItem();
                    it.Pid = p.Id;
                    it.WorkingSet = p.WorkingSet64;
                    string title = "";
                    try { title = p.MainWindowTitle; } catch { }
                    it.Label = string.Format("pixcake.exe · PID {0} · {1:N0} MB{2}", p.Id, p.WorkingSet64 / 1048576L, string.IsNullOrEmpty(title) ? "" : " · " + title);
                    items.Add(it);
                }
                catch { }
                finally { p.Dispose(); }
            }
            items.Sort(delegate(ProcessItem a, ProcessItem b) { return b.WorkingSet.CompareTo(a.WorkingSet); });
            cboProcess.Items.Clear();
            foreach (ProcessItem it in items) cboProcess.Items.Add(it);
            if (items.Count > 0)
            {
                cboProcess.SelectedIndex = 0;
                Log("找到 " + items.Count.ToString() + " 个 pixcake.exe 进程，已选择主窗口/内存占用最大的进程。");
                if (autoConnect) ConnectToPid(items[0].Pid);
            }
            else
            {
                if (session != null) { try { session.Dispose(); } catch { } session = null; }
                connectedPid = 0;
                lblProcessStatus.Text = "未找到 pixcake.exe 进程";
                lblProcessStatus.ForeColor = Color.Firebrick;
                Log("未找到 pixcake.exe。请先启动 PixCake 并打开需要导出的图片，然后点击“刷新进程”。如果 PixCake 已在运行仍找不到，请关闭本程序并右键“以管理员身份运行”（读取另一进程的内存需要管理员权限）。");
                if (autoConnect) MessageBox.Show(this, "未找到 pixcake.exe 进程。请先启动 PixCake 软件并打开图片，然后刷新进程。", "未找到进程", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void ConnectSelectedProcess()
        {
            ProcessItem it = cboProcess.SelectedItem as ProcessItem;
            if (it == null)
            {
                MessageBox.Show(this, "请先刷新并选择一个 pixcake.exe 进程。", "未选择进程", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ConnectToPid(it.Pid);
        }

        private void ConnectToPid(int pid)
        {
            if (scanThread != null && scanThread.IsAlive)
            {
                Log("扫描正在进行，暂时不能切换进程。");
                return;
            }
            try
            {
                MemorySession fresh = MemorySession.Open(pid);
                if (session != null) session.Dispose();
                session = fresh;
                connectedPid = pid;
                lblProcessStatus.Text = "已连接 PID " + pid.ToString();
                lblProcessStatus.ForeColor = good;
                Log("已以只读方式连接 pixcake.exe，PID " + pid.ToString() + "。");
                if (originalRef != null)
                {
                    meta = PixCakeMeta.InferFromOriginal(originalRef.FilePath, originalRef.Width, originalRef.Height);
                    ApplyMetaToFields(false);
                    Log("已按上传原图推算扫描尺寸：" + meta.Width.ToString() + "×" + meta.Height.ToString() + "（不读取缓存元数据）。");
                }
                else
                {
                    meta = null;
                    ApplyMetaToFields(false);
                    Log("已连接。请上传当前图片对应的原图（必选），然后点击“扫描识别”。");
                }
            }
            catch (Exception ex)
            {
                lblProcessStatus.Text = "连接失败：" + ex.Message;
                lblProcessStatus.ForeColor = Color.Firebrick;
                Log("连接进程失败：" + ex.Message);
                MessageBox.Show(this, ex.Message, "无法连接 PixCake", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        private void ApplyMetaToFields(bool onlyIfEmpty)
        {
            if (originalRef == null || meta == null)
            {
                lblMeta.Text = "请先上传当前图片的原图（必选）";
                lblMeta.ForeColor = Color.FromArgb(160, 80, 20);
                return;
            }
            lblMeta.Text = string.Format("扫描：{0}  ·  原图{1}×{2} → 缓存{3}×{4}", meta.FileName, meta.OriginalWidth, meta.OriginalHeight, meta.Width, meta.Height);
            lblMeta.ForeColor = muted;
            if (!onlyIfEmpty || string.IsNullOrWhiteSpace(txtFileName.Text)) txtFileName.Text = meta.FileName + "_已编辑_" + meta.Width.ToString() + "x" + meta.Height.ToString();
        }

        private bool TryParseDimensions(out int w, out int h)
        {
            w = 0; h = 0;
            if (meta == null) return false;
            w = meta.Width; h = meta.Height;
            if (w <= 0 || h <= 0 || w > 30000 || h > 30000) return false;
            long pixels = (long)w * h;
            if (pixels <= 0 || pixels > 80000000L) return false;
            return true;
        }

        private void PickOriginalImage()
        {
            if (scanThread != null && scanThread.IsAlive)
            {
                MessageBox.Show(this, "正在扫描，请等待扫描结束后再更换原图。", "扫描进行中", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "上传原图（用于检索 PixCake 编辑图）";
                dlg.Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff;*.gif|所有文件|*.*";
                dlg.CheckFileExists = true;
                dlg.Multiselect = false;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    OriginalReference o = OriginalReference.Load(dlg.FileName);
                    originalRef = o;
                    Image oldPreview = picOriginal.Image;
                    picOriginal.Image = o.Preview;
                    if (oldPreview != null) oldPreview.Dispose();
                    lblOriginal.Text = Path.GetFileName(dlg.FileName) + " · " + o.Width.ToString() + "×" + o.Height.ToString();
                    btnClearOriginal.Enabled = true;
                    Log("已上传原图：" + dlg.FileName + "；图像尺寸 " + o.Width.ToString() + "×" + o.Height.ToString() + "。");
                    // No cache-directory lookup: derive the preview dimensions from the
                    // uploaded original alone (longest side capped at 3000). This avoids
                    // stale info mtime and per-computer/user path differences entirely.
                    meta = PixCakeMeta.InferFromOriginal(dlg.FileName, o.Width, o.Height);
                    ApplyMetaToFields(false);
                    if (meta != null)
                    {
                        Log("已按上传原图推算扫描尺寸：" + meta.Width.ToString() + "×" + meta.Height.ToString() + "（原图 " + o.Width.ToString() + "×" + o.Height.ToString() + "；不读取缓存元数据）。");
                    }
                    ResetScanResults("原图已载入。点击“扫描识别”开始。");
                }
                catch (Exception ex)
                {
                    Log("上传原图失败：" + ex.Message);
                    MessageBox.Show(this, "无法读取这张原图：\n" + ex.Message + "\n\n请使用 JPG、PNG、BMP 或 TIFF 格式。", "原图读取失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void ClearOriginalImage()
        {
            originalRef = null;
            lblOriginal.Text = "请上传原图";
            btnClearOriginal.Enabled = false;
            Image oldPreview = picOriginal.Image;
            picOriginal.Image = null;
            if (oldPreview != null) oldPreview.Dispose();
            Log("已清除上传的原图参照。");
            meta = null;
            ApplyMetaToFields(false);
            ResetScanResults("请先上传当前图片的原图（必选）。");
        }

        private void ResetScanResults(string message)
        {
            scanResult = null; activeImage = null; activeOriginal = null; activeDiff = null; activeSource = "";
            suppressSelection = true;
            try { lvCandidates.Items.Clear(); } finally { suppressSelection = false; }
            lblAutoResult.ForeColor = ink;
            lblAutoResult.Text = message;
            lblActive.Text = "当前导出源：等待扫描";
            lblActive.ForeColor = muted;
            lblPreviewInfo.Text = "尚无图像";
            SetPicture(null);
            progress.Value = 0;
        }

        private void StartScan()
        {
            if (scanThread != null && scanThread.IsAlive) return;
            if (originalRef == null)
            {
                MessageBox.Show(this, "请先上传当前图片对应的原图（必选）。\n\n程序只通过上传原图检索内存，不再读取 PixCake 缓存元数据。请在左侧点“上传原图...”选择原图，再点“扫描识别”。", "请先上传原图", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 每次点击扫描都先重新枚举 pixcake.exe、更新进程列表并重新打开只读句柄，
            // 避免继续使用已换图/已重启后旧 handle 或旧的进程快照，导致读到的内存不完整。
            Log("扫描前自动刷新 PixCake 进程列表并重新连接…");
            RefreshProcesses(true);
            if (session == null)
            {
                lblAutoResult.Text = "未找到可连接的 pixcake.exe，请打开 PixCake 后重试。";
                Log("扫描前刷新进程失败：未找到可连接的 pixcake.exe。");
                return;
            }
            Log("扫描前已刷新进程，只读连接 PID " + connectedPid.ToString() + "。");
            meta = PixCakeMeta.InferFromOriginal(originalRef.FilePath, originalRef.Width, originalRef.Height);
            ApplyMetaToFields(false);
            int w, h;
            if (!TryParseDimensions(out w, out h))
            {
                MessageBox.Show(this, "上传的原图尺寸无效，无法推算扫描尺寸。请选择 JPG、PNG、BMP 或 TIFF 原图。", "原图尺寸无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            cancelScan = false;
            btnScan.Enabled = false;
            btnCancel.Enabled = true;
            progress.Value = 0;
            double originalThreshold;
            if (!double.TryParse(txtOriginalThreshold.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out originalThreshold) || originalThreshold < 0.1 || originalThreshold > 100)
            {
                MessageBox.Show(this, "匹配阈值请输入 0.1 到 100 之间的百分比（默认 15%）。数值越大，越容易把与原图差异较大的编辑版本纳入候选。", "匹配阈值无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            lblAutoResult.ForeColor = ink;
            lblAutoResult.Text = "正在扫描 PixCake 内存，请稍候...";
            Log("开始自动扫描：按 " + w.ToString() + "×" + h.ToString() + " 用上传原图检索内存（匹配阈值 " + originalThreshold.ToString("0.##", CultureInfo.InvariantCulture) + "%；不读取缓存元数据、不截屏）。");
            Log("本次扫描只使用上传原图（" + originalRef.Width.ToString() + "×" + originalRef.Height.ToString() + "）作为照片内容参照。");
            scanThread = new Thread(delegate() { RunScanWorker(w, h, originalRef, originalThreshold); });
            scanThread.IsBackground = true;
            scanThread.Name = "PixCakeMemoryScan";
            scanThread.Start();
        }

        private void RunScanWorker(int w, int h, OriginalReference originalRef, double originalThreshold)
        {
            try
            {
                ScanResult r = AutoScanner.Scan(session, w, h, delegate(string msg, int pct, int max) { ReportScanProgress(msg, pct, max); }, delegate { return cancelScan; }, null, originalRef, originalThreshold);
                if (IsDisposed) return;
                try { BeginInvoke(new Action<ScanResult>(OnScanDone), r); } catch { }
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                try { BeginInvoke(new Action<Exception>(OnScanFailed), ex); } catch { }
            }
        }


        private void ReportScanProgress(string msg, int pct, int max)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string, int, int>(ReportScanProgress), msg, pct, max); } catch { }
                return;
            }
            if (!string.IsNullOrEmpty(msg)) lblAutoResult.Text = msg;
            int v = Math.Max(progress.Minimum, Math.Min(progress.Maximum, pct));
            if (max != progress.Maximum) progress.Maximum = Math.Max(100, max);
            progress.Value = v;
        }

        private void OnScanFailed(Exception ex)
        {
            btnScan.Enabled = true;
            btnCancel.Enabled = false;
            lblAutoResult.Text = "自动扫描失败：" + ex.Message;
            Log("自动扫描失败：" + ex.Message);
            MessageBox.Show(this, ex.Message, "自动扫描失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void RequestCancelScan()
        {
            cancelScan = true;
            btnCancel.Enabled = false;
            lblAutoResult.Text = "正在取消扫描...";
            Log("用户请求取消扫描。");
        }

        private void OnScanDone(ScanResult r)
        {
            btnScan.Enabled = true;
            btnCancel.Enabled = false;
            progress.Value = progress.Maximum;
            if (cancelScan)
            {
                lblAutoResult.Text = "扫描已取消。可重新开始。";
                Log("扫描已取消。");
                return;
            }
            scanResult = r;
            Log("扫描完成：合格内存地址 " + r.Candidates.Count.ToString() + " 个，去重后图像版本 " + r.Groups.Count.ToString() + " 个。");
            int hidden = 0;
            foreach (ImageGroup g in r.Groups)
            {
                if (IsRelatedGroup(g)) Log("  " + g.Role + " | " + g.AddressText + " | " + g.FormatText + " | " + g.Note);
                else hidden++;
            }
            if (hidden > 0) Log("另有 " + hidden.ToString() + " 个内部参照或其它缓存图像未在候选列表中显示。");
            lblAutoResult.Text = r.Summary;
            Log(r.Summary);
            if (r.OriginalMatched) Log("已按上传原图内容确认照片簇（原图相似误差 " + (r.OriginalScore * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "%，越小越像）。");
            else if (r.OriginalScore < double.MaxValue) Log("原图匹配误差 " + (r.OriginalScore * 100.0 / 255.0).ToString("F2", CultureInfo.InvariantCulture) + "% 未达阈值（当前阈值 " + txtOriginalThreshold.Text.Trim() + "%）；请调高匹配阈值再试。");
            if (r.ScreenMatched) Log("已按 PixCake 当前窗口画面确认照片簇（屏幕匹配分数 " + r.ScreenScore.ToString("F2", CultureInfo.InvariantCulture) + "）。");
            else if (r.ScreenScore < double.MaxValue) Log("屏幕匹配分数 " + r.ScreenScore.ToString("F2", CultureInfo.InvariantCulture) + " 未达置信阈值，沿用内存候选统计。");
            PopulateCandidates(r);
            if (lvCandidates.Items.Count > 0)
            {
                ImageGroup first = lvCandidates.Items[0].Tag as ImageGroup;
                if (first != null)
                {
                    SetActiveFromGroup(first);
                    Log("未选中候选时默认导出列表第一项：" + first.Role + " @ " + first.Rep.AddressHex);
                }
            }
            else
            {
                activeImage = null; activeOriginal = null; activeDiff = null; activeSource = "";
                lblActive.Text = "当前导出源：尚未载入图像";
                lblPreviewInfo.Text = "未找到候选图像";
                SetPicture(null);
            }
            // When no edited version could be confirmed, collect one self-contained
            // diagnostic report from this computer and print/save it automatically.
            if (r.Original == null)
            {
                try { CollectAndWriteDiagnostics(r); }
                catch (Exception ex) { Log("诊断信息收集失败：" + ex.Message); }
            }
        }

        private static void AppendCacheDiagnostics(StringBuilder sb, string originalPath)
        {
            string baseName = Path.GetFileNameWithoutExtension(originalPath);
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PixCake-qt_pro");
            sb.AppendLine("---- PixCake 缓存元数据（仅诊断，不参与扫描） ----");
            if (!Directory.Exists(root)) { sb.AppendLine("未找到目录: " + root); return; }
            int matched = 0, scanned = 0;
            try
            {
                string[] files = Directory.GetFiles(root, "info", SearchOption.AllDirectories);
                foreach (string f in files)
                {
                    scanned++;
                    try
                    {
                        string text = File.ReadAllText(f);
                        if (text.IndexOf(baseName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        matched++;
                        sb.AppendLine("缓存 info: " + f);
                        sb.AppendLine(text.Replace("\r\n", " ").Replace("\n", " ").Trim());
                        string dir = Path.GetDirectoryName(f);
                        foreach (string f2 in Directory.GetFiles(dir))
                        {
                            FileInfo fi = new FileInfo(f2);
                            sb.AppendLine("  文件: " + fi.Name + " | " + fi.Length.ToString() + " 字节 | " + fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex) { sb.AppendLine("扫描缓存目录失败: " + ex.Message); }
            sb.AppendLine("缓存 info 搜索: 找到 " + matched.ToString() + " 个匹配（共扫描 " + scanned.ToString() + " 个 info）");
        }

        private void CollectAndWriteDiagnostics(ScanResult r)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("===== PixCakeMemExport 自动诊断报告 =====");
            sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("程序版本: " + typeof(MainForm).Assembly.GetName().Version.ToString());
            sb.AppendLine("程序目录: " + AppDomain.CurrentDomain.BaseDirectory);
            sb.AppendLine("系统: " + Environment.OSVersion.VersionString + " | 64位OS: " + Environment.Is64BitOperatingSystem.ToString() + " | 64位进程: " + Environment.Is64BitProcess.ToString() + " | CPU数: " + Environment.ProcessorCount.ToString());
            if (originalRef != null)
            {
                sb.AppendLine("原图路径: " + originalRef.FilePath);
                sb.AppendLine("原图尺寸: " + originalRef.Width.ToString() + "×" + originalRef.Height.ToString());
                try { FileInfo ofi = new FileInfo(originalRef.FilePath); sb.AppendLine("原图文件大小: " + ofi.Length.ToString() + " 字节"); } catch { }
            }
            else sb.AppendLine("原图: (无)");
            sb.AppendLine("扫描目标: " + (meta != null ? meta.Width.ToString() + "×" + meta.Height.ToString() : "(未知)") + " | 阈值: " + txtOriginalThreshold.Text.Trim() + "%");
            sb.AppendLine("扫描摘要: " + r.Summary);
            sb.AppendLine("原始诊断: " + (r.Original == null ? "未找到编辑版" : "存在编辑版") + " | OriginalMatched=" + r.OriginalMatched.ToString() + " | AutoSucceeded=" + r.AutoSucceeded.ToString());
            if (!string.IsNullOrEmpty(r.Diagnostics)) sb.AppendLine(r.Diagnostics.TrimEnd());
            sb.AppendLine("---- 该进程信息 ----");
            try
            {
                using (Process p = Process.GetProcessById(connectedPid))
                {
                    sb.AppendLine("进程: " + p.ProcessName + " | PID: " + p.Id.ToString() + " | 启动: " + p.StartTime.ToString("yyyy-MM-dd HH:mm:ss") + " | WorkingSet: " + p.WorkingSet64.ToString() + " 字节 | 线程: " + p.Threads.Count.ToString());
                    try
                    {
                        string ppath = p.MainModule.FileName;
                        FileVersionInfo vi = FileVersionInfo.GetVersionInfo(ppath);
                        sb.AppendLine("PixCake 路径: " + ppath);
                        sb.AppendLine("PixCake 版本: FileVersion=" + vi.FileVersion + " | ProductVersion=" + vi.ProductVersion + " | FileDescription=" + vi.FileDescription);
                    }
                    catch (Exception ex) { sb.AppendLine("读取 PixCake 版本失败: " + ex.Message); }
                }
            }
            catch (Exception ex) { sb.AppendLine("读取进程信息失败: " + ex.Message); }
            try { if (originalRef != null) AppendCacheDiagnostics(sb, originalRef.FilePath); } catch (Exception ex) { sb.AppendLine("读取缓存元数据失败: " + ex.Message); }
            string diagPath = "";
            try
            {
                string outDir = (txtOutDir.Text ?? "").Trim();
                if (string.IsNullOrEmpty(outDir)) outDir = Path.Combine(exeDir, "导出结果");
                Directory.CreateDirectory(outDir);
                diagPath = Path.Combine(outDir, "pixcake_export_diagnostics.log");
                File.WriteAllText(diagPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex) { sb.AppendLine("写诊断文件失败: " + ex.Message); }
            Log("===== 未找到已编辑版本，以下为自动收集的诊断信息 =====");
            foreach (string line in sb.ToString().Split(new string[] { "\r\n", "\n" }, StringSplitOptions.None)) Log("[诊断] " + line);
            if (!string.IsNullOrEmpty(diagPath)) Log("诊断日志已保存：" + diagPath);
        }

        private static bool IsRelatedGroup(ImageGroup g)
        {
            return g.IsBest || g.IsOriginal || g.Role.StartsWith("其他编辑阶段") || g.Role.StartsWith("带水印") || g.Role.StartsWith("干净");
        }

        private void PopulateCandidates(ScanResult r)
        {
            suppressSelection = true;
            lvCandidates.BeginUpdate();
            try
            {
                lvCandidates.Items.Clear();
                List<ImageGroup> display = new List<ImageGroup>();
                foreach (ImageGroup g in r.Groups) if (IsRelatedGroup(g)) display.Add(g);
                if (display.Count == 0) display = r.Groups;
                foreach (ImageGroup g in display)
                {
                    ListViewItem it = new ListViewItem(g.Role);
                    it.SubItems.Add(g.AddressText);
                    it.SubItems.Add(g.FormatText);
                    it.SubItems.Add(g.Note);
                    it.Tag = g;
                    if (g.IsBest) it.BackColor = Color.FromArgb(223, 245, 234);
                    else if (g.IsOriginal) it.BackColor = Color.FromArgb(238, 243, 250);
                    else if (g.Role.StartsWith("带水印")) it.BackColor = Color.FromArgb(255, 247, 228);
                    else if (g.Role.StartsWith("干净")) it.BackColor = Color.FromArgb(230, 247, 251);
                    else it.BackColor = Color.White;
                    lvCandidates.Items.Add(it);
                }
            }
            finally
            {
                lvCandidates.EndUpdate();
                suppressSelection = false;
            }
        }

        private void OnCandidateSelectionChanged()
        {
            if (suppressSelection) return;
            if (lvCandidates.SelectedItems.Count == 0) return;
            ImageGroup g = lvCandidates.SelectedItems[0].Tag as ImageGroup;
            if (g != null) SetActiveFromGroup(g);
        }

        private void SetActiveFromGroup(ImageGroup g)
        {
            activeImage = g.Rep;
            if (scanResult != null && g == scanResult.Best && scanResult.Original != null)
            {
                activeOriginal = scanResult.Original.Rep;
                activeDiff = scanResult.BestOriginalDiff;
            }
            else
            {
                activeOriginal = null;
                activeDiff = null;
            }
            activeSource = g.Role + " @ " + g.Rep.AddressHex + "（自动扫描候选）";
            txtFileName.Text = BuildBaseName(g);
            lblActive.Text = "当前导出源：" + activeSource;
            lblActive.ForeColor = g.IsBest ? good : ink;
            ShowPreview(g.Rep, g.Role);
        }

        private string BuildBaseName(ImageGroup g)
        {
            Candidate c = g.Rep;
            if (meta != null)
            {
                if (g.IsBest) return meta.FileName + "_已编辑_" + c.Width.ToString() + "x" + c.Height.ToString();
                if (g.IsOriginal) return meta.FileName + "_编辑前_" + c.Width.ToString() + "x" + c.Height.ToString();
                return meta.FileName + "_候选_" + c.Address.ToString("X") + "_" + c.Width.ToString() + "x" + c.Height.ToString();
            }
            return "pixcake_" + (g.IsBest ? "编辑后_" : "候选_") + c.Address.ToString("X") + "_" + c.Width.ToString() + "x" + c.Height.ToString();
        }

        private void ShowPreview(Candidate c, string info)
        {
            if (c == null) { SetPicture(null); lblPreviewInfo.Text = "尚无图像"; return; }
            lblPreviewInfo.Text = info + "  ·  " + c.Width.ToString() + "×" + c.Height.ToString();
            try
            {
                Bitmap thumb = ImageMath.CreateThumbnail(c.Rgb, c.Width, c.Height, 900, 650);
                SetPicture(thumb);
            }
            catch (Exception ex)
            {
                SetPicture(null);
                Log("生成预览失败：" + ex.Message);
            }
        }

        private void SetPicture(Bitmap bmp)
        {
            Image old = picture.Image;
            picture.Image = bmp;
            if (old != null) old.Dispose();
        }

        private void BrowseOutputDirectory()
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择导出目录";
                dlg.ShowNewFolderButton = true;
                if (Directory.Exists(txtOutDir.Text)) dlg.SelectedPath = txtOutDir.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK) txtOutDir.Text = dlg.SelectedPath;
            }
        }

        private void OpenOutputFolder()
        {
            string dir = txtOutDir.Text.Trim();
            if (dir.Length == 0) return;
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex) { Log("打开输出目录失败：" + ex.Message); }
        }

        private ExportOptions BuildExportOptions()
        {
            ExportOptions o = new ExportOptions();
            o.OutputDirectory = txtOutDir.Text.Trim();
            o.BaseName = txtFileName.Text.Trim();
            // GUI v1.2 exports only the one selected cache image as PNG.
            // No JPG, comparison sheet, or .txt report side files.
            o.SaveJpeg = false;
            o.SaveBefore = false;
            o.SaveReport = false;
            o.BoxWatermarks = chkBoxWatermarks.Checked;
            if (scanResult != null)
            {
                if (scanResult.Original != null && scanResult.Original.Rep != null) o.WatermarkCleanRgb = scanResult.Original.Rep.Rgb;
                if (scanResult.WatermarkReference != null && scanResult.WatermarkReference.Rep != null) o.WatermarkReferenceRgb = scanResult.WatermarkReference.Rep.Rgb;
            }
            o.ProcessId = connectedPid;
            o.SourceDescription = activeSource;
            return o;
        }

        private ImageGroup GetChosenExportGroup()
        {
            ImageGroup chosen = null;
            if (lvCandidates.SelectedItems.Count > 0) chosen = lvCandidates.SelectedItems[0].Tag as ImageGroup;
            if (chosen == null && lvCandidates.Items.Count > 0) chosen = lvCandidates.Items[0].Tag as ImageGroup;
            if (chosen == null && scanResult != null && scanResult.Groups.Count > 0) chosen = scanResult.Groups[0];
            return chosen;
        }

        private void ExportCurrentImage()
        {
            ImageGroup chosen = GetChosenExportGroup();
            if (chosen == null)
            {
                MessageBox.Show(this, "还没有找到可导出的缓存。请先打开图片并点击“扫描识别”。", "没有导出内容", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (activeImage == null || activeImage != chosen.Rep) SetActiveFromGroup(chosen);
            if (string.IsNullOrWhiteSpace(txtOutDir.Text))
            {
                MessageBox.Show(this, "请选择输出目录。", "输出目录为空", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (string.IsNullOrWhiteSpace(txtFileName.Text))
            {
                MessageBox.Show(this, "请填写文件名前缀。", "文件名为空", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            ExportOptions opt = BuildExportOptions();
            ExportResult result = null;
            Cursor oldCursor = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            try
            {
                try
                {
                    result = ExportService.Export(activeImage, opt, Log);
                }
                catch (IOException ioe)
                {
                    if (ioe.Message.StartsWith("文件已存在："))
                    {
                        DialogResult dr = MessageBox.Show(this, ioe.Message.Substring(6) + "\n\n目标文件已存在，是否覆盖？", "文件已存在", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        if (dr != DialogResult.Yes) { Log("导出已取消：目标文件已存在。"); return; }
                        opt.Overwrite = true;
                        result = ExportService.Export(activeImage, opt, Log);
                    }
                    else throw;
                }
                Log("导出完成：" + result.Files.Count.ToString() + " 个文件，像素 SHA-256 " + result.PixelSha256.Substring(0, 16) + "...");
                string list = string.Join(Environment.NewLine, result.Files.ToArray());
                MessageBox.Show(this, "导出完成。\n\n" + list, "PixCake 内存导出", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Log("导出失败：" + ex.Message);
                MessageBox.Show(this, ex.Message, "导出失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                Cursor.Current = oldCursor;
            }
        }
    }
}
