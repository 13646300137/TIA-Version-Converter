// TIA Version Converter host —— 通过 TIA Portal Openness 把工程里的程序对象导出为 SimaticML。
// 单独进程运行（需要交互会话中首次点头授权），输出一行 JSON 给调用方。
// 编译：csc /target:exe /platform:x64 /out:TiaConvHost.exe /r:...\Siemens.Engineering.Base.dll ...
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace TiaConvHost
{
    internal static class Program
    {
        private static string _apiDir;
        private static string _logPath;
        private static string _workDir;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        // serve 是常驻后台，不能留一个黑色控制台窗口在桌面上
        private static void HideConsoleIfServe(string[] args)
        {
            try
            {
                if (args == null || args.Length == 0) return;
                if (!string.Equals(args[0], "serve", StringComparison.OrdinalIgnoreCase)) return;
                var h = GetConsoleWindow();
                if (h != IntPtr.Zero) ShowWindow(h, 0);
            }
            catch { }
        }

        internal static void Log(string msg)
        {
            try
            {
                if (string.IsNullOrEmpty(_logPath)) return;
                File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss") + " " + msg + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        private static int Main(string[] args)
        {
            try
            {
                // 输出统一 UTF-8：被 GUI/服务以重定向方式启动时，控制台代码页是 936，
                // 中文路径会按 GBK 写出去，调用方按 UTF-8 读就成了乱码。
                try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
                HideConsoleIfServe(args);
                // 调用方用 --api 明确指定版本时以它为准：V21.1 的工程只能用 V21.1 的 Openness 打开
                _apiDir = ArgValue(args, "api");
                if (string.IsNullOrEmpty(_apiDir) || !Directory.Exists(_apiDir)) _apiDir = FindApiDir();
                HmiX.Trace = Log;
                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                return Run(args);
            }
            catch (Exception ex)
            {
                Console.WriteLine(JsonError(ex));
                return 2;
            }
        }

        private static System.Reflection.Assembly Resolve(object sender, ResolveEventArgs e)
        {
            try
            {
                var simple = new System.Reflection.AssemblyName(e.Name).Name;
                var p = Path.Combine(_apiDir, simple + ".dll");
                // V21 把 Siemens.Engineering 拆成 Base，反向也兜一层
                if (!File.Exists(p) && simple == "Siemens.Engineering")
                    p = Path.Combine(_apiDir, "Siemens.Engineering.Base.dll");
                if (!File.Exists(p) && simple == "Siemens.Engineering.Base")
                    p = Path.Combine(_apiDir, "Siemens.Engineering.dll");
                return File.Exists(p) ? System.Reflection.Assembly.LoadFrom(p) : null;
            }
            catch { return null; }
        }

        // 编译脚本按目标大版本改写这一行：0 = 自动挑本机最高，18/21 = 优先挑同一大版本。
        // 每个大版本的 Openness 程序集布局不同（V21 起拆成 Siemens.Engineering.Base.dll），
        // 一份 exe 挑错版本会在加载阶段就失败，所以按版本编、按版本挑。
        private const int CompatMajor = 0;

        private static string FindApiDir()
        {
            var cands = new List<string>();
            // 1) 注册表里 Openness 登记的 Base 程序集路径
            try
            {
                using (var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Siemens\Automation\Openness"))
                {
                    if (root != null)
                    {
                        foreach (var ver in root.GetSubKeyNames())
                        {
                            using (var api = root.OpenSubKey(ver + @"\PublicAPI"))
                            {
                                if (api == null) continue;
                                foreach (var av in api.GetSubKeyNames())
                                {
                                    using (var net = api.OpenSubKey(av + @"\net48"))
                                    {
                                        if (net == null) continue;
                                        var baseDll = net.GetValue("Siemens.Engineering.Base") as string;
                                        if (!string.IsNullOrEmpty(baseDll) && File.Exists(baseDll))
                                            AddUnique(cands, Path.GetDirectoryName(baseDll));
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // 2) 扫描常见安装位置
            var roots = new List<string>();
            foreach (var drive in new[] { "C", "D", "E", "F" })
            {
                roots.Add(drive + @":\Program Files\Siemens\Automation");
                roots.Add(drive + @":\Program Files (x86)\Siemens\Automation");
            }
            foreach (var r in roots)
            {
                if (!Directory.Exists(r)) continue;
                foreach (var portal in Directory.GetDirectories(r, "Portal V*"))
                {
                    var pub = Path.Combine(portal, "PublicAPI");
                    if (!Directory.Exists(pub)) continue;
                    foreach (var v in Directory.GetDirectories(pub))
                    {
                        if (HasAssembly(v)) AddUnique(cands, v);
                        var net48 = Path.Combine(v, "net48");
                        if (HasAssembly(net48)) AddUnique(cands, net48);
                    }
                }
            }

            // 3) 挑选：同一大版本优先（同大版本里取次版本最高的，V21 不能顶替 V21.1），其次挑程序集布局能用的最高版本
            if (CompatMajor > 0)
            {
                string exact = null, same = null;
                int sameMajor = -1;
                int exactMinor = -1;
                bool needBase = CompatMajor >= 21;
                foreach (var d in cands)
                {
                    int mj = MajorOf(d);
                    if (mj == CompatMajor)
                    {
                        int mn = MinorOf(d);
                        if (mn > exactMinor) { exactMinor = mn; exact = d; }
                        continue;
                    }
                    bool layoutOk = needBase || File.Exists(Path.Combine(d, "Siemens.Engineering.dll"));
                    if (layoutOk && mj > sameMajor) { sameMajor = mj; same = d; }
                }
                if (exact != null) return exact;
                if (same != null) return same;
                throw new InvalidOperationException("本机没有可用的 TIA Portal Openness（需要 V" + CompatMajor + "）");
            }

            string best = "";
            int bestMajor = -1, bestMinor = -1;
            foreach (var d in cands)
            {
                if (!File.Exists(Path.Combine(d, "Siemens.Engineering.Base.dll"))) continue;
                int mj = MajorOf(d), mn = MinorOf(d);
                // V21 与 V21.1 是两个版本，光比大版本会挑到 V21，打不开 .ap21_1 工程
                if (mj > bestMajor || (mj == bestMajor && mn > bestMinor))
                {
                    bestMajor = mj; bestMinor = mn; best = d;
                }
            }
            if (best != "") return best;
            throw new InvalidOperationException("未找到 TIA Portal Openness 程序集（Siemens.Engineering.Base.dll）");
        }

        private static bool HasAssembly(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            return File.Exists(Path.Combine(dir, "Siemens.Engineering.dll"))
                || File.Exists(Path.Combine(dir, "Siemens.Engineering.Base.dll"));
        }

        private static void AddUnique(List<string> list, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            foreach (var d in list) { if (string.Equals(d, dir, StringComparison.OrdinalIgnoreCase)) return; }
            list.Add(dir);
        }

        // MajorOf 从 "...\PublicAPI\V21\net48" 这类路径里取出 21
        private static int MajorOf(string dir)
        {
            try
            {
                foreach (var seg in dir.Split('\\'))
                {
                    if (seg.Length >= 2 && (seg[0] == 'V' || seg[0] == 'v')
                        && char.IsDigit(seg[1]))
                    {
                        var sb = new StringBuilder();
                        for (int i = 1; i < seg.Length && (char.IsDigit(seg[i]) || seg[i] == '.'); i++) sb.Append(seg[i]);
                        int m;
                        if (int.TryParse(sb.ToString().Split('.')[0], out m)) return m;
                    }
                }
            }
            catch { }
            return 0;
        }

        // ArgValue 从命令行里取 --key value
        private static string ArgValue(string[] args, string key)
        {
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (string.Equals(args[i], "--" + key, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return "";
        }

        // MinorOf 从 "...\PublicAPI\V21.1\net48" 取次版本号 1，V21 取 0
        private static int MinorOf(string dir)
        {
            try
            {
                foreach (var seg in dir.Split('\\'))
                {
                    if (seg.Length >= 2 && (seg[0] == 'V' || seg[0] == 'v') && char.IsDigit(seg[1]))
                    {
                        var sb = new StringBuilder();
                        for (int i = 1; i < seg.Length && (char.IsDigit(seg[i]) || seg[i] == '.'); i++) sb.Append(seg[i]);
                        var parts = sb.ToString().Split('.');
                        int mn;
                        if (parts.Length > 1 && int.TryParse(parts[1], out mn)) return mn;
                        return 0;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static int Run(string[] args)
        {
            var cmd = args.Length > 0 ? args[0] : "probe";
            var opt = ParseArgs(args);

            if (cmd == "version")
            {
                Console.WriteLine("{\"ok\":true,\"version\":\"1.1.0\",\"api\":\"" + JsonEscape(_apiDir) + "\"}");
                return 0;
            }

            if (cmd == "probe")
            {
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    Console.WriteLine("{\"ok\":true,\"api\":\"" + JsonEscape(_apiDir) + "\",\"projects\":" + tia.Projects.Count + "}");
                }
                return 0;
            }

            // 把工程里所有 HMI 硬件连接导出成 XML（只读，供连接模板校准使用）
            if (cmd == "connxml")
            {
                var projPath = Req(opt, "project");
                var outDir = Req(opt, "out");
                Directory.CreateDirectory(outDir);
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    // 两处都要看：Comfort 屏的连接挂在 HmiTarget.Connections（屏软件上），
                    // Unified 屏挂在 HmiSoftware.Connections，而 V21 起 NetPro 层还多一份
                    // CommunicationManagement.Connections。按 名字@本地地址 去重后统一导出。
                    var found = new List<object>();
                    var seen = new HashSet<string>();
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var sw = HmiX.SoftwareOf(dev);
                        var swConns = HmiX.Prop(sw, "Connections");
                        if (swConns != null)
                        {
                            foreach (var c in HmiX.Items(swConns))
                            {
                                var nm0 = HmiX.Attr(c, "Name");
                                if (nm0.Length == 0) nm0 = HmiX.Attr(c, "LocalConnectionName");
                                if (seen.Add(nm0 + "@" + HmiX.Attr(c, "LocalAddress"))) found.Add(c);
                            }
                        }
                        HmiX.WalkItems(dev, delegate (object it, string path)
                        {
                            var cm = HmiX.Service(it, "Siemens.Engineering.HW.Features.CommunicationManagement");
                            var cs = HmiX.Prop(cm, "Connections");
                            if (cs == null) return;
                            foreach (var c in HmiX.Items(cs))
                            {
                                var nm0 = HmiX.Attr(c, "Name");
                                if (nm0.Length == 0) nm0 = HmiX.Attr(c, "LocalConnectionName");
                                if (seen.Add(nm0 + "@" + HmiX.Attr(c, "LocalAddress"))) found.Add(c);
                            }
                        }, "");
                    }
                    int n = 0;
                    foreach (var c in found)
                    {
                        n++;
                        var nm = HmiX.Attr(c, "Name");
                        if (nm.Length == 0) nm = HmiX.Attr(c, "LocalConnectionName");
                        var target = Path.Combine(outDir, "conn_" + n + "_" + HmiX.Sanitize(nm) + ".xml");
                        try
                        {
                            var mi = c.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ExportOptions) });
                            if (mi == null) { Console.WriteLine("connxml NOEXPORT " + nm); continue; }
                            mi.Invoke(c, new object[] { new FileInfo(target), Siemens.Engineering.ExportOptions.None });
                            Console.WriteLine("connxml EXPORTED " + target + " " + new FileInfo(target).Length);
                        }
                        catch (Exception ex)
                        {
                            var inner = ex.InnerException != null ? ex.InnerException : ex;
                            Console.WriteLine("connxml ERR " + nm + " " + inner.Message);
                        }
                    }
                    Console.WriteLine("connxml total=" + n);
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 诊断：列出 Projects.Open 的全部重载，并逐一尝试（工程目录式工程 / 单文件工程）
            if (cmd == "openprobe")
            {
                foreach (var m in typeof(Siemens.Engineering.ProjectComposition).GetMethods())
                {
                    if (m.Name != "Open") continue;
                    Console.WriteLine("Open(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name + " " + p.Name; })) + ")");
                }
                var pth = Req(opt, "path");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    foreach (var m in typeof(Siemens.Engineering.ProjectComposition).GetMethods())
                    {
                        if (m.Name != "Open") continue;
                        var ps = m.GetParameters();
                        if (ps.Length != 1) continue;
                        object arg = null;
                        if (ps[0].ParameterType == typeof(FileInfo)) arg = new FileInfo(pth);
                        else if (ps[0].ParameterType == typeof(DirectoryInfo)) arg = new DirectoryInfo(pth);
                        else continue;
                        try
                        {
                            var pr = m.Invoke(tia.Projects, new object[] { arg });
                            Console.WriteLine("OK " + ps[0].ParameterType.Name + " => " + Convert.ToString(pr.GetType().GetProperty("Name").GetValue(pr, null)));
                            try { ((Siemens.Engineering.Project)pr).Close(); } catch { }
                        }
                        catch (Exception ex)
                        {
                            var sb = new System.Text.StringBuilder();
                            for (var e = ex; e != null; e = e.InnerException) sb.AppendLine("    [" + e.GetType().FullName + "] " + e.Message);
                            Console.WriteLine("FAIL " + ps[0].ParameterType.Name + " =>" + Environment.NewLine + sb);
                        }
                    }
                }
                return 0;
            }

            // 诊断：把每个设备/网络节点上的全部属性打出来（找 IP 到底存在哪个属性名上）
            if (cmd == "nodedump")
            {
                var projPath = Req(opt, "project");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        Console.WriteLine("dev " + HmiX.Str(dev, "Name"));
                        HmiX.WalkItems(dev, delegate (object it, string path)
                        {
                            var ni = HmiX.Service(it, "Siemens.Engineering.HW.Features.NetworkInterface");
                            var nodes = HmiX.Prop(ni, "Nodes");
                            if (nodes == null) return;
                            foreach (var n in HmiX.Items(nodes))
                            {
                                Console.WriteLine("  node " + path + " :: " + HmiX.Str(n, "Name") + " type=" + HmiX.Str(n, "NodeType"));
                                var infos = n.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes);
                                if (infos == null) continue;
                                foreach (var ai in (System.Collections.IEnumerable)infos.Invoke(n, null))
                                {
                                    var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                                    string av = "";
                                    try { av = Convert.ToString(n.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(n, new object[] { an })); } catch { av = "?"; }
                                    if (av == null) av = "";
                                    if (av.Length > 0) Console.WriteLine("      " + an + " = " + av);
                                }
                            }
                        }, "");
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 往指定屏导入一条连接 XML，并把导入后连接的全部真实属性打出来（调试/校准用）
            if (cmd == "connimport")
            {
                var projPath = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                var xmlFile = Req(opt, "xml");
                var saveIt = Array.IndexOf(args, "--save") >= 0 || ArgValue(args, "save").Length > 0;
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    object hsw = null;
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        if (dn == hmiName || dn.IndexOf(hmiName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            hsw = HmiX.SoftwareOf(dev);
                            Console.WriteLine("connimport dev=" + dn + " sw=" + (hsw == null ? "null" : hsw.GetType().Name));
                            break;
                        }
                    }
                    var conns = HmiX.Prop(hsw, "Connections");
                    Console.WriteLine("connimport conns=" + (conns == null ? "null" : "ok") + " count=" + HmiX.Count(conns));
                    if (conns != null)
                    {
                        System.Reflection.MethodInfo imp = null;
                        foreach (var m in conns.GetType().GetMethods())
                        {
                            if (m.Name != "Import") continue;
                            if (m.GetParameters().Length == 2) { imp = m; break; }
                        }
                        try
                        {
                            imp.Invoke(conns, new object[] { new FileInfo(xmlFile), Siemens.Engineering.ImportOptions.None });
                            Console.WriteLine("connimport OK count=" + HmiX.Count(conns));
                        }
                        catch (Exception ex)
                        {
                            var ie = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                            var full = ie.ToString();
                            Console.WriteLine("connimport FAIL " + (full.Length > 1500 ? full.Substring(0, 1500) : full));
                        }
                        foreach (var c in HmiX.Items(conns))
                        {
                            Console.WriteLine("conn " + HmiX.Str(c, "Name") + " type=" + c.GetType().Name);
                            var infos = c.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes);
                            if (infos == null) continue;
                            foreach (var ai in (System.Collections.IEnumerable)infos.Invoke(c, null))
                            {
                                var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                                string av = "";
                                try { av = Convert.ToString(c.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(c, new object[] { an })); } catch { av = "?"; }
                                Console.WriteLine("   attr " + an + " = " + av);
                            }
                        }
                    }
                    if (saveIt) { try { project.Save(); Console.WriteLine("connimport saved"); } catch (Exception ex) { Console.WriteLine("connimport save fail " + HmiX.Brief(ex)); } }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 反射打印屏连接的成员与链接目标（找“伙伴 PLC”到底是属性还是链接）
            if (cmd == "conndump")
            {
                var projPath = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    object hsw = null;
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        if (dn == hmiName || dn.IndexOf(hmiName, StringComparison.OrdinalIgnoreCase) >= 0)
                        { hsw = HmiX.SoftwareOf(dev); Console.WriteLine("dev=" + dn); break; }
                    }
                    foreach (var c in HmiX.Items(HmiX.Prop(hsw, "Connections")))
                    {
                        Console.WriteLine("== conn " + HmiX.Str(c, "Name") + " type=" + c.GetType().FullName);
                        foreach (var p in c.GetType().GetProperties())
                        {
                            string v = "";
                            try { v = Convert.ToString(p.GetValue(c, null)); } catch { v = "<err>"; }
                            Console.WriteLine("   prop " + p.Name + " : " + p.PropertyType.Name + " = " + v);
                        }
                        var gi = c.GetType().GetMethod("GetLinkInfos", Type.EmptyTypes);
                        if (gi != null)
                        {
                            foreach (var li in (System.Collections.IEnumerable)gi.Invoke(c, null))
                            {
                                var ln = Convert.ToString(li.GetType().GetProperty("Name").GetValue(li, null));
                                object tgt = null;
                                try { tgt = li.GetType().GetProperty("Target").GetValue(li, null); } catch { }
                                Console.WriteLine("   link " + ln + " -> " + (tgt == null ? "(null)" : tgt.GetType().Name + ":" + HmiX.Str(tgt, "Name")));
                            }
                        }
                        var gm = c.GetType().GetMethod("GetLink", new Type[] { typeof(string) });
                        Console.WriteLine("   has GetLink(string)=" + (gm != null));
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 关键探针：V21+ 的 NetPro 集成连接能不能建出来（Connections.Create(本端节点, 伙伴设备项, 伙伴节点)）
            // 建出来的连接才是“有伙伴”的连接，屏的符号变量才解析得到
            if (cmd == "hmibind")
            {
                var projPath = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                var plcName = opt.ContainsKey("plc") ? opt["plc"] : "";
                var wantName = opt.ContainsKey("name") ? opt["name"] : "";
                var saveIt3 = Array.IndexOf(args, "--save") >= 0;
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    Siemens.Engineering.HW.Device panelDev = null, plcDev = null;
                    var allDevs = new List<Siemens.Engineering.HW.Device>();
                    NetX.CollectDevices(project, allDevs);
                    foreach (Siemens.Engineering.HW.Device dev in allDevs)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        Console.WriteLine("dev " + dn + " type=" + HmiX.Str(dev, "TypeIdentifier"));
                        if (dn == hmiName) panelDev = dev;
                        if (plcName.Length > 0 && dn == plcName) plcDev = dev;
                    }
                    if (panelDev == null) { Console.WriteLine("no panel"); return 3; }
                    if (plcDev == null) { Console.WriteLine("no plc"); return 3; }
                    object panelItem = null, panelNode = null, plcItem = null, plcNode = null;
                    HmiX.WalkItems(panelDev, delegate (object it, string path)
                    {
                        if (panelNode != null) return;
                        var ni = HmiX.Service(it, "Siemens.Engineering.HW.Features.NetworkInterface");
                        if (ni == null) return;
                        var nodes = HmiX.Prop(ni, "Nodes");
                        foreach (var n in HmiX.Items(nodes)) { panelNode = n; panelItem = it; Console.WriteLine("panel node ok @" + path + " node=" + HmiX.Str(n, "Name")); break; }
                    }, "");
                    HmiX.WalkItems(plcDev, delegate (object it, string path)
                    {
                        if (plcNode != null) return;
                        var ni = HmiX.Service(it, "Siemens.Engineering.HW.Features.NetworkInterface");
                        if (ni == null) return;
                        var nodes = HmiX.Prop(ni, "Nodes");
                        foreach (var n in HmiX.Items(nodes)) { plcNode = n; plcItem = it; Console.WriteLine("plc node ok @" + path + " node=" + HmiX.Str(n, "Name")); break; }
                    }, "");
                    if (panelNode == null || plcNode == null) { Console.WriteLine("node missing"); return 3; }
                    // 屏的节点必须先接到和 PLC 同一个子网上，否则建不出集成连接
                    var subName = opt.ContainsKey("subnet") ? opt["subnet"] : "PN/IE_1";
                    var subsObj = HmiX.Prop(project, "Subnets");
                    object subnetObj = null;
                    if (subsObj != null)
                    {
                        var f = subsObj.GetType().GetMethod("Find", new Type[] { typeof(string) });
                        subnetObj = f == null ? null : f.Invoke(subsObj, new object[] { subName });
                    }
                    Console.WriteLine("subnet " + subName + " = " + (subnetObj == null ? "null" : "ok"));
                    if (subnetObj != null)
                    {
                        try { var cm2 = panelNode.GetType().GetMethod("ConnectToSubnet"); if (cm2 != null) { cm2.Invoke(panelNode, new object[] { subnetObj }); Console.WriteLine("panel node connected to subnet"); } }
                        catch (Exception ex)
                        {
                            var e = ex; int d2 = 0;
                            while (e != null && d2 < 5) { Console.WriteLine("connect subnet FAIL[" + d2 + "] " + e.Message); e = e.InnerException; d2++; }
                        }
                    }
                    var cm = HmiX.Service(plcItem, "Siemens.Engineering.HW.Features.CommunicationManagement");
                    Console.WriteLine("cm(plc)=" + (cm == null ? "null" : cm.GetType().FullName));
                    var cmPanel = HmiX.Service(panelItem, "Siemens.Engineering.HW.Features.CommunicationManagement");
                    Console.WriteLine("cm(panel)=" + (cmPanel == null ? "null" : cmPanel.GetType().FullName));
                    var cmList = new List<object>();
                    if (cm != null) cmList.Add(cm);
                    if (cmPanel != null) cmList.Add(cmPanel);
                    foreach (var cm1 in cmList)
                    {
                        var conns1 = HmiX.Prop(cm1, "Connections");
                        Console.WriteLine("try cm " + cm1.GetType().FullName + " conns=" + HmiX.Count(conns1));
                        try
                        {
                            var mi0 = conns1.GetType().GetMethod("Create");
                            Type hmiConn0 = null;
                            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                            {
                                if (!asm.GetName().Name.StartsWith("Siemens.Engineering")) continue;
                                try { hmiConn0 = asm.GetType("Siemens.Engineering.HW.CommunicationConnections.HmiConnection", false); } catch { }
                                if (hmiConn0 != null) break;
                            }
                            if (mi0.IsGenericMethodDefinition && hmiConn0 != null) mi0 = mi0.MakeGenericMethod(hmiConn0);
                            var created0 = mi0.Invoke(conns1, new object[] { panelNode, plcItem, plcNode });
                            Console.WriteLine("CREATE OK via " + cm1.GetType().Name + " -> " + (created0 == null ? "null" : HmiX.Str(created0, "Name")));
                            if (created0 != null && wantName.Length > 0)
                            {
                                try { created0.GetType().GetMethod("SetAttribute", new Type[] { typeof(string), typeof(object) }).Invoke(created0, new object[] { "Name", wantName }); Console.WriteLine("renamed -> " + HmiX.Str(created0, "Name")); }
                                catch (Exception ex) { Console.WriteLine("rename FAIL " + ex.Message); }
                            }
                            break;
                        }
                        catch (Exception ex)
                        {
                            var e = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                            Console.WriteLine("create FAIL on " + cm1.GetType().Name + " " + e.GetType().Name + " " + e.Message);
                        }
                    }
                    var cmX = cm;
                    var conns = HmiX.Prop(cmX, "Connections");
                    Console.WriteLine("conns=" + (conns == null ? "null" : conns.GetType().FullName + " count=" + HmiX.Count(conns)));
                    if (conns != null)
                    {
                        // 可选：先删掉同名（非集成）连接，避免重名挡住集成连接
                        if (Array.IndexOf(args, "--del") >= 0 && wantName.Length > 0)
                        {
                            foreach (var c in HmiX.Items(conns))
                            {
                                if (HmiX.Str(c, "Name") != wantName) continue;
                                try { c.GetType().GetMethod("Delete", Type.EmptyTypes).Invoke(c, null); Console.WriteLine("deleted old " + wantName); }
                                catch (Exception ex) { Console.WriteLine("delete FAIL " + ex.Message); }
                            }
                        }
                        object created = null;
                        foreach (var c in HmiX.Items(conns))
                        {
                            Console.WriteLine("  conn " + HmiX.Str(c, "Name") + " type=" + c.GetType().FullName);
                            foreach (var ai in (System.Collections.IEnumerable)c.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes).Invoke(c, null))
                            {
                                var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                                string av = "";
                                try { av = Convert.ToString(c.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(c, new object[] { an })); } catch { av = "<err>"; }
                                Console.WriteLine("     a " + an + " = " + av);
                            }
                            if (wantName.Length > 0)
                            {
                                try { c.GetType().GetMethod("SetAttribute", new Type[] { typeof(string), typeof(object) }).Invoke(c, new object[] { "Name", wantName }); Console.WriteLine("     renamed -> " + HmiX.Str(c, "Name")); }
                                catch (Exception ex) { Console.WriteLine("     rename FAIL " + HmiX.Brief(ex)); }
                            }
                        }
                        var sw = HmiX.SoftwareOf(panelDev);
                        var c2 = HmiX.Prop(sw, "Connections");
                        Console.WriteLine("  panel conns=" + HmiX.Count(c2));
                        foreach (var c in HmiX.Items(c2)) Console.WriteLine("    panel conn " + HmiX.Str(c, "Name"));
                    }
                    if (saveIt3) { try { project.Save(); Console.WriteLine("saved"); } catch (Exception ex) { Console.WriteLine("save FAIL " + ex.Message); } }
                    // 可选：绑定成功后立刻试导一份屏变量表，验证 controller tag 是否解析得到
                    var tagXml = opt.ContainsKey("tags") ? opt["tags"] : "";
                    if (tagXml.Length > 0 && File.Exists(tagXml))
                    {
                        var sw2 = HmiX.SoftwareOf(panelDev);
                        var tabs = HmiX.Prop(HmiX.Prop(sw2, "TagFolder"), "TagTables");
                        try
                        {
                            var im2 = tabs.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) });
                            im2.Invoke(tabs, new object[] { new FileInfo(tagXml), Siemens.Engineering.ImportOptions.Override });
                            Console.WriteLine("TAGS IMPORTED OK");
                        }
                        catch (Exception ex)
                        {
                            var e = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                            int d3 = 0; while (e != null && d3 < 5) { Console.WriteLine("TAGS FAIL[" + d3 + "] " + e.Message); e = e.InnerException; d3++; }
                        }
                        if (saveIt3) { try { project.Save(); } catch { } }
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 扫当前 Openness 版本里有哪些类型（判断某个能力在本版本到底有没有）
            if (cmd == "typescan")
            {
                var match = opt.ContainsKey("match") ? opt["match"] : "Communication";
                Console.WriteLine("asm=" + typeof(Siemens.Engineering.TiaPortal).Assembly.GetName().Name);
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!asm.GetName().Name.StartsWith("Siemens.Engineering")) continue;
                    Type[] ts;
                    try { ts = asm.GetTypes(); }
                    catch (System.Reflection.ReflectionTypeLoadException rex) { ts = Array.FindAll(rex.Types, delegate (Type x) { return x != null; }); }
                    catch (Exception ex) { Console.WriteLine("  " + asm.GetName().Name + " GetTypes FAIL " + ex.Message); continue; }
                    foreach (var t in ts)
                        if (t.FullName != null && t.FullName.IndexOf(match, StringComparison.OrdinalIgnoreCase) >= 0)
                            Console.WriteLine("  " + asm.GetName().Name + " :: " + t.FullName);
                }
                return 0;
            }

            // HwUtilities / Subnets 这些“硬件工具”里有没有建连接、建子网的能力
            if (cmd == "hwutil")
            {
                var projPath = Req(opt, "project");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    foreach (var pn in new string[] { "HwUtilities", "Subnets" })
                    {
                        var o = HmiX.Prop(project, pn);
                        if (o == null) { Console.WriteLine(pn + " = null"); continue; }
                        Console.WriteLine(pn + " type=" + o.GetType().FullName + " count=" + HmiX.Count(o));
                        foreach (var m in o.GetType().GetMethods())
                        {
                            if (m.DeclaringType == typeof(object) || m.Name.StartsWith("get_") || m.Name.StartsWith("set_")) continue;
                            Console.WriteLine("  M " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name + " " + p.Name; })) + ")");
                        }
                        foreach (var it in HmiX.Items(o))
                        {
                            Console.WriteLine("  item " + it.GetType().FullName + " name=" + HmiX.Str(it, "Name"));
                            foreach (var m in it.GetType().GetMethods())
                            {
                                if (m.DeclaringType == typeof(object) || m.Name.StartsWith("get_") || m.Name.StartsWith("set_")) continue;
                                Console.WriteLine("     M " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name + " " + p.Name; })) + ")");
                            }
                            break;
                        }
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 原生升版：用目标(较新)版本的 TIA 打开旧工程，TIA 自己会做版本转换，再另存
            // 这条路上硬件组态、屏画面、连接、变量一个字节都不经过我们的 XML，保真度最高
            if (cmd == "nativeup")
            {
                var projPath = Req(opt, "project");
                var outDir = Req(opt, "out");
                Directory.CreateDirectory(outDir);
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    Console.WriteLine("nativeup opened name=" + project.Name + " version=" + project.Version + " devices=" + project.Devices.Count);
                    project.SaveAs(new DirectoryInfo(outDir));
                    Console.WriteLine("nativeup saved to " + outDir);
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 工程对象的保存/另存/归档能力：升级最稳的路线是“新版本原生打开旧工程再另存”，
            // 这样硬件组态/屏画面/连接/变量一样不动，根本不走 XML 重建
            if (cmd == "projapi")
            {
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    foreach (var m in typeof(Siemens.Engineering.Project).GetMethods())
                    {
                        if (m.DeclaringType == typeof(object)) continue;
                        if (m.Name.StartsWith("get_") || m.Name.StartsWith("set_") || m.Name == "Equals" || m.Name == "GetHashCode" || m.Name == "ToString") continue;
                        Console.WriteLine("  M " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name + " " + p.Name; })) + ")");
                    }
                    foreach (var p in typeof(Siemens.Engineering.Project).GetProperties())
                        Console.WriteLine("  P " + p.Name + " : " + p.PropertyType.Name);
                }
                return 0;
            }

            // 屏设备整体搬运：Device.Export -> 新工程 Devices.Import，看能否把连接(带伙伴)/变量/画面一起带过去
            if (cmd == "devmove")
            {
                var src = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                var devXml = Req(opt, "xml");
                var newProj = Req(opt, "new");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(src));
                    Siemens.Engineering.HW.Device target = null;
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        if (dn == hmiName || dn.IndexOf(hmiName, StringComparison.OrdinalIgnoreCase) >= 0) { target = dev; break; }
                    }
                    if (target == null) { Console.WriteLine("{\"ok\":false,\"error\":\"no device\"}"); return 3; }
                    foreach (var m in target.GetType().GetMethods())
                        if (m.Name.IndexOf("xport", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("mport", StringComparison.OrdinalIgnoreCase) >= 0)
                            Console.WriteLine("  dev M " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name; })) + ")");
                    foreach (var m in project.Devices.GetType().GetMethods())
                        if (m.Name.IndexOf("xport", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("mport", StringComparison.OrdinalIgnoreCase) >= 0)
                            Console.WriteLine("  comp M " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name; })) + ")");
                    var exm = target.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ExportOptions) });
                    if (exm == null) { Console.WriteLine("NOEXPORT device"); return 0; }
                    exm.Invoke(target, new object[] { new FileInfo(devXml), Siemens.Engineering.ExportOptions.None });
                    Console.WriteLine("devexport " + devXml + " " + new FileInfo(devXml).Length);
                    var txt = File.ReadAllText(devXml);
                    foreach (var k in new string[] { "Hmi.Communication.Connection", "Hmi.Screen.Screen", "Hmi.Tag.Tag", "Hmi.Tag.TagTable" })
                        Console.WriteLine("  contains " + k + " = " + (txt.IndexOf(k, StringComparison.Ordinal) >= 0));
                    var np = tia.Projects.Create(new DirectoryInfo(newProj), "np");
                    var im = np.Devices.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) });
                    if (im == null) { Console.WriteLine("NOIMPORT device"); return 0; }
                    im.Invoke(np.Devices, new object[] { new FileInfo(devXml), Siemens.Engineering.ImportOptions.None });
                    Console.WriteLine("imported into new project, devices=" + np.Devices.Count);
                    foreach (Siemens.Engineering.HW.Device d2 in np.Devices)
                    {
                        Console.WriteLine("  dev " + HmiX.Str(d2, "Name") + " type=" + HmiX.Str(d2, "TypeIdentifier"));
                        var sw = HmiX.SoftwareOf(d2);
                        if (sw == null) continue;
                        var cs = HmiX.Prop(sw, "Connections");
                        Console.WriteLine("    conns=" + HmiX.Count(cs));
                        var sf = HmiX.Prop(sw, "ScreenFolder");
                        Console.WriteLine("    screens=" + HmiX.Count(HmiX.Prop(sf, "Screens")));
                        var tf = HmiX.Prop(sw, "TagFolder");
                        Console.WriteLine("    tagtables=" + HmiX.Count(HmiX.Prop(tf, "TagTables")));
                    }
                    try { np.Save(); } catch { }
                    try { np.Close(); } catch { }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 屏连接组合(ConnectionComposition)到底有哪些方法：能否 Create、Import 支持什么
            if (cmd == "conncompose")
            {
                var projPath = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    object hsw = null;
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        if (dn == hmiName || dn.IndexOf(hmiName, StringComparison.OrdinalIgnoreCase) >= 0) { hsw = HmiX.SoftwareOf(dev); break; }
                    }
                    var cs = HmiX.Prop(hsw, "Connections");
                    Console.WriteLine("compose type=" + cs.GetType().FullName + " count=" + HmiX.Count(cs));
                    foreach (var m in cs.GetType().GetMethods())
                    {
                        if (m.DeclaringType == typeof(object)) continue;
                        if (m.Name.StartsWith("get_") || m.Name.StartsWith("set_")) continue;
                        Console.WriteLine("  M " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name + " " + p.Name + (p.IsOptional ? "=opt" : ""); })) + ")");
                    }
                    foreach (var c in HmiX.Items(cs))
                    {
                        Console.WriteLine("  conn " + HmiX.Str(c, "Name") + " type=" + c.GetType().FullName);
                        foreach (var ai in (System.Collections.IEnumerable)c.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes).Invoke(c, null))
                        {
                            var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                            string av = "";
                            try { av = Convert.ToString(c.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(c, new object[] { an })); } catch { av = "<err>"; }
                            Console.WriteLine("     a " + an + " = " + av);
                        }
                        break;
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // NetPro 层的 CommunicationManagement.Connections 到底能不能 Create/Import:
            // 如果能，就能在 PLC 侧造出“集成连接”，屏侧连接就有伙伴，符号变量才解析得到
            if (cmd == "cmprobe")
            {
                var projPath = Req(opt, "project");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        Console.WriteLine("dev " + HmiX.Str(dev, "Name"));
                        HmiX.WalkItems(dev, delegate (object it, string path)
                        {
                            var cm = HmiX.Service(it, "Siemens.Engineering.HW.Features.CommunicationManagement");
                            if (cm == null) return;
                            Console.WriteLine("  cm@" + path + " type=" + cm.GetType().FullName);
                            var cs = HmiX.Prop(cm, "Connections");
                            if (cs == null) return;
                            Console.WriteLine("    conns type=" + cs.GetType().FullName + " count=" + HmiX.Count(cs));
                            foreach (var m in cs.GetType().GetMethods())
                                if (m.DeclaringType != typeof(object) && m.Name != "GetEnumerator" && m.Name != "GetType" && m.Name != "ToString" && m.Name != "Equals" && m.Name != "GetHashCode")
                                    Console.WriteLine("      C." + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name + " " + p.Name; })) + ")");
                            foreach (var c in HmiX.Items(cs))
                            {
                                Console.WriteLine("      obj " + c.GetType().FullName);
                                foreach (var m in c.GetType().GetMethods())
                                    if (m.Name == "Export" || m.Name == "Import" || m.Name == "Delete")
                                        Console.WriteLine("        O." + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name; })) + ")");
                                foreach (var ai in (System.Collections.IEnumerable)c.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes).Invoke(c, null))
                                {
                                    var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                                    string av = "";
                                    try { av = Convert.ToString(c.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(c, new object[] { an })); } catch { av = "<err>"; }
                                    Console.WriteLine("        a " + an + " = " + av);
                                }
                                break;
                            }
                        }, "");
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 整个 HMI 软件（HmiTarget）能否整体导出/导入：如果能，屏的连接/变量/画面一把过，
            // 而且连接上的“站”链接可能被一起还原（这是 Connections.Import 做不到的）
            if (cmd == "hmiexport" || cmd == "hmiimport")
            {
                var projPath = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                var xmlFile = Req(opt, "xml");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    object hsw = null;
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        if (dn == hmiName || dn.IndexOf(hmiName, StringComparison.OrdinalIgnoreCase) >= 0) { hsw = HmiX.SoftwareOf(dev); break; }
                    }
                    if (hsw == null) { Console.WriteLine("{\"ok\":false,\"error\":\"no hmi software\"}"); return 3; }
                    Console.WriteLine("hmi type=" + hsw.GetType().FullName);
                    foreach (var it in hsw.GetType().GetInterfaces()) Console.WriteLine("  iface " + it.FullName);
                    foreach (var m in hsw.GetType().GetMethods())
                    {
                        if (m.DeclaringType == typeof(object)) continue;
                        Console.WriteLine("  M " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name; })) + ")");
                    }
                    foreach (var p in hsw.GetType().GetProperties())
                        Console.WriteLine("  P " + p.Name + " : " + p.PropertyType.Name);
                    foreach (var m in hsw.GetType().GetMethods())
                    {
                        if (m.Name != "Export" && m.Name != "Import") continue;
                        Console.WriteLine("  m " + m.Name + "(" + string.Join(", ", Array.ConvertAll(m.GetParameters(), delegate (System.Reflection.ParameterInfo p) { return p.ParameterType.Name + " " + p.Name; })) + ")");
                    }
                    if (cmd == "hmiexport")
                    {
                        var mi = hsw.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ExportOptions) });
                        if (mi == null) Console.WriteLine("NOEXPORT");
                        else
                        {
                            mi.Invoke(hsw, new object[] { new FileInfo(xmlFile), Siemens.Engineering.ExportOptions.None });
                            Console.WriteLine("EXPORTED " + xmlFile + " " + new FileInfo(xmlFile).Length);
                        }
                    }
                    else
                    {
                        var mi = hsw.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) });
                        if (mi == null) Console.WriteLine("NOIMPORT");
                        else
                        {
                            mi.Invoke(hsw, new object[] { new FileInfo(xmlFile), Siemens.Engineering.ImportOptions.Override });
                            Console.WriteLine("IMPORTED");
                        }
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 建一个屏变量并反射打印它的属性/链接，确认“按绝对地址 + 连接”怎么设
            if (cmd == "hmitagprobe")
            {
                var projPath = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                var tname = Req(opt, "name");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    object hsw = null;
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        if (dn == hmiName || dn.IndexOf(hmiName, StringComparison.OrdinalIgnoreCase) >= 0) { hsw = HmiX.SoftwareOf(dev); break; }
                    }
                    var tables = HmiX.Prop(HmiX.Prop(hsw, "TagFolder"), "TagTables");
                    object table = null;
                    foreach (var t in HmiX.Items(tables))
                    {
                        var tn = HmiX.Str(t, "Name");
                        Console.WriteLine("table? " + tn);
                        if (tn != "Default tag table") { table = t; break; }
                    }
                    if (table == null) foreach (var t in HmiX.Items(tables)) { table = t; break; }
                    Console.WriteLine("table=" + (table == null ? "null" : HmiX.Str(table, "Name")));
                    var tags = HmiX.Prop(table, "Tags");
                    object tag = null;
                    try { tag = tags.GetType().GetMethod("Create", new Type[] { typeof(string) }).Invoke(tags, new object[] { tname }); Console.WriteLine("created " + tname); }
                    catch (Exception ex) { Console.WriteLine("create FAIL " + HmiX.Brief(ex)); }
                    if (tag != null)
                    {
                        Console.WriteLine("tag type=" + tag.GetType().FullName);
                        var infos = tag.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes);
                        foreach (var ai in (System.Collections.IEnumerable)infos.Invoke(tag, null))
                        {
                            var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                            string av = "?"; bool rw = false;
                            try { av = Convert.ToString(tag.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(tag, new object[] { an })); } catch { }
                            try
                            {
                                var sa = ai.GetType().GetProperty("AccessMode");
                                if (sa != null) rw = Convert.ToString(sa.GetValue(ai, null)).IndexOf("Write", StringComparison.OrdinalIgnoreCase) >= 0;
                            }
                            catch { }
                            Console.WriteLine("  attr " + an + " = " + av + (rw ? "   [可写]" : ""));
                        }
                        var gli = tag.GetType().GetMethod("GetLinkInfos", Type.EmptyTypes);
                        if (gli != null)
                            foreach (var li in (System.Collections.IEnumerable)gli.Invoke(tag, null))
                            {
                                var ln = Convert.ToString(li.GetType().GetProperty("Name").GetValue(li, null));
                                Console.WriteLine("  link " + ln);
                            }
                        foreach (var p in tag.GetType().GetProperties())
                            Console.WriteLine("  prop " + p.Name + " : " + p.PropertyType.Name + (p.CanWrite ? " [rw]" : " [ro]"));
                    }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 往指定屏导入一份变量表 XML（诊断屏变量表导入失败的原因）
            if (cmd == "tagimport")
            {
                var projPath = Req(opt, "project");
                var hmiName = Req(opt, "hmi");
                var xmlFile = Req(opt, "xml");
                var saveIt2 = Array.IndexOf(args, "--save") >= 0;
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    object hsw = null;
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var dn = HmiX.Str(dev, "Name");
                        if (dn == hmiName || dn.IndexOf(hmiName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            hsw = HmiX.SoftwareOf(dev);
                            Console.WriteLine("tagimport dev=" + dn + " sw=" + (hsw == null ? "null" : hsw.GetType().Name));
                            break;
                        }
                    }
                    var tf = HmiX.Prop(hsw, "TagFolder");
                    var tables = HmiX.Prop(tf, "TagTables");
                    Console.WriteLine("tagimport tables=" + (tables == null ? "null" : "ok") + " count=" + HmiX.Count(tables));
                    var conns = HmiX.Prop(hsw, "Connections");
                    foreach (var c in HmiX.Items(conns)) Console.WriteLine("tagimport 现有连接 " + HmiX.Str(c, "Name"));
                    if (tables != null)
                    {
                        System.Reflection.MethodInfo imp = null;
                        foreach (var m in tables.GetType().GetMethods())
                            if (m.Name == "Import" && m.GetParameters().Length == 2) { imp = m; break; }
                        try
                        {
                            imp.Invoke(tables, new object[] { new FileInfo(xmlFile), Siemens.Engineering.ImportOptions.None });
                            Console.WriteLine("tagimport OK count=" + HmiX.Count(tables));
                        }
                        catch (Exception ex)
                        {
                            var ie = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                            var full = ie.ToString();
                            Console.WriteLine("tagimport FAIL " + (full.Length > 1800 ? full.Substring(0, 1800) : full));
                        }
                    }
                    if (saveIt2) { try { project.Save(); Console.WriteLine("tagimport saved"); } catch (Exception ex) { Console.WriteLine("tagimport save fail " + HmiX.Brief(ex)); } }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            // 诊断：把屏软件对象（HmiTarget）与承载它的 DeviceItem 的全部可读属性、项目语言打出来
            if (cmd == "hmiattrs")
            {
                var projPath = ArgValue(args, "project");
                var hmiName = ArgValue(args, "hmi");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    var project = tia.Projects.Open(new FileInfo(projPath));
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var sw = HmiX.SoftwareOf(dev);
                        if (sw == null) continue;
                        var fam = HmiX.Family(sw);
                        if (fam != "comfort" && fam != "unified") continue;
                        var dn = HmiX.Str(dev, "Name");
                        if (hmiName.Length > 0 && dn != hmiName) continue;
                        Console.WriteLine("== hmi " + dn + " fam=" + fam + " type=" + sw.GetType().FullName);
                        try
                        {
                            var infos = sw.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes);
                            if (infos != null)
                                foreach (var ai in (System.Collections.IEnumerable)infos.Invoke(sw, null))
                                {
                                    var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                                    string av = "";
                                    try { av = Convert.ToString(sw.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(sw, new object[] { an })); } catch { av = "?"; }
                                    Console.WriteLine("   swattr " + an + " = " + av);
                                }
                        }
                        catch (Exception ex) { Console.WriteLine("   swattr err " + HmiX.Brief(ex)); }
                        HmiX.WalkItems(dev, delegate (object it, string path)
                        {
                            Console.WriteLine("   item " + path + " type=" + it.GetType().Name);
                            try
                            {
                                var infos = it.GetType().GetMethod("GetAttributeInfos", Type.EmptyTypes);
                                if (infos == null) return;
                                foreach (var ai in (System.Collections.IEnumerable)infos.Invoke(it, null))
                                {
                                    var an = Convert.ToString(ai.GetType().GetProperty("Name").GetValue(ai, null));
                                    string av = "";
                                    try { av = Convert.ToString(it.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) }).Invoke(it, new object[] { an })); } catch { av = "?"; }
                                    if (av != null && av.Length > 0) Console.WriteLine("      itemattr " + an + " = " + av);
                                }
                            }
                            catch (Exception ex) { Console.WriteLine("      itemattr err " + HmiX.Brief(ex)); }
                        }, "");
                    }
                    try
                    {
                        var lp = project.GetType().GetProperty("Languages");
                        var lv = lp == null ? null : lp.GetValue(project, null);
                        Console.WriteLine("Languages=" + (lv == null ? "null" : lv.GetType().FullName));
                        if (lv != null)
                            foreach (var p in lv.GetType().GetProperties())
                            {
                                string v = "";
                                try { v = Convert.ToString(p.GetValue(lv, null)); } catch { v = "?"; }
                                Console.WriteLine("   lang " + p.Name + " = " + v);
                            }
                    }
                    catch (Exception ex) { Console.WriteLine("lang err " + HmiX.Brief(ex)); }
                    try { project.Close(); } catch { }
                }
                return 0;
            }

            if (cmd == "serve")
            {
                var dir = Req(opt, "dir");
                _workDir = dir;
                // 空闲多久自动退出：留久一点，连续转换时不用每次重新冷启动博途（冷启动约 40 秒）
                int idleSec = IntOpt(opt, "idle", 1800);
                Directory.CreateDirectory(dir);
                _logPath = Path.Combine(dir, "host.log");
                var pidPath = Path.Combine(dir, "daemon.pid");
                File.WriteAllText(pidPath, System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
                var reqPath = Path.Combine(dir, "request.json");
                var resPath = Path.Combine(dir, "result.json");
                Log("serve started pid=" + System.Diagnostics.Process.GetCurrentProcess().Id + " idle-exit=" + idleSec + "s");

                Siemens.Engineering.TiaPortal tia = null;
                var lastWork = DateTime.UtcNow;
                if (opt.ContainsKey("warm"))
                {
                    try
                    {
                        Log("warm start: connecting TIA Portal ...");
                        tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                        Log("warm start: connected, projects=" + tia.Projects.Count);
                    }
                    catch (Exception ex) { Log("warm start ERROR " + ex.Message); }
                }
                while (true)
                {
                    try
                    {
                        if (File.Exists(reqPath))
                        {
                            lastWork = DateTime.UtcNow;
                            string body = File.ReadAllText(reqPath, Encoding.UTF8);
                            try { File.Delete(reqPath); } catch { }
                            try { if (File.Exists(resPath)) File.Delete(resPath); } catch { }
                            string project = JsonField(body, "project");
                            string outDir = JsonField(body, "out");
                            string op = JsonField(body, "op");
                            if (string.IsNullOrEmpty(op)) op = "export";
                            Log("request op=" + op + " project=" + project + " out=" + outDir);
                            string result;
                            try
                            {
                                if (op == "warm")
                                {
                                    if (tia == null)
                                    {
                                        Log("warm: connecting TIA Portal ...");
                                        tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                                        Log("warm: TIA Portal connected, projects=" + tia.Projects.Count);
                                    }
                                    result = "{\"ok\":true,\"warm\":true}";
                                }
                                else if (op == "build")
                                {
                                    // 重建要用目标版本 Openness，先放开导出用的博途实例，不同时挂两个版本的实例
                                    try { if (tia != null) { tia.Dispose(); tia = null; Log("tia disposed before build"); } } catch { }
                                    result = RunBuilder(JsonField(body, "target"), JsonField(body, "api"), outDir, JsonField(body, "name"),
                                        JsonField(body, "xml"), JsonField(body, "manifest"));
                                    Log("build ok");
                                }
                                else
                                {
                                    if (tia == null)
                                    {
                                        Log("connecting TIA Portal (首次需在弹窗点『是』) ...");
                                        tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                                        Log("TIA Portal connected, projects=" + tia.Projects.Count);
                                    }
                                    result = Export(tia, project, outDir);
                                    Log("export ok bytes=" + result.Length);
                                }
                            }
                            catch (Exception ex)
                            {
                                Log("ERROR " + ex.GetType().Name + ": " + ex.Message);
                                result = JsonError(ex);
                                // 连接层出错则丢弃实例，下次重建
                                if (ex is Siemens.Engineering.EngineeringException || ex is InvalidOperationException)
                                {
                                    try { if (tia != null) tia.Dispose(); } catch { }
                                    tia = null;
                                }
                            }
                            var tmp = resPath + ".tmp";
                            File.WriteAllText(tmp, result, new UTF8Encoding(false));
                            File.Move(tmp, resPath);
                            lastWork = DateTime.UtcNow;
                            Log("result written");
                        }
                        else if (idleSec > 0 && (DateTime.UtcNow - lastWork).TotalSeconds >= idleSec)
                        {
                            // 没有待办就收工：释放博途实例与 Openness 连接，下次转换由计划任务重新拉起
                            Log("idle " + (int)(DateTime.UtcNow - lastWork).TotalSeconds + "s, exit");
                            try { if (tia != null) { tia.Dispose(); tia = null; } } catch (Exception ex) { Log("dispose ERROR " + ex.Message); }
                            try { if (File.Exists(pidPath)) File.Delete(pidPath); } catch { }
                            return 0;
                        }
                    }
                    catch (Exception ex) { Log("loop ERROR " + ex.Message); }
                    System.Threading.Thread.Sleep(1000);
                }
            }

            if (cmd == "export")
            {
                var project = Req(opt, "project");
                var outDir = Req(opt, "out");
                using (var tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface))
                {
                    Console.WriteLine(Export(tia, project, outDir));
                }
                return 0;
            }

            Console.WriteLine("{\"ok\":false,\"error\":\"unknown command\"}");
            return 2;
        }

        // RunBuilder 调同目录的工程构建宿主：用目标版本 Openness 把对象重建成整套工程
        private static string RunBuilder(string target, string apiHint, string outRoot, string name, string xml, string manifest)
        {
            var api = string.IsNullOrEmpty(apiHint) ? TargetApiDir(target) : apiHint;
            Log("build request target=" + target + " api=" + api);
            if (api == "") return "{\"ok\":false,\"error\":\"本机没有安装 TIA Portal " + target + "，无法生成该版本工程\"}";
            // V21 的 Openness 拆成 Base.dll，用单独编译的构建器，避免程序集身份不一致
            var dir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
            var exeName = (File.Exists(Path.Combine(api, "Siemens.Engineering.Base.dll")) &&
                           !File.Exists(Path.Combine(api, "Siemens.Engineering.dll"))) ? "TIAProjectBuilder21.exe" : "TIAProjectBuilder.exe";
            var exe = Path.Combine(dir, exeName);
            if (!File.Exists(exe)) return "{\"ok\":false,\"error\":\"缺少 " + exeName + "\"}";

            // 常驻构建器：同一目标版本只冷启动一次，后面每个工程都复用同一个博途实例
            var qdir = Path.Combine(_workDir == null ? dir : _workDir, "builder_" + target);
            Directory.CreateDirectory(qdir);
            var req = Path.Combine(qdir, "request.json");
            var res = Path.Combine(qdir, "result.json");
            try { if (File.Exists(res)) File.Delete(res); if (File.Exists(req)) File.Delete(req); } catch { }
            var body = "{\"out\":\"" + JsonEscape(outRoot) + "\",\"name\":\"" + JsonEscape(name) +
                       "\",\"xml\":\"" + JsonEscape(xml) + "\",\"manifest\":\"" + JsonEscape(manifest) + "\"}";
            var tmp = req + ".tmp";
            File.WriteAllText(tmp, body, new UTF8Encoding(false));
            File.Move(tmp, req);

            var deadline = DateTime.UtcNow.AddMinutes(25);
            var lastStart = DateTime.MinValue;
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(res))
                {
                    string raw;
                    try { raw = File.ReadAllText(res, Encoding.UTF8); } catch { raw = ""; }
                    if (raw.Trim().Length > 0)
                    {
                        try { File.Delete(res); } catch { }
                        Log("builder done: " + raw.Trim());
                        return raw.Trim();
                    }
                }
                if ((DateTime.UtcNow - lastStart).TotalSeconds >= 15)
                {
                    lastStart = DateTime.UtcNow;
                    var pidFile = Path.Combine(qdir, "builder.pid");
                    bool alive = false;
                    try
                    {
                        if (File.Exists(pidFile))
                        {
                            int pid = int.Parse(File.ReadAllText(pidFile).Trim());
                            var p = System.Diagnostics.Process.GetProcessById(pid);
                            alive = p != null && !p.HasExited;
                        }
                    }
                    catch { alive = false; }
                    if (!alive)
                    {
                        try { if (File.Exists(pidFile)) File.Delete(pidFile); } catch { }
                        var psi = new System.Diagnostics.ProcessStartInfo(exe);
                        psi.Arguments = "--serve --api \"" + api + "\" --dir \"" + qdir + "\" --idle 1800";
                        psi.UseShellExecute = false;
                        psi.CreateNoWindow = true;
                        psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
                        System.Diagnostics.Process.Start(psi);
                        Log("builder serve started for " + target);
                    }
                }
                System.Threading.Thread.Sleep(1500);
            }
            return "{\"ok\":false,\"error\":\"构建器 25 分钟没有响应\"}";
        }

        // V20 及以下是 Siemens.Engineering.dll，V21 起拆成 Siemens.Engineering.Base.dll
        private static bool IsApi(string dir)
        {
            return File.Exists(Path.Combine(dir, "Siemens.Engineering.dll")) ||
                   File.Exists(Path.Combine(dir, "Siemens.Engineering.Base.dll"));
        }

        // TargetApiDir 目标版本 Openness 目录（V15–V17 在 net48，V18 之后直接在版本目录）
        private static string TargetApiDir(string version)
        {
            if (string.IsNullOrEmpty(version)) return "";
            foreach (var drive in new[] { "C", "D", "E", "F" })
            {
                foreach (var baseDir in new[] { @"\Program Files\Siemens\Automation", @"\Program Files (x86)\Siemens\Automation" })
                {
                    var portal = drive + baseDir + @"\Portal " + version;
                    if (!Directory.Exists(portal)) continue;
                    var net48 = Path.Combine(portal, @"PublicAPI", version, "net48");
                    if (IsApi(net48)) return net48;
                    var plain = Path.Combine(portal, @"PublicAPI", version);
                    if (IsApi(plain)) return plain;
                }
            }
            Log("api not found: " + version + "（检查 Program Files 下的 Siemens\\Automation Portal 安装目录）");
            return "";
        }

        private static string Export(Siemens.Engineering.TiaPortal tia, string projectFile, string outDir)
        {
            if (!File.Exists(projectFile)) return "{\"ok\":false,\"error\":\"工程文件不存在\"}";
            Directory.CreateDirectory(outDir);
            var swRoot = Path.Combine(outDir, "sw");
            Directory.CreateDirectory(swRoot);

            // 屏（Comfort/Basic/Advanced 与 WinCC Unified）的用户数据单独放 hmi 目录，
            // 重建时按 <设备名>/<类别>/<对象>.xml 原样灌回去
            var hmiRoot = Path.Combine(outDir, "hmi");
            Directory.CreateDirectory(hmiRoot);
            var hmiNoted = new List<string>();   // 每台屏导出了哪些集合，写进 manifest 便于核对

            var files = new List<string>();      // 已导出文件（相对 outDir 的路径）
            var devices = new List<string>();
            var warnings = new List<string>();
            string tiaVersion = "";
            string fatal = "";

            {
                Log("open project " + projectFile);
                Siemens.Engineering.Project project;
                try
                {
                    project = tia.Projects.Open(new FileInfo(projectFile));
                }
                catch (Exception exOpen)
                {
                    // 工程是更早版本存的时候，普通打开会抛“发生兼容性错误”，
                    // 这里改成带升级的打开：我们操作的是临时副本，升级不会动原工程。
                    Log("open failed, retry with upgrade: " + exOpen.Message);
                    project = tia.Projects.OpenWithUpgrade(new FileInfo(projectFile));
                }
                Log("project opened");
                // 升级/另存出来的工程，块和 UDT 常常停在“不一致”状态，
                // 这种状态下 Openness 一律拒绝导出（Inconsistent blocks and PLC data types cannot be exported），
                // 结果是只导出一张变量表、转出来的工程是空的。导出前先把 PLC 编译一遍。
                try
                {
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        var csw = FindPlcSoftware(dev);
                        if (csw != null) CompileSoftware(csw);
                    }
                }
                catch (Exception ex) { Log("compile pass ERROR " + ex.Message); }
                try
                {
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        Log("device: " + dev.Name);
                        var sw = FindPlcSoftware(dev);
                        if (sw == null)
                        {
                            // 不是 PLC：可能是屏。Comfort/Basic/Advanced 是 HmiTarget，
                            // WinCC Unified 是另一套 Siemens.Engineering.HmiUnified.HmiSoftware，
                            // 两类都要把画面、变量、连接导出来，否则降版产物里屏就空了。
                            var soft = HmiX.SoftwareOf(dev);
                            var fam = HmiX.Family(soft);
                            if (fam == "comfort" || fam == "unified")
                            {
                                var hdir = Path.Combine(hmiRoot, Safe(dev.Name));
                                var noted = new List<string>();
                                var hw = new List<string>();
                                int hn = 0;
                                try { hn = HmiX.ExportDevice(soft, fam, hdir, files, outDir, hw, noted); }
                                catch (Exception exH) { hw.Add("屏导出异常：" + HmiX.Brief(exH)); }
                                int hc = 0;
                                try { hc = HmiX.ExportConnections(dev, hdir); }
                                catch (Exception exC) { hw.Add("屏连接导出异常：" + HmiX.Brief(exC)); }
                                if (hc > 0) noted.Add("连接" + hc);
                                foreach (var w in hw) warnings.Add(dev.Name + "：" + w);
                                hmiNoted.Add(dev.Name + " [" + fam + "] " + string.Join(",", noted.ToArray())
                                             + (hw.Count > 0 ? (" 告警" + hw.Count) : ""));
                                Log("hmi " + dev.Name + " fam=" + fam + " objs=" + hn + " noted=" + string.Join(",", noted.ToArray()));
                                devices.Add(DeviceJson(dev, fam, 0, 0, 0, hn));
                                continue;
                            }
                            devices.Add(DeviceJson(dev, "other", 0, 0, 0, 0));
                            continue;
                        }
                        var dir = Path.Combine(swRoot, Safe(dev.Name));
                        Directory.CreateDirectory(dir);
                        int blocks = 0, types = 0, tags = 0;
                        try { blocks = ExportBlocks(sw.BlockGroup, dir, outDir, files); }
                        catch (Exception ex) { warnings.Add("块导出失败：" + dev.Name + " " + ex.Message); Log("blocks ERROR " + ex.Message); }
                        Log("blocks=" + blocks);
                        try { types = ExportTypes(sw.TypeGroup, dir, outDir, files); }
                        catch (Exception ex) { warnings.Add("数据类型导出失败：" + dev.Name + " " + ex.Message); Log("types ERROR " + ex.Message); }
                        try { tags = ExportTagTables(sw.TagTableGroup, dir, outDir, files); }
                        catch (Exception ex) { warnings.Add("变量表导出失败：" + dev.Name + " " + ex.Message); Log("tags ERROR " + ex.Message); }
                        devices.Add(DeviceJson(dev, "plc", blocks, types, tags, 0));

                        // 一个块都没导出来，就别当成成功：转出来的工程会是空的，
                        // 用户拿到手才发现不完整。这里直接报错，把原因带回去。
                        if (blocks == 0)
                        {
                            int total = -1;
                            try { total = sw.BlockGroup.Blocks.Count; } catch { }
                            if (total != 0)
                            {
                                string why = total > 0 ? ("工程里有 " + total + " 个块，一个都没导出成功。") : "";
                                if (warnings.Count > 0) why += "原因：" + warnings[0];
                                fatal = why;
                            }
                        }
                    }
                    Log("devices done, files=" + files.Count);

                    // 工程级图片资源（画面上的图形视图/图形按钮/Logo 都按名引用它们）
                    try
                    {
                        var gDir = Path.Combine(outDir, "graphics");
                        int gn = HmiX.ExportGraphics(project, gDir, files, outDir, warnings);
                        Log("graphics exported " + gn);
                        if (gn > 0) hmiNoted.Add("pictures=" + gn);
                    }
                    catch (Exception exG)
                    {
                        warnings.Add("图片资源导出异常：" + HmiX.Brief(exG));
                        Log("graphics ERROR " + exG.Message);
                    }

                    // 从任意一份导出的 XML 里取工程版本
                    foreach (var f in files)
                    {
                        var head = ReadHead(Path.Combine(outDir, f), 4096);
                        var m = System.Text.RegularExpressions.Regex.Match(head, "<Engineering\\s+version=\"(V\\d+)\"");
                        if (m.Success) { tiaVersion = m.Groups[1].Value; break; }
                    }
                    try { project.Save(); } catch { }
                }
                finally
                {
                    try { project.Close(); } catch { }
                }
            }

            if (fatal != "")
                return "{\"ok\":false,\"error\":\"" + JsonEscape(fatal) + "\"}";

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"tiaVersion\":\"").Append(JsonEscape(tiaVersion)).Append("\",");
            sb.Append("\"project\":\"").Append(JsonEscape(Path.GetFileName(projectFile))).Append("\",");
            sb.Append("\"devices\":[").Append(string.Join(",", devices.ToArray())).Append("],");
            sb.Append("\"files\":[");
            for (int i = 0; i < files.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var full = Path.Combine(outDir, files[i]);
                var fi = new FileInfo(full);
                sb.Append("{\"path\":\"").Append(JsonEscape(files[i].Replace('\\', '/')))
                  .Append("\",\"size\":").Append(fi.Length)
                  .Append(",\"sha256\":\"").Append(Sha256(full)).Append("\"}");
            }
            sb.Append("],\"warnings\":[");
            for (int i = 0; i < warnings.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(JsonEscape(warnings[i])).Append("\"");
            }
            sb.Append("],\"hmi\":[");
            for (int i = 0; i < hmiNoted.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(JsonEscape(hmiNoted[i])).Append("\"");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // CompileSoftware 把 PLC 软件编译一遍：升级/另存的工程里块是“不一致”的，
        // 不编译就导不出来，只能导到变量表
        private static void CompileSoftware(Siemens.Engineering.SW.PlcSoftware sw)
        {
            try
            {
                var compilable = sw.GetService<Siemens.Engineering.Compiler.ICompilable>();
                if (compilable != null)
                {
                    var res = compilable.Compile();
                    Log("compile " + sw.Name + " " + DescribeResult(res));
                }
            }
            catch (Exception ex) { Log("compile ERROR " + sw.Name + " " + ex.Message); }
        }

        // 编译结果的字段名随版本有小差别，反射取，取不到就算了
        private static string DescribeResult(object r)
        {
            if (r == null) return "result=null";
            var t = r.GetType();
            var sb = new StringBuilder();
            string[] keys = new string[] { "State", "ErrorCount", "WarningCount" };
            foreach (var k in keys)
            {
                try
                {
                    var p = t.GetProperty(k);
                    if (p != null) sb.Append(k).Append('=').Append(p.GetValue(r, null)).Append(' ');
                }
                catch { }
            }
            // 光看错误条数没用，得知道具体缺什么（硬件没组态、地址对不上、类型找不到…）
            // 编译消息是树状的（PLC -> 块 -> 具体行），一层层钻进叶子才看得到人话
            try
            {
                var mp = t.GetProperty("Messages");
                var root = mp == null ? null : mp.GetValue(r, null) as System.Collections.IEnumerable;
                int printed = 0;
                WalkMessages(root, sb, 0, ref printed);
            }
            catch { }
            return sb.ToString();
        }

        private static void WalkMessages(System.Collections.IEnumerable msgs, StringBuilder sb, int depth, ref int printed)
        {
            if (msgs == null || depth > 6 || printed >= 12) return;
            foreach (var m in msgs)
            {
                if (m == null) continue;
                var kp = m.GetType().GetProperty("Messages");
                var kids = kp == null ? null : kp.GetValue(m, null) as System.Collections.IEnumerable;
                bool hasChild = false;
                if (kids != null)
                {
                    foreach (var _ in kids) { hasChild = true; break; }
                }
                if (hasChild)
                {
                    WalkMessages(kids, sb, depth + 1, ref printed);
                }
                else
                {
                    sb.Append(Environment.NewLine).Append("  ")
                      .Append(PropOf(m, "State")).Append(' ')
                      .Append(PropOf(m, "Path")).Append(" | ")
                      .Append(PropOf(m, "Description"));
                    printed++;
                }
                if (printed >= 12) return;
            }
        }

        // 编译消息对象的字段名也随版本变，反射取不出来就整体摊开看
        private static string PropOf(object o, string name)
        {
            if (o == null) return "";
            try
            {
                var p = o.GetType().GetProperty(name);
                if (p == null) return "";
                var v = p.GetValue(o, null);
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        // DumpObject 把对象的可读属性全列出来：博途的编译消息在不同版本字段名不一样，
        // 与其猜，不如第一次跑就把真实字段和内容打出来
        private static string DumpObject(object o)
        {
            if (o == null) return "null";
            var sb = new StringBuilder();
            sb.Append('{').Append(o.GetType().Name).Append(": ");
            try
            {
                foreach (var p in o.GetType().GetProperties())
                {
                    string v = "";
                    try { var x = p.GetValue(o, null); v = x == null ? "null" : x.ToString(); }
                    catch { v = "<err>"; }
                    if (v.Length > 160) v = v.Substring(0, 160) + "…";
                    sb.Append(p.Name).Append('=').Append(v).Append("; ");
                }
            }
            catch { }
            sb.Append('}');
            return sb.ToString();
        }

        private static Siemens.Engineering.SW.PlcSoftware FindPlcSoftware(Siemens.Engineering.HW.Device dev)
        {
            foreach (Siemens.Engineering.HW.DeviceItem item in dev.DeviceItems)
            {
                var found = FindPlcSoftware(item);
                if (found != null) return found;
            }
            return null;
        }

        private static Siemens.Engineering.SW.PlcSoftware FindPlcSoftware(Siemens.Engineering.HW.DeviceItem item)
        {
            try
            {
                var container = item.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                if (container != null && container.Software is Siemens.Engineering.SW.PlcSoftware)
                    return (Siemens.Engineering.SW.PlcSoftware)container.Software;
            }
            catch { }
            foreach (Siemens.Engineering.HW.DeviceItem child in item.DeviceItems)
            {
                var found = FindPlcSoftware(child);
                if (found != null) return found;
            }
            return null;
        }

        private static int ExportBlocks(Siemens.Engineering.SW.Blocks.PlcBlockGroup group, string dir, string outDir, List<string> files)
        {
            int n = 0;
            foreach (Siemens.Engineering.SW.Blocks.PlcBlock b in group.Blocks)
            {
                var path = Path.Combine(dir, Safe(b.Name) + ".xml");
                b.Export(new FileInfo(path), Siemens.Engineering.ExportOptions.None);
                files.Add(Rel(outDir, path));
                n++;
                Log("block " + b.Name + " -> " + new FileInfo(path).Length);
            }
            foreach (Siemens.Engineering.SW.Blocks.PlcBlockUserGroup g in group.Groups)
                n += ExportBlocks(g, dir, outDir, files);
            // 注：系统块（PlcBlockSystemGroup.SystemBlockGroups → 系统块/程序资源，如 MB_SERVER_DB、
            // T_CONFIG_DB、MB_SERVER、MOVE_BLK_VARIANT）Openness 导得出但灌不回：
            // PlcBlockComposition.Import 报 Cannot create SW.Blocks.InstanceDB/FB/FC，
            // CreateInstanceDB 要求 FB 已在工程里（MB_SERVER 不在），UpdateProgram() 反而会清掉程序资源。
            // 所以这里不导系统块，调用缺失的实例 DB 交给构建器的引用修复（见 Builder.FixMissingInstanceRefs）。
            return n;
        }

        private static int ExportTypes(Siemens.Engineering.SW.Types.PlcTypeGroup group, string dir, string outDir, List<string> files)
        {
            int n = 0;
            foreach (Siemens.Engineering.SW.Types.PlcType t in group.Types)
            {
                var path = Path.Combine(dir, Safe(t.Name) + ".udt.xml");
                t.Export(new FileInfo(path), Siemens.Engineering.ExportOptions.None);
                files.Add(Rel(outDir, path));
                n++;
            }
            foreach (Siemens.Engineering.SW.Types.PlcTypeUserGroup g in group.Groups)
                n += ExportTypes(g, dir, outDir, files);
            return n;
        }

        private static int ExportTagTables(Siemens.Engineering.SW.Tags.PlcTagTableGroup group, string dir, string outDir, List<string> files)
        {
            int n = 0;
            foreach (Siemens.Engineering.SW.Tags.PlcTagTable t in group.TagTables)
            {
                var path = Path.Combine(dir, Safe(t.Name) + ".tags.xml");
                t.Export(new FileInfo(path), Siemens.Engineering.ExportOptions.None);
                files.Add(Rel(outDir, path));
                n++;
            }
            foreach (Siemens.Engineering.SW.Tags.PlcTagTableUserGroup g in group.Groups)
                n += ExportTagTables(g, dir, outDir, files);
            return n;
        }

        private static string DeviceJson(Siemens.Engineering.HW.Device dev, string kind, int b, int t, int g, int hmi)
        {
            var sb = new StringBuilder();
            sb.Append("{\"name\":\"").Append(JsonEscape(dev.Name)).Append("\"");
            sb.Append(",\"type\":\"").Append(JsonEscape(TypeOf(dev))).Append("\"");
            sb.Append(",\"kind\":\"").Append(kind).Append("\"");
            sb.Append(",\"blocks\":").Append(b).Append(",\"types\":").Append(t).Append(",\"tagTables\":").Append(g);
            sb.Append(",\"screens\":").Append(hmi);
            sb.Append(",\"hw\":").Append(HwJson(dev));
            sb.Append(",\"net\":").Append(NetJson(dev));
            sb.Append(",\"items\":[");
            var first = true;
            foreach (Siemens.Engineering.HW.DeviceItem it in dev.DeviceItems)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append(ItemJson(it));
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // 硬件组态清单：把设备里每个硬件项（机架、CPU、信号模块、通信模块…）拍平成
        // {"p":父路径,"n":名称,"t":TypeIdentifier,"pos":插槽号}，重建时按它逐项 PlugNew。
        // Openness 没有"整机导出/导入硬件"的通道（Device.Export 不存在、HwdProvider 会跳过
        // 所有"不受支持"的模块），只能靠 TypeIdentifier + 插槽号把机架重新插出来。
        // 网络组态清单：每条 {"p":硬件项路径,"n":节点名,"sub":子网名,"ip":IP,"mask":掩码,"io":IO 系统名}。
        // 子网/IO 系统不恢复的话，目标工程里没有 PN/IE_1 这类子网，CPU 也不是 IO 控制器，
        // 程序里 Local~PROFINET_接口_1~IODevice 这类系统常量就整片"未定义"，T_CONFIG 之类的指令全编译不过。
        // 全程反射调用 NetworkInterface/Node（不同版本命名空间有差别，避免编译期绑定）。
        private static string NetJson(Siemens.Engineering.HW.Device dev)
        {
            var list = new List<string>();
            try { CollectNet(dev.DeviceItems, "", list); } catch { }
            return "[" + string.Join(",", list.ToArray()) + "]";
        }

        private static void CollectNet(System.Collections.IEnumerable items, string parent, List<string> list)
        {
            foreach (Siemens.Engineering.HW.DeviceItem it in items)
            {
                var path = parent.Length == 0 ? it.Name : parent + "/" + it.Name;
                var ni = NetSvc(it, "NetworkInterface");
                if (ni != null)
                {
                    var ioName = "";
                    try
                    {
                        var ctrls = NetX.Prop(ni, "IoControllers");
                        if (ctrls != null)
                            foreach (var c in (System.Collections.IEnumerable)ctrls)
                            {
                                var io = NetX.Prop(c, "IoSystem");
                                if (io != null) { ioName = "" + NetX.Prop(io, "Name"); }
                                break;
                            }
                    }
                    catch { }
                    var nodes = NetX.Prop(ni, "Nodes");
                    if (nodes != null)
                        foreach (var nd in (System.Collections.IEnumerable)nodes)
                        {
                            var nm = "" + NetX.Prop(nd, "Name");
                            var sub = NetX.Prop(nd, "ConnectedSubnet");
                            var subName = sub == null ? "" : "" + NetX.Prop(sub, "Name");
                            // 以太网节点的 IP 属性名是 Address（不是 IpAddress），DP/MPI 节点上 Address 是站地址
                            var ip = NetAttr(nd, "Address");
                            var nodeType = NetAttr(nd, "NodeType");
                            if (nodeType != null && nodeType.IndexOf("Ethernet", StringComparison.OrdinalIgnoreCase) < 0) ip = "";
                            if (string.IsNullOrEmpty(ip)) ip = NetAttr(nd, "IpAddress");
                            var mask = NetAttr(nd, "SubnetMask");
                            list.Add("{\"p\":\"" + JsonEscape(path) + "\",\"n\":\"" + JsonEscape(nm)
                                     + "\",\"sub\":\"" + JsonEscape(subName) + "\",\"ip\":\"" + JsonEscape(ip)
                                     + "\",\"mask\":\"" + JsonEscape(mask) + "\",\"io\":\"" + JsonEscape(ioName) + "\"}");
                        }
                }
                try { CollectNet(it.Items, path, list); } catch { }
            }
        }

        private static string NetAttr(object node, string name)
        {
            try
            {
                var m = node.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) });
                if (m == null) return "";
                var v = m.Invoke(node, new object[] { name });
                return v == null ? "" : v.ToString();
            }
            catch { return ""; }
        }

        private static object NetSvc(object item, string typeName)
        {
            try
            {
                // DeviceItem 自带 GetService<T>()：泛型参数在方法定义上是类型参数 T，
                // 不能按 T 的名字匹配，得先在本机程序集里找到真正的服务接口类型再 MakeGenericMethod。
                var svc = NetX.Find(typeName);
                if (svc == null) return null;
                foreach (var m in item.GetType().GetMethods())
                {
                    if (m.Name != "GetService" || !m.IsGenericMethod) continue;
                    if (m.GetGenericArguments().Length != 1) continue;
                    var r = m.MakeGenericMethod(svc).Invoke(item, null);
                    if (r != null) return r;
                }
            }
            catch { }
            return null;
        }

        private static string HwJson(Siemens.Engineering.HW.Device dev)
        {
            var list = new List<string>();
            CollectHw(dev.DeviceItems, "", list);
            return "[" + string.Join(",", list.ToArray()) + "]";
        }

        private static void CollectHw(System.Collections.IEnumerable items, string parent, List<string> list)
        {
            foreach (Siemens.Engineering.HW.DeviceItem it in items)
            {
                var name = "";
                var type = "";
                int pos = 0;
                try { name = it.Name; } catch { }
                try { type = it.TypeIdentifier; } catch { }
                try { pos = it.PositionNumber; } catch { }
                var path = parent.Length == 0 ? name : parent + "/" + name;
                // 接口"操作模式"必须一起搬过去：源工程的 PROFINET 接口是 "IoController, IoDevice"
                // （既当 IO 控制器又当智能设备），程序里的 Local~PROFINET_接口_1~IODevice 这个
                // 系统常量就是由 IoDevice 这一半生成的。只建 IO 控制器的话常量不存在，
                // T_CONFIG / D_ACT_DP 所在的那一段会整片编译不过（Tag ... not defined）。
                var op = "";
                try
                {
                    var v = it.GetAttribute("InterfaceOperatingMode");
                    if (v != null) op = v.ToString();
                }
                catch { }
                list.Add("{\"p\":\"" + JsonEscape(parent) + "\",\"n\":\"" + JsonEscape(name)
                         + "\",\"t\":\"" + JsonEscape(type) + "\",\"pos\":" + pos
                         + ",\"op\":\"" + JsonEscape(op) + "\"}");
                try { CollectHw(it.Items, path, list); } catch { }
            }
        }

        private static string ItemJson(Siemens.Engineering.HW.DeviceItem it)
        {
            var sb = new StringBuilder();
            sb.Append("{\"name\":\"").Append(JsonEscape(it.Name)).Append("\"");
            sb.Append(",\"type\":\"").Append(JsonEscape(TypeOf(it))).Append("\"");
            try { sb.Append(",\"pos\":").Append(it.PositionNumber); } catch { sb.Append(",\"pos\":0"); }
            sb.Append(",\"items\":[");
            var first = true;
            foreach (Siemens.Engineering.HW.DeviceItem c in it.DeviceItems)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append(ItemJson(c));
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string TypeOf(object o)
        {
            try
            {
                var t = o as Siemens.Engineering.HW.Device;
                if (t != null) return t.TypeIdentifier;
                var i = o as Siemens.Engineering.HW.DeviceItem;
                if (i != null) return i.TypeIdentifier;
            }
            catch { }
            return "";
        }

        private static string Rel(string root, string full)
        {
            var r = Path.GetFullPath(root);
            if (!r.EndsWith("\\")) r += "\\";
            return Path.GetFullPath(full).Substring(r.Length);
        }

        private static string Safe(string name)
        {
            var sb = new StringBuilder();
            foreach (var ch in name)
                sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
            var s = sb.ToString().Trim();
            return s.Length == 0 ? "unnamed" : s;
        }

        private static string ReadHead(string path, int n)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                var buf = new byte[Math.Min(n, (int)fs.Length)];
                fs.Read(buf, 0, buf.Length);
                return Encoding.UTF8.GetString(buf);
            }
        }

        private static string ExtractAttr(string xml, string marker)
        {
            var i = xml.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) return null;
            i += marker.Length;
            var j = xml.IndexOf('"', i);
            return j < 0 ? null : xml.Substring(i, j - i);
        }

        private static string Sha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        private static string JsonField(string json, string key)
        {
            var m = System.Text.RegularExpressions.Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return "";
            return System.Text.RegularExpressions.Regex.Unescape(m.Groups[1].Value);
        }

        private static Dictionary<string, string> ParseArgs(string[] args)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--")) continue;
                var k = args[i].Substring(2);
                var v = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : "";
                d[k] = v;
            }
            return d;
        }

        private static string Req(Dictionary<string, string> opt, string key)
        {
            string v;
            if (!opt.TryGetValue(key, out v) || v == "") throw new ArgumentException("缺少参数 --" + key);
            return v;
        }

        private static int IntOpt(Dictionary<string, string> opt, string key, int def)
        {
            string v;
            if (!opt.TryGetValue(key, out v) || string.IsNullOrEmpty(v)) return def;
            int n;
            return int.TryParse(v, out n) ? n : def;
        }

        internal static string JsonEscape(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string JsonError(Exception ex)
        {
            return "{\"ok\":false,\"error\":\"" + JsonEscape(Friendly(ex)) + "\"}";
        }

        // 把 Openness 抛出来的英文异常翻译成用户看得懂、能动手处理的话。
        // 这些情况都不是“转换逻辑出错”，而是本机环境不满足博途自身的要求。
        internal static string Friendly(Exception ex)
        {
            string msg = ex == null ? "" : (ex.Message ?? "");
            string missing = MissingProducts(msg);
            if (missing != null)
            {
                return "本机没装这些博途选件/附加包：" + missing +
                       "。这份工程里用到了它们（一般是 HMI / WinCC 画面，或某个可选软件包），博途自己就拒绝打开，转换工具绕不过去。"
                     + "请在这台电脑上装好该选件，或换一台装了的电脑再转。";
            }
            if (ex is Siemens.Engineering.EngineeringSecurityException ||
                msg.IndexOf("Security error", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "博途 Openness 授权没通过：弹出的“Openness 访问”窗口 2 分钟内没有确认。"
                     + "请在窗口里点“全部选定”再确定，然后重试。";
            }
            if (ex is Siemens.Engineering.EngineeringObjectDisposedException ||
                msg.IndexOf("disposed", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "博途对象已失效（工程被关闭或博途进程异常退出），请重试一次。";
            }
            return ex == null ? "未知错误" : (ex.GetType().Name + ": " + msg);
        }

        // 博途的“缺产品”错有好几种说法，这里统一把产品名抠出来：
        //   ...add-on packages are missing: WinCC Comfort / Unified Comfort V21
        //   Required products are missing in the installation. The project cannot be opened
        //   without these products: \n WinCC Comfort / Unified Comfort
        internal static string MissingProducts(string msg)
        {
            if (msg == null) return null;
            string[] keys = new string[] {
                "these products:", "add-on packages are missing", "products are missing", "product is missing",
                "are required for this project"
            };
            int start = -1;
            for (int i = 0; i < keys.Length; i++)
            {
                int k = msg.IndexOf(keys[i], StringComparison.OrdinalIgnoreCase);
                if (k >= 0) { start = k + keys[i].Length; break; }
            }
            if (start < 0) return null;

            string tail = msg.Substring(start);
            tail = tail.TrimStart();
            if (tail.StartsWith(":")) tail = tail.Substring(1).TrimStart();
            // 只取第一段：产品名清单到换行为止
            int nl = tail.IndexOf('\r');
            if (nl < 0) nl = tail.IndexOf('\n');
            if (nl > 0) tail = tail.Substring(0, nl);
            if (tail.Length > 160) tail = tail.Substring(0, 160);
            tail = tail.Trim().TrimEnd('.').Trim();
            if (tail.Length == 0) return "（博途未列出具体产品名）";
            return tail;
        }
    }
    // ===================== HMI 通用模块（Host.cs / Builder.cs 各一份，内容必须一致）=====================
    // 全部走反射：Comfort/Basic/Advanced 的 HmiTarget 各版本都有；WinCC Unified 的
    // HmiSoftware 只有装了 WinCC Unified ES 的版本才存在，写死类型低版本宿主编译不过。
    // 目录约定：<xml根>\hmi\<设备名>\<类别>\对象名.xml
    internal static class HmiX
    {
        // 调用方把 Program.Log 挂上来，模块自己不依赖任何命名空间里的类
        internal static Action<string> Trace;

        internal static void T(string msg) { try { if (Trace != null) Trace(msg); } catch { } }

        // ---------------- 基础 ----------------

        // 一台设备上的软件容器内容（PLC 是 PlcSoftware，屏是 HmiTarget 或 HmiUnified.HmiSoftware）
        internal static object SoftwareOf(object dev)
        {
            var d = dev as Siemens.Engineering.HW.Device;
            if (d == null) return null;
            foreach (Siemens.Engineering.HW.DeviceItem it in d.DeviceItems)
            {
                var s = ItemSoftware(it);
                if (s != null) return s;
            }
            return null;
        }

        private static object ItemSoftware(Siemens.Engineering.HW.DeviceItem item)
        {
            try
            {
                var c = item.GetService<Siemens.Engineering.HW.Features.SoftwareContainer>();
                if (c != null && c.Software != null) return c.Software;
            }
            catch { }
            foreach (Siemens.Engineering.HW.DeviceItem child in item.DeviceItems)
            {
                var s = ItemSoftware(child);
                if (s != null) return s;
            }
            return null;
        }

        // 软件家族：plc / comfort / unified / ""
        internal static string Family(object sw)
        {
            if (sw == null) return "";
            string n;
            try { n = sw.GetType().FullName; } catch { return ""; }
            if (n == null) return "";
            if (n.IndexOf("PlcSoftware", StringComparison.OrdinalIgnoreCase) >= 0) return "plc";
            if (n.IndexOf("Unified", StringComparison.OrdinalIgnoreCase) >= 0) return "unified";
            if (n.StartsWith("Siemens.Engineering.HMI.", StringComparison.OrdinalIgnoreCase)) return "comfort";
            return "";
        }

        internal static object Prop(object o, string name)
        {
            if (o == null || name == null) return null;
            try
            {
                var p = o.GetType().GetProperty(name);
                if (p == null) return null;
                return p.GetValue(o, null);
            }
            catch { return null; }
        }

        internal static System.Collections.IEnumerable Items(object o)
        {
            var e = o as System.Collections.IEnumerable;
            if (e == null) return new object[0];
            return e;
        }

        // ---- HMI 与 PLC 的通信连接（NetPro 的 HmiConnection）----
        // 关键事实：屏对象（HmiTarget）的 Connections 永远是 0；真正的连接挂在
        // DeviceItem（HMI_RT_x）的 CommunicationManagement 服务上。
        // 不把这条连接带过去，变量表里的 <Connection> 就是悬空引用，导入必崩、屏必然 300+ 错。
        internal static Type FindType(string fullName)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { var t = a.GetType(fullName); if (t != null) return t; } catch { }
            }
            return null;
        }

        internal static object Service(object item, string typeName)
        {
            if (item == null) return null;
            var t = FindType(typeName);
            if (t == null) return null;
            foreach (var m in item.GetType().GetMethods())
            {
                if (m.Name != "GetService" || !m.IsGenericMethodDefinition) continue;
                if (m.GetGenericArguments().Length != 1) continue;
                try
                {
                    var svc = m.MakeGenericMethod(t).Invoke(item, null);
                    if (svc != null) return svc;
                }
                catch { }
            }
            return null;
        }

        internal static string Attr(object o, string name)
        {
            if (o == null) return "";
            try
            {
                var m = o.GetType().GetMethod("GetAttribute", new Type[] { typeof(string) });
                if (m == null) return "";
                var v = m.Invoke(o, new object[] { name });
                return v == null ? "" : Convert.ToString(v);
            }
            catch { return ""; }
        }

        // 屏的连接清单：名字|本地IP|本子网|本节点|对端设备|对端节点|对端子网|访问点|对时|对端IP
        internal static int ExportConnections(object dev, string root)
        {
            try
            {
                // 连接可能有两处：
                //   (1) 屏软件侧 HmiTarget.Connections / HmiSoftware.Connections —— 在建工程里加的“非集成连接”都在这儿；
                //   (2) NetPro 层 DeviceItem 的 CommunicationManagement.Connections —— V21 起的老工程常见。
                // 两处都收，按 名字@本地IP 去重。
                var all = new List<object>();
                var sc = Prop(SoftwareOf(dev), "Connections");
                if (sc != null) foreach (var c in Items(sc)) all.Add(c);
                WalkItems(dev, delegate (object it, string path)
                {
                    var cm0 = Service(it, "Siemens.Engineering.HW.Features.CommunicationManagement");
                    var cs0 = Prop(cm0, "Connections");
                    if (cs0 == null) return;
                    foreach (var c in Items(cs0)) all.Add(c);
                }, "");
                var lines = new List<string>();
                var seen = new HashSet<string>();
                var ownIp = NodeIp(dev, "");
                foreach (var c in all)
                {
                    var name = Attr(c, "LocalConnectionName");
                    if (name.Length == 0) name = Attr(c, "Name");
                    // V17/V18 的 Hmi.Communication.Connection 只提供 Name 属性，GetAttribute("Name")
                    // 不可用；Attr 会吞掉异常返回空串，因此最后回退读 Name 属性。
                    if (name.Length == 0) { try { name = Str(c, "Name"); } catch { } }
                    if (name.Length == 0) continue;
                    var li = Prop(c, "LocalInterface");
                    var pi = Prop(c, "PartnerInterface");
                    var pt = Prop(c, "PartnerTarget");
                    var locIp = Attr(c, "LocalAddress");
                    if (locIp.Length == 0) locIp = ownIp;
                    var key = name + "@" + locIp;
                    if (!seen.Add(key)) continue;
                    var partnerDev = pt == null ? "" : Str(pt, "Name");
                    lines.Add(string.Join("|", new string[] {
                        name,
                        locIp,
                        Attr(c, "LocalSubnetName"),
                        li == null ? "" : Str(li, "Name"),
                        partnerDev,
                        pi == null ? "" : Str(pi, "Name"),
                        Attr(c, "PartnerSubnetName"),
                        Attr(c, "AccessPoint"),
                        Attr(c, "TimeSynchronizationMode"),
                        "",    // 对端 IP：非集成连接里没有，交给构建器在目标工程里按 PLC 节点读
                        Attr(c, "Driver"),
                        Attr(c, "InterfaceType")
                    }));
                }
                if (lines.Count == 0) { T("hmi connections 导出：屏 " + Str(dev, "Name") + " 上没有连接对象"); return 0; }
                File.WriteAllLines(Path.Combine(root, "connections.txt"), lines.ToArray(), Encoding.UTF8);
                return lines.Count;
            }
            catch (Exception ex) { T("hmi connections 导出失败 " + Brief(ex)); return 0; }
        }

        // 设备第一个网络节点的 IP（没配就是空）
        internal static string NodeIp(object dev, string preferNode)
        {
            string ip = "";
            WalkItems(dev, delegate (object it, string path)
            {
                if (ip.Length > 0) return;
                var ni = Service(it, "Siemens.Engineering.HW.Features.NetworkInterface");
                var nodes = Prop(ni, "Nodes");
                if (nodes == null) return;
                foreach (var n in Items(nodes))
                {
                    var nt = Attr(n, "NodeType");
                    if (nt.IndexOf("Ethernet", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (preferNode.Length > 0 && Attr(n, "Name") != preferNode) continue;
                    var v = Attr(n, "Address");     // 以太网节点 IP 的属性名是 Address
                    if (v.Length == 0) v = Attr(n, "IpAddress");
                    if (v.Length > 0 && v != "0.0.0.0") { ip = v; return; }
                }
            }, "");
            return ip;
        }

        // 屏设备里承载 HmiTarget/HmiSoftware 的那个 DeviceItem（连接挂在它上面）
        internal static object HmiItem(object dev)
        {
            object found = null;
            WalkItems(dev, delegate (object it, string path)
            {
                if (found != null) return;
                var sw = null as object;
                try
                {
                    var c = Service(it, "Siemens.Engineering.HW.Features.SoftwareContainer");
                    sw = c == null ? null : Prop(c, "Software");
                }
                catch { }
                if (sw == null) return;
                var n = sw.GetType().Name;
                if (n == "HmiTarget" || n.IndexOf("HmiSoftware", StringComparison.OrdinalIgnoreCase) >= 0) found = it;
            }, "");
            return found;
        }

        internal delegate void ItemVisitor(object item, string path);

        internal static void WalkItems(object dev, ItemVisitor visit, string prefix)
        {
            var roots = Prop(dev, "DeviceItems");
            if (roots == null) return;
            foreach (var it in Items(roots)) WalkItem(it, visit, prefix);
        }

        private static void WalkItem(object it, ItemVisitor visit, string prefix)
        {
            var name = Str(it, "Name");
            var path = prefix.Length == 0 ? name : prefix + "/" + name;
            visit(it, path);
            var kids = Prop(it, "Items");
            if (kids == null) return;
            foreach (var k in Items(kids)) WalkItem(k, visit, path);
        }


        internal static int Count(object o)
        {
            int n = 0;
            foreach (var x in Items(o)) n++;
            return n;
        }

        internal static string Str(object o, string name)
        {
            var v = Prop(o, name);
            if (v == null) return "";
            try { return Convert.ToString(v); } catch { return ""; }
        }

        internal static string Brief(Exception e)
        {
            var ex = e;
            int guard = 0;
            while (ex.InnerException != null && guard++ < 6) ex = ex.InnerException;
            var s = ex.Message == null ? "" : ex.Message.Replace("\r", " ").Replace("\n", " ");
            if (s.Length > 180) s = s.Substring(0, 180) + "…";
            return ex.GetType().Name + ": " + s;
        }

        internal static string Sanitize(string s)
        {
            if (s == null) return "unnamed";
            var sb = new StringBuilder();
            foreach (var ch in s) sb.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch);
            var t = sb.ToString().Trim();
            return t.Length == 0 ? "unnamed" : t;
        }

        internal static string Name(object o)
        {
            var s = Str(o, "Name");
            return Sanitize(s.Length == 0 ? "unnamed" : s);
        }

        private static string RelTo(string root, string full)
        {
            var r = Path.GetFullPath(root);
            if (!r.EndsWith("\\")) r += "\\";
            return Path.GetFullPath(full).Substring(r.Length);
        }

        // ---------------- 导出 ----------------

        // 把一台 HMI 设备的用户数据导出到 root 下；返回导出的对象个数
        internal static int ExportDevice(object sw, string family, string root, List<string> files, string outDir, List<string> warnings, List<string> noted)
        {
            if (sw == null) return 0;
            int ok = 0;
            if (family == "comfort")
            {
                // 顺序照着依赖来：连接 → 变量 → 文本/图形列表 → 模板/弹出/侧滑 → 画面 → 全局元素
                ok += ExpColl(Prop(sw, "Connections"), "connections", root, files, outDir, warnings, noted);
                ok += ExpColl(Prop(Prop(sw, "TagFolder"), "TagTables"), "tags", root, files, outDir, warnings, noted);
                ok += ExpColl(Prop(sw, "TextLists"), "textlists", root, files, outDir, warnings, noted);
                // 全局 VBScript 脚本：画面上的按钮事件（如 IPAddress/ChangeConnect）按名字调用脚本函数，
                // 不导出脚本的话重建工程后屏编译报 "The referenced object does not exist."
                ok += ExpScripts(Prop(sw, "VBScriptFolder"), root, files, outDir, warnings, noted);
                // 图形列表（GraphicList）不能导：一旦枚举/导出，TIA 内部对象立刻 Dispose，
                // 整个博途进程随之崩掉（实测 2 个对象即触发 EngineeringObjectDisposedException）。
                // 屏上的图形列表内容只能靠后续专用通道补，这里必须跳过。
                // ok += ExpColl(Prop(sw, "GraphicLists"), "graphiclists", root, files, outDir, warnings, noted);
                if (noted != null) noted.Add("graphiclists=跳过（导出会崩博途）");
                ok += ExpColl(Prop(Prop(sw, "ScreenTemplateFolder"), "ScreenTemplates"), "templates", root, files, outDir, warnings, noted);
                ok += ExpColl(Prop(Prop(sw, "ScreenPopupFolder"), "ScreenPopups"), "popups", root, files, outDir, warnings, noted);
                ok += ExpColl(Prop(Prop(sw, "ScreenSlideinFolder"), "ScreenSlideins"), "slideins", root, files, outDir, warnings, noted);
                ok += ExpScreens(sw, root, files, outDir, warnings, noted);
                ok += ExpOne(Prop(sw, "ScreenGlobalElements"), Path.Combine(root, "global", "GlobalElements.xml"), files, outDir, warnings);
                ok += ExpOne(Prop(sw, "ScreenOverview"), Path.Combine(root, "global", "Overview.xml"), files, outDir, warnings);
            }
            else
            {
                // Unified：对象模型不一样（HmiScreen 没有 Export），先把能导的都导出来，
                // 同时把每个集合的规模记下来，后面按实际结构补对象级搬运
                ok += ExportGeneric(sw, root, files, outDir, warnings, noted);
            }
            return ok;
        }

        // 泛化导出：把软件对象上所有"集合型"属性里的对象挨个 Export。
        // 对 Unified 这类结构还在变化的 API 特别有用——有什么导什么，导不了记一笔。
        internal static int ExportGeneric(object sw, string root, List<string> files, string outDir, List<string> warnings, List<string> noted)
        {
            int ok = 0;
            System.Reflection.PropertyInfo[] props;
            try { props = sw.GetType().GetProperties(); } catch { return 0; }
            foreach (var p in props)
            {
                object v;
                try { v = p.GetValue(sw, null); } catch { continue; }
                if (v == null || v is string) continue;
                var coll = v as System.Collections.IEnumerable;
                if (coll == null) continue;
                int n = 0, bad = 0;
                foreach (var o in coll)
                {
                    if (o == null) { continue; }
                    n++;
                    var dir = Path.Combine(root, Sanitize(p.Name));
                    int got = ExpOne(o, Path.Combine(dir, Name(o) + ".xml"), files, outDir, warnings);
                    ok += got;
                    if (got == 0) bad++;
                }
                if (n > 0)
                {
                    string line = p.Name + "=" + n + (bad > 0 ? ("(导出失败" + bad + ")") : "");
                    if (noted != null) noted.Add(line);
                    T("hmi collective " + line);
                }
            }
            return ok;
        }

        private static int ExpColl(object coll, string cat, string root, List<string> files, string outDir, List<string> warnings, List<string> noted)
        {
            if (coll == null) return 0;
            int ok = 0, n = 0;
            var dir = Path.Combine(root, cat);
            foreach (var o in Items(coll))
            {
                if (o == null) continue;
                n++;
                // 侧滑画面之类的对象可能没有名字，几个对象都叫 unnamed 会互相撞名，
                // 撞了就按序号另存，否则后一个导不出来（"file already exists"）。
                var fp = Path.Combine(dir, Name(o) + ".xml");
                if (File.Exists(fp)) fp = Path.Combine(dir, Name(o) + "_" + n + ".xml");
                ok += ExpOne(o, fp, files, outDir, warnings);
            }
            if (noted != null) noted.Add(cat + "=" + n);
            T("hmi " + cat + " 导出 " + ok + "/" + n);
            return ok;
        }

        private static int ExpScreens(object sw, string root, List<string> files, string outDir, List<string> warnings, List<string> noted)
        {
            var folder = Prop(sw, "ScreenFolder");
            if (folder == null) return 0;
            var dir = Path.Combine(root, "screens");
            int ok = 0, n = 0;
            foreach (var s in Items(Prop(folder, "Screens")))
            {
                if (s == null) continue;
                n++;
                ok += ExpOne(s, Path.Combine(dir, Name(s) + ".xml"), files, outDir, warnings);
            }
            foreach (var f in Items(Prop(folder, "Folders")))
                if (f != null) ok += ExpFolder(f, dir, files, outDir, warnings);
            if (noted != null) noted.Add("screens=" + n);
            return ok;
        }

        private static int ExpFolder(object folder, string parent, List<string> files, string outDir, List<string> warnings)
        {
            var dir = Path.Combine(parent, Name(folder));
            int ok = 0;
            foreach (var s in Items(Prop(folder, "Screens")))
                if (s != null) ok += ExpOne(s, Path.Combine(dir, Name(s) + ".xml"), files, outDir, warnings);
            foreach (var f in Items(Prop(folder, "Folders")))
                if (f != null) ok += ExpFolder(f, dir, files, outDir, warnings);
            return ok;
        }

        // ---- 全局 VBScript 脚本：<root>\scripts\<名>.xml，用户文件夹递归成子目录 ----
        private static int ExpScripts(object scriptFolder, string root, List<string> files, string outDir, List<string> warnings, List<string> noted)
        {
            if (scriptFolder == null) return 0;
            var dir = Path.Combine(root, "scripts");
            int n = 0;
            int ok = ExpScriptColl(Prop(scriptFolder, "VBScripts"), dir, files, outDir, warnings, ref n);
            ok += ExpScriptFolders(Prop(scriptFolder, "Folders"), dir, files, outDir, warnings, ref n);
            if (noted != null) noted.Add("scripts=" + n);
            T("hmi scripts 导出 " + ok + "/" + n);
            return ok;
        }

        private static int ExpScriptFolders(object folders, string dir, List<string> files, string outDir, List<string> warnings, ref int n)
        {
            int ok = 0;
            foreach (var f in Items(folders))
            {
                if (f == null) continue;
                var sub = Path.Combine(dir, Name(f));
                ok += ExpScriptColl(Prop(f, "VBScripts"), sub, files, outDir, warnings, ref n);
                ok += ExpScriptFolders(Prop(f, "Folders"), sub, files, outDir, warnings, ref n);
            }
            return ok;
        }

        private static int ExpScriptColl(object coll, string dir, List<string> files, string outDir, List<string> warnings, ref int n)
        {
            int ok = 0;
            foreach (var o in Items(coll))
            {
                if (o == null) continue;
                n++;
                var fp = Path.Combine(dir, Name(o) + ".xml");
                if (File.Exists(fp)) fp = Path.Combine(dir, Name(o) + "_" + n + ".xml");
                ok += ExpOne(o, fp, files, outDir, warnings);
            }
            return ok;
        }

        private static int ExpOne(object o, string file, List<string> files, string outDir, List<string> warnings)
        {
            if (o == null) return 0;
            System.Reflection.MethodInfo m;
            try { m = o.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ExportOptions) }); }
            catch { m = null; }
            if (m == null)
            {
                if (warnings != null) warnings.Add("屏对象不支持导出（" + o.GetType().Name + "）：" + Path.GetFileName(file));
                return 0;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                m.Invoke(o, new object[] { new FileInfo(file), Siemens.Engineering.ExportOptions.WithDefaults });
                if (files != null) files.Add(RelTo(outDir, file));
                return 1;
            }
            catch (Exception ex)
            {
                if (warnings != null) warnings.Add("屏导出失败：" + Path.GetFileName(file) + " " + Brief(ex));
                T("hmi export fail " + file + " " + Brief(ex));
                return 0;
            }
        }

        // 工程级图片资源（MultiLingualGraphic）：V18–V20 是 project.Graphics 属性，V21 起换成
        // 项目服务 GraphicsProvider.Graphics。画面上的图形视图 / 图形按钮 / Logo 都按名字引用这些
        // 图片，不导出来的话重建工程后屏编译报 "No graphic assigned to ..."。
        internal static object GraphicsOf(object project)
        {
            if (project == null) return null;
            var g = Prop(project, "Graphics");
            if (g != null) return g;
            var prov = ServiceNamed(project, "GraphicsProvider");
            if (prov == null) return null;
            return Prop(prov, "Graphics");
        }

        // 按类型短名取服务：不同版本里同一个服务的命名空间会变（V20 与 V21 就不一样），
        // 所以不猜全名：先在已加载的程序集里按短名找到服务类型，再对 GetService<T> 做 MakeGenericMethod。
        internal static object ServiceNamed(object item, string shortTypeName)
        {
            if (item == null) return null;
            Type svcType = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] ts;
                try { ts = asm.GetTypes(); } catch { continue; }
                foreach (var tt0 in ts) { if (tt0 != null && tt0.Name == shortTypeName) { svcType = tt0; break; } }
                if (svcType != null) break;
            }
            if (svcType == null) return null;
            // 具体实现类上 GetService<T> 往往是显式接口实现，GetMethods() 看不到，得连接口一起找
            var cands = new List<System.Reflection.MethodInfo>();
            var seen = new HashSet<string>();
            for (var tt = item.GetType(); tt != null && tt != typeof(object); tt = tt.BaseType)
            {
                foreach (var iface in tt.GetInterfaces())
                {
                    if (!seen.Add(iface.FullName)) continue;
                    try { cands.AddRange(iface.GetMethods()); } catch { }
                }
            }
            cands.AddRange(item.GetType().GetMethods());
            foreach (var m in cands)
            {
                if (m.Name != "GetService" || !m.IsGenericMethodDefinition) continue;
                if (m.GetGenericArguments().Length != 1) continue;
                try
                {
                    var svc = m.MakeGenericMethod(svcType).Invoke(item, null);
                    if (svc != null) return svc;
                }
                catch { }
            }
            return null;
        }

        internal static int ExportGraphics(object project, string dir, List<string> files, string outDir, List<string> warnings)
        {
            var coll = GraphicsOf(project);
            if (coll == null) return 0;
            int ok = 0, n = 0;
            foreach (var o in Items(coll))
            {
                if (o == null) continue;
                n++;
                ok += ExpOne(o, Path.Combine(dir, Name(o) + ".xml"), files, outDir, warnings);
            }
            T("hmi pictures 导出 " + ok + "/" + n);
            return ok;
        }

        // ---------------- 导入 ----------------

        internal static int ImportDevice(object sw, string family, string root, List<string> warnings, List<string> noted)
        {
            if (sw == null || !Directory.Exists(root)) return 0;
            int ok = 0;
            if (family == "comfort")
            {
                ok += ImpColl(Prop(sw, "Connections"), "connections", root, warnings);
                ok += ImpColl(Prop(Prop(sw, "TagFolder"), "TagTables"), "tags", root, warnings);
                ok += ImpColl(Prop(sw, "TextLists"), "textlists", root, warnings);
                ok += ImportScripts(Prop(sw, "VBScriptFolder"), root, warnings);
                ok += ImpColl(Prop(sw, "GraphicLists"), "graphiclists", root, warnings);
                // 模板/弹出/侧滑要在画面之前：画面里引用了它们
                ok += ImpColl(Prop(Prop(sw, "ScreenTemplateFolder"), "ScreenTemplates"), "templates", root, warnings);
                ok += ImpColl(Prop(Prop(sw, "ScreenPopupFolder"), "ScreenPopups"), "popups", root, warnings);
                ok += ImpColl(Prop(Prop(sw, "ScreenSlideinFolder"), "ScreenSlideins"), "slideins", root, warnings);
                ok += ImpColl(Prop(Prop(sw, "ScreenFolder"), "Screens"), "screens", root, warnings);
                ok += ImpColl(Prop(sw, "ScreenGlobalElements"), "global", root, warnings);
            }
            else
            {
                ok += ImpGeneric(sw, root, warnings, noted);
            }
            return ok;
        }

        private static int ImpColl(object coll, string cat, string root, List<string> warnings)
        {
            var dir = Path.Combine(root, cat);
            if (coll == null || !Directory.Exists(dir)) return 0;
            string[] all;
            try { all = Directory.GetFiles(dir, "*.xml", SearchOption.AllDirectories); }
            catch { return 0; }
            if (all.Length == 0) return 0;
            System.Reflection.MethodInfo m = null;
            try { m = coll.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) }); }
            catch { m = null; }
            if (m == null)
            {
                if (warnings != null) warnings.Add("屏的 " + cat + " 不支持 XML 导入（该版本 Openness 没有 Import）");
                return 0;
            }
            int ok = 0;
            foreach (var f in all)
            {
                try
                {
                    m.Invoke(coll, new object[] { new FileInfo(f), Siemens.Engineering.ImportOptions.Override });
                    ok++;
                }
                catch (Exception ex)
                {
                    if (warnings != null) warnings.Add("屏导入失败：" + Path.GetFileName(f) + " " + Brief(ex));
                    T("hmi import fail " + f + " " + Brief(ex));
                }
            }
            return ok;
        }

        // ---- 全局 VBScript 脚本导入：<root>\scripts\*.xml 导进 VBScriptFolder.VBScripts，
        //      子目录对应 VBScript 用户文件夹（没有就新建） ----
        internal static int ImportScripts(object scriptFolder, string root, List<string> warnings)
        {
            if (scriptFolder == null) return 0;
            var dir = Path.Combine(root, "scripts");
            if (!Directory.Exists(dir)) return 0;
            int ok = ImpScriptDir(scriptFolder, dir, warnings);
            if (ok > 0) T("hmi scripts 导入 " + ok);
            return ok;
        }

        private static int ImpScriptDir(object folder, string dir, List<string> warnings)
        {
            int ok = ImpScriptColl(Prop(folder, "VBScripts"), dir, warnings);
            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { subs = new string[0]; }
            foreach (var sub in subs)
            {
                var nm = Path.GetFileName(sub);
                var folders = Prop(folder, "Folders");
                object uf = null;
                foreach (var f in Items(folders))
                    if (f != null && Str(f, "Name") == nm) { uf = f; break; }
                if (uf == null)
                {
                    System.Reflection.MethodInfo cm = null;
                    try { cm = folders == null ? null : folders.GetType().GetMethod("Create", new Type[] { typeof(string) }); }
                    catch { cm = null; }
                    if (cm == null)
                    {
                        if (warnings != null) warnings.Add("脚本文件夹不支持新建，已跳过：" + nm);
                        continue;
                    }
                    try { uf = cm.Invoke(folders, new object[] { nm }); }
                    catch (Exception ex)
                    {
                        if (warnings != null) warnings.Add("脚本文件夹创建失败：" + nm + " " + Brief(ex));
                        continue;
                    }
                }
                if (uf != null) ok += ImpScriptDir(uf, sub, warnings);
            }
            return ok;
        }

        private static int ImpScriptColl(object coll, string dir, List<string> warnings)
        {
            if (coll == null || !Directory.Exists(dir)) return 0;
            string[] all;
            try { all = Directory.GetFiles(dir, "*.xml", SearchOption.TopDirectoryOnly); }
            catch { return 0; }
            System.Reflection.MethodInfo m = null;
            try { m = coll.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) }); }
            catch { m = null; }
            if (m == null)
            {
                if (warnings != null) warnings.Add("该版本 Openness 不支持 VBScript 脚本导入");
                return 0;
            }
            int ok = 0;
            foreach (var f in all)
            {
                try
                {
                    m.Invoke(coll, new object[] { new FileInfo(f), Siemens.Engineering.ImportOptions.Override });
                    ok++;
                }
                catch (Exception ex)
                {
                    if (warnings != null) warnings.Add("脚本导入失败：" + Path.GetFileName(f) + " " + Brief(ex));
                    T("hmi script import fail " + f + " " + Brief(ex));
                }
            }
            return ok;
        }

        private static int ImpGeneric(object sw, string root, List<string> warnings, List<string> noted)
        {
            int ok = 0;
            string[] dirs;
            try { dirs = Directory.GetDirectories(root); }
            catch { return 0; }
            foreach (var d in dirs)
            {
                var cat = Path.GetFileName(d);
                var coll = Prop(sw, cat);
                if (coll == null) { if (noted != null) noted.Add("目标版本没有集合 " + cat); continue; }
                int n = ImpColl(coll, cat, root, warnings);
                ok += n;
                if (noted != null) noted.Add("import " + cat + "=" + n);
            }
            return ok;
        }
    }

}



