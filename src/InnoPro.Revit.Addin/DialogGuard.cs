using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace InnoPro.Revit.Addin;

/// <summary>
/// Tự trả lời hộp thoại Revit theo bảng luật, để AI điều khiển Revit không bị treo vì một hộp thoại không ai bấm
/// (30/10/2026, dự án test N52: "File Opened By Another User" chặn Revit, lượt AI treo; chủ: "tất cả panel hiện lên là phải
/// xử lý được chứ không để nó treo mãi"). Gắn vào UIControlledApplication.DialogBoxShowing: chạy TRƯỚC khi hộp thoại hiện.
/// Luật khớp (regex trên "mã hộp thoại + xuống dòng + nội dung") → OverrideResult, hộp thoại không hiện. Không khớp → hiện như
/// thường. Mọi hộp thoại đều ghi log (mã, nội dung, cách xử lý) để thêm luật. Bảng luật đọc lại khi file đổi, không cần build:
/// P:\CLAUDE\Du-an\tools\revit-hop-thoai-addin.json (chung công ty) rồi %LOCALAPPDATA%\InnoPro\vn-revit-mcp\hop-thoai.json (riêng máy);
/// luật mặc định bên dưới dùng khi không đọc được file nào.
/// Dạng: {"luat":[{"ten":"…","khop":"regex","ket_qua":"Cancel|Ok|Yes|No|Close|Retry|CommandLink1..4","chi_khi_ai":false}]}
/// </summary>
internal static class DialogGuard
{
    // ChiKhiAi: chỉ áp khi lệnh InnoPro đang chạy (vd Dialog_Revit_DocWarnDialog không kèm nội dung, dùng chung cho cảnh báo/lỗi —
    // tự Cancel lúc người dùng thao tác tay sẽ âm thầm huỷ việc của họ; lúc AI chạy thì huỷ còn hơn treo).
    private sealed record Rule(string Ten, Regex Khop, int KetQua, bool ChiKhiAi = false);

    private static readonly string[] Files =
    [
        @"P:\CLAUDE\Du-an\tools\revit-hop-thoai-addin.json",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InnoPro", "vn-revit-mcp", "hop-thoai.json"),
    ];

    // Mặc định an toàn: không mở file đang bị phiên khác giữ (mở sẽ ghi đè thay đổi của người kia) → Cancel.
    private static readonly Rule[] Defaults =
    [
        new("file đang được phiên khác mở", new Regex("Opened By Another User|open for editing by another user", RegexOptions.IgnoreCase), (int)TaskDialogResult.Cancel),
    ];

    private static List<Rule> _rules = [.. Defaults];
    private static DateTime _stamp = DateTime.MinValue;

    public static void OnShowing(object? sender, DialogBoxShowingEventArgs e)
    {
        try
        {
            var message = e switch
            {
                TaskDialogShowingEventArgs t => t.Message,
                MessageBoxShowingEventArgs m => m.Message,
                _ => "",
            };
            var text = $"{e.DialogId}\n{message}";
            var rule = Rules().FirstOrDefault(r => r.Khop.IsMatch(text) && (!r.ChiKhiAi || CommandRunner.IsRunning));
            if (rule is not null && e.OverrideResult(rule.KetQua))
                Log.Info($"Hộp thoại tự xử lý [{rule.Ten}] → {(TaskDialogResult)rule.KetQua}: {Flat(text)}");
            else
                Log.Info($"Hộp thoại chưa có luật (để người dùng bấm): {Flat(text)}");
        }
        catch (Exception ex)
        {
            Log.Error("Bộ canh hộp thoại lỗi", ex);   // không bao giờ để lỗi ở đây làm hỏng hộp thoại của Revit
        }
    }

    private static string Flat(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private static List<Rule> Rules()
    {
        var file = Files.FirstOrDefault(File.Exists);
        if (file is null) return _rules;
        var stamp = File.GetLastWriteTimeUtc(file);
        if (stamp == _stamp) return _rules;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var list = new List<Rule>();
            foreach (var r in doc.RootElement.GetProperty("luat").EnumerateArray())
            {
                var ketQua = r.GetProperty("ket_qua").GetString() ?? "";
                if (!Enum.TryParse<TaskDialogResult>(ketQua, true, out var kq)) { Log.Info($"Luật hộp thoại bỏ qua (ket_qua lạ '{ketQua}')"); continue; }
                var chiKhiAi = r.TryGetProperty("chi_khi_ai", out var ai) && ai.ValueKind == JsonValueKind.True;
                list.Add(new Rule(r.GetProperty("ten").GetString() ?? "", new Regex(r.GetProperty("khop").GetString() ?? "$^", RegexOptions.IgnoreCase), (int)kq, chiKhiAi));
            }
            _rules = [.. list, .. Defaults.Where(d => list.All(l => l.Ten != d.Ten))];
            _stamp = stamp;
            Log.Info($"Nạp {_rules.Count} luật hộp thoại từ {file}");
        }
        catch (Exception ex)
        {
            Log.Error($"Không đọc được bảng luật hộp thoại {file}, dùng luật cũ", ex);
            _stamp = stamp;
        }
        return _rules;
    }
}
