# vn-revit-mcp 0.9.1

- Bước pipeline chạy lâu hơn 2 phút không còn báo "Revit không phản hồi kịp": thời hạn `timeout_s` của bước nay truyền tới add-in (trước add-in cắt cứng 2 phút, Revit vẫn làm tiếp nên bước sau chạy chồng). Gọi lệnh lẻ vẫn giữ 2 phút.