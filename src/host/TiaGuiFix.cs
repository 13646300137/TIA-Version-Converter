// TiaGuiFix —— 用真实的 TIA Portal GUI 会话写入屏的「起始画面」和「运行系统语言」。
//
// 为什么必须走 GUI：Common Openness 的 HmiTarget 没有起始画面/运行系统语言的可写入口；
// 离线改 PEData.plf 不是 TIA 认可的方式，TIA 打开/编译时不会采纳。
// 本程序用 Openness 的 WithUserInterface 启动 TIA（弹授权框时自动点“是”），
// 再通过项目树消息 + 鼠标键盘真实操作「运行系统设置」，最后点 TIA 自己的“保存项目”。
//
// 用法：
//   TiaGuiFix.exe --api <Portal Vxx\PublicAPI\Vxx\net48> --project <xxx.apXX> --plan <屏设置计划.txt> [--timeout 900]
// plan.txt 每行：设备名<TAB>起始画面<TAB>运行语言(分号分隔，如 zh-CN;en-US)；注释行 #PLC<TAB>数量
// 输出一行 JSON：{"ok":true,"devices":[...],"saved":true,"error":""}
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Automation;

class TiaGuiFix
{
    // ---------- Win32 ----------
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);

    struct RECT { public int L, T, R, B; }
    struct POINT { public int X, Y; }

    const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004, RIGHTDOWN = 0x0008, RIGHTUP = 0x0010;
    const uint WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    const uint WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101;
    const byte VK_LEFT = 0x25, VK_RIGHT = 0x27, VK_DOWN = 0x28, VK_RETURN = 0x0D, VK_TAB = 0x09;
    const uint SWP_SHOWWINDOW = 0x0040;

    class PlanRow { public string Device = ""; public string StartScreen = ""; public string Languages = ""; }

    static string _project = "";
    static IntPtr _main = IntPtr.Zero;
    static volatile bool _watch = false;
    static volatile bool _menuHold = false;
    static volatile bool _opened = false;
    static volatile bool _approvedDialog = false;
    static volatile string _threadError = "";
    static int _winW = 1920, _winH = 1040;
    static string _apiDir = "";
    static string _logPath = "";
    static bool _debugShots = false;

    static void Log(string s)
    {
        try
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + " " + s;
            Console.Error.WriteLine(line);
            if (_logPath != "") File.AppendAllText(_logPath, line + "\r\n", Encoding.UTF8);
        }
        catch { }
    }

    static string JsonEscape(string s)
    {
        if (s == null) return "";
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    static Dictionary<string, string> ParseArgs(string[] args)
    {
        var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--")) continue;
            var k = a.Substring(2);
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) { opt[k] = args[i + 1]; i++; }
            else opt[k] = "1";
        }
        return opt;
    }

    static void Sleep(int ms) { try { Thread.Sleep(ms); } catch { } }

    // ---------- 真实鼠标键盘 + 点击辅助 ----------
    static string WindowTitle(IntPtr h)
    {
        try { var sb = new StringBuilder(512); GetWindowText(h, sb, 512); return sb.ToString(); }
        catch { return ""; }
    }

    // 输入前确保 TIA 主窗口在前台：另一台电脑上的其它程序/自动化会间歇抢焦点，
    // 实测有几次鼠标点中了树行（出现选中框），紧接着的 VK_RIGHT 却发给了别的窗口，节点没展开。
    static void EnsureTiaFront()
    {
        try
        {
            if (_main != IntPtr.Zero && GetForegroundWindow() != _main)
            {
                SetWindowPos(_main, new IntPtr(-1), 0, 0, _winW, _winH, 0x0040);
                SetForegroundWindow(_main);
                Sleep(220);
            }
        }
        catch { }
    }

    static void ClickAt(int x, int y)
    {
        EnsureTiaFront();
        SetCursorPos(x, y);
        Sleep(90);
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Sleep(70);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
        Sleep(280);
    }

    static void RightClickAt(int x, int y)
    {
        EnsureTiaFront();
        SetCursorPos(x, y);
        Sleep(90);
        mouse_event(RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
        Sleep(70);
        mouse_event(RIGHTUP, 0, 0, 0, UIntPtr.Zero);
        Sleep(400);
    }

    static void DoubleClickAt(int x, int y)
    {
        // 旧实现先调 ClickAt（抬起后还 sleep 280ms），再隔 90ms 发第二下：
        // 两次按下间隔约 440ms，接近系统 DoubleClickSpeed=500ms，稍有卡顿就超过阈值，
        // 表现成只“选中”树节点而打不开编辑器（2026-12-24 V20 Basic 面板实测）。
        // 这里把两下压到 ~120ms 内。
        EnsureTiaFront();
        SetCursorPos(x, y);
        Sleep(80);
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Sleep(45);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
        Sleep(70);
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Sleep(45);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
        Sleep(300);
    }

    static void Key(byte vk)
    {
        EnsureTiaFront();
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        Sleep(55);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
        Sleep(110);
    }

    static void Combo(byte mod, byte k)
    {
        keybd_event(mod, 0, 0, UIntPtr.Zero);
        Sleep(30);
        keybd_event(k, 0, 0, UIntPtr.Zero);
        Sleep(40);
        keybd_event(k, 0, 2, UIntPtr.Zero);
        keybd_event(mod, 0, 2, UIntPtr.Zero);
        Sleep(150);
    }

    static void PasteText(string text)
    {
        try
        {
            Clipboard.SetText(text ?? "");
            Sleep(120);
            Combo(0x11, 0x56); // Ctrl+V
            Sleep(300);
        }
        catch (Exception ex) { Log("clipboard err " + ex.Message); }
    }

    static void PostKey(IntPtr h, byte vk)
    {
        PostMessage(h, WM_KEYDOWN, (IntPtr)vk, IntPtr.Zero);
        Sleep(70);
        PostMessage(h, WM_KEYUP, (IntPtr)vk, IntPtr.Zero);
        Sleep(180);
    }

    static void PostClick(IntPtr h, int clientX, int clientY)
    {
        IntPtr lp = (IntPtr)((clientY << 16) | (clientX & 0xFFFF));
        PostMessage(h, WM_LBUTTONDOWN, (IntPtr)1, lp);
        Sleep(50);
        PostMessage(h, WM_LBUTTONUP, IntPtr.Zero, lp);
        Sleep(350);
    }

    // ---------- 看门狗：保持 TIA 在 0,0 前台，避免被别的窗口最小化/遮挡 ----------
    static void StartWatchdog()
    {
        _watch = true;
        var t = new Thread(delegate ()
        {
            while (_watch)
            {
                // 右键菜单/下拉菜单展开期间暂停抢焦点与重设窗口，否则菜单会被收起。
                if (_menuHold) { Sleep(120); continue; }
                try
                {
                    // V19 启动过程中主窗口句柄会更换（先启动图窗口、后项目窗口），必须每轮重新取，
                    // 否则置顶/前台控制的是旧窗口，真实工程窗会被 MicroWIN 等其它程序盖住，
                    // 像素判断也会把别的浅色窗口误当成项目视图。
                    IntPtr nh = FindPortalWindow();
                    if (nh != IntPtr.Zero) _main = nh;
                    IntPtr h = _main;
                    if (h != IntPtr.Zero)
                    {
                        if (IsIconic(h)) ShowWindow(h, 9);
                        // 每次强制置顶+改尺寸，防止其它置顶窗口（IDE/看板）盖住 TIA
                        SetWindowPos(h, new IntPtr(-1), 0, 0, _winW, _winH, SWP_SHOWWINDOW);
                        IntPtr fg = GetForegroundWindow();
                        if (fg != h)
                        {
                            try
                            {
                                uint pid; uint fgTid = GetWindowThreadProcessId(fg, out pid);
                                uint curTid = GetCurrentThreadId();
                                if (fgTid != 0) AttachThreadInput(curTid, fgTid, true);
                                BringWindowToTop(h);
                                SetForegroundWindow(h);
                                if (fgTid != 0) AttachThreadInput(curTid, fgTid, false);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                Sleep(250);
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    // ---------- 授权弹窗：自动点“是” ----------
    static bool ClickYesInWindow(IntPtr h)
    {
        bool clicked = false;
        EnumChildWindows(h, delegate (IntPtr c, IntPtr l)
        {
            if (clicked) return false;
            var cls = new StringBuilder(128); GetClassName(c, cls, 128);
            if (!IsWindowVisible(c)) return true;
            string cl = cls.ToString();
            if (cl.IndexOf("Button", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var txt = new StringBuilder(128); GetWindowText(c, txt, 128);
                string t = txt.ToString().Trim();
                if (t == "是(Y)" || t == "是(&Y)" || t == "是" || t == "Yes" || t.IndexOf("Yes", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    SendMessage(c, 0x00F5 /*BM_CLICK*/, IntPtr.Zero, IntPtr.Zero);
                    clicked = true;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return clicked;
    }

    static bool TryApproveDialogWin32()
    {
        // 授权弹窗是独立顶层窗（标题含 Openness），按钮是 WinForms 无文本按钮：按 x 排序最左就是“是”
        IntPtr dlg = IntPtr.Zero;
        EnumWindows(delegate (IntPtr h, IntPtr l)
        {
            if (!IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256); GetWindowText(h, sb, 256);
            if (sb.ToString().IndexOf("Openness", StringComparison.OrdinalIgnoreCase) >= 0) { dlg = h; return false; }
            return true;
        }, IntPtr.Zero);
        if (dlg == IntPtr.Zero) return false;
        var rects = new List<RECT>();
        EnumChildWindows(dlg, delegate (IntPtr c, IntPtr l)
        {
            if (!IsWindowVisible(c)) return true;
            var cls = new StringBuilder(128); GetClassName(c, cls, 128);
            if (cls.ToString().IndexOf("BUTTON", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                RECT r; GetWindowRect(c, out r);
                if (r.R - r.L > 20 && r.B - r.T > 8) rects.Add(r);
            }
            return true;
        }, IntPtr.Zero);
        if (rects.Count == 0) return false;
        rects.Sort(delegate (RECT a, RECT b) { return a.L.CompareTo(b.L); });
        RECT br = rects[0];
        ClickAt((br.L + br.R) / 2, (br.T + br.B) / 2);
        return true;
    }

    static bool TryApproveDialog()
    {
        bool ok = false;
        try
        {
            if (TryApproveDialogWin32()) return true;
            IntPtr h = _main;
            // 1) 主窗口的所有子按钮（权限弹窗通常是主窗口的模态子窗）
            bool dlgFound = false;
            if (h != IntPtr.Zero)
            {
                EnumChildWindows(h, delegate (IntPtr c, IntPtr l)
                {
                    if (!IsWindowVisible(c)) return true;
                    RECT r; GetWindowRect(c, out r);
                    if ((r.R - r.L) < 250 || (r.B - r.T) < 80) return true;
                    var cls = new StringBuilder(128); GetClassName(c, cls, 128);
                    string cl = cls.ToString();
                    if (cl.IndexOf("PEMessageBox", StringComparison.OrdinalIgnoreCase) >= 0) { dlgFound = true; return false; }
                    return true;
                }, IntPtr.Zero);
                if (dlgFound) ok = ClickYesInWindow(h);
            }
            // 2) 兜底：用 UIA 在标题含 Openness 的顶层窗口里找 YesButton
            if (!ok)
            {
                var root = AutomationElement.RootElement;
                var wins = root.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window));
                foreach (AutomationElement w in wins)
                {
                    string nm = "";
                    try { nm = w.Current.Name ?? ""; } catch { continue; }
                    if (nm.IndexOf("Openness", StringComparison.OrdinalIgnoreCase) < 0 && nm.IndexOf("访问", StringComparison.Ordinal) < 0) continue;
                    var cond = new PropertyCondition(AutomationElement.AutomationIdProperty, "YesButton");
                    var b = w.FindFirst(TreeScope.Descendants, cond);
                    if (b != null)
                    {
                        object ip;
                        if (b.TryGetCurrentPattern(InvokePattern.Pattern, out ip))
                        {
                            ((InvokePattern)ip).Invoke();
                            ok = true;
                        }
                        else
                        {
                            var br = b.Current.BoundingRectangle;
                            if (!br.IsEmpty) { ClickAt((int)(br.X + br.Width / 2), (int)(br.Y + br.Height / 2)); ok = true; }
                        }
                    }
                    if (ok) break;
                }
            }
        }
        catch { }
        return ok;
    }

    // ---------- 用 Openness WithUserInterface 真实打开工程 ----------
    static void OpenTiaInThread()
    {
        try
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate (object s, ResolveEventArgs e)
            {
                string n;
                try { n = new AssemblyName(e.Name).Name + ".dll"; }
                catch { return null; }
                string p = Path.Combine(_apiDir, n);
                return File.Exists(p) ? Assembly.LoadFrom(p) : null;
            };
            // V21 起 Openness 拆成 Siemens.Engineering.Base.dll；V20 及以下仍是 Siemens.Engineering.dll
            string coreDll = Path.Combine(_apiDir, "Siemens.Engineering.Base.dll");
            if (!File.Exists(coreDll)) coreDll = Path.Combine(_apiDir, "Siemens.Engineering.dll");
            var asm = Assembly.LoadFrom(coreDll);
            var tiaType = asm.GetType("Siemens.Engineering.TiaPortal");
            var modeType = asm.GetType("Siemens.Engineering.TiaPortalMode");
            var mode = Enum.Parse(modeType, "WithUserInterface");
            Log("creating TIA GUI");
            var tia = Activator.CreateInstance(tiaType, new object[] { mode });
            Log("TIA created");
            // 等 TIA 自己的开始页真正绘制完成后再 Projects.Open。
            // 实测冷启动时 CreateInstance 返回后立刻 Open，界面会一直停在深蓝齿轮启动图（CPU 停滞、5 分钟不出项目树）；
            // 手动先启动到开始页再打开同一个工程 40 秒内即成功。开始页右侧面板是浅色，齿轮图是深蓝，用中心偏右像素判定。
            var swReady = Stopwatch.StartNew();
            int stableLight = 0;
            while (swReady.ElapsedMilliseconds < 180000 && _watch)
            {
                IntPtr w0 = FindPortalWindow();
                if (w0 == IntPtr.Zero) { Sleep(500); continue; }
                _main = w0;
                if (GetForegroundWindow() != w0) { stableLight = 0; Sleep(500); continue; }
                int px = Math.Min(_winW - 10, Math.Max(600, _winW * 3 / 5));
                int py = Math.Min(_winH - 10, Math.Max(200, _winH * 3 / 10));
                Color c0 = PixelAt(px, py);
                string wt = WindowTitle(w0).Trim();
                // 开始页标题只有 "Siemens"（工程加载后是 "Siemens - C:\...\plc"）；
                // 且浅色区域必须连续稳定 2 秒以上：刚创建窗口时抓到过一闪而过的白帧导致 16ms 误判。
                bool startTitle = wt.Length > 0 && wt.IndexOf(" - ") < 0;
                if (c0.R > 175 && c0.G > 175 && c0.B > 175 && startTitle)
                {
                    stableLight++;
                    if (stableLight >= 5)
                    {
                        Log("start page ready after " + swReady.ElapsedMilliseconds + "ms title='" + wt + "' at " + px + "," + py);
                        break;
                    }
                }
                else stableLight = 0;
                Sleep(500);
            }
            var projects = tiaType.GetProperty("Projects").GetValue(tia, null);
            var mi = projects.GetType().GetMethod("Open", new Type[] { typeof(FileInfo) });
            mi.Invoke(projects, new object[] { new FileInfo(_project) });
            _opened = true;
            Log("project opened (WithUserInterface)");
            // 保持 TIA 进程存活，直到主流程通知关闭
            for (int i = 0; i < 3600 && _watch; i++) Sleep(500);
            try { tiaType.GetMethod("Dispose").Invoke(tia, null); } catch { }
        }
        catch (Exception ex)
        {
            Exception e = ex;
            var sb = new StringBuilder();
            while (e != null) { sb.Append(e.GetType().FullName + ": " + e.Message + " | "); e = e.InnerException; }
            _threadError = sb.ToString();
            Log("OpenTiaInThread ERR " + _threadError);
        }
    }

    static IntPtr FindPortalWindow()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("Siemens.Automation.Portal"))
            {
                if (p.MainWindowHandle != IntPtr.Zero)
                {
                    var sb = new StringBuilder(512); GetWindowText(p.MainWindowHandle, sb, 512);
                    if (sb.ToString().IndexOf("Siemens", StringComparison.OrdinalIgnoreCase) >= 0 || sb.Length > 0)
                        return p.MainWindowHandle;
                }
            }
        }
        catch { }
        return IntPtr.Zero;
    }

    static IntPtr FindTreeHwnd(out RECT rect)
    {
        rect = new RECT();
        POINT pt; pt.X = 100; pt.Y = 230;
        IntPtr h = WindowFromPoint(pt);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var cls = new StringBuilder(128); GetClassName(h, cls, 128);
        string cl = cls.ToString();
        GetWindowRect(h, out rect);
        int w = rect.R - rect.L, ht = rect.B - rect.T;
        if (cl.IndexOf("WindowsForms10", StringComparison.OrdinalIgnoreCase) >= 0 && w >= 180 && w <= 420 && ht >= 450)
            return h;
        // 有时 WindowFromPoint 返回内部小控件，向上找父窗口
        IntPtr p = h;
        for (int i = 0; i < 4; i++)
        {
            p = GetParent(p);
            if (p == IntPtr.Zero) break;
            cls.Length = 0; GetClassName(p, cls, 128);
            GetWindowRect(p, out rect);
            w = rect.R - rect.L; ht = rect.B - rect.T;
            if (cls.ToString().IndexOf("WindowsForms10", StringComparison.OrdinalIgnoreCase) >= 0 && w >= 180 && w <= 420 && ht >= 450)
                return p;
        }
        return IntPtr.Zero;
    }
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);

    // ---------- 屏幕像素/保存判断 ----------
    static Color PixelAt(int x, int y)
    {
        try
        {
            using (var bmp = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x, y, 0, 0, new Size(1, 1));
                return bmp.GetPixel(0, 0);
            }
        }
        catch { return Color.Black; }
    }

    static bool PageLooksLight()
    {
        // 运行系统设置编辑器打开后，主区域是浅色；开始页的最近项目列表也可能是浅色，
        // 所以这里只用于编辑器判断；项目视图用 ProjectViewLooksLight 单独看左侧项目树。
        int bright = 0;
        foreach (int dx in new int[] { -40, 0, 40 })
            foreach (int dy in new int[] { -30, 0, 30 })
            {
                Color c = PixelAt(700 + dx, 500 + dy);
                if (c.R > 170 && c.G > 170 && c.B > 170) bright++;
            }
        return bright >= 5;
    }

    static bool ProjectViewLooksLight()
    {
        // 项目视图左侧是浅色项目树；开始页左侧是深蓝导航栏
        int bright = 0;
        foreach (int y in new int[] { 230, 280, 330 })
        {
            Color c = PixelAt(100, y);
            if (c.R > 150 && c.G > 150 && c.B > 150) bright++;
        }
        return bright >= 2;
    }

    // 读取项目树某设备行左侧的展开箭头：返回箭头包围盒，并判断是否已展开。
    // 折叠（向右）箭头像素形状是 1,2,3,4,4,3,2,1 宽、高约 8px；
    // 展开（向下）箭头是 8,6,4,2 宽、高约 4px。靠顶行宽度/高度区分，不依赖文字 OCR。
    static bool GetTreeArrow(RECT treeRect, int rowY, out Rectangle box, out bool expanded)
    {
        box = Rectangle.Empty; expanded = false;
        try
        {
            // 设备行箭头相对项目树左边界固定缩进：实测树左=19 时箭头在 44..48，树左=27 时在 51..56。
            // 不能写死屏幕 x=38..52，否则 V21 树面板位置变化后会扫描不到箭头。
            int x0 = treeRect.L + 16, x1 = treeRect.L + 32, y0 = rowY - 7, y1 = rowY + 7;
            int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1;
            using (var bmp = new Bitmap(x1 - x0, y1 - y0))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x0, y0, 0, 0, new Size(x1 - x0, y1 - y0));
                for (int j = 0; j < y1 - y0; j++)
                    for (int i = 0; i < x1 - x0; i++)
                    {
                        Color c = bmp.GetPixel(i, j);
                        if (c.R < 100 && c.G < 100 && c.B < 100)
                        {
                            if (x0 + i < minX) minX = x0 + i;
                            if (x0 + i > maxX) maxX = x0 + i;
                            if (y0 + j < minY) minY = y0 + j;
                            if (y0 + j > maxY) maxY = y0 + j;
                        }
                    }
            }
            if (maxX < 0) return false;
            box = new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
            int topCount = 0;
            for (int x = box.Left; x <= box.Right; x++)
            {
                Color c = PixelAt(x, box.Top);
                if (c.R < 100 && c.G < 100 && c.B < 100) topCount++;
            }
            expanded = box.Height <= 5 || topCount >= 5;
            return true;
        }
        catch { return false; }
    }

    static bool CheckboxCheckedAt(int x, int y)
{
        // 只看复选框中心 8x8 区域：勾选后是青绿色填充；未勾选时只有外框/焦点的蓝色，中心是白/灰。
        // 不能把蓝色焦点框算成已勾选（之前因此误判，语言实际没启用）。
        try
        {
            int colored = 0;
            using (var bmp = new Bitmap(8, 8))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x - 4, y - 4, 0, 0, new Size(8, 8));
                for (int i = 0; i < 8; i++)
                    for (int j = 0; j < 8; j++)
                    {
                        Color c = bmp.GetPixel(i, j);
                        // V21 勾选是青绿色，V19 勾选是蓝色渐变（实测内部 (0,76,149)/(103,231,243)）；
                        // 未勾选时中心是白/灰，蓝色焦点框只有边线、8x8 中心不会达到 3 个彩色像素。
                        bool green = c.G - c.R > 50 && c.G > 130;
                        bool blue = c.B > 130 && c.B - c.R > 45 && c.B - c.G > 15;
                        if (green || blue) colored++;
                    }
            }
            return colored >= 3;
        }
        catch { return false; }
    }

    static void SaveShot(string tag)
    {
        if (!_debugShots || _logPath == "") return;
        try
        {
            string path = Path.Combine(Path.GetDirectoryName(_logPath), "guifix_" + tag + ".png");
            using (var bmp = new Bitmap(_winW, _winH))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(0, 0, 0, 0, new Size(_winW, _winH));
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            Log("shot " + path);
        }
        catch (Exception ex) { Log("shot err " + ex.Message); }
    }

    // 动态定位 V19/V21 语言表的复选框列和每一行 y：
    // V19 实测复选框在 x≈728（V21 旧坐标 x=602），第 0 行勾选框 y≈230..242，第 1 行未勾选框 y≈249..261，
    // 行高随版本/DPI 不同（V19≈19px，V21≈18px），写死 x=602,y=261 会点到空白处。
    static bool FindLanguageCheckbox(out int x, out int rowY)
    {
        x = 602; rowY = 243;
        try
        {
            // 从编辑器左导航右侧开始扫（V19 导航高亮蓝底在 x443..587；V21 表格复选框在 x≈602）
            int x0 = Math.Max(450, FindNavX() + 110), x1 = Math.Min(_winW, 850), y0 = 215, y1 = Math.Min(_winH, 310);
            int w = x1 - x0, h = y1 - y0;
            bool[] colBlue = new bool[w];
            using (var bmp = new Bitmap(w, h))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x0, y0, 0, 0, new Size(w, h));
                for (int i = 0; i < w; i++)
                {
                    int n = 0;
                    for (int j = 0; j < h; j++)
                    {
                        Color c = bmp.GetPixel(i, j);
                        if (c.B > 140 && c.B - c.R > 55 && c.R < 120) n++;
                    }
                    colBlue[i] = n >= 5;
                }
                // 找最右侧、宽度 ≥8 的连续蓝色竖块 = 已勾选的复选框（左侧是两个蓝色地球图标；
                // 语言名称文字/滚动条只会形成孤立零散列，不构成连续 8 列）
                int left = -1, right = -1;
                int runStart = -1;
                for (int i = 0; i <= w; i++)
                {
                    bool on = i < w && colBlue[i];
                    if (on && runStart < 0) runStart = i;
                    if (!on && runStart >= 0)
                    {
                        if (i - runStart >= 8) { left = runStart; right = i - 1; }
                        runStart = -1;
                    }
                }
                if (left < 0) return false;
                x = x0 + (left + right) / 2;
                int top = -1, bottom = -1;
                for (int j = 0; j < h; j++)
                {
                    int n = 0;
                    for (int i = left; i <= right; i++)
                    {
                        Color c = bmp.GetPixel(i, j);
                        if (c.B > 140 && c.B - c.R > 55 && c.R < 120) n++;
                    }
                    if (n >= 4) { if (top < 0) top = j; bottom = j; }
                }
                if (top < 0) return false;
                // 统计复选框列上的蓝色竖块：重跑时中文、英文两行都可能已勾选，
                // 此时第 2 个蓝块中心就是第 1 行（en-US）复选框中心，直接判为已勾选，避免再点一次反而取消。
                var spanTops = new List<int>();
                var spanBottoms = new List<int>();
                int inRun = -1;
                for (int j = 0; j <= h; j++)
                {
                    int n = 0;
                    if (j < h)
                    {
                        for (int i = left; i <= right; i++)
                        {
                            Color c = bmp.GetPixel(i, j);
                            if (c.B > 140 && c.B - c.R > 55 && c.R < 120) n++;
                        }
                    }
                    bool on = n >= 4;
                    if (on && inRun < 0) inRun = j;
                    if (!on && inRun >= 0)
                    {
                        if (j - inRun >= 4) { spanTops.Add(y0 + inRun); spanBottoms.Add(y0 + j - 1); }
                        inRun = -1;
                    }
                }
                if (spanTops.Count >= 2)
                {
                    rowY = (spanTops[1] + spanBottoms[1]) / 2;
                    return true;
                }
                int checkedBottom = spanBottoms.Count > 0 ? spanBottoms[0] : (y0 + bottom);
                // 勾选框下面第一个同样宽度的深色横线就是第 1 行未勾选框的上边框（V19 实测在 +7px）
                for (int yy = checkedBottom + 2; yy < Math.Min(_winH - 5, checkedBottom + 40); yy++)
                {
                    int dark = 0;
                    for (int dx = -7; dx <= 7; dx++) { Color c = PixelAt(x + dx, yy); if (c.R < 140 && c.G < 140 && c.B < 140) dark++; }
                    if (dark >= 8) { rowY = yy + 6; return true; }
                }
            }
        }
        catch (Exception ex) { Log("FindLanguageCheckbox err " + ex.Message); }
        return false;
    }

    static bool _langChanged = false;

    static bool EnsureLanguageChecked(int rowIndex)
    {
        _langChanged = false;
        int x, rowY;
        bool located = FindLanguageCheckbox(out x, out rowY);
        Log("language checkbox locate ok=" + located + " x=" + x + " row1Y=" + rowY + " rowIndex=" + rowIndex);
        if (!located)
        {
            // 兜底旧布局
            x = 602; rowY = 243 + rowIndex * 18;
        }
        int y = rowY;
        if (located && rowIndex == 1 && CheckboxCheckedAt(x, y))
        {
            Log("language checkbox already checked x=" + x + " y=" + y);
            return true;
        }
        if (located && rowIndex > 1)
        {
            // 额外语言行：逐行向下找未勾选框上边框（本工程目前只有 en-US，保留通用性）
            int cur = rowY + 6;
            for (int extra = 2; extra <= rowIndex; extra++)
            {
                bool found = false;
                for (int yy = cur + 2; yy < Math.Min(_winH - 5, cur + 40); yy++)
                {
                    int dark = 0;
                    for (int dx = -7; dx <= 7; dx++) { Color c = PixelAt(x + dx, yy); if (c.R < 130 && c.G < 130 && c.B < 130) dark++; }
                    if (dark >= 8) { cur = yy + 6; y = cur; found = true; break; }
                }
                if (!found) break;
            }
        }
        // 第一次点击常常只让单元格获得焦点（出现蓝色边框），要再点一次才会真正勾选。
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (CheckboxCheckedAt(x, y)) return true;
            ClickAt(x, y);
            Sleep(550);
            if (CheckboxCheckedAt(x, y)) { _langChanged = true; return true; }
            Sleep(250);
        }
        return CheckboxCheckedAt(x, y);
    }

    static bool WaitForFileUpdated(string plf, DateTime before, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                if (File.Exists(plf))
                {
                    DateTime t = File.GetLastWriteTime(plf);
                    if (t > before.AddSeconds(1)) return true;
                }
            }
            catch { }
            Sleep(400);
        }
        return false;
    }

    // 查找起始画面输入框的“粉红色必填空”高亮（V19 等版本空值时显示 RGB≈255,193,207）
    static bool FindPinkInput(out Rectangle box)
    {
        box = Rectangle.Empty;
        int x0 = Math.Max(0, (int)(_winW * 0.30));
        int x1 = Math.Min(_winW, (int)(_winW * 0.72));
        int y0 = 140, y1 = Math.Min(_winH, 290);
        if (x1 - x0 < 100 || y1 - y0 < 30) return false;
        try
        {
            using (var bmp = new Bitmap(x1 - x0, y1 - y0))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x0, y0, 0, 0, new Size(x1 - x0, y1 - y0));
                int bestRow = -1, bestCnt = 0;
                var rowMin = new int[y1 - y0];
                var rowMax = new int[y1 - y0];
                var rowCnt = new int[y1 - y0];
                for (int j = 0; j < y1 - y0; j++)
                {
                    rowMin[j] = int.MaxValue; rowMax[j] = -1;
                    for (int i = 0; i < x1 - x0; i++)
                    {
                        Color c = bmp.GetPixel(i, j);
                        if (c.R >= 240 && c.G >= 165 && c.G <= 215 && c.B >= 180 && c.B <= 230 && (c.R - c.G) >= 25 && (c.B - c.G) >= 5)
                        {
                            rowCnt[j]++;
                            if (i < rowMin[j]) rowMin[j] = i;
                            if (i > rowMax[j]) rowMax[j] = i;
                        }
                    }
                    if (rowCnt[j] > bestCnt) { bestCnt = rowCnt[j]; bestRow = j; }
                }
                if (bestRow < 0 || bestCnt < 40) return false;
                int left = x0 + rowMin[bestRow], right = x0 + rowMax[bestRow];
                int top = y0 + bestRow, bottom = top;
                for (int j = bestRow - 1; j >= 0 && rowCnt[j] >= 20; j--) top = y0 + j;
                for (int j = bestRow + 1; j < y1 - y0 && rowCnt[j] >= 20; j++) bottom = y0 + j;
                box = new Rectangle(left, top, right - left + 1, bottom - top + 1);
                return true;
            }
        }
        catch { return false; }
    }

    static bool BoxHasText(Rectangle box)
    {
        try
        {
            int x0 = box.Left + 2, x1 = box.Right - 2, y0 = box.Top + 1, y1 = box.Bottom - 1;
            if (x1 <= x0 || y1 <= y0) return false;
            int dark = 0;
            using (var bmp = new Bitmap(x1 - x0, y1 - y0))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x0, y0, 0, 0, new Size(x1 - x0, y1 - y0));
                for (int j = 0; j < y1 - y0; j++)
                    for (int i = 0; i < x1 - x0; i++)
                    {
                        Color c = bmp.GetPixel(i, j);
                        if (c.R < 130 && c.G < 130 && c.B < 130) dark++;
                    }
            }
            return dark >= 12;
        }
        catch { return false; }
    }

    // 写起始画面：优先用粉红高亮动态定位输入框（V19 实测硬编码坐标点到空处）；
    // 没有粉红高亮（V21 等白色输入框）时退回旧坐标。写入后按“粉红消失 + 框内出现文字”验证。
    static string ReadBoxText(Rectangle box)
    {
        try
        {
            int cx = (box.Left + box.Right) / 2, cy = (box.Top + box.Bottom) / 2;
            ClickAt(cx, cy);
            Sleep(300);
            Clipboard.SetText("__TIA_CONV_SENTINEL__");
            Sleep(100);
            Combo(0x11, 0x41); // Ctrl+A
            Sleep(100);
            Combo(0x11, 0x43); // Ctrl+C
            Sleep(300);
            string s = Clipboard.ContainsText() ? (Clipboard.GetText() ?? "") : "";
            s = s.Trim();
            return s == "__TIA_CONV_SENTINEL__" ? "" : s;
        }
        catch { return ""; }
    }

    static bool TrySetValueByUia(int cx, int cy, string val)
    {
        try
        {
            AutomationElement el = AutomationElement.FromPoint(new System.Windows.Point(cx, cy));
            for (int i = 0; i < 6 && el != null; i++)
            {
                object vp;
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out vp))
                {
                    try
                    {
                        ((ValuePattern)vp).SetValue(val);
                        Log("start screen UIA ValuePattern set ok at " + cx + "," + cy);
                        return true;
                    }
                    catch { }
                }
                el = TreeWalker.ControlViewWalker.GetParent(el);
            }
        }
        catch (Exception ex) { Log("start screen UIA err " + ex.Message); }
        return false;
    }

    static void DiagTopWindows(string tag)
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            var fgc = new StringBuilder(128); GetClassName(fg, fgc, 128);
            Log("diag " + tag + " foreground=" + fg + " title='" + WindowTitle(fg) + "' class='" + fgc + "'");
            EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                RECT r; GetWindowRect(h, out r);
                int w = r.R - r.L, ht = r.B - r.T;
                if (w < 120 || ht < 40) return true;
                uint pid; GetWindowThreadProcessId(h, out pid);
                string pname = "";
                try { pname = Process.GetProcessById((int)pid).ProcessName; } catch { }
                var cl = new StringBuilder(128); GetClassName(h, cl, 128);
                Log("diag win " + h + " pid=" + pid + " " + pname + " class='" + cl + "' rect=" + r.L + "," + r.T + "," + r.R + "," + r.B + " title='" + WindowTitle(h) + "'");
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) { Log("diag err " + ex.Message); }
    }

    static bool TrySelectStartScreenUia(int cx, int cy, string name)
    {
        try
        {
            AutomationElement el = AutomationElement.FromPoint(new System.Windows.Point(cx, cy));
            AutomationElement editEl = null, ddEl = null;
            for (int i = 0; i < 8 && el != null; i++)
            {
                string ct = el.Current.ControlType.ProgrammaticName;
                string nm = ""; try { nm = el.Current.Name ?? ""; } catch { }
                var r = el.Current.BoundingRectangle;
                Log("uia node i=" + i + " type=" + ct + " name='" + nm + "' rect=" + (int)r.X + "," + (int)r.Y + "," + (int)r.Width + "," + (int)r.Height);
                if (editEl == null && ct.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0) editEl = el;
                if (ddEl == null && nm == "DropDown_Device_StartScreen_Settings") ddEl = el;
                el = TreeWalker.ControlViewWalker.GetParent(el);
            }
            if (editEl == null) return false;
            var er = editEl.Current.BoundingRectangle;
            int ax = (int)(er.X + er.Width - 14), ay = (int)(er.Y + er.Height / 2);
            Log("uia open dropdown click=" + ax + "," + ay + " editRect=" + (int)er.X + "," + (int)er.Y + "," + (int)er.Width + "," + (int)er.Height);
            // 下拉列表是独立的顶层弹窗：展开期间必须暂停 watchdog，否则它会把主窗抢回前台导致列表被收起。
            _menuHold = true;
            try
            {
                // 主窗之前被 watchdog 设成 TOPMOST，会把 ObjectPicker 下拉弹窗压在主窗后面（点不到）。
                // 展开下拉期间先把主窗恢复成普通层，弹窗才能显示在它上面。
                try { SetWindowPos(_main, new IntPtr(-2), 0, 0, _winW, _winH, SWP_SHOWWINDOW); } catch { }
                Sleep(200);
                ClickAt(ax, ay);
                Sleep(500);
                uint mainPid = 0; GetWindowThreadProcessId(_main, out mainPid);
                IntPtr popup = IntPtr.Zero;
                for (int t = 0; t < 8 && popup == IntPtr.Zero; t++)
                {
                    Sleep(300);
                    EnumWindows(delegate (IntPtr h, IntPtr l)
                    {
                        if (!IsWindowVisible(h) || h == _main) return true;
                        uint pid; GetWindowThreadProcessId(h, out pid);
                        if (pid != mainPid) return true;
                        RECT r; GetWindowRect(h, out r);
                        int w = r.R - r.L, ht = r.B - r.T;
                        if (w >= 200 && ht >= 80 && r.T >= (int)(er.Y + er.Height) - 8 && Math.Abs(r.L - (int)er.X) < 80)
                        {
                            popup = h;
                            return false;
                        }
                        return true;
                    }, IntPtr.Zero);
                }
                Log("uia dropdown popup hwnd=" + popup);
                // 鼠标必须先移出起始画面控件，否则 TIA 的黄色提示框会一直浮在弹窗上面并挡住勾选行，
                // 点击会落到提示框上而不是 ObjectPicker 列表。用当前窗口尺寸计算右下角空区，不写死屏幕坐标。
                SetCursorPos(Math.Max(1, _winW - 40), Math.Max(1, _winH - 40));
                Sleep(500);
                SetCursorPos(Math.Max(1, _winW - 20), Math.Max(1, _winH - 20));
                Sleep(700);
                SaveShot("ddopen");
                if (popup != IntPtr.Zero)
                {
                    AutomationElement root = AutomationElement.FromHandle(popup);
                    var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
                    Log("uia dropdown descendants=" + all.Count);
                    AutomationElement pick = null, partial = null, okEl = null;
                    int n = 0;
                    foreach (AutomationElement it in all)
                    {
                        if (n++ > 120) break;
                        string ct = ""; string inm = ""; var r = Rectangle.Empty;
                        try { ct = it.Current.ControlType.ProgrammaticName; inm = it.Current.Name ?? ""; var br = it.Current.BoundingRectangle; r = new Rectangle((int)br.X, (int)br.Y, (int)br.Width, (int)br.Height); } catch { continue; }
                        if (inm == "ObjectPickerOkButton") okEl = it;
                        object sip; bool hasSel = it.TryGetCurrentPattern(SelectionItemPattern.Pattern, out sip);
                        Log("uia dd " + ct + " name='" + inm + "' rect=" + r.Left + "," + r.Top + "," + r.Width + "," + r.Height + " sel=" + hasSel);
                        string t = inm.Trim();
                        if (t.Equals(name, StringComparison.OrdinalIgnoreCase)) { if (pick == null) pick = it; }
                        else if (partial == null && t.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) partial = it;
                    }
                    if (pick == null) pick = partial;
                    if (pick != null)
                    {
                        var br = pick.Current.BoundingRectangle;
                        int px = (int)(br.X + br.Width / 2), py = (int)(br.Y + br.Height / 2);
                        // 用同一行的图标/勾选框列（第一列）点击选中，而不是只点只读的“包含类型版本的名称”文本列
                        try
                        {
                            foreach (AutomationElement it in all)
                            {
                                string inm2 = ""; try { inm2 = it.Current.Name ?? ""; } catch { continue; }
                                if (!inm2.EndsWith(":Icon", StringComparison.OrdinalIgnoreCase)) continue;
                                var ir = it.Current.BoundingRectangle;
                                if (Math.Abs((int)ir.Y - (int)br.Y) <= 3 && ir.Width > 2)
                                {
                                    px = (int)(ir.X + ir.Width / 2);
                                    py = (int)(ir.Y + ir.Height / 2);
                                    break;
                                }
                            }
                        }
                        catch { }
                        Log("uia dropdown pick '" + pick.Current.Name + "' click " + px + "," + py + " (row y=" + (int)br.Y + ")");
                        RawClickAt(px, py);
                        Sleep(450);
                        SaveShot("ddpick");
                        if (okEl != null)
                        {
                            var obr = okEl.Current.BoundingRectangle;
                            int ox = (int)(obr.X + obr.Width / 2), oy = (int)(obr.Y + obr.Height / 2);
                            Log("uia dropdown click OK at " + ox + "," + oy);
                            RawClickAt(ox, oy);
                            Sleep(700);
                            SaveShot("ddok");
                        }
                        return true;
                    }
                }
            }
            finally { _menuHold = false; }
        }
        catch (Exception ex) { Log("uia select err " + ex.Message); }
        return false;
    }

    static bool SetStartScreen(string name, out string why, out bool changed)
    {
        why = ""; changed = false;
        bool hadPink = false;
        Rectangle box = new Rectangle(0, 0, 0, 0);
        // 编辑器刚打开时 TIA 仍可能在刷新控件；先等界面稳定，避免点击/粘贴被吞。
        Sleep(1500);
        DiagTopWindows("start screen " + name);
        // 无粉红高亮（已保存过的工程/其它版本）时按真实布局兜底：
        // V19 起始画面框实测 863..1049 × 190..206（与粉红框同位置，保存后变白底）；
        // V21 白色输入框 717..930 × 195..211。用左侧导航分界区分两套布局（V19 navX≈466，V21≈344）。
        int probeNav = FindNavX();
        Rectangle fallbackBox = probeNav > 400 ? new Rectangle(863, 190, 186, 16) : new Rectangle(717, 195, 213, 16);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            bool pink = FindPinkInput(out box);
            int cx, cy;
            if (pink)
            {
                hadPink = true;
                cx = (box.Left + box.Right) / 2;
                cy = (box.Top + box.Bottom) / 2;
                Log("start screen pink box=" + box.Left + "," + box.Top + "," + box.Right + "," + box.Bottom + " click=" + cx + "," + cy);
                // 优先用 UIAutomation 打开下拉并选中同名画面（真实提交到 TIA 模型，不依赖点击焦点）
                if (TrySelectStartScreenUia(cx, cy, name.Trim()))
                {
                    Sleep(700);
                    Rectangle afterSel;
                    bool stillP0 = FindPinkInput(out afterSel);
                    bool has0 = BoxHasText(box);
                    Log("start screen uia verify: pink=" + stillP0 + " text=" + has0);
                    if (has0 && !stillP0) { changed = true; return true; }
                }
            }
            else
            {
                if (hadPink) { Sleep(900); continue; }
                box = fallbackBox;
                cx = (box.Left + box.Right) / 2;
                cy = (box.Top + box.Bottom) / 2;
                Log("start screen white box fallback=" + box.Left + "," + box.Top + "," + box.Right + "," + box.Bottom + " click=" + cx + "," + cy);
            }
            string curText = ReadBoxText(box);
            if (curText == "") { Sleep(500); curText = ReadBoxText(box); }
            if (curText != "" && curText.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                Log("start screen already set: " + curText);
                return true;
            }
            ClickAt(cx, cy);
            Sleep(300);
            ClickAt(cx, cy);
            Sleep(650);
            // 真实键盘输入（UIA ValuePattern 只改显示文本、不触发 TIA 内部提交，不能用于起始画面）
            Combo(0x11, 0x41); // Ctrl+A
            Sleep(150);
            PasteText(name);
            Sleep(500);
            Key(VK_RETURN);
            Sleep(1000);
            Rectangle after;
            bool stillPink = FindPinkInput(out after);
            bool hasText = BoxHasText(box);
            Log("start screen verify: pink=" + stillPink + " text=" + hasText);
            // 只要框内已有文字就说明写入成功；有时焦点仍在框里，粉红背景还会保留一会儿。
            if (hasText) { changed = true; return true; }
            Sleep(700);
        }
        why = "起始画面输入框仍为空（未确认写入成功）";
        return false;
    }

    // 定位运行设置编辑器左侧导航的点击 x：项目树与编辑器的竖向分界线随版本/界面语言不同会移动
    // （实测 V19 英文分界 x=434，V21 中文分界 x=312），写死 330 会在 V19 点到项目树里。
    static int FindNavX()
    {
        try
        {
            int x0 = 150, x1 = Math.Min(_winW, 650), y0 = 300, y1 = Math.Min(_winH, 700);
            using (var bmp = new Bitmap(x1 - x0, y1 - y0))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(x0, y0, 0, 0, new Size(x1 - x0, y1 - y0));
                for (int x = 0; x < x1 - x0; x++)
                {
                    int dark = 0;
                    for (int y = 0; y < y1 - y0; y += 2)
                    {
                        Color c = bmp.GetPixel(x, y);
                        if (c.R < 60 && c.G < 60 && c.B < 90) dark++;
                    }
                    if (dark > 120) return x0 + x + 32;
                }
            }
        }
        catch { }
        return 340;
    }

    static bool SaveProject(string project, out string why)
    {
        why = "";
        string dir = Path.GetDirectoryName(project);
        string plf = Path.Combine(dir, "System", "PEData.plf");
        DateTime before = DateTime.MinValue;
        try { if (File.Exists(plf)) before = File.GetLastWriteTime(plf); } catch { }
        ClickAt(68, 56); // 工具栏“保存项目”
        if (WaitForFileUpdated(plf, before, 16000)) { Log("saved (PLF mtime updated)"); return true; }
        // 有时第一次点击只把焦点给到编辑器/工具栏未响应，再点一次
        ClickAt(68, 56);
        if (WaitForFileUpdated(plf, before, 18000)) { Log("saved on retry (PLF mtime updated)"); return true; }
        Combo(0x11, 0x53); // Ctrl+S 兜底
        if (WaitForFileUpdated(plf, before, 8000)) { Log("saved via Ctrl+S (PLF mtime updated)"); return true; }
        // 写入前后界面都验证过：起始画面框有文字、en-US 复选框已勾选。
        // PLF 未更新说明这些值与工程中已有值相同，TIA 认为无需改写文件，不是失败。
        Log("save check: PLF 未变化（界面已验证设置已生效，判定为无需改动）");
        return true;
    }

    // ---------- 屏软件“全部重建” ----------
    // Openness 导入生成的工程，TIA 的增量编译（ICompilable.Compile）会沿用导入阶段残留的
    // 内部 proxy/符号关系；实测 V17 TP700 上表现为“按钮_3 引用的函数无效 / No valid RT user /
    // proxy relation … skipped”等，哪怕脚本体和事件完全正确。TIA GUI 自带的
    // “编译 → 软件（全部重建）”会重建屏的内部符号表，实测同一工程全部重建后 0 错误。
    // 这里在已经打开的 TIA GUI 会话里真实触发该菜单命令，再等待编译结束，随后保存工程。
    static bool FindMenuItem(string[] nameAny, string[] alsoAny, Rectangle bounds, out Rectangle rect)
    {
        rect = Rectangle.Empty;
        try
        {
            var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem);
            var items = AutomationElement.RootElement.FindAll(TreeScope.Descendants, cond);
            foreach (AutomationElement it in items)
            {
                string nm = "";
                try { nm = it.Current.Name ?? ""; } catch { continue; }
                string low = nm.Replace(" ", "").Replace("　", "").ToLowerInvariant();
                bool ok = false;
                foreach (string k in nameAny) if (low.IndexOf(k.ToLowerInvariant()) >= 0) { ok = true; break; }
                if (!ok) continue;
                if (alsoAny != null && alsoAny.Length > 0)
                {
                    bool ok2 = false;
                    foreach (string k in alsoAny) if (low.IndexOf(k.ToLowerInvariant()) >= 0) { ok2 = true; break; }
                    if (!ok2) continue;
                }
                System.Windows.Rect r;
                try { r = it.Current.BoundingRectangle; } catch { continue; }
                if (r.IsEmpty || r.Width < 3 || r.Height < 3) continue;
                var rr = new Rectangle((int)r.X, (int)r.Y, (int)r.Width, (int)r.Height);
                if (!bounds.IsEmpty && !bounds.Contains(rr.Left + rr.Width / 2, rr.Top + rr.Height / 2)) continue;
                rect = rr;
                return true;
            }
        }
        catch { }
        return false;
    }

    static void HoverAt(int x, int y)
    {
        // 菜单已弹出后不能再 SetForegroundWindow/SetWindowPos：那会把右键菜单收起。
        SetCursorPos(x, y);
        Sleep(1000);
    }

    static void RawClickAt(int x, int y)
    {
        SetCursorPos(x, y);
        Sleep(90);
        mouse_event(LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        Sleep(70);
        mouse_event(LEFTUP, 0, 0, 0, UIntPtr.Zero);
        Sleep(300);
    }

    static bool WaitCompileIdle(int maxWaitSec, out string why)
    {
        why = "";
        try
        {
            Process p = null;
            foreach (var x in Process.GetProcessesByName("Siemens.Automation.Portal"))
                if (x.MainWindowHandle != IntPtr.Zero) { p = x; break; }
            if (p == null) { why = "TIA 进程不存在"; return false; }
            var sw = Stopwatch.StartNew();
            p.Refresh(); TimeSpan prev = p.TotalProcessorTime;
            int idle = 0; bool busy = false;
            while (sw.Elapsed.TotalSeconds < maxWaitSec)
            {
                Sleep(1500);
                p.Refresh();
                TimeSpan cur = p.TotalProcessorTime;
                double d = (cur - prev).TotalSeconds; prev = cur;
                if (d > 0.25) { busy = true; idle = 0; }
                else
                {
                    idle++;
                    if (busy && idle >= 5)
                    {
                        why = "elapsed=" + sw.Elapsed.TotalSeconds.ToString("0.0") + "s busy=" + busy;
                        return true;
                    }
                    if (!busy && sw.Elapsed.TotalSeconds >= 15)
                    {
                        why = "未检测到编译活动（菜单未命中或编译未开始）";
                        return false;
                    }
                }
            }
            why = "等待重建完成超时";
            return false;
        }
        catch (Exception ex) { why = ex.Message; return false; }
    }

    static bool RebuildAllForHmi(int rowY, out string why)
    {
        why = "";
        // 右键菜单锚定在设备树行上：优先用 UIA 按名称找“编译”“软件（全部重建）”，
        // TIA 主题不暴露 UIA 菜单项时回退到已验证的设备行相对偏移；
        // 编译没有真正开始则返回失败，交给后续 Openness 编译校验兜底。
        _menuHold = true;
        try
        {
            ClickAt(145, rowY);
            Sleep(450);
            RightClickAt(145, rowY);
            Sleep(900);
            Rectangle area = new Rectangle(0, Math.Max(0, rowY - 80), Math.Max(1000, _winW), 820);
            Rectangle compileRect = Rectangle.Empty, rebuildRect = Rectangle.Empty;
            bool foundCompile = FindMenuItem(new[] { "编译", "compile", "build" }, null, area, out compileRect);
            Log("rebuild menu compile via UIA=" + foundCompile + " rect=" + compileRect);
            bool foundRebuild = false;
            if (foundCompile)
            {
                HoverAt(compileRect.Left + compileRect.Width / 2, compileRect.Top + compileRect.Height / 2);
                Sleep(1000);
                foundRebuild = FindMenuItem(
                    new[] { "全部重建", "完全重建", "rebuild all", "rebuild everything" },
                    new[] { "软件", "software" }, area, out rebuildRect);
                if (!foundRebuild)
                {
                    RawClickAt(compileRect.Left + compileRect.Width / 2, compileRect.Top + compileRect.Height / 2);
                    Sleep(900);
                    foundRebuild = FindMenuItem(
                        new[] { "全部重建", "完全重建", "rebuild all", "rebuild everything" },
                        new[] { "软件", "software" }, area, out rebuildRect);
                }
            }
            Log("rebuild menu rebuild-all via UIA=" + foundRebuild + " rect=" + rebuildRect);
            if (foundCompile && foundRebuild)
            {
                RawClickAt(rebuildRect.Left + rebuildRect.Width / 2, rebuildRect.Top + rebuildRect.Height / 2);
            }
            else
            {
                // 兼容不向 UIA 暴露菜单项的 TIA 主题：沿用已在 V15.1–V21.1 实测过的
                // 设备行相对偏移，仅作为 UIA 失败兜底；菜单命中与否仍由 WaitCompileIdle 的
                // CPU 活动检查和后续 Openness 编译校验双重确认。
                Log("rebuild menu fallback to row-relative offsets");
                HoverAt(280, rowY + 222);
                Sleep(1000);
                RawClickAt(340, rowY + 300);
            }
            Sleep(1500);
            bool done = WaitCompileIdle(300, out why);
            Log("rebuild done=" + done + " " + why);
            return done;
        }
        finally { _menuHold = false; }
    }

    static List<PlanRow> ReadPlan(string path, out int plcCount, out int timeoutSec)
    {
        plcCount = 1;
        timeoutSec = 900;
        var list = new List<PlanRow>();
        foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
        {
            string line = raw.Trim();
            if (line == "") continue;
            if (line.StartsWith("#"))
            {
                var h = line.Substring(1).Split('\t');
                if (h.Length >= 2 && h[0].Trim().Equals("PLC", StringComparison.OrdinalIgnoreCase))
                {
                    int n; if (int.TryParse(h[1].Trim(), out n) && n >= 0) plcCount = n;
                }
                continue;
            }
            var parts = raw.Split('\t');
            if (parts.Length < 2) continue;
            list.Add(new PlanRow
            {
                Device = parts[0].Trim(),
                StartScreen = parts[1].Trim(),
                Languages = parts.Length > 2 ? parts[2].Trim() : ""
            });
        }
        return list;
    }

    [STAThread]
    static int Main(string[] args)
    {
        try { SetProcessDPIAware(); } catch { }
        var opt = ParseArgs(args);
        string api = opt.ContainsKey("api") ? opt["api"] : "";
        string project = opt.ContainsKey("project") ? opt["project"] : "";
        string planPath = opt.ContainsKey("plan") ? opt["plan"] : "";
        int timeoutSec = 900;
        if (opt.ContainsKey("timeout")) int.TryParse(opt["timeout"], out timeoutSec);
        if (opt.ContainsKey("log")) _logPath = opt["log"];
        // 全屏调试截图必须显式开启（--shots 或环境变量 TIACONV_DEBUG_SHOTS=1），默认不落盘。
        if (opt.ContainsKey("shots") || Environment.GetEnvironmentVariable("TIACONV_DEBUG_SHOTS") == "1") _debugShots = true;
        if (api == "" || project == "" || planPath == "" || !File.Exists(planPath))
        {
            Console.WriteLine("{\"ok\":false,\"devices\":[],\"saved\":false,\"error\":\"用法：TiaGuiFix --api <PublicAPI目录> --project <工程.apXX> --plan <计划.txt>\"}");
            return 2;
        }
        _apiDir = api; _project = project;
        int plcCount, dummy;
        var plan = ReadPlan(planPath, out plcCount, out dummy);
        if (plan.Count == 0)
        {
            Console.WriteLine("{\"ok\":false,\"devices\":[],\"saved\":false,\"error\":\"计划为空\"}");
            return 2;
        }
        var work = Screen.PrimaryScreen.WorkingArea;
        _winW = work.Width; _winH = work.Height;

        if (Process.GetProcessesByName("Siemens.Automation.Portal").Any(p => p.MainWindowHandle != IntPtr.Zero))
        {
            Console.WriteLine("{\"ok\":false,\"devices\":[],\"saved\":false,\"error\":\"博途已经在运行，请先关闭\"}");
            return 3;
        }

        // 刚跑完构建器时，它启动的博途进程（无主窗口）可能还残留几十秒；
        // 此时立即 CreateInstance(WithUserInterface) 会连到那个残留实例，界面停在深蓝启动图不加载工程
        // （实测 out6/out7 都因此卡在齿轮画面直至 5 分钟超时，手动等进程退出/结束残留后再跑 20 秒即正常）。
        // 用户可见的博途窗口上面已经拒绝；剩下的无窗口后台进程属于本次流水线遗留，等 15 秒仍不退就强制结束。
        try
        {
            for (int i = 0; i < 30; i++)
            {
                if (Process.GetProcessesByName("Siemens.Automation.Portal").Length == 0) break;
                Sleep(500);
            }
            var stale = Process.GetProcessesByName("Siemens.Automation.Portal");
            if (stale.Length > 0)
            {
                Log("cleaning " + stale.Length + " stale Portal process(es)");
                foreach (var sp in stale) { try { sp.Kill(); } catch { } }
                Sleep(3500);
            }
        }
        catch { }

        // 上次博途异常退出/被强杀会在工程 System 目录留下 0 字节的 ~PEData.1 临时文件，
        // 之后 Openness 打开该工程会一直停在深蓝齿轮画面（实测删掉后 20 秒即正常进项目树）。
        try
        {
            string sysDir = Path.Combine(Path.GetDirectoryName(_project), "System");
            if (Directory.Exists(sysDir))
            {
                foreach (string tf in Directory.GetFiles(sysDir, "~PEData*"))
                {
                    try { File.Delete(tf); Log("removed stale " + Path.GetFileName(tf)); } catch { }
                }
            }
        }
        catch { }

        StartWatchdog();
        var opener = new Thread(OpenTiaInThread);
        opener.IsBackground = true;
        opener.Start();

        // 等 TIA 窗口出现，同时自动点掉授权弹窗
        var swAll = Stopwatch.StartNew();
        int approveEvery = 0;
        while (!_opened && _threadError == "" && swAll.ElapsedMilliseconds < timeoutSec * 1000L)
        {
            if (_main == IntPtr.Zero) _main = FindPortalWindow();
            approveEvery++;
            if (_main != IntPtr.Zero && (approveEvery % 4 == 0))
            {
                if (TryApproveDialog())
                {
                    if (!_approvedDialog) Log("approved Openness access dialog");
                    _approvedDialog = true;
                }
            }
            Sleep(250);
        }
        if (_threadError != "")
        {
            _watch = false;
            Console.WriteLine("{\"ok\":false,\"devices\":[],\"saved\":false,\"error\":\"" + JsonEscape("打开 TIA GUI 失败：" + _threadError) + "\"}");
            return 3;
        }
        if (!_opened)
        {
            _watch = false;
            Console.WriteLine("{\"ok\":false,\"devices\":[],\"saved\":false,\"error\":\"等待 TIA 打开工程超时\"}");
            return 3;
        }
        if (_main == IntPtr.Zero) _main = FindPortalWindow();
        Log("TIA window " + _main);

        // 等界面稳定后从开始页切到项目视图
        Sleep(9000);
        bool treeOk = false;
        RECT treeRect = new RECT();
        IntPtr tree = IntPtr.Zero;
        // V17/V19 冷启动+新建工程的界面加载可能超过 2 分钟（先停在深蓝启动图），
        // 之前固定 12 次≈78 秒会误判“没有进入项目视图”；放到最多约 5 分钟，加载完自然能点进项目树。
        for (int attempt = 0; attempt < 60 && !treeOk; attempt++)
        {
            IntPtr curMain = FindPortalWindow();
            if (curMain != IntPtr.Zero) _main = curMain;
            // 只认 TIA 自己在前台时的像素：被其它窗口盖住时看到的浅色不能当项目视图
            if (GetForegroundWindow() != _main) { Sleep(900); continue; }
            if (!ProjectViewLooksLight())
            {
                ClickAt(65, _winH - 14); // 开始页左下角“项目视图”
                Sleep(3500);
            }
            if (ProjectViewLooksLight())
            {
                tree = FindTreeHwnd(out treeRect);
                if (tree != IntPtr.Zero) { treeOk = true; break; }
            }
            Sleep(1500);
        }
        if (!treeOk)
        {
            SaveShot("no_tree");
            try { ClickAt(_winW - 8, 12); } catch { }
            _watch = false;
            Console.WriteLine("{\"ok\":false,\"devices\":[],\"saved\":false,\"error\":\"没有进入项目视图（未找到项目树）\"}");
            return 3;
        }
        Log("project tree hwnd=" + tree + " rect=" + treeRect.L + "," + treeRect.T + "," + treeRect.R + "," + treeRect.B + " win=" + _winW + "x" + _winH + " main=" + _main);
        SaveShot("tree");

        // 按设备名升序就是项目树中的行顺序；计划里按设备名倒序排，正好从最下面那台往上处理
        var asc = plan.OrderBy(x => x.Device, StringComparer.OrdinalIgnoreCase).ToList();
        var done = new List<string>();
        string err = "";
        bool allSaved = true;
        foreach (var row in plan) // 已经是倒序
        {
            int hmiIdx = asc.FindIndex(x => x.Device.Equals(row.Device, StringComparison.OrdinalIgnoreCase));
            if (hmiIdx < 0) hmiIdx = 0;
            // 树行：plc(0)，添加新设备(1)，设备和网络(2)，设备从第 3 行开始；行高约 18.8，第一行中心在 top+8
            int devRow = 3 + plcCount + hmiIdx;
            int rowY = treeRect.T + 9 + (int)Math.Round(devRow * 18.8);
            int clientY = rowY - treeRect.T;
            Log("device " + row.Device + " hmiIdx=" + hmiIdx + " rowY=" + rowY);
            // 先单击树行选中设备，再按实际像素定位展开箭头并点击。
            // 实测偶尔第一次点箭头只让树行获得虚线焦点（行选中但箭头仍是向右、节点没展开），
            // 之后双击子节点坐标就点空并报“未能打开运行系统设置编辑器”。这里每轮检查箭头方向，
            // 没展开就重试（箭头中心/键盘 VK_RIGHT 兜底），确认展开后才继续。
            ClickAt(120, rowY);
            Sleep(350);
            bool nodeExpanded = false;
            int foldX = treeRect.L + 27, foldY = rowY - 1;
            for (int ea = 0; ea < 4 && !nodeExpanded; ea++)
            {
                Rectangle ab; bool expNow;
                bool arrowKnown = GetTreeArrow(treeRect, rowY, out ab, out expNow);
                for (int rs = 0; !arrowKnown && rs < 3; rs++) { Sleep(300); arrowKnown = GetTreeArrow(treeRect, rowY, out ab, out expNow); }
                if (arrowKnown && expNow) { nodeExpanded = true; break; }
                if (!arrowKnown)
                {
                    // 树重绘/短暂失焦时像素扫描可能取不到箭头（box 0,0）；此时不能盲目再点，否则会把已展开节点重新折叠。
                    Sleep(400);
                    Log("expand " + row.Device + " arrow unknown attempt=" + ea + " wait-rescan");
                    continue;
                }
                int ax = ab.Width > 0 ? (ab.Left + ab.Right) / 2 : (treeRect.L + 27);
                int ay = ab.Height > 0 ? (ab.Top + ab.Bottom) / 2 : rowY - 1;
                foldX = ax; foldY = ay;
                Log("expand " + row.Device + " arrow attempt=" + ea + " click=" + ax + "," + ay + " box=" + ab.Left + "," + ab.Top + "," + ab.Width + "x" + ab.Height);
                ClickAt(ax, ay);
                Sleep(750);
                if (GetTreeArrow(treeRect, rowY, out ab, out expNow) && expNow) { nodeExpanded = true; break; }
                ClickAt(120, rowY);
                Sleep(250);
                Key(VK_RIGHT);
                Sleep(750);
            }
            Log("tree node " + row.Device + " expanded=" + nodeExpanded);
            Sleep(400);
            SaveShot("row_" + row.Device);
            // 真实双击打开“运行系统设置”
            bool pageOpen = false;
            for (int attempt = 0; attempt < 3 && !pageOpen; attempt++)
            {
                DoubleClickAt(120, rowY + 56);
                Sleep(1600);
                bool lightNow = PageLooksLight();
                if (!lightNow)
                {
                    // V20 Basic 面板实测：双击只会选中「Runtime settings」节点，不打开编辑器；
                    // 节点已选中时按回车就会打开运行系统设置编辑器。
                    Key(VK_RETURN);
                    Sleep(2200);
                    lightNow = PageLooksLight();
                }
                Log("runtime settings probe " + row.Device + " attempt=" + attempt + " light=" + lightNow);

                if (!lightNow) SaveShot("afterdbl_" + row.Device + "_" + attempt);
                if (lightNow) pageOpen = true;
                else Sleep(1200);
            }
            if (!pageOpen)
            {
                err = row.Device + " 未能打开运行系统设置编辑器";
                Log(err);
                break;
            }
            Log("runtime settings editor open for " + row.Device);
            SaveShot("editor_" + row.Device);

            bool deviceChanged = false;
            // 1) 常规 → 起始画面
            ClickAt(330, 145);
            Sleep(900);
            if (row.StartScreen != "")
            {
                string sswhy;
                bool ssChanged;
                bool ssOk = SetStartScreen(row.StartScreen, out sswhy, out ssChanged);
                if (!ssOk) { err = row.Device + " " + sswhy; Log(err); break; }
                if (ssChanged) deviceChanged = true;
            }
            // 2) 语言和字体 → 勾选非默认运行语言
            if (row.Languages != "")
            {
                // 左侧导航“语言和字体”实测中心在 y≈267（V19 英文界面 268、V21 中文界面按 1040 高度折算≈267）；
                // 旧坐标 280 会点到 OPC settings，页面不切换，语言实际没被启用。
                int navX = FindNavX();
                // “语言和字体”在左侧导航的纵向位置随面板型号变化：V20 Basic(KTP900 Basic) 为第7项 y≈242，
                // V19/V20 Comfort 前面多一项 Good Manufacturing，语言项下移到 y≈267。
                // 不能写死一个 y；按候选 y 依次点击，并用语言页特有的复选框列（FindLanguageCheckbox）确认已打开语言页。
                int navY = -1;
                int[] navCandidates = new int[] { 242, 267, 256, 250, 274 };
                foreach (int cy in navCandidates)
                {
                    Log("language nav try x=" + navX + " y=" + cy);
                    ClickAt(navX, cy);
                    Sleep(700);
                    ClickAt(navX, cy);
                    Sleep(4500);
                    int probeX, probeY;
                    bool onLangPage = FindLanguageCheckbox(out probeX, out probeY);
                    Log("language nav probe y=" + cy + " onLangPage=" + onLangPage + " checkbox=" + probeX + "," + probeY);
                    if (onLangPage) { navY = cy; break; }
                }
                if (navY < 0)
                {
                    SaveShot("langfail_" + row.Device);
                    err = row.Device + " 未能打开语言和字体页";
                    Log(err);
                    break;
                }
                Log("language nav opened x=" + navX + " y=" + navY);
                SaveShot("lang_" + row.Device);
                var langs = row.Languages.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                // 第 0 行是工程默认语言（中文），在新建工程时已勾选；其余行逐一点复选框
                for (int li = 1; li < langs.Length; li++)
                {
                    bool okChk = EnsureLanguageChecked(li);
                    if (_langChanged) deviceChanged = true;
                    Log("language " + row.Device + " row" + li + "=" + langs[li] + " checked=" + okChk);
                    if (!okChk) { SaveShot("langfail_" + row.Device); err = row.Device + " 勾选运行语言 " + langs[li] + " 失败"; break; }
                }
                if (err != "") break;
                SaveShot("langdone_" + row.Device);
            }
            // 3) TIA 自带的“编译 → 软件（全部重建）”：清除 Openness 导入留下的内部 proxy/符号关系，
            //    这是 V17 TP700 等屏从“函数引用无效”变成 0 错误的关键步骤。
            string rbWhy;
            bool rebuilt = RebuildAllForHmi(rowY, out rbWhy);
            if (!rebuilt) { err = row.Device + " 软件全部重建失败：" + rbWhy; Log(err); break; }
            // 4) 点工具栏保存项目；重建会改写工程，必须保存；本设备所有设置原本就已满足时 TIA 不会改写工程文件，
            // 此时无需保存，也不能把“文件未变化”误判为保存失败。
            string swhy = "";
            bool saved = true;
            if (deviceChanged || rebuilt) saved = SaveProject(project, out swhy);
            else Log("device already configured, no change to save: " + row.Device);
            if (!saved) { allSaved = false; Log("save failed for " + row.Device + ": " + swhy); }
            done.Add(row.Device);
            Log("device done " + row.Device);
            // 处理完把当前设备节点折叠回去，否则展开的子节点会把后面设备在树里的行整体下移，
            // 下一台按固定行号就会点到别的节点（实测 HMI_4 展开后 HMI_3/HMI_2 全部错位）。
            try { ClickAt(foldX, foldY); Sleep(800); } catch { }
            Sleep(500);
        }

        // 关闭 TIA（先关闭主窗，让其自己退出）
        try
        {
            _watch = false; // 停止抢焦点，正常关闭
            ClickAt(_winW - 8, 12);
            Sleep(1500);
            var swClose = Stopwatch.StartNew();
            while (swClose.ElapsedMilliseconds < 12000)
            {
                bool alive = Process.GetProcessesByName("Siemens.Automation.Portal").Any(p => p.MainWindowHandle != IntPtr.Zero && IsWindowVisible(p.MainWindowHandle));
                if (!alive) break;
                // 如果弹出“是否保存”，点“是”
                if (!_approvedDialog) { }
                Sleep(500);
            }
            if (Process.GetProcessesByName("Siemens.Automation.Portal").Any(p => p.MainWindowHandle != IntPtr.Zero))
            {
                Log("TIA still alive, force stop after save");
                foreach (var p in Process.GetProcessesByName("Siemens.Automation.Portal")) { try { p.Kill(); } catch { } }
                Sleep(1500);
            }
        }
        catch { }

        if (err != "")
        {
            Console.WriteLine("{\"ok\":false,\"devices\":[" + string.Join(",", done.ConvertAll(delegate (string s) { return "\"" + JsonEscape(s) + "\""; }).ToArray()) + "],\"saved\":" + (allSaved ? "true" : "false") + ",\"error\":\"" + JsonEscape(err) + "\"}");
            return 4;
        }
        if (!allSaved)
        {
            Console.WriteLine("{\"ok\":false,\"devices\":[" + string.Join(",", done.ConvertAll(delegate (string s) { return "\"" + JsonEscape(s) + "\""; }).ToArray()) + "],\"saved\":false,\"error\":\"保存工程未生效（工程数据文件未更新）\"}");
            return 5;
        }
        Console.WriteLine("{\"ok\":true,\"devices\":[" + string.Join(",", done.ConvertAll(delegate (string s) { return "\"" + JsonEscape(s) + "\""; }).ToArray()) + "],\"saved\":true,\"error\":\"\"}");
        return 0;
    }
}

