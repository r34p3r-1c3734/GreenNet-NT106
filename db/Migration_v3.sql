-- Chạy file này nếu bạn ĐÃ tạo database bằng Schema.sql của phiên bản trước
-- (chưa có bảng UploadCheckpoints dùng cho tính năng gửi tiếp file khi mất kết nối).
--
-- Nguyên tắc: mỗi (Username, FileHash) là một file đang nhận dở.
-- Server ghi lại số byte đã nhận mỗi ~8 MB; client nối lại với cùng FileHash sẽ được
-- trả về ResumeOffset và chỉ gửi tiếp phần còn thiếu.
USE GreenNet;
GO
IF OBJECT_ID('dbo.UploadCheckpoints', 'U') IS NULL
BEGIN
    CREATE TABLE UploadCheckpoints (
        Id            BIGINT IDENTITY PRIMARY KEY,
        Username      NVARCHAR(50)   NOT NULL,
        FileHash      CHAR(64)        NOT NULL,   -- SHA-256 hex của toàn file
        FileName      NVARCHAR(260)   NOT NULL,
        FileSize      BIGINT          NOT NULL,
        BytesReceived BIGINT          NOT NULL,
        ServerName    NVARCHAR(50)    NOT NULL,
        UpdatedAt     DATETIME2       NOT NULL DEFAULT SYSUTCDATETIME(),
        CONSTRAINT UQ_UploadCheckpoints_User_File UNIQUE (Username, FileHash)
    );
END
GO
