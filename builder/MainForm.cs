using System;
using System.Drawing;
using System.Windows.Forms;

namespace PixCakeMemExport
{
    public partial class MainForm : Form
    {
        private ComboBox cboProcess;
        private Button btnRefreshProcess;
        private Button btnConnectSelected;
        private Label lblProcessStatus;

        private Label lblMeta;
        private TextBox txtOriginalThreshold;
        private Button btnPickOriginal;
        private Button btnClearOriginal;
        private Label lblOriginal;
        private Button btnScan;
        private Button btnCancel;
        private ProgressBar progress;
        private Label lblAutoResult;
        private ListView lvCandidates;
        private SplitContainer splitMain;

        private TextBox txtOutDir;
        private TextBox txtFileName;
        private Button btnBrowseOut;
        private Button btnExport;
        private Button btnOpenOut;
        private CheckBox chkBoxWatermarks;
        private Label lblActive;

        private PictureBox picture;
        private PictureBox picOriginal;
        private Label lblPreviewTitle;
        private Label lblPreviewInfo;
        private TextBox txtLog;

        private readonly Color ink = Color.FromArgb(27, 39, 57);
        private readonly Color muted = Color.FromArgb(92, 108, 126);
        private readonly Color accent = Color.FromArgb(43, 104, 230);
        private readonly Color good = Color.FromArgb(18, 134, 91);
        private readonly Font uiFont = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

        public MainForm()
        {
            Text = "PixCake 内存图片导出器";
            ClientSize = new Size(1300, 930);
            MinimumSize = new Size(1220, 860);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(242, 245, 249);
            Font = uiFont;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            InitializeUi();
            FormClosing += delegate { OnClosingCleanup(); };
            Shown += delegate { OnFormShown(); };
        }

        private void InitializeUi()
        {
            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = 62;
            header.BackColor = Color.FromArgb(21, 39, 66);
            Controls.Add(header);
            Label title = new Label();
            title.Text = "PixCake 内存图片导出器";
            title.AutoSize = true;
            title.Location = new Point(22, 10);
            title.Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold, GraphicsUnit.Point);
            title.ForeColor = Color.White;
            header.Controls.Add(title);
            Label ver = new Label();
            ver.Text = "v2.14.6";
            ver.AutoSize = true;
            ver.Location = new Point(1215, 15);
            ver.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            ver.Font = new Font("Segoe UI", 10F, FontStyle.Bold, GraphicsUnit.Point);
            ver.ForeColor = Color.FromArgb(142, 174, 214);
            header.Controls.Add(ver);

            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.Padding = new Padding(10);
            Controls.Add(body);
            body.BringToFront();

            SplitContainer split = new SplitContainer();
            splitMain = split;
            split.Size = new Size(1240, 800);
            split.Dock = DockStyle.Fill;
            split.IsSplitterFixed = true;
            split.FixedPanel = FixedPanel.Panel1;
            split.SplitterWidth = 6;
            split.Panel1MinSize = 695;
            split.Panel2MinSize = 470;
            split.SplitterDistance = 700;
            split.BackColor = Color.FromArgb(242, 245, 249);
            body.Controls.Add(split);

            Panel left = split.Panel1;
            left.AutoScroll = true;
            left.BackColor = Color.FromArgb(242, 245, 249);
            left.Padding = new Padding(2, 0, 2, 4);
            Panel right = split.Panel2;
            right.BackColor = Color.FromArgb(242, 245, 249);
            right.Padding = new Padding(6, 0, 2, 2);

