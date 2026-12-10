using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace InnoPro.Revit.Addin;

/// <summary>
/// Mở chung file central bằng BẤT KỲ đường nào máy này vào được (chủ 10/12/2026, KCI: "máy nào mở được file đó trên File Explorer
/// thì vào chung được, không vướng lỗi phải chính xác 100% đường dẫn của Revit; tự động, không cần setup").
///
/// File local ghi cứng chuỗi đường central (vd \\BIMTECH_SV_RM\public\...\X.rvt). Máy không vào được đúng chuỗi đó (tên máy không
/// phân giải, mật khẩu chỉ lưu theo IP, ổ mạng map chữ khác...) thì Revit không mở được local, dù Explorer mở được chính file central
/// bằng đường khác (P:\..., \\IP\...). Bộ này gắn DocumentOpening: mở một file local mà central không vào được →
///   1. tìm đường tương đương vào được: tên máy ↔ IP (DNS), tên Tailscale, máy đã lưu mật khẩu (cmdkey), ổ mạng đã map cùng share;
///   2. huỷ lượt mở, rồi ở lượt rảnh kế tiếp: đổi tên local cũ kèm mốc thời gian (KHÔNG ghi đè, như "Append timestamp" của Revit),
///      tạo local mới từ đường vào được, mở local mới.
/// Không tìm được đường nào → để Revit mở như thường (Revit tự báo lỗi). Mọi bước ghi log.
/// Tắt: biến môi trường VN_REVIT_MCP_CENTRAL_GUARD=0.
/// </summary>
internal static class CentralGuard
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(8);
    private static (string Local, string Central)? _pending;
    private static string? _busy;

    public static bool Enabled => Environment.GetEnvironmentVariable("VN_REVIT_MCP_CENTRAL_GUARD") != "0";

    public static void OnOpening(object? sender, DocumentOpeningEventArgs e)
    {
        try
        {
            if (!Enabled || !e.Cancellable) return;
            var path = e.PathName;
            if (string.IsNullOrEmpty(path) || !path.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return;
            if (string.Equals(path, _busy, StringComparison.OrdinalIgnoreCase)) return; // chính local vừa tạo
            BasicFileInfo info;
            try { info = BasicFileInfo.Extract(path); } catch { return; }
            if (!info.IsWorkshared || info.IsCentral) return;
            var central = info.CentralPath;
            if (string.IsNullOrWhiteSpace(central) || central.StartsWith("RSN:", StringComparison.OrdinalIgnoreCase)
                || central.StartsWith("BIM 360", StringComparison.OrdinalIgnoreCase) || central.StartsWith("Autodesk Docs", StringComparison.OrdinalIgnoreCase)) return;
            if (Reachable(central)) return;
            var alt = FindAccessible(central);
            if (alt is null) { Log.Info($"Central không vào được, không tìm thấy đường tương đương: {central} (local {path})"); return; }
            Log.Info($"Central không vào được: {central} → dùng {alt}; tạo local mới cho {path}");
            _pending = (path, alt);
            e.Cancel();
        }
        catch (Exception ex) { Log.Error("Bộ mở central linh hoạt lỗi (để Revit mở như thường)", ex); }
    }

    /// <summary>Gọi mỗi lượt rảnh (ngoài sự kiện mở): tạo local mới và mở.</summary>
    public static void OnIdle(UIApplication app)
    {
        if (_pending is not { } job) return;
        _pending = null;
        try
        {
            var local = job.Local;
            var stamp = DateTime.Now.ToString("ddMMMyyyy_HHmmss", CultureInfo.InvariantCulture);
            var dir = Path.GetDirectoryName(local)!;
            var name = Path.GetFileNameWithoutExtension(local);
            var oldFile = Path.Combine(dir, $"{name}_{stamp}.rvt");
            File.Move(local, oldFile);
            var backup = Path.Combine(dir, name + "_backup");
            if (Directory.Exists(backup)) Directory.Move(backup, Path.Combine(dir, $"{name}_{stamp}_backup"));
            Log.Info($"Đã giữ local cũ: {oldFile}");
            WorksharingUtils.CreateNewLocal(ModelPathUtils.ConvertUserVisiblePathToModelPath(job.Central), ModelPathUtils.ConvertUserVisiblePathToModelPath(local));
            Log.Info($"Đã tạo local mới {local} từ {job.Central}");
            _busy = local;
            try { app.OpenAndActivateDocument(local); }
            finally { _busy = null; }
        }
        catch (Exception ex)
        {
            Log.Error($"Không tạo/mở được local mới cho {job.Local}", ex);
            try { TaskDialog.Show("InnoPro", $"Không tự mở được central qua đường {job.Central}.\n{ex.Message}\nLocal cũ vẫn được giữ (đổi tên kèm mốc thời gian)."); } catch { }
        }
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

    /// <summary>Các đường tương đương của cùng file central, thử lần lượt, trả về đường đầu tiên vào được.</summary>
    internal static string? FindAccessible(string central) =>
        Candidates(central).Skip(1).FirstOrDefault(Reachable);

    internal static IEnumerable<string> Candidates(string central)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> All()
        {
            yield return central;
            var maps = MappedDrives();
            var unc = Regex.Match(central, @"^\\\\([^\\]+)\\([^\\]+)\\(.*)$");
            if (unc.Success)
            {
                string host = unc.Groups[1].Value, share = unc.Groups[2].Value, tail = unc.Groups[3].Value;
                // ổ mạng đã map cùng share (đúng cách Explorer của người dùng đang vào)
                foreach (var (letter, remote) in maps)
                {
                    var m = Regex.Match(remote, @"^\\\\([^\\]+)\\([^\\]+)\\?(.*)$");
                    if (!m.Success || !m.Groups[2].Value.Equals(share, StringComparison.OrdinalIgnoreCase)) continue;
                    var root = m.Groups[3].Value.TrimEnd('\\');
                    if (root.Length == 0) yield return $@"{letter}\{tail}";
                    else if (tail.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) yield return $@"{letter}\{tail[(root.Length + 1)..]}";
                    yield return $@"\\{m.Groups[1].Value}\{share}\{tail}";
                }
                foreach (var h in Hosts(host)) yield return $@"\\{h}\{share}\{tail}";
            }
            else
            {
                var d = Regex.Match(central, @"^([A-Za-z]:)\\(.*)$");
                if (d.Success)
                    foreach (var (letter, remote) in maps)
                        if (letter.Equals(d.Groups[1].Value, StringComparison.OrdinalIgnoreCase)) yield return $@"{remote.TrimEnd('\\')}\{d.Groups[2].Value}";
            }
        }
        foreach (var p in All()) if (seen.Add(p)) yield return p;
    }

    private static IEnumerable<string> Hosts(string host)
    {
        var list = new List<string> { host };
        try { list.AddRange(Dns.GetHostAddresses(host).Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Select(a => a.ToString())); } catch { }
        list.Add(host.ToLowerInvariant().Replace('_', '-'));          // tên Tailscale / DNS chuẩn
        list.AddRange(SavedCredentialHosts());                          // máy đã lưu mật khẩu (vd IP LAN, IP Tailscale)
        return list.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> SavedCredentialHosts()
    {
        var hosts = new List<string>();
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmdkey.exe", "/list") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.Default };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            foreach (Match m in Regex.Matches(text, @"Domain:target=([\w\.\-]+)")) hosts.Add(m.Groups[1].Value);
        }
        catch { }
        return hosts;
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

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);
}
