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
    private static readonly HashSet<string> Created = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DateTime> LastRedirect = new(StringComparer.OrdinalIgnoreCase);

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
            // Mở CHÍNH file central qua đường khác đường ghi trong file (P: nối theo IP, \\IP\...): Revit không nhận ra là central,
            // khoá ô Create New Local và mở như một local lạ → làm thẳng trên file central (sự cố KCI NG 14/12/2026).
            // 0.9.4: CHỈ khi file mở nằm trên ổ mạng (local luôn ở ổ máy). File local vừa tạo (Revit hay add-in tạo) chưa mở lần nào
            // vẫn báo IsCentral → 0.9.3 bắt nhầm và tạo local lặp mỗi 10 giây (sự cố 15/12 08:50). Thêm chặn: không bao giờ chuyển
            // file do chính bộ này tạo, mỗi central tối đa một lần trong 5 phút.
            if (info.IsCentral && !info.IsLocal && !string.IsNullOrWhiteSpace(info.CentralPath) && !SamePath(path, info.CentralPath)
                && ToUnc(path).StartsWith(@"\\", StringComparison.Ordinal)
                && !Created.Contains(path)
                && !(LastRedirect.TryGetValue(info.CentralPath, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(5)))
            {
                if (!Reachable(info.CentralPath)) TryCredentials(info.CentralPath);
                if (Reachable(info.CentralPath) && SameFile(path, info.CentralPath))
                {
                    RedirectToLocal(sender, e, path, info.CentralPath);
                    return;
                }
            }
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

    // ---------- mở central qua đường khác → tự tạo local từ đúng đường central (chủ 15/12/2026: "dù khác path vẫn phải tạo được local") ----------

    /// <summary>Đường đã đổi ổ mạng về UNC, so không phân biệt hoa thường.</summary>
    internal static bool SamePath(string a, string b) =>
        string.Equals(ToUnc(a).TrimEnd('\\'), ToUnc(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    internal static string ToUnc(string path)
    {
        try
        {
            if (path.Length >= 2 && path[1] == ':')
            {
                var sb = new StringBuilder(512);
                int len = sb.Capacity;
                if (WNetGetConnection(path[..2], sb, ref len) == 0) return sb.ToString().TrimEnd('\\') + path[2..];
            }
        }
        catch { }
        return path;
    }

    /// <summary>Hai đường là cùng một file: cùng cỡ và cùng giờ sửa (không đọc nội dung, file central lớn).</summary>
    private static bool SameFile(string a, string b)
    {
        try
        {
            var t = Task.Run(() =>
            {
                var fa = new FileInfo(a); var fb = new FileInfo(b);
                return fa.Exists && fb.Exists && fa.Length == fb.Length && fa.LastWriteTimeUtc == fb.LastWriteTimeUtc;
            });
            return t.Wait(Wait) && t.Result;
        }
        catch { return false; }
    }

    private static void TryCredentials(string central)
    {
        var unc = Regex.Match(central, @"^\\\\([^\\]+)\\([^\\]+)\\");
        if (!unc.Success || Declined.Contains(unc.Groups[1].Value) || CommandRunner.IsRunning) return;
        var alt = Candidates(central).Skip(1).FirstOrDefault(Reachable);
        if (alt is null) return;
        if (!AskAndConnect(unc.Groups[1].Value, unc.Groups[2].Value, DefaultUser(alt), central)) Declined.Add(unc.Groups[1].Value);
    }

    /// <summary>File local chuẩn của Revit: Documents\&lt;tên central&gt;_&lt;user Revit&gt;.rvt.</summary>
    internal static string LocalPathFor(string central, string user)
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var safeUser = string.Concat((user ?? "").Split(Path.GetInvalidFileNameChars()));
        return Path.Combine(docs, $"{Path.GetFileNameWithoutExtension(central)}_{safeUser}.rvt");
    }

    /// <summary>Giữ local cũ như Revit làm: đổi tên kèm mốc thời gian (cả thư mục _backup), không xoá.</summary>
    private static void KeepOldLocal(string local)
    {
        if (!File.Exists(local)) return;
        var dir = Path.GetDirectoryName(local)!;
        var stamp = DateTime.Now.ToString("ddMMMyyyy_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var old = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(local)}_{stamp}.rvt");
        File.Move(local, old);
        var bk = Path.Combine(dir, Path.GetFileNameWithoutExtension(local) + "_backup");
        if (Directory.Exists(bk)) Directory.Move(bk, Path.Combine(dir, Path.GetFileNameWithoutExtension(old) + "_backup"));
        Log.Info($"Giữ local cũ: {old}");
    }

    private static void RedirectToLocal(object? sender, DocumentOpeningEventArgs e, string opened, string central)
    {
        var app = App.Instance;
        if (app is null || !e.Cancellable) { Log.Info($"Mở central qua đường khác ({opened}) nhưng không chuyển được sang local (Cancellable={e.Cancellable})."); return; }
        var user = (sender as Autodesk.Revit.ApplicationServices.Application)?.Username ?? Environment.UserName;
        var local = LocalPathFor(central, user);
        Log.Info($"Mở central qua đường khác: {opened} ≠ {central} → huỷ, tạo local {local} từ {central} rồi mở");
        Created.Add(local);
        LastRedirect[central] = DateTime.UtcNow;
        // Revit được mở kèm chính file này (nhấp đúp trong Explorer): huỷ mở có thể làm Revit thoát (thử 10/12) → tạo local ngay
        // trong sự kiện (đã chạy được ở 0.9.2), báo đường local, rồi huỷ.
        if (Environment.GetCommandLineArgs().Skip(1).Any(a => SamePath(a.Trim('"'), opened)))
        {
            try
            {
                KeepOldLocal(local);
                WorksharingUtils.CreateNewLocal(ModelPathUtils.ConvertUserVisiblePathToModelPath(central), ModelPathUtils.ConvertUserVisiblePathToModelPath(local));
                Log.Info($"(Revit mở kèm file) đã tạo local {local}");
                Autodesk.Revit.UI.TaskDialog.Show("InnoPro - mở file central",
                    $"File này là file central, mở qua đường khác với đường central:\n{opened}\n\nĐã tạo file local cho bạn:\n{local}\n\nMở file local này để làm việc.");
            }
            catch (Exception ex) { Log.Error($"Không tạo được local {local}", ex); }
            e.Cancel();
            return;
        }
        e.Cancel();
        app.Dispatcher.InvokeAsync(ui =>
        {
            try
            {
                KeepOldLocal(local);
                var centralModel = ModelPathUtils.ConvertUserVisiblePathToModelPath(central);
                var localModel = ModelPathUtils.ConvertUserVisiblePathToModelPath(local);
                WorksharingUtils.CreateNewLocal(centralModel, localModel);
                var options = new OpenOptions();
                options.SetOpenWorksetsConfiguration(new WorksetConfiguration(WorksetConfigurationOption.OpenAllWorksets));
                ui.OpenAndActivateDocument(localModel, options, false);
                Log.Info($"Đã tạo và mở local {local}");
                return local;
            }
            catch (Exception ex)
            {
                Log.Error($"Không tạo/mở được local {local} từ {central}", ex);
                Autodesk.Revit.UI.TaskDialog.Show("InnoPro - mở file central",
                    $"File bạn chọn là file central, mở qua đường khác với đường central ghi trong file:\n{opened}\n\n" +
                    $"Không tự tạo được local ({ex.Message}).\nHãy mở bằng đường:\n{central}\nvà tick Create New Local.");
                return "";
            }
        }, CancellationToken.None);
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