            // Group 1: process (manual PID row removed)
            GroupBox g1 = MakeGroup("① 连接 PixCake", 0, 2, 688, 76);
            left.Controls.Add(g1);
            g1.Controls.Add(MakeLabel("进程", 12, 29, 42));
            cboProcess = new ComboBox();
            cboProcess.DropDownStyle = ComboBoxStyle.DropDownList;
            cboProcess.Location = new Point(54, 25);
            cboProcess.Size = new Size(334, 28);
            g1.Controls.Add(cboProcess);
            btnRefreshProcess = MakeButton("刷新", 396, 24, 74, 28);
            g1.Controls.Add(btnRefreshProcess);
            btnConnectSelected = MakeButton("连接所选", 478, 24, 86, 28);
            g1.Controls.Add(btnConnectSelected);
            btnConnectSelected.Click += delegate { ConnectSelectedProcess(); };
            btnRefreshProcess.Click += delegate { RefreshProcesses(false); };
            lblProcessStatus = new Label();
            lblProcessStatus.Text = "尚未连接";
            lblProcessStatus.AutoSize = false;
            lblProcessStatus.Location = new Point(12, 53);
            lblProcessStatus.Size = new Size(660, 18);
            lblProcessStatus.ForeColor = muted;
            lblProcessStatus.TextAlign = ContentAlignment.MiddleLeft;
            lblProcessStatus.AutoEllipsis = true;
            g1.Controls.Add(lblProcessStatus);

            // Original preview (left)
            GroupBox gOrig = MakeGroup("③ 原图预览（必选）", 0, 404, 688, 262);
            left.Controls.Add(gOrig);
            btnPickOriginal = MakeButton("上传原图...", 12, 24, 100, 28);
            gOrig.Controls.Add(btnPickOriginal);
            btnPickOriginal.Click += delegate { PickOriginalImage(); };
            btnClearOriginal = MakeButton("清除", 118, 24, 52, 28);
            btnClearOriginal.Enabled = false;
            gOrig.Controls.Add(btnClearOriginal);
            btnClearOriginal.Click += delegate { ClearOriginalImage(); };
            lblOriginal = new Label();
            lblOriginal.Text = "请上传原图";
            lblOriginal.AutoSize = false;
            lblOriginal.Location = new Point(180, 24);
            lblOriginal.Size = new Size(496, 24);
            lblOriginal.ForeColor = muted;
            lblOriginal.AutoEllipsis = true;
            lblOriginal.TextAlign = ContentAlignment.MiddleLeft;
            gOrig.Controls.Add(lblOriginal);
            picOriginal = new PictureBox();
            picOriginal.Location = new Point(12, 56);
            picOriginal.Size = new Size(664, 190);
            picOriginal.BackColor = Color.FromArgb(25, 29, 36);
            picOriginal.SizeMode = PictureBoxSizeMode.Zoom;
            picOriginal.BorderStyle = BorderStyle.FixedSingle;
            gOrig.Controls.Add(picOriginal);

            // Group 2: memory candidates
            GroupBox g2 = MakeGroup("② 内存缓存", 0, 84, 688, 314);
            left.Controls.Add(g2);
            lblMeta = new Label();
            lblMeta.Text = "扫描：尚未读取";
            lblMeta.Location = new Point(12, 24);
            lblMeta.Size = new Size(664, 22);
            lblMeta.ForeColor = muted;
            lblMeta.AutoEllipsis = true;
            g2.Controls.Add(lblMeta);
            g2.Controls.Add(MakeLabel("阈值(%)", 12, 93, 58));
            txtOriginalThreshold = MakeText(70, 91, 52);
            txtOriginalThreshold.Text = "15";
            txtOriginalThreshold.TextAlign = HorizontalAlignment.Center;
            txtOriginalThreshold.MaxLength = 6;
            g2.Controls.Add(txtOriginalThreshold);
            btnScan = MakeAccentButton("扫描识别", 12, 50, 120, 34, accent);
            g2.Controls.Add(btnScan);
            btnScan.Click += delegate { StartScan(); };
            btnCancel = MakeButton("取消", 140, 51, 62, 31);
            btnCancel.Enabled = false;
            g2.Controls.Add(btnCancel);
            btnCancel.Click += delegate { RequestCancelScan(); };
            progress = new ProgressBar();
            progress.Location = new Point(262, 57);
            progress.Size = new Size(414, 17);
            progress.Style = ProgressBarStyle.Continuous;
            g2.Controls.Add(progress);
            lblAutoResult = new Label();
            lblAutoResult.Text = "请先上传原图，再点击“扫描识别”。";
            lblAutoResult.Location = new Point(136, 88);
            lblAutoResult.Size = new Size(540, 36);
            lblAutoResult.ForeColor = ink;
            g2.Controls.Add(lblAutoResult);
            lvCandidates = new ListView();
            lvCandidates.View = View.Details;
            lvCandidates.FullRowSelect = true;
            lvCandidates.HideSelection = false;
            lvCandidates.MultiSelect = false;
            lvCandidates.GridLines = true;
            lvCandidates.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lvCandidates.Location = new Point(12, 130);
            lvCandidates.Size = new Size(664, 154);
            lvCandidates.Font = new Font(uiFont.FontFamily, 8.6F);
            lvCandidates.Columns.Add("判定", 160);
            lvCandidates.Columns.Add("内存地址（一致副本）", 190);
            lvCandidates.Columns.Add("尺寸 / 格式", 116);
            lvCandidates.Columns.Add("说明", 190);
            g2.Controls.Add(lvCandidates);
            lvCandidates.SelectedIndexChanged += delegate { OnCandidateSelectionChanged(); };
            Label confirmHint = MakeLabel("任何改动需要在 PixCake 里点击“确认”触发保存，才能匹配到最新的编辑结果图。", 12, 286, 664, 20);
            confirmHint.ForeColor = Color.FromArgb(200, 30, 30);
            confirmHint.Font = new Font(uiFont.FontFamily, 8.8F, FontStyle.Bold);
            g2.Controls.Add(confirmHint);


