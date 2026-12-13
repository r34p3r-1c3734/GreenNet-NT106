USE GreenNet;
DECLARE @u NVARCHAR(50) = N'r34p3r_1c3734';

BEGIN TRAN;
DELETE FROM Tokens   WHERE Username = @u;   -- đăng xuất mọi phiên đang mở
DELETE FROM Sessions WHERE Username = @u;   -- lịch sử phiên truyền (bỏ dòng này nếu muốn giữ số liệu thực nghiệm)
DELETE FROM Users    WHERE Username = @u;   -- chính tài khoản
COMMIT;