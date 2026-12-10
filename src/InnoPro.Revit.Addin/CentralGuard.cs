using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;

namespace InnoPro.Revit.Addin;

/// <summary>
/// Mở chung file central khi máy chưa có quyền vào ĐÚNG đường central ghi trong file (chủ 10/12/2026, KCI: "máy nào mở được file
/// trên File Explorer thì vào chung được"; chọn hướng 1: "tự động popup lên để người dùng setup nhanh nhất").
///
/// Revit luôn dùng đường central do chính file central ghi bên trong (vd \\BIMTECH_SV_RM\public\...\X.rvt); tạo local qua đường khác
/// (P:\, \\IP\) KHÔNG giúp sync (đã thử 10/12). Lỗi hay gặp: tên máy chủ phân giải đúng nhưng Windows chỉ lưu mật khẩu theo IP →
/// vào bằng tên bị từ chối. Bộ này gắn DocumentOpening: mở file local mà đường central không vào được, NHƯNG máy vẫn vào được chính
/// máy chủ đó bằng đường khác (IP, ổ mạng đã map, Tailscale) → tự bật hộp đăng nhập Windows (điền sẵn user đang dùng cho IP), người
/// dùng gõ mật khẩu một lần → kết nối thử, lưu vĩnh viễn cho tên máy chủ → Revit mở tiếp như thường và sync được. Mỗi máy chỉ hỏi
/// một lần. Không tìm được đường nào (máy chủ tắt/mất mạng) hoặc người dùng huỷ → để Revit xử lý như cũ.
/// Tắt: biến môi trường VN_REVIT_MCP_CENTRAL_GUARD=0.
/// </summary>
internal static class CentralGuard
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);
    private static readonly HashSet<string> Declined = new(StringComparer.OrdinalIgnoreCase);

    public static bool Enabled => Environment.GetEnvironmentVariable("VN_REVIT_MCP_CENTRAL_GUARD") != "0";

    public static void OnOpening(object? sender, DocumentOpeningEventArgs e)
    {
        try
        {
            if (!Enabled) return;
            var path = e.PathName;
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return;
            BasicFileInfo info;
            try { info = BasicFileInfo.Extract(path); } catch { return; }
            if (!info.IsWorkshared) return;
            var central = info.IsCentral ? path : info.CentralPath;
            if (string.IsNullOrWhiteSpace(central) || Reachable(central)) return;
            var unc = Regex.Match(central, @"^\\\\([^\\]+)\\([^\\]+)\\");
            if (!unc.Success) return;   // RSN/BIM 360/ổ đĩa: không xử lý
            string host = unc.Groups[1].Value, share = unc.Groups[2].Value;
            if (Declined.Contains(host)) return;
            var alt = Candidates(central).Skip(1).FirstOrDefault(Reachable);
            if (alt is null) { Log.Info($"Central không vào được, máy chủ cũng không vào được bằng đường khác: {central}"); return; }
            if (CommandRunner.IsRunning) { Log.Info($"Central {central} cần mật khẩu theo tên máy chủ (đang chạy lệnh AI, không hỏi)."); return; }
            Log.Info($"Central {central} không vào được bằng tên, máy vào được qua {alt} → hỏi mật khẩu cho \\\\{host}");
            if (AskAndConnect(host, share, DefaultUser(alt), central)) Log.Info($"Đã lưu đăng nhập cho \\\\{host}; mở tiếp {path}");
            else { Declined.Add(host); Log.Info($"Người dùng huỷ / không đăng nhập được \\\\{host}"); }
        }
        catch (Exception ex) { Log.Error("Bộ mở central lỗi (để Revit xử lý như thường)", ex); }
    }

    // ---------- hỏi mật khẩu, kết nối, lưu ----------

    private static bool AskAndConnect(string host, string share, string user, string central)
    {
        var ui = new CREDUI_INFO
        {
            cbSize = Marshal.SizeOf<CREDUI_INFO>(),
            hwndParent = Process.GetCurrentProcess().MainWindowHandle,
            pszCaptionText = "InnoPro - mở file central",
            pszMessageText = $"Máy này mở được file central nhưng chưa có quyền vào máy chủ theo tên \\\\{host} (đường Revit dùng để đồng bộ).\n" +
                             "Nhập mật khẩu như khi vào ổ mạng chung. Chỉ cần nhập một lần, lần sau Revit tự vào.",
        };
        int error = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var u = new StringBuilder(user, 514);
            var p = new StringBuilder(256);
            bool save = true;
            const int flags = CREDUI_FLAGS_EXPECT_CONFIRMATION | CREDUI_FLAGS_PERSIST | CREDUI_FLAGS_EXCLUDE_CERTIFICATES;
            int r = CredUIPromptForCredentials(ref ui, host, IntPtr.Zero, error, u, u.Capacity, p, p.Capacity, ref save,
                flags | (error != 0 ? CREDUI_FLAGS_INCORRECT_PASSWORD : 0));
            if (r != 0) return false;   // huỷ (1223) hoặc lỗi
            var nr = new NETRESOURCE { dwType = 1, lpRemoteName = $@"\\{host}\{share}" };
            int c = WNetAddConnection2(ref nr, p.ToString(), u.ToString(), 0);
            p.Clear();
            if (c == 0 || c == 1219 /* đã có phiên khác */)
            {
                CredUIConfirmCredentials(host, true);   // lưu vĩnh viễn (Credential Manager, theo tên máy chủ)
                if (Reachable(central)) return true;
            }
            CredUIConfirmCredentials(host, false);
            Log.Info($"Đăng nhập \\\\{host} lỗi {c}");
            error = c == 0 ? 5 : c;
            user = u.ToString();
        }
        return false;
    }

    /// <summary>User đang lưu cho đường vào được (vd mục Domain:target=192.168.1.9 → dqphuoc); không có thì để trống.</summary>
    private static string DefaultUser(string alt)
    {
        try
        {
            var host = Regex.Match(alt, @"^\\\\([^\\]+)\\").Groups[1].Value;
            if (host.Length == 0)
            {
                var letter = alt[..2];
                var remote = MappedDrives().FirstOrDefault(d => d.Letter.Equals(letter, StringComparison.OrdinalIgnoreCase)).Remote;
                host = remote is null ? "" : Regex.Match(remote, @"^\\\\([^\\]+)\\").Groups[1].Value;
            }
            var m = Regex.Match(CmdkeyList(), @"Domain:target=" + Regex.Escape(host) + @"\s[\s\S]{0,200}?User:\s*(\S+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : "";
        }
        catch { return ""; }
    }

    // ---------- dò đường ----------

    internal static bool Reachable(string path)
    {
        try
        {
            var t = Task.Run(() => File.Exists(path));
            return t.Wait(Wait) && t.Result;
        }
        catch { return false; }
    }

    /// <summary>Các đường tương đương của cùng file central (đường gốc đứng đầu).</summary>
    internal static IEnumerable<string> Candidates(string central)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> All()
        {
            yield return central;
            var unc = Regex.Match(central, @"^\\\\([^\\]+)\\([^\\]+)\\(.*)$");
            if (!unc.Success) yield break;
            string host = unc.Groups[1].Value, share = unc.Groups[2].Value, tail = unc.Groups[3].Value;
            foreach (var (letter, remote) in MappedDrives())
            {
                var m = Regex.Match(remote, @"^\\\\([^\\]+)\\([^\\]+)\\?(.*)$");
                if (!m.Success || !m.Groups[2].Value.Equals(share, StringComparison.OrdinalIgnoreCase)) continue;
                var root = m.Groups[3].Value.TrimEnd('\\');
                if (root.Length == 0) yield return $@"{letter}\{tail}";
                else if (tail.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) yield return $@"{letter}\{tail[(root.Length + 1)..]}";
                yield return $@"\\{m.Groups[1].Value}\{share}\{tail}";
            }
            var hosts = new List<string>();
            try { hosts.AddRange(Dns.GetHostAddresses(host).Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(a => a.ToString())); } catch { }
            hosts.Add(host.ToLowerInvariant().Replace('_', '-'));
            foreach (Match m in Regex.Matches(CmdkeyList(), @"Domain:target=([\w\.\-]+)")) hosts.Add(m.Groups[1].Value);
            foreach (var h in hosts) yield return $@"\\{h}\{share}\{tail}";
        }
        foreach (var p in All()) if (seen.Add(p)) yield return p;
    }

    private static string? _cmdkey;
    private static string CmdkeyList()
    {
        if (_cmdkey != null) return _cmdkey;
        try
        {
            var psi = new ProcessStartInfo("cmdkey.exe", "/list") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return _cmdkey = text;
        }
        catch { return ""; }
    }

    private static List<(string Letter, string Remote)> MappedDrives()
    {
        var list = new List<(string, string)>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Network) continue;
            var letter = d.Name.TrimEnd('\\');
            var sb = new StringBuilder(512);
            int len = sb.Capacity;
            if (WNetGetConnection(letter, sb, ref len) == 0) list.Add((letter, sb.ToString()));
        }
        return list;
    }

    // ---------- Win32 ----------

    private const int CREDUI_FLAGS_INCORRECT_PASSWORD = 0x1;
    private const int CREDUI_FLAGS_EXCLUDE_CERTIFICATES = 0x8;
    private const int CREDUI_FLAGS_PERSIST = 0x1000;
    private const int CREDUI_FLAGS_EXPECT_CONFIRMATION = 0x20000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string pszMessageText;
        public string pszCaptionText;
        public IntPtr hbmBanner;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope, dwType, dwDisplayType, dwUsage;
        public string? lpLocalName, lpRemoteName, lpComment, lpProvider;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode, EntryPoint = "CredUIPromptForCredentialsW")]
    private static extern int CredUIPromptForCredentials(ref CREDUI_INFO info, string targetName, IntPtr reserved, int authError,
        StringBuilder userName, int maxUserName, StringBuilder password, int maxPassword, [MarshalAs(UnmanagedType.Bool)] ref bool save, int flags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, EntryPoint = "CredUIConfirmCredentialsW")]
    private static extern int CredUIConfirmCredentials(string targetName, [MarshalAs(UnmanagedType.Bool)] bool confirm);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetAddConnection2W")]
    private static extern int WNetAddConnection2(ref NETRESOURCE netResource, string password, string userName, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetGetConnectionW")]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);
}
