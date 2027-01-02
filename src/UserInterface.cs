using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

[assembly: AssemblyTitle("PixCakeMemExport")]
[assembly: AssemblyDescription("PixCake memory image extraction UI")]
[assembly: AssemblyProduct("PixCakeMemExport")]
[assembly: AssemblyVersion("3.2.20.0")]
[assembly: AssemblyFileVersion("3.2.20.0")]

namespace PixCakeMemExport
{
    internal static class UiProgram
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // The manifest is asInvoker so the program can always start as a normal
            // user. By default we still try to relaunch elevated (the previous
            // requireAdministrator manifest behavior). --no-elevate skips UAC; if UAC
            // is cancelled we keep running at the current, lower integrity level.
            if (!HasArgument(args, "--no-elevate") && !HasArgument(args, "--elevated-attempt")
                && !IsAdministrator() && TryStartElevated(args))
                return;
            bool createdNew;
            using (Mutex singleInstance = new Mutex(true, "Local\\PixCakeMemExport.UI", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("PixCake 编辑图提取已经在运行，请切换到已打开的窗口。", "PixCakeMemExport", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                try
                {
                    Application.Run(new MainForm());
                }
                catch (Exception error)
                {
                    MessageBox.Show("程序异常：" + error.Message, "PixCakeMemExport", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        internal static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static bool HasArgument(string[] args, string expected)
        {
            if (args == null) return false;
            foreach (string arg in args)
                if (string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool TryStartElevated(string[] args)
        {
            try
            {
                string childArgs = JoinArguments(args);
                if (childArgs.Length > 0) childArgs += " ";
                childArgs += "--elevated-attempt";
                ProcessStartInfo start = new ProcessStartInfo();
                start.FileName = Application.ExecutablePath;
                start.Arguments = childArgs;
                start.UseShellExecute = true;
                start.Verb = "runas";
                Process.Start(start);
                return true;
            }
            catch { return false; }
        }

        private static string JoinArguments(string[] args)
        {
            if (args == null || args.Length == 0) return "";
            StringBuilder builder = new StringBuilder();
            foreach (string arg in args)
            {
                if (builder.Length > 0) builder.Append(' ');
                builder.Append(QuoteArgument(arg));
            }
            return builder.ToString();
        }

        private static string QuoteArgument(string arg)
        {
            if (arg == null) arg = "";
            if (arg.Length > 0 && arg.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return arg;
            StringBuilder builder = new StringBuilder();
            builder.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    backslashes = 0;
                    continue;
                }
                if (backslashes > 0) { builder.Append('\\', backslashes); backslashes = 0; }
                builder.Append(c);
            }
            if (backslashes > 0) builder.Append('\\', backslashes * 2);
            builder.Append('"');
            return builder.ToString();
        }
    }

    public sealed class MainForm : Form
    {
        private readonly ExtractionManager manager = new ExtractionManager();
        private readonly Timer pollTimer = new Timer();
        private ExtractionSession session;
        private ImageArtifact lastArtifact;
        private string lastShownSha = "";
        private bool manualScanMode;
        private readonly List<string> logLines = new List<string>();
        private string lastLogSnapshotKey = "";
        private string lastLoggedArtifactSha = "";
        private bool bannerOverride;
        private bool hookBusy;
        private readonly HookFeedbackTracker hookFeedback = new HookFeedbackTracker();
        private readonly AutoHookPolicy autoHookPolicy = new AutoHookPolicy();
        private DateTime lastHookRefreshUtc = DateTime.MinValue;
        private DateTime lastAutoInjectCheckUtc = DateTime.MinValue;
        private string lastHookLogText = "";
        private int[] lastKnownPixcakePids = new int[0];
        private double currentEffectiveThresholdPercent = 15.0;

        private TextBox txtOriginal;
        private NumericUpDown numThreshold;
        private NumericUpDown numInterval;
        private Button btnBrowse;
        private Button btnStart;
        private Button btnStop;
        private Button btnScan;
        private Button btnInjectHook;
        private Button btnUnloadHook;
        private Button btnSave;
        private Button btnLog;
        private PictureBox originalPreviewBox;
        private PictureBox resultPreviewBox;
        private FlowLayoutPanel candidatePanel;
        private readonly List<ImageArtifact> candidateImages = new List<ImageArtifact>();
        private readonly List<Image> candidateThumbnails = new List<Image>();
        private readonly List<Button> candidateButtons = new List<Button>();
        private int selectedCandidateIndex = -1;
        private string candidateListKey = "";
        private ProgressBar progressBar;
        private Label lblProgressPercent;
        private Label lblState;
        private Label lblDetails;
        private Label lblMessage;
        private Label lblError;
        private Label lblHookState;

        public MainForm()
        {
            Text = "PixCake 编辑图提取 v" + Application.ProductVersion;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1240, 820);
            MinimumSize = new Size(1000, 700);
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;

            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 6;
            root.Padding = new Padding(12);
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 118F));

            // ---- Original file row ----
            TableLayoutPanel fileRow = new TableLayoutPanel();
            fileRow.Dock = DockStyle.Fill;
            fileRow.AutoSize = true;
            fileRow.ColumnCount = 3;
            fileRow.RowCount = 1;
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            fileRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Label fileLabel = new Label();
            fileLabel.Text = "原图";
            fileLabel.AutoSize = true;
            fileLabel.Anchor = AnchorStyles.Left;
            fileLabel.Margin = new Padding(0, 8, 8, 0);
            txtOriginal = new TextBox();
            txtOriginal.Dock = DockStyle.Fill;
            txtOriginal.ReadOnly = true;
            txtOriginal.Margin = new Padding(0, 5, 8, 5);
            btnBrowse = new Button();
            btnBrowse.Text = "选择 / 更换原图...";
            btnBrowse.AutoSize = true;
            btnBrowse.Padding = new Padding(8, 3, 8, 3);
            btnBrowse.Click += new EventHandler(BrowseClick);
            fileRow.Controls.Add(fileLabel, 0, 0);
            fileRow.Controls.Add(txtOriginal, 1, 0);
            fileRow.Controls.Add(btnBrowse, 2, 0);

            // ---- Options and actions row ----
            FlowLayoutPanel actions = new FlowLayoutPanel();
            actions.Dock = DockStyle.Fill;
            actions.AutoSize = true;
            actions.WrapContents = true;
            actions.Padding = new Padding(0, 8, 0, 2);
            actions.Controls.Add(MakeLabel("匹配阈值 %"));
            numThreshold = new NumericUpDown();
            numThreshold.DecimalPlaces = 1;
            numThreshold.Minimum = 0.1M;
            numThreshold.Maximum = 100M;
            numThreshold.Increment = 0.5M;
            numThreshold.Value = 15.0M;
            numThreshold.Width = 68;
            numThreshold.Margin = new Padding(0, 3, 16, 0);
            actions.Controls.Add(numThreshold);
            actions.Controls.Add(MakeLabel("扫描间隔 ms"));
            numInterval = new NumericUpDown();
            numInterval.Minimum = 200M;
            numInterval.Maximum = 60000M;
            numInterval.Increment = 250M;
            numInterval.Value = 1500M;
            numInterval.Width = 82;
            numInterval.Margin = new Padding(0, 3, 16, 0);
            actions.Controls.Add(numInterval);
            btnStart = MakeButton("开始监控");
            btnStart.Click += new EventHandler(StartClick);
            btnStop = MakeButton("停止");
            btnStop.Click += new EventHandler(StopClick);
            btnScan = MakeButton("内存扫描");
            btnScan.Click += new EventHandler(ScanOnceClick);
            btnInjectHook = MakeButton("注入HOOK");
            btnInjectHook.Click += new EventHandler(InjectHookClick);
            btnUnloadHook = MakeButton("卸载HOOK");
            btnUnloadHook.Click += new EventHandler(UnloadHookClick);
            btnSave = MakeButton("保存所选 PNG...");
            btnSave.Click += new EventHandler(SaveClick);
            btnLog = MakeButton("导出日志");
            btnLog.Click += new EventHandler(ExportLogClick);
            actions.Controls.Add(btnStart);
            actions.Controls.Add(btnStop);
            actions.Controls.Add(btnScan);
            actions.Controls.Add(btnInjectHook);
            actions.Controls.Add(btnUnloadHook);
            actions.Controls.Add(btnSave);
            actions.Controls.Add(btnLog);

            // ---- Notice/state banner: orange threshold hint or final scan state ----
            lblState = new Label();
            lblState.AutoSize = true;
            lblState.AutoEllipsis = true;
            lblState.Text = "尚未开始";
            lblState.Font = new Font(Font, FontStyle.Bold);
            lblState.Margin = new Padding(3, 3, 3, 4);

            // ---- Scan progress row ----
            TableLayoutPanel progressRow = new TableLayoutPanel();
            progressRow.Dock = DockStyle.Fill;
            progressRow.AutoSize = true;
            progressRow.ColumnCount = 3;
            progressRow.RowCount = 1;
            progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Label progressCaption = new Label();
            progressCaption.Text = "检索进度";
            progressCaption.AutoSize = true;
            progressCaption.Anchor = AnchorStyles.Left;
            progressCaption.Margin = new Padding(0, 3, 8, 0);
            progressBar = new ProgressBar();
            progressBar.Dock = DockStyle.Fill;
            progressBar.Minimum = 0;
            progressBar.Maximum = 100;
            progressBar.Value = 0;
            progressBar.Height = 18;
            progressBar.Margin = new Padding(0, 4, 10, 4);
            lblProgressPercent = new Label();
            lblProgressPercent.Text = "0%";
            lblProgressPercent.AutoSize = true;
            lblProgressPercent.MinimumSize = new Size(44, 0);
            lblProgressPercent.TextAlign = ContentAlignment.MiddleRight;
            lblProgressPercent.Anchor = AnchorStyles.Right;
            lblProgressPercent.Margin = new Padding(0, 3, 0, 0);
            progressRow.Controls.Add(progressCaption, 0, 0);
            progressRow.Controls.Add(progressBar, 1, 0);
            progressRow.Controls.Add(lblProgressPercent, 2, 0);

            // ---- Original / candidate list / result previews ----
            TableLayoutPanel previews = new TableLayoutPanel();
            previews.Dock = DockStyle.Fill;
            previews.ColumnCount = 3;
            previews.RowCount = 2;
            previews.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            previews.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34F));
            previews.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            previews.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            previews.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            Label originalCaption = new Label();
            originalCaption.Text = "原图预览（左侧）";
            originalCaption.AutoSize = true;
            originalCaption.Font = new Font(Font, FontStyle.Bold);
            originalCaption.ForeColor = Color.FromArgb(38, 58, 84);
            originalCaption.Margin = new Padding(3, 4, 0, 5);
            Label candidateCaption = new Label();
                candidateCaption.Text = "候选完整帧（点击选择；优先匹配当前画面）";
            candidateCaption.AutoSize = true;
            candidateCaption.Font = new Font(Font, FontStyle.Bold);
            candidateCaption.ForeColor = Color.FromArgb(112, 76, 24);
            candidateCaption.Margin = new Padding(7, 4, 0, 5);
            Label resultCaption = new Label();
            resultCaption.Text = "结果图（右侧）";
            resultCaption.AutoSize = true;
            resultCaption.Font = new Font(Font, FontStyle.Bold);
            resultCaption.ForeColor = Color.FromArgb(24, 92, 63);
            resultCaption.Margin = new Padding(7, 4, 0, 5);
            originalPreviewBox = new PictureBox();
            originalPreviewBox.Dock = DockStyle.Fill;
            originalPreviewBox.SizeMode = PictureBoxSizeMode.Zoom;
            originalPreviewBox.BackColor = Color.FromArgb(26, 28, 32);
            originalPreviewBox.BorderStyle = BorderStyle.FixedSingle;
            originalPreviewBox.Margin = new Padding(0, 0, 5, 0);
            originalPreviewBox.Paint += new PaintEventHandler(PreviewPaint);
            candidatePanel = new FlowLayoutPanel();
            candidatePanel.Dock = DockStyle.Fill;
            candidatePanel.FlowDirection = FlowDirection.TopDown;
            candidatePanel.WrapContents = false;
            candidatePanel.AutoScroll = true;
            candidatePanel.BackColor = Color.FromArgb(26, 28, 32);
            candidatePanel.BorderStyle = BorderStyle.FixedSingle;
            candidatePanel.Margin = new Padding(0, 0, 5, 0);
            candidatePanel.Padding = new Padding(4);
            candidatePanel.ClientSizeChanged += delegate(object sender, EventArgs args) { ResizeCandidateControls(); };
            resultPreviewBox = new PictureBox();
            resultPreviewBox.Dock = DockStyle.Fill;
            resultPreviewBox.SizeMode = PictureBoxSizeMode.Zoom;
            resultPreviewBox.BackColor = Color.FromArgb(26, 28, 32);
            resultPreviewBox.BorderStyle = BorderStyle.FixedSingle;
            resultPreviewBox.Margin = new Padding(5, 0, 0, 0);
            resultPreviewBox.Paint += new PaintEventHandler(PreviewPaint);
            previews.Controls.Add(originalCaption, 0, 0);
            previews.Controls.Add(candidateCaption, 1, 0);
            previews.Controls.Add(resultCaption, 2, 0);
            previews.Controls.Add(originalPreviewBox, 0, 1);
            previews.Controls.Add(candidatePanel, 1, 1);
            previews.Controls.Add(resultPreviewBox, 2, 1);

            // ---- Status area ----
            TableLayoutPanel status = new TableLayoutPanel();
            status.Dock = DockStyle.Fill;
            status.ColumnCount = 1;
            status.RowCount = 4;
            status.Padding = new Padding(4, 2, 4, 2);
            status.BackColor = Color.White;
            status.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            status.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            status.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            status.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            lblHookState = new Label();
            lblHookState.AutoSize = true;
            lblHookState.AutoEllipsis = true;
            lblHookState.Text = "HOOK 状态：检查中...";
            lblHookState.ForeColor = Color.DimGray;
            lblDetails = new Label();
            lblDetails.AutoSize = true;
            lblDetails.Text = "选择或拖入原图后，点击“内存扫描”执行一次并发扫描，或点击“开始监控”持续获取最新编辑图。";
            lblMessage = new Label();
            lblMessage.AutoSize = true;
            lblMessage.AutoEllipsis = true;
            lblMessage.Text = "";
            lblMessage.ForeColor = Color.DimGray;
            lblError = new Label();
            lblError.AutoSize = true;
            lblError.AutoEllipsis = true;
            lblError.Text = "";
            lblError.ForeColor = Color.Firebrick;
            status.Controls.Add(lblHookState, 0, 0);
            status.Controls.Add(lblDetails, 0, 1);
            status.Controls.Add(lblMessage, 0, 2);
            status.Controls.Add(lblError, 0, 3);

            root.Controls.Add(fileRow, 0, 0);
            root.Controls.Add(actions, 0, 1);
            root.Controls.Add(lblState, 0, 2);
            root.Controls.Add(progressRow, 0, 3);
            root.Controls.Add(previews, 0, 4);
            root.Controls.Add(status, 0, 5);
            Controls.Add(root);
            EnableDragDrop(this);

            pollTimer.Interval = 400;
            pollTimer.Tick += new EventHandler(PollTimerTick);
            pollTimer.Start();
            FormClosing += new FormClosingEventHandler(MainFormClosing);
            UpdateControls();
            RebuildCandidatePanel();
            AppendLog("界面启动：版本 " + Application.ProductVersion + "，系统 " + Environment.OSVersion + "，CLR " + Environment.Version);
            AppendLog("启动权限：" + (UiProgram.IsAdministrator() ? "管理员（High）" : "标准用户（非管理员）"));
        }

        private Label MakeLabel(string text)
        {
            Label label = new Label();
            label.Text = text;
            label.AutoSize = true;
            label.Margin = new Padding(0, 6, 5, 0);
            return label;
        }

        private Button MakeButton(string text)
        {
            Button button = new Button();
            button.Text = text;
            button.AutoSize = true;
            button.Padding = new Padding(10, 3, 10, 3);
            button.Margin = new Padding(0, 2, 7, 0);
            return button;
        }

        private void BrowseClick(object sender, EventArgs e)
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择 PixCake 当前照片对应的原图";
                dialog.Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff;*.webp|所有文件|*.*";
                dialog.CheckFileExists = true;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                SelectOriginal(dialog.FileName);
            }
        }

        private void EnableDragDrop(Control control)
        {
            control.AllowDrop = true;
            control.DragEnter += new DragEventHandler(OriginalDragEnter);
            control.DragDrop += new DragEventHandler(OriginalDragDrop);
            foreach (Control child in control.Controls) EnableDragDrop(child);
        }

        private void OriginalDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = DragDropEffects.None;
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0 && File.Exists(files[0])) e.Effect = DragDropEffects.Copy;
        }

        private void OriginalDragDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            SelectOriginal(files[0]);
        }

        private void SelectOriginal(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                MessageBox.Show(this, "找不到原图文件：" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                // Selecting a different original stops any old session, but never starts
                // scanning by itself; the user chooses 内存扫描 or 开始监控 explicitly.
                StopSession(true);
                ClearOriginalPreview();
                txtOriginal.Text = path;
                lblState.Text = "原图已加载（等待操作）";
                lblState.ForeColor = SystemColors.ControlText;
                bannerOverride = false;
                lblDetails.Text = "原图：" + path;
                lblMessage.Text = "点击“内存扫描”执行一次并发扫描，或点击“开始监控”持续监控。";
                lblError.Text = "";
                SetOriginalPreview(LoadOriginalPreview(path, 1800));
                SetProgress(0, "0%");
                AppendLog("选择原图：" + path);
            }
            catch (Exception error)
            {
                lblState.Text = "无法打开原图";
                lblState.ForeColor = Color.Firebrick;
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = error.Message;
                AppendLog("打开原图失败：" + error.Message);
                MessageBox.Show(this, "无法打开原图：" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                Cursor = previous;
                UpdateControls();
            }
        }

        private static RotateFlipType OrientationFlip(int orientation)
        {
            if (orientation == 2) return RotateFlipType.RotateNoneFlipX;
            if (orientation == 3) return RotateFlipType.Rotate180FlipNone;
            if (orientation == 4) return RotateFlipType.Rotate180FlipX;
            if (orientation == 5) return RotateFlipType.Rotate90FlipX;
            if (orientation == 6) return RotateFlipType.Rotate90FlipNone;
            if (orientation == 7) return RotateFlipType.Rotate270FlipX;
            if (orientation == 8) return RotateFlipType.Rotate270FlipNone;
            return RotateFlipType.RotateNoneFlipNone;
        }

        private static Image LoadOriginalPreview(string path, int maxSide)
        {
            using (Bitmap loaded = new Bitmap(path))
            {
                int orientation = 1;
                try
                {
                    foreach (PropertyItem item in loaded.PropertyItems)
                    {
                        if (item.Id == 0x0112 && item.Value != null && item.Value.Length >= 2)
                        {
                            orientation = BitConverter.ToUInt16(item.Value, 0);
                            break;
                        }
                    }
                }
                catch { }
                using (Bitmap oriented = new Bitmap(loaded.Width, loaded.Height, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(oriented))
                        g.DrawImage(loaded, new Rectangle(0, 0, loaded.Width, loaded.Height));
                    RotateFlipType flip = OrientationFlip(orientation);
                    if (flip != RotateFlipType.RotateNoneFlipNone) oriented.RotateFlip(flip);
                    double scale = Math.Min(1.0, (double)maxSide / Math.Max(oriented.Width, oriented.Height));
                    int newWidth = Math.Max(1, (int)Math.Round(oriented.Width * scale));
                    int newHeight = Math.Max(1, (int)Math.Round(oriented.Height * scale));
                    Bitmap result = new Bitmap(newWidth, newHeight, PixelFormat.Format24bppRgb);
                    using (Graphics g = Graphics.FromImage(result))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        g.DrawImage(oriented, new Rectangle(0, 0, newWidth, newHeight));
                    }
                    return result;
                }
            }
        }

        private void StartClick(object sender, EventArgs e)
        {
            if (txtOriginal.Text.Trim().Length == 0)
            {
                MessageBox.Show(this, "请先选择或拖入原图。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try { StartMonitoring(); }
            finally { Cursor = previous; UpdateControls(); }
        }

        private bool StartMonitoring()
        {
            string path = txtOriginal.Text.Trim();
            if (path.Length == 0) return false;
            if (session != null) StopSession(true);
            try
            {
                manualScanMode = false;
                session = manager.Create(path, (double)numThreshold.Value, (int)numInterval.Value, 0, false);
                ClearResultPreview();
                lblState.Text = "正在连接 PixCake 并并行扫描内存...";
                lblState.ForeColor = SystemColors.ControlText;
                bannerOverride = false;
                lblDetails.Text = "原图：" + path;
                lblMessage.Text = "";
                lblError.Text = "";
                lastArtifact = null; lastShownSha = "";
                lastLogSnapshotKey = ""; lastLoggedArtifactSha = "";
                SetProgress(0, "0%");
                AppendLog("开始监控：" + path + " | threshold=" + numThreshold.Value.ToString("0.0") + "% | interval=" + numInterval.Value.ToString("0") + "ms");
                return true;
            }
            catch (Exception error)
            {
                session = null;
                lblState.Text = "启动失败";
                lblState.ForeColor = Color.Firebrick;
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = error.Message;
                AppendLog("开始监控失败：" + error.Message);
                MessageBox.Show(this, "无法开始监控：" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            finally
            {
                UpdateControls();
            }
        }

        private void ScanOnceClick(object sender, EventArgs e)
        {
            if (txtOriginal.Text.Trim().Length == 0)
            {
                MessageBox.Show(this, "请先选择或拖入原图。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try { StartSingleScan(); }
            finally { Cursor = previous; UpdateControls(); }
        }

        private bool StartSingleScan()
        {
            string path = txtOriginal.Text.Trim();
            if (path.Length == 0) return false;
            if (session != null) StopSession(true);
            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                session = manager.Create(path, (double)numThreshold.Value, (int)numInterval.Value, 0, true);
                manualScanMode = true;
                ClearResultPreview();
                lblState.Text = "正在并行扫描内存（单次）...";
                lblState.ForeColor = SystemColors.ControlText;
                bannerOverride = false;
                lblDetails.Text = "原图：" + path;
                lblMessage.Text = "";
                lblError.Text = "";
                lastArtifact = null; lastShownSha = "";
                lastLogSnapshotKey = ""; lastLoggedArtifactSha = "";
                SetProgress(0, "0%");
                AppendLog("开始单次内存扫描：" + path + " | threshold=" + numThreshold.Value.ToString("0.0") + "% | 并发扫描已启用");
                return true;
            }
            catch (Exception error)
            {
                session = null; manualScanMode = false;
                lblState.Text = "内存扫描启动失败";
                lblState.ForeColor = Color.Firebrick;
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = error.Message;
                AppendLog("启动单次内存扫描失败：" + error.Message);
                MessageBox.Show(this, "无法开始内存扫描：" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            finally
            {
                Cursor = previous;
                UpdateControls();
            }
        }

        private void StopClick(object sender, EventArgs e)
        {
            bool wasManual = manualScanMode;
            StopSession(false);
            lblState.Text = wasManual
                ? (lastArtifact != null ? "已停止扫描（保留上一张结果）" : "已停止扫描")
                : (lastArtifact != null ? "已停止监控（保留上一张结果）" : "已停止监控");
            lblState.ForeColor = SystemColors.ControlText;
            bannerOverride = false;
            lblMessage.Text = "";
            lblError.Text = "";
            AppendLog(wasManual ? "用户停止单次内存扫描。" : "用户停止监控。");
            UpdateControls();
        }

        private void StopSession(bool clearResult)
        {
            bool hadSession = session != null;
            if (session != null)
            {
                try { manager.Delete(session.Id); } catch { }
                session = null;
            }
            if (clearResult) ClearResultPreview();
            manualScanMode = false;
            if (hadSession) SetProgress(0, "—");
            UpdateControls();
        }

        private void RefreshHookStatus()
        {
            if ((DateTime.UtcNow - lastHookRefreshUtc).TotalMilliseconds < 2000) return;
            lastHookRefreshUtc = DateTime.UtcNow;
            try
            {
                List<HookProcessStatus> statuses = RuntimeWatermarkHook.GetPixCakeStatuses();
                lastKnownPixcakePids = new int[statuses.Count];
                for (int i = 0; i < statuses.Count; i++) lastKnownPixcakePids[i] = statuses[i].Pid;
                string text;
                Color color;
                if (statuses.Count == 0)
                {
                    text = "HOOK 状态：未注入（PixCake 未运行）";
                    color = Color.DimGray;
                }
                else
                {
                    int supported = 0, totalTargets = 0, hookedTargets = 0, unsupported = 0;
                    string firstError = null; string versions = ""; int firstPid = 0;
                    foreach (HookProcessStatus status in statuses)
                    {
                        if (status.State == "unsupported")
                        {
                            unsupported++;
                            if (firstError == null && !string.IsNullOrEmpty(status.Error)) firstError = status.Error;
                            continue;
                        }
                        supported++;
                        if (firstPid == 0) firstPid = status.Pid;
                        totalTargets += status.TargetCount;
                        hookedTargets += status.HookedTargetCount;
                        if (!string.IsNullOrEmpty(status.Error) && firstError == null) firstError = status.Error;
                        if (!string.IsNullOrEmpty(status.Version) && versions.IndexOf(status.Version, StringComparison.Ordinal) < 0)
                            versions += (versions.Length == 0 ? "" : "、") + status.Version;
                    }
                    if (supported == 0)
                    {
                        text = "HOOK 状态：不支持当前 PixCake" + (firstError == null ? "" : "｜" + firstError);
                        color = Color.Firebrick;
                    }
                    else if (totalTargets > 0 && hookedTargets == totalTargets)
                    {
                        text = "HOOK 状态：已注入（" + hookedTargets + "/" + totalTargets + " 个水印入口，PID " + firstPid + (supported > 1 ? " 等 " + supported + " 个进程" : "")
                            + (versions.Length == 0 ? "" : " · PixCake " + versions) + "）";
                        if (unsupported > 0) text += "｜另有 " + unsupported + " 个进程不支持";
                        color = Color.ForestGreen;
                    }
                    else if (hookedTargets == 0)
                    {
                        text = "HOOK 状态：未注入（PixCake " + versions + "，原始入口）";
                        if (unsupported > 0) text += "｜另有 " + unsupported + " 个进程不支持";
                        color = Color.DarkOrange;
                    }
                    else
                    {
                        text = "HOOK 状态：部分注入（" + hookedTargets + "/" + totalTargets + " 个水印入口";
                        if (supported > 1) text += "，PID " + firstPid + " 等 " + supported + " 个进程";
                        text += "）";
                        color = Color.DarkOrange;
                    }
                    if (text.Length > 190) text = text.Substring(0, 190) + "…";
                }
                bool clearHookMessage, clearHookError;
                hookFeedback.ObserveStatus(text, session != null, lblMessage.Text, lblError.Text, out clearHookMessage, out clearHookError);
                if (clearHookMessage) lblMessage.Text = "";
                if (clearHookError) lblError.Text = "";
                lblHookState.Text = text;
                lblHookState.ForeColor = color;
                if (text != lastHookLogText)
                {
                    lastHookLogText = text;
                    AppendLog("HOOK 状态：" + text);
                }
            }
            catch (Exception error)
            {
                lblHookState.ForeColor = Color.Firebrick;
                lblHookState.Text = "HOOK 状态：查询失败｜" + error.Message;
            }
        }

        private void InjectHookClick(object sender, EventArgs e)
        {
            ApplyHook(true);
        }

        private void UnloadHookClick(object sender, EventArgs e)
        {
            ApplyHook(false);
        }

        private void ApplyHook(bool inject)
        {
            if (hookBusy) return;
            hookFeedback.ResetActionFeedback();
            Cursor previous = Cursor;
            Cursor = Cursors.WaitCursor;
            hookBusy = true;
            UpdateControls();
            try
            {
                List<HookProcessStatus> statuses = RuntimeWatermarkHook.GetPixCakeStatuses();
                if (statuses.Count == 0)
                {
                    lblError.Text = "";
                    lblMessage.Text = inject
                        ? "没有正在运行的 PixCake。请先打开 PixCake，等预览加载完成后再点击“注入HOOK”。"
                        : "PixCake 已关闭；进程内的 HOOK 已随进程退出，无需恢复。";
                    AppendLog(lblMessage.Text);
                    lastHookRefreshUtc = DateTime.MinValue;
                    RefreshHookStatus();
                    hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
                    return;
                }
                List<HookProcessStatus> targets = new List<HookProcessStatus>();
                string unsupportedError = null;
                int totalEntries = 0;
                foreach (HookProcessStatus status in statuses)
                {
                    if (status.State == "unsupported")
                    {
                        if (unsupportedError == null) unsupportedError = status.Error;
                        continue;
                    }
                    targets.Add(status);
                    totalEntries += status.TargetCount;
                }
                if (targets.Count == 0)
                {
                    lblMessage.Text = "无法" + (inject ? "注入" : "卸载") + " HOOK：当前 PixCake 未通过特征检查。" + (unsupportedError ?? "");
                    lblError.ForeColor = Color.Firebrick;
                    lblError.Text = unsupportedError ?? "当前 PixCake 版本不支持。";
                    AppendLog(lblMessage.Text);
                    lastHookRefreshUtc = DateTime.MinValue;
                    RefreshHookStatus();
                    hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
                    return;
                }
                int succeeded = 0, failed = 0; string firstFailure = null;
                foreach (HookProcessStatus target in targets)
                {
                    string message;
                    bool ok = inject ? RuntimeWatermarkHook.TryInstall(target.Pid, out message) : RuntimeWatermarkHook.TryRestore(target.Pid, out message);
                    if (ok) succeeded++;
                    else
                    {
                        failed++;
                        if (firstFailure == null) firstFailure = "PID " + target.Pid + "：" + message;
                    }
                }
                lastHookRefreshUtc = DateTime.MinValue;
                RefreshHookStatus();
                if (failed == 0)
                {
                    lblError.Text = "";
                    lblMessage.Text = (inject ? "HOOK 已注入：" : "HOOK 已卸载：") + succeeded + " 个 PixCake 进程"
                        + (inject ? "，已启用 " : "，已恢复 ") + totalEntries + " 个水印入口"
                        + (inject ? "。现在可以点击“内存扫描”或“开始监控”。" : "。");
                    AppendLog(lblMessage.Text);
                    hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
                }
                else
                {
                    lblMessage.Text = (inject ? "注入 HOOK 失败：" : "卸载 HOOK 失败：") + failed + "/" + targets.Count + " 个进程。";
                    lblError.ForeColor = Color.Firebrick;
                    lblError.Text = firstFailure ?? "未知错误";
                    AppendLog(lblMessage.Text + " " + (firstFailure ?? ""));
                    hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
                }
            }
            catch (Exception error)
            {
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = error.Message;
                AppendLog("HOOK 操作异常：" + error.Message);
                hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
            }
            finally
            {
                hookBusy = false;
                Cursor = previous;
                UpdateControls();
            }
        }


        private void TryAutoInjectNewProcesses()
        {
            if ((DateTime.UtcNow - lastAutoInjectCheckUtc).TotalMilliseconds < 2000) return;
            lastAutoInjectCheckUtc = DateTime.UtcNow;
            try
            {
                List<HookProcessStatus> statuses = RuntimeWatermarkHook.GetPixCakeStatuses();
                List<HookProcessStatus> targets = new List<HookProcessStatus>();
                int totalEntries = 0;
                foreach (HookProcessStatus status in statuses)
                {
                    if (status.Pid <= 0 || status.TargetCount == 0) continue;
                    if (status.State != "original" && status.State != "partial" && status.State != "hooked") continue;
                    if (!autoHookPolicy.TryClaim(status.Pid, status.StartTicks, status.Hooked)) continue;
                    targets.Add(status);
                    totalEntries += status.TargetCount;
                }
                if (targets.Count == 0) return;
                int succeeded = 0, failed = 0; string firstFailure = null;
                foreach (HookProcessStatus target in targets)
                {
                    string message;
                    if (RuntimeWatermarkHook.TryInstall(target.Pid, out message)) succeeded++;
                    else
                    {
                        failed++;
                        if (firstFailure == null) firstFailure = "PID " + target.Pid + "：" + message;
                    }
                }
                lastHookRefreshUtc = DateTime.MinValue;
                RefreshHookStatus();
                if (failed == 0)
                {
                    lblError.Text = "";
                    lblMessage.Text = "已自动注入 HOOK：" + succeeded + " 个 PixCake 进程（" + totalEntries + " 个水印入口）。请在 PixCake 中触发一次重渲染以刷新预览。";
                    AppendLog(lblMessage.Text);
                    hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
                }
                else
                {
                    lblMessage.Text = "自动注入 HOOK 失败：" + failed + "/" + targets.Count + " 个进程。";
                    lblError.ForeColor = Color.Firebrick;
                    lblError.Text = firstFailure ?? "未知错误";
                    AppendLog(lblMessage.Text + " " + (firstFailure ?? ""));
                    hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
                }
            }
            catch (Exception error)
            {
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = error.Message;
                AppendLog("自动注入 HOOK 异常：" + error.Message);
                hookFeedback.TrackActionFeedback(lblMessage.Text, lblError.Text);
            }
        }

        private void ClearStaleResultForProcessChange()
        {
            if (lastArtifact == null || lastArtifact.Pid <= 0 || lastKnownPixcakePids.Length == 0) return;
            if (Array.IndexOf(lastKnownPixcakePids, lastArtifact.Pid) >= 0) return;
            ClearResultPreview();
            lblDetails.Text = "PixCake 进程已更换，旧结果已清除；请重新内存扫描。";
            AppendLog("PixCake 进程已更换，已清除上一进程的结果预览。");
        }

        private void PollTimerTick(object sender, EventArgs e)
        {
            TryAutoInjectNewProcesses();
            RefreshHookStatus();
            ClearStaleResultForProcessChange();
            if (session == null) return;
            try
            {
                Dictionary<string, object> snapshot = session.Snapshot();
                string state = Convert.ToString(snapshot["state"]);
                string message = Convert.ToString(snapshot["message"]);
                string lastError = snapshot["lastError"] == null ? "" : Convert.ToString(snapshot["lastError"]);
                bool scanning = snapshot.ContainsKey("scanning") && snapshot["scanning"] != null && Convert.ToBoolean(snapshot["scanning"]);
                bool completed = snapshot.ContainsKey("completed") && snapshot["completed"] != null && Convert.ToBoolean(snapshot["completed"]);
                string scanProgressText = snapshot["scanProgressText"] == null ? "" : Convert.ToString(snapshot["scanProgressText"]);
                int percent = 0;
                if (snapshot["scanProgress"] != null) percent = Convert.ToInt32(snapshot["scanProgress"]);
                double effectiveThresholdPercent = (double)numThreshold.Value;
                if (snapshot.ContainsKey("effectiveThresholdPercent") && snapshot["effectiveThresholdPercent"] != null)
                    effectiveThresholdPercent = Convert.ToDouble(snapshot["effectiveThresholdPercent"]);
                currentEffectiveThresholdPercent = effectiveThresholdPercent;
                SetProgress(percent);
                lblMessage.Text = message ?? "";
                lblError.Text = lastError ?? "";
                bool thresholdSuspicion = message != null && message.IndexOf("匹配阈值偏低", StringComparison.Ordinal) >= 0;
                string warningText = null;
                if (lastError.Length == 0 && thresholdSuspicion)
                {
                    if (effectiveThresholdPercent > (double)numThreshold.Value + 0.05)
                    {
                        warningText = "提示：已自动将匹配阈值提高到 " + effectiveThresholdPercent.ToString("0.0") + "% 仍未匹配到编辑图。如果 PixCake 已编辑且预览已加载，可先停止，再手动提高匹配阈值后重试。";
                    }
                    else
                    {
                        warningText = "提示：没有匹配到编辑图。如果 PixCake 已编辑且预览已加载，可能是「匹配阈值 %」偏低（当前 "
                            + numThreshold.Value.ToString("0.0") + "%）；请先停止，再适当提高（例如 20～30）后重新扫描。";
                    }
                }
                lblError.ForeColor = Color.Firebrick;

                string logKey = state + "|" + (message ?? "") + "|" + (lastError ?? "") + "|" + (scanning ? "1" : "0") + "|" + (completed ? "1" : "0") + "|" + effectiveThresholdPercent.ToString("F2");
                if (logKey != lastLogSnapshotKey)
                {
                    lastLogSnapshotKey = logKey;
                    AppendLog("快照 state=" + state + " | scanning=" + scanning + " | completed=" + completed + " | progress=" + percent.ToString() + "% | effectiveThreshold=" + effectiveThresholdPercent.ToString("0.0") + "% | message=" + (message ?? "") + " | scanProgressText=" + scanProgressText + " | lastError=" + (lastError ?? ""));
                }

                if (manualScanMode)
                {
                    if (!completed) lblState.Text = "正在并行扫描内存（单次）...";
                }
                else
                {
                    if (state == "ready") lblState.Text = "已获取最新编辑图（持续监控中）";
                    else if (state == "waiting") lblState.Text = "等待 PixCake 编辑版本...";
                    else if (state == "error") lblState.Text = "连接异常，自动重试中...";
                    else lblState.Text = state;
                }

                // This banner row is both the orange threshold hint and the final-state line.
                if (warningText != null)
                {
                    lblState.ForeColor = Color.DarkOrange;
                    lblState.Text = warningText;
                    bannerOverride = true;
                }
                else if (lastError.Length > 0)
                {
                    lblState.ForeColor = Color.Firebrick;
                    lblState.Text = "扫描失败：" + lastError;
                    bannerOverride = true;
                }
                else
                {
                    lblState.ForeColor = SystemColors.ControlText;
                    bannerOverride = false;
                }

                List<ImageArtifact> freshCandidates = FilterCandidatesForCurrentProcesses(session.WaitForCandidates(0));
                if (freshCandidates == null || freshCandidates.Count == 0)
                {
                    if (lastArtifact != null || candidateImages.Count > 0) ClearResultPreview();
                    lblDetails.Text = manualScanMode ? "正在并行扫描内存..." : "尚未提取到可用图片。";
                    if (manualScanMode && completed) FinishManualScan();
                    else UpdateControls();
                    return;
                }
                ApplyCandidateImages(freshCandidates);
                ImageArtifact artifact = lastArtifact;
                if (artifact == null)
                {
                    lblDetails.Text = manualScanMode ? "正在并行扫描内存..." : "尚未提取到可用图片。";
                    if (manualScanMode && completed) FinishManualScan();
                    else UpdateControls();
                    return;
                }
                if (artifact.Sha256 != lastLoggedArtifactSha)
                {
                    lastLoggedArtifactSha = artifact.Sha256;
                    StringBuilder addresses = new StringBuilder();
                    if (artifact.Addresses != null) foreach (string address in artifact.Addresses) addresses.Append(address).Append(' ');
                    AppendLog(string.Format("显示结果：{0}×{1} | SHA-256={2} | 格式={3} | 地址={4}| 原图误差={5:F2}% | PNG字节={6} | 抓取时间={7:o}", artifact.Width, artifact.Height, artifact.Sha256, artifact.Format, addresses.ToString(), artifact.OriginalErrorPercent, artifact.Png == null ? 0 : artifact.Png.Length, artifact.CapturedUtc));
                }
                if (manualScanMode && completed) FinishManualScan();
                else UpdateControls();
            }
            catch (Exception error)
            {
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = "界面刷新异常：" + error.Message;
                AppendLog("界面刷新异常：" + error);
            }
        }

        private void ClearCandidatePanel()
        {
            if (candidatePanel == null) return;
            List<Control> old = new List<Control>();
            foreach (Control control in candidatePanel.Controls) old.Add(control);
            candidatePanel.Controls.Clear();
            foreach (Control control in old) control.Dispose();
            foreach (Image image in candidateThumbnails) image.Dispose();
            candidateThumbnails.Clear();
            candidateButtons.Clear();
        }

        private void ResizeCandidateControls()
        {
            if (candidatePanel == null) return;
            int width = Math.Max(120, candidatePanel.ClientSize.Width - candidatePanel.Padding.Horizontal
                - SystemInformation.VerticalScrollBarWidth - 4);
            foreach (Control control in candidatePanel.Controls)
            {
                if (control is Button)
                {
                    control.Width = width;
                    control.Height = Math.Max(100, Font.Height * 4 + 24);
                }
                else if (control is Label)
                {
                    control.Width = width;
                    control.Height = Math.Max(120, candidatePanel.ClientSize.Height - 20);
                }
            }
        }

        private static Image LoadThumbnail(byte[] png, int maxSide)
        {
            using (MemoryStream stream = new MemoryStream(png))
            using (Image source = Image.FromStream(stream))
            {
                double scale = Math.Min(1.0, (double)maxSide / Math.Max(source.Width, source.Height));
                int width = Math.Max(1, (int)Math.Round(source.Width * scale));
                int height = Math.Max(1, (int)Math.Round(source.Height * scale));
                Bitmap thumbnail = new Bitmap(width, height, PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(thumbnail))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(source, new Rectangle(0, 0, width, height));
                }
                return thumbnail;
            }
        }

        private static string BuildCandidateListKey(List<ImageArtifact> artifacts)
        {
            StringBuilder builder = new StringBuilder();
            if (artifacts != null)
            {
                foreach (ImageArtifact artifact in artifacts)
                {
                    builder.Append(artifact.Sha256).Append('|').Append(artifact.Pid).Append('|')
                        .Append(artifact.Format).Append('|').Append(artifact.OriginalErrorPercent.ToString("F4", CultureInfo.InvariantCulture)).Append('|');
                    if (artifact.Addresses != null && artifact.Addresses.Length > 0) builder.Append(artifact.Addresses[0]);
                    builder.Append(';');
                }
            }
            return builder.ToString();
        }

        private void RebuildCandidatePanel()
        {
            if (candidatePanel == null) return;
            ClearCandidatePanel();
            if (candidateImages.Count == 0)
            {
                Label placeholder = new Label();
                placeholder.Text = "等待或扫描后显示完整候选图。\r\n默认优先匹配 PixCake 当前画面；点击其它候选可切换右侧结果与保存内容。";
                placeholder.TextAlign = ContentAlignment.MiddleCenter;
                placeholder.ForeColor = Color.Gainsboro;
                placeholder.BackColor = Color.Transparent;
                placeholder.Margin = new Padding(0);
                candidatePanel.Controls.Add(placeholder);
                ResizeCandidateControls();
                return;
            }
            int thumbnailSide = 84;
            for (int i = 0; i < candidateImages.Count; i++)
            {
                ImageArtifact artifact = candidateImages[i];
                Button button = new Button();
                button.UseMnemonic = false;
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderSize = 1;
                button.BackColor = Color.FromArgb(38, 42, 48);
                button.ForeColor = Color.WhiteSmoke;
                button.Font = Font;
                button.TextAlign = ContentAlignment.MiddleLeft;
                button.TextImageRelation = TextImageRelation.ImageBeforeText;
                button.ImageAlign = ContentAlignment.MiddleLeft;
                button.Padding = new Padding(4);
                button.Margin = new Padding(0, 0, 0, 4);
                button.UseVisualStyleBackColor = false;
                button.Text = "#" + (i + 1).ToString(CultureInfo.InvariantCulture) + (i == 0 ? "（默认）" : "") + "\n"
                    + artifact.Width.ToString(CultureInfo.InvariantCulture) + "×" + artifact.Height.ToString(CultureInfo.InvariantCulture)
                    + " · 误差 " + artifact.OriginalErrorPercent.ToString("F2", CultureInfo.InvariantCulture) + "%\n"
                    + artifact.Format + " · " + artifact.Sha256.Substring(0, Math.Min(12, artifact.Sha256.Length)) + "…\n"
                    + (artifact.Addresses != null && artifact.Addresses.Length > 0 ? "地址 " + artifact.Addresses[0] : "地址 -");
                try
                {
                    button.Image = LoadThumbnail(artifact.Png, thumbnailSide);
                    candidateThumbnails.Add(button.Image);
                }
                catch { }
                int index = i;
                button.Click += delegate(object sender, EventArgs args) { SelectCandidate(index, true); };
                candidateButtons.Add(button);
                candidatePanel.Controls.Add(button);
            }
            ResizeCandidateControls();
            UpdateCandidateSelectionVisuals();
        }

        private void UpdateCandidateSelectionVisuals()
        {
            for (int i = 0; i < candidateButtons.Count; i++)
            {
                Button button = candidateButtons[i];
                bool selected = i == selectedCandidateIndex;
                button.BackColor = selected ? Color.FromArgb(24, 92, 63) : Color.FromArgb(38, 42, 48);
                button.ForeColor = selected ? Color.White : Color.WhiteSmoke;
                button.FlatAppearance.BorderColor = selected ? Color.FromArgb(94, 184, 131) : Color.FromArgb(72, 76, 84);
            }
        }

        private void UpdateCandidateDetails()
        {
            if (lastArtifact == null || selectedCandidateIndex < 0 || selectedCandidateIndex >= candidateImages.Count) return;
            lblDetails.Text = string.Format(CultureInfo.InvariantCulture,
                "候选 {0}/{1} | PID {2} | 预览 {3}×{4} | 原图误差：{5:F2}% | SHA-256：{6}...",
                selectedCandidateIndex + 1, candidateImages.Count, lastArtifact.Pid, lastArtifact.Width, lastArtifact.Height,
                lastArtifact.OriginalErrorPercent, lastArtifact.Sha256.Substring(0, Math.Min(16, lastArtifact.Sha256.Length)));
            if (currentEffectiveThresholdPercent > (double)numThreshold.Value + 0.05)
                lblDetails.Text += " | 自动阈值：" + currentEffectiveThresholdPercent.ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        private void SelectCandidate(int index, bool userAction)
        {
            if (index < 0 || index >= candidateImages.Count) return;
            selectedCandidateIndex = index;
            ImageArtifact artifact = candidateImages[index];
            lastArtifact = artifact;
            if (artifact.Sha256 != lastShownSha || resultPreviewBox.Image == null)
            {
                using (MemoryStream stream = new MemoryStream(artifact.Png))
                using (Image decoded = Image.FromStream(stream))
                {
                    Image next = new Bitmap(decoded);
                    Image old = resultPreviewBox.Image;
                    resultPreviewBox.Image = next;
                    if (old != null) old.Dispose();
                }
                lastShownSha = artifact.Sha256;
                resultPreviewBox.Invalidate();
            }
            UpdateCandidateSelectionVisuals();
            UpdateCandidateDetails();
            if (userAction)
            {
                AppendLog(string.Format(CultureInfo.InvariantCulture,
                    "选择候选 #{0}/{1}：PID={2} | SHA-256={3} | 格式={4} | 地址={5}| 原图误差={6:F2}%",
                    selectedCandidateIndex + 1, candidateImages.Count, artifact.Pid, artifact.Sha256, artifact.Format,
                    artifact.Addresses != null && artifact.Addresses.Length > 0 ? artifact.Addresses[0] : "", artifact.OriginalErrorPercent));
                lastLoggedArtifactSha = artifact.Sha256;
            }
            UpdateControls();
        }

        private void ApplyCandidateImages(List<ImageArtifact> artifacts)
        {
            string previousSha = selectedCandidateIndex >= 0 && selectedCandidateIndex < candidateImages.Count
                ? candidateImages[selectedCandidateIndex].Sha256 : "";
            string nextKey = BuildCandidateListKey(artifacts);
            bool changed = nextKey != candidateListKey;
            candidateListKey = nextKey;
            candidateImages.Clear();
            if (artifacts != null) candidateImages.AddRange(artifacts);
            if (changed) RebuildCandidatePanel();
            if (candidateImages.Count == 0) { selectedCandidateIndex = -1; return; }
            int index = 0;
            if (previousSha.Length > 0)
            {
                for (int i = 0; i < candidateImages.Count; i++)
                    if (candidateImages[i].Sha256 == previousSha) { index = i; break; }
            }
            SelectCandidate(index, false);
        }

        private List<ImageArtifact> FilterCandidatesForCurrentProcesses(List<ImageArtifact> artifacts)
        {
            if (artifacts == null || artifacts.Count == 0 || lastKnownPixcakePids.Length == 0) return artifacts;
            List<ImageArtifact> filtered = new List<ImageArtifact>();
            foreach (ImageArtifact artifact in artifacts)
                if (artifact.Pid <= 0 || Array.IndexOf(lastKnownPixcakePids, artifact.Pid) >= 0) filtered.Add(artifact);
            return filtered;
        }

        private void FinishManualScan()
        {
            bool hasResult = lastArtifact != null;
            string finishedId = session.Id;
            session = null;
            manualScanMode = false;
            try { manager.Delete(finishedId); } catch { }
            if (!bannerOverride)
            {
                lblState.ForeColor = SystemColors.ControlText;
                lblState.Text = hasResult ? "内存扫描完成（单次）" : "本次内存扫描未找到结果";
            }
            if (!hasResult) lblDetails.Text = "本次扫描未提取到可用图片。";
            AppendLog(hasResult ? "单次内存扫描完成，显示结果。" : "单次内存扫描完成，未找到可用结果。");
            UpdateControls();
        }

        private void ExportLogClick(object sender, EventArgs e)
        {
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "导出排查日志";
                dialog.Filter = "日志文件|*.txt|所有文件|*.*";
                dialog.FileName = "PixCake_日志_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt";
                dialog.OverwritePrompt = true;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    AppendLog("导出日志：" + dialog.FileName);
                    File.WriteAllText(dialog.FileName, BuildLogReport(), new UTF8Encoding(true));
                    lblMessage.Text = "日志已导出：" + dialog.FileName;
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, "导出日志失败：" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void AppendLog(string text)
        {
            if (logLines.Count >= 6000) logLines.RemoveRange(0, 2000);
            logLines.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + text);
        }

        private static string FormatLogValue(object value)
        {
            if (value == null) return "(null)";
            if (value is string) return (string)value;
            IDictionary<string, object> map = value as IDictionary<string, object>;
            if (map != null)
            {
                StringBuilder mapText = new StringBuilder("{");
                bool first = true;
                foreach (KeyValuePair<string, object> pair in map)
                {
                    if (!first) mapText.Append("; ");
                    first = false;
                    mapText.Append(pair.Key).Append("=").Append(FormatLogValue(pair.Value));
                }
                mapText.Append("}");
                return mapText.ToString();
            }
            System.Collections.IEnumerable sequence = value as System.Collections.IEnumerable;
            if (sequence != null)
            {
                StringBuilder listText = new StringBuilder();
                foreach (object item in sequence)
                {
                    if (listText.Length > 0) listText.Append(", ");
                    listText.Append(FormatLogValue(item));
                }
                return listText.ToString();
            }
            return Convert.ToString(value);
        }

        private string BuildLogReport()
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("PixCakeMemExport 排查日志");
            report.AppendLine("导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"));
            report.AppendLine("应用版本：" + Application.ProductVersion);
            report.AppendLine("系统：" + Environment.OSVersion + " | x64进程=" + Environment.Is64BitProcess);
            report.AppendLine("CLR：" + Environment.Version);
            try { report.AppendLine("PixCake PID：" + MemorySession.ResolvePixcakePid(0)); }
            catch (Exception error) { report.AppendLine("PixCake PID 获取失败：" + error.Message); }
            report.AppendLine("原图：" + txtOriginal.Text);
            report.AppendLine("候选图数量：" + candidateImages.Count);
            report.AppendLine("当前选中候选：" + (selectedCandidateIndex >= 0 ? (selectedCandidateIndex + 1).ToString() : "无")
                + " | " + (lastArtifact == null ? "" : lastArtifact.Sha256));
            report.AppendLine("匹配阈值 %：" + numThreshold.Value.ToString("0.0"));
            report.AppendLine("扫描间隔 ms：" + numInterval.Value.ToString("0"));
            report.AppendLine("当前状态：" + lblState.Text);
            report.AppendLine("当前详情：" + lblDetails.Text);
            report.AppendLine("当前提示：" + lblMessage.Text);
            report.AppendLine("当前错误：" + lblError.Text);
            if (session != null)
            {
                try
                {
                    report.AppendLine("当前会话快照：");
                    Dictionary<string, object> snapshot = session.Snapshot();
                    foreach (KeyValuePair<string, object> pair in snapshot)
                        report.AppendLine("  " + pair.Key + " = " + FormatLogValue(pair.Value));
                }
                catch (Exception error) { report.AppendLine("读取会话快照失败：" + error.Message); }
            }
            report.AppendLine("最近日志（" + logLines.Count.ToString() + " 条）：");
            foreach (string line in logLines) report.AppendLine(line);
            return report.ToString();
        }

        private void SaveClick(object sender, EventArgs e)
        {
            if (lastArtifact == null || resultPreviewBox.Image == null) return;
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "保存所选的编辑图";
                dialog.Filter = "PNG 图片|*.png";
                dialog.FileName = "PixCake_编辑图_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
                dialog.OverwritePrompt = true;
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    File.WriteAllBytes(dialog.FileName, lastArtifact.Png);
                    lblMessage.Text = "已保存：" + dialog.FileName;
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, "保存失败：" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void SetOriginalPreview(Image image)
        {
            Image old = originalPreviewBox.Image;
            originalPreviewBox.Image = image;
            if (old != null) old.Dispose();
            originalPreviewBox.Invalidate();
        }

        private void ClearOriginalPreview()
        {
            Image old = originalPreviewBox.Image;
            originalPreviewBox.Image = null;
            if (old != null) old.Dispose();
            originalPreviewBox.Invalidate();
        }

        private void ClearResultPreview()
        {
            Image old = resultPreviewBox.Image;
            resultPreviewBox.Image = null;
            if (old != null) old.Dispose();
            lastArtifact = null;
            lastShownSha = "";
            candidateImages.Clear();
            selectedCandidateIndex = -1;
            candidateListKey = "";
            lastLoggedArtifactSha = "";
            RebuildCandidatePanel();
            resultPreviewBox.Invalidate();
            UpdateControls();
        }

        private void SetProgress(int percent, string label)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            progressBar.Value = percent;
            lblProgressPercent.Text = label ?? (percent.ToString() + "%");
        }

        private void SetProgress(int percent)
        {
            SetProgress(percent, null);
        }

        private void UpdateControls()
        {
            bool active = session != null;
            bool hasOriginal = txtOriginal.Text.Trim().Length > 0;
            bool busy = hookBusy;
            btnStart.Enabled = !active && hasOriginal && !busy;
            btnStop.Enabled = active;
            btnScan.Enabled = !active && hasOriginal && !busy;
            btnInjectHook.Enabled = !busy && !hookBusy;
            btnUnloadHook.Enabled = !busy && !hookBusy;
            btnLog.Enabled = true;
            btnBrowse.Enabled = !active && !busy;
            numThreshold.Enabled = !active && !busy;
            numInterval.Enabled = !active && !busy;
            btnSave.Enabled = lastArtifact != null && resultPreviewBox.Image != null;
        }

        private void PreviewPaint(object sender, PaintEventArgs e)
        {
            PictureBox box = sender as PictureBox;
            if (box == null || box.Image != null) return;
            string text = box == originalPreviewBox
                ? "选择或拖入原图后，这里显示原图预览\n\n加载后可点击“内存扫描”或“开始监控”"
                : "等待内存中的最新编辑图...\n\n请先按正确顺序打开 PixCake 并注入 HOOK，再开始内存扫描/监控。";
            TextRenderer.DrawText(e.Graphics, text, box.Font, box.ClientRectangle,
                Color.Gainsboro, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        }

        private bool TryRestoreHooksBeforeExit(out string error)
        {
            error = null;
            try
            {
                List<HookProcessStatus> hooked = new List<HookProcessStatus>();
                foreach (HookProcessStatus status in RuntimeWatermarkHook.GetPixCakeStatuses())
                    if (status.AnyHooked) hooked.Add(status);
                if (hooked.Count == 0) return true;
                string firstFailure = null;
                foreach (HookProcessStatus status in hooked)
                {
                    string message;
                    try
                    {
                        if (!RuntimeWatermarkHook.TryRestore(status.Pid, out message) && firstFailure == null)
                            firstFailure = "PID " + status.Pid + "：" + message;
                    }
                    catch (Exception restoreError)
                    {
                        if (firstFailure == null) firstFailure = "PID " + status.Pid + "：" + restoreError.Message;
                    }
                }
                List<HookProcessStatus> remaining = new List<HookProcessStatus>();
                foreach (HookProcessStatus status in RuntimeWatermarkHook.GetPixCakeStatuses())
                    if (status.AnyHooked) remaining.Add(status);
                if (remaining.Count == 0) return true;
                StringBuilder pids = new StringBuilder();
                foreach (HookProcessStatus status in remaining)
                {
                    if (pids.Length > 0) pids.Append(", ");
                    pids.Append(status.Pid);
                }
                error = "仍有 " + remaining.Count + " 个 PixCake 进程处于注入状态（PID " + pids.ToString() + "）。"
                    + (firstFailure == null ? "" : firstFailure);
                return false;
            }
            catch (Exception errorOnQuery)
            {
                error = errorOnQuery.Message;
                return false;
            }
        }

        private void MainFormClosing(object sender, FormClosingEventArgs e)
        {
            if (hookBusy)
            {
                e.Cancel = true;
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = "HOOK 操作仍在进行，暂不退出。请稍候再关闭。";
                return;
            }
            string restoreError;
            if (!TryRestoreHooksBeforeExit(out restoreError))
            {
                e.Cancel = true;
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = "自动卸载 HOOK 失败，程序未退出：" + restoreError;
                lblMessage.Text = "请先点击“卸载HOOK”，确认 HOOK 状态为未注入后再关闭。";
                AppendLog("关闭前自动卸载 HOOK 失败：" + restoreError);
                UpdateControls();
                return;
            }
            pollTimer.Stop();
            if (session != null)
            {
                try { manager.Delete(session.Id); } catch { }
                session = null;
            }
            try { manager.StopAll(); } catch { }
            if (originalPreviewBox.Image != null)
            {
                originalPreviewBox.Image.Dispose();
                originalPreviewBox.Image = null;
            }
            if (resultPreviewBox.Image != null)
            {
                resultPreviewBox.Image.Dispose();
                resultPreviewBox.Image = null;
            }
            lastArtifact = null;
        }
    }
}