            // Group 4: export
            GroupBox g4 = MakeGroup("④ 导出", 0, 672, 688, 160);
            left.Controls.Add(g4);
            g4.Controls.Add(MakeLabel("输出目录", 12, 28, 64));
            txtOutDir = MakeText(80, 24, 512);
            g4.Controls.Add(txtOutDir);
            btnBrowseOut = MakeButton("浏览...", 600, 24, 74, 28);
            g4.Controls.Add(btnBrowseOut);
            btnBrowseOut.Click += delegate { BrowseOutputDirectory(); };
            g4.Controls.Add(MakeLabel("文件名前缀", 12, 59, 78));
            txtFileName = MakeText(96, 56, 578);
            g4.Controls.Add(txtFileName);
            btnExport = new Button();
            btnExport.Text = "导出图片";
            btnExport.Location = new Point(12, 92);
            btnExport.Size = new Size(132, 36);
            btnExport.FlatStyle = FlatStyle.Flat;
            btnExport.FlatAppearance.BorderSize = 0;
            btnExport.BackColor = good;
            btnExport.ForeColor = Color.White;
            btnExport.Font = new Font(uiFont.FontFamily, 10F, FontStyle.Bold);
            btnExport.Cursor = Cursors.Hand;
            g4.Controls.Add(btnExport);
            btnExport.Click += delegate { ExportCurrentImage(); };
            btnOpenOut = MakeButton("打开文件夹", 154, 92, 116, 36);
            g4.Controls.Add(btnOpenOut);
            btnOpenOut.Click += delegate { OpenOutputFolder(); };
            chkBoxWatermarks = new CheckBox();
            chkBoxWatermarks.Text = "导出图用红框标出水印位置";
            chkBoxWatermarks.Location = new Point(284, 96);
            chkBoxWatermarks.Size = new Size(300, 28);
            chkBoxWatermarks.Checked = true;
            chkBoxWatermarks.ForeColor = ink;
            chkBoxWatermarks.BackColor = Color.Transparent;
            g4.Controls.Add(chkBoxWatermarks);
            lblActive = new Label();
            lblActive.Text = "当前导出源：尚未载入图像";
            lblActive.Location = new Point(12, 134);
            lblActive.Size = new Size(662, 18);
            lblActive.ForeColor = muted;
            lblActive.AutoEllipsis = true;
            g4.Controls.Add(lblActive);

