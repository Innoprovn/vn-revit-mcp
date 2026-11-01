using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InnoPro.Bridge;

namespace InnoPro.Mcp.Server;

/// <summary>
/// "vn-revit-mcp pipeline ...": chạy pipeline từ dòng lệnh, KHÔNG cần AI (việc lặp lại chạy máy là đủ, tốn 0 token).
///   vn-revit-mcp.exe pipeline find [--query q] [--name n]
///   vn-revit-mcp.exe pipeline run  --name n [--args file.json | --args '{"ma":"ABC"}'] [--run-id id] [--from buoc] [--dry-run 1] [--mock file.json]
///   vn-revit-mcp.exe pipeline learn --json '{"name":..,"step":..,"when":..}'
/// --mock: giả lập Revit để thử pipeline khi chưa mở Revit. File: { "tên lệnh": kết quả | {"error":"..."} | [lần 1, lần 2, ...] }.
/// Mã thoát: 0 đạt, 2 chưa đạt nghiệm thu, 3 dừng giữa chừng.
/// </summary>
public static class PipelineCli
{
    public static bool IsPipelineCommand(string[] args) => args.Length > 0 && args[0] == "pipeline";

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i + 1 < args.Length; i += 2)
            if (args[i].StartsWith("--")) options[args[i][2..]] = args[i + 1];
        string? Get(string key) => options.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
        JsonObject? Obj(string? text) => text == null ? null
            : JsonNode.Parse(File.Exists(text) ? File.ReadAllText(text) : text) as JsonObject;

        try
        {
            switch (args.Length > 1 ? args[1] : "")
            {
                case "find":
                    Console.WriteLine(Pipelines.Find(Get("query"), Get("name")));
                    return 0;
                case "learn":
                    Console.WriteLine(Pipelines.Learn(Obj(Get("json")) ?? throw new ArgumentException("Thiếu --json.")));
                    return 0;
                case "run":
                    var invoke = Get("mock") is { } mock ? Mock(mock) : Live();
                    var report = await Pipelines.RunAsync(invoke, Get("name") ?? throw new ArgumentException("Thiếu --name."),
                        Obj(Get("args")), Get("run-id"), Get("from"), Get("dry-run") is "1" or "true", CancellationToken.None);
                    Console.WriteLine(report);
                    return report.Contains("KẾT QUẢ: ĐẠT") || report.Contains("Kế hoạch") ? 0 : report.Contains("CHƯA ĐẠT") ? 2 : 3;
                default:
                    Console.Error.WriteLine("Dùng: vn-revit-mcp pipeline find|run|learn ... (xem docs/pipeline.md)");
                    return 1;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or RevitBridgeException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static Pipelines.Invoker Live()
    {
        var bridge = new RevitBridgeClient();
        return (command, arguments, timeout, token) =>
            bridge.SendAsync(BridgeProtocol.MethodInvoke, new InvokeParams(command, arguments, timeout.TotalSeconds), timeout, token);
    }

    private static Pipelines.Invoker Mock(string file)
    {
        var map = JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new ArgumentException("File mock phải là object.");
        var calls = new Dictionary<string, int>();
        return (command, arguments, timeout, token) =>
        {
            Console.Error.WriteLine($"[mock] {command} {arguments?.GetRawText()}");
            var n = calls[command] = calls.GetValueOrDefault(command) + 1;
            var answer = map[command] is JsonArray seq ? seq[Math.Min(n, seq.Count) - 1] : map[command];
            if (answer == null) throw new RevitBridgeException($"Lệnh '{command}' không có trong mock.");
            if (answer is JsonObject o && o["error"] is { } err) throw new RevitBridgeException(err.ToString());
            return Task.FromResult(JsonDocument.Parse(answer.ToJsonString()).RootElement.Clone());
        };
    }
}
