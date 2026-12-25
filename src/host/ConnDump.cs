// ConnDump: 从工程里把所有 HMI 硬件连接导出成 XML（只读，不改工程）
// 用法: ConnDump.exe <工程文件> <输出目录>
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Siemens.Engineering;

class ConnDump
{
    static void L(string s) { Console.WriteLine(s); }

    static object Prop(object o, string name)
    {
        if (o == null) return null;
        try { var p = o.GetType().GetProperty(name); return p == null ? null : p.GetValue(o, null); } catch { return null; }
    }
    static object Service(object o, string typeName)
    {
        if (o == null) return null;
        try
        {
            var t = Type.GetType(typeName + ", Siemens.Engineering");
            if (t == null) return null;
            var mi = o.GetType().GetMethod("GetService", new Type[] { typeof(Type) });
            if (mi == null) return null;
            return mi.Invoke(o, new object[] { t });
        }
        catch { return null; }
    }
    static IEnumerable Items(object coll)
    {
        if (coll == null) yield break;
        var e = coll as IEnumerable;
        if (e == null) yield break;
        foreach (var x in e) yield return x;
    }
    static string Str(object o, string name)
    {
        var v = Prop(o, name);
        return v == null ? "" : v.ToString();
    }

    static int count = 0;
    static string outDir;

    static void Walk(object item, string path)
    {
        try
        {
            var cm = Service(item, "Siemens.Engineering.HW.Features.CommunicationManagement");
            var conns = Prop(cm, "Connections");
            if (conns != null)
            {
                int n = 0;
                foreach (var c in Items(conns))
                {
                    n++;
                    var name = Str(c, "LocalConnectionName");
                    if (name.Length == 0) name = Str(c, "Name");
                    L("找到连接 " + path + " -> " + name + " type=" + c.GetType().FullName);
                    string target = Path.Combine(outDir, "conn_" + (++count) + "_" + name + ".xml");
                    try
                    {
                        var m = c.GetType().GetMethod("Export", new Type[] { typeof(FileInfo), typeof(ExportOptions) });
                        if (m == null)
                        {
                            L("  没有 Export(FileInfo,ExportOptions) 方法");
                        }
                        else
                        {
                            m.Invoke(c, new object[] { new FileInfo(target), ExportOptions.None });
                            L("  已导出 -> " + target + " (" + new FileInfo(target).Length + " B)");
                        }
                    }
                    catch (Exception ex)
                    {
                        L("  导出失败: " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
                    }
                }
                if (n > 0) L("  该节点连接数=" + n);
            }
        }
        catch (Exception ex) { L("  节点异常 " + path + ": " + ex.Message); }

        var kids = Prop(item, "Items");
        foreach (var k in Items(kids)) Walk(k, path + "/" + Str(k, "Name"));
    }

    static int Main(string[] a)
    {
        if (a.Length < 2) { L("用法: ConnDump.exe <工程> <输出目录>"); return 2; }
        outDir = a[1];
        Directory.CreateDirectory(outDir);
        TiaPortal portal = null;
        try
        {
            portal = new TiaPortal(TiaPortalMode.WithoutUserInterface);
            L("TIA 版本: " + portal.GetType().Assembly.GetName().Version);
            var proj = portal.Projects.Open(new FileInfo(a[0]));
            L("工程已打开: " + proj.Name + " path=" + proj.Path);
            foreach (var dev in Items(proj.Devices))
            {
                L("设备: " + Str(dev, "Name"));
                foreach (var root in Items(Prop(dev, "DeviceItems")))
                    Walk(root, Str(dev, "Name") + "/" + Str(root, "Name"));
            }
            L("共导出 " + count + " 条连接");
            try { proj.Close(); } catch { }
            return count > 0 ? 0 : 4;
        }
        catch (Exception ex)
        {
            L("失败: " + ex.Message);
            return 3;
        }
        finally
        {
            try { if (portal != null) portal.Dispose(); } catch { }
        }
    }
}