            // Right side: preview and log
            TableLayoutPanel rightLayout = new TableLayoutPanel();
            rightLayout.Dock = DockStyle.Fill;
            rightLayout.ColumnCount = 1;
            rightLayout.RowCount = 3;
            rightLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));
            rightLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            rightLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 175F));
            right.Controls.Add(rightLayout);
            Panel prevHead = new Panel();
            prevHead.Dock = DockStyle.Fill;
            rightLayout.Controls.Add(prevHead, 0, 0);
            lblPreviewTitle = new Label();
            lblPreviewTitle.Text = "内存预览";
            lblPreviewTitle.Font = new Font(uiFont.FontFamily, 11F, FontStyle.Bold);
            lblPreviewTitle.ForeColor = ink;
            lblPreviewTitle.Location = new Point(2, 2);
            lblPreviewTitle.AutoSize = true;
            prevHead.Controls.Add(lblPreviewTitle);
            lblPreviewInfo = new Label();
            lblPreviewInfo.Text = "尚无图像";
            lblPreviewInfo.Location = new Point(2, 24);
            lblPreviewInfo.Size = new Size(490, 20);
            lblPreviewInfo.ForeColor = muted;
            lblPreviewInfo.AutoEllipsis = true;
            prevHead.Controls.Add(lblPreviewInfo);
            picture = new PictureBox();
            picture.Dock = DockStyle.Fill;
            picture.BackColor = Color.FromArgb(25, 29, 36);
            picture.SizeMode = PictureBoxSizeMode.Zoom;
            picture.Margin = new Padding(0, 2, 0, 4);
            rightLayout.Controls.Add(picture, 0, 1);
            Panel logPanel = new Panel();
            logPanel.Dock = DockStyle.Fill;
            logPanel.Padding = new Padding(0, 4, 0, 0);
            rightLayout.Controls.Add(logPanel, 0, 2);
            Label logLabel = new Label();
            logLabel.Text = "运行日志";
            logLabel.Dock = DockStyle.Top;
            logLabel.Height = 20;
            logLabel.ForeColor = ink;
            logLabel.Font = new Font(uiFont.FontFamily, 9F, FontStyle.Bold);
            logPanel.Controls.Add(logLabel);
            txtLog = new TextBox();
            txtLog.Dock = DockStyle.Fill;
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.BackColor = Color.FromArgb(21, 28, 39);
            txtLog.ForeColor = Color.FromArgb(214, 224, 236);
            txtLog.Font = new Font("Consolas", 8.5F);
            txtLog.BorderStyle = BorderStyle.None;
            logPanel.Controls.Add(txtLog);
            txtLog.BringToFront();

            AcceptButton = null;
            CancelButton = null;
        }

        private GroupBox MakeGroup(string text, int x, int y, int w, int h)
        {
            GroupBox g = new GroupBox();
            g.Text = text;
            g.Location = new Point(x, y);
            g.Size = new Size(w, h);
            g.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            g.ForeColor = ink;
            g.Font = new Font(uiFont.FontFamily, 9.2F, FontStyle.Bold);
            g.BackColor = Color.FromArgb(248, 250, 252);
            return g;
        }

        private Label MakeLabel(string text, int x, int y, int w, int h = 22)
        {
            Label l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, h);
            l.ForeColor = ink;
            l.Font = new Font(uiFont.FontFamily, 8.8F, FontStyle.Regular);
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.AutoEllipsis = true;
            return l;
        }

        private TextBox MakeText(int x, int y, int w)
        {
            TextBox t = new TextBox();
            t.Location = new Point(x, y);
            t.Size = new Size(w, 28);
            t.Font = new Font(uiFont.FontFamily, 9F);
            t.BorderStyle = BorderStyle.FixedSingle;
            return t;
        }

        private Button MakeButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.Font = new Font(uiFont.FontFamily, 8.8F);
            b.BackColor = Color.White;
            b.ForeColor = ink;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(193, 204, 218);
            b.Cursor = Cursors.Hand;
            return b;
        }

        private Button MakeAccentButton(string text, int x, int y, int w, int h, Color back)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = new Point(x, y);
            b.Size = new Size(w, h);
            b.Font = new Font(uiFont.FontFamily, 9.2F, FontStyle.Bold);
            b.BackColor = back;
            b.ForeColor = Color.White;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.Cursor = Cursors.Hand;
            return b;
        }
    }
}
