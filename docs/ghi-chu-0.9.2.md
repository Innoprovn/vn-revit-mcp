# vn-revit-mcp 0.9.2

## Tự hỏi mật khẩu khi máy chưa có quyền vào file central theo tên máy chủ

Revit luôn đồng bộ qua đường central do chính file central ghi bên trong (ví dụ `\\BIMTECH_SV_RM\public\...\Model.rvt`).
Nhiều máy vào ổ mạng chung bằng địa chỉ IP (`P:` = `\\100.86.159.38\public`, `\\192.168.1.9\public`), nên Windows chỉ lưu
mật khẩu theo IP. Khi đó File Explorer vẫn mở được file central, nhưng Revit vào bằng tên máy chủ thì bị từ chối và không mở được
file local hay đồng bộ.

Từ 0.9.2, khi mở một file Revit dùng chung mà đường central không vào được, add-in tự kiểm xem máy có vào được chính máy chủ đó
bằng đường khác không (IP, ổ mạng đã map, Tailscale). Nếu có, hộp đăng nhập Windows **tự bật lên**, điền sẵn tên người dùng.
Người dùng gõ mật khẩu (như khi vào ổ mạng chung) **một lần**: add-in kết nối thử, lưu đăng nhập cho tên máy chủ và Revit mở file
tiếp như thường, đồng bộ được. Các lần sau không hỏi nữa.

- Máy đã vào được bằng tên máy chủ: không có gì thay đổi, không hiện hộp nào.
- Máy chủ tắt hoặc mất mạng: không hỏi, Revit báo lỗi như cũ.
- Đang chạy lệnh AI: không bật hộp (không để AI bị treo), chỉ ghi log.
- Log: `%LOCALAPPDATA%\InnoPro\vn-revit-mcp\logs\addin-*.log`. Tắt: biến môi trường `VN_REVIT_MCP_CENTRAL_GUARD=0`.
