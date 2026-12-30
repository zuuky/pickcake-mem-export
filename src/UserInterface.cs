using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;

[assembly: AssemblyTitle("PixCakeMemExport")]
[assembly: AssemblyDescription("PixCake memory image extraction UI")]
[assembly: AssemblyProduct("PixCakeMemExport")]
[assembly: AssemblyVersion("3.2.7.0")]
[assembly: AssemblyFileVersion("3.2.7.0")]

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
            try
            {
                Application.Run(new MainForm());
            }
            catch (Exception error)
            {
                MessageBox.Show("程序异常：" + error.Message, "PixCakeMemExport", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
        private volatile bool standaloneBusy;
        private bool hookBusy;
        private DateTime lastHookRefreshUtc = DateTime.MinValue;
        private string lastHookLogText = "";

        private TextBox txtOriginal;
        private NumericUpDown numThreshold;
        private NumericUpDown numInterval;
        private Button btnBrowse;
        private Button btnStart;
        private Button btnStop;
        private Button btnScan;
        private Button btnInjectHook;
        private Button btnUnloadHook;
        private Button btnDewatermark;
        private Button btnSave;
        private Button btnLog;
        private PictureBox originalPreviewBox;
        private PictureBox resultPreviewBox;
        private ProgressBar progressBar;
        private Label lblProgressPercent;
        private Label lblState;
        private Label lblDetails;
        private Label lblMessage;
        private Label lblError;
        private Label lblHookState;

        public MainForm()
        {
            Text = "PixCake 无水印图片提取 v" + Application.ProductVersion;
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
            btnDewatermark = MakeButton("备用去水印");
            btnDewatermark.Click += new EventHandler(DewatermarkClick);
            btnSave = MakeButton("保存 PNG...");
            btnSave.Click += new EventHandler(SaveClick);
            btnLog = MakeButton("导出日志");
            btnLog.Click += new EventHandler(ExportLogClick);
            actions.Controls.Add(btnStart);
            actions.Controls.Add(btnStop);
            actions.Controls.Add(btnScan);
            actions.Controls.Add(btnInjectHook);
            actions.Controls.Add(btnUnloadHook);
            actions.Controls.Add(btnDewatermark);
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

            // ---- Side-by-side previews ----
            TableLayoutPanel previews = new TableLayoutPanel();
            previews.Dock = DockStyle.Fill;
            previews.ColumnCount = 2;
            previews.RowCount = 2;
            previews.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            previews.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            previews.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            previews.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            Label originalCaption = new Label();
            originalCaption.Text = "原图预览（左侧）";
            originalCaption.AutoSize = true;
            originalCaption.Font = new Font(Font, FontStyle.Bold);
            originalCaption.ForeColor = Color.FromArgb(38, 58, 84);
            originalCaption.Margin = new Padding(3, 4, 0, 5);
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
            resultPreviewBox = new PictureBox();
            resultPreviewBox.Dock = DockStyle.Fill;
            resultPreviewBox.SizeMode = PictureBoxSizeMode.Zoom;
            resultPreviewBox.BackColor = Color.FromArgb(26, 28, 32);
            resultPreviewBox.BorderStyle = BorderStyle.FixedSingle;
            resultPreviewBox.Margin = new Padding(5, 0, 0, 0);
            resultPreviewBox.Paint += new PaintEventHandler(PreviewPaint);
            previews.Controls.Add(originalCaption, 0, 0);
            previews.Controls.Add(resultCaption, 1, 0);
            previews.Controls.Add(originalPreviewBox, 0, 1);
            previews.Controls.Add(resultPreviewBox, 1, 1);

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

        private void DewatermarkClick(object sender, EventArgs e)
        {
            string path = txtOriginal.Text.Trim();
            if (path.Length == 0)
            {
                MessageBox.Show(this, "请先选择或拖入原图。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (standaloneBusy) return;
            if (session != null)
            {
                MessageBox.Show(this, "请先停止内存扫描或监控，再进行原图去水印。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!File.Exists(path))
            {
                MessageBox.Show(this, "找不到原图文件：" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            standaloneBusy = true;
            manualScanMode = false;
            ClearResultPreview();
            lblState.ForeColor = SystemColors.ControlText;
            lblState.Text = "正在对原图去水印...";
            bannerOverride = false;
            lblDetails.Text = "原图：" + path;
            lblMessage.Text = "正在按内存扫描相同的水印样式与 tint 检测并去除水印...";
            lblError.Text = "";
            SetProgress(0, "0%");
            AppendLog("开始原图去水印：" + path);
            UpdateControls();
            System.Threading.ThreadPool.QueueUserWorkItem(delegate { DewatermarkWorker(path); });
        }

        private void DewatermarkWorker(string path)
        {
            try
            {
                int width, height;
                byte[] rgb = PixelMath.LoadRgb24Oriented(path, out width, out height);
                bool removed;
                string info;
                byte[] result = UniversalWatermarkFallback.TryRemoveBlind(rgb, width, height, out removed, out info);
                if (result == null || result.Length != width * height * 3)
                    throw new InvalidOperationException(string.IsNullOrEmpty(info) ? "去水印未返回结果。" : info);
                ImageArtifact artifact = new ImageArtifact();
                artifact.Png = PixelMath.EncodePng(result, width, height);
                artifact.Width = width; artifact.Height = height;
                artifact.Sha256 = PixelMath.Sha256Hex(result);
                artifact.Format = removed ? "blind" : "original";
                artifact.Addresses = new string[0];
                artifact.OriginalErrorPercent = 0.0;
                artifact.WatermarkRemoved = removed;
                artifact.WatermarkSource = removed ? "blind" : "none";
                artifact.CapturedUtc = DateTime.UtcNow;
                try { BeginInvoke(new Action(delegate { ShowStandaloneResult(artifact, removed, info); })); } catch { }
            }
            catch (Exception error)
            {
                try { BeginInvoke(new Action(delegate { FinishStandaloneError(error.Message); })); } catch { }
            }
        }

        private void ShowStandaloneResult(ImageArtifact artifact, bool removed, string info)
        {
            if (IsDisposed || Disposing) return;
            try
            {
                using (MemoryStream stream = new MemoryStream(artifact.Png))
                using (Image decoded = Image.FromStream(stream))
                {
                    Image next = new Bitmap(decoded);
                    Image old = resultPreviewBox.Image;
                    resultPreviewBox.Image = next;
                    if (old != null) old.Dispose();
                }
                lastArtifact = artifact;
                lastShownSha = artifact.Sha256;
                lastLoggedArtifactSha = artifact.Sha256;
                lastLogSnapshotKey = "";
                string shortSha = artifact.Sha256.Substring(0, Math.Min(16, artifact.Sha256.Length));
                if (removed)
                {
                    lblState.Text = "原图去水印完成";
                    lblState.ForeColor = SystemColors.ControlText;
                    lblMessage.Text = info;
                    lblDetails.Text = string.Format("原图去水印 {0}×{1} | 水印：已去除 | 方式：与内存扫描相同样式/tint | SHA-256：{2}...",
                        artifact.Width, artifact.Height, shortSha);
                }
                else
                {
                    lblState.Text = "未检测到可去除的水印（结果图显示原图）";
                    lblState.ForeColor = Color.DarkOrange;
                    lblMessage.Text = info;
                    lblDetails.Text = string.Format("原图 {0}×{1} | 未检测到受支持的水印 | SHA-256：{2}...",
                        artifact.Width, artifact.Height, shortSha);
                }
                bannerOverride = false;
                lblError.Text = "";
                SetProgress(100, "100%");
                AppendLog(string.Format("原图去水印{0}：{1}×{2} | SHA-256={3} | {4}", removed ? "完成" : "未检测到水印",
                    artifact.Width, artifact.Height, artifact.Sha256, info));
            }
            catch (Exception error)
            {
                FinishStandaloneError("展示结果失败：" + error.Message);
                return;
            }
            finally
            {
                standaloneBusy = false;
                UpdateControls();
            }
        }

        private void FinishStandaloneError(string message)
        {
            if (IsDisposed || Disposing) return;
            standaloneBusy = false;
            bannerOverride = false;
            lblState.Text = "原图去水印失败";
            lblState.ForeColor = Color.Firebrick;
            lblMessage.Text = "";
            lblError.ForeColor = Color.Firebrick;
            lblError.Text = message;
            AppendLog("原图去水印失败：" + message);
            UpdateControls();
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
                string text;
                Color color;
                if (statuses.Count == 0)
                {
                    text = "HOOK 状态：未注入（PixCake 未运行）";
                    color = Color.DimGray;
                }
                else
                {
                    int supported = 0, hooked = 0, unsupported = 0;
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
                        if (status.Hooked) hooked++;
                        if (!string.IsNullOrEmpty(status.Error) && firstError == null) firstError = status.Error;
                        if (!string.IsNullOrEmpty(status.Version) && versions.IndexOf(status.Version, StringComparison.Ordinal) < 0)
                            versions += (versions.Length == 0 ? "" : "、") + status.Version;
                    }
                    if (supported == 0)
                    {
                        text = "HOOK 状态：不支持当前 PixCake" + (firstError == null ? "" : "｜" + firstError);
                        color = Color.Firebrick;
                    }
                    else if (hooked == supported)
                    {
                        text = "HOOK 状态：已注入（PID " + firstPid + (supported > 1 ? " 等 " + supported + " 个进程" : "")
                            + (versions.Length == 0 ? "" : " · PixCake " + versions) + "）";
                        if (unsupported > 0) text += "｜另有 " + unsupported + " 个进程不支持";
                        color = Color.ForestGreen;
                    }
                    else if (hooked == 0)
                    {
                        text = "HOOK 状态：未注入（PixCake " + versions + "，原始入口）";
                        if (unsupported > 0) text += "｜另有 " + unsupported + " 个进程不支持";
                        color = Color.DarkOrange;
                    }
                    else
                    {
                        text = "HOOK 状态：部分注入（" + hooked + "/" + supported + " 个进程）";
                        color = Color.DarkOrange;
                    }
                    if (text.Length > 190) text = text.Substring(0, 190) + "…";
                }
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
                    return;
                }
                List<HookProcessStatus> targets = new List<HookProcessStatus>();
                string unsupportedError = null;
                foreach (HookProcessStatus status in statuses)
                {
                    if (status.State == "unsupported")
                    {
                        if (unsupportedError == null) unsupportedError = status.Error;
                        continue;
                    }
                    targets.Add(status);
                }
                if (targets.Count == 0)
                {
                    lblMessage.Text = "无法" + (inject ? "注入" : "卸载") + " HOOK：当前 PixCake 未通过特征检查。" + (unsupportedError ?? "");
                    lblError.ForeColor = Color.Firebrick;
                    lblError.Text = unsupportedError ?? "当前 PixCake 版本不支持。";
                    AppendLog(lblMessage.Text);
                    lastHookRefreshUtc = DateTime.MinValue;
                    RefreshHookStatus();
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
                        + (inject ? "。现在可以点击“内存扫描”或“开始监控”。" : "已恢复原始入口。");
                    AppendLog(lblMessage.Text);
                    if (session == null)
                    {
                        lblState.Text = inject ? "HOOK 已注入" : "HOOK 已卸载（原始入口）";
                        lblState.ForeColor = inject ? Color.ForestGreen : SystemColors.ControlText;
                        bannerOverride = false;
                    }
                }
                else
                {
                    lblMessage.Text = (inject ? "注入 HOOK 失败：" : "卸载 HOOK 失败：") + failed + "/" + targets.Count + " 个进程。";
                    lblError.ForeColor = Color.Firebrick;
                    lblError.Text = firstFailure ?? "未知错误";
                    AppendLog(lblMessage.Text + " " + (firstFailure ?? ""));
                }
            }
            catch (Exception error)
            {
                lblError.ForeColor = Color.Firebrick;
                lblError.Text = error.Message;
                AppendLog("HOOK 操作异常：" + error.Message);
            }
            finally
            {
                hookBusy = false;
                Cursor = previous;
                UpdateControls();
            }
        }


        private void PollTimerTick(object sender, EventArgs e)
        {
            RefreshHookStatus();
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
                    if (state == "ready") lblState.Text = "已获取无水印编辑图（持续监控中）";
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

                ImageArtifact artifact = session.WaitForImage(0);
                if (artifact == null)
                {
                    if (lastArtifact != null) ClearResultPreview();
                    lblDetails.Text = manualScanMode ? "正在并行扫描内存..." : "尚未提取到可用图片。";
                    if (manualScanMode && completed) FinishManualScan();
                    else UpdateControls();
                    return;
                }
                if (!ReferenceEquals(artifact, lastArtifact) || artifact.Sha256 != lastShownSha)
                {
                    using (MemoryStream stream = new MemoryStream(artifact.Png))
                    using (Image decoded = Image.FromStream(stream))
                    {
                        Image next = new Bitmap(decoded);
                        Image old = resultPreviewBox.Image;
                        resultPreviewBox.Image = next;
                        if (old != null) old.Dispose();
                    }
                    lastArtifact = artifact; lastShownSha = artifact.Sha256;
                    resultPreviewBox.Invalidate();
                }
                string watermarkState = artifact.WatermarkSource == "hook"
                    ? "无（Hook 已生效）"
                    : (artifact.WatermarkRemoved ? "已去除" : (artifact.WatermarkSource == "none" ? "无" : "未确认"));
                lblDetails.Text = string.Format("预览 {0}×{1} | 水印：{2} | 方式：{3} | 原图误差：{4:F2}% | SHA-256：{5}...",
                    artifact.Width, artifact.Height, watermarkState, SourceText(artifact.WatermarkSource),
                    artifact.OriginalErrorPercent, artifact.Sha256.Substring(0, Math.Min(16, artifact.Sha256.Length)));
                if (effectiveThresholdPercent > (double)numThreshold.Value + 0.05)
                    lblDetails.Text += " | 自动阈值：" + effectiveThresholdPercent.ToString("0.0") + "%";
                if (artifact.Sha256 != lastLoggedArtifactSha)
                {
                    lastLoggedArtifactSha = artifact.Sha256;
                    StringBuilder addresses = new StringBuilder();
                    if (artifact.Addresses != null) foreach (string address in artifact.Addresses) addresses.Append(address).Append(' ');
                    AppendLog(string.Format("显示结果：{0}×{1} | SHA-256={2} | 格式={3} | 地址={4}| 原图误差={5:F2}% | 水印已去除={6} | 方式={7} | PNG字节={8} | 抓取时间={9:o}", artifact.Width, artifact.Height, artifact.Sha256, artifact.Format, addresses.ToString(), artifact.OriginalErrorPercent, artifact.WatermarkRemoved, artifact.WatermarkSource, artifact.Png == null ? 0 : artifact.Png.Length, artifact.CapturedUtc));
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

        private static string SourceText(string source)
        {
            if (source == "live") return "内存 A/D 实时反算";
            if (source == "cache") return "已缓存 D 参照";
            if (source == "template") return "任意尺寸通用模板";
            if (source == "blind") return "原图盲去水印";
            if (source == "hook") return "PixCake 原生预览 Hook";
            return "内存本身干净";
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
                dialog.Title = "保存无水印图片";
                dialog.Filter = "PNG 图片|*.png";
                dialog.FileName = "PixCake_无水印_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png";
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
            bool busy = standaloneBusy;
            btnStart.Enabled = !active && hasOriginal && !busy;
            btnStop.Enabled = active;
            btnScan.Enabled = !active && hasOriginal && !busy;
            btnDewatermark.Enabled = !active && hasOriginal && !busy;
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
                ? "选择或拖入原图后，这里显示原图预览\n\n加载后可点击“内存扫描”“备用去水印”或“开始监控”"
                : "等待内存中的最新编辑图，或备用去水印结果...\n\nHook 不可用时可用“备用去水印”处理原图";
            TextRenderer.DrawText(e.Graphics, text, box.Font, box.ClientRectangle,
                Color.Gainsboro, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
        }

        private void MainFormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing && !hookBusy)
            {
                List<HookProcessStatus> hooked = new List<HookProcessStatus>();
                try
                {
                    foreach (HookProcessStatus status in RuntimeWatermarkHook.GetPixCakeStatuses())
                        if (status.Hooked) hooked.Add(status);
                }
                catch { }
                if (hooked.Count > 0)
                {
                    DialogResult choice = MessageBox.Show(this,
                        "检测到 PixCake 仍处于 HOOK 注入状态。\n\n" +
                        "选择“是”：卸载 HOOK 并恢复原始入口后退出；\n" +
                        "选择“否”：保留 HOOK 直接退出；\n" +
                        "选择“取消”：返回程序。\n\n" +
                        "PixCake 带完整性自检，建议先卸载 HOOK。",
                        "卸载 HOOK？", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (choice == DialogResult.Cancel) { e.Cancel = true; return; }
                    if (choice == DialogResult.Yes)
                    {
                        foreach (HookProcessStatus status in hooked)
                        {
                            string message;
                            try { RuntimeWatermarkHook.TryRestore(status.Pid, out message); } catch { }
                        }
                    }
                }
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