namespace TiaConvHost
{
    // 反射取属性/方法的小工具：网络组态相关类型在不同版本里命名空间不同，
    // 编译期不绑定，运行期按名字取，缺了就返回 null 而不是让整个转换失败。
    internal static class NetX
    {
        public static Type Find(string name)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] ts;
                    try { ts = asm.GetTypes(); } catch { continue; }
                    foreach (var t in ts)
                        if (t.Name == name && t.Namespace != null && t.Namespace.StartsWith("Siemens.Engineering")) return t;
                }
            }
            catch { }
            return null;
        }

        // 设备可能挂在设备组里，project.Devices 只给根层的，得递归收
        internal static void CollectDevices(object project, List<Siemens.Engineering.HW.Device> acc)
        {
            CollectDevicesFrom(NetX.Prop(project, "Devices"), NetX.Prop(project, "DeviceGroups"), acc, 0);
        }

        private static void CollectDevicesFrom(object devs, object groups, List<Siemens.Engineering.HW.Device> acc, int depth)
        {
            if (depth > 8) return;
            if (devs != null)
                foreach (var d in (System.Collections.IEnumerable)devs)
                    if (d is Siemens.Engineering.HW.Device) acc.Add((Siemens.Engineering.HW.Device)d);
            if (groups != null)
                foreach (var g in (System.Collections.IEnumerable)groups)
                    CollectDevicesFrom(NetX.Prop(g, "Devices"), NetX.Prop(g, "Groups"), acc, depth + 1);
        }

        public static object Prop(object o, string name)
        {
            try
            {
                var p = o.GetType().GetProperty(name);
                return p == null ? null : p.GetValue(o, null);
            }
            catch { return null; }
        }

        public static object Call(object o, string name, params object[] args)
        {
            try
            {
                var m = o.GetType().GetMethod(name);
                return m == null ? null : m.Invoke(o, args);
            }
            catch { return null; }
        }
    }
}
