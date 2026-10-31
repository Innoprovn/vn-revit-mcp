# Pipeline: chuỗi lệnh chạy tự động

Không có lệnh nào làm được tất cả. Việc thật luôn là một chuỗi lệnh nối tiếp nhau, như người làm. Cái tốn nhất
không phải viết lệnh mà là **tìm lệnh nào, ghép theo thứ tự nào, và xử lý khi một bước hỏng**. Nếu AI phải làm
lại việc đó mỗi lần thì nó sẽ viết script mới cho nhanh, và tốn token.

Pipeline giải quyết chuyện này: chuỗi lệnh được ghi thành **file JSON chạy được**. Máy tự chạy từng bước, kiểm
ngay sau mỗi bước, tự thử phương án dự phòng. Chỉ khi hết phương án mới gọi AI, kèm gói ngữ cảnh gọn. AI sửa được
thì cách sửa được ghi vào pipeline, lần sau máy tự xử lý.

Thứ tự ưu tiên khi thiết kế:

| Ưu tiên | Cơ chế |
|---|---|
| 1. Kết quả | Mỗi bước có `expect` / `check`; cả pipeline có `accept` (nghiệm thu). Chưa đạt thì báo CHƯA ĐẠT, không báo xong |
| 2. Ổn định | Chạy tất định; lưu trạng thái sau mỗi bước; chạy tiếp được từ bước hỏng (`run_id`, `from`); mỗi lệnh tự rollback khi lỗi |
| 3. Ứng biến | `on_fail`: đổi tham số, đổi lệnh, chờ rồi thử lại, bỏ qua, dừng hỏi người. Lỗi mới → AI sửa → `pipeline_learn` ghi lại |
| 4. Tiết kiệm | Máy chạy các bước, AI chỉ vào khi hỏng; kết quả mỗi bước tóm một dòng; chạy được từ dòng lệnh, không cần AI |

## Dùng

| Tool MCP | Việc |
|---|---|
| `find_pipeline` | Gọi ĐẦU TIÊN khi nhận việc nhiều bước. `query` để tìm, `name` để xem bước và tham số |
| `run_pipeline` | `name`, `arguments`; `dry_run` xem kế hoạch; `run_id` + `from` chạy tiếp từ bước hỏng |
| `pipeline_learn` | Ghi một nhánh `on_fail` cho một bước sau khi đã sửa được |

Dòng lệnh (không cần AI, dùng cho việc lặp lại, máy chạy đêm, trình lập lịch):

```
vn-revit-mcp pipeline find --query "dựng lại kết cấu"
vn-revit-mcp pipeline run --name dung-lai-ket-cau --args args.json [--run-id ...] [--from ...] [--dry-run 1]
vn-revit-mcp pipeline run --name ... --mock mock.json      # giả lập Revit để thử pipeline
vn-revit-mcp pipeline learn --json '{"name":..,"step":..,"when":..,"args":{..}}'
```

Mã thoát: 0 đạt, 2 chưa đạt nghiệm thu, 3 dừng giữa chừng, 1 lỗi dùng sai.

Khi nhận nhiệm vụ:
1. Có pipeline khớp → chạy.
2. Khớp một phần → chạy phần khớp, phần còn lại ghép từ lệnh có sẵn (`find_commands`).
3. Chưa có → ghép từ lệnh có sẵn, chạy thử từng bước. Đạt nghiệm thu thì lưu thành pipeline mới.
4. Bước nào phải dùng `run_csharp` là mã tạm. Dùng lần thứ hai thì đóng gói thành lệnh (`docs/viet-lenh-moi.md`).
   Báo cáo cuối luôn đếm số bước còn `run_csharp`.

Bước mã tạm dùng file, không nhét mã dài vào JSON (tránh giới hạn độ dài và lỗi escape):

```json
{ "id": "cat_goc_dam", "command": "run_csharp",
  "args": { "file": "{{tools}}\\cat-goc-dam.cs", "vars": { "MA": "{{ma}}" }, "mode": "write", "summary": "Cắt góc dầm" } }
```

`vars` điền các chỗ `@@KHÓA@@` trong file. Còn chỗ chưa điền thì lệnh báo lỗi, không chạy.

## Nơi đặt file

- Đi kèm bản cài: `pipelines\*.json` cạnh `vn-revit-mcp.exe` (chỉ pipeline dùng chung, không có dữ liệu khách).
- Riêng công ty / người dùng: `%LOCALAPPDATA%\InnoPro\vn-revit-mcp\Pipelines\*.json` (ghi đè pipeline cùng tên).
- Thêm thư mục (kiểm thử): biến môi trường `VN_REVIT_MCP_PIPELINES` (nhiều thư mục cách nhau `;`).
- Trạng thái từng lượt chạy: `%LOCALAPPDATA%\InnoPro\vn-revit-mcp\PipelineRuns\<run_id>.json`.

`pipeline_learn` trên pipeline đi kèm bản cài sẽ chép nó sang thư mục người dùng rồi mới ghi, vì bản cài bị ghi đè khi cập nhật.

## Cấu trúc file

