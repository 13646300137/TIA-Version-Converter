// TIA Project Builder —— 用目标版本 Openness 直接把导出的程序对象重建成一套完整工程（.apXX）。
// 不是导入包：输出是目标版本的工程目录，双击工程文件即可打开。
// 用法：TIAProjectBuilder.exe --api <PublicAPI目录> --out <输出父目录> --name <工程名> --xml <XML目录> --manifest <manifest.json>
// 输出一行 JSON 给调用方。
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace TiaProjectBuilder
{
    internal static class Program
    {
        private static string _apiDir;
        // 构建阶段是否跳过"屏变量表"导入。降版时目标工程里的集成连接建不出来，
        // 符号变量一定解析失败，硬导会让博途 Dispose；改成两步：先建工程，补好站绑定再导变量。
        internal static bool SkipTags;
        // 降版时改写后的绝对寻址屏变量源目录（--hmitags）：构建阶段不导原符号变量表，
        // 改为在本次创建会话里直接导改写后的变量表并随工程一次性保存，避免后续二次保存破坏 PLF 补丁。
        internal static string HmiTagSrc;

        // 供连接模板按版本分目录时读取（templates\V20 等）
        internal static string ApiDir { get { return _apiDir; } }
        // 用 object 存，避免 Program 类型在 Main 执行前就解析 Siemens.Engineering 程序集。
        private static object _sharedTia;

        // 调试日志：只在设了 TIA_BUILDER_LOG=1 时写到临时目录，正常跑不留痕迹
        private static string _stage = "";
        private static readonly List<string> _notes = new List<string>();
        private static readonly List<string> _logTail = new List<string>();
        private static bool _traceOn = false;
        private static bool _poisoned = false;

        internal static bool PoISONED
        {
            get { return _poisoned; }
            set { _poisoned = value; }
        }

        private static void ResetDiag(string op)
        {
            _stage = "";
            _notes.Clear();
            _logTail.Clear();
            _poisoned = false;
            _traceOn = true;
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "tia-builder.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " === " + op + " ===\r\n", new UTF8Encoding(false));
            }
            catch { }
        }

        private static void SetStage(string s)
        {
            _stage = s;
            Log("== " + s + " ==");
        }

        internal static void Note(string msg)
        {
            try
            {
                if (_notes.Count < 80) _notes.Add(msg);
                Log("NOTE " + msg);
            }
            catch { }
        }

        internal static bool IsDisposedError(Exception ex)
        {
            if (ex == null) return false;
            if (ex is Siemens.Engineering.EngineeringObjectDisposedException || ex is ObjectDisposedException) return true;
            var m = ex.Message ?? "";
            return m.IndexOf("disposed", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void Log(string msg)
        {
            try
            {
                if (!_traceOn && Environment.GetEnvironmentVariable("TIA_BUILDER_LOG") != "1") return;
                string line = DateTime.Now.ToString("HH:mm:ss") + " " + msg;
                if (_logTail.Count >= 120) _logTail.RemoveAt(0);
                _logTail.Add(line);
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "tia-builder.log"),
                    line + Environment.NewLine, new UTF8Encoding(false));
            }
            catch { }
        }

        private static void DisposeShared()
        {
            try
            {
                var t = _sharedTia as Siemens.Engineering.TiaPortal;
                if (t != null) t.Dispose();
            }
            catch { }
            _sharedTia = null;
        }

        private static int Main(string[] args)
        {
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
                var opt = ParseArgs(args);
                SkipTags = Array.IndexOf(args, "--no-tags") >= 0;
                HmiTagSrc = opt.ContainsKey("hmitags") ? opt["hmitags"] : "";
                _apiDir = opt.ContainsKey("api") ? opt["api"] : FindApiDir();
                HmiX.Trace = Log;
                AppDomain.CurrentDomain.AssemblyResolve += Resolve;
                if (opt.ContainsKey("serve")) return Serve(opt);
                return Run(opt);
            }
            catch (Exception ex)
            {
                Console.WriteLine(JsonError(ex));
                return 2;
            }
            finally
            {
                try { DisposeShared(); } catch { }
            }
        }

        // Serve 常驻模式：同一个目标版本的博途实例反复建工程，省掉每次 40 秒以上的冷启动。
        // 请求目录里放 request.json，处理完写 result.json；空闲超时自行退出，释放授权。
        private static int Serve(Dictionary<string, string> opt)
        {
            var dir = Req(opt, "dir");
            int idleSec = opt.ContainsKey("idle") ? int.Parse(opt["idle"]) : 900;
            Directory.CreateDirectory(dir);
            var reqPath = Path.Combine(dir, "request.json");
            var resPath = Path.Combine(dir, "result.json");
            var pidPath = Path.Combine(dir, "builder.pid");
            File.WriteAllText(pidPath, System.Diagnostics.Process.GetCurrentProcess().Id.ToString());
            File.AppendAllText(Path.Combine(dir, "builder.log"),
                DateTime.Now.ToString("HH:mm:ss") + " serve started pid=" + System.Diagnostics.Process.GetCurrentProcess().Id + " idle=" + idleSec + "s\r\n", Encoding.UTF8);

            var lastWork = DateTime.UtcNow;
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
                        var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        o["out"] = JsonField(body, "out");
                        o["name"] = JsonField(body, "name");
                        o["xml"] = JsonField(body, "xml");
                        o["manifest"] = JsonField(body, "manifest");
                        o["op"] = JsonField(body, "op");
                        o["src"] = JsonField(body, "src");
                        string result;
                        try { result = BuildJson(o); }
                        catch (Exception ex)
                        {
                            result = JsonError(ex);
                            try { DisposeShared(); } catch { }
                            _sharedTia = null;
                        }
                        var tmp = resPath + ".tmp";
                        File.WriteAllText(tmp, result, new UTF8Encoding(false));
                        File.Move(tmp, resPath);
                        lastWork = DateTime.UtcNow;
                    }
                    else if (idleSec > 0 && (DateTime.UtcNow - lastWork).TotalSeconds >= idleSec)
                    {
                        try { DisposeShared(); } catch { }
                        try { if (File.Exists(pidPath)) File.Delete(pidPath); } catch { }
                        return 0;
                    }
                }
                catch (Exception ex)
                {
                    File.AppendAllText(Path.Combine(dir, "builder.log"), DateTime.Now.ToString("HH:mm:ss") + " loop ERROR " + ex.Message + "\r\n", Encoding.UTF8);
                }
                System.Threading.Thread.Sleep(1000);
            }
        }

        private static string JsonField(string json, string key)
        {
            var m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            return m.Success ? Regex.Unescape(m.Groups[1].Value) : "";
        }

        private static Assembly Resolve(object sender, ResolveEventArgs e)
        {
            try
            {
                var simple = new AssemblyName(e.Name).Name;
                var p = Path.Combine(_apiDir, simple + ".dll");
                // V21 把 Siemens.Engineering 拆成 Base，两个方向都兜一层
                if (!File.Exists(p) && simple == "Siemens.Engineering")
                    p = Path.Combine(_apiDir, "Siemens.Engineering.Base.dll");
                if (!File.Exists(p) && simple == "Siemens.Engineering.Base")
                    p = Path.Combine(_apiDir, "Siemens.Engineering.dll");
                return File.Exists(p) ? Assembly.LoadFrom(p) : null;
            }
            catch { return null; }
        }

        private static string FindApiDir()
        {
            // 构建器是按目标版本各出一份的（TIAProjectBuilder20.exe / ...211.exe），
            // 目标版本必须由 exe 名决定：本机装着 V21.1 时，V20 的那份要是也挑到 V21.1，
            // 建出来的工程就变成 V21.1，“降版”等于没降。
            var want = WantedLabel();
            var best = "";
            foreach (var drive in new[] { "C:", "D:", "E:", "F:" })
            {
                foreach (var baseDir in new[] { @"\Program Files\Siemens\Automation", @"\Program Files (x86)\Siemens\Automation" })
                {
                    var root = drive + baseDir;
                    if (!Directory.Exists(root)) continue;
                    foreach (var portal in Directory.GetDirectories(root, "Portal V*"))
                    {
                        var pub = Path.Combine(portal, "PublicAPI");
                        if (!Directory.Exists(pub)) continue;
                        foreach (var v in Directory.GetDirectories(pub))
                        {
                            var net48 = Path.Combine(v, "net48");
                            var cand = File.Exists(Path.Combine(net48, "Siemens.Engineering.dll")) ||
                                       File.Exists(Path.Combine(net48, "Siemens.Engineering.Base.dll")) ? net48 : v;
                            if (!File.Exists(Path.Combine(cand, "Siemens.Engineering.dll")) &&
                                !File.Exists(Path.Combine(cand, "Siemens.Engineering.Base.dll"))) continue;
                            if (want != "")
                            {
                                // 目录里的版本标签 V21.1 → 211；V21 → 21
                                foreach (var seg in cand.Split('\\'))
                                {
                                    if (seg.Length > 1 && (seg[0] == 'V' || seg[0] == 'v') && char.IsDigit(seg[1])
                                        && seg.Substring(1).Replace(".", "") == want)
                                        return cand;
                                }
                                continue;
                            }
                            if (string.CompareOrdinal(cand, best) > 0) best = cand;
                        }
                    }
                }
            }
            if (best == "") throw new InvalidOperationException("未找到目标版本的 Openness 程序集（want=" + want + "）");
            return best;
        }

        // 从自己的 exe 名里取目标版本标签：TIAProjectBuilder20.exe → "20"，TIAProjectBuilder211.exe → "211"
        private static string WantedLabel()
        {
            try
            {
                var n = Path.GetFileNameWithoutExtension(System.Reflection.Assembly.GetExecutingAssembly().Location);
                var m = Regex.Match(n, "(\\d+)$");
                return m.Success ? m.Groups[1].Value : "";
            }
            catch { return ""; }
        }

        private static int Run(Dictionary<string, string> opt)
        {
            var json = BuildJson(opt);
            Console.WriteLine(json);
            return json.StartsWith("{\"ok\":true") ? 0 : 3;
        }

        // 编译结果（结构化，进 --op tags 的 JSON 回执）
        internal class CompileInfo
        {
            public string Name = "";
            public string Kind = "hmi";     // plc / hmi
            public string State = "";
            public int Errors = 0;
            public int Warnings = 0;
            public List<string> Messages = new List<string>();
        }

        // CompileCollect：编译一个软件对象（PLC 或屏）并收集结果。
        // 屏（Comfort 的 HmiTarget / Unified 的 HmiSoftware）与 PLC 没有共同基类，
        // 统一走 IEngineeringServiceProvider → ICompilable。
        private static CompileInfo CompileCollect(object sw, string kind)
        {
            var ci = new CompileInfo { Kind = kind };
            if (sw == null) return ci;
            try { var np = sw.GetType().GetProperty("Name"); if (np != null) ci.Name = Convert.ToString(np.GetValue(sw, null)); } catch { }
            object res = null;
            try
            {
                Siemens.Engineering.Compiler.ICompilable comp = null;
                var svc = sw as Siemens.Engineering.IEngineeringServiceProvider;
                if (svc != null) comp = svc.GetService<Siemens.Engineering.Compiler.ICompilable>();
                if (comp == null)
                {
                    var psw = sw as Siemens.Engineering.SW.PlcSoftware;
                    if (psw != null) comp = psw.GetService<Siemens.Engineering.Compiler.ICompilable>();
                }
                if (comp == null)
                {
                    Log("compile ERROR " + ci.Name + "（没有编译服务）");
                    ci.State = "Error";
                    ci.Errors = 1;
                    ci.Messages.Add("没有找到编译服务（ICompilable）");
                    return ci;
                }
                res = comp.Compile();
            }
            catch (Exception ex)
            {
                Log("compile ERROR " + ci.Name + " " + ex.Message);
                ci.State = "Error";
                ci.Errors = 1;
                ci.Messages.Add(ex.Message);
                return ci;
            }
            if (res == null)
            {
                Log("compile ERROR " + ci.Name + "（编译服务未返回结果）");
                ci.State = "Error";
                ci.Errors = 1;
                ci.Messages.Add("编译服务没有返回结果");
                return ci;
            }
            try
            {
                ci.State = PropOf(res, "State");
                var pe = res.GetType().GetProperty("ErrorCount");
                if (pe != null) ci.Errors = Convert.ToInt32(pe.GetValue(res, null) ?? 0);
                var pw = res.GetType().GetProperty("WarningCount");
                if (pw != null) ci.Warnings = Convert.ToInt32(pw.GetValue(res, null) ?? 0);
                var pm = res.GetType().GetProperty("Messages");
                var root = pm == null ? null : pm.GetValue(res, null) as System.Collections.IEnumerable;
                CollectCompileMessages(root, ci.Messages, 0, "");
            }
            catch (Exception ex)
            {
                Log("compile ERROR reading result " + ci.Name + " " + ex.Message);
                ci.State = "Error";
                ci.Errors = 1;
                ci.Messages.Add("读取编译结果失败：" + ex.Message);
            }
            try { Log("compile " + ci.Name + " " + DescribeResult(res)); } catch { }
            return ci;
        }

        // CollectCompileMessages：只收叶子里的 Error / Warning（最多 80 条），成功和提示信息不要
        private static void CollectCompileMessages(System.Collections.IEnumerable msgs, List<string> outp, int depth, string parentPath)
        {
            if (msgs == null || depth > 6 || outp.Count >= 80) return;
            foreach (var m in msgs)
            {
                if (m == null) continue;
                string nodePath = PropOf(m, "Path");
                if (string.IsNullOrEmpty(nodePath)) nodePath = parentPath;
                else if (!string.IsNullOrEmpty(parentPath) && !string.Equals(nodePath, parentPath)) nodePath = parentPath + "/" + nodePath;
                var kp = m.GetType().GetProperty("Messages");
                var kids = kp == null ? null : kp.GetValue(m, null) as System.Collections.IEnumerable;
                bool hasChild = false;
                if (kids != null) { foreach (var _ in kids) { hasChild = true; break; } }
                if (hasChild) { CollectCompileMessages(kids, outp, depth + 1, nodePath); }
                else
                {
                    var st = PropOf(m, "State");
                    if (st == "Error" || st == "Warning")
                    {
                        outp.Add(st + " " + nodePath + " | " + PropOf(m, "Description"));
                    }
                }
                if (outp.Count >= 80) return;
            }
        }

        // TagsOnlyJson：屏转换——往已存在的目标工程里补导屏变量表，可选顺带编译 PLC / 屏。
        // 变量表是“绝对寻址”版本（tiaconv 导出后改写的），不依赖连接的伙伴站。
        // 用法：TIAProjectBuilderXX.exe --op tags --project <目标工程.ap20> --xml <屏变量源目录> [--save] [--compile]
        private static string TagsOnlyJson(Dictionary<string, string> opt)
        {
            var projPath = Req(opt, "project");
            var xmlDir = Req(opt, "xml");
            var doSave = opt.ContainsKey("save");
            var doCompile = opt.ContainsKey("compile");
            var tia = _sharedTia as Siemens.Engineering.TiaPortal;
            if (tia == null)
            {
                tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                _sharedTia = tia;
            }
            var project = tia.Projects.Open(new FileInfo(projPath));
            var warnings = new List<string>();
            var cis = new List<CompileInfo>();
            int ok = 0, devs = 0;
            try
            {
                // 先把设备名抄下来：导入变量表会让博途重建屏对象，之前取到的 Device 包装随即失效
                // （继续用同一个 foreach 枚举器会抛 EngineeringObjectDisposedException: DeviceImpl），
                // 所以每台设备导入前都按名字重新从 project.Devices 取一次最新对象。
                var devNames = new List<string>();
                foreach (Siemens.Engineering.HW.Device d in project.Devices) devNames.Add(d.Name);
                foreach (var dn in devNames)
                {
                    Siemens.Engineering.HW.Device dev = null;
                    foreach (Siemens.Engineering.HW.Device d in project.Devices)
                    {
                        if (d.Name == dn) { dev = d; break; }
                    }
                    if (dev == null) continue;
                    var sw = HmiX.SoftwareOf(dev);
                    if (sw == null || HmiX.Prop(sw, "TagFolder") == null) continue;
                    var root = Path.Combine(Path.Combine(xmlDir, "hmi"), dev.Name);
                    if (!Directory.Exists(Path.Combine(root, "tags"))) continue;
                    devs++;
                    var n = HmiX.ImportTagsSafely(sw, root, warnings);
                    ok += n;
                    HmiX.T("tags-only " + dn + " 导入 " + n);
                }
                if (doCompile)
                {
                    var onlyHmi = Environment.GetEnvironmentVariable("TIA_BUILDER_ONLY_HMI");
                    foreach (Siemens.Engineering.HW.Device dev in project.Devices)
                    {
                        if (!string.IsNullOrEmpty(onlyHmi) && dev.Name != onlyHmi) continue;
                        var hsw = HmiX.SoftwareOf(dev);
                        if (hsw != null && HmiX.Prop(hsw, "TagFolder") != null)
                        {
                            try
                            {
                                var sf = HmiX.Prop(hsw, "VBScriptFolder");
                                var sn = new List<string>();
                                if (sf != null) foreach (var s in HmiX.Items(HmiX.Prop(sf, "VBScripts"))) sn.Add(Convert.ToString(HmiX.Prop(s, "Name")));
                                Log("compile hmi " + dev.Name + " scripts=[" + string.Join(",", sn.ToArray()) + "]");
                            }
                            catch (Exception exD) { Log("compile hmi script list err " + exD.Message); }
                            var reRoot = Environment.GetEnvironmentVariable("TIA_BUILDER_REIMPORT");
                            if (!string.IsNullOrEmpty(reRoot))
                            {
                                var reDir = Path.Combine(reRoot, dev.Name);
                                if (Directory.Exists(reDir))
                                {
                                    try
                                    {
                                        int rc = HmiX.ImpColl(HmiX.Prop(hsw, "Connections"), "connections", reDir, warnings);
                                        int rp = HmiX.ImpColl(HmiX.Prop(HmiX.Prop(hsw, "ScreenPopupFolder"), "ScreenPopups"), "popups", reDir, warnings);
                                        int rs = HmiX.ImpScriptDir(HmiX.Prop(hsw, "VBScriptFolder"), Path.Combine(reDir, "scripts"), warnings);
                                        Log("reimport hmi " + dev.Name + " conns=" + rc + " popups=" + rp + " scripts=" + rs);
                                    }
                                    catch (Exception exRe) { Log("reimport err " + exRe.Message); }
                                }
                            }
                            var dumpDir = Environment.GetEnvironmentVariable("TIA_BUILDER_DUMP_HMI");
                            if (!string.IsNullOrEmpty(dumpDir))
                            {
                                try
                                {
                                    var ddir = Path.Combine(dumpDir, dev.Name);
                                    Directory.CreateDirectory(ddir);
                                    int dn2 = HmiX.ExportDevice(hsw, "comfort", ddir, new List<string>(), dumpDir, warnings, new List<string>());
                                    Log("dump hmi " + dev.Name + " -> " + dn2);
                                }
                                catch (Exception exDump) { Log("dump hmi err " + exDump.Message); }
                            }
                            cis.Add(CompileCollect(hsw, "hmi"));
                            continue;
                        }
                        var psw = FindPlcSoftware(dev);
                        if (psw != null) cis.Add(CompileCollect(psw, "plc"));
                    }
                }
                if (doSave) { project.Save(); HmiX.T("tags-only saved"); }
            }
            finally
            {
                try { project.Close(); } catch { }
            }
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"devices\":").Append(devs).Append(",\"imported\":").Append(ok).Append(",\"warnings\":[");
            for (int i = 0; i < warnings.Count; i++) { if (i > 0) sb.Append(","); sb.Append('"').Append(JsonEscape(warnings[i])).Append('"'); }
            sb.Append("],\"compile\":[");
            for (int i = 0; i < cis.Count; i++)
            {
                if (i > 0) sb.Append(",");
                var c = cis[i];
                sb.Append("{\"name\":\"").Append(JsonEscape(c.Name)).Append("\",\"kind\":\"").Append(JsonEscape(c.Kind))
                  .Append("\",\"state\":\"").Append(JsonEscape(c.State)).Append("\",\"errors\":").Append(c.Errors)
                  .Append(",\"warnings\":").Append(c.Warnings).Append(",\"messages\":[");
                for (int j = 0; j < c.Messages.Count; j++)
                {
                    if (j > 0) sb.Append(",");
                    sb.Append('"').Append(JsonEscape(c.Messages[j])).Append('"');
                }
                sb.Append("]}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // PromoteJson 升版快速通道：目标版本直接打开旧工程、升级后另存，
        // 不经过“导出 XML→改写版本→重建”，对象和硬件组态原样保留，速度也快得多。
        private static string PromoteJson(Dictionary<string, string> opt)
        {
            var outRoot = Req(opt, "out");
            var name = Req(opt, "name");
            var src = Req(opt, "src");
            if (!File.Exists(src)) throw new InvalidOperationException("源工程不存在：" + src);
            Directory.CreateDirectory(outRoot);

            var tia = _sharedTia as Siemens.Engineering.TiaPortal;
            if (tia == null)
            {
                tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                _sharedTia = tia;
            }

            string apFile = "";
            var project = tia.Projects.OpenWithUpgrade(new FileInfo(src));
            try
            {
                project.SaveAs(new DirectoryInfo(outRoot));
            }
            finally
            {
                try { project.Close(); } catch { }
            }

            var files = Directory.GetFiles(outRoot, "*.ap*", SearchOption.AllDirectories);
            if (files.Length > 0) apFile = files[0];
            var dir = apFile == "" ? outRoot : Path.GetDirectoryName(apFile);
            return "{\"ok\":true,\"project\":\"" + JsonEscape(apFile) +
                   "\",\"dir\":\"" + JsonEscape(dir) + "\",\"blocks\":0,\"failed\":[]}";
        }

        // SysxJson：把源工程的“系统块组”（程序资源：MB_SERVER / MB_SERVER_DB / T_CONFIG_DB 等）导成 XML。
        // 这些块 Openness 导得出但没有普通 Blocks.Import 入口，降版时用来研究/补建。
        // 用法：TIAProjectBuilderXX.exe --op sysx --project <源工程> --out <目录>
        private static string SysxJson(Dictionary<string, string> opt)
        {
            var projPath = Req(opt, "project");
            var outDir = Req(opt, "out");
            Directory.CreateDirectory(outDir);
            var tia = _sharedTia as Siemens.Engineering.TiaPortal;
            if (tia == null)
            {
                tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                _sharedTia = tia;
            }
            var project = tia.Projects.Open(new FileInfo(projPath));
            var names = new List<string>();
            try
            {
                foreach (Siemens.Engineering.HW.Device d in project.Devices)
                {
                    object psw = FindPlcSoftware(d);
                    if (psw == null) continue;
                    var sbg = HmiX.Prop(HmiX.Prop(psw, "BlockGroup"), "SystemBlockGroups");
                    Log("sysx device " + d.Name + " sbg=" + (sbg == null ? "null" : (sbg.GetType().FullName + " count=" + HmiX.Count(sbg))));
                    if (sbg != null) ExportSysGroup(sbg, outDir, names, 0);
                }
            }
            finally { try { project.Close(); } catch { } }
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"blocks\":[");
            for (int i = 0; i < names.Count; i++) { if (i > 0) sb.Append(","); sb.Append('"').Append(JsonEscape(names[i])).Append('"'); }
            sb.Append("]}");
            return sb.ToString();
        }

        private static System.Collections.Generic.IEnumerable<object> BoxItems(object o)
        {
            if (o == null) yield break;
            var e = o as System.Collections.IEnumerable;
            if (e != null) { foreach (var x in e) yield return x; yield break; }
            int n = 0; try { var cv = HmiX.Prop(o, "Count"); if (cv != null) n = Convert.ToInt32(cv); } catch { }
            PropertyInfo idx = null;
            foreach (var p in o.GetType().GetProperties())
                if (p.Name == "Item" && p.GetIndexParameters().Length == 1) { idx = p; break; }
            if (idx == null) yield break;
            for (int i = 0; i < n; i++)
            {
                object v = null; try { v = idx.GetValue(o, new object[] { i }); } catch { }
                yield return v;
            }
        }

        private static void DumpGroup(object grp, int depth)
        {
            if (grp == null || depth > 6) return;
            Log(new string(' ', depth * 2) + "组 " + HmiX.Str(grp, "Name") + " [" + grp.GetType().Name + "]");
            foreach (var b in BoxItems(HmiX.Prop(grp, "Blocks")))
                if (b != null) Log(new string(' ', depth * 2 + 2) + HmiX.Str(b, "Name") + " [" + b.GetType().Name + "]");
            foreach (var s in BoxItems(HmiX.Prop(grp, "Groups"))) DumpGroup(s, depth + 1);
        }

        private static void ExportSysGroup(object g, string outDir, List<string> names, int depth)
        {
            if (g == null || depth > 6) return;
            var tn = g.GetType().Name;
            if (tn.EndsWith("Composition"))
            {
                Log("sysx composition " + tn);
                foreach (var it in BoxItems(g)) ExportSysGroup(it, outDir, names, depth + 1);
                return;
            }
            var blocks = HmiX.Prop(g, "Blocks");
            Log("sysx group " + tn + " name=" + HmiX.Str(g, "Name") + " depth=" + depth + " blocks=" + (blocks == null ? "null" : blocks.GetType().Name));
            if (depth == 0)
                foreach (var pr in g.GetType().GetProperties())
                {
                    string v; try { var val = pr.GetValue(g, null); v = val == null ? "null" : (val is System.Collections.IEnumerable && !(val is string) ? (val.GetType().Name + "#" + HmiX.Count(val)) : val.ToString()); } catch (Exception ex) { v = "ERR:" + ex.GetType().Name; }
                    Log("  sysx prop " + pr.Name + " (" + pr.PropertyType.Name + ") = " + v);
                }
            if (blocks != null)
            {
                foreach (var b in BoxItems(blocks))
                {
                    if (b == null) continue;
                    var nm = HmiX.Str(b, "Name");
                    if (string.IsNullOrEmpty(nm)) continue;
                    try
                    {
                        var path = Path.Combine(outDir, nm + ".xml");
                        var m = b.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ExportOptions) });
                        if (m == null) continue;
                        m.Invoke(b, new object[] { new FileInfo(path), Siemens.Engineering.ExportOptions.None });
                        names.Add(nm);
                        Log("sysx 导出 " + nm + " size=" + new FileInfo(path).Length);
                    }
                    catch (Exception ex) { Log("sysx 导出失败 " + nm + " " + HmiX.Brief(ex)); }
                }
            }
            foreach (var pn in new[] { "Groups", "SystemBlockGroups" })
            {
                var subs = HmiX.Prop(g, pn);
                if (subs == null) continue;
                foreach (var s in BoxItems(subs)) ExportSysGroup(s, outDir, names, depth + 1);
            }
        }

        private static string FullMsg(Exception e)
        {
            var sb = new StringBuilder();
            for (var x = e; x != null; x = x.InnerException)
                sb.Append(x.GetType().Name).Append(": ").Append((x.Message ?? "").Replace("\r", " ").Replace("\n", " ")).Append(" || ");
            return sb.ToString();
        }

        private static string ExpBlkJson(Dictionary<string, string> opt)
        {
            var projPath = Req(opt, "project");
            var nm = Req(opt, "name");
            var outDir = Req(opt, "out");
            Directory.CreateDirectory(outDir);
            var tia = _sharedTia as Siemens.Engineering.TiaPortal;
            if (tia == null)
            {
                tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                _sharedTia = tia;
            }
            var project = tia.Projects.Open(new FileInfo(projPath));
            string res = "{\"ok\":false}";
            try
            {
                foreach (Siemens.Engineering.HW.Device d in project.Devices)
                {
                    var psw = FindPlcSoftware(d);
                    if (psw == null) continue;
                    object apsw = psw;
                    object blk = null;
                    var blocks = HmiX.Prop(HmiX.Prop(apsw, "BlockGroup"), "Blocks");
                    foreach (var b in BoxItems(blocks)) if (string.Equals(HmiX.Str(b, "Name"), nm, StringComparison.OrdinalIgnoreCase)) { blk = b; break; }
                    if (blk == null) { res = "{\"ok\":false,\"err\":\"block not found\"}"; continue; }
                    var path = Path.Combine(outDir, nm + ".xml");
                    var m = blk.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ExportOptions) });
                    m.Invoke(blk, new object[] { new FileInfo(path), Siemens.Engineering.ExportOptions.None });
                    res = "{\"ok\":true,\"file\":\"" + JsonEscape(path) + "\",\"size\":" + new FileInfo(path).Length + "}";
                }
            }
            finally { try { project.Close(); } catch { } }
            return res;
        }

        // 用法：TIAProjectBuilderXX.exe --op impxml --project <目标工程> --xml <xml目录>
        private static string ImpXmlJson(Dictionary<string, string> opt)
        {
            var projPath = Req(opt, "project");
            var xmlDir = Req(opt, "xml");
            var tia = _sharedTia as Siemens.Engineering.TiaPortal;
            if (tia == null)
            {
                tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                _sharedTia = tia;
            }
            var project = tia.Projects.Open(new FileInfo(projPath));
            var imported = new List<string>();
            var errs = new List<string>();
            try
            {
                foreach (Siemens.Engineering.HW.Device d in project.Devices)
                {
                    var psw = FindPlcSoftware(d);
                    if (psw == null) continue;
                    object apsw = psw;
                    var files = new List<string>(Directory.GetFiles(xmlDir, "*.xml"));
                    // FB 先于实例 DB
                    files.Sort((a, b) => Rank(a).CompareTo(Rank(b)));
                    foreach (var f in files)
                    {
                        var fn = Path.GetFileName(f);
                        string e1 = null;
                        try
                        {
                            var m = apsw.GetType().GetProperty("BlockGroup").GetValue(apsw, null);
                            var blocks = HmiX.Prop(m, "Blocks");
                            var im = blocks.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) });
                            im.Invoke(blocks, new object[] { new FileInfo(f), Siemens.Engineering.ImportOptions.None });
                            imported.Add(fn); Log("impxml 导入成功(normal) " + fn);
                            continue;
                        }
                        catch (Exception ex) { e1 = FullMsg(ex); Log("impxml normal 失败 " + fn + " : " + e1); }
                        // 退而求其次：灌进系统块组（程序资源）
                        try
                        {
                            var sbg = HmiX.Prop(HmiX.Prop(apsw, "BlockGroup"), "SystemBlockGroups");
                            bool done = false;
                            foreach (var grp in BoxItems(sbg))
                            {
                                var bl = HmiX.Prop(grp, "Blocks");
                                if (bl == null) continue;
                                var im = bl.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) });
                                if (im == null) continue;
                                try { im.Invoke(bl, new object[] { new FileInfo(f), Siemens.Engineering.ImportOptions.None }); imported.Add(fn); Log("impxml 导入成功(sysgrp) " + fn); done = true; break; }
                                catch (Exception ex) { Log("impxml sysgrp 失败 " + fn + " : " + FullMsg(ex)); }
                            }
                            if (!done) errs.Add(fn + " : " + e1);
                        }
                        catch (Exception ex) { errs.Add(fn + " : " + e1 + " | " + HmiX.Brief(ex)); }
                    }
                    // 汇报导入后系统块组里有哪些块
                    try
                    {
                        var sbg = HmiX.Prop(HmiX.Prop(apsw, "BlockGroup"), "SystemBlockGroups");
                        foreach (var grp in BoxItems(sbg))
                        {
                            Log("impxml 组 " + HmiX.Str(grp, "Name"));
                            foreach (var b in BoxItems(HmiX.Prop(grp, "Blocks"))) Log("  impxml 块 " + HmiX.Str(b, "Name") + " [" + b.GetType().Name + "]");
                        }
                        Log("impxml 顶层块：");
                        DumpGroup(HmiX.Prop(apsw, "BlockGroup"), 1);
                    }
                    catch (Exception ex) { Log("impxml dump 失败 " + HmiX.Brief(ex)); }
                }
                try { project.Save(); Log("impxml 已保存工程"); } catch (Exception ex) { Log("impxml 保存失败 " + HmiX.Brief(ex)); }
            }
            finally { try { project.Close(); } catch { } }
            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"imported\":[");
            for (int i = 0; i < imported.Count; i++) { if (i > 0) sb.Append(","); sb.Append('"').Append(JsonEscape(imported[i])).Append('"'); }
            sb.Append("],\"errors\":[");
            for (int i = 0; i < errs.Count; i++) { if (i > 0) sb.Append(","); sb.Append('"').Append(JsonEscape(errs[i])).Append('"'); }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string ReplBlkJson(Dictionary<string, string> opt)
        {
            var projPath = Req(opt, "project");
            var nm = Req(opt, "name");
            var xml = Req(opt, "xml");
            var tia = _sharedTia as Siemens.Engineering.TiaPortal;
            if (tia == null)
            {
                tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                _sharedTia = tia;
            }
            var project = tia.Projects.Open(new FileInfo(projPath));
            var log = new StringBuilder();
            try
            {
                foreach (Siemens.Engineering.HW.Device d in project.Devices)
                {
                    var psw = FindPlcSoftware(d);
                    if (psw == null) continue;
                    object apsw = psw;
                    var blocks = HmiX.Prop(HmiX.Prop(apsw, "BlockGroup"), "Blocks");
                    foreach (var b in BoxItems(blocks))
                    {
                        if (b != null && string.Equals(HmiX.Str(b, "Name"), nm, StringComparison.OrdinalIgnoreCase))
                        {
                            var dm = b.GetType().GetMethod("Delete", Type.EmptyTypes);
                            dm.Invoke(b, null); log.Append("deleted;");
                            break;
                        }
                    }
                    try
                    {
                        var im = blocks.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) });
                        im.Invoke(blocks, new object[] { new FileInfo(xml), Siemens.Engineering.ImportOptions.None });
                        log.Append("imported;");
                    }
                    catch (Exception ex) { log.Append("importErr=" + FullMsg(ex)).Append(";"); }
                }
                try { project.Save(); log.Append("saved;"); } catch (Exception ex) { log.Append("saveErr=" + FullMsg(ex)); }
            }
            finally { try { project.Close(); } catch { } }
            return "{\"ok\":true,\"log\":\"" + JsonEscape(log.ToString()) + "\"}";
        }

        private static string BuildJson(Dictionary<string, string> opt)
        {
            if (opt.ContainsKey("op") && string.Equals(opt["op"], "promote", StringComparison.OrdinalIgnoreCase))
                return PromoteJson(opt);
            // 系统块组（程序资源）导出：用于补建 MB_SERVER_DB 这类系统实例 DB
            if (opt.ContainsKey("op") && string.Equals(opt["op"], "sysx", StringComparison.OrdinalIgnoreCase))
                return SysxJson(opt);
            if (opt.ContainsKey("op") && string.Equals(opt["op"], "impxml", StringComparison.OrdinalIgnoreCase))
                return ImpXmlJson(opt);
            if (opt.ContainsKey("op") && string.Equals(opt["op"], "expblk", StringComparison.OrdinalIgnoreCase))
                return ExpBlkJson(opt);
            if (opt.ContainsKey("op") && string.Equals(opt["op"], "replblk", StringComparison.OrdinalIgnoreCase))
                return ReplBlkJson(opt);
            // 只导屏变量表：用于"构建(不含变量) → 目标版本里补站绑定 → 再导变量"这条三步流水线
            if (opt.ContainsKey("op") && string.Equals(opt["op"], "tags", StringComparison.OrdinalIgnoreCase))
                return TagsOnlyJson(opt);
            ResetDiag("build");
            var outRoot = Req(opt, "out");
            var name = Req(opt, "name");
            var xmlDir = Req(opt, "xml");
            var manifestPath = opt.ContainsKey("manifest") ? opt["manifest"] : "";

            var projectDir = Path.Combine(outRoot, name);
            if (Directory.Exists(projectDir))
            {
                try { Directory.Delete(projectDir, true); }
                catch (Exception ex) { throw new InvalidOperationException("删不掉已有工程目录（可能正被博途占用）：" + projectDir + " / " + ex.Message); }
            }
            Directory.CreateDirectory(outRoot);

            var devices = ReadManifest(manifestPath);
            Log("manifest=" + manifestPath + " exists=" + File.Exists(manifestPath) + " devices=" + devices.Count);
            foreach (var d in devices) Log("  dev " + d.DeviceName + " kind=" + d.Kind + " type=" + d.CpuType);
            var failed = new List<string>();
            var skipped = new List<string>();
            var warnings = new List<string>();   // 屏迁移的告警（目标版本缺 ES、某类对象导不进等）
            var plcs = new List<Siemens.Engineering.SW.PlcSoftware>();
            var hmis = new List<object>();
            // 屏内容（连接/画面/变量）统一放到最后再灌：连接 Import 失败会让博途整体 dispose，
            // 放在中间会连累后面还没建的屏设备，必须等所有设备都建完再动。
            var hmiPending = new List<object[]>();
            int blocks = 0;
            int plcOk = 0;
            int hmiOk = 0, hmiObjs = 0;
            var hmiDevs = new List<string>();
            string apFile = "";

            var tia = _sharedTia as Siemens.Engineering.TiaPortal;
            if (tia == null)
            {
                SetStage("打开博途 Openness");
                tia = new Siemens.Engineering.TiaPortal(Siemens.Engineering.TiaPortalMode.WithoutUserInterface);
                _sharedTia = tia;
            }
            {
                SetStage("新建目标工程 " + name);
                var project = tia.Projects.Create(new DirectoryInfo(outRoot), name);
                try
                {
                    SetStage("语言设置/准备导入XML");
                    // 新建工程只带本机那一种语言，导出 XML 里却带着源工程的全部语言（zh-CN + en-US…），
                    // 目标工程没有的语言会让导入整块失败（Cannot import multilingual text with culture 'en-US'），
                    // 连带 UDT、DB 一个都进不去。先把源工程用的语言尽量加进目标工程（中文文本就能原样保留），
                    // 加不进去的语言才在 PrepareXml 里清掉。
                    EnableCulture(project, "zh-CN");
                    EnableCulture(project, "en-US");
                    // 设备里硬件项的默认名字是博途按"编辑语言"生成的：英文下 PROFINET 接口叫
                    // "PROFINET interface_1"，中文下叫 "PROFINET 接口_1"。源工程的程序里到处是
                    // Local~PROFINET_接口_1 这类系统常量，编辑语言不对就整片编译报"标记未定义"。
                    try
                    {
                        Siemens.Engineering.Language zh = null;
                        foreach (Siemens.Engineering.Language lg in project.LanguageSettings.Languages)
                        {
                            var cu = "";
                            try { cu = lg.Culture.Name; } catch { }
                            if (cu.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) { zh = lg; break; }
                        }
                        if (zh != null) { project.LanguageSettings.EditingLanguage = zh; Log("编辑语言已设为 " + zh.Culture.Name); }
                        else Log("工程里没有中文语言，编辑语言保持默认");
                    }
                    catch (Exception exL) { Log("设置编辑语言失败：" + HmiX.Brief(exL)); }
                    var cultures = ProjectCultures(project);
                    string importDir = PrepareXml(xmlDir, cultures);
                    Log("cultures=" + string.Join(",", cultures.ToArray()) + " xml=" + importDir);
                    // 工程图片资源要在建屏/灌画面之前导：画面里的图形视图、图形按钮按名字引用这些图片
                    int gfxImp = 0;
                    try { gfxImp = HmiX.ImportGraphics(project, Path.Combine(importDir, "graphics"), warnings); }
                    catch (Exception exG) { warnings.Add("图片资源导入异常：" + HmiX.Brief(exG)); Log("graphics import ERROR " + exG.Message); }
                    Log("pictures import=" + gfxImp);
                    hmiObjs += gfxImp;
                    try
                    {
                        foreach (var d in devices)
                        {
                            if (d.Kind == "comfort" || d.Kind == "unified")
                            {
                                SetStage("建屏设备 " + d.DeviceName);
                                // 屏：按源工程型号在目标工程里重建同一台设备，再把画面/变量/连接灌回去。
                                // 降版只降固件，硬件组态和画面必须原样在。
                                var hdev = CreateHmiDevice(project, d);
                                if (hdev == null)
                                {
                                    skipped.Add(d.DeviceName + "（屏建不出来：" + d.CpuType + "）");
                                    warnings.Add(d.DeviceName + "：目标版本建不出该型号屏，硬件组态与画面未能迁入");
                                    continue;
                                }
                                var hsw = HmiX.SoftwareOf(hdev);
                                var hfam = HmiX.Family(hsw);
                                if (hsw == null || (hfam != "comfort" && hfam != "unified"))
                                {
                                    try { hdev.Delete(); } catch { }
                                    skipped.Add(d.DeviceName + "（目标版本没有这套屏的 Openness 支持）");
                                    warnings.Add(d.DeviceName + "：目标版本缺失 WinCC Unified/Comfort ES，屏未能迁入");
                                    continue;
                                }
                                var hdir = Path.Combine(importDir, "hmi", HmiX.Sanitize(d.DeviceName));
                                var hnoted = new List<string>();
                                // 连接/画面/变量一律延后到所有设备建完之后（见 hmiPending 注释）
                                hmiPending.Add(new object[] { hdev, hsw, hfam, hdir, hnoted, d.DeviceName });
                                continue;
                            }
                            if (d.Kind != "plc") continue;
                            SetStage("建 PLC 设备 " + d.DeviceName);
                            var dev = CreatePlcDevice(project, d);
                            if (dev == null) { skipped.Add(d.DeviceName + "（无法创建）"); continue; }
                            // 机架上的电源/信号模块/通信模块：Openness 只能按 TypeIdentifier + 插槽号
                            // 逐项 PlugNew，没有任何"整机硬件导入"的通道。不插回来，画面和程序里
                            // 引用到的 IO/接口地址就全是悬空的（编译报 Local~PROFINET_接口 未定义）。
                            // 先把目标侧自动生成的名字改成源工程的写法（PROFINET 接口_1 / PLC_1 …），
                            // 再按源名字找父项插模块——顺序反了模块就只能挂在设备根上。
                            RenameHardwareToSource(dev, d);
                            SetStage("硬件组态 " + d.DeviceName);
                            PlugHardware(dev, d);
                            SetStage("网络组态 " + d.DeviceName);
                            ApplyNetwork(project, dev, d);
                            SetStage("查找 PLC 软件 " + d.DeviceName);
                            var sw = FindPlcSoftware(dev);
                            if (sw == null)
                            {
                                // 不是 CPU（电源、接口模块、HMI 之类），建错了就删掉，不算失败
                                try { dev.Delete(); } catch { }
                                skipped.Add(d.DeviceName);
                                continue;
                            }
                            plcOk++;
                            try { var main = sw.BlockGroup.Blocks.Find("Main"); if (main != null) main.Delete(); } catch { }

                            SetStage("导入 PLC 程序 " + d.DeviceName);
                            blocks += ImportAll(sw, importDir, failed);
                            SetStage("检查 PLC 变量表 " + d.DeviceName);
                            LogPlcTags(sw);
                            plcs.Add(sw);
                        }
                    // 所有设备都建好了，再逐台灌屏：先建连接（变量表 <Connection> 要有着落），再导画面/变量
                    foreach (var pend in hmiPending)
                    {
                        var hdev = (Siemens.Engineering.HW.Device)pend[0];
                        var hsw = pend[1];
                        var hfam = (string)pend[2];
                        var hdir = (string)pend[3];
                        var hnoted = (List<string>)pend[4];
                        var dname = (string)pend[5];
                        int hconn = 0;
                        SetStage("导入屏连接 " + dname);
                        try { hconn = HmiX.EnsureConnections(hdev, hdir, xmlDir, project, warnings, hsw); }
                        catch (Exception exC) { warnings.Add(dname + " 屏连接重建异常：" + HmiX.Brief(exC)); Note("屏连接异常 " + dname + "：" + HmiX.Brief(exC)); }
                        if (hconn > 0) hnoted.Add("连接" + hconn);
                        int himp = 0;
                        SetStage("导入屏画面/变量 " + dname);
                        // 变量表在 ImportDevice 内部紧接“导入连接”之后、导入画面之前灌入（见 HmiX.ImportDevice）；
                        // 不能放在这里：那样随后 ImportDevice 的 Connections.Import 会替换连接对象，变量链接悬空。
                        try { himp = HmiX.ImportDevice(hsw, hfam, hdir, warnings, hnoted, HmiTagSrc); }
                        catch (Exception exH) { warnings.Add(dname + " 屏导入异常：" + HmiX.Brief(exH)); Note("屏导入异常 " + dname + "：" + HmiX.Brief(exH)); }
                        hmiOk++;
                        hmiObjs += himp;
                        hmiDevs.Add(dname + " [" + hfam + "] 导入" + himp + "项 " + string.Join(",", hnoted.ToArray()));
                        Log("hmi " + dname + " fam=" + hfam + " import=" + himp);
                        if (himp > 0) hmis.Add(hsw);
                    }
                    }
                    finally { CleanupXml(importDir, xmlDir); }

                    // 刚导入的块停在“不一致”状态，这时 Openness 一律拒绝导出
                    // （Inconsistent blocks and PLC data types (UDT) cannot be exported），
                    // 用户拿这个工程再转一次就只能得到空壳。存盘前先编译一遍，块才是一致、可用、可再导出的。
                    SetStage("编译 PLC");
                    foreach (var sw in plcs) CompileSoftware(sw);
                    // 屏也一样：导入的画面/变量不编译就是“不一致”，打开工程会满屏提示
                    SetStage("编译屏");
                    foreach (var hsw in hmis) CompileAny(hsw);

                    SetStage("保存目标工程");
                    try { project.Save(); }
                    catch (Exception exS)
                    {
                        Note("保存目标工程失败：" + exS.GetType().Name + ": " + exS.Message);
                        throw;
                    }
                }
                finally
                {
                    try { project.Close(); } catch { }
                }
            }

            if (plcOk == 0 && hmiOk == 0)
            {
                var types = new List<string>();
                for (int i = 0; i < devices.Count && i < 6; i++) types.Add(devices[i].DeviceName + "=" + devices[i].CpuType);
                string why = devices.Count == 0
                    ? "导出清单里没有设备信息，无法重建（manifest 可能未生成）"
                    : "清单里的设备都建不成 PLC：" + string.Join("；", types.ToArray());
                if (skipped.Count > 0) why += "；已跳过：" + string.Join("、", skipped.ToArray());
                return "{\"ok\":false,\"project\":\"\",\"dir\":\"\",\"blocks\":0,\"failed\":[],\"error\":\"" + JsonEscape(why) + "\"}";
            }

            var files = Directory.GetFiles(projectDir, "*.ap*", SearchOption.AllDirectories);
            if (files.Length > 0) apFile = files[0];

            // 一个块都没进去，就别当成功：用户拿到的是空工程，比报错更糟
            if (blocks == 0 && failed.Count > 0)
            {
                string why = "程序块一个都没能导入：" + failed[0];
                return "{\"ok\":false,\"project\":\"\",\"dir\":\"\",\"blocks\":0,\"failed\":[],\"error\":\"" + JsonEscape(why) + "\"}";
            }

            var sb = new StringBuilder();
            sb.Append("{\"ok\":true,\"project\":\"").Append(JsonEscape(apFile))
              .Append("\",\"dir\":\"").Append(JsonEscape(projectDir))
              .Append("\",\"blocks\":").Append(blocks)
              .Append(",\"hmiDevices\":").Append(hmiOk)
              .Append(",\"hmiObjects\":").Append(hmiObjs)
              .Append(",\"hmi\":[");
            for (int i = 0; i < hmiDevs.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(JsonEscape(hmiDevs[i])).Append("\"");
            }
            sb.Append("],\"failed\":[");
            for (int i = 0; i < failed.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(JsonEscape(failed[i])).Append("\"");
            }
            sb.Append("],\"warnings\":[");
            for (int i = 0; i < warnings.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(JsonEscape(warnings[i])).Append("\"");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        // CompileSoftware 编译一遍 PLC：导入后的块与 UDT 处于“不一致”状态，
        // 不编译就导不出来，用户拿这个工程再转一次只会得到空壳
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

        // 屏（Comfort/Basic/Advanced 的 HmiTarget、或者 Unified 的 HmiSoftware）编译一遍。
        // 这两类软件对象没有共同基类，统一走服务接口反射取 ICompilable，低版本编不过也不会连累编译流程。
        private static void CompileAny(object sw)
        {
            if (sw == null) return;
            string nm = "hmi";
            try { var p = sw.GetType().GetProperty("Name"); if (p != null) nm = Convert.ToString(p.GetValue(sw, null)); } catch { }
            try
            {
                var svc = sw as Siemens.Engineering.IEngineeringServiceProvider;
                if (svc == null) { Log("compile skip " + nm + "（不是服务提供者）"); return; }
                var compilable = svc.GetService<Siemens.Engineering.Compiler.ICompilable>();
                if (compilable == null) { Log("compile skip " + nm + "（没有编译服务）"); return; }
                var res = compilable.Compile();
                Log("compile " + nm + " " + DescribeResult(res));
            }
            catch (Exception ex) { Log("compile ERROR " + nm + " " + ex.Message); }
        }

        // 编译结果的字段名随版本有小差别，反射取，取不到就算了
        private static string DescribeResult(object r)
        {
            if (r == null) return "result=null";
            var t = r.GetType();
            var sb = new StringBuilder();
            foreach (var k in new string[] { "State", "ErrorCount", "WarningCount" })
            {
                try
                {
                    var p = t.GetProperty(k);
                    if (p != null) sb.Append(k).Append('=').Append(p.GetValue(r, null)).Append(' ');
                }
                catch { }
            }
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
            if (msgs == null || depth > 6 || printed >= 100) return;
            foreach (var m in msgs)
            {
                if (m == null) continue;
                var kp = m.GetType().GetProperty("Messages");
                var kids = kp == null ? null : kp.GetValue(m, null) as System.Collections.IEnumerable;
                bool hasChild = false;
                if (kids != null) { foreach (var _ in kids) { hasChild = true; break; } }
                if (hasChild)
                {
                    WalkMessages(kids, sb, depth + 1, ref printed);
                }
                else
                {
                    // 只记 Error / Warning，成功和 Information 会把日志刷满，错误反而被截掉
                    var st = PropOf(m, "State");
                    if (st == "Error" || st == "Warning")
                    {
                        sb.Append(Environment.NewLine).Append("  ")
                          .Append(st).Append(' ')
                          .Append(PropOf(m, "Path")).Append(" | ")
                          .Append(PropOf(m, "Description"));
                        printed++;
                    }
                }
                if (printed >= 100) return;
            }
        }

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

        // ---------------------------------------------------------------- 硬件

        internal class DevInfo
        {
            public string DeviceName = "";
            public string Kind = "plc";     // plc / comfort / unified / other
            public string CpuType = "";     // plc 是 CPU 订货号，屏是屏的 TypeIdentifier
            public string ItemName = "";
            public string Family = "";
            public int CpuPos = 1;
            public List<string[]> Hw = new List<string[]>();   // {父路径, 名称, TypeIdentifier, 插槽号, 接口操作模式}
            public List<string[]> Net = new List<string[]>();  // {硬件项路径, 节点名, 子网名, IP, 掩码, IO 系统名}
        }

        private static List<DevInfo> ReadManifest(string path)
        {
            var list = new List<DevInfo>();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return list;
            var json = File.ReadAllText(path, Encoding.UTF8);

            // manifest 是导出时我们自己写的固定结构：{"name":..,"type":..,"kind":..,...}
            var entries = new List<string[]>();
            foreach (Match m in Regex.Matches(json, "\"name\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"\\s*,\\s*\"type\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"\\s*,\\s*\"kind\"\\s*:\\s*\"([^\"]*)\""))
                entries.Add(new string[] { Regex.Unescape(m.Groups[1].Value), Regex.Unescape(m.Groups[2].Value), m.Groups[3].Value, m.Index.ToString() });
            if (entries.Count == 0)
            {
                Log("manifest 三段式没匹配到，改用两段式；文件长度=" + json.Length);
                // 老宿主写的清单没有 kind：按 PLC 处理
                foreach (Match m in Regex.Matches(json, "\"name\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"\\s*,\\s*\"type\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\""))
                    entries.Add(new string[] { Regex.Unescape(m.Groups[1].Value), Regex.Unescape(m.Groups[2].Value), "", m.Index.ToString() });
            }
            Log("manifest entries=" + entries.Count);

            // 每个设备的切片：从本条记录的起点到下一台设备的起点。
            // 设备自身的 "type" 往往是空的（屏尤其如此），真正的型号藏在它的第一个子项里
            // —— PLC 是 CPU 的订货号，屏就是屏本身的订货号，两者都在 "OrderNumber:" 里。
            entries.Sort((a, b) => int.Parse(a[3]).CompareTo(int.Parse(b[3])));

            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var nm = e[0];
                var tp = e[1];
                var kind = e[2];
                int st = int.Parse(e[3]);
                int en = i + 1 < entries.Count ? int.Parse(entries[i + 1][3]) : json.Length;
                if (en <= st) en = json.Length;
                string slice = json.Substring(st, Math.Min(en - st, json.Length - st));
                var mo = Regex.Match(slice, "\"type\"\\s*:\\s*\"(OrderNumber:[^\"]*)\"");
                string order = mo.Success ? mo.Groups[1].Value : "";

                // 硬件组态清单（父路径/名称/型号/插槽号），重建时按它在目标工程里把机架插出来
                var hw = new List<string[]>();
                foreach (Match mh in Regex.Matches(slice, "\\{\"p\":\"((?:[^\"\\\\]|\\\\.)*)\",\"n\":\"((?:[^\"\\\\]|\\\\.)*)\",\"t\":\"((?:[^\"\\\\]|\\\\.)*)\",\"pos\":(-?\\d+)(?:,\"op\":\"((?:[^\"\\\\]|\\\\.)*)\")?\\}"))
                    hw.Add(new string[] { Regex.Unescape(mh.Groups[1].Value), Regex.Unescape(mh.Groups[2].Value), Regex.Unescape(mh.Groups[3].Value), mh.Groups[4].Value,
                                          mh.Groups[5].Success ? Regex.Unescape(mh.Groups[5].Value) : "" });

                // 网络组态清单（接口 → 子网/IP/IO 系统）
                var net = new List<string[]>();
                foreach (Match mn in Regex.Matches(slice, "\\{\"p\":\"((?:[^\"\\\\]|\\\\.)*)\",\"n\":\"((?:[^\"\\\\]|\\\\.)*)\",\"sub\":\"((?:[^\"\\\\]|\\\\.)*)\",\"ip\":\"((?:[^\"\\\\]|\\\\.)*)\",\"mask\":\"((?:[^\"\\\\]|\\\\.)*)\",\"io\":\"((?:[^\"\\\\]|\\\\.)*)\"\\}"))
                    net.Add(new string[] { Regex.Unescape(mn.Groups[1].Value), Regex.Unescape(mn.Groups[2].Value),
                                           Regex.Unescape(mn.Groups[3].Value), Regex.Unescape(mn.Groups[4].Value),
                                           Regex.Unescape(mn.Groups[5].Value), Regex.Unescape(mn.Groups[6].Value) });

                if (kind == "comfort" || kind == "unified")
                {
                    // 屏：型号标识原样留着，重建时照它在目标工程里建同型号设备
                    if (tp.Length == 0) tp = order;
                    if (tp.Length == 0) { Log("hmi 型号取不到，跳过：" + nm); continue; }
                    list.Add(new DevInfo { DeviceName = nm, CpuType = tp, Kind = kind, Family = "", Hw = hw, Net = net });
                    continue;
                }
                if (kind == "other") continue;
                string cpuType = CpuLike(tp) ? tp : (CpuLike(order) ? order : "");
                if (cpuType.Length == 0) continue;
                if (cpuType.Contains("590-1")) continue;              // 导轨不算设备
                var info = new DevInfo { DeviceName = nm, CpuType = cpuType, Kind = "plc", Family = FamilyOf(cpuType), Hw = hw, Net = net };
                // CPU 名字：manifest 里 PLC 站的第一层是 导轨 + CPU，CPU 的 name 一般叫 PLC_x
                var cpu = Regex.Match(slice, "\"name\"\\s*:\\s*\"((?:PLC_|CPU_)[^\"]*)\"");
                info.ItemName = cpu.Success ? cpu.Groups[1].Value : "";
                list.Add(info);
            }
            return list;
        }

        // CPU 订货号：1200=6ES7 211~217，1500=6ES7 510~519（含 ET200SP 的 1510SP），
        // 300=6ES7 311~319，400=6ES7 411~419。信号模块是 13x/33x/53x，不在此列。
        private static bool CpuLike(string tp)
        {
            return Regex.IsMatch(tp, "6ES7\\s*(21[1-9]|5[01][0-9]|31[1-9]|41[1-9])");
        }

        // 从订货号推 CPU 机型前缀，CreateWithItem 的设备名要带这一层
        private static string FamilyOf(string tp)
        {
            if (Regex.IsMatch(tp, "6ES7\\s*2")) return "S7-1200";
            if (Regex.IsMatch(tp, "6ES7\\s*5")) return "S7-1500";
            if (Regex.IsMatch(tp, "6ES7\\s*3")) return "S7-300";
            if (Regex.IsMatch(tp, "6ES7\\s*4")) return "S7-400";
            return "";
        }

        private static Siemens.Engineering.HW.Device CreatePlcDevice(Siemens.Engineering.Project project, DevInfo info)
        {
            var cpuType = info.CpuType;
            var name = info.DeviceName;
            if (!name.StartsWith("S7-") && info.Family.Length > 0) name = info.Family + "/" + name;
            var bare = Regex.Replace(cpuType, "/V\\d+\\.\\d+$", "");
            // 依次试：带固件号 → 同型号逐档降固件（V4.4→V4.3→V4.2…，目标版本没有新固件时用它能建的旧固件）→ 去固件号
            var typeList = new List<string>();
            typeList.Add(cpuType);
            var fm = Regex.Match(cpuType, "/V(\\d+)\\.(\\d+)$");
            if (fm.Success && bare != cpuType)
            {
                int fmaj = int.Parse(fm.Groups[1].Value), fmin = int.Parse(fm.Groups[2].Value);
                for (int m = fmin - 1; m >= 0; m--) typeList.Add(bare + "/V" + fmaj + "." + m);
            }
            if (bare != cpuType) typeList.Add(bare);
            string[] types = typeList.ToArray();
            string[] items = string.IsNullOrEmpty(info.ItemName)
                ? new string[] { "" }
                : new string[] { info.ItemName, "" };
            foreach (var t in types)
            {
                foreach (var it in items)
                {
                    try { return project.Devices.CreateWithItem(t, name, it); }
                    catch (Exception) { }
                }
            }
            return null;
        }

        // 把源设备的硬件组态逐项插回目标工程：CPU 与导轨由 CreateWithItem 建好，
        // 其余模块（DI/DQ、AI、CM、CP、电源…）按 TypeIdentifier + 插槽号 PlugNew。
        // 目标版本没有该固件时去掉 /Vx.y 再试一次——固件可以降，型号不能少。
        private static void PlugHardware(Siemens.Engineering.HW.Device dev, DevInfo info)
        {
            if (info.Hw == null || info.Hw.Count == 0) { Log("hw 清单为空，硬件组态未重建：" + info.DeviceName); return; }
            var made = new Dictionary<string, Siemens.Engineering.HW.DeviceItem>(StringComparer.OrdinalIgnoreCase);
            foreach (Siemens.Engineering.HW.DeviceItem top in dev.DeviceItems) RegHw(top, "", made);
            int okCount = 0, failCount = 0;
            foreach (var e in info.Hw)
            {
                var parentPath = e[0];
                var nm = e[1];
                var tp = e[2];
                int pos = 0; int.TryParse(e[3], out pos);
                if (tp.Length == 0 || nm.Length == 0) continue;
                if (CpuLike(tp) || tp.Contains("590-1")) continue;   // CPU / 导轨已由创建设备时建好
                var path = parentPath.Length == 0 ? nm : parentPath + "/" + nm;
                if (made.ContainsKey(path)) continue;

                Siemens.Engineering.HW.DeviceItem parent = null;
                if (parentPath.Length > 0) made.TryGetValue(parentPath, out parent);
                var cands = new List<object>();
                if (parent != null) cands.Add(parent);
                foreach (Siemens.Engineering.HW.DeviceItem top in dev.DeviceItems) cands.Add(top);
                cands.Add(dev);

                var types = new List<string>();
                types.Add(tp);
                var bare = Regex.Replace(tp, "/V\\d+(\\.\\d+)*$", "");
                if (bare != tp) types.Add(bare);

                bool ok = false;
                // 源清单里同一项可能出现多次（Device.DeviceItems 会把机架下的模块再平铺一遍），
                // 已经挂上去的不要再插，否则每项都要空试十几次、最后还把"失败"计数刷成 6。
                foreach (var cand in cands)
                {
                    var existing = FindChild(cand, nm);
                    if (existing != null)
                    {
                        made[path] = existing;
                        ok = true;
                        Log("hw 已存在 " + path);
                        break;
                    }
                }
                if (ok) continue;
                foreach (var cand in cands)
                {
                    var hwo = cand as Siemens.Engineering.HW.HardwareObject;
                    if (hwo == null) continue;
                    foreach (var t in types)
                    {
                        try { if (!hwo.CanPlugNew(t, nm, pos)) { Log("hw 不能插 " + path + " [" + t + "] pos=" + pos); continue; } }
                        catch (Exception exC) { Log("hw 预检异常 " + path + "：" + HmiX.Brief(exC)); }
                        try
                        {
                            var madeItem = hwo.PlugNew(t, nm, pos);
                            if (madeItem != null)
                            {
                                made[path] = madeItem;
                                ok = true; okCount++;
                                Log("hw plug " + path + " [" + t + "] pos=" + pos);
                                break;
                            }
                        }
                        catch (Exception ex) { Log("hw 插不上 " + path + " [" + t + "] pos=" + pos + "：" + HmiX.Brief(ex)); }
                    }
                    if (ok) break;
                }
                if (!ok) { failCount++; Log("hw 放弃 " + path + " [" + tp + "] pos=" + pos); }
            }
            Log("hw 组态重建完成 " + info.DeviceName + "：成功 " + okCount + " 项，失败 " + failCount + " 项");
            ApplyHwModes(dev, info, made);
        }

        // 把源工程的"接口操作模式"（IoController / IoDevice）搬到目标工程。
        // 少了 IoDevice 这一半，程序里的 Local~PROFINET_接口_1~IODevice 系统常量就不存在，
        // 依赖它的 T_CONFIG / D_ACT_DP 段落整片报 Tag ... not defined。
        private static void ApplyHwModes(Siemens.Engineering.HW.Device dev, DevInfo info, Dictionary<string, Siemens.Engineering.HW.DeviceItem> made)
        {
            if (info.Hw == null) return;
            foreach (var e in info.Hw)
            {
                if (e.Length < 5 || e[4].Length == 0) continue;
                var path = e[0].Length == 0 ? e[1] : e[0] + "/" + e[1];
                Siemens.Engineering.HW.DeviceItem item;
                if (!made.TryGetValue(path, out item) || item == null) continue;
                try
                {
                    var cur = item.GetAttribute("InterfaceOperatingMode");
                    if (cur != null && cur.ToString() == e[4]) continue;
                    // 枚举类型直接从"当前值"身上取：不同版本里 InterfaceOperatingMode 所在的程序集不同，
                    // 按名字去扫已加载程序集扫不到（Siemens.Engineering.HW.dll 那时还没加载）。
                    var et = cur != null ? cur.GetType() : EnumType("InterfaceOperatingMode");
                    if (et == null || !et.IsEnum) { Log("hw 操作模式：拿不到 InterfaceOperatingMode 枚举类型"); continue; }
                    var v = Enum.Parse(et, e[4]);
                    item.SetAttribute("InterfaceOperatingMode", v);
                    Log("hw 操作模式 " + path + " = " + e[4]);
                }
                catch (Exception ex) { Log("hw 操作模式设置失败 " + path + "：" + HmiX.Brief(ex)); }
            }
        }

        private static Type EnumType(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetType("Siemens.Engineering.HW." + name) ?? asm.GetType("Siemens.Engineering." + name);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        // 在某个候选父对象（DeviceItem 或 Device）下按名字找已有子项
        private static Siemens.Engineering.HW.DeviceItem FindChild(object cand, string nm)
        {
            try
            {
                var di = cand as Siemens.Engineering.HW.DeviceItem;
                if (di != null)
                {
                    foreach (Siemens.Engineering.HW.DeviceItem c in di.Items)
                        if (string.Equals(c.Name, nm, StringComparison.OrdinalIgnoreCase)) return c;
                    return null;
                }
                var dv = cand as Siemens.Engineering.HW.Device;
                if (dv != null)
                {
                    foreach (Siemens.Engineering.HW.DeviceItem c in dv.DeviceItems)
                        if (string.Equals(c.Name, nm, StringComparison.OrdinalIgnoreCase)) return c;
                }
            }
            catch { }
            return null;
        }

        private static void RegHw(Siemens.Engineering.HW.DeviceItem it, string parent, Dictionary<string, Siemens.Engineering.HW.DeviceItem> made)
        {
            var path = parent.Length == 0 ? it.Name : parent + "/" + it.Name;
            made[path] = it;
            try { foreach (Siemens.Engineering.HW.DeviceItem c in it.Items) RegHw(c, path, made); } catch { }
        }

        // 网络组态重建：子网 + 接口 IP + IO 系统。
        // 不恢复的话，目标工程里没有 PN/IE_1 这类子网，CPU 不是 IO 控制器，
        // 程序里的 Local~PROFINET_接口_x~IODevice 常量就不存在，T_CONFIG 之类整段编译不过。
        // 全部走反射：NetworkInterface / Node 在不同版本命名空间不同，编译期不绑定。
        private static void ApplyNetwork(Siemens.Engineering.Project project, Siemens.Engineering.HW.Device dev, DevInfo info)
        {
            if (info.Net == null || info.Net.Count == 0) { Log("net 清单为空，网络组态未重建：" + info.DeviceName); return; }
            var reg = new Dictionary<string, Siemens.Engineering.HW.DeviceItem>(StringComparer.OrdinalIgnoreCase);
            foreach (Siemens.Engineering.HW.DeviceItem top in dev.DeviceItems) RegHw(top, "", reg);
            int ok = 0, fail = 0;
            foreach (var e in info.Net)
            {
                var path = e[0];
                var nodeName = e[1];
                var subName = e[2];
                var ip = e[3];
                var mask = e[4];
                var ioName = e[5];
                Siemens.Engineering.HW.DeviceItem item;
                if (!reg.TryGetValue(path, out item))
                {
                    // 路径按名字拼，改名前后可能对不上：退到"按节点名在整个设备里找接口"
                    item = null;
                    foreach (var kv in reg)
                    {
                        var ni0 = NetX_Svc(kv.Value, "NetworkInterface");
                        if (ni0 == null) continue;
                        var ns0 = NetX.Prop(ni0, "Nodes");
                        if (ns0 == null) continue;
                        foreach (var n0 in (System.Collections.IEnumerable)ns0)
                            if (("" + NetX.Prop(n0, "Name")) == nodeName) { item = kv.Value; break; }
                        if (item != null) break;
                    }
                }
                if (item == null) { fail++; Log("net 找不到接口项 " + path + " / " + nodeName); continue; }

                var ni = NetX_Svc(item, "NetworkInterface");
                if (ni == null) { fail++; Log("net 接口没有 NetworkInterface 服务：" + path); continue; }
                object node = null;
                var nodes = NetX.Prop(ni, "Nodes");
                if (nodes != null)
                    foreach (var n in (System.Collections.IEnumerable)nodes)
                    {
                        if (node == null) node = n;
                        if (("" + NetX.Prop(n, "Name")) == nodeName) { node = n; break; }
                    }
                if (node == null) { fail++; Log("net 接口下没有节点：" + path); continue; }

                if (subName.Length > 0)
                {
                    var subs = NetX.Prop(project, "Subnets");
                    object subnet = null;
                    if (subs != null) subnet = NetX.Call(subs, "Find", subName);
                    try
                    {
                        if (subnet != null) NetX.Call(node, "ConnectToSubnet", subnet);
                        else NetX.Call(node, "CreateAndConnectToSubnet", subName);
                    }
                    catch (Exception ex) { Log("net 连子网失败 " + subName + "：" + HmiX.Brief(ex)); }
                }
                // 以太网节点的 IP 属性名是 Address（不是 IpAddress）；源工程没配 IP 时补一个同网段的，
                // 否则屏连接的对端地址、按符号寻址的屏变量全部对不上，最后就是屏编译 300+ 错
                var nodeType = "" + NetX.Prop(node, "NodeType");
                var isEth = nodeType.IndexOf("Ethernet", StringComparison.OrdinalIgnoreCase) >= 0;
                if (ip.Length == 0 && isEth)
                {
                    ip = "192.168.0.1";
                    if (mask.Length == 0) mask = "255.255.255.0";
                    Log("net 源工程该节点未配 IP，按常用 192.168.0.1 补上：" + path);
                }
                if (ip.Length > 0) { try { NetX.Call(node, "SetAttribute", "Address", ip); } catch (Exception ex) { Log("net 写 IP 失败 " + ip + "：" + HmiX.Brief(ex)); } }
                if (mask.Length > 0) { try { NetX.Call(node, "SetAttribute", "SubnetMask", mask); } catch { } }
                if (ioName.Length > 0)
                {
                    var ctrls = NetX.Prop(ni, "IoControllers");
                    if (ctrls != null)
                        foreach (var c in (System.Collections.IEnumerable)ctrls)
                        {
                            var has = NetX.Prop(c, "IoSystem");
                            if (has == null)
                            {
                                try { NetX.Call(c, "CreateIoSystem", ioName); ok++; Log("net 建 IO 系统 " + ioName + " @ " + path); }
                                catch (Exception ex) { Log("net 建 IO 系统失败 " + ioName + "：" + HmiX.Brief(ex)); }
                            }
                            else { ok++; }
                            break;
                        }
                }
                ok++;
                Log("net 接好 " + path + " 节点=" + nodeName + " 子网=" + subName + " ip=" + ip + " io=" + ioName);
            }
            Log("net 组态重建完成 " + info.DeviceName + "：成功 " + ok + " 项，失败 " + fail + " 项");
        }

        private static object NetX_Svc(object item, string typeName)
        {
            try
            {
                // 泛型参数在方法定义上是类型参数 T，得先找到真实的服务接口类型再 MakeGenericMethod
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

        // 目标版本里新建设备时，硬件的子项名字是按目标工程的"编辑语言"自动生成的：
        // 源工程叫 "PROFINET 接口_1"，英文工程就叫 "PROFINET interface_1"。
        // 程序里的系统常量是按名字算出来的（Local~PROFINET_接口_1），名字对不上整片报"未定义"。
        // 所以插完模块后，按"同一父项 + 同一插槽号"把目标项的 Name 改回源工程的写法。
        private class HwNode
        {
            public string Name = "";
            public string Type = "";
            public int Pos;
            public List<HwNode> Kids = new List<HwNode>();
        }

        private static void RenameHardwareToSource(Siemens.Engineering.HW.Device dev, DevInfo info)
        {
            if (info.Hw == null || info.Hw.Count == 0) return;
            var root = new HwNode();
            var map = new Dictionary<string, HwNode>(StringComparer.OrdinalIgnoreCase);
            map[""] = root;
            foreach (var e in info.Hw)
            {
                var parent = e[0];
                HwNode pn;
                if (!map.TryGetValue(parent, out pn)) continue;
                int pos = 0; int.TryParse(e[3], out pos);
                var node = new HwNode { Name = e[1], Type = e[2], Pos = pos };
                pn.Kids.Add(node);
                map[parent.Length == 0 ? e[1] : parent + "/" + e[1]] = node;
            }
            int renamed = 0, matched = 0;
            AlignHwNames(root.Kids, dev.Items, ref renamed, ref matched);
            Log("hw 名称对齐：" + info.DeviceName + " 匹配 " + matched + " 项 / 改名 " + renamed +
                " 项（源工程 " + info.Hw.Count + " 项）");
        }

        private static void AlignHwNames(List<HwNode> src, System.Collections.IEnumerable items,
                                         ref int renamed, ref int matched)
        {
            var tgt = new List<Siemens.Engineering.HW.DeviceItem>();
            foreach (Siemens.Engineering.HW.DeviceItem it in items) tgt.Add(it);
            var sd = new List<string>(); foreach (var s0 in src) sd.Add(s0.Name + "@" + s0.Pos);
            var td = new List<string>();
            foreach (var t0 in tgt) { var p0 = -1; try { p0 = t0.PositionNumber; } catch { } td.Add(t0.Name + "@" + p0); }
            Log("hw 层：源[" + string.Join(",", sd.ToArray()) + "] 目标[" + string.Join(",", td.ToArray()) + "]");
            foreach (var s in src)
            {
                Siemens.Engineering.HW.DeviceItem hit = null;
                foreach (var t in tgt)
                {
                    int pos = -1;
                    try { pos = t.PositionNumber; } catch { }
                    if (pos != s.Pos) continue;
                    var tt = "";
                    try { tt = t.TypeIdentifier; } catch { }
                    if (s.Type.Length > 0 && tt.Length > 0 &&
                        !string.Equals(tt, s.Type, StringComparison.OrdinalIgnoreCase)) continue;
                    hit = t; break;
                }
                if (hit == null) continue;
                matched++;
                var cur = "";
                try { cur = hit.Name; } catch { }
                if (cur != s.Name && s.Name.Length > 0)
                {
                    try
                    {
                        hit.SetAttribute("Name", s.Name);
                        renamed++;
                        Log("hw 改名 " + cur + " → " + s.Name + " pos=" + s.Pos);
                    }
                    catch (Exception ex) { Log("hw 改名失败 " + cur + " → " + s.Name + "：" + HmiX.Brief(ex)); }
                }
                try { AlignHwNames(s.Kids, hit.Items, ref renamed, ref matched); }
                catch (Exception ex) { Log("hw 下钻失败 " + s.Name + "：" + HmiX.Brief(ex)); }
            }
        }

        // 屏设备：按源工程的 TypeIdentifier（OrderNumber:6AV2 …/17.0.0.0）在目标工程里建同型号设备。
        // 降版时目标版本没有那个固件号是常事——固件可以降，型号不能换，所以依次试：
        //   完整 TypeIdentifier → 去掉固件号（让目标版本给默认固件）→ 用 OrderNumber 属性
        private static Siemens.Engineering.HW.Device CreateHmiDevice(Siemens.Engineering.Project project, DevInfo info)
        {
            var name = info.DeviceName;
            var t = info.CpuType;
            var tries = new List<string>();
            if (t.Length > 0) tries.Add(t);
            var bare = Regex.Replace(t, "/V?\\d+(\\.\\d+){1,3}$", "");
            if (bare.Length > 0 && bare != t) tries.Add(bare);
            // 目标版本往往没有源工程那么新的屏设备版本号：逐档往下降，等目标版本硬件目录里有对应版本即可建出同型号屏
            if (bare.Length > 0)
            {
                foreach (var ver in new[] { "16.0.0.0", "15.1.0.0", "15.0.0.0", "14.0.0.0", "13.0.0.0" })
                {
                    var cand = bare + "/" + ver;
                    if (!tries.Contains(cand)) tries.Add(cand);
                }
            }
            foreach (var cand in tries)
            {
                try
                {
                    var d = project.Devices.CreateWithItem(cand, name, null);
                    if (d != null) { Log("hmi device made " + name + " by " + cand); return d; }
                }
                catch (Exception ex)
                {
                    var msg = ex.Message;
                    var inner = ex.InnerException;
                    while (inner != null) { msg += " | " + inner.GetType().Name + ": " + inner.Message; inner = inner.InnerException; }
                    Log("hmi create fail " + cand + " " + msg);
                }
            }
            return null;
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

        // ---------------------------------------------------------------- 程序

        // ProjectCultures 取新建工程里“真正启用”的语言。
        // 把源工程用到的语言加到目标工程的“活动语言”里，这样屏上的中文文本不用被清掉
        private static void EnableCulture(Siemens.Engineering.Project project, string culture)
        {
            try
            {
                object settings = project.LanguageSettings;
                System.Collections.IEnumerable all = null;
                System.Collections.IEnumerable active = null;
                try { all = (System.Collections.IEnumerable)HmiX.Prop(settings, "Languages"); } catch { }
                try { active = (System.Collections.IEnumerable)HmiX.Prop(settings, "ActiveLanguages"); } catch { }
                if (all == null) { Log("enable culture: 没有 Languages"); return; }

                var have = new List<string>();
                if (active != null) CollectCultures(active, have);
                if (have.Contains(culture)) { Log("active language 已有 " + culture); return; }

                Siemens.Engineering.Language target = null;
                foreach (Siemens.Engineering.Language lang in all)
                {
                    string c = "";
                    try { c = lang.Culture.Name; } catch { }
                    if (c == culture) { target = lang; break; }
                }
                if (target == null) { Log("enable culture: 博途没有 " + culture); return; }
                var add = HmiX.Prop(settings, "ActiveLanguages");
                var m = add == null ? null : add.GetType().GetMethod("Add", new Type[] { typeof(Siemens.Engineering.Language) });
                if (m == null) { Log("enable culture: ActiveLanguages 没有 Add"); return; }
                m.Invoke(add, new object[] { target });
                Log("active language 已加 " + culture);
            }
            catch (Exception ex) { Log("enable culture ERROR " + culture + " " + ex.Message); }
        }

        // Languages 是整个博途支持的全部语言（一百多个），不能用来判断；
        // ActiveLanguages 才是这个工程里有的语言。
        private static List<string> ProjectCultures(Siemens.Engineering.Project project)
        {
            var list = new List<string>();
            try
            {
                System.Collections.IEnumerable comp = null;
                try { comp = (System.Collections.IEnumerable)project.LanguageSettings.ActiveLanguages; } catch { }
                if (comp != null) CollectCultures(comp, list);
                if (list.Count == 0) CollectCultures((System.Collections.IEnumerable)project.LanguageSettings.Languages, list);
            }
            catch (Exception ex) { Log("cultures ERROR " + ex.Message); }
            return list;
        }

        private static void CollectCultures(System.Collections.IEnumerable src, List<string> list)
        {
            try
            {
                foreach (Siemens.Engineering.Language lang in src)
                {
                    string c = "";
                    try { c = lang.Culture.Name; } catch { }
                    if (c == "")
                    {
                        try { c = lang.Culture.ToString(); } catch { }
                    }
                    if (c != "" && !list.Contains(c)) list.Add(c);
                }
            }
            catch (Exception ex) { Log("collect cultures ERROR " + ex.Message); }
        }

        // PrepareXml 把导出目录复制一份，把多语言文本收拾成目标工程能接受的样子。
        // 目标工程（新建的）只有本机安装语言那一种，源工程导出的 XML 里常带两种：
        //   · 老写法：<MultiLanguageText Lang="zh-CN">…</MultiLanguageText>
        //   · 新写法：<MultilingualText><MultilingualTextItem><Culture>en-US</Culture><Text/></…>
        // 目标工程没有的语言一律删掉；整块都没有可用语言时，把第一条改成目标语言，保住文字。
        private static string PrepareXml(string xmlDir, List<string> cultures)
        {
            if (cultures.Count == 0) return xmlDir;
            string dst;
            try
            {
                dst = Path.Combine(Path.GetTempPath(), "tia2xml-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                CopyDir(xmlDir, dst);
            }
            catch (Exception ex) { Log("prepare xml ERROR " + ex.Message); return xmlDir; }

            var itemRe = new Regex("<MultilingualTextItem\\b[^>]*>.*?</MultilingualTextItem>", RegexOptions.Singleline);
            var groupRe = new Regex("<MultilingualText\\b[^>]*>.*?</MultilingualText>", RegexOptions.Singleline);
            var cultureRe = new Regex("<Culture>([^<]+)</Culture>");
            var attrRe = new Regex("<MultiLanguageText\\b[^>]*Lang=\"([^\"]+)\"[^>]*>.*?</MultiLanguageText>", RegexOptions.Singleline);
            var langRe = new Regex("Lang=\"([^\"]+)\"");
            int changed = 0;

            foreach (var f in Directory.GetFiles(dst, "*.xml", SearchOption.AllDirectories))
            {
                try
                {
                    var txt = File.ReadAllText(f);
                    if (txt.IndexOf("<MultiLanguageText", StringComparison.Ordinal) < 0 &&
                        txt.IndexOf("<MultilingualTextItem", StringComparison.Ordinal) < 0) continue;
                    var outp = txt;
                    bool hit = false;

                    // 新写法：按 MultilingualText 分组处理，整组没有可用语言时把第一条改成目标语言
                    outp = groupRe.Replace(outp, g =>
                    {
                        var body = g.Value;
                        bool kept = false;
                        var filtered = itemRe.Replace(body, m =>
                        {
                            var c = cultureRe.Match(m.Value);
                            if (!c.Success) return m.Value;
                            if (Allowed(c.Groups[1].Value, cultures)) { kept = true; return m.Value; }
                            return "";
                        });
                        if (!kept)
                        {
                            // 一条都没留下：保留第一条，语言改成目标工程的语言
                            bool first = true;
                            filtered = itemRe.Replace(body, m =>
                            {
                                if (!first) return "";
                                first = false;
                                return cultureRe.Replace(m.Value, "<Culture>" + cultures[0] + "</Culture>", 1);
                            });
                        }
                        if (filtered != body) hit = true;
                        return filtered;
                    });

                    // 老写法：文件里一个可用语言都没有时，改语言而不是删文字
                    var langs = langRe.Matches(outp);
                    bool anyAllowed = false;
                    foreach (Match m in langs) if (Allowed(m.Groups[1].Value, cultures)) { anyAllowed = true; break; }
                    if (langs.Count > 0 && !anyAllowed)
                    {
                        outp = langRe.Replace(outp, "Lang=\"" + cultures[0] + "\"");
                        hit = true;
                    }
                    else if (langs.Count > 0)
                    {
                        outp = attrRe.Replace(outp, m =>
                        {
                            if (Allowed(m.Groups[1].Value, cultures)) return m.Value;
                            hit = true;
                            return "";
                        });
                    }

                    if (hit) { File.WriteAllText(f, outp, new UTF8Encoding(false)); changed++; }
                }
                catch (Exception ex) { Log("prepare " + Path.GetFileName(f) + " ERROR " + ex.Message); }
            }
            Log("prepare xml: " + changed + " 个文件整理语言文本");
            return dst;
        }

        private static bool Allowed(string culture, List<string> cultures)
        {
            foreach (var c in cultures)
                if (string.Equals(c, culture, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static void CleanupXml(string dir, string original)
        {
            if (dir == original) return;
            try { Directory.Delete(dir, true); } catch { }
        }

        private static void CopyDir(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(src)) CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        // 诊断：看 PLC 变量表到底进去了多少个标记（屏变量表按名字找 controller tag，找不到就整表导入失败）
        private static void LogPlcTags(Siemens.Engineering.SW.PlcSoftware sw)
        {
            try
            {
                var tables = HmiX.Prop(HmiX.Prop(sw, "TagTableGroup"), "TagTables");
                if (tables == null) { Log("plc 变量表：没有 TagTables"); return; }
                int total = 0;
                foreach (var tb in HmiX.Items(tables))
                {
                    var tags = HmiX.Prop(tb, "Tags");
                    var c = HmiX.Count(tags);
                    total += c;
                    Log("plc 变量表 " + HmiX.Str(tb, "Name") + " 标记数=" + c);
                }
                Log("plc 变量表合计 " + total + " 个标记");
            }
            catch (Exception ex) { Log("plc 变量表诊断失败：" + HmiX.Brief(ex)); }
        }

        private static int ImportAll(Siemens.Engineering.SW.PlcSoftware sw, string xmlDir, List<string> failed)        {
            try
            {
                int fixedRefs = FixMissingInstanceRefs(sw, xmlDir);
                if (fixedRefs > 0) Log("实例引用修复 " + fixedRefs + " 处");
            }
            catch (Exception ex) { Log("实例引用修复失败：" + HmiX.Brief(ex)); }
            var files = new List<string>(Directory.GetFiles(xmlDir, "*.xml", SearchOption.AllDirectories));
            // hmi 目录是屏的画面/变量、graphics 是工程级图片资源（都是 HMI 对象），
            // 不能当 PLC 块灌进 PLC 软件（否则报 root object MultiLingualGraphic / HMI 对象 out of context）
            files.RemoveAll(delegate (string p) { return IsNonPlcXml(p); });
            files.Sort((a, b) => Rank(a).CompareTo(Rank(b)));

            var pending = new List<string>(files);
            var errs = new Dictionary<string, string>();
            int ok = 0;
            for (int round = 1; round <= 8 && pending.Count > 0; round++)
            {
                var still = new List<string>();
                foreach (var f in pending)
                {
                    string e; if (TryImport(sw, f, out e)) { ok++; errs.Remove(f); } else { errs[f] = e; still.Add(f); }
                    if (_poisoned) break;
                }
                if (_poisoned || still.Count == pending.Count) { pending = still; break; }
                pending = still;
            }
            if (_poisoned)
            {
                Note("PLC 程序导入在对象失效处中止（已导入 " + ok + "/" + files.Count + "）");
                failed.Add("导入过程中博途工程对象失效，已中止（前一个失败对象见日志）");
                return ok;
            }
            // 把每个失败文件和原因打出来：别静默，PLC 变量表没进去会连带屏变量表全部导入失败
            foreach (var kv in errs)
                Log("plc 导入失败 " + Path.GetFileName(kv.Key) + " : " + HmiX.Brief(new Exception(kv.Value)));
            Log("plc 对象导入 " + ok + "/" + files.Count + "（失败 " + errs.Count + "）");

            // 剩下的：实例 DB 不靠 XML 灌，按 FB 类型原生创建（XML 里的指令实例类型版本不被目标版本接受）
            var last = new List<string>();
            foreach (var f in pending)
            {
                var txt = File.ReadAllText(f);
                if (!txt.Contains("<SW.Blocks.InstanceDB")) { last.Add(Path.GetFileName(f) + "：" + (errs.ContainsKey(f) ? errs[f] : "")); continue; }
                var nm = Regex.Match(txt, "<Name>([^<]+)</Name>").Groups[1].Value;
                var inst = Regex.Match(txt, "<InstanceOfName>([^<]+)</InstanceOfName>").Groups[1].Value;
                try
                {
                    sw.BlockGroup.Blocks.CreateInstanceDB(nm, true, 1, inst);
                    ok++;
                }
                catch (Exception ex)
                {
                    last.Add(Path.GetFileName(f) + "（实例 DB 创建失败：" + ex.Message + "；XML 导入：" + (errs.ContainsKey(f) ? errs[f] : "") + "）");
                }
            }
            failed.AddRange(last);
            return ok;
        }

        // 源工程里偶尔留着“悬空的实例引用”：T_CONFIG 这类系统指令的实例槽写着 T_CONFIG_DB，
        // 而工程里真实存在的却是名叫 T_CONFIG 的全局 DB（DB 改过名、TIA 没同步这处引用）。
        // 不能把引用改指到 T_CONFIG：工程内 DB 与库元素同名时 TIA 优先命中库，会报
        // “A library element cannot be used as a parameter”。改为复制一份同名副本 DB
        // （T_CONFIG_DB），引用保持不动，原 DB 继续给其它符号引用用。
        private static int FixMissingInstanceRefs(Siemens.Engineering.SW.PlcSoftware sw, string xmlDir)
        {
            var files = new List<string>(Directory.GetFiles(xmlDir, "*.xml", SearchOption.AllDirectories));
            files.RemoveAll(delegate (string p) { return IsNonPlcXml(p); });

            // 现有块名 → 文件；顺手收一份已用块号，副本要挑没被占用的号
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var usedNumbers = new HashSet<int>();
            int maxNumber = 0;
            foreach (var f in files)
            {
                var txt = File.ReadAllText(f);
                var m = Regex.Match(txt, "<Name>([^<]+)</Name>");
                if (!m.Success) continue;
                byName[m.Groups[1].Value] = f;
                var mn = Regex.Match(txt, "<Number>(\\d+)</Number>");
                int num;
                if (mn.Success && int.TryParse(mn.Groups[1].Value, out num))
                {
                    usedNumbers.Add(num);
                    if (num > maxNumber) maxNumber = num;
                }
            }

            // 收集所有悬空的全局实例引用
            var missing = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in files)
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(f),
                    "<Instance\\s+Scope=\"GlobalVariable\"[^>]*>\\s*<Component\\s+Name=\"([^\"]+)\""))
                {
                    var r = m.Groups[1].Value;
                    if (byName.ContainsKey(r) || !seen.Add(r)) continue;
                    missing.Add(r);
                }
            }

            int n = 0;
            foreach (var refName in missing)
            {
                if (!refName.EndsWith("_DB", StringComparison.OrdinalIgnoreCase)) continue;
                var baseName = refName.Substring(0, refName.Length - 3);
                if (!byName.ContainsKey(baseName)) continue;

                // 源工程里这个实例 DB 根本不存在（DB 改过名、调用没同步）。不能改引用名（会命中库元素），
                // 也不能删网络（会丢功能）：把同名的全局 DB 克隆成同名副本 DB（实例 DB 形式），
                // 引用保持不动，原 DB 继续给其它符号引用用。副本写成 XML 放进导入目录，由 ImportAll 导入。
                int num = NextFreeNumber(maxNumber, usedNumbers);
                var srcXml = File.ReadAllText(byName[baseName]);
                var fbName = string.Equals(baseName, "T_CONFIG", StringComparison.OrdinalIgnoreCase) ? "T_CONFIG_SFB" : baseName;
                var repXml = CloneAsInstanceDB(srcXml, baseName, fbName, refName, num);
                var outFile = Path.Combine(xmlDir, refName + ".xml");
                File.WriteAllText(outFile, repXml, new UTF8Encoding(false));
                byName[refName] = outFile;
                n++;
                Log("补建同名副本 DB " + refName + "（克隆自 " + baseName + "，DB" + num + "，引用不动、功能保留）");
            }
            return n;
        }

        // 只改 Symbol 里的首级组件名；Part 的指令名不能动
        private static void RenameSymbolRefs(string xmlDir, string oldName, string newName)
        {
            var oldTag = "<Component Name=\"" + oldName + "\"";
            var newTag = "<Component Name=\"" + newName + "\"";
            foreach (var f in Directory.GetFiles(xmlDir, "*.xml", SearchOption.AllDirectories))
            {
                var d = Path.GetDirectoryName(f);
                if (IsNonPlcXml(f)) continue;
                var txt = File.ReadAllText(f);
                if (txt.IndexOf(oldTag, StringComparison.Ordinal) < 0) continue;
                File.WriteAllText(f, txt.Replace(oldTag, newTag), new UTF8Encoding(false));
            }
        }

        // 导出目录里不属于 PLC 块的 XML：hmi\（屏画面/变量等）与 graphics\（工程级图片资源）
        private static bool IsNonPlcXml(string p)
        {
            var d = Path.GetDirectoryName(p);
            if (d == null) return false;
            var s = d + "\\";
            return s.IndexOf("\\hmi\\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   s.IndexOf("\\graphics\\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   s.EndsWith("\\graphics\\", StringComparison.OrdinalIgnoreCase);
        }

        private static int BlockNumberOf(string xml)
        {
            var m = Regex.Match(xml, "<Number>(\\d+)</Number>");
            int n;
            return m.Success && int.TryParse(m.Groups[1].Value, out n) ? n : 0;
        }

        // 把全局 DB 的接口原样搬成 InstanceDB：补 InstanceOfName / InstanceOfType，
        // 并补空的 Input / Output / InOut 段（实例接口必须有这几段，源 DB 只有 Static）。
        private static string CloneAsInstanceDB(string xml, string oldName, string fbName, string newName, int number)
        {
            xml = xml.Replace("<SW.Blocks.GlobalDB", "<SW.Blocks.InstanceDB");
            xml = xml.Replace("</SW.Blocks.GlobalDB>", "</SW.Blocks.InstanceDB>");
            var head = "<AttributeList>";
            var at = xml.IndexOf(head, StringComparison.Ordinal);
            if (at >= 0)
            {
                var insert = head + "\r\n      <AutoNumber>false</AutoNumber>\r\n      <InstanceOfName>" + fbName +
                             "</InstanceOfName>\r\n      <InstanceOfType>FB</InstanceOfType>";
                xml = xml.Substring(0, at) + insert + xml.Substring(at + head.Length);
            }
            var st = xml.IndexOf("<Section Name=\"Static\">", StringComparison.Ordinal);
            if (st >= 0 && xml.IndexOf("<Section Name=\"Input\"", StringComparison.Ordinal) < 0)
            {
                xml = xml.Substring(0, st) +
                      "<Section Name=\"Input\" />\r\n          <Section Name=\"Output\" />\r\n          <Section Name=\"InOut\" />\r\n          " +
                      xml.Substring(st);
            }
            return RenameBlock(xml, oldName, newName, number);
        }

        // 只改块级的 <Name> / <Number>，接口成员里的 <Name> 一个都不能动
        private static string RenameBlock(string xml, string oldName, string newName, int number)
        {
            var tag = xml.IndexOf("<SW.Blocks.GlobalDB", StringComparison.Ordinal);
            if (tag < 0) tag = xml.IndexOf("<SW.Blocks.InstanceDB", StringComparison.Ordinal);
            var oldTag = "<Name>" + oldName + "</Name>";
            var nameTag = tag < 0 ? -1 : xml.IndexOf(oldTag, tag, StringComparison.Ordinal);
            if (nameTag >= 0)
            {
                xml = xml.Substring(0, nameTag) + "<Name>" + newName + "</Name>" +
                      xml.Substring(nameTag + oldTag.Length);
                tag = nameTag;
            }
            var idx = tag < 0 ? -1 : xml.IndexOf("<Number>", tag, StringComparison.Ordinal);
            if (idx >= 0 && number > 0)
            {
                var end = xml.IndexOf("</Number>", idx, StringComparison.Ordinal);
                if (end > idx)
                    xml = xml.Substring(0, idx) + "<Number>" + number + "</Number>" + xml.Substring(end + "</Number>".Length);
            }
            return xml;
        }

        private static int NextFreeNumber(int maxNumber, HashSet<int> used)
        {
            int n = maxNumber + 1;
            while (used.Contains(n)) n++;
            used.Add(n);
            return n;
        }

        private static bool TryImport(Siemens.Engineering.SW.PlcSoftware sw, string f, out string err)
        {
            var name = Path.GetFileName(f);
            err = "";
            try
            {
                var nm = Regex.Match(File.ReadAllText(f), "<Name>([^<]+)</Name>").Groups[1].Value;
                if (name.EndsWith(".udt.xml"))
                {
                    if (sw.TypeGroup.Types.Find(nm) != null) return true;   // 目标工程自带同名类型
                    sw.TypeGroup.Types.Import(new FileInfo(f), Siemens.Engineering.ImportOptions.None);
                }
                else if (name.EndsWith(".tags.xml"))
                {
                    // 源工程会导出空的默认变量表（只有 <SW.Tags.PlcTagTable><Name>默认变量表</Name>，0 个 PlcTag）。
                    // 目标新工程本来就自带同名空表，导入会报 already contains an object with same values for 'Name'；
                    // 重命名兜底又会和真正的 273 标记表“默认变量表_导入”撞名。空表没有任何标记，直接跳过。
                    var probe = File.ReadAllText(f);
                    if (!Regex.IsMatch(probe, "<SW\\.Tags\\.PlcTag\\b")) return true;
                    // 注意：绝不能因为“目标工程已有同名变量表”就跳过导入。
                    // 新建工程的默认变量表正好叫「默认变量表」，与源工程同名，
                    // 一跳过就是整张表的标记（这里 273 个）全丢，块里的 Tag "xx" not defined
                    // 会把块编译成“不一致”，最后导不出任何块 —— 用户看到的就是“文件丢失”。
                    var fi = new FileInfo(f);
                    try
                    {
                        sw.TagTableGroup.TagTables.Import(fi, Siemens.Engineering.ImportOptions.None);
                    }
                    catch
                    {
                        // 同名冲突：换一个表名再导一次，标记的名字不变，块引用照样能解析
                        var txt = File.ReadAllText(f);
                        var head = new Regex("(<SW\\.Tags\\.PlcTagTable\\b[^>]*>[\\s\\S]*?<Name>)([^<]*)(</Name>)");
                        if (!head.IsMatch(txt)) throw;
                        var renamed = head.Replace(txt, "$1" + nm + "_导入$3", 1);
                        var tmp = Path.Combine(Path.GetTempPath(), "tia-tags-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".xml");
                        File.WriteAllText(tmp, renamed, new UTF8Encoding(false));
                        try { sw.TagTableGroup.TagTables.Import(new FileInfo(tmp), Siemens.Engineering.ImportOptions.None); }
                        finally { try { File.Delete(tmp); } catch { } }
                    }
                }
                else sw.BlockGroup.Blocks.Import(new FileInfo(f), Siemens.Engineering.ImportOptions.None);
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                bool disp = IsDisposedError(ex);
                Note("导入失败 " + name + "：" + ex.GetType().Name + ": " + ex.Message);
                if (disp) { _poisoned = true; Note("博途工程对象已失效（disposed），中止后续导入"); }
                return false;
            }
        }

        // 排序：UDT(0) → 变量表(1) → FB/FC(2) → 全局DB(3)，实例 DB 排在其 FB 之后
        private static int Rank(string path)
        {
            var n = Path.GetFileName(path).ToLowerInvariant();
            if (n.EndsWith(".udt.xml")) return 0;
            if (n.EndsWith(".tags.xml")) return 1;
            if (n.EndsWith("_db.xml") || n.Contains("_db.")) return 3;
            return 2;
        }

        // ---------------------------------------------------------------- 工具

        private static Dictionary<string, string> ParseArgs(string[] args)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i++)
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

        private static string JsonEscape(string s)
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
            string msg = ex == null ? "" : (ex.Message ?? "");
            string missing = MissingProducts(msg);
            if (missing != null)
            {
                string m = "重建工程时博途提示本机没装这些选件/附加包：" + missing +
                           "。请装上该选件，或换一台装了的电脑再转（这是博途自身的产品检查，不是转换出错）。";
                return "{\"ok\":false,\"error\":\"" + JsonEscape(m) + "\"}";
            }
            if (msg.IndexOf("Security error", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "{\"ok\":false,\"error\":\"" + JsonEscape(
                    "博途 Openness 授权没通过：弹出的“Openness 访问”窗口 2 分钟内没有确认。"
                    + "请在窗口里点“全部选定”再确定，然后重试。") + "\"}";
            }
            return "{\"ok\":false,\"error\":\"" + JsonEscape(ex == null ? "未知错误" : (ex.GetType().Name + ": " + msg)) + "\"" +
                   DiagSuffix() + "}";
        }

        // 把出错时所在阶段和最近的失败原因带回内核，直接写进 gui.log，便于定位跨版本差异
        private static string DiagSuffix()
        {
            var sb = new StringBuilder();
            if (_stage.Length > 0) sb.Append("；阶段=").Append(_stage);
            if (_notes.Count > 0)
            {
                sb.Append("；失败原因=");
                // 最关键的是最前面（真正触发博途失效的那个导入），后面多是 disposed 连锁
                var idxs = new List<int>();
                for (int i = 0; i < _notes.Count && i < 3; i++) idxs.Add(i);
                if (_notes.Count > 6) { idxs.Add(-1); idxs.Add(_notes.Count - 2); idxs.Add(_notes.Count - 1); }
                else for (int i = 3; i < _notes.Count && i < 6; i++) idxs.Add(i);
                foreach (var i in idxs)
                {
                    if (i < 0) { sb.Append(" | ..."); continue; }
                    sb.Append(" | ").Append(_notes[i]);
                }
            }
            sb.Append("；日志=%TEMP%\\tia-builder.log");
            return ",\"diag\":\"" + JsonEscape(sb.ToString()) + "\"";
        }

        // 与 Host.cs 同一套识别逻辑：博途“缺产品”有多种说法，统一把产品名抠出来
        private static string MissingProducts(string msg)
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
            string tail = msg.Substring(start).TrimStart();
            if (tail.StartsWith(":")) tail = tail.Substring(1).TrimStart();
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
                // 全局 VBScript 脚本：画面按钮事件按名字调用脚本函数（IPAddress/ChangeConnect 等）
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
        // 图片，不建出来的话屏编译报 "No graphic assigned to ..."。
        internal static object GraphicsOf(object project)
        {
            if (project == null) return null;
            var g = Prop(project, "Graphics");
            if (g != null) return g;
            var prov = ServiceNamed(project, "GraphicsProvider");
            if (prov == null) return null;
            return Prop(prov, "Graphics");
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

        // 把工程图片导回目标工程：在建设备/灌画面之前调用（画面里的引用靠名字对上号）。
        // 每张图片 XML 旁边的 "<名> files" 子目录里是图片本体，TIA 按相对路径取，整目录原样带着即可。
        internal static int ImportGraphics(object project, string dir, List<string> warnings)
        {
            if (project == null || !Directory.Exists(dir)) return 0;
            var coll = GraphicsOf(project);
            if (coll == null)
            {
                if (warnings != null) warnings.Add("目标版本的工程没有图片集合（Graphics），图片资源未导入");
                return 0;
            }
            System.Reflection.MethodInfo m = null;
            try { m = coll.GetType().GetMethod("Import", new Type[] { typeof(FileInfo), typeof(Siemens.Engineering.ImportOptions) }); }
            catch { m = null; }
            if (m == null)
            {
                if (warnings != null) warnings.Add("目标版本的图片集合不支持 XML 导入");
                return 0;
            }
            string[] all;
            try { all = Directory.GetFiles(dir, "*.xml"); }
            catch { return 0; }
            int ok = 0, n = 0;
            foreach (var f in all)
            {
                n++;
                try { m.Invoke(coll, new object[] { new FileInfo(f), Siemens.Engineering.ImportOptions.Override }); ok++; }
                catch (Exception ex)
                {
                    if (warnings != null) warnings.Add("图片导入失败：" + Path.GetFileName(f) + " " + Brief(ex));
                    T("pictures import fail " + f + " " + Brief(ex));
                }
            }
            T("hmi pictures 导入 " + ok + "/" + n);
            return ok;
        }

        // ---------------- 导入 ----------------

        internal static int ImportDevice(object sw, string family, string root, List<string> warnings, List<string> noted, string tagSrcRoot = null)
        {
            if (sw == null || !Directory.Exists(root)) return 0;
            int ok = 0;
            if (family == "comfort")
            {
                // 顺序按"谁是别的东西的依赖"排：模板/弹出/侧滑 → 画面 → 连接 → 全局元素。
                // 变量表放最后，而且单独 try：变量表 XML 里的变量是按符号寻址、指向连接对象的，
                // 连接还没在新工程里重建出来时导入变量表会让博途抛 NonRecoverableException
                // 并把整个 Portal 一起 Dispose（实测：后面三台屏全部建不出来）。
                // graphiclists 与导出侧一致跳过：XML 根本导不出来，导入也无从谈起（导入还会再崩一次博途）
                // 关键顺序：连接 → 变量表 → 画面/模板/弹出/侧滑 → 全局元素。
                // 画面事件（SetBit/ResetBit 等）的 Tag 参数是在导入画面当时按变量名绑定到变量对象的；
                // 如果先导画面、后面又导入连接或变量表（Override），旧对象被替换，画面事件就悬空，
                // V19 编译会报 “The parameter of a function is not available for trigger 按钮_4, event 'Press'”。
                ok += ImpColl(Prop(sw, "Connections"), "connections", root, warnings);
                int tagOk = 0;
                if (!Program.SkipTags) tagOk = ImportTagsSafely(sw, root, warnings);
                else if (!string.IsNullOrEmpty(tagSrcRoot))
                {
                    // 构建时变量表来自改写后的 *_屏变量源（绝对寻址），在连接导入之后、画面导入之前灌入
                    string tr = Path.Combine(tagSrcRoot, "hmi", Path.GetFileName(root.TrimEnd('\\', '/')));
                    if (Directory.Exists(Path.Combine(tr, "tags")))
                    {
                        T("hmi tags 构建内导入（画面之前）");
                        tagOk = ImportTagsSafely(sw, tr, warnings);
                    }
                }
                ok += ImpColl(Prop(sw, "TextLists"), "textlists", root, warnings);
                // 全局 VBScript 脚本要在画面之前导入：按钮事件是按名字调用这些脚本函数的
                ok += ImportScripts(Prop(sw, "VBScriptFolder"), root, warnings);
                ok += ImpColl(Prop(Prop(sw, "ScreenTemplateFolder"), "ScreenTemplates"), "templates", root, warnings);
                ok += ImpColl(Prop(Prop(sw, "ScreenPopupFolder"), "ScreenPopups"), "popups", root, warnings);
                ok += ImpColl(Prop(Prop(sw, "ScreenSlideinFolder"), "ScreenSlideins"), "slideins", root, warnings);
                ok += ImpColl(Prop(Prop(sw, "ScreenFolder"), "Screens"), "screens", root, warnings);
                ok += ImpColl(Prop(sw, "ScreenGlobalElements"), "global", root, warnings);
                ok += tagOk;
            }
            else
            {
                ok += ImpGeneric(sw, root, warnings, noted);
            }
            return ok;
        }

        // ---- HMI 与 PLC 的通信连接（NetPro 的 HmiConnection）----
        // 屏的 HmiTarget.Connections 永远是 0；真连接挂在 DeviceItem(HMI_RT_x) 的
        // CommunicationManagement 服务上。不把这条连接重建出来，变量表的
        // <Connection> 就是悬空引用，导入 NonRecoverable、屏编译 300+ 错。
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

        // 按类型短名取服务：不同版本里同一个服务的命名空间会变（V20 与 V21 就不一样），
        // 所以不猜全名：先在已加载的程序集里按短名找到服务类型，再对 GetService<T> 做 MakeGenericMethod。
        internal static object ServiceNamed(object item, string shortTypeName)
        {
            if (item == null) return null;
            var svcType = FindTypeByShortName(shortTypeName);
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

        internal static Type FindTypeByShortName(string shortName)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] ts;
                try { ts = a.GetTypes(); } catch { continue; }
                foreach (var t in ts) if (t.Name == shortName) return t;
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

        internal static object Call(object o, string name, params object[] args)
        {
            if (o == null) return null;
            foreach (var m in o.GetType().GetMethods())
            {
                if (m.Name != name) continue;
                if (m.GetParameters().Length != args.Length) continue;
                try { return m.Invoke(o, args); } catch { return null; }
            }
            return null;
        }

        internal static void WalkItems(object dev, ItemVisitor visit, string prefix)
        {
            var roots = Prop(dev, "DeviceItems");
            if (roots == null) return;
            foreach (var it in Items(roots)) WalkItem(it, visit, prefix);
        }

        internal delegate void ItemVisitor(object item, string path);

        private static void WalkItem(object it, ItemVisitor visit, string prefix)
        {
            var name = Str(it, "Name");
            var path = prefix.Length == 0 ? name : prefix + "/" + name;
            visit(it, path);
            var kids = Prop(it, "Items");
            if (kids == null) return;
            foreach (var k in Items(kids)) WalkItem(k, visit, path);
        }

        internal static object HmiItem(object dev)
        {
            object found = null;
            WalkItems(dev, delegate (object it, string path)
            {
                if (found != null) return;
                object sw = null;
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

        // 按名字找网络节点：在 dev 里遍历所有接口，取 NetworkInterface.Nodes 里名字匹配的节点
        internal static object FindNode(object dev, string nodeName, out object ifaceItem)
        {
            object node = null;
            object itemFound = null;
            WalkItems(dev, delegate (object it, string path)
            {
                if (node != null) return;
                var ni = Service(it, "Siemens.Engineering.HW.Features.NetworkInterface");
                if (ni == null) return;
                var nodes = Prop(ni, "Nodes");
                if (nodes == null) return;
                foreach (var n in Items(nodes))
                {
                    if (node == null && itemFound == null) { node = n; itemFound = it; }
                    if (nodeName.Length > 0 && Str(n, "Name") == nodeName) { node = n; itemFound = it; return; }
                }
            }, "");
            ifaceItem = itemFound;
            return node;
        }

        // 读 hmi\<dev>\connections.txt，在目标工程里把 HMI↔PLC 连接重建出来
        internal static int EnsureConnections(object hdev, string hdir, string srcRoot, Siemens.Engineering.Project project, List<string> warnings)
        {
            return EnsureConnections(hdev, hdir, srcRoot, project, warnings, null);
        }

        // hsw0：设备创建时就拿到的屏软件对象。前一台屏导入失败会让博途把别的设备的句柄作废，
        // 这时再从 hdev 上重新找软件容器会报“没有容器”，直接用创建时留下的对象最稳。
        internal static int EnsureConnections(object hdev, string hdir, string srcRoot, Siemens.Engineering.Project project, List<string> warnings, object hsw0)
        {
            var file = Path.Combine(hdir, "connections.txt");
            if (!File.Exists(file) && srcRoot != null)
            {
                var alt = Path.Combine(Path.Combine(srcRoot, "hmi"), new DirectoryInfo(hdir).Name, "connections.txt");
                if (File.Exists(alt)) file = alt;
            }
            T("hmi conn 清单 " + file + " exists=" + File.Exists(file));
            if (!File.Exists(file)) return 0;
            var item = hsw0 == null ? HmiItem(hdev) : null;
            var hsw = hsw0 ?? SoftwareOf(hdev);
            if (hsw == null) { T("hmi conn 无 HMI 软件容器"); if (warnings != null) warnings.Add("屏连接未重建：找不到 HMI 软件容器"); return 0; }
            // 实测结论（V20 验证通过）：
            //   Comfort 屏的连接挂在 HmiTarget.Connections 上（屏软件侧，非 NetPro 层），只能 Import；
            //   Unified 屏的连接挂在 HmiSoftware.Connections 上，有 Create，可以建完再写属性。
            var fam = Family(hsw);
            var isBasic = IsBasicHmiDevice(hdev);
            T("hmi conn 软件 " + (hsw == null ? "null" : hsw.GetType().Name) + " fam=" + fam + " order=" + DeviceOrderNo(hdev) + " basic=" + isBasic);
            if (fam == "comfort" && Prop(hsw, "Connections") != null)
                return ImportConnections(hsw, file, project, warnings, isBasic);
            if (fam == "unified" && Prop(hsw, "Connections") != null)
                return UnifiedConnections(hsw, file, project, warnings);
            var cmType = FindTypeByShortName("CommunicationManagement");
            var cm = ServiceNamed(item, "CommunicationManagement");
            T("hmi conn cmType=" + (cmType == null ? "null" : cmType.FullName) + " cm=" + (cm == null ? "null" : "ok"));
            var conns = Prop(cm, "Connections");
            if (conns == null)
            {
                // 兜底：软件侧找不到 Connections 时再试一次屏软件对象
                T("hmi conn 无 CommunicationManagement，改走 HMI 软件侧连接导入");
                return ImportConnections(hsw, file, project, warnings, isBasic);
            }

            var connType = FindType("Siemens.Engineering.HW.CommunicationConnections.HmiConnection");
            if (connType == null) connType = FindTypeByShortName("HmiConnection");
            T("hmi conn connType=" + (connType == null ? "null" : connType.FullName) + " connsCount=" + Count(conns));
            if (connType == null) { if (warnings != null) warnings.Add("屏连接未重建：Openness 里没有 HmiConnection 类型"); return 0; }
            System.Reflection.MethodInfo create = null;
            foreach (var m in conns.GetType().GetMethods())
                if (m.Name == "Create" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 3) { create = m; break; }
            if (create == null) { if (warnings != null) warnings.Add("屏连接未重建：ConnectionComposition 没有 Create 方法"); return 0; }
            T("hmi conn 准备 item=" + (item != null) + " cm=" + (cm != null) + " conns=" + (conns != null) + " type=" + (connType != null));

            int ok = 0;
            foreach (var raw in File.ReadAllLines(file))
            {
                if (raw.Trim().Length == 0) continue;
                var p = raw.Split('|');
                if (p.Length < 6) continue;
                var name = p[0]; var ip = p[1]; var locSub = p[2]; var locNode = p[3];
                var partnerDev = p[4]; var partnerNode = p[5]; var partSub = p.Length > 6 ? p[6] : "";
                var ap = p.Length > 7 ? p[7] : ""; var sync = p.Length > 8 ? p[8] : "";
                try
                {
                    object iface;
                    var localNode = FindNode(hdev, locNode, out iface);
                    T("hmi conn 本地节点 " + locNode + " -> " + (localNode == null ? "null" : "ok") + " item=" + (iface == null ? "null" : Str(iface, "Name")));
                    if (localNode == null) { warnings.Add("屏连接 " + name + " 未建：屏上没有 " + locNode + " 节点"); continue; }
                    // 本地接口挂到子网（目标工程里可能还没有这个子网）
                    if (locSub.Length > 0)
                    {
                        var subs = Prop(project, "Subnets");
                        object subnet = subs == null ? null : Call(subs, "Find", locSub);
                        try
                        {
                            if (subnet != null) Call(localNode, "ConnectToSubnet", subnet);
                            else Call(localNode, "CreateAndConnectToSubnet", locSub);
                        }
                        catch (Exception ex) { T("hmi conn 连子网失败 " + locSub + " " + Brief(ex)); }
                    }
                    if (ip.Length > 0) { try { Call(localNode, "SetAttribute", "IpAddress", ip); } catch { } }
                    try { Call(localNode, "SetAttribute", "SubnetMask", "255.255.255.0"); } catch { }

                    // 对端（PLC）
                    object partnerItem = null;
                    foreach (var d in Items(Prop(project, "Devices")))
                    {
                        WalkItems(d, delegate (object it, string path)
                        {
                            if (partnerItem == null && Str(it, "Name") == partnerDev) partnerItem = it;
                        }, "");
                        if (partnerItem != null) break;
                    }
                    if (partnerItem == null) { warnings.Add("屏连接 " + name + " 未建：目标工程里找不到 PLC " + partnerDev); continue; }
                    object pIface;
                    var partnerNodeObj = FindNode(partnerItem, partnerNode, out pIface);
                    if (partnerNodeObj == null) partnerNodeObj = FindNode(partnerItem, "", out pIface);
                    if (partnerNodeObj == null) { warnings.Add("屏连接 " + name + " 未建：PLC 没有网络节点"); continue; }
                    if (partSub.Length > 0)
                    {
                        var subs = Prop(project, "Subnets");
                        object subnet = subs == null ? null : Call(subs, "Find", partSub);
                        try
                        {
                            if (subnet != null) Call(partnerNodeObj, "ConnectToSubnet", subnet);
                            else Call(partnerNodeObj, "CreateAndConnectToSubnet", partSub);
                        }
                        catch { }
                    }

                    object created = null;
                    try { created = create.MakeGenericMethod(connType).Invoke(conns, new object[] { localNode, partnerItem, partnerNodeObj }); }
                    catch (Exception ex) { warnings.Add("屏连接 " + name + " 创建失败：" + Brief(ex)); T("hmi conn create fail " + name + " " + Brief(ex)); continue; }
                    if (created == null) { warnings.Add("屏连接 " + name + " 创建返回空"); continue; }
                    try { Call(created, "SetAttribute", "LocalConnectionName", name); } catch (Exception ex) { T("hmi conn 改名失败 " + name + " " + Brief(ex)); }
                    if (ap.Length > 0) { try { Call(created, "SetAttribute", "AccessPoint", ap); } catch { } }
                    if (sync.Length > 0) { try { Call(created, "SetAttribute", "TimeSynchronizationMode", sync); } catch { } }
                    if (ip.Length > 0) { try { Call(created, "SetAttribute", "LocalAddress", ip); } catch { } }
                    ok++;
                    T("hmi conn 建好 " + name + " " + ip + " -> " + partnerDev + "/" + partnerNode);
                }
                catch (Exception ex) { warnings.Add("屏连接 " + name + " 异常：" + Brief(ex)); }
            }
            T("hmi conn 完成 " + ok + "/" + File.ReadAllLines(file).Length);
            return ok;
        }

        // Comfort 屏（V15.1–V21 都一样）：连接挂在 HmiTarget.Connections 上，Openness 只给 Import。
        // 但导入「TIA 自己导出的连接 XML」是完全可行的（V20 实测：导入成功、IP 落盘、再导出可回读）。
        // 关键属性，少一个就报 Cannot create the 'Hmi.Communication.Connection' object：
        //   Driver        S7_1200_OMS / S7_1500_OMS      ← 不是界面上的 "SIMATIC S7 1200"
        //   InterfaceType ETHERNET                        ← 全大写
        //   PhysicId      S7_ETHERNET_IP4
        //   ProtocolId    S7_ETHERNET_IP4
        // 地址不是属性，而是 PhysicValues / ProtocolValues 下的 NameValuePair：
        //   LocAddress = 屏 IP，RemStAddress = PLC IP（<Name>x</Name><Value>ip</Value>）
        // 连接名在工程内必须唯一（跨所有屏），重名报 The name 'x' is not unique.
        internal static int ImportConnections(object hsw, string file, Siemens.Engineering.Project project, List<string> warnings, bool isBasic)
        {
            if (hsw == null) { T("hmi conn 导入跳过：SoftwareOf 为空"); if (warnings != null) warnings.Add("屏连接未重建：找不到 HMI 软件"); return 0; }
            if (!File.Exists(file)) { T("hmi conn 导入跳过：清单不存在"); return 0; }
            var conns = Prop(hsw, "Connections");
            T("hmi conn 导入 sw=" + hsw.GetType().FullName + " connsProp=" + (conns == null ? "null" : "ok"));
            if (conns == null) { if (warnings != null) warnings.Add("屏连接未重建：该版本 Openness 不提供 Connections"); return 0; }
            System.Reflection.MethodInfo imp = null;
            foreach (var m in conns.GetType().GetMethods())
            {
                if (m.Name != "Import") continue;
                var ps = m.GetParameters();
                if (ps.Length == 2) { imp = m; break; }
            }
            if (imp == null) { if (warnings != null) warnings.Add("屏连接未重建：Connections 没有 Import 方法"); return 0; }
            var optType = imp.GetParameters()[1].ParameterType;
            object opt = null;
            if (optType.IsEnum)
            {
                foreach (var nm0 in new[] { "Override", "None" })
                {
                    try { opt = Enum.Parse(optType, nm0); break; } catch { }
                }
            }

            var defaultDriver = DriverForPlc(project);
            
            var fallbackDriver = isBasic && !defaultDriver.StartsWith("SMART_", StringComparison.OrdinalIgnoreCase)
                ? "SMART_" + defaultDriver : defaultDriver;
            var ver = VerTag();
            var existing = AllConnNames(project);
            var dir = Path.GetDirectoryName(file);
            var tpl = FindTemplate(dir);
            T("hmi conn 模板 " + (tpl == null ? "（无，用内置最小 ML）" : tpl) + " driver=" + fallbackDriver + " basic=" + isBasic + " ver=V" + ver);

            int ok = 0, idx = 0;
            foreach (var raw in File.ReadAllLines(file))
            {
                if (raw.Trim().Length == 0) continue;
                var p = raw.Split('|');
                if (p.Length < 6) continue;
                var wantName = p[0]; var locIp = p[1]; var partnerDev = p[4];
                if (partnerDev.Length == 0) partnerDev = FirstPlcName(project);
                var partnerNode = p.Length > 5 ? p[5] : "";
                idx++;
                var name = wantName;
                int dup = 1;
                while (existing.Contains(name) && dup++ < 50) name = wantName + "_" + dup;
                if (name != wantName)
                {
                    T("hmi conn 连接名重复，改名为 " + name);
                    if (warnings != null) warnings.Add("屏连接重名：" + wantName + " 已存在，改用 " + name + "（变量表可能需同步）");
                }
                var remIp = p.Length > 9 && p[9].Length > 0 ? p[9] : PartnerNodeIp(project, partnerDev, partnerNode);
                // 源连接的真实 Driver（第11列）：Basic 面板与 Comfort 面板支持的驱动标识不同，优先沿用源工程值
                var driver = NormalizeHmiDriver(p.Length > 10 ? p[10] : "", fallbackDriver);
                if (remIp.Length == 0)
                {
                    // 源工程 PLC 网络节点上没配 IP（集成式连接靠设备名），但屏的连接对象必须有对端地址，
                    // 否则变量表里按符号寻址的 controller tag 全部“找不到”。同网段取 .1 补上，日志留痕。
                    remIp = DerivePartnerIp(locIp);
                    T("hmi conn 源工程 PLC 无 IP，按屏网段补对端 IP " + remIp + "（屏 " + locIp + "）");
                    if (warnings != null && remIp.Length > 0)
                        warnings.Add("屏 " + name + "：源工程 PLC 未配 IP，为保持连接可用按同网段补了 " + remIp + "，可在博途里改");
                }
                var xml = Path.Combine(dir, "conn_" + idx + ".xml");
                string body = tpl != null
                    ? FillConnTemplate(File.ReadAllText(tpl), name, driver, locIp, remIp, ver)
                    : MinimalConnXml(name, driver, locIp, remIp, ver);
                File.WriteAllText(xml, body, new UTF8Encoding(false));
                try
                {
                    imp.Invoke(conns, new object[] { new FileInfo(xml), opt });
                    ok++;
                    existing.Add(name);
                    T("hmi conn 导入成功 " + name + " loc=" + locIp + " rem=" + remIp + " driver=" + driver);
                }
                catch (Exception ex)
                {
                    var ie = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                    T("hmi conn 导入失败 " + name + " " + Brief(ie) + " xml=" + xml);
                    if (warnings != null) warnings.Add("屏连接 " + name + " 导入失败：" + Brief(ie));
                    break;
                }
            }
            T("hmi conn 导入完成 " + ok + "/" + idx);
            return ok;
        }

        // Unified 屏：HmiSoftware.Connections 有 Create(name)（反射确认 V20/V21 都有），
        // 建完写 CommunicationDriver / Station / Partner / InitialAddress，
        // DriverProperties 里的项按名字写值（各版本名字不同，能写就写，写不上给告警）。
        internal static int UnifiedConnections(object hsw, string file, Siemens.Engineering.Project project, List<string> warnings)
        {
            if (hsw == null) { if (warnings != null) warnings.Add("Unified 屏连接未建：找不到 HMI 软件"); return 0; }
            var conns = Prop(hsw, "Connections");
            if (conns == null) { if (warnings != null) warnings.Add("Unified 屏连接未建：没有 Connections"); return 0; }
            System.Reflection.MethodInfo create = null;
            foreach (var m in conns.GetType().GetMethods())
                if (m.Name == "Create" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string)) { create = m; break; }
            if (create == null) { if (warnings != null) warnings.Add("Unified 屏连接未建：Connections 没有 Create"); return 0; }
            var defaultDriver = DriverForPlc(project);
            var is1500 = defaultDriver.IndexOf("1500") >= 0;
            var nameOfDriver = is1500 ? "SIMATIC S7 1500" : "SIMATIC S7 1200";
            int ok = 0;
            foreach (var raw in File.ReadAllLines(file))
            {
                if (raw.Trim().Length == 0) continue;
                var p = raw.Split('|');
                if (p.Length < 6) continue;
                var name = p[0]; var locIp = p[1]; var partnerDev = p[4];
                if (partnerDev.Length == 0) partnerDev = FirstPlcName(project);
                var partnerNode = p.Length > 5 ? p[5] : "";
                var remIp = p.Length > 9 && p[9].Length > 0 ? p[9] : PartnerNodeIp(project, partnerDev, partnerNode);
                // 源连接的真实 Driver（第11列）：Basic 面板与 Comfort 面板支持的驱动标识不同，优先沿用源工程值
                var driver = NormalizeHmiDriver(p.Length > 10 ? p[10] : "", defaultDriver);
                object c = null;
                try { c = create.Invoke(conns, new object[] { name }); }
                catch (Exception ex)
                {
                    var ie = ex is System.Reflection.TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                    T("hmi conn unified 建失败 " + name + " " + Brief(ie));
                    if (warnings != null) warnings.Add("Unified 屏连接 " + name + " 建立失败：" + Brief(ie));
                    continue;
                }
                SetProp(c, "CommunicationDriver", nameOfDriver);
                SetProp(c, "Station", partnerDev);
                SetProp(c, "Partner", partnerDev);
                SetProp(c, "InitialAddress", remIp);
                // 驱动参数表：把地址类参数写进去（名字按实际表来，能对上就写）
                var dps = Prop(c, "DriverProperties");
                if (dps != null)
                {
                    foreach (var dp in Items(dps))
                    {
                        var pn = Str(dp, "PropertyName");
                        string v = null;
                        if (pn == "Address" || pn == "IpAddress") v = remIp;
                        else if (pn == "LocalAddress") v = locIp;
                        if (v != null) SetProp(dp, "Value", v);
                        T("hmi conn unified 参数 " + pn + " = " + Str(dp, "Value"));
                    }
                }
                ok++;
                T("hmi conn unified 建好 " + name + " " + locIp + " -> " + partnerDev + " " + remIp);
            }
            return ok;
        }

        // 有 setter 才写，写不上就忽略（跨版本属性名不一致时不至于整体崩）
        static void SetProp(object o, string name, string value)
        {
            if (o == null) return;
            try
            {
                var p = o.GetType().GetProperty(name);
                if (p == null || !p.CanWrite) return;
                p.SetValue(o, value, null);
            }
            catch { }
        }

        // 屏 IP 所在网段里给 PLC 取一个对端地址：x.y.z.1（本机就是 .1 时退到 .254）
        static string DerivePartnerIp(string locIp)
        {
            if (string.IsNullOrEmpty(locIp)) return "";
            var parts = locIp.Split('.');
            if (parts.Length != 4) return "";
            var last = parts[3];
            var want = last == "1" ? "254" : "1";
            return parts[0] + "." + parts[1] + "." + parts[2] + "." + want;
        }

        // 把真模板里的占位符换成实际值。模板由 TIA 自己导出的连接 XML 而来（见 templates\connection_template.xml）
        // 注意：地址为空时不能写 <Value></Value>（TIA 报 "The value '' for the attribute ... is not supported."），
        // 正确做法是把 <Value> 整个省掉 / 把整条 NameValuePair 省掉——源工程本来没配 IP 时就该保持"未指定"。
        static string FillConnTemplate(string body, string name, string driver, string locIp, string remIp, string ver)
        {
            body = body.Replace("<Name>{{NAME}}</Name>", "<Name>" + Esc(name) + "</Name>")
                       .Replace("<Driver>{{DRIVER}}</Driver>", "<Driver>" + Esc(driver) + "</Driver>")
                       .Replace("{{NAME}}", Esc(name))
                       .Replace("{{DRIVER}}", Esc(driver))
                       .Replace("{{VER}}", Esc(ver));
            if (string.IsNullOrEmpty(locIp))
                body = System.Text.RegularExpressions.Regex.Replace(body,
                    "(?s)(<Name>LocAddress</Name>)\\s*<Value>\\{\\{LOCIP\\}\\}</Value>", "$1");
            else
                body = body.Replace("{{LOCIP}}", Esc(locIp));
            body = System.Text.RegularExpressions.Regex.Replace(body,
                "(?s)\\s*<Hmi\\.Communication\\.NameValuePair [^>]*>\\s*<AttributeList>\\s*<Name>RemStAddress</Name>.*?</Hmi\\.Communication\\.NameValuePair>",
                m => string.IsNullOrEmpty(remIp) ? "" : m.Value.Replace("{{REMIP}}", Esc(remIp)));
            return body;
        }

        // 没有模板时的内置最小连接 ML（属性集与 TIA 导出的完全一致，只是省掉枚举对象）
        static string MinimalConnXml(string name, string driver, string locIp, string remIp, string ver)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Document>\r\n");
            sb.Append("  <Engineering version=\"V").Append(Esc(ver)).Append("\" />\r\n");
            sb.Append("  <Hmi.Communication.Connection ID=\"0\">\r\n    <AttributeList>\r\n");
            sb.Append("      <Driver>").Append(Esc(driver)).Append("</Driver>\r\n");
            sb.Append("      <InterfaceType>ETHERNET</InterfaceType>\r\n");
            sb.Append("      <Name>").Append(Esc(name)).Append("</Name>\r\n");
            sb.Append("      <PhysicId>S7_ETHERNET_IP4</PhysicId>\r\n");
            sb.Append("      <ProtocolId>S7_ETHERNET_IP4</ProtocolId>\r\n");
            sb.Append("    </AttributeList>\r\n    <ObjectList>\r\n");
            sb.Append("      <Hmi.Communication.NameValuePair ID=\"1\" CompositionName=\"PhysicValues\">\r\n");
            sb.Append("        <AttributeList>\r\n          <Name>LocAddress</Name>\r\n");
            if (!string.IsNullOrEmpty(locIp))
                sb.Append("          <Value>").Append(Esc(locIp)).Append("</Value>\r\n");
            sb.Append("        </AttributeList>\r\n");
            sb.Append("      </Hmi.Communication.NameValuePair>\r\n");
            sb.Append("      <Hmi.Communication.NameValuePair ID=\"2\" CompositionName=\"PhysicValues\">\r\n");
            sb.Append("        <AttributeList>\r\n          <Name>LocDeviceName</Name>\r\n");
            sb.Append("          <Value>S7ONLINE</Value>\r\n        </AttributeList>\r\n");
            sb.Append("      </Hmi.Communication.NameValuePair>\r\n");
            sb.Append("      <Hmi.Communication.NameValuePair ID=\"3\" CompositionName=\"ProtocolValues\">\r\n");
            sb.Append("        <AttributeList>\r\n          <Name>TimeSyncMode</Name>\r\n");
            sb.Append("          <Value>None</Value>\r\n        </AttributeList>\r\n");
            sb.Append("      </Hmi.Communication.NameValuePair>\r\n");
            if (!string.IsNullOrEmpty(remIp))
            {
                sb.Append("      <Hmi.Communication.NameValuePair ID=\"4\" CompositionName=\"ProtocolValues\">\r\n");
                sb.Append("        <AttributeList>\r\n          <Name>RemStAddress</Name>\r\n");
                sb.Append("          <Value>").Append(Esc(remIp)).Append("</Value>\r\n        </AttributeList>\r\n");
                sb.Append("      </Hmi.Communication.NameValuePair>\r\n");
            }
            sb.Append("    </ObjectList>\r\n  </Hmi.Communication.Connection>\r\n</Document>\r\n");
            return sb.ToString();
        }

        // 基础屏（Basic/Smart）与精智屏（Comfort）的驱动标识不同：
        // V20 的 Smart 目标只提供 SMART_S7_1200_OMS / SMART_S7_1500_OMS，
        // 精智屏才用 S7_1200_OMS / S7_1500_OMS。按设备订货号区分。
        static string DeviceOrderNo(object dev)
        {
            var order = "";
            try
            {
                // Device.TypeIdentifier 形如 "OrderNumber:6AV2 123-2JB03-0AX0/17.0.0.0"
                var ti = Str(dev, "TypeIdentifier");
                var m = System.Text.RegularExpressions.Regex.Match(ti, "(?:OrderNumber:)?\\s*([0-9A-Za-z]{3}[0-9A-Za-z\\s-]+?)(?:/|$)");
                if (ti.IndexOf("OrderNumber:", StringComparison.OrdinalIgnoreCase) >= 0 && m.Success) order = m.Groups[1].Value;
                if (order.Length == 0)
                {
                    WalkItems(dev, delegate (object it, string path)
                    {
                        if (order.Length > 0) return;
                        var v = Attr(it, "OrderNumber");
                        if (v.Length == 0) v = Attr(it, "ArticleNumber");
                        if (v.Length == 0) v = Str(it, "TypeIdentifier");
                        if (v.Length > 0) order = v;
                    }, "");
                }
                order = System.Text.RegularExpressions.Regex.Replace(order.ToUpperInvariant(), "\\s+", "");
                if (order.IndexOf("ORDER", StringComparison.Ordinal) == 0 && order.IndexOf(':') >= 0) order = order.Substring(order.IndexOf(':') + 1);
            }
            catch { }
            return order;
        }

        static bool IsBasicHmiDevice(object dev)
        {
            // 6AV2123 = Basic Panels（如 KTP900 Basic）；Basic Plus/Smart 也用 SMART_ 前缀
            return DeviceOrderNo(dev).StartsWith("6AV2123", StringComparison.Ordinal);
        }

        // 连接驱动标识跨大版本会改名：V21 源工程的 SMART_S7_1200_OMST 在 V20 的
        // Smart(基础屏)目标里只认 SMART_S7_1200_OMS；统一去掉版本尾巴 T。
        static string NormalizeHmiDriver(string raw, string fallback)
        {
            var d = (raw ?? "").Trim();
            if (d.Length == 0) d = fallback ?? "";
            if (d.EndsWith("_OMST", StringComparison.OrdinalIgnoreCase))
                d = d.Substring(0, d.Length - 1);
            return d;
        }

        // 驱动名：S7-1200 -> S7_1200_OMS，S7-1500 -> S7_1500_OMS
        static string DriverForPlc(Siemens.Engineering.Project project)
        {
            try
            {
                foreach (var d in Items(Prop(project, "Devices")))
                {
                    var sw = SoftwareOf(d);
                    if (Family(sw) != "plc") continue;
                    var t = "";
                    try { t = Str(d, "TypeIdentifier"); } catch { }
                    var order = "";
                    WalkItems(d, delegate (object it, string path)
                    {
                        if (order.Length > 0) return;
                        var v = Attr(it, "OrderNumber");
                        if (v.Length == 0) v = Attr(it, "ArticleNumber");
                        if (v.Length > 0) order = v;
                    }, "");
                    var all = (t + " " + order).ToUpperInvariant();
                    if (all.IndexOf("6ES7 5", StringComparison.Ordinal) >= 0
                        || all.IndexOf("S7-1500", StringComparison.Ordinal) >= 0
                        || all.IndexOf("1500", StringComparison.Ordinal) >= 0 && all.IndexOf("1200", StringComparison.Ordinal) < 0)
                        return "S7_1500_OMS";
                    return "S7_1200_OMS";
                }
            }
            catch { }
            return "S7_1200_OMS";
        }

        // 工程里所有屏连接的名字（连接名跨屏全局唯一）
        static HashSet<string> AllConnNames(Siemens.Engineering.Project project)
        {
            var set = new HashSet<string>();
            try
            {
                foreach (var d in Items(Prop(project, "Devices")))
                {
                    var cn = Prop(SoftwareOf(d), "Connections");
                    if (cn == null) continue;
                    foreach (var c in Items(cn)) set.Add(Str(c, "Name"));
                }
            }
            catch { }
            return set;
        }

        static object FindDeviceByName(Siemens.Engineering.Project project, string name)
        {
            foreach (var d in Items(Prop(project, "Devices")))
                if (Str(d, "Name") == name) return d;
            return null;
        }

        // 目标工程里第一台 PLC 的名字（连接清单里没写对端时用它）
        static string FirstPlcName(Siemens.Engineering.Project project)
        {
            foreach (var d in Items(Prop(project, "Devices")))
                if (Family(SoftwareOf(d)) == "plc") return Str(d, "Name");
            return "";
        }

        // PLC 侧网络节点的 IP：从目标工程里刚建好的设备上读，比从源工程猜靠谱
        static string PartnerNodeIp(Siemens.Engineering.Project project, string devName, string nodeName)
        {
            try
            {
                var d = FindDeviceByName(project, devName);
                if (d == null) return "";
                object iface;
                var nd = FindNode(d, nodeName, out iface);
                if (nd == null) nd = FindNode(d, "", out iface);
                if (nd == null) return "";
                var ip = Attr(nd, "IpAddress");
                return ip == "0.0.0.0" ? "" : ip;
            }
            catch { return ""; }
        }

        // 连接 XML 模板：优先用 TIA 自己导出的真模板，占位符 {{NAME}} {{DRIVER}} {{IP}} {{STATION}} …
        static string FindTemplate(string dir)
        {
            var cands = new List<string>();
            try
            {
                if (!string.IsNullOrEmpty(dir)) cands.Add(Path.Combine(dir, "connection_template.xml"));
                var exeDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                // 按目标版本分目录：templates\V20\connection_template.xml（连接 XML 的属性集随版本不同，
                // V20 导出来的模板不能拿去 V18 用，所以一个目标版本一份）
                var ver = VerTag();
                if (!string.IsNullOrEmpty(exeDir))
                {
                    if (ver.Length > 0)
                    {
                        cands.Add(Path.Combine(exeDir, "templates", "V" + ver, "connection_template.xml"));
                        cands.Add(Path.Combine(exeDir, "templates", ver, "connection_template.xml"));
                    }
                    cands.Add(Path.Combine(exeDir, "templates", "connection_template.xml"));
                    cands.Add(Path.Combine(exeDir, "connection_template.xml"));
                }
            }
            catch { }
            foreach (var c in cands) if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
            return null;
        }

        // 从 Openness 目录名取版本号：...\PublicAPI\V21.1\net48 -> "21.1";  ...\PublicAPI\V20 -> "20"
        static string VerTag()
        {
            try
            {
                var d = Program.ApiDir;
                if (string.IsNullOrEmpty(d)) return "";
                foreach (var seg in d.Split('\\'))
                {
                    if (seg.Length > 1 && (seg[0] == 'V' || seg[0] == 'v') && char.IsDigit(seg[1]))
                    {
                        var s = seg.Substring(1);
                        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d+(\.\d+)?$")) return s;
                    }
                }
            }
            catch { }
            return "";
        }

        static string Esc(string s)
        {            if (s == null) return "";
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        // 本工具只处理 S7-1200 / S7-1500 + Comfort / Unified 屏，驱动名只有这一个合法值：
        // 摘自 TIA 运行时字面量（Siemens.Simatic.Hmi.Common.DeltaOnlineLoadService.dll）。
        // 写成带连字符的 "SIMATIC S7-1200" 会被判 unsupported，别改。
        static string DriverFor(string partnerDev)
        {
            return "SIMATIC S7 1200/1500";
        }

        // 变量表必须在连接建好之后导入。
        // 注意：源工程的 Connections 计数经常是 0（连接是 NetPro 里的 S7 连接，不在屏对象上），
        // 但源工程自己编译是 0 错误、变量照样能用——所以这里**不能**因为计数 0 就跳过，
        // 必须照原型导入，让变量表自己按名字去找连接。实测把 <Connection> 摘掉再导会
        // NonRecoverable 崩工程，原样导入反而是安全的。
        internal static int ImportTagsSafely(object sw, string root, List<string> warnings)
        {
            var coll = Prop(Prop(sw, "TagFolder"), "TagTables");
            if (coll == null) return 0;
            var dir = Path.Combine(root, "tags");
            if (!Directory.Exists(dir)) return 0;
            int conn = Count(Prop(sw, "Connections"));
            if (conn == 0) T("hmi tags 连接计数=0（走 NetPro 连接），按原型导入");
            int n = ImpColl(coll, "tags", root, warnings);
            if (conn == 0 && n == 0 && warnings != null)
                warnings.Add("屏变量表没导进去：源工程屏上没有 HMI 连接对象，变量表按原型导入失败");
            return n;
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

        internal static int ImpScriptDir(object folder, string dir, List<string> warnings)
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
                    Program.Note("脚本导入失败 " + f + "：" + Brief(ex));
                }
            }
            return ok;
        }

        internal static int ImpColl(object coll, string cat, string root, List<string> warnings)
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
                    // 把整条异常链打出来：TIA 真正的原因（例如 "The controller tag X was not found."）
                    // 只在最内层，Brief 会把它截掉，屏幕变量表这类导入失败就查不出根因
                    var sbx = new StringBuilder();
                    for (var e = ex; e != null; e = e.InnerException) sbx.AppendLine("    [" + e.GetType().Name + "] " + e.Message);
                    var fullx = sbx.ToString();
                    if (fullx.Length > 2500) fullx = fullx.Substring(0, 2500);
                    T("hmi import fail " + f + Environment.NewLine + fullx);
                    Program.Note("屏导入失败 " + f + "：" + Brief(ex));
                    if (Program.IsDisposedError(ex) || ex.InnerException is ObjectDisposedException) { Program.Note("博途工程对象已失效（disposed）"); Program.PoISONED = true; }
                    if (Program.PoISONED) break;
                }
            }
            T("hmi " + cat + " 导入 " + ok + "/" + all.Length);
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






namespace TiaProjectBuilder
{
    // 反射取属性/方法的小工具：NetworkInterface / Node 在不同版本里命名空间不一样，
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




