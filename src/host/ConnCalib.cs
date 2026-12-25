using System;
using System.IO;
using System.Text;
using System.Threading;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.Hmi;
using Siemens.Engineering.Hmi.Communication;

// 连接模板采集器（一次性校准用）
// 用法：TIAConnCalib20.exe <工程文件路径> <输出模板路径>
// 打开带界面的博途 → 请在屏上手工新建一条到 PLC 的连接 → 本程序检测到连接后自动导出成模板。
internal static class ConnCalib
{
    static void Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length < 2)
        {
            Console.WriteLine("用法: TIAConnCalib20.exe <工程文件(.ap20)> <输出模板.xml>");
            return;
        }
        string proj = args[0], outXml = args[1];
        try
        {
            using (TiaPortal tia = new TiaPortal(TiaPortalMode.WithUserInterface))
            {
                Console.WriteLine("正在打开工程：" + proj);
                Project pr = tia.Projects.Open(new FileInfo(proj));
                Console.WriteLine("工程已打开，请在屏的“连接”里新建一条指向 PLC 的连接并保存。");
                for (int i = 0; i < 240; i++)   // 最多等 20 分钟
                {
                    foreach (Device dev in pr.Devices)
                    {
                        HmiTarget hmi = FindHmi(dev);
                        if (hmi == null || hmi.Connections.Count == 0) continue;
                        Connection c = hmi.Connections[0];
                        Console.WriteLine("检测到连接：" + dev.Name + " / " + c.Name + "，开始导出模板…");
                        string dir = Path.GetDirectoryName(Path.GetFullPath(outXml));
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        c.Export(new FileInfo(outXml), ExportOptions.None);
                        // 把导出的真实值换成占位符，变成可复用的模板
                        string xml = File.ReadAllText(outXml);
                        xml = System.Text.RegularExpressions.Regex.Replace(xml, "<Name>[^<]*</Name>", "<Name>{{NAME}}</Name>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        xml = System.Text.RegularExpressions.Regex.Replace(xml, "<Driver>[^<]*</Driver>", "<Driver>{{DRIVER}}</Driver>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        xml = System.Text.RegularExpressions.Regex.Replace(xml, "<Station(Name)?>[^<]*</Station(Name)?>", "<Station>{{STATION}}</Station>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        xml = System.Text.RegularExpressions.Regex.Replace(xml, @"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", "{{IP}}");
                        File.WriteAllText(outXml, xml, new UTF8Encoding(false));
                        Console.WriteLine("模板已导出：" + outXml + "（" + new FileInfo(outXml).Length + " 字节）");
                        return;
                    }
                    Thread.Sleep(3000);
                    if (i % 10 == 9) Console.WriteLine("仍在等待连接…已等 " + ((i + 1) * 3 / 60) + " 分钟");
                }
                Console.WriteLine("超时：没有检测到任何屏连接。");
            }
        }
        catch (Exception e)
        {
            for (Exception x = e; x != null; x = x.InnerException)
                Console.WriteLine("失败：" + x.GetType().Name + ": " + x.Message);
        }
    }

    static HmiTarget FindHmi(Device dev)
    {
        foreach (DeviceItem it in All(dev.DeviceItems))
        {
            SoftwareContainer sc = null;
            try { sc = it.GetService<SoftwareContainer>(); } catch { }
            if (sc == null) continue;
            var h = sc.Software as HmiTarget;
            if (h != null) return h;
        }
        return null;
    }

    static System.Collections.Generic.IEnumerable<DeviceItem> All(DeviceItemComposition c)
    {
        foreach (DeviceItem it in c) { yield return it; foreach (DeviceItem s in All(it.DeviceItems)) yield return s; }
    }
}
