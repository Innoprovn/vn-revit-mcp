using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace InnoPro.Mcp.Server;

/// <summary>
/// Pipeline: chuỗi lệnh CHẠY ĐƯỢC (không phải văn bản để AI đọc rồi tự làm từng bước).
/// Máy chạy tất định từng bước, kiểm ngay sau mỗi bước, gặp lỗi thì thử các phương án đã ghi (on_fail);
/// chỉ khi hết phương án mới dừng và trả gói ngữ cảnh gọn cho AI. AI sửa được thì ghi lại bằng pipeline_learn,
/// lần sau máy tự đi nhánh đó. Kết thúc bằng tiêu chí nghiệm thu (accept): chưa đạt thì không báo xong.
/// Thứ tự ưu tiên: kết quả > ổn định > ứng biến > tiết kiệm. Đặc tả: docs/pipeline.md.
///
/// Pipeline đi kèm ở thư mục pipelines cạnh exe; pipeline riêng (công ty, người dùng) ở
/// %LOCALAPPDATA%\InnoPro\vn-revit-mcp\Pipelines (ghi đè cùng tên). Lượt chạy lưu ở ...\PipelineRuns để chạy tiếp.
/// </summary>
public static partial class Pipelines
{
    public const string FindTool = "find_pipeline";
    public const string RunTool = "run_pipeline";
    public const string LearnTool = "pipeline_learn";

    /// <summary>Gọi một lệnh Revit: (tên lệnh, tham số, thời hạn) → kết quả; lỗi ném exception có thông điệp.</summary>
    public delegate Task<JsonElement> Invoker(string command, JsonElement? arguments, TimeSpan timeout, CancellationToken token);

    public const string FindDescription =
        "Tìm pipeline (chuỗi lệnh đã kiểm chứng, chạy tự động, có kiểm và phương án khi lỗi) cho một nhiệm vụ. " +
        "Gọi ĐẦU TIÊN khi nhận việc nhiều bước, trước find_commands: query để tìm, name để xem các bước và tham số.";

    public const string RunDescription =
        "Chạy một pipeline: máy tự gọi từng lệnh, kiểm sau mỗi bước, tự thử phương án dự phòng, cuối cùng kiểm nghiệm thu. " +
        "Trả bảng tóm tắt từng bước; nếu dừng thì trả gói lỗi (bước, lệnh, lỗi, cách tiếp tục). " +
        "run_id + from để chạy tiếp từ bước hỏng; dry_run để xem kế hoạch mà không chạy.";

    public const string LearnDescription =
        "Ghi cách xử lý lỗi vào pipeline (thêm một nhánh on_fail cho một bước) sau khi đã sửa được, để lần sau máy tự xử lý không cần AI.";

