# vn-revit-mcp 0.9.3

## Mở file central qua đường nào cũng tạo được local

Revit chỉ nhận một file là central khi đường mở trùng với đường central ghi trong file (ví dụ `\\BIMTECH_SV_RM\public\...\Model.rvt`).
Máy nối ổ mạng theo địa chỉ IP (`P:` = `\\100.86.159.38\public`) mà mở file central qua `P:\...` thì Revit coi đó là một file local lạ:
ô **Create New Local** bị khoá, người dùng làm thẳng trên file central và không đồng bộ được.

Từ bản này, khi mở một file central qua đường khác với đường ghi trong file, add-in tự làm thay:

1. Dừng việc mở file central.
2. Tạo local từ ĐÚNG đường central vào `Documents\<tên central>_<tên người dùng Revit>.rvt`.
   Local cũ cùng tên được giữ lại, đổi tên kèm mốc thời gian (cả thư mục `_backup`), không xoá.
3. Mở local đó với đủ workset.

Cùng file được xác nhận bằng cỡ file và giờ sửa. Nếu máy chưa có quyền vào đường central theo tên máy chủ, add-in hỏi mật khẩu một lần (như 0.9.2) rồi mới tạo local.
Revit được mở kèm file (nhấp đúp file central trong Explorer): add-in tạo local và báo đường file local để mở.

Tắt: biến môi trường `VN_REVIT_MCP_CENTRAL_GUARD=0`.

> **Đã rút 15/12/2026 08:55:** bản này tạo local lặp mỗi 10 giây khi mở một file local vừa tạo (file local mới chưa mở lần nào vẫn báo là central). Thay bằng 0.9.4.
