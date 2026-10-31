## vn-revit-mcp 0.9.0

- Pipeline: chuỗi lệnh ghi thành file JSON, máy tự chạy từng bước, kiểm sau mỗi bước, thử phương án dự phòng khi lỗi, nghiệm thu cuối chuỗi. Tool `find_pipeline`, `run_pipeline`, `pipeline_learn`; chạy được từ dòng lệnh không cần AI (`vn-revit-mcp pipeline run --name ...`). Xem docs/pipeline.md.
- run_csharp: nhận `file` (đường dẫn .cs) thay cho `code`, và `vars` điền các chỗ `@@KHÓA@@` trong mã; còn chỗ chưa điền thì báo lỗi, không chạy.
- Lỗi không bỏ qua được không còn để lại hộp thoại chặn Revit sau khi lệnh huỷ lượt.
- Lệnh chạy được khi Revit đang ở màn hình Home (chưa mở tài liệu), để mở hoặc tạo tài liệu.
- Phân biệt Revit "đang bận" với "đang mở hộp thoại" khi lệnh hết giờ; tự xử lý một số hộp thoại thường gặp trong lúc lệnh của AI đang chạy.
- run_command nhận `arguments` dạng chuỗi JSON.
