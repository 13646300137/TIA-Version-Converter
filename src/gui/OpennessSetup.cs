// Openness 授权配置：把当前 Windows 用户加入『Siemens TIA Openness』组
//
// 博途的 Openness 在加载程序集时先查这个组，用户不在组里就直接抛
// "Owner 'XXX' of this process is not a member of the group..."，
// 连"Openness 访问"授权窗都不会弹。所以这一步必须由软件替用户做完。
using System;
using System.Diagnostics;
using System.Text;
using System.Windows.Forms;

namespace TiaConverter
{
    static class OpennessSetup
    {
        public const string Group = "Siemens TIA Openness";

        // 提权后由同一个 exe 带这个参数再跑一次，只做配置、不建界面
        public const string SetupArg = "/openness-setup";

        static string Run(string file, string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.Default;
                psi.StandardErrorEncoding = Encoding.Default;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } }
                    return o ?? "";
                }
            }
            catch { return ""; }
        }

        public static bool GroupExists()
        {
            string o = Run("net", "localgroup \"" + Group + "\"", 8000);
            return o.IndexOf(Group, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // 读本地组成员清单，看某个用户是否已经加进去（这一项查的是账户，不是当前令牌）
        public static bool IsMember(string who)
        {
            string o = Run("net", "localgroup \"" + Group + "\"", 8000);
            if (o.Length == 0) return false;
            int i = o.IndexOf("-----", StringComparison.Ordinal);
            string list = i >= 0 ? o.Substring(i) : o;
            string me = string.IsNullOrEmpty(who) ? Environment.UserName : who;
            foreach (string raw in list.Split('\n'))
            {
                string s = raw.Trim();
                if (s.Length == 0) continue;
                if (string.Equals(s, me, StringComparison.OrdinalIgnoreCase)) return true;
                if (s.EndsWith("\\" + me, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public static bool IsMember()
        {
            return IsMember(Environment.UserName);
        }

        // 当前进程令牌里有没有这个组。
        // 加进组但没注销重登时，账户在组里、令牌里却没有，博途照样拒绝，
        // 这时必须提示注销，不能当成"已经好了"。
        public static bool InToken()
        {
            try
            {
                string sid = GroupSid();
                if (sid == null) return false;
                foreach (System.Security.Principal.IdentityReference g
                    in System.Security.Principal.WindowsIdentity.GetCurrent().Groups)
                {
                    if (string.Equals(g.Value, sid, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        static string GroupSid()
        {
            try
            {
                System.Security.Principal.NTAccount acct =
                    new System.Security.Principal.NTAccount(Environment.MachineName, Group);
                return ((System.Security.Principal.SecurityIdentifier)
                    acct.Translate(typeof(System.Security.Principal.SecurityIdentifier))).Value;
            }
            catch { return null; }
        }

        // 提权执行配置：成功 0；组不存在 3；加组失败 4
        // who：要加进组的那个人。管理员替普通用户提权时（UAC 输入的是管理员账号），
        // 提权后的进程自己看不出原用户是谁，必须由界面把人名传进来。
        public static int RunElevatedBody(string who)
        {
            if (string.IsNullOrEmpty(who)) who = Environment.UserName;
            if (!GroupExists()) return 3;
            string o = Run("net", "localgroup \"" + Group + "\" \"" + who + "\" /add", 20000);
            if (IsMember(who)) return 0;
            Program.Log("加组失败：" + who + "：" + o);
            return 4;
        }

        // 从界面调用：拉起提权实例并等它做完
        public static int Configure()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath,
                    SetupArg + " \"" + Environment.UserName + "\"");
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                using (Process p = Process.Start(psi))
                {
                    if (!p.WaitForExit(120000)) { try { p.Kill(); } catch { } return 5; }
                    return p.ExitCode;
                }
            }
            catch { return 6; }   // 用户在 UAC 上点了取消
        }
    }
}
