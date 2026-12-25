// 授权窗自动确认
//
// 用户第一次在一台机器上转换时，博途会弹"Openness 访问 (0033:000666) —— 是否授予访问权限"，
// 三个按钮里只有"全部确定"是永久登记。不点就静默等 2 分钟然后报 Security error。
// 这里在转换期间每秒扫一次顶层窗口，发现这个窗口就替用户点"全部确定"。
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TiaConverter
{
    static class OpennessGuard
    {
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        delegate bool EnumProc(IntPtr h, IntPtr l);

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern uint GetDlgCtrlID(IntPtr h);

        const uint BM_CLICK = 0x00F5;
        const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        const uint MOUSEEVENTF_LEFTUP = 0x0004;

        static string Text(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(512);
            GetWindowTextW(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static bool LooksLikePrompt(IntPtr h)
        {
            string t = Text(h);
            if (t.Length == 0) return false;
            string s = t.ToLowerInvariant();
            if (!s.Contains("openness")) return false;
            if (s.Contains("tia 版本转换")) return false;     // 别误点自己的窗口
            return true;
        }

        // 找到窗口里能点的确认按钮；按钮文案随语言变，认常见的几种。
        // 认不出文案时退一步取最右边那个按钮——博途这类对话框的"全部确定"总在最右。
        static IntPtr FindConfirm(IntPtr dlg)
        {
            IntPtr hit = IntPtr.Zero;
            IntPtr rightMost = IntPtr.Zero;
            int rightX = int.MinValue;
            EnumChildWindows(dlg, delegate(IntPtr h, IntPtr l)
            {
                string cls = Class(h);
                string t = Text(h).Trim();
                if (t.Length == 0) return true;
                string s = t.ToLowerInvariant();
                if (s.Contains("全部确定") || s.Contains("yes to all") || s.Contains("alle bestätigen") || s.Contains("tout accepter"))
                {
                    hit = h;
                    return false;
                }
                bool isButton = cls.IndexOf("button", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isButton) return true;
                RECT r;
                if (!GetWindowRect(h, out r)) return true;
                if (r.Right > rightX) { rightX = r.Right; rightMost = h; }
                return true;
            }, IntPtr.Zero);
            return hit != IntPtr.Zero ? hit : rightMost;
        }

        static string Class(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(128);
            GetClassNameW(h, sb, sb.Capacity);
            return sb.ToString();
        }

        static void ClickCenter(IntPtr h)
        {
            RECT r;
            if (!GetWindowRect(h, out r)) return;
            ClickAt((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        }

        static void ClickAt(int x, int y)
        {
            SetCursorPos(x, y);
            System.Threading.Thread.Sleep(120);
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
            System.Threading.Thread.Sleep(60);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
            Program.Log("授权窗：点击 " + x + "," + y);
        }

        // 有窗口就点，返回是否点了
        static readonly System.Collections.Generic.Dictionary<IntPtr, int> tries =
            new System.Collections.Generic.Dictionary<IntPtr, int>();

        public static bool ClickIfShown()
        {
            IntPtr target = IntPtr.Zero;
            EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                if (!LooksLikePrompt(h)) return true;
                RECT r;
                if (!GetWindowRect(h, out r)) return true;
                if (r.Right - r.Left < 200 || r.Bottom - r.Top < 100) return true;
                target = h;
                return false;
            }, IntPtr.Zero);

            if (target == IntPtr.Zero) { tries.Clear(); return false; }
            if (tries.Count > 16) tries.Clear();

            int n;
            tries.TryGetValue(target, out n);
            tries[target] = ++n;

            IntPtr btn = FindConfirm(target);
            if (btn != IntPtr.Zero)
            {
                // 按钮消息 + 真实点击各来一次：消息对自绘按钮无效，坐标点击又可能被别的窗口挡住
                SendMessage(btn, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                SetForegroundWindow(target);
                System.Threading.Thread.Sleep(200);
                ClickCenter(btn);
                Program.Log("授权窗：已确认");
                return true;
            }

            // 连按钮都枚举不出来（纯自绘），按位置点；只试 3 次，避免误点到别的地方
            if (n > 3) return false;
            RECT rr;
            if (!GetWindowRect(target, out rr)) return false;
            int w = rr.Right - rr.Left;
            int hh = rr.Bottom - rr.Top;
            SetForegroundWindow(target);
            System.Threading.Thread.Sleep(200);
            ClickAt(rr.Left + (int)(w * 0.716), rr.Top + (int)(hh * 0.845));
            return true;
        }
    }
}