```json
{
  "name": "dung-lai-ket-cau",
  "title": "Dựng lại mô hình kết cấu từ dữ liệu CAD",
  "description": "Câu đầu nói đủ ý: làm gì, từ đầu vào nào, ra gì.",
  "keywords": "dung lai, ket cau, dam, cot, san, join",
  "arguments": {
    "json_dir": { "description": "Thư mục dữ liệu đã chuẩn bị", "required": true },
    "level":    { "description": "Tầng", "default": "T2" }
  },
  "steps": [
    {
      "id": "dam",
      "command": "create_beams",
      "note": "đặt dầm từ danh sách",
      "args": { "level": "{{level}}", "items": "{{chuan_bi.items}}" },
      "timeout_s": 300,
      "when": "{{co_dam}}",
      "expect": [ { "path": "created", "op": ">=", "value": "{{chuan_bi.items.#}}" } ],
      "check": { "command": "get_warnings", "expect": [ { "path": "count", "op": "<=", "value": 20 } ] },
      "on_fail": [
        { "when": "phản hồi kịp", "wait_s": 20, "retry": 2, "note": "hộp thoại chặn: chờ rồi thử lại" },
        { "when": "created", "args": { "mode": "lenient" } },
        { "when": "Type .* không có", "command": "create_beam_types", "note": "thiếu type thì tạo" },
        { "when": ".*", "action": "stop", "note": "lỗi lạ: hỏi người" }
      ]
    }
  ],
  "accept": [
    { "name": "0 lỗi liên kết", "command": "kiem_lien_ket", "expect": [ { "path": "loi_lien_ket", "op": "<=", "value": 0 } ] },
    { "name": "giữ phần sửa tay", "path": "$dam.kept_manual", "op": ">=", "value": 0 }
  ]
}
```

| Trường | Ý nghĩa |
|---|---|
| `{{x}}` | Tham số pipeline, hoặc kết quả bước trước theo id (`{{dam.created}}`, `{{chuan_bi.items.#}}`). Cả chuỗi là một biến thì giữ kiểu JSON (số, mảng). Biến chưa có giữ nguyên `{{...}}` để lỗi lộ ra |
| `when` (bước) | Biểu thức sau khi điền; rỗng / `false` / `0` thì bỏ qua bước |
| `expect` | Danh sách điều kiện trên kết quả bước. `path` theo dấu chấm, `#` = số phần tử, bắt đầu bằng `$` = biến. `op`: `==` `!=` `>=` `<=` `>` `<` `contains` `matches` `exists` `missing` |
| `check` | Gọi thêm một lệnh kiểm (vd `get_warnings`) rồi `expect` trên kết quả của nó |
| `on_fail` | Lần lượt từ trên xuống. Dùng nhánh đầu tiên mà `when` (regex, không phân biệt hoa thường) khớp thông điệp lỗi hoặc kiểm không đạt, và còn lượt (`retry`, mặc định 1). `action`: `retry` (mặc định, kèm `args` ghi đè / `command` thay / `wait_s`), `skip`, `stop`. Nhánh bắt mọi lỗi `.*` để cuối |
| `accept` | Nghiệm thu sau bước cuối: mỗi mục là một `check`. Không đạt → `KẾT QUẢ: CHƯA ĐẠT` |

## Bước chạy trong server (không qua Revit)

Danh sách cố định, không chạy lệnh shell tùy ý:

| Bước | Tham số | Việc |
|---|---|---|
| `local.move_revit_backups` | `root`, `archive` (mặc định `ARCHIVED`), `min_age_s` (15) | Dời `Ten.000N.rvt/.rfa/.rte/.rft` vào `root\archive`, giữ thư mục con, đổi tên theo giờ lưu `Ten_YYMMDD-HHmmss`, không xoá. Trả `{moved, mb}`. Đặt cuối pipeline có lưu model |

## Revit bận hay đang mở hộp thoại

Khi lệnh hết giờ, server báo rõ một trong hai:
- `Revit đang bận, không phản hồi kịp (không thấy hộp thoại nào)` → nhánh `{"when": "đang bận", "wait_s": 20, "retry": 2}` an toàn.
- `Revit đang mở hộp thoại: '<tiêu đề>'` → **không thử lại bước ghi**: mỗi lần thử sinh thêm một hộp thoại. Bộ chạy chỉ dùng
  nhánh có chữ "hộp thoại" trong `when` (vd `{"when": "hộp thoại.*Duplicate", "action": "stop", "note": "..."}`); nhánh chung
  và nhánh bắt mọi lỗi `.*` không áp dụng, nên mặc định là dừng và trả gói lỗi.

## Quy tắc viết pipeline

- Mỗi bước một lệnh **chạy lại được** (idempotent): chạy hai lần ra cùng kết quả, không nhân đôi phần tử, không xoá phần người dùng sửa tay.
- Bước sửa mô hình phải có `expect` hoặc `check`. Không kiểm thì không biết là đạt.
- `on_fail` ghi đúng lỗi đã gặp thật, kèm `note` (vì sao, ngày). Không đoán trước lỗi chưa từng xảy ra.
- `accept` đo kết quả nghiệp vụ (đủ cấu kiện so với bản vẽ, 0 lỗi liên kết, 0 va chạm), không đo "lệnh chạy xong".
- Pipeline dùng chung không chứa tên khách, dự án, đường dẫn riêng: đưa vào `arguments`.

## Giai đoạn sau

- **Hợp đồng lệnh** `needs` / `makes` / `check` khai trong lệnh (SDK): để `find_pipeline` tự ghép chuỗi khi chưa có pipeline,
  bằng cách lần ngược từ cái cần tạo ra về những gì phải có trước. Trước mắt khai trong pipeline và trong `note`.
- Đo hiệu quả: `token_usage` so trước/sau cho cùng một việc (token, thời gian, số lần AI can thiệp).
