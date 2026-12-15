# vn-revit-mcp 0.9.4

Sửa lỗi nặng của 0.9.3: mở một file local vừa tạo (bằng Create New Local của Revit hay do add-in tạo) thì add-in tưởng là file central mở qua đường khác, tạo local mới, mở, rồi lặp lại mỗi 10 giây (mỗi lần một bản ~100 MB).

Từ bản này, add-in chỉ chuyển sang tạo local khi đủ cả các điều kiện:
- file đang mở nằm trên ổ mạng (file local luôn ở ổ máy);
- file báo là central và không phải local;
- file không do chính add-in vừa tạo;
- cùng một central chưa được chuyển trong 5 phút gần nhất.

Mọi tính năng khác như 0.9.3: mở file central qua đường khác (P: nối theo IP...) thì tự tạo local từ đúng đường central và mở.
