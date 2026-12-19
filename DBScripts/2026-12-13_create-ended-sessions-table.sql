-- DBScripts/2026-12-13_create-ended-sessions-table.sql
-- Change: New EndedSessions table. "Sign out" now records the Desk sign-in it ends, so a copied sign-in cookie
--         stops working instead of staying valid until it expires (E2E + VAPT pass, 2026-12-13). Rows are
--         removed nightly by the ended-session-prune job once the cookie is past the 30-day maximum age.
-- Schema impact: CREATE TABLE EndedSessions + index. No change to existing tables.
-- Action required: none. The application creates the table on startup (MigrationService); init.sql has it too.
-- Idempotent: safe to run more than once.

IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = N'EndedSessions')
BEGIN
    CREATE TABLE dbo.EndedSessions (
        SessionId UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_EndedSessions PRIMARY KEY,
        UserId    UNIQUEIDENTIFIER NOT NULL REFERENCES Users(Id) ON DELETE CASCADE,
        EndedAt   DATETIME2        NOT NULL CONSTRAINT DF_EndedSessions_EndedAt DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_EndedSessions_EndedAt ON EndedSessions (EndedAt);
    PRINT '  [+] EndedSessions table + index created.';
END
ELSE
    PRINT '  [=] EndedSessions already exists — skipped.';
