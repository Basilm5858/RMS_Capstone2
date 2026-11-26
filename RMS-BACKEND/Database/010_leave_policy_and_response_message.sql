-- RMS-only forward migration: align response-message storage and unpaid-leave policy.
:ON ERROR EXIT
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF DB_NAME() <> N'RMS' THROW 51110, 'Leave policy migration is restricted to RMS.', 1;
IF COL_LENGTH(N'dbo.Transactions', N'ResponseMessage') IS NULL
    THROW 51111, 'Transactions.ResponseMessage is missing.', 1;
IF EXISTS(SELECT 1 FROM sys.columns c JOIN sys.types t ON t.user_type_id=c.user_type_id
    WHERE c.object_id=OBJECT_ID(N'dbo.Transactions') AND c.name=N'ResponseMessage'
      AND (t.name<>N'nvarchar' OR c.max_length<>2000))
    ALTER TABLE dbo.Transactions ALTER COLUMN ResponseMessage nvarchar(1000) NULL;
UPDATE dbo.TransactionTypes SET Sign=0 WHERE Id=5 AND Sign<>0;
IF NOT EXISTS(SELECT 1 FROM dbo.TransactionTypes WHERE Id=5 AND Sign=0)
    THROW 51112, 'Unpaid Leave lookup is missing or could not be corrected.', 1;
COMMIT TRANSACTION;
