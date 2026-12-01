# vn-revit-mcp 0.9.1

- Khung chat InnoPro AI gửi kèm được ảnh: chụp màn hình (Win+Shift+S) rồi Ctrl+V vào ô chat, kéo thả tệp ảnh vào khung, hoặc bấm nút ảnh cạnh ô nhập (Dán ảnh / Chọn tệp ảnh). Tối đa 6 ảnh mỗi lần, ảnh tự thu nhỏ cho nhẹ. Dùng được với Claude (API key), OpenAI, Gemini, OpenRouter, Claude Code; AI chạy trên máy cần model đọc được ảnh.

- Bước pipeline chạy lâu hơn 2 phút không còn báo "Revit không phản hồi kịp": thời hạn `timeout_s` của bước nay truyền tới add-in (trước add-in cắt cứng 2 phút, Revit vẫn làm tiếp nên bước sau chạy chồng). Gọi lệnh lẻ vẫn giữ 2 phút.