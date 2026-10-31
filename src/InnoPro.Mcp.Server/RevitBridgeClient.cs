using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using InnoPro.Bridge;

namespace InnoPro.Mcp.Server;

public sealed class RevitBridgeException(string message) : Exception(message);

/// <summary>
/// Kết nối tới add-in trong Revit qua named pipe. Mỗi yêu cầu mở một kết nối riêng
/// nên không cần giữ trạng thái khi Revit tắt/mở lại.
/// </summary>
public sealed class RevitBridgeClient
{
    /// <summary>Chọn phiên Revit cụ thể theo PID khi mở nhiều Revit cùng lúc.</summary>
    private static readonly string? PinnedPid = Environment.GetEnvironmentVariable("VN_REVIT_MCP_PID");

    public static IReadOnlyList<int> FindRevitProcesses() => Directory.GetFiles(@"\\.\pipe\")
        .Select(Path.GetFileName)
        .Where(n => n != null && n.StartsWith(BridgeProtocol.PipePrefix, StringComparison.Ordinal))
        .Select(n => int.TryParse(n![BridgeProtocol.PipePrefix.Length..], out var pid) ? pid : 0)
        .Where(pid => pid > 0)
        .Distinct()
        .ToList();

    /// <summary>
    /// Phiên Revit đang làm việc. Nhiều phiên: lần đầu tự chọn Revit người dùng thao tác gần nhất (cửa sổ trên cùng),
    /// rồi giữ nguyên để id phần tử không lẫn giữa các mô hình; AI đổi bằng revit_status pid=...
    /// </summary>
    public static int? Selected { get; set; }

    public async Task<JsonElement> SendAsync(string method, object? parameters, TimeSpan timeout, CancellationToken token, int? pid = null)
    {
        var pipeName = pid is int target ? BridgeProtocol.PipeName(target) : ResolvePipe();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);

        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(3000, cts.Token);
        }
        catch (TimeoutException)
        {
            throw new RevitBridgeException("Không kết nối được tới Revit. Kiểm tra nút MCP trên tab InnoPro đang bật.");
        }

        using var reader = new StreamReader(pipe, BridgeProtocol.Encoding, false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, BridgeProtocol.Encoding, 4096, leaveOpen: true) { AutoFlush = true };

        var request = new BridgeRequest(Guid.NewGuid().ToString("N"), method,
            parameters == null ? null : JsonSerializer.SerializeToElement(parameters, BridgeProtocol.Json));
        await writer.WriteLineAsync(JsonSerializer.Serialize(request, BridgeProtocol.Json));

        string? line;
        try
        {
            line = await reader.ReadLineAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Phân biệt "đang bận" (chờ rồi thử lại được) với "hộp thoại đang mở" (thử lại chỉ sinh thêm hộp thoại, phải có người đóng).
            // Pipeline dựa vào chữ này để chọn on_fail (docs/pipeline.md).
            var dialogs = int.TryParse(pipeName[BridgeProtocol.PipePrefix.Length..], out var revitPid) ? OpenDialogs(revitPid) : [];
            throw new RevitBridgeException(dialogs.Count > 0
                ? $"Revit đang mở hộp thoại: {string.Join(" | ", dialogs.Select(t => $"'{t}'"))}. Cần người đóng hộp thoại; không thử lại lệnh ghi."
                : "Revit đang bận, không phản hồi kịp (không thấy hộp thoại nào). Có thể chờ rồi thử lại.");
        }

        var response = line == null ? null : JsonSerializer.Deserialize<BridgeResponse>(line, BridgeProtocol.Json);
        if (response == null) throw new RevitBridgeException("Revit đóng kết nối mà không trả lời.");
        if (!response.Ok) throw new RevitBridgeException(response.Error ?? "Lỗi không rõ.");
        return response.Result ?? default;
    }

    private static string ResolvePipe()
    {
        if (int.TryParse(PinnedPid, out var pinned)) return BridgeProtocol.PipeName(pinned);

        var running = FindRevitProcesses();
        if (running.Count == 0)
            throw new RevitBridgeException(
                "Chưa thấy Revit nào đang chạy vn-revit-mcp. Hãy mở Revit (2025 trở lên) và bật nút MCP trên tab InnoPro.");
        if (Selected is not int chosen || !running.Contains(chosen))
            Selected = chosen = running.Count == 1 ? running[0] : TopMost(running) ?? running.Max();
        return BridgeProtocol.PipeName(chosen);
    }

    /// <summary>Phiên Revit có cửa sổ nằm trên cùng (EnumWindows đi từ trên xuống theo thứ tự Z).</summary>
    private static int? TopMost(IReadOnlyList<int> pids)
    {
        int? found = null;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (!pids.Contains((int)pid)) return true;
            found = (int)pid;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Tiêu đề các hộp thoại (lớp #32770, hoặc cửa sổ có chủ nằm trên) đang hiện của một phiên Revit.</summary>
    private static List<string> OpenDialogs(int pid)
    {
        var titles = new List<string>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var owner);
            if (owner != pid) return true;
            var cls = new System.Text.StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            // Hộp thoại chuẩn (#32770: TaskDialog, cảnh báo Revit) hoặc cửa sổ modal (chủ bị khoá). Bảng nổi (Properties...) không tính.
            var ownerWindow = GetWindow(h, GwOwner);
            if (cls.ToString() != "#32770" && (ownerWindow == IntPtr.Zero || IsWindowEnabled(ownerWindow))) return true;
            var title = new System.Text.StringBuilder(256);
            GetWindowText(h, title, title.Capacity);
            titles.Add(title.Length > 0 ? title.ToString() : "(không tiêu đề)");
            return true;
        }, IntPtr.Zero);
        return titles.Distinct().ToList();
    }

    private const uint GwOwner = 4;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
}
