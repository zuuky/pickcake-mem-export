using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace PixCakeMemExport
{
    public class DewatermarkForm : Form
    {
        private TextBox txtInput, txtOriginal, txtOutput, txtThreshold, txtLog;
        private Button btnPickInput, btnPickOriginal, btnPickOutput, btnRun, btnCancel, btnOpenOut;
        private CheckBox chkMarkOnly;
        private bool lastMarkOnly;
        private Label lblStatus, lblProgress;
        private ProgressBar progress;
        private volatile bool busy;
        private volatile bool cancelRequested;

        public DewatermarkForm()
        {
            Text = "PixCake 预览去水印";
            ClientSize = new Size(1120, 830);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(242, 245, 249);
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
            DoubleBuffered = true;
            InitializeUi();
            FormClosing += delegate(object s, FormClosingEventArgs e) { if (busy) cancelRequested = true; };
        }

        private static Label MakeLabel(string text, int x, int y, int w, int h)
        {
            Label l = new Label();
            l.Text = text; l.AutoSize = false; l.Location = new Point(x, y); l.Size = new Size(w, h);
            l.TextAlign = ContentAlignment.MiddleLeft;
            return l;
        }

        private static Button MakeButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text; b.Location = new Point(x, y); b.Size = new Size(w, h);
            b.FlatStyle = FlatStyle.Flat; b.BackColor = Color.White; b.ForeColor = Color.FromArgb(27, 39, 57);
            b.FlatAppearance.BorderColor = Color.FromArgb(190, 200, 213);
            b.UseVisualStyleBackColor = false;
            return b;
        }

        private TextBox MakePathBox(int x, int y, int w)
        {
            TextBox t = new TextBox();
            t.Location = new Point(x, y); t.Size = new Size(w, 28);
            t.BorderStyle = BorderStyle.FixedSingle; t.BackColor = Color.White;
            t.AllowDrop = true;
            t.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            return t;
        }

        private void InitializeUi()
        {
            Panel header = new Panel();
            header.Dock = DockStyle.Top; header.Height = 60; header.BackColor = Color.FromArgb(21, 39, 66);
            Controls.Add(header);
            Label title = new Label();
            title.Text = "PixCake 预览去水印"; title.AutoSize = true; title.Location = new Point(20, 10);
            title.Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold, GraphicsUnit.Point);
            title.ForeColor = Color.White; header.Controls.Add(title);
            Label ver = new Label();
            ver.Text = "v1.2.7"; ver.AutoSize = true; ver.Location = new Point(1035, 16);
            ver.Font = new Font("Segoe UI", 10F, FontStyle.Bold, GraphicsUnit.Point); ver.ForeColor = Color.FromArgb(142, 174, 214);
            header.Controls.Add(ver);
            Label sub = new Label();
            sub.Text = "上传带水印图片 + 对应原图，程序只读 PixCake 内存并反算预览水印；失败会打印完整原因和日志。";
            sub.AutoSize = true; sub.Location = new Point(310, 25); sub.ForeColor = Color.FromArgb(196, 212, 232);
            header.Controls.Add(sub);

            Controls.Add(MakeLabel("1. 上传带水印的导出图片（例如主程序导出的 2000×3000 PNG；不要上传相机原图）", 18, 72, 1050, 22));
            txtInput = MakePathBox(18, 96, 850);
            txtInput.DragDrop += delegate(object s, DragEventArgs e) { DropFile(s, e, true); };
            Controls.Add(txtInput);
            btnPickInput = MakeButton("上传带水印图片...", 880, 94, 205, 30);
            btnPickInput.Click += delegate { PickInput(); }; Controls.Add(btnPickInput);

            Controls.Add(MakeLabel("2. 原图（可选；仅旧 A/D 精确方式需要。2000×3000 预览可直接通用去水印，不需要原图/不需要 D）", 18, 137, 1050, 22));
            txtOriginal = MakePathBox(18, 161, 850);
            txtOriginal.DragDrop += delegate(object s, DragEventArgs e) { DropFile(s, e, false); };
            Controls.Add(txtOriginal);
            btnPickOriginal = MakeButton("选择原图（可选）...", 880, 159, 205, 30);
            btnPickOriginal.Click += delegate { PickOriginal(); }; Controls.Add(btnPickOriginal);

            Controls.Add(MakeLabel("3. 输出无水印 PNG", 18, 202, 200, 22));
            txtOutput = MakePathBox(18, 225, 850);
            Controls.Add(txtOutput);
            btnPickOutput = MakeButton("选择输出位置...", 880, 223, 205, 30);
            btnPickOutput.Click += delegate { PickOutput(); }; Controls.Add(btnPickOutput);

            Controls.Add(MakeLabel("匹配阈值(%)", 18, 266, 95, 22));
            txtThreshold = new TextBox(); txtThreshold.Location = new Point(116, 264); txtThreshold.Size = new Size(60, 28); txtThreshold.Text = "15";
            Controls.Add(txtThreshold);
            Controls.Add(MakeLabel("默认 15；原图误差超过此值不会被当作同一照片。可在 0.1～100 之间调整。", 190, 266, 620, 22));
            chkMarkOnly = new CheckBox(); chkMarkOnly.Text = "只标记水印位置（红框）"; chkMarkOnly.Location = new Point(815, 263); chkMarkOnly.Size = new Size(250, 26); chkMarkOnly.Checked = false; chkMarkOnly.BackColor = Color.Transparent; Controls.Add(chkMarkOnly);

            btnRun = MakeButton("开始去除水印", 18, 302, 170, 40);
            btnRun.BackColor = Color.FromArgb(18, 134, 91); btnRun.ForeColor = Color.White; btnRun.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold, GraphicsUnit.Point);
            btnRun.Click += delegate { StartRun(); }; Controls.Add(btnRun);
            btnCancel = MakeButton("取消", 200, 306, 100, 32); btnCancel.Enabled = false; btnCancel.Click += delegate { CancelRun(); }; Controls.Add(btnCancel);
            btnOpenOut = MakeButton("打开输出目录", 316, 306, 140, 32); btnOpenOut.Click += delegate { OpenOutputDir(); }; Controls.Add(btnOpenOut);
            lblStatus = MakeLabel("等待上传", 480, 302, 610, 40);
            lblStatus.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold, GraphicsUnit.Point); lblStatus.ForeColor = Color.FromArgb(27, 39, 57);
            Controls.Add(lblStatus);

            progress = new ProgressBar(); progress.Location = new Point(18, 350); progress.Size = new Size(1084, 18); progress.Minimum = 0; progress.Maximum = 100;
            Controls.Add(progress);
            lblProgress = MakeLabel("", 18, 370, 1080, 20); lblProgress.ForeColor = Color.FromArgb(92, 108, 126); Controls.Add(lblProgress);

            Controls.Add(MakeLabel("运行日志（失败时包含扫描摘要、原图/水印参照 D 是否存在、各布局原始候选和误差原因；文件优先写输出目录，权限不足会自动写到用户本地日志目录）", 18, 393, 1084, 22));
            txtLog = new TextBox();
            txtLog.Location = new Point(18, 417); txtLog.Size = new Size(1084, 390); txtLog.Multiline = true; txtLog.ReadOnly = true; txtLog.WordWrap = false;
            txtLog.ScrollBars = ScrollBars.Both; txtLog.BackColor = Color.White; txtLog.Font = new Font("Consolas", 9F, FontStyle.Regular, GraphicsUnit.Point);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(txtLog);
        }

        private void DropFile(object sender, DragEventArgs e, bool asInput)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            if (asInput) { txtInput.Text = files[0]; SuggestOutput(); if (files.Length > 1 && string.IsNullOrEmpty(txtOriginal.Text)) txtOriginal.Text = files[1]; }
            else txtOriginal.Text = files[0];
        }

        private void PickInput()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "选择带水印的导出图片"; d.Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*";
                if (!string.IsNullOrEmpty(txtInput.Text) && File.Exists(txtInput.Text)) d.FileName = txtInput.Text;
                if (d.ShowDialog(this) == DialogResult.OK) { txtInput.Text = d.FileName; SuggestOutput(); }
            }
        }

        private void PickOriginal()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "选择对应原图"; d.Filter = "图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff|所有文件|*.*";
                if (!string.IsNullOrEmpty(txtOriginal.Text) && File.Exists(txtOriginal.Text)) d.FileName = txtOriginal.Text;
                if (d.ShowDialog(this) == DialogResult.OK) txtOriginal.Text = d.FileName;
            }
        }

        private void PickOutput()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Title = "保存无水印 PNG"; d.Filter = "PNG 图片|*.png"; d.DefaultExt = "png"; d.AddExtension = true; d.OverwritePrompt = true;
                if (!string.IsNullOrEmpty(txtOutput.Text)) d.FileName = Path.GetFileName(txtOutput.Text);
                if (!string.IsNullOrEmpty(txtInput.Text) && File.Exists(txtInput.Text)) d.InitialDirectory = Path.GetDirectoryName(txtInput.Text);
                if (d.ShowDialog(this) == DialogResult.OK) txtOutput.Text = d.FileName;
            }
        }

        private void SuggestOutput()
        {
            if (!File.Exists(txtInput.Text)) return;
            string dir = Path.GetDirectoryName(txtInput.Text);
            string name = Path.GetFileNameWithoutExtension(txtInput.Text);
            if (name.EndsWith("_已去水印", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 5);
            txtOutput.Text = Path.Combine(dir ?? "", name + "_已去水印.png");
            txtLog.Clear(); lblStatus.Text = "已选择带水印图片，请确认原图和输出位置"; lblStatus.ForeColor = Color.FromArgb(27, 39, 57);
            lblProgress.Text = ""; progress.Value = 0;
        }

        private void OpenOutputDir()
        {
            try
            {
                string dir = "";
                if (!string.IsNullOrEmpty(txtOutput.Text)) dir = Path.GetDirectoryName(txtOutput.Text);
                if (string.IsNullOrEmpty(dir)) dir = AppDomain.CurrentDomain.BaseDirectory;
                if (Directory.Exists(dir)) Process.Start("explorer.exe", "\"" + dir + "\""); else MessageBox.Show(this, "目录还不存在。", "打开目录", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "打开目录失败"); }
        }

        private void AppendLog(string s)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke(new Action<string>(AppendLog), s); } catch { } return; }
            txtLog.AppendText((s ?? "") + "\r\n");
        }

        private void SetProgress(int pct, string message)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke(new Action<int, string>(SetProgress), pct, message); } catch { } return; }
            try { progress.Value = Math.Max(0, Math.Min(100, pct)); } catch { }
            if (!string.IsNullOrEmpty(message)) lblProgress.Text = message;
        }

        private void SetBusy(bool value)
        {
            btnRun.Enabled = !value; btnPickInput.Enabled = !value; btnPickOriginal.Enabled = !value; btnPickOutput.Enabled = !value;
            txtInput.Enabled = !value; txtOriginal.Enabled = !value; txtOutput.Enabled = !value; txtThreshold.Enabled = !value; chkMarkOnly.Enabled = !value;
            btnCancel.Enabled = value;
        }

        private void CancelRun()
        {
            if (!busy) return;
            cancelRequested = true; btnCancel.Enabled = false; lblStatus.Text = "正在取消扫描..."; AppendLog("用户请求取消。");
        }

        private void StartRun()
        {
            if (busy) return;
            string input = txtInput.Text.Trim(); string original = txtOriginal.Text.Trim(); string output = txtOutput.Text.Trim();
            if (!File.Exists(input)) { MessageBox.Show(this, "请先上传带水印图片。", "缺少输入", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (!string.IsNullOrEmpty(original) && !File.Exists(original)) { MessageBox.Show(this, "原图路径不存在。也可以清空原图，2000×3000 图片可直接通用去水印。", "原图不存在", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (string.IsNullOrEmpty(output)) { MessageBox.Show(this, "请选择输出路径。", "缺少输出", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            double threshold;
            if (!double.TryParse(txtThreshold.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out threshold) || threshold < 0.1 || threshold > 100.0)
            { MessageBox.Show(this, "匹配阈值请输入 0.1 到 100 之间的数字（默认 15）。", "阈值无效", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            busy = true; cancelRequested = false; lastMarkOnly = chkMarkOnly.Checked; SetBusy(true); txtLog.Clear(); progress.Value = 0; lblProgress.Text = lastMarkOnly ? "准备标记水印位置（红框）..." : "准备处理图片..."; lblStatus.Text = "正在处理，请稍候..."; lblStatus.ForeColor = Color.FromArgb(43, 104, 230);
            Thread worker = new Thread(delegate()
            {
                bool ok = false; string logPath = null;
                try { ok = DewatermarkEngine.Run(input, original, output, threshold, 0, delegate(string s) { AppendLog(s); }, delegate(int pct, string msg) { SetProgress(pct, msg); }, delegate { return cancelRequested; }, lastMarkOnly, out logPath); }
                catch (Exception ex) { AppendLog("未处理异常：" + ex.ToString()); }
                try { if (!IsDisposed) BeginInvoke(new Action(delegate { FinishRun(ok, logPath); })); } catch { }
            });
            worker.IsBackground = true; worker.Start();
        }

        private void FinishRun(bool ok, string logPath)
        {
            busy = false; SetBusy(false); btnCancel.Enabled = false;
            if (ok) { lblStatus.Text = lastMarkOnly ? "完成：已生成红框标记图" : "完成：已生成无水印 PNG"; lblStatus.ForeColor = Color.FromArgb(18, 134, 91); progress.Value = 100; lblProgress.Text = lastMarkOnly ? "水印位置标记完成" : "去水印完成"; }
            else { lblStatus.Text = "失败：请查看下面的运行日志"; lblStatus.ForeColor = Color.FromArgb(182, 46, 46); lblProgress.Text = lastMarkOnly ? "标记失败，原因已写入日志" : "去水印失败，原因已写入日志"; }
            if (!string.IsNullOrEmpty(logPath)) AppendLog("完整日志文件：" + logPath);
        }
    }
}