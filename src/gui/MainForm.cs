// TIA 版本转换 —— 独立桌面版（WinForms，单文件 exe）
//
// 设计取向：工程软件的样子，不追求花哨。
//   · 一个窗口把「选工程 → 选目标版本 → 选输出 → 跑」全部放下，没有向导、没有欢迎页
//   · 操作结果只体现在状态栏、进度条和日志里，不弹无意义的成功提示
//   · 转换内核复用 tiaconv（内嵌在 exe 里，首次运行释放到本机缓存目录）
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Web.Script.Serialization;

namespace TiaConverter
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            // 启动期异常落盘，避免界面程序崩溃时什么都不留
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                TryLog(e.ExceptionObject as Exception);
            };
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                TryLog(e.Exception);
            };
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                string[] args = Environment.GetCommandLineArgs();
                // 提权后的自我调用：只做 Openness 授权配置，不建界面
                if (args.Length > 1 && string.Equals(args[1], OpennessSetup.SetupArg, StringComparison.OrdinalIgnoreCase))
                {
                    string who = args.Length > 2 ? args[2].Trim('"') : "";
                    Environment.Exit(OpennessSetup.RunElevatedBody(who));
                    return;
                }
                // 支持把工程文件拖到 exe 图标上直接打开
                SweepStaleTemp();
                string initial = args.Length > 1 ? args[1] : null;
                Application.Run(new MainForm(initial));
            }
            catch (Exception ex)
            {
                TryLog(ex);
            }
        }

        // 转换被强制停止时内核来不及删自己的临时目录，启动时顺手收掉一天前的残留
        static void SweepStaleTemp()
        {
            try
            {
                foreach (string d in Directory.GetDirectories(Path.GetTempPath(), "tiaconv-*"))
                {
                    try
                    {
                        if ((DateTime.Now - Directory.GetLastWriteTime(d)).TotalHours > 24)
                            Directory.Delete(d, true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        internal static void TryLog(Exception ex)
        {
            if (ex == null) return;
            Log("EX " + ex);
        }

        internal static void Log(string msg)
        {
            try
            {
                // 日志写在本机缓存里，不落在 exe 旁边
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TIAVersionConverter");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "gui.log"),
                    DateTime.Now.ToString("s") + " " + msg + Environment.NewLine);
            }
            catch { }
        }
    }

    class MainForm : Form
    {
        // ── 配色：Windows 经典工业软件灰度
        static readonly Color C_BG = Color.FromArgb(0xF0, 0xF0, 0xF0);
        static readonly Color C_PANEL = Color.White;
        static readonly Color C_LINE = Color.FromArgb(0xD0, 0xD0, 0xD0);
        static readonly Color C_TEXT = Color.FromArgb(0x1F, 0x1F, 0x1F);
        static readonly Color C_MUTED = Color.FromArgb(0x5A, 0x5A, 0x5A);
        static readonly Color C_DANGER = Color.FromArgb(0xA0, 0x1B, 0x1B);
        static readonly Color C_OK = Color.FromArgb(0x2E, 0x6B, 0x3E);

        readonly Font fUI = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        readonly Font fUIBold = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold, GraphicsUnit.Point);

        Panel statusBar;
        TextBox txtProject, txtOut;
        ComboBox cboTarget;
        Label lblSource, lblDirection, lblInstalled, lblStage, lblElapsed, lblEnv;
        Button btnBrowseProject, btnBrowseOut, btnStart, btnOpenOut, btnHmi;
        ProgressBar prog;
        string lastErrLine = "";
        string pendingOp = "";   // 正在跑的内核子命令：convert / hmi

        string projectPath = "";
        string lastRecommended = "";
        string outDir = "";
        readonly string initialProject;
        string hostPath = "";
        string toolPath = "";
        string kernelVersion = "—";
        string lastResultDir = "";
        bool busy;
        // 后台启动探测完成（内核/宿主就绪 + 环境检测回来）之前，不让点转换
        bool ready;
        bool stopRequested;
        // 下拉里显示的可能带小版本（V21.1），发给内核的仍是规范版本（V21.1）
        readonly System.Collections.Generic.Dictionary<string, string> targetValues = new System.Collections.Generic.Dictionary<string, string>();
        // 目标版本能不能执行：本机没装那个版本就置灰，不让点“开始转换”
        readonly System.Collections.Generic.Dictionary<string, bool> targetReady = new System.Collections.Generic.Dictionary<string, bool>();
        readonly System.Collections.Generic.Dictionary<string, string> targetReason = new System.Collections.Generic.Dictionary<string, string>();
        // 本机装着的博途版本（V18 / V21.1 这样带次版本的），用来判断下拉里哪些档位该露出来
        readonly System.Collections.Generic.List<string> installedList = new System.Collections.Generic.List<string>();
        // 内核给出的全部目标版本（含本机没装的），下拉按本机安装情况从中筛
        readonly System.Collections.Generic.List<string> allTargets = new System.Collections.Generic.List<string>();
        // 内核建议的目标版本，安装信息晚到时重建下拉仍按它选
        Process proc;
        readonly StringBuilder stdoutBuf = new StringBuilder();
        readonly System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer();
        DateTime startedAt;
        // Openness 授权状态：账户是否在组里、是否刚配置完等重登
        bool opennessOk = true;
        bool waitRelog;

        public MainForm(string initial)
        {
            initialProject = initial;
            Text = "TIA 版本转换";
            ClientSize = new Size(W, 272);
            MinimumSize = new Size(560, 300);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = C_BG;
            Font = fUI;
            AllowDrop = true;

            BuildUi();
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;

            Shown += delegate
            {
                // 重活（释放组件、定位内核、环境检测）全在 Bootstrap 的后台线程里做，窗口先出来
                Bootstrap();
            };
            clock.Interval = 500;
            clock.Tick += delegate
            {
                if (!busy) return;
                TimeSpan t = DateTime.Now - startedAt;
                lblElapsed.Text = string.Format("用时 {0:00}:{1:00}", (int)t.TotalMinutes, t.Seconds);
            };

            // 转换期间替用户确认"Openness 访问"授权窗，第一次用过之后就不再弹
            guard.Interval = 1200;
            guard.Tick += delegate
            {
                if (!busy) return;
                try { OpennessGuard.ClickIfShown(); }
                catch (Exception ex) { Program.TryLog(ex); }
            };
        }

        // ───────────────────────────────────────────── 界面
        const int W = 620;

        void BuildUi()
        {
            GroupBox gbProj = new GroupBox();
            gbProj.Text = "工程";
            gbProj.Font = fUI;
            gbProj.ForeColor = C_TEXT;
            gbProj.Location = new Point(12, 10);
            gbProj.Size = new Size(W - 24, 92);
            Controls.Add(gbProj);

            gbProj.Controls.Add(MakeLabel("工程文件", 12, 24, 56));
            txtProject = new TextBox();
            txtProject.Location = new Point(74, 22);
            txtProject.Size = new Size(436, 23);
            txtProject.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtProject.Font = fUI;
            txtProject.BorderStyle = BorderStyle.FixedSingle;
            txtProject.AllowDrop = true;
            txtProject.DragEnter += OnDragEnter;
            txtProject.DragDrop += OnDragDrop;
            txtProject.Leave += delegate { if (txtProject.Text.Trim() != projectPath) SetProject(txtProject.Text.Trim()); };
            gbProj.Controls.Add(txtProject);

            btnBrowseProject = MakeButton("浏览…", false);
            btnBrowseProject.Size = new Size(62, 25);
            btnBrowseProject.Location = new Point(516, 21);
            btnBrowseProject.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBrowseProject.Click += delegate { BrowseProject(); };
            gbProj.Controls.Add(btnBrowseProject);

            gbProj.Controls.Add(MakeLabel("源版本", 12, 56, 56));
            lblSource = MakeValue("—", 74, 56, 70);
            lblSource.Font = fUIBold;
            gbProj.Controls.Add(lblSource);

            gbProj.Controls.Add(MakeLabel("目标版本", 150, 56, 56));
            cboTarget = new ComboBox();
            cboTarget.Location = new Point(210, 53);
            cboTarget.Size = new Size(78, 23);
            cboTarget.DropDownStyle = ComboBoxStyle.DropDownList;
            cboTarget.DrawMode = DrawMode.OwnerDrawFixed;
            cboTarget.ItemHeight = 19;
            cboTarget.Font = fUI;
            cboTarget.Enabled = false;
            cboTarget.DrawItem += OnDrawTarget;
            cboTarget.SelectedIndexChanged += delegate { UpdateDirection(); UpdateStartState(); };
            gbProj.Controls.Add(cboTarget);

            lblDirection = MakeValue("", 290, 56, 60);
            lblDirection.ForeColor = C_MUTED;
            gbProj.Controls.Add(lblDirection);

            lblInstalled = MakeValue("", 356, 56, 222);
            lblInstalled.ForeColor = C_MUTED;
            lblInstalled.TextAlign = ContentAlignment.MiddleRight;
            lblInstalled.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            gbProj.Controls.Add(lblInstalled);

            GroupBox gbOut = new GroupBox();
            gbOut.Text = "输出";
            gbOut.Font = fUI;
            gbOut.ForeColor = C_TEXT;
            gbOut.Location = new Point(12, 108);
            gbOut.Size = new Size(W - 24, 58);
            Controls.Add(gbOut);

            gbOut.Controls.Add(MakeLabel("输出目录", 12, 24, 56));
            txtOut = new TextBox();
            txtOut.Location = new Point(74, 22);
            txtOut.Size = new Size(436, 23);
            txtOut.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            txtOut.Font = fUI;
            txtOut.BorderStyle = BorderStyle.FixedSingle;
            txtOut.TextChanged += delegate { outDir = txtOut.Text.Trim(); };
            gbOut.Controls.Add(txtOut);

            btnBrowseOut = MakeButton("浏览…", false);
            btnBrowseOut.Size = new Size(62, 25);
            btnBrowseOut.Location = new Point(516, 21);
            btnBrowseOut.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnBrowseOut.Click += delegate { BrowseOutDir(); };
            gbOut.Controls.Add(btnBrowseOut);

            // 动作
            btnStart = MakeButton("开始转换", true);
            btnStart.Size = new Size(96, 28);
            btnStart.Location = new Point(12, 174);
            btnStart.Click += delegate { if (busy) StopConvert(); else StartConvert(); };
            Controls.Add(btnStart);

            btnOpenOut = MakeButton("打开输出目录", false);
            btnOpenOut.Size = new Size(104, 28);
            btnOpenOut.Location = new Point(114, 174);
            btnOpenOut.Enabled = false;
            btnOpenOut.Click += delegate { OpenFolder(lastResultDir); };
            Controls.Add(btnOpenOut);

            // 屏转换：降版工程的屏变量表（已改写成绝对寻址、另存为 *_屏变量源）一键导入并编译
            btnHmi = MakeButton("屏转换", false);
            btnHmi.Size = new Size(96, 28);
            btnHmi.Location = new Point(224, 174);
            btnHmi.Click += delegate { if (!busy) StartHmiConvert(); };
            Controls.Add(btnHmi);

            lblElapsed = MakeValue("", 380, 178, 228);
            lblElapsed.ForeColor = C_MUTED;
            lblElapsed.TextAlign = ContentAlignment.MiddleRight;
            lblElapsed.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(lblElapsed);

            // 进度
            Label lp = MakeLabel("进度", 12, 214, 40);
            lp.ForeColor = C_MUTED;
            Controls.Add(lp);

            prog = new ProgressBar();
            prog.Location = new Point(56, 216);
            prog.Size = new Size(372, 16);
            prog.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            prog.Minimum = 0;
            prog.Maximum = 100;
            prog.Style = ProgressBarStyle.Continuous;
            Controls.Add(prog);

            lblStage = MakeValue("", 436, 213, 172);
            lblStage.ForeColor = C_MUTED;
            lblStage.TextAlign = ContentAlignment.MiddleRight;
            lblStage.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(lblStage);

            // 状态栏
            statusBar = new Panel();
            statusBar.Dock = DockStyle.Bottom;
            statusBar.Height = 26;
            statusBar.BackColor = C_BG;
            statusBar.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(C_LINE))
                    e.Graphics.DrawLine(p, 0, 0, statusBar.Width, 0);
            };
            Controls.Add(statusBar);

            lblEnv = MakeValue("", 12, 4, W - 24);
            lblEnv.ForeColor = C_MUTED;
            lblEnv.Height = 18;
            lblEnv.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            statusBar.Controls.Add(lblEnv);
        }

        Label MakeLabel(string text, int x, int y, int w)
        {
            Label l = new Label();
            l.Text = text;
            l.Location = new Point(x, y);
            l.Size = new Size(w, 22);
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.ForeColor = C_TEXT;
            l.Font = fUI;
            l.AutoSize = false;
            return l;
        }

        Label MakeValue(string text, int x, int y, int w)
        {
            Label l = MakeLabel(text, x, y, w);
            l.ForeColor = C_TEXT;
            return l;
        }

        Button MakeButton(string text, bool primary)
        {
            Button b = new Button();
            b.Text = text;
            b.Font = fUI;
            b.FlatStyle = FlatStyle.System;
            b.UseVisualStyleBackColor = true;
            return b;
        }

        // ───────────────────────────────────────────── 启动探测
        void Bootstrap()
        {
            // 界面线程上只做零耗时的活：先用上次缓存把"本机博途"和状态栏铺上，
            // 内核释放、18 个宿主/构建器组件释放、env 检测全部丢后台。
            // 换版后第一次打开不再卡 ~30 秒（原来是界面线程同步释放组件）。
            try
            {
                string cached = ReadEnvCache();
                List<string> cachedList = cached == null ? new List<string>() : JsonList(cached, "installed", "version");
                if (cachedList.Count > 0)
                {
                    installedList.Clear();
                    installedList.AddRange(cachedList);
                    lblInstalled.Text = "本机博途：" + string.Join(" / ", cachedList.ToArray());
                }
            }
            catch (Exception ex) { Program.TryLog(ex); }
            SetStatus("正在准备转换组件…", false);
            UpdateStartState();

            ThreadPool.QueueUserWorkItem(delegate
            {
                string tp = EnsureTool();
                string hp = FindHost();
                Program.Log("bootstrap tool=" + tp + " host=" + hp);
                if (tp == null)
                {
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            toolPath = null;
                            SetStatus("转换内核缺失，无法运行", true);
                            UpdateStartState();
                        }));
                    }
                    catch { }
                    return;
                }
                toolPath = tp;
                hostPath = hp;

                string o, e;
                RunTool("version", 8000, out o, out e);
                string ver = JsonString(o, "version");
                if (ver != null) kernelVersion = ver;

                // 组权限检查和 env 互不依赖，放两条线并行跑，省掉一半等待
                bool acct = false, tok = false;
                System.Threading.Thread chk = new System.Threading.Thread(new System.Threading.ThreadStart(delegate
                {
                    try { acct = OpennessSetup.IsMember(); tok = OpennessSetup.InToken(); }
                    catch (Exception ex) { Program.TryLog(ex); }
                }));
                chk.IsBackground = true;
                chk.Start();

                string envOut, envErr;
                string envArgs = "env";
                if (!string.IsNullOrEmpty(hostPath)) envArgs += " --host \"" + hostPath + "\"";
                RunTool(envArgs, 60000, out envOut, out envErr);
                List<string> installed = JsonList(envOut, "installed", "version");
                if (installed.Count > 0) WriteEnvCache(envOut);
                chk.Join(4000);
                // 博途只认组成员：不在『Siemens TIA Openness』组里，转换必被拒。
                // 账户在组里但当前令牌没带上（加完组没注销）同样会被拒，按"待重登"处理。
                opennessOk = acct && tok;
                waitRelog = acct && !tok;
                Program.Log("openness acct=" + acct + " token=" + tok);

                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (hostPath == null)
                        {
                            SetStatus("转换组件释放失败，请确认本机缓存目录可写", true);
                            UpdateStartState();
                            return;
                        }
                        if (installed.Count == 0)
                        {
                            SetStatus("本机未检测到 TIA Portal，无法重建工程", true);
                            UpdateStartState();
                            return;
                        }
                        lblInstalled.Text = "本机博途：" + string.Join(" / ", installed.ToArray());
                        installedList.Clear();
                        installedList.AddRange(installed);
                        ready = true;
                        // 工程方案可能先到：等安装信息齐了再刷一次下拉，免得灰色档位判断错
                        if (allTargets.Count > 0) BuildTargetItems(lastRecommended);
                        SetStatus("就绪", false);
                        if (!string.IsNullOrEmpty(projectPath))
                        {
                            // 就绪前用户已经选了工程：现在补读方案
                            LoadPlan();
                        }
                        else if (!string.IsNullOrEmpty(initialProject))
                        {
                            string p = ResolveProjectFile(initialProject.Trim('"'));
                            if (p != null) SetProject(p);
                        }
                        UpdateStartState();
                    }));
                }
                catch { }
            });
        }

        // ───────────────────────────────────────────── 工具定位
        // 内核优先级：程序目录里的 tiaconv.exe（便于替换升级）→ 内嵌资源释放到用户缓存
        string EnsureTool()
        {
            string side = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tiaconv.exe");
            if (File.Exists(side)) { Program.Log("kernel side=" + side); return side; }
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TIAVersionConverter", "bin");
                Directory.CreateDirectory(dir);
                string exe = Path.Combine(dir, "tiaconv.exe");
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream s = asm.GetManifestResourceStream("tiaconv.exe"))
                {
                    Program.Log("kernel resource=" + (s == null ? "null" : s.Length.ToString()) + " -> " + exe);
                    if (s == null) return null;
                    // 先读出来跟缓存里的比一遍：内容一样就不再重写。
                    // 每次启动都把 4 MB 的内核重写一遍，杀软会当成新文件重新扫一遍，
                    // 表现就是"点了图标要等好几秒才就绪"。
                    byte[] buf = new byte[s.Length];
                    int off = 0;
                    while (off < buf.Length)
                    {
                        int r = s.Read(buf, off, buf.Length - off);
                        if (r <= 0) break;
                        off += r;
                    }
                    if (File.Exists(exe))
                    {
                        bool same = false;
                        try { same = SameBytes(exe, buf); } catch { same = false; }
                        if (same) { Program.Log("内核一致，跳过释放"); return exe; }
                    }
                    string tmp = exe + ".new";
                    using (FileStream fs = File.Create(tmp)) fs.Write(buf, 0, off);
                    try
                    {
                        File.Copy(tmp, exe, true);
                        try { File.Delete(tmp); } catch { }
                    }
                    catch
                    {
                        // 旧内核正在跑，写不进去就用缓存里的那份，下次启动再换
                    }
                }
                return exe;
            }
            catch (Exception ex)
            {
                Program.TryLog(new Exception("EnsureTool failed. base=" + AppDomain.CurrentDomain.BaseDirectory, ex));
                return null;
            }
        }

        string FindHost()
        {
            // 单文件发布：宿主和构建器都内嵌在 exe 里，首次运行时释放到本机缓存
            string tb = EnsureTools();
            if (tb != null)
            {
                string p = Path.Combine(tb, "TIAVersionHost.exe");
                if (File.Exists(p)) return Path.GetFullPath(p);
            }

            string env = Environment.GetEnvironmentVariable("TIA_HOST");
            string b = AppDomain.CurrentDomain.BaseDirectory;
            string[] cands = new string[]
            {
                env,
                Path.Combine(b, "tools", "TIAVersionHost.exe"),
                Path.Combine(b, "TIAVersionHost.exe"),
                Path.Combine(b, "..", "tools", "TIAVersionHost.exe")
            };
            foreach (string c in cands)
            {
                if (!string.IsNullOrEmpty(c) && File.Exists(c)) return Path.GetFullPath(c);
            }
            return null;
        }

        // 把内嵌的导出宿主与构建器释放到 %LOCALAPPDATA%\TIAVersionConverter\tools
        // 路径固定不变，Openness 的白名单授权只会在第一次运行时问一遍
        static bool SameBytes(string path, byte[] expect)
        {
            using (FileStream fs = File.OpenRead(path))
            {
                if (fs.Length != expect.Length) return false;
                byte[] one = new byte[64 * 1024];
                int pos = 0;
                while (pos < expect.Length)
                {
                    int r = fs.Read(one, 0, one.Length);
                    if (r <= 0) return false;
                    for (int i = 0; i < r; i++)
                    {
                        if (one[i] != expect[pos + i]) return false;
                    }
                    pos += r;
                }
                return true;
            }
        }

        // 组件替换先写 .new 再改名：直接 Delete+Create 一旦碰到还在运行的旧进程，
        // 就会留下"释放失败、继续用旧组件"的状态，换台电脑时表现成莫名其妙的转换失败。
        static void ReleaseComponent(string dst, byte[] buf)
        {
            string tmp = dst + ".new";
            File.WriteAllBytes(tmp, buf);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(tmp, dst);
                    return;
                }
                catch (IOException)
                {
                    KillStaleComponents();
                    Thread.Sleep(500);
                }
                catch (UnauthorizedAccessException)
                {
                    KillStaleComponents();
                    Thread.Sleep(500);
                }
            }
            throw new IOException("组件被占用，无法更新：" + dst);
        }

        // 残留的导出宿主/构建器会把新组件锁住，也会让博途连接卡死，替换失败时清掉它们
        static void KillStaleComponents()
        {
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    string n = "";
                    try { n = p.ProcessName; } catch { }
                    if (n.StartsWith("TIAVersionHost", StringComparison.OrdinalIgnoreCase) ||
                        n.StartsWith("TIAProjectBuilder", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("TiaGuiFix", StringComparison.OrdinalIgnoreCase))
                    {
                        try { p.Kill(); p.WaitForExit(3000); Program.Log("清理占用进程 " + n + " pid=" + p.Id); }
                        catch { }
                    }
                    try { p.Dispose(); } catch { }
                }
            }
            catch { }
        }

        string EnsureTools()
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TIAVersionConverter", "tools");
                Directory.CreateDirectory(dir);
                Assembly asm = Assembly.GetExecutingAssembly();
                // 嵌进来的宿主按版本各一份，名字不固定，按资源名全放出来
                foreach (string res in asm.GetManifestResourceNames())
                {
                    if (!res.StartsWith("TIAVersionHost", StringComparison.OrdinalIgnoreCase) &&
                        !res.StartsWith("TIAProjectBuilder", StringComparison.OrdinalIgnoreCase) &&
                        !res.Equals("TiaGuiFix.exe", StringComparison.OrdinalIgnoreCase)) continue;
                    string n = res;
                    string dst = Path.Combine(dir, n);
                    using (Stream s = asm.GetManifestResourceStream(n))
                    {
                        if (s == null) continue;
                        byte[] buf = new byte[s.Length];
                        int off = 0;
                        while (off < buf.Length)
                        {
                            int r = s.Read(buf, off, buf.Length - off);
                            if (r <= 0) break;
                            off += r;
                        }
                        // 按内容比对，长度相同但内容不同也要换掉，避免升级后还用着旧组件
                        bool same = false;
                        if (File.Exists(dst) && new FileInfo(dst).Length == off)
                        {
                            try { same = SameBytes(dst, buf); } catch { same = false; }
                        }
                        if (same) continue;
                        try
                        {
                            ReleaseComponent(dst, buf);
                            Program.Log("释放组件 " + n);
                        }
                        catch (Exception ex) { Program.TryLog(new Exception("释放组件失败 " + n, ex)); }
                    }
                }
                return dir;
            }
            catch (Exception ex)
            {
                Program.TryLog(new Exception("EnsureTools failed", ex));
                return null;
            }
        }

        // 上次 env 的结果存一份：下次启动先拿它铺界面，真实检测在后台慢慢跑
        static string EnvCachePath
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TIAVersionConverter");
                try { Directory.CreateDirectory(dir); } catch { }
                return Path.Combine(dir, "env.cache.json");
            }
        }

        static string ReadEnvCache()
        {
            try
            {
                string p = EnvCachePath;
                if (!File.Exists(p)) return null;
                string s = File.ReadAllText(p, Encoding.UTF8);
                return s.Length > 2 ? s : null;
            }
            catch { return null; }
        }

        static void WriteEnvCache(string json)
        {
            try { File.WriteAllText(EnvCachePath, json, Encoding.UTF8); } catch { }
        }

        // ───────────────────────────────────────────── 工程与版本
        void BrowseProject()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "选择 TIA 工程";
                d.Filter = "TIA 工程 (*.ap15~*.ap21, *.ap21_1)|*.ap15;*.ap16;*.ap17;*.ap18;*.ap19;*.ap20;*.ap21;*.ap21_1|所有文件 (*.*)|*.*";
                if (!string.IsNullOrEmpty(projectPath))
                {
                    try { d.InitialDirectory = Path.GetDirectoryName(projectPath); }
                    catch { }
                }
                if (d.ShowDialog(this) == DialogResult.OK) SetProject(d.FileName);
            }
        }

        void BrowseOutDir()
        {
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = "选择输出目录（生成的整套工程放在这里）";
                if (Directory.Exists(outDir)) d.SelectedPath = outDir;
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    outDir = d.SelectedPath;
                    txtOut.Text = outDir;
                }
            }
        }

        // 默认输出目录取工程文件夹的上一层：产物不能放在工程文件夹里面，
        // 否则下次转换会把上次的结果当成工程内容一起拷走，越拷越深。
        static string DefaultOutDir(string apPath)
        {
            string projDir = Path.GetDirectoryName(apPath);
            if (string.IsNullOrEmpty(projDir)) return "";
            string parent = Path.GetDirectoryName(projDir);
            if (string.IsNullOrEmpty(parent) || parent.Length <= 3) return projDir;
            return parent;
        }

        // 输出目录落在工程文件夹里面时挪到上一层，和内核的规则保持一致
        static string SafeOutDir(string outDir, string apPath)
        {
            if (string.IsNullOrEmpty(outDir)) return outDir;
            string projDir = Path.GetDirectoryName(apPath);
            if (string.IsNullOrEmpty(projDir)) return outDir;
            projDir = projDir.TrimEnd('\\');
            string o = outDir.TrimEnd('\\');
            if (o.Equals(projDir, StringComparison.OrdinalIgnoreCase) ||
                o.StartsWith(projDir + "\\", StringComparison.OrdinalIgnoreCase))
            {
                string up = Path.GetDirectoryName(projDir);
                return string.IsNullOrEmpty(up) ? outDir : up;
            }
            return outDir;
        }

        static readonly Regex ApExt = new Regex(@"\.ap\d+(_\d+)?$", RegexOptions.IgnoreCase);

        void OnDragEnter(object s, DragEventArgs e)
        {
            if (busy) { e.Effect = DragDropEffects.None; return; }
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.None; return; }
            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            e.Effect = (files.Length > 0 && ResolveProjectFile(files[0]) != null) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        void OnDragDrop(object s, DragEventArgs e)
        {
            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files.Length == 0) return;
            string p = ResolveProjectFile(files[0]);
            if (p != null) SetProject(p);
        }

        // 允许把工程文件夹直接拖进来：挑第一个 .apXX
        static string ResolveProjectFile(string path)
        {
            try
            {
                if (File.Exists(path)) return ApExt.IsMatch(path) ? path : null;
                if (Directory.Exists(path))
                {
                    string[] hits = Directory.GetFiles(path, "*.ap*");
                    foreach (string h in hits) if (ApExt.IsMatch(h)) return h;
                }
            }
            catch { }
            return null;
        }

        void SetProject(string path)
        {
            if (busy || string.IsNullOrEmpty(path)) return;
            if (!File.Exists(path))
            {
                SetStatus("工程文件不存在", true);
                return;
            }
            if (!ApExt.IsMatch(path))
            {
                SetStatus("不是 TIA 工程文件（.ap15 ~ .ap21，V21.1 为 .ap21_1）", true);
                return;
            }
            projectPath = path;
            txtProject.Text = path;
            if (string.IsNullOrEmpty(outDir))
            {
                outDir = DefaultOutDir(path);
                txtOut.Text = outDir;
            }
            if (!ready)
            {
                // 内核还没释放完：只记路径，等启动探测就绪后统一补读方案
                SetStatus("正在准备转换组件…", false);
                return;
            }
            LoadPlan();
        }

        void LoadPlan()
        {
            lblSource.Text = "…";
            lblDirection.Text = "";
            cboTarget.Items.Clear();
            cboTarget.Enabled = false;
            btnStart.Enabled = false;
            SetStatus("正在读取工程…", false);

            string path = projectPath;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string o, e;
                string args = "plan \"" + path + "\"";
                if (!string.IsNullOrEmpty(hostPath)) args += " --host \"" + hostPath + "\"";
                int code = RunTool(args, 120000, out o, out e);
                BeginInvoke(new Action(delegate { ApplyPlan(path, o, e, code); }));
            });
        }

        void ApplyPlan(string path, string json, string err, int code)
        {
            if (path != projectPath) return;
            if (code != 0 || string.IsNullOrEmpty(json))
            {
                lblSource.Text = "—";
                SetStatus(FirstLine(err) ?? "读取工程失败", true);
                return;
            }

            Dictionary<string, object> plan = JsonObject(json);
            if (plan == null)
            {
                SetStatus("读取工程失败：返回内容无法解析", true);
                return;
            }

            string src = NormalizeVersion(Str(plan, "sourceVersion"));
            lblSource.Text = src.Length == 0 ? "—" : src;

            List<string> all = new List<string>();
            targetValues.Clear();
            targetReady.Clear();
            targetReason.Clear();
            object[] opts = JsonArray(plan, "targetOptions");
            if (opts != null)
            {
                foreach (object it in opts)
                {
                    Dictionary<string, object> o = it as Dictionary<string, object>;
                    if (o == null) continue;
                    string ver = Str(o, "version");
                    string label = Str(o, "label");
                    if (string.IsNullOrEmpty(label)) label = ver;
                    if (string.IsNullOrEmpty(ver)) continue;
                    // 同一显示名不重复入列；V21 与 V21.1 是两个不同的版本，各自保留
                    if (targetValues.ContainsKey(label)) continue;
                    bool isReady = o.ContainsKey("ready") && o["ready"] is bool && (bool)o["ready"];
                    targetValues[label] = ver;
                    targetReady[label] = isReady;
                    targetReason[label] = Str(o, "reason") ?? "";
                    all.Add(label);
                }
            }

            object[] blockers = JsonArray(plan, "blockers");
            if (blockers != null && blockers.Length > 0)
            {
                SetStatus("无法转换：" + ShortStatus(Convert.ToString(blockers[0])), true);
                return;
            }

            if (all.Count == 0)
            {
                SetStatus("本机没有可用的目标版本（需安装对应版本博途）", true);
                return;
            }

            allTargets.Clear();
            allTargets.AddRange(all);
            lastRecommended = Str(plan, "recommended") ?? "";
            BuildTargetItems(lastRecommended);

            string nm = Str(plan, "name");
            if (btnStart.Enabled) SetStatus("就绪　" + (nm != null ? nm : Path.GetFileName(path)), false);
        }

        // BuildTargetItems 按下拉该显示哪些版本重建选项：
        // 能执行的一定列；同大版本里没装的那一档也列（V21 与 V21.1 不能合并成一个）；
        // 其余没装的版本不塞进来，免得下拉全是灰条。
        void BuildTargetItems(string rec)
        {
            cboTarget.Items.Clear();
            foreach (string v in allTargets)
            {
                bool ok = targetReady.ContainsKey(v) && targetReady[v];
                if (!ok && installedList.Count > 0 && !SameMajorInstalled(v)) continue;
                cboTarget.Items.Add(v);
            }
            cboTarget.Enabled = cboTarget.Items.Count > 0;

            int idx = -1;
            if (!string.IsNullOrEmpty(rec))
            {
                for (int i = 0; i < cboTarget.Items.Count; i++)
                {
                    string k = cboTarget.Items[i] as string;
                    if (TargetValue(k) == rec && targetReady.ContainsKey(k) && targetReady[k]) { idx = i; break; }
                }
            }
            if (idx < 0)
            {
                for (int i = 0; i < cboTarget.Items.Count; i++)
                {
                    string k = cboTarget.Items[i] as string;
                    if (targetReady.ContainsKey(k) && targetReady[k]) { idx = i; break; }
                }
            }
            if (cboTarget.Items.Count > 0) cboTarget.SelectedIndex = idx >= 0 ? idx : 0;

            UpdateDirection();
            UpdateStartState();
        }

        // OnDrawTarget 未安装的版本用灰字显示，跟可用版本区分开
        void OnDrawTarget(object sender, DrawItemEventArgs e)
        {
            e.DrawBackground();
            if (e.Index < 0) return;
            string label = cboTarget.Items[e.Index] as string;
            bool ok = label != null && targetReady.ContainsKey(label) && targetReady[label];
            Color fore = ok ? C_TEXT : SystemColors.GrayText;
            Rectangle r = new Rectangle(e.Bounds.X + 2, e.Bounds.Y, e.Bounds.Width - 2, e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, label, cboTarget.Font, r, fore, TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            e.DrawFocusRectangle();
        }

        // UpdateStartState 目标版本不可用时禁用“开始转换”，并在状态栏说明原因
        void UpdateStartState()
        {
            if (busy)
            {
                btnStart.Enabled = true; // 忙碌时这个按钮是“停止转换”
                return;
            }
            string label = cboTarget.SelectedItem as string;
            bool ok = ready && !string.IsNullOrEmpty(projectPath) && label != null
                && targetReady.ContainsKey(label) && targetReady[label];
            btnStart.Enabled = ok;
            if (label != null && !ok)
            {
                string why;
                if (targetReason.TryGetValue(label, out why) && !string.IsNullOrEmpty(why)) SetStatus(why, true);
            }
        }

        // SameMajorInstalled 本机是否装有同一大版本的博途（V21.1 算 V21 这一档）
        bool SameMajorInstalled(string label)
        {
            int v = ParseVer(label) / 100;
            if (v == 0) return false;
            foreach (string s in installedList)
            {
                if (ParseVer(s) / 100 == v) return true;
            }
            return false;
        }

        void UpdateDirection()
        {
            string src = lblSource.Text;
            string tgt = cboTarget.SelectedItem as string;
            if (string.IsNullOrEmpty(tgt) || src == "—" || src.Length < 2)
            {
                lblDirection.Text = "";
                return;
            }
            int a = ParseVer(src), b = ParseVer(tgt);
            if (a == 0 || b == 0) { lblDirection.Text = ""; return; }
            if (b < a) lblDirection.Text = "降版";
            else if (b > a) lblDirection.Text = "升版";
            else lblDirection.Text = "同版本重建";
        }

        // TargetValue 下拉显示名 → 内核用的规范版本号
        string TargetValue(string label)
        {
            if (string.IsNullOrEmpty(label)) return "";
            string v;
            return targetValues.TryGetValue(label, out v) && !string.IsNullOrEmpty(v) ? v : label;
        }

        // ParseVer 版本号带次版本一起比较：V21.1 → 2101，V21 → 2100
        static int ParseVer(string v)
        {
            if (string.IsNullOrEmpty(v)) return 0;
            Match m = Regex.Match(v, @"(\d+)(?:\.(\d+))?");
            if (!m.Success) return 0;
            int major, minor = 0;
            int.TryParse(m.Groups[1].Value, out major);
            if (m.Groups[2].Success) int.TryParse(m.Groups[2].Value, out minor);
            return major * 100 + minor;
        }

        static int ParseMajor(string v)
        {
            Match m = Regex.Match(v ?? "", @"\d+");
            int n;
            return m.Success && int.TryParse(m.Value, out n) ? n : 0;
        }

        static string NormalizeVersion(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            Match m = Regex.Match(v, @"V\d+(?:\.\d+)?", RegexOptions.IgnoreCase);
            return m.Success ? m.Value.ToUpperInvariant() : v;
        }

        // ───────────────────────────────────────────── 转换
        // 一键把当前用户加进『Siemens TIA Openness』组。返回 true 表示可以继续转换。
        bool EnsureOpennessAccess()
        {
            if (opennessOk) return true;

            if (waitRelog)
            {
                MessageBox.Show(this,
                    "Openness 授权已经配置好，但 Windows 要重新登录才把组身份发给进程。\n\n请注销（或重启）后重新打开本程序。",
                    "Openness 授权", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            DialogResult r = MessageBox.Show(this,
                "当前 Windows 用户不在『Siemens TIA Openness』组，博途会拒绝转换。\n\n" +
                "是否现在自动配置？需要管理员确认一次，配置完成后注销重新登录即可长期使用。",
                "Openness 授权", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (r != DialogResult.Yes) return false;

            Cursor = Cursors.WaitCursor;
            int code = OpennessSetup.Configure();
            Cursor = Cursors.Default;

            if (code == 0)
            {
                waitRelog = true;
                SetStatus("Openness 授权已配置，请注销重新登录", false);
                MessageBox.Show(this,
                    "已把当前用户加入『Siemens TIA Openness』组。\n\n" +
                    "Windows 要求重新登录才生效：请注销（或重启）后重新打开本程序。之后直接点『开始转换』即可。",
                    "Openness 授权", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            string why;
            switch (code)
            {
                case 3: why = "本机没有『Siemens TIA Openness』组：博途安装时未包含 Openness 组件。"; break;
                case 6: why = "已取消管理员确认，授权未配置。"; break;
                case 4: why = "加组没有成功，可能当前账户无权修改本地用户组。"; break;
                default: why = "配置未完成（代码 " + code + "）。"; break;
            }
            SetStatus(why, true);
            return false;
        }

        void StartConvert()
        {
            if (busy) return;
            if (string.IsNullOrEmpty(projectPath) || !File.Exists(projectPath))
            {
                SetStatus("请先选择工程文件", true);
                return;
            }
            string targetLabel = cboTarget.SelectedItem as string;
            string target = TargetValue(targetLabel);
            if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(targetLabel))
            {
                SetStatus("请选择目标版本", true);
                return;
            }
            // 本机没装这个版本（比如只装了 V21.1 却选了 V21）就别往下走
            if (targetReady.ContainsKey(targetLabel) && !targetReady[targetLabel])
            {
                string why;
                SetStatus(targetReason.TryGetValue(targetLabel, out why) && !string.IsNullOrEmpty(why)
                    ? why : "本机未安装 TIA Portal " + targetLabel + "，无法用它重建工程", true);
                return;
            }
            if (string.IsNullOrEmpty(outDir)) outDir = DefaultOutDir(projectPath);
            // 用户手选到工程文件夹里面时，同样挪到上一层，界面显示同步
            outDir = SafeOutDir(outDir, projectPath);
            try { Directory.CreateDirectory(outDir); }
            catch (Exception ex) { SetStatus("输出目录不可用：" + ex.Message, true); return; }
            // 输出目录必须真正生效：目录被挪到工程文件夹外之后，界面上的路径也要跟着改
            if (txtOut.Text.Trim() != outDir) txtOut.Text = outDir;

            if (!EnsureOpennessAccess()) return;

            SetStatus("转换中　" + Path.GetFileName(projectPath) + " → " + targetLabel, false);
            stopRequested = false;
            lastErrLine = "";
            stdoutBuf.Length = 0;
            prog.Value = 0;
            lblStage.Text = "";
            lastResultDir = "";
            btnOpenOut.Enabled = false;
            pendingOp = "convert";
            SetBusy(true);
            startedAt = DateTime.Now;
            clock.Start();

            StringBuilder args = new StringBuilder();
            args.Append("convert \"").Append(projectPath).Append("\"");
            args.Append(" --target ").Append(target);
            args.Append(" --out \"").Append(outDir).Append("\"");
            if (!string.IsNullOrEmpty(hostPath)) args.Append(" --host \"").Append(hostPath).Append("\"");
            args.Append(" --json");
            // 调试开关：需要保留中间目录（导出/改写后的 XML）时设 TIA_KEEP_TEMP=1
            if (Environment.GetEnvironmentVariable("TIA_KEEP_TEMP") == "1") args.Append(" --keep");

            ProcessStartInfo psi = new ProcessStartInfo(toolPath, args.ToString());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = Path.GetDirectoryName(toolPath);

            proc = new Process();
            proc.StartInfo = psi;
            proc.EnableRaisingEvents = true;
            proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data != null) lock (stdoutBuf) stdoutBuf.AppendLine(e.Data);
            };
            proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                string line = e.Data;
                PostUi(delegate { OnProgressLine(line); });
            };
            proc.Exited += delegate
            {
                try { proc.WaitForExit(); }
                catch { }
                string op = pendingOp;
                PostUi(delegate { if (op == "hmi") FinishHmi(); else FinishConvert(); });
            };

            try
            {
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                guard.Start();          // 边转边看有没有授权窗
            }
            catch (Exception ex)
            {
                AppendLog("无法启动转换内核：" + ex.Message);
                SetBusy(false);
                SetStatus("启动失败", true);
            }
        }

        // ───────────────────────────────────────────── 屏转换（降版屏变量补导 + 编译）
        // FindHmiTarget 屏转换要处理的目标工程：优先上一次转换的输出；其次当前选的工程（旁边带 *_屏变量源）；
        // 都没有就弹框让用户选降版后的工程。
        string FindHmiTarget()
        {
            string ap = null;
            if (!string.IsNullOrEmpty(lastResultDir) && Directory.Exists(lastResultDir))
                ap = ResolveProjectFile(lastResultDir);
            if (ap == null && !string.IsNullOrEmpty(projectPath) && File.Exists(projectPath) && HmiSourceOf(projectPath) != null)
                ap = projectPath;
            if (ap != null && HmiSourceOf(ap) == null) ap = null;
            if (ap == null)
            {
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Title = "选择降版后的目标工程（屏转换）";
                    d.Filter = "TIA 工程 (*.ap15~*.ap21, *.ap21_1)|*.ap15;*.ap16;*.ap17;*.ap18;*.ap19;*.ap20;*.ap21;*.ap21_1|所有文件 (*.*)|*.*";
                    try
                    {
                        if (!string.IsNullOrEmpty(lastResultDir) && Directory.Exists(lastResultDir)) d.InitialDirectory = lastResultDir;
                        else if (!string.IsNullOrEmpty(outDir) && Directory.Exists(outDir)) d.InitialDirectory = outDir;
                        else if (!string.IsNullOrEmpty(projectPath)) d.InitialDirectory = Path.GetDirectoryName(projectPath);
                    }
                    catch { }
                    if (d.ShowDialog(this) != DialogResult.OK) return null;
                    ap = d.FileName;
                }
            }
            if (ap != null && HmiSourceOf(ap) == null)
            {
                MessageBox.Show(this,
                    "这个工程旁边没有找到屏变量源（*_屏变量源 文件夹）。\n\n" +
                    "屏变量源是降版转换时自动另存的绝对寻址屏变量表：请先用本工具把这个工程降版转换一次，" +
                    "再点『屏转换』。\n\n工程：\n" + ap,
                    "屏转换", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }
            return ap;
        }

        // HmiSourceOf 屏变量源就在工程容器旁：<容器>_屏变量源\hmi；不存在返回 null
        static string HmiSourceOf(string apFile)
        {
            try
            {
                string projDir = Path.GetDirectoryName(apFile);
                string container = Path.GetDirectoryName(projDir);
                if (string.IsNullOrEmpty(container)) return null;
                string src = container.TrimEnd('\\') + "_屏变量源";
                return Directory.Exists(Path.Combine(src, "hmi")) ? src : null;
            }
            catch { return null; }
        }

        // ExtToTarget 后缀 → 版本：.ap18 → V18，.ap21_1 → V21.1
        static string ExtToTarget(string apFile)
        {
            string ext = (Path.GetExtension(apFile) ?? "").TrimStart('.').ToLowerInvariant();
            Match m = Regex.Match(ext, @"^ap(\d+)(?:_(\d+))?$");
            if (!m.Success) return "";
            return m.Groups[2].Success ? "V" + m.Groups[1].Value + "." + m.Groups[2].Value : "V" + m.Groups[1].Value;
        }

        void StartHmiConvert()
        {
            if (busy) return;
            if (toolPath == null) { SetStatus("转换内核缺失，无法运行", true); return; }
                if (!ready) { SetStatus("正在准备转换组件…", false); return; }
            string ap = FindHmiTarget();
            if (ap == null) return;
            string src = HmiSourceOf(ap);
            string target = ExtToTarget(ap);
            if (target == "") { SetStatus("认不出工程版本：" + Path.GetFileName(ap), true); return; }
            if (!EnsureOpennessAccess()) return;

            SetStatus("屏转换　" + Path.GetFileName(ap), false);
            stopRequested = false;
            lastErrLine = "";
            stdoutBuf.Length = 0;
            prog.Value = 0;
            lblStage.Text = "";
            pendingOp = "hmi";
            SetBusy(true);
            startedAt = DateTime.Now;
            clock.Start();

            StringBuilder args = new StringBuilder();
            args.Append("hmi --project \"").Append(ap).Append("\"");
            args.Append(" --xml \"").Append(src).Append("\"");
            args.Append(" --target ").Append(target);
            if (!string.IsNullOrEmpty(hostPath)) args.Append(" --host \"").Append(hostPath).Append("\"");
            args.Append(" --json");

            ProcessStartInfo psi = new ProcessStartInfo(toolPath, args.ToString());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;
            psi.WorkingDirectory = Path.GetDirectoryName(toolPath);

            proc = new Process();
            proc.StartInfo = psi;
            proc.EnableRaisingEvents = true;
            proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data != null) lock (stdoutBuf) stdoutBuf.AppendLine(e.Data);
            };
            proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                string line = e.Data;
                PostUi(delegate { OnProgressLine(line); });
            };
            proc.Exited += delegate
            {
                try { proc.WaitForExit(); }
                catch { }
                string op = pendingOp;
                PostUi(delegate { if (op == "hmi") FinishHmi(); else FinishConvert(); });
            };

            try
            {
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                guard.Start();
            }
            catch (Exception ex)
            {
                AppendLog("无法启动转换内核：" + ex.Message);
                SetBusy(false);
                SetStatus("启动失败", true);
            }
        }

        void FinishHmi()
        {
            int code = 0;
            try { code = proc.ExitCode; }
            catch { }
            clock.Stop();
            guard.Stop();
            pendingOp = "";
            SetBusy(false);

            string json;
            lock (stdoutBuf) json = stdoutBuf.ToString();

            if (code == 0)
            {
                Dictionary<string, object> res = JsonObject(json);
                prog.Value = 100;
                lblStage.Text = "屏转换完成";
                int devs = 0, imported = 0, failed = 0;
                try { if (res != null && res.ContainsKey("devices")) devs = Convert.ToInt32(res["devices"]); } catch { }
                try { if (res != null && res.ContainsKey("imported")) imported = Convert.ToInt32(res["imported"]); } catch { }
                try { if (res != null && res.ContainsKey("compileFailed")) failed = Convert.ToInt32(res["compileFailed"]); } catch { }

                StringBuilder sb = new StringBuilder();
                sb.Append("屏转换完成。\n\n已导入：").Append(devs).Append(" 台屏 / ").Append(imported).Append(" 个对象（变量表已保存进工程，压缩包已更新）。\n");
                object[] cs = JsonArray(res, "compile");
                if (cs != null && cs.Length > 0)
                {
                    sb.Append("\n编译结果：\n");
                    foreach (object o in cs)
                    {
                        Dictionary<string, object> c = o as Dictionary<string, object>;
                        if (c == null) continue;
                        sb.Append("  ").Append(Convert.ToString(c["name"])).Append("：").Append(Convert.ToString(c["state"]))
                          .Append("（错误 ").Append(Convert.ToString(c["errors"])).Append("，警告 ").Append(Convert.ToString(c["warnings"])).Append("）\n");
                        System.Collections.ArrayList msgs = c.ContainsKey("messages") ? c["messages"] as System.Collections.ArrayList : null;
                        if (msgs != null)
                        {
                            int k = 0;
                            foreach (object mm in msgs)
                            {
                                if (k++ >= 8) { sb.Append("      …\n"); break; }
                                sb.Append("      ").Append(Convert.ToString(mm)).Append("\n");
                            }
                        }
                    }
                }
                string text = sb.ToString();
                Program.Log("hmi ok " + text);
                SetStatus(string.Format("屏转换完成　{0} 台屏　{1} 个对象　{2}", devs, imported, failed > 0 ? ("编译有错：" + failed + " 个对象") : "编译通过"), failed > 0);
                if (text.Length > 4000) text = text.Substring(0, 4000) + "\n…（完整内容见 gui.log）";
                MessageBox.Show(this, text, "屏转换完成", MessageBoxButtons.OK, failed > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            else
            {
                lblStage.Text = stopRequested ? "已停止" : "屏转换失败";
                string msg = LastErrorLine();
                if (stopRequested) SetStatus("已停止", false);
                else
                {
                    Program.Log("hmi fail " + (msg ?? "未知错误"));
                    SetStatus(msg != null ? ("屏转换失败　" + ShortStatus(msg)) : "屏转换失败", true);
                    string why = msg != null ? msg : "屏转换失败，未取得原因。";
                    string logPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "TIAVersionConverter", "gui.log");
                    MessageBox.Show(this,
                        why + "\n\n详细日志：\n" + logPath,
                        "屏转换失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            stopRequested = false;
            try { proc.Dispose(); }
            catch { }
            proc = null;
        }

        void OnProgressLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            lastErrLine = line;
            Match m = Regex.Match(line, @"^\s*\[(\d+)/(\d+)\]");
            if (m.Success)
            {
                int n = int.Parse(m.Groups[1].Value);
                int total = int.Parse(m.Groups[2].Value);
                int pct = total > 0 ? (int)((n - 1) * 100.0 / total) : 0;
                prog.Value = Math.Min(96, Math.Max(prog.Value, pct));
                string text = line.Substring(line.IndexOf(']') + 1).Trim();
                lblStage.Text = n + "/" + total + "  " + Short(text);
            }
        }

        static string Short(string s)
        {
            if (s == null) return "";
            int i = s.IndexOf('（');
            if (i < 0) i = s.IndexOf('(');
            string t = i > 0 ? s.Substring(0, i) : s;
            return t.Length > 14 ? t.Substring(0, 14) + "…" : t;
        }

        void FinishConvert()
        {
            int code = 0;
            try { code = proc.ExitCode; }
            catch { }
            clock.Stop();
            guard.Stop();
            SetBusy(false);

            string json;
            lock (stdoutBuf) json = stdoutBuf.ToString();

            if (code == 0)
            {
                Dictionary<string, object> res = JsonObject(json);
                prog.Value = 100;
                lblStage.Text = "完成";

                string dir = Str(res, "dir");
                string proj = Str(res, "project");
                if (dir != null) lastResultDir = dir;
                else if (proj != null) lastResultDir = Path.GetDirectoryName(proj);

                TimeSpan el = DateTime.Now - startedAt;
                object blocks = res != null && res.ContainsKey("blocks") ? res["blocks"] : null;
                object size = res != null && res.ContainsKey("sizeMb") ? res["sizeMb"] : null;
                // 升版走的是“打开旧工程另存”，不逐个导入对象，工程量没有意义，别显示 0 误导人
                bool fast = res != null && res.ContainsKey("fast") && res["fast"] is bool && (bool)res["fast"];

                btnOpenOut.Enabled = Directory.Exists(lastResultDir);
                SetStatus(string.Format("完成　{0}　{1}　{2}　用时 {3:00}:{4:00}",
                    (Path.GetFileName(dir) ?? ""),
                    fast ? "整套工程" : ("对象 " + (blocks == null ? "—" : Convert.ToString(blocks))),
                    size == null ? "—" : (Convert.ToDouble(size)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
                    (int)el.TotalMinutes, el.Seconds), false);

                // 转换结束后弹一个完成提示：版本方向、结果、用时、输出位置一眼看全
                string srcLabel = lblSource == null ? "" : (lblSource.Text ?? "");
                string tgtLabel = (cboTarget.SelectedItem as string) ?? "";
                string hmiSource = Str(res, "hmiSource");
                bool guiRuntime = res != null && res.ContainsKey("guiRuntime") && res["guiRuntime"] is bool && (bool)res["guiRuntime"];
                int hmiN = 0;
                try { if (res != null && res.ContainsKey("hmiDevices")) hmiN = Convert.ToInt32(res["hmiDevices"]); } catch { }
                string tailNote;
                if (fast) tailNote = "";
                else if (hmiN > 0 && !string.IsNullOrEmpty(hmiSource))
                    tailNote = "\n\n含 " + hmiN + " 台屏：硬件组态、PLC 程序、屏画面、屏变量表已自动迁移。\n" +
                               (guiRuntime
                                    ? "起始画面与运行语言已自动写入并保存，PLC 与屏编译校验全部 0 错误。"
                                    : "屏运行设置本次未通过 GUI 写入，请查看转换日志确认。");
                else
                    tailNote = "\n\n硬件组态、PLC 程序与屏画面随工程迁移。";
                MessageBox.Show(this,
                    "转换完成。\n\n" +
                    (srcLabel != "" && tgtLabel != "" ? (srcLabel + "  →  " + tgtLabel + "　") : "") +
                    (fast ? "整套工程" : ("对象 " + (blocks == null ? "—" : Convert.ToString(blocks)))) +
                    "　" + (size == null ? "" : (Convert.ToDouble(size)).ToString("0.0", CultureInfo.InvariantCulture) + " MB") +
                    "　用时 " + string.Format("{0:00}:{1:00}", (int)el.TotalMinutes, el.Seconds) +
                    tailNote +
                    (lastResultDir == null ? "" : "\n\n输出目录：\n" + lastResultDir),
                    "转换完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                lblStage.Text = stopRequested ? "已停止" : "失败";
                string msg = LastErrorLine();
                if (stopRequested) SetStatus("已停止", false);
                else
                {
                    // 界面只放一行短句，完整原因写进 gui.log，排错时用得上
                    Program.Log("fail " + (msg ?? "未知错误"));
                    SetStatus(msg != null ? ("失败　" + ShortStatus(msg)) : "转换失败", true);
                    // 失败原因通常很长（博途的英文异常），弹窗给全文，用户能选中复制
                    string why = msg != null ? msg : "转换失败，未取得原因。";
                    string logPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "TIAVersionConverter", "gui.log");
                    MessageBox.Show(this,
                        why + "\n\n详细日志：\n" + logPath,
                        "转换失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            stopRequested = false;

            try { proc.Dispose(); }
            catch { }
            proc = null;
        }

        string LastErrorLine()
        {
            // 内核最后一行 stderr 就是失败原因（前面是进度）
            string s = (lastErrLine ?? "").Trim();
            return s.Length > 0 ? s.Replace("错误：", "") : null;
        }

        static string ShortStatus(string s)
        {
            if (s == null) return "";
            s = s.Replace("\r", "").Replace("\n", " ").Trim();
            return s.Length > 60 ? s.Substring(0, 60) + "…" : s;
        }

        void StopConvert()
        {
            if (proc == null) return;
            stopRequested = true;
            guard.Stop();
            SetStatus("正在停止…", false);
            try
            {
                Process.Start(new ProcessStartInfo("taskkill", "/PID " + proc.Id + " /T /F")
                { UseShellExecute = false, CreateNoWindow = true });
            }
            catch { }
        }

        void SetBusy(bool on)
        {
            busy = on;
            btnStart.Text = on ? "停止转换" : "开始转换";
            btnHmi.Enabled = !on;
            btnBrowseProject.Enabled = !on;
            btnBrowseOut.Enabled = !on;
            cboTarget.Enabled = !on && cboTarget.Items.Count > 0;
            txtProject.ReadOnly = on;
            txtOut.ReadOnly = on;
            Cursor = on ? Cursors.AppStarting : Cursors.Default;
            if (!on) UpdateStartState();
        }

        void SetStatus(string text, bool error)
        {
            lblEnv.Text = text;
            lblEnv.ForeColor = error ? C_DANGER : C_MUTED;
        }

        // PostUi：后台进程回调统一切回界面线程；窗体关闭过程中 BeginInvoke 失败不再抛到后台线程。
        void PostUi(Action action)
        {
            try
            {
                if (action == null || IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(delegate
                {
                    try { action(); }
                    catch (Exception ex) { try { Program.Log("ui callback err " + ex); } catch { } }
                }));
            }
            catch (Exception ex)
            {
                try { Program.Log("ui post err " + ex.Message); } catch { }
            }
        }

        void AppendLog(string line)
        {
            // 界面不设日志区，信息只走状态栏
            if (!string.IsNullOrEmpty(line)) SetStatus(ShortStatus(line), false);
        }

        void OpenFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try { Process.Start("explorer.exe", "\"" + dir + "\""); }
            catch { }
        }

        // ───────────────────────────────────────────── 内核进程
        int RunTool(string args, int timeoutMs, out string stdout, out string stderr)
        {
            stdout = "";
            stderr = "";
            if (string.IsNullOrEmpty(toolPath))
            {
                stderr = "转换组件尚未就绪";
                return -1;
            }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(toolPath, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                psi.WorkingDirectory = Path.GetDirectoryName(toolPath);
                using (Process p = Process.Start(psi))
                {
                    // 两个流必须同时异步读，否则一边写满 4KB 管道就会互相等死
                    StringBuilder so = new StringBuilder();
                    StringBuilder se = new StringBuilder();
                    p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (so) so.AppendLine(e.Data);
                    };
                    p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                    {
                        if (e.Data != null) lock (se) se.AppendLine(e.Data);
                    };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        try { p.Kill(); } catch { }
                        lock (se) stderr = "读取超时";
                        return 3;
                    }
                    // 无参 WaitForExit 会把异步读取的回调全部冲干净
                    p.WaitForExit();
                    lock (so) stdout = so.ToString();
                    lock (se) stderr = se.ToString();
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                stderr = ex.Message;
                return 3;
            }
        }

        // ───────────────────────────────────────────── JSON 小工具（不引入第三方库）
        static Dictionary<string, object> JsonObject(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try { return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(s); }
            catch { return null; }
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            return Convert.ToString(d[key]);
        }

        static string JsonString(string json, string key)
        {
            Dictionary<string, object> d = JsonObject(json);
            return Str(d, key);
        }

        static object[] JsonArray(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            System.Collections.ArrayList al = d[key] as System.Collections.ArrayList;
            if (al != null) return al.ToArray();
            return d[key] as object[];
        }

        static List<string> JsonList(string json, string arrayKey, string field)
        {
            List<string> list = new List<string>();
            object[] arr = JsonArray(JsonObject(json), arrayKey);
            if (arr == null) return list;
            foreach (object it in arr)
            {
                Dictionary<string, object> o = it as Dictionary<string, object>;
                if (o != null && o.ContainsKey(field))
                    list.Add(Convert.ToString(o[field]));
            }
            return list;
        }

        static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            foreach (string l in s.Split('\n'))
            {
                string t = l.Trim();
                if (t.Length > 0) return t.Replace("错误：", "");
            }
            return null;
        }
    }
}