    public static readonly JsonElement FindSchema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "query":{"type":"string","description":"Nhiệm vụ, tiếng Việt hoặc Anh."},
          "name":{"type":"string","description":"Tên pipeline để xem đầy đủ."}}}
        """).RootElement;

    public static readonly JsonElement RunSchema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "name":{"type":"string","description":"Tên pipeline."},
          "arguments":{"type":"object","description":"Tham số của pipeline (xem find_pipeline name=...)."},
          "run_id":{"type":"string","description":"Chạy tiếp lượt cũ (bỏ qua bước đã đạt)."},
          "from":{"type":"string","description":"Id bước bắt đầu (chạy lại từ bước này trở đi)."},
          "dry_run":{"type":"boolean","description":"Chỉ in kế hoạch đã điền tham số, không gọi Revit."}},
         "required":["name"]}
        """).RootElement;

    public static readonly JsonElement LearnSchema = JsonDocument.Parse("""
        {"type":"object","properties":{
          "name":{"type":"string","description":"Tên pipeline."},
          "step":{"type":"string","description":"Id bước."},
          "when":{"type":"string","description":"Regex nhận diện lỗi (so với thông điệp lỗi hoặc kiểm không đạt)."},
          "args":{"type":"object","description":"Tham số thay thế/bổ sung khi chạy lại bước."},
          "command":{"type":"string","description":"Lệnh thay thế."},
          "wait_s":{"type":"number","description":"Chờ trước khi thử lại (giây)."},
          "retry":{"type":"integer","description":"Số lần được dùng nhánh này trong một bước (mặc định 1)."},
          "action":{"type":"string","enum":["retry","skip","stop"],"description":"skip: bỏ qua bước; stop: dừng hỏi người."},
          "note":{"type":"string","description":"Vì sao, ai sửa, ngày."}},
         "required":["name","step","when"]}
        """).RootElement;

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string UserFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InnoPro", "vn-revit-mcp", "Pipelines");

    private static string RunsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InnoPro", "vn-revit-mcp", "PipelineRuns");

    /// <summary>Thư mục thêm (vd kiểm thử): VN_REVIT_MCP_PIPELINES, nhiều thư mục cách nhau ';'.</summary>
    private static IEnumerable<string> Folders =>
        new[] { Path.Combine(AppContext.BaseDirectory, "pipelines"), UserFolder }
            .Concat((Environment.GetEnvironmentVariable("VN_REVIT_MCP_PIPELINES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));

    public sealed record Entry(string Name, string File, JsonObject Doc)
    {
        public string Title => Doc["title"]?.GetValue<string>() ?? Name;
        public string Description => Doc["description"]?.GetValue<string>() ?? "";
        public string Keywords => Doc["keywords"]?.GetValue<string>() ?? "";
        public JsonArray Steps => Doc["steps"] as JsonArray ?? [];
    }

    public static IReadOnlyList<Entry> Load()
    {
        var all = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Folders.Where(Directory.Exists))
        foreach (var file in Directory.EnumerateFiles(folder, "*.json").OrderBy(f => f))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject doc && doc["name"]?.GetValue<string>() is { Length: > 0 } name)
                    all[name] = new Entry(name, file, doc);
            }
            catch (JsonException) { /* file hỏng: bỏ qua, find_pipeline vẫn chạy với các file khác */ }
        }
        return all.Values.OrderBy(e => e.Name).ToList();
    }

    // ---------------------------------------------------------------- find

    public static string Find(string? query, string? name)
    {
        var all = Load();
        if (!string.IsNullOrWhiteSpace(name))
        {
            var e = all.FirstOrDefault(p => p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
            return e == null ? $"Không có pipeline '{name}'. Có: {string.Join(", ", all.Select(p => p.Name))}." : Describe(e);
        }
        if (all.Count == 0) return NoneHint("Chưa có pipeline nào.");

        var words = Fold(query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = all
            .Select(p => (p, score: words.Sum(w => Score(Fold($"{p.Name} {p.Title} {p.Keywords}"), w) * 3 + Score(Fold(p.Description), w))))
            .Where(x => words.Length == 0 || x.score > 0)
            .OrderByDescending(x => x.score).Take(8).ToList();
        if (hits.Count == 0) return NoneHint($"Không có pipeline khớp '{query}'.");

        var sb = new StringBuilder();
        foreach (var (p, _) in hits)
            sb.AppendLine($"- {p.Name}: {p.Title} ({p.Steps.Count} bước). {p.Description}");
        sb.Append("Xem các bước: find_pipeline name=...; chạy: run_pipeline name=... arguments={...}.");
        return sb.ToString();
    }

    private static string NoneHint(string head) =>
        $"{head} Ghép từ lệnh có sẵn (find_commands), chạy thử từng bước; xong thì lưu thành pipeline JSON ở {UserFolder} " +
        "(đặc tả docs/pipeline.md) để lần sau máy tự chạy.";

    private static int Score(string text, string word) => text.Contains(word, StringComparison.Ordinal) ? 1 : 0;

    private static string Describe(Entry e)
    {
        var sb = new StringBuilder($"# {e.Title} ({e.Name})\n{e.Description}\n");
        if (e.Doc["arguments"] is JsonObject args && args.Count > 0)
        {
            sb.AppendLine("Tham số:");
            foreach (var (k, v) in args)
                sb.AppendLine($"- {k}{(v?["required"]?.GetValue<bool>() == true ? " (bắt buộc)" : "")}: {v?["description"]}"
                              + (v?["default"] is { } d ? $" [mặc định {d.ToJsonString()}]" : ""));
        }
        sb.AppendLine("Các bước:");
        foreach (var s in e.Steps.OfType<JsonObject>())
        {
            var fails = (s["on_fail"] as JsonArray)?.Count ?? 0;
            sb.AppendLine($"- {s["id"]}: {s["command"]}{(s["note"] is { } n ? $" ({n})" : "")}"
                          + (s["expect"] != null || s["check"] != null ? " [có kiểm]" : "") + (fails > 0 ? $" [{fails} phương án lỗi]" : ""));
        }
        if (e.Doc["accept"] is JsonArray acc && acc.Count > 0)
            sb.AppendLine("Nghiệm thu: " + string.Join("; ", acc.OfType<JsonObject>().Select(a => a["name"]?.ToString() ?? a["command"]?.ToString())));
        sb.Append($"File: {e.File}");
        return sb.ToString();
    }

    // ---------------------------------------------------------------- run

    private sealed class Fail(string message) : Exception(message);

    public static async Task<string> RunAsync(Invoker invoke, string name, JsonObject? arguments, string? runId, string? from, bool dryRun,
        CancellationToken token)
    {
        var e = Load().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Không có pipeline '{name}'. Tìm bằng find_pipeline.");

        // Trạng thái lượt chạy: tham số + kết quả từng bước, ghi file sau mỗi bước để chạy tiếp được.
        JsonObject state;
        var statePath = runId == null ? null : Path.Combine(RunsFolder, $"{runId}.json");
        if (statePath != null && File.Exists(statePath))
            state = (JsonObject)JsonNode.Parse(await File.ReadAllTextAsync(statePath, token))!;
        else
        {
            runId ??= $"{e.Name}-{DateTime.Now:yyMMdd-HHmmss}";
            statePath = Path.Combine(RunsFolder, $"{runId}.json");
            state = new JsonObject { ["run_id"] = runId, ["pipeline"] = e.Name, ["started"] = DateTime.Now.ToString("s"), ["steps"] = new JsonObject() };
        }
        runId = state["run_id"]?.ToString() ?? runId!;

        var vars = ResolveArguments(e, (state["arguments"] as JsonObject) is { } old && arguments == null ? old : arguments);
        state["arguments"] = vars.DeepClone();
        var done = (JsonObject)state["steps"]!;
        foreach (var (id, s) in done)
            if (s?["result"] is { } r) vars[id!] = r.DeepClone();

        var steps = e.Steps.OfType<JsonObject>().ToList();
        var start = from == null ? 0 : steps.FindIndex(s => s["id"]?.ToString() == from);
        if (start < 0) throw new ArgumentException($"Không có bước '{from}'. Các bước: {string.Join(", ", steps.Select(s => s["id"]))}.");

        var report = new StringBuilder($"Pipeline {e.Name} · lượt {runId}{(dryRun ? " · CHẠY THỬ (không gọi Revit)" : "")}\n");
        var tempScripts = 0;

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var id = step["id"]?.ToString() ?? $"b{i + 1}";
            if (i < start || (from == null && done[id]?["status"]?.ToString() is "ok" or "skip"))
            {
                report.AppendLine($"= {id}: đã {(done[id]?["status"]?.ToString() == "skip" ? "bỏ qua" : "đạt")} ở lượt trước");
                continue;
            }
            if (step["when"] is { } cond && !Truthy(Fill(cond.DeepClone(), vars)))
            {
                report.AppendLine($"- {id}: không áp dụng (when)");
                continue;
            }

            var command = step["command"]?.ToString() ?? throw new ArgumentException($"Bước {id} thiếu 'command'.");
            var args = Fill(step["args"]?.DeepClone() ?? new JsonObject(), vars) as JsonObject ?? new JsonObject();
            if (command == "run_csharp")
            {
                tempScripts++;
                if (!dryRun) InlineScript(args);
            }
            if (dryRun)
            {
                report.AppendLine($"→ {id}: {command} {Short(args.ToJsonString(), 300)}");
                continue;
            }

            var timeout = TimeSpan.FromSeconds(step["timeout_s"]?.GetValue<double>() ?? 150);
            var handlers = (step["on_fail"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var used = new int[handlers.Count];
            var tried = new List<string>();
            var watch = Stopwatch.StartNew();

            while (true)
            {
                token.ThrowIfCancellationRequested();
                string? error = null;
                JsonNode? result = null;
                try
                {
                    var raw = command.StartsWith("local.", StringComparison.Ordinal)
                        ? Local(command, args)
                        : await invoke(command, JsonSerializer.SerializeToElement(args), timeout, token);
                    result = raw.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(raw.GetRawText());
                    vars[id] = result?.DeepClone();
                    Expect(step["expect"], result, vars, "kết quả");
                    if (step["check"] is JsonObject check) await Check(invoke, check, vars, timeout, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    error = ex.Message;
                }

                if (error == null)
                {
                    done[id] = new JsonObject
                    {
                        ["status"] = "ok", ["command"] = command, ["ms"] = watch.ElapsedMilliseconds,
                        ["tried"] = tried.Count > 0 ? new JsonArray(tried.Select(t => (JsonNode)t).ToArray()) : null,
                        ["result"] = result?.DeepClone(),
                    };
                    Save(statePath, state);
                    report.AppendLine($"✓ {id}: {command} {watch.Elapsed.TotalSeconds:0.#}s {Summarize(result)}"
                                      + (tried.Count > 0 ? $" (sau khi: {string.Join("; ", tried)})" : ""));
                    break;
                }

                // Tìm phương án: nhánh đầu tiên khớp lỗi và còn lượt. Hộp thoại đang mở: thử lại chỉ sinh thêm hộp thoại (haivo 29/10),
                // nên chỉ nhánh ghi rõ "hộp thoại" mới được dùng; nhánh chung / bắt-mọi-lỗi không áp dụng.
                var dialog = error.Contains("đang mở hộp thoại", StringComparison.Ordinal);
                var k = handlers.FindIndex(h => used[handlers.IndexOf(h)] < (h["retry"]?.GetValue<int>() ?? 1)
                                                && (!dialog || (h["when"]?.ToString() ?? "").Contains("hộp thoại", StringComparison.OrdinalIgnoreCase))
                                                && Regex.IsMatch(error, h["when"]?.ToString() ?? "^$", RegexOptions.IgnoreCase));
                if (k < 0)
                {
                    done[id] = new JsonObject { ["status"] = "fail", ["command"] = command, ["error"] = error };
                    Save(statePath, state);
                    return report.Append(Packet(e, id, command, args, error, tried, runId)).ToString();
                }

                var h = handlers[k];
                used[k]++;
                var action = h["action"]?.ToString() ?? "retry";
                tried.Add($"[{h["when"]}] {action}{(h["command"] is { } c ? " → " + c : "")}{(h["args"] != null ? " đổi tham số" : "")}");
                if (action == "skip")
                {
                    done[id] = new JsonObject { ["status"] = "skip", ["command"] = command, ["error"] = error };
                    Save(statePath, state);
                    report.AppendLine($"↷ {id}: bỏ qua theo phương án ({Short(error, 160)})");
                    break;
                }
                if (action == "stop")
                {
                    done[id] = new JsonObject { ["status"] = "fail", ["command"] = command, ["error"] = error };
                    Save(statePath, state);
                    return report.Append(Packet(e, id, command, args, error, tried, runId, h["note"]?.ToString())).ToString();
                }
                if (h["wait_s"]?.GetValue<double>() is double wait and > 0) await Task.Delay(TimeSpan.FromSeconds(wait), token);
                if (h["command"] is { } alt) command = alt.ToString();
                if (h["args"] is JsonObject over)
                    foreach (var (key, val) in (JsonObject)Fill(over.DeepClone(), vars)!) args[key] = val?.DeepClone();
            }
        }

        if (dryRun) return report.Append($"Kế hoạch {steps.Count} bước. Bỏ dry_run để chạy.").ToString();

        // Nghiệm thu: kết quả là ưu tiên số một, chưa đạt thì không báo xong.
        var failed = new List<string>();
        foreach (var acc in (e.Doc["accept"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var label = acc["name"]?.ToString() ?? acc["command"]?.ToString() ?? "?";
            try
            {
                await Check(invoke, acc, vars, TimeSpan.FromSeconds(acc["timeout_s"]?.GetValue<double>() ?? 150), token);
                report.AppendLine($"✓ nghiệm thu: {label}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed.Add($"{label}: {ex.Message}");
                report.AppendLine($"✗ nghiệm thu: {label}: {Short(ex.Message, 300)}");
            }
        }
        state["finished"] = DateTime.Now.ToString("s");
        state["accepted"] = failed.Count == 0;
        Save(statePath, state);

        report.AppendLine(failed.Count == 0 ? "KẾT QUẢ: ĐẠT." : $"KẾT QUẢ: CHƯA ĐẠT ({failed.Count} tiêu chí). Không báo xong; sửa rồi chạy lại bước liên quan (run_id + from).");
        if (tempScripts > 0)
            report.AppendLine($"Lưu ý: {tempScripts} bước còn dùng run_csharp (mã tạm). Việc lặp lại phải đóng gói thành lệnh.");
        return report.ToString();
    }

    private static string Packet(Entry e, string id, string command, JsonObject args, string error, List<string> tried, string runId, string? note = null) =>
        $"""
        ✗ DỪNG ở bước '{id}' ({command}).
        Lỗi: {Short(error, 600)}
        Tham số: {Short(args.ToJsonString(), 600)}
        Đã thử: {(tried.Count == 0 ? "chưa có phương án nào khớp" : string.Join("; ", tried))}{(note != null ? $"\nGhi chú: {note}" : "")}
        Tiếp theo: tìm cách sửa (đổi tham số / lệnh khác / sửa mô hình), rồi run_pipeline name={e.Name} run_id={runId} from={id}.
        Sửa được thì ghi lại: pipeline_learn name={e.Name} step={id} when="<regex nhận lỗi>" + args/command/wait_s, để lần sau máy tự xử lý.
        """;

    /// <summary>
    /// Bước chạy ngay trong server, không qua Revit (danh sách cố định, không chạy lệnh shell tùy ý):
    ///   local.move_revit_backups { root, archive = "ARCHIVED", min_age_s = 15 }: dời Ten.000N.rvt/.rfa/.rte/.rft vào root\archive
    ///   (giữ thư mục con, tên theo giờ lưu Ten_YYMMDD-HHmmss), không xoá; trả { moved, mb }.
    /// </summary>
    private static JsonElement Local(string command, JsonObject args)
    {
        switch (command)
        {
            case "local.move_revit_backups":
                var root = Path.GetFullPath(args["root"]?.ToString() ?? throw new Fail("Thiếu 'root'.")).TrimEnd('\\');
                if (!Directory.Exists(root)) throw new Fail($"Không có thư mục {root}.");
                var archive = Path.Combine(root, args["archive"]?.ToString() ?? "ARCHIVED");
                var minAge = TimeSpan.FromSeconds(args["min_age_s"]?.GetValue<double>() ?? 15);
                int moved = 0; long bytes = 0;
                foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
                {
                    if (file.StartsWith(archive + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                    var m = BackupName().Match(Path.GetFileName(file));
                    var info = new FileInfo(file);
                    if (!m.Success || DateTime.Now - info.LastWriteTime < minAge) continue;
                    var dir = Path.Combine(archive, Path.GetRelativePath(root, info.DirectoryName!));
                    Directory.CreateDirectory(dir);
                    var stem = $"{m.Groups[1].Value}_{info.LastWriteTime:yyMMdd-HHmmss}";
                    var target = Path.Combine(dir, $"{stem}.{m.Groups[2].Value}");
                    for (var k = 2; File.Exists(target); k++) target = Path.Combine(dir, $"{stem}-{k}.{m.Groups[2].Value}");
                    try { File.Move(file, target); moved++; bytes += info.Length; }
                    catch (IOException) { /* đang bị khoá: lượt sau */ }
                }
                return JsonSerializer.SerializeToElement(new { moved, mb = Math.Round(bytes / 1048576.0, 1), archive });
            default:
                throw new Fail($"Bước '{command}' không có. Bước local: local.move_revit_backups.");
        }
    }

    [GeneratedRegex(@"^(.+)\.\d{4}\.(rvt|rfa|rte|rft)$", RegexOptions.IgnoreCase)]
    private static partial Regex BackupName();

    /// <summary>
    /// Bước run_csharp có 'file' + 'vars': server đọc file và điền @@KHÓA@@ rồi gửi 'code' qua pipe (không vướng giới hạn tham số MCP),
    /// nên chạy được cả với add-in cũ chưa có tham số 'file'.
    /// </summary>
    private static void InlineScript(JsonObject args)
    {
        if (args["file"]?.ToString() is not { Length: > 0 } file) return;
        if (!File.Exists(file)) throw new ArgumentException($"Không thấy file mã: {file}");
        var code = File.ReadAllText(file).TrimStart('﻿');
        foreach (var (k, v) in args["vars"] as JsonObject ?? [])
            code = code.Replace("@@" + k + "@@", Str(v));
        var missing = Regex.Matches(code, "@@([A-Za-z0-9_]+)@@").Select(m => "@@" + m.Groups[1].Value + "@@").Distinct().ToList();
        if (missing.Count > 0) throw new ArgumentException($"{Path.GetFileName(file)} còn chỗ chưa điền: {string.Join(", ", missing)}. Thêm vào 'vars'.");
        args.Remove("file");
        args.Remove("vars");
        args["code"] = code;
        args["summary"] ??= Path.GetFileNameWithoutExtension(file);
    }

    private static async Task Check(Invoker invoke, JsonObject check, JsonObject vars, TimeSpan timeout, CancellationToken token)
    {
        JsonNode? result = null;
        if (check["command"]?.ToString() is { } cmd)
        {
            var args = Fill(check["args"]?.DeepClone() ?? new JsonObject(), vars);
            var raw = await invoke(cmd, JsonSerializer.SerializeToElement(args), timeout, token);
            result = raw.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(raw.GetRawText());
        }
        Expect(check["expect"], result, vars, check["name"]?.ToString() ?? check["command"]?.ToString() ?? "kiểm");
    }

    /// <summary>expect: [{ "path": "a.b.#", "op": ">=", "value": 1 }]. "#" = số phần tử; path bắt đầu bằng "$" = biến (tham số / kết quả bước trước).</summary>
    private static void Expect(JsonNode? expect, JsonNode? result, JsonObject vars, string what)
    {
        if (expect is not JsonArray list) return;
        foreach (var x in list.OfType<JsonObject>())
        {
            var path = x["path"]?.ToString() ?? "";
            var actual = path.StartsWith('$') ? Resolve(vars, path[1..]) : Get(result, path);
            var op = x["op"]?.ToString() ?? "exists";
            var want = x["value"] is { } v ? Fill(v.DeepClone(), vars) : null;
            if (!Compare(actual, op, want))
                throw new Fail($"{what}: {(path.Length == 0 ? "kết quả" : path)} = {actual?.ToJsonString() ?? "(không có)"}, cần {op} {want?.ToJsonString()}");
        }
    }

    private static bool Compare(JsonNode? a, string op, JsonNode? b)
    {
        if (op == "exists") return a != null;
        if (op == "missing") return a == null;
        string sa = Str(a), sb = Str(b);
        var num = double.TryParse(sa, NumberStyles.Float, CultureInfo.InvariantCulture, out var na)
                  & double.TryParse(sb, NumberStyles.Float, CultureInfo.InvariantCulture, out var nb);
        return op switch
        {
            "==" => num ? Math.Abs(na - nb) < 1e-9 : sa == sb,
            "!=" => num ? Math.Abs(na - nb) >= 1e-9 : sa != sb,
            ">=" => num && na >= nb,
            "<=" => num && na <= nb,
            ">" => num && na > nb,
            "<" => num && na < nb,
            "contains" => sa.Contains(sb, StringComparison.OrdinalIgnoreCase),
            "matches" => Regex.IsMatch(sa, sb, RegexOptions.IgnoreCase),
            _ => throw new Fail($"Phép so '{op}' không hỗ trợ (==, !=, >=, <=, >, <, contains, matches, exists, missing)."),
        };
    }

    private static string Str(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => n.ToJsonString(),
    };

    private static bool Truthy(JsonNode? n) => Str(n) is var s && s.Length > 0 && s is not ("false" or "0" or "null" or "\"\"");

    /// <summary>Đi theo đường "a.b.0.c"; "#" = số phần tử của mảng/đối tượng.</summary>
    private static JsonNode? Get(JsonNode? node, string path)
    {
        if (path.Length == 0) return node;
        foreach (var seg in path.Split('.'))
        {
            node = (node, seg) switch
            {
                (JsonArray a, "#") => JsonValue.Create(a.Count),
                (JsonObject o, "#") => JsonValue.Create(o.Count),
                (JsonArray a, _) when int.TryParse(seg, out var i) => i >= 0 && i < a.Count ? a[i] : null,
                (JsonObject o, _) => o[seg],
                _ => null,
            };
            if (node == null) return null;
        }
        return node;
    }

    private static JsonNode? Resolve(JsonObject vars, string path)
    {
        var dot = path.IndexOf('.');
        var head = dot < 0 ? path : path[..dot];
        return vars.TryGetPropertyValue(head, out var root) ? Get(root, dot < 0 ? "" : path[(dot + 1)..]) : null;
    }

    /// <summary>Điền "{{x}}" / "{{buoc.duong.dan}}". Cả chuỗi là một biến thì giữ kiểu JSON (số, mảng...).</summary>
    private static JsonNode? Fill(JsonNode? node, JsonObject vars)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList()) o[key] = Fill(o[key]?.DeepClone(), vars);
                return o;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) a[i] = Fill(a[i]?.DeepClone(), vars);
                return a;
            case JsonValue v when v.TryGetValue<string>(out var s) && s.Contains("{{"):
                var whole = WholeVar().Match(s);
                // Biến chưa có (bước trước chưa chạy, sai tên) giữ nguyên "{{...}}" để lỗi lộ ra, không âm thầm thành null.
                if (whole.Success) return Resolve(vars, whole.Groups[1].Value)?.DeepClone() ?? JsonValue.Create(s);
                return JsonValue.Create(AnyVar().Replace(s, m => Resolve(vars, m.Groups[1].Value) is { } r ? Str(r) : m.Value));
            default:
                return node;
        }
    }

    private static JsonObject ResolveArguments(Entry e, JsonObject? given)
    {
        var vars = new JsonObject();
        var missing = new List<string>();
        foreach (var (k, spec) in e.Doc["arguments"] as JsonObject ?? [])
        {
            if (given?[k] is { } g) vars[k] = g.DeepClone();
            else if (spec?["default"] is { } d) vars[k] = d.DeepClone();
            else if (spec?["required"]?.GetValue<bool>() == true) missing.Add(k);
        }
        foreach (var (k, v) in given ?? []) vars[k] ??= v?.DeepClone();
        if (missing.Count > 0) throw new ArgumentException($"Thiếu tham số bắt buộc: {string.Join(", ", missing)}.");
        return vars;
    }

    /// <summary>Tóm tắt kết quả một dòng: bảng → số dòng; đối tượng → vài trường số/chữ ngắn. Tiết kiệm token.</summary>
    private static string Summarize(JsonNode? r) => r switch
    {
        null => "",
        JsonObject o when o["rows"] is JsonArray rows => $"bảng {rows.Count} dòng",
        JsonObject o => string.Join(", ", o.Where(p => p.Value is JsonValue).Take(5).Select(p => $"{p.Key}={Short(Str(p.Value), 40)}")),
        JsonArray a => $"{a.Count} mục",
        _ => Short(Str(r), 80),
    };

    private static void Save(string path, JsonObject state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, state.ToJsonString(Indented));
        File.Move(tmp, path, overwrite: true);
    }

    // ---------------------------------------------------------------- learn

    public static string Learn(JsonObject a)
    {
        string Need(string k) => a[k]?.ToString() is { Length: > 0 } v ? v : throw new ArgumentException($"Thiếu '{k}'.");
        var name = Need("name"); var stepId = Need("step"); var when = Need("when");
        _ = new Regex(when); // regex sai thì báo ngay, không ghi vào file

        var e = Load().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Không có pipeline '{name}'.");
        // Pipeline đi kèm bản cài thì chép sang thư mục người dùng rồi mới ghi (bản cài bị ghi đè khi cập nhật).
        var file = e.File.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(UserFolder, Path.GetFileName(e.File)) : e.File;

        var step = e.Steps.OfType<JsonObject>().FirstOrDefault(s => s["id"]?.ToString() == stepId)
                   ?? throw new ArgumentException($"Không có bước '{stepId}'.");
        var list = step["on_fail"] as JsonArray ?? (JsonArray)(step["on_fail"] = new JsonArray());
        var fix = new JsonObject { ["when"] = when };
        foreach (var k in new[] { "action", "command", "args", "wait_s", "retry", "note" })
            if (a[k] != null) fix[k] = a[k]!.DeepClone();
        fix["learned"] = DateTime.Now.ToString("yyyy-MM-dd");

        // Nhánh mới đứng trước nhánh bắt-mọi-lỗi (".*" / "") để có tác dụng.
        var catchAll = list.Select((h, i) => (h, i)).FirstOrDefault(x => x.h?["when"]?.ToString() is ".*" or "" or "^.*$");
        if (catchAll.h != null) list.Insert(catchAll.i, fix); else list.Add(fix);

        Save(file, e.Doc);
        return $"Đã ghi nhánh on_fail cho bước '{stepId}' của {name} ({list.Count} nhánh). File: {file}";
    }

    // ---------------------------------------------------------------- tiện ích

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>Bỏ dấu tiếng Việt, chữ thường: tìm "dung lai ket cau" vẫn ra "dựng lại kết cấu".</summary>
    private static string Fold(string s)
    {
        var d = s.ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        return new string(d.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }

    [GeneratedRegex(@"^\{\{\s*([\w.#]+)\s*\}\}$")]
    private static partial Regex WholeVar();

    [GeneratedRegex(@"\{\{\s*([\w.#]+)\s*\}\}")]
    private static partial Regex AnyVar();
}
