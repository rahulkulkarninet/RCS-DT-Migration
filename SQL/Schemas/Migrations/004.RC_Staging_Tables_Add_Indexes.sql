/*
    RC_* staging tables — add indexes for Client_Code-scoped access. ADDITIVE ONLY.

    Why:
      Staging tables are no longer truncated between runs (see
      CustomerLifecycleService.cs), so they now accumulate every customer's
      CSV rows across every run indefinitely instead of holding one
      customer's data at a time. Every one of the 76 migration SQL files was
      updated to scope its read of each RC_* table with
      "WHERE <alias>.Client_Code = {{ClientCode}}" (plus, in most files, a
      join to tblAccount on a debt-code column) so one customer's migration
      pass only touches its own rows. Without an index, that Client_Code
      filter is a full table/heap scan on every file, on every customer, on
      every run - the scan cost grows without bound as more customers and
      more runs accumulate.

      These tables are heaps (no clustered index; confirmed via
      SQL/Schemas/*.sql - none declare a PRIMARY KEY or CLUSTERED index),
      matching the same situation 66.tblentry_notes.sql already documented
      and fixed for RC_NOTES_EXTRACT. This script applies the same fix
      (nonclustered index, added post-load, base table left alone) to every
      other RC_* table read by the 76 migration files.

      Each index is (Client_Code, <primary debt-code join key>): Client_Code
      is always the leading predicate (every touch of these tables now
      filters on it), and the join key as the second column lets the same
      seek also satisfy the join back to tblAccount/tblContact/etc. without a
      second lookup. Two tables (RC_DEBTOR, RC_SMS-adjacent join columns)
      have more than one join-key shape used across different files and get
      more than one index; see each section's comment for which files it
      serves.

      All CREATE INDEX statements are guarded by IF NOT EXISTS and safe to
      run repeatedly. Nothing here drops or alters existing data.

    Not covered:
      RC_RELATEDPARTY has no "SQL/Schemas/RC_RELATEDPARTY Schema.sql" in this
      repo to confirm column types against - its index below is written from
      "column mapping/RC_RELATEDPARTY.csv" only (confirms Client_Code/ZID
      exist), not a verified schema. Confirm the table actually has these
      columns before relying on this section.

      RC_STAGING_TREATMENTS / RC_STAGING_TREATMENT_LINES already have their
      own indexes (see their Schema.sql files) and are write-only
      intermediates populated from an already Client_Code/LoadID-scoped
      tblAccount join in 68.rc_staging_treatments.sql, not scanned by
      Client_Code elsewhere - no change needed.
*/

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

/* ---- RC_ACCOUNT_EXTRACT ----------------------------------------------- */
/* Serves: 01, 09 (Metavalue CTE), 30 (block 1), 31 (blocks 1-3), 35 (block 1),
   69, Loop 76 (status-history lookup). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_ACCOUNT_EXTRACT]')
                 AND name = N'IX_RC_ACCOUNT_EXTRACT_ClientCode_FullDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_ACCOUNT_EXTRACT_ClientCode_FullDebtCode
        ON dbo.RC_ACCOUNT_EXTRACT (Client_Code, Full_Debt_Code);
    PRINT 'Created IX_RC_ACCOUNT_EXTRACT_ClientCode_FullDebtCode';
END
ELSE
    PRINT 'IX_RC_ACCOUNT_EXTRACT_ClientCode_FullDebtCode already present';
GO

/* ---- RC_DRDBINVOICE ---------------------------------------------------- */
/* Serves: 03. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DRDBINVOICE]')
                 AND name = N'IX_RC_DRDBINVOICE_ClientCode_FullDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DRDBINVOICE_ClientCode_FullDebtCode
        ON dbo.RC_DRDBINVOICE (Client_Code, Full_Debt_Code);
    PRINT 'Created IX_RC_DRDBINVOICE_ClientCode_FullDebtCode';
END
ELSE
    PRINT 'IX_RC_DRDBINVOICE_ClientCode_FullDebtCode already present';
GO

/* ---- RC_DRMEDINV -------------------------------------------------------- */
/* Serves: 04 (both the loop-driver read and the per-iteration lookup). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DRMEDINV]')
                 AND name = N'IX_RC_DRMEDINV_ClientCode_FullDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DRMEDINV_ClientCode_FullDebtCode
        ON dbo.RC_DRMEDINV (Client_Code, Full_Debt_Code);
    PRINT 'Created IX_RC_DRMEDINV_ClientCode_FullDebtCode';
END
ELSE
    PRINT 'IX_RC_DRMEDINV_ClientCode_FullDebtCode already present';
GO

/* ---- RC_DEBTOR ---------------------------------------------------------- */
/* Two join-key shapes used across different files: Debt_Code (22, 23, 25,
   26, Loop 76 OtherPoliceReports block) and Debtor_Code (22, 23 - ordering
   only, 32, 33 join). Two indexes, both Client_Code-led. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DEBTOR]')
                 AND name = N'IX_RC_DEBTOR_ClientCode_DebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DEBTOR_ClientCode_DebtCode
        ON dbo.RC_DEBTOR (Client_Code, Debt_Code);
    PRINT 'Created IX_RC_DEBTOR_ClientCode_DebtCode';
END
ELSE
    PRINT 'IX_RC_DEBTOR_ClientCode_DebtCode already present';
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DEBTOR]')
                 AND name = N'IX_RC_DEBTOR_ClientCode_DebtorCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DEBTOR_ClientCode_DebtorCode
        ON dbo.RC_DEBTOR (Client_Code, Debtor_Code);
    PRINT 'Created IX_RC_DEBTOR_ClientCode_DebtorCode';
END
ELSE
    PRINT 'IX_RC_DEBTOR_ClientCode_DebtorCode already present';
GO

/* ---- RC_DRINSURANCE ------------------------------------------------------ */
/* Column is "ClientCode" (no underscore) on this one table only.
   Serves: 30 (blocks 2-5), 31 (blocks 4-12), 35 (blocks 2-6). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DRINSURANCE]')
                 AND name = N'IX_RC_DRINSURANCE_ClientCode_FullDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DRINSURANCE_ClientCode_FullDebtCode
        ON dbo.RC_DRINSURANCE (ClientCode, FullDebtCode);
    PRINT 'Created IX_RC_DRINSURANCE_ClientCode_FullDebtCode';
END
ELSE
    PRINT 'IX_RC_DRINSURANCE_ClientCode_FullDebtCode already present';
GO

/* ---- RC_PAYMENTS ---------------------------------------------------------- */
/* Serves: 48, 49 (both join tblAccount via Debt_Code first). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_PAYMENTS]')
                 AND name = N'IX_RC_PAYMENTS_ClientCode_DebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_PAYMENTS_ClientCode_DebtCode
        ON dbo.RC_PAYMENTS (Client_Code, Debt_Code);
    PRINT 'Created IX_RC_PAYMENTS_ClientCode_DebtCode';
END
ELSE
    PRINT 'IX_RC_PAYMENTS_ClientCode_DebtCode already present';
GO

/* ---- RC_COSTS_EXTRACT ------------------------------------------------------ */
/* Serves: 51 (CTE join via Debtor_Code). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_COSTS_EXTRACT]')
                 AND name = N'IX_RC_COSTS_EXTRACT_ClientCode_DebtorCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_COSTS_EXTRACT_ClientCode_DebtorCode
        ON dbo.RC_COSTS_EXTRACT (Client_Code, Debtor_Code);
    PRINT 'Created IX_RC_COSTS_EXTRACT_ClientCode_DebtorCode';
END
ELSE
    PRINT 'IX_RC_COSTS_EXTRACT_ClientCode_DebtorCode already present';
GO

/* ---- RC_SMS ---------------------------------------------------------------- */
/* Serves: 58 (block 1 joins via Extended_Debt_Code; block 2's correspondence
   insert additionally matches on Contact_Ref/ZID but always alongside this
   same Extended_Debt_Code join, so one index covers both blocks' seek). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_SMS]')
                 AND name = N'IX_RC_SMS_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_SMS_ClientCode_ExtendedDebtCode
        ON dbo.RC_SMS (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_SMS_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_SMS_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_EMAIL_EXTRACT -------------------------------------------------------- */
/* Serves: 59, 60 (both blocks - block 2's correspondence insert also matches
   Doc_Hist_Code/Debtor_Code/ZID, but always alongside this Extended_Debt_Code
   join). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_EMAIL_EXTRACT]')
                 AND name = N'IX_RC_EMAIL_EXTRACT_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_EMAIL_EXTRACT_ClientCode_ExtendedDebtCode
        ON dbo.RC_EMAIL_EXTRACT (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_EMAIL_EXTRACT_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_EMAIL_EXTRACT_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_DOCHIST_EXTRACT ------------------------------------------------------- */
/* Serves: 61, 62, 63, 64, 65 (block 1). Extended_Debt_Code is the dominant
   join key across all of these; Multi_Letter_Keys (65 block 2) and Note_Key
   (65 block 1, via tblCommunication) are secondary and not separately
   indexed here. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DOCHIST_EXTRACT]')
                 AND name = N'IX_RC_DOCHIST_EXTRACT_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DOCHIST_EXTRACT_ClientCode_ExtendedDebtCode
        ON dbo.RC_DOCHIST_EXTRACT (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_DOCHIST_EXTRACT_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_DOCHIST_EXTRACT_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_TREATMENT ---------------------------------------------------------------- */
/* Serves: 67, 68 (block 2). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_TREATMENT]')
                 AND name = N'IX_RC_TREATMENT_ClientCode_FullDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_TREATMENT_ClientCode_FullDebtCode
        ON dbo.RC_TREATMENT (Client_Code, Full_Debt_Code);
    PRINT 'Created IX_RC_TREATMENT_ClientCode_FullDebtCode';
END
ELSE
    PRINT 'IX_RC_TREATMENT_ClientCode_FullDebtCode already present';
GO

/* ---- RC_NOTES_EXTRACT -------------------------------------------------------------- */
/* 66.tblentry_notes.sql already creates IX_RC_NOTES_EXTRACT_Extended_Debt_Code
   (Extended_Debt_Code) INCLUDE (Operator) inline, deliberately keyed on
   Extended_Debt_Code alone (not Client_Code) so its per-account-batch range
   scan (@LowKey/@HighKey) stays a range seek rather than a per-value seek -
   see that file's own comments. Client_Code was later added there as a
   residual WHERE predicate, not part of the seek range, so add it here as an
   INCLUDE column (not a key column) to make that predicate coverable without
   disturbing the range-seek shape. This runs before the pipeline, under the
   same index name, so 66's own IF NOT EXISTS guard will find it already
   present and skip recreating the narrower version. */
IF EXISTS (SELECT 1 FROM sys.indexes
           WHERE object_id = OBJECT_ID(N'[dbo].[RC_NOTES_EXTRACT]')
             AND name = N'IX_RC_NOTES_EXTRACT_Extended_Debt_Code')
   AND NOT EXISTS (
        SELECT 1 FROM sys.index_columns ic
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
        WHERE i.object_id = OBJECT_ID(N'[dbo].[RC_NOTES_EXTRACT]')
          AND i.name = N'IX_RC_NOTES_EXTRACT_Extended_Debt_Code'
          AND c.name = N'Client_Code')
BEGIN
    DROP INDEX IX_RC_NOTES_EXTRACT_Extended_Debt_Code ON dbo.RC_NOTES_EXTRACT;
    CREATE NONCLUSTERED INDEX IX_RC_NOTES_EXTRACT_Extended_Debt_Code
        ON dbo.RC_NOTES_EXTRACT (Extended_Debt_Code)
        INCLUDE (Operator, Client_Code);
    PRINT 'Rebuilt IX_RC_NOTES_EXTRACT_Extended_Debt_Code to include Client_Code';
END
ELSE IF NOT EXISTS (SELECT 1 FROM sys.indexes
                     WHERE object_id = OBJECT_ID(N'[dbo].[RC_NOTES_EXTRACT]')
                       AND name = N'IX_RC_NOTES_EXTRACT_Extended_Debt_Code')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_NOTES_EXTRACT_Extended_Debt_Code
        ON dbo.RC_NOTES_EXTRACT (Extended_Debt_Code)
        INCLUDE (Operator, Client_Code);
    PRINT 'Created IX_RC_NOTES_EXTRACT_Extended_Debt_Code (with Client_Code)';
END
ELSE
    PRINT 'IX_RC_NOTES_EXTRACT_Extended_Debt_Code already includes Client_Code';
GO

/* ---- RC_POI ---------------------------------------------------------------------- */
/* Serves: 70. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_POI]')
                 AND name = N'IX_RC_POI_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_POI_ClientCode_ExtendedDebtCode
        ON dbo.RC_POI (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_POI_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_POI_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_DEBT_CONTACTS -------------------------------------------------------------- */
/* Serves: 71, 72 (both blocks). Multi_Recipient_Key is a secondary join
   (to tblContact) not separately indexed here. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DEBT_CONTACTS]')
                 AND name = N'IX_RC_DEBT_CONTACTS_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DEBT_CONTACTS_ClientCode_ExtendedDebtCode
        ON dbo.RC_DEBT_CONTACTS (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_DEBT_CONTACTS_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_DEBT_CONTACTS_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_STATEMENT ------------------------------------------------------------------ */
/* Serves: 74. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_STATEMENT]')
                 AND name = N'IX_RC_STATEMENT_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_STATEMENT_ClientCode_ExtendedDebtCode
        ON dbo.RC_STATEMENT (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_STATEMENT_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_STATEMENT_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_DEAL ------------------------------------------------------------------------ */
/* Serves: 75, Loop 76 (arrangement-schedule-from-deals block). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DEAL]')
                 AND name = N'IX_RC_DEAL_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DEAL_ClientCode_ExtendedDebtCode
        ON dbo.RC_DEAL (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_DEAL_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_DEAL_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_ARRANGEMENT ------------------------------------------------------------------- */
/* Serves: Loop 76 (arrangement-creation block and schedule-update block). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_ARRANGEMENT]')
                 AND name = N'IX_RC_ARRANGEMENT_ClientCode_ExtendedDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_ARRANGEMENT_ClientCode_ExtendedDebtCode
        ON dbo.RC_ARRANGEMENT (Client_Code, Extended_Debt_Code);
    PRINT 'Created IX_RC_ARRANGEMENT_ClientCode_ExtendedDebtCode';
END
ELSE
    PRINT 'IX_RC_ARRANGEMENT_ClientCode_ExtendedDebtCode already present';
GO

/* ---- RC_DRDEBTINFO --------------------------------------------------------------------- */
/* Serves: 10 through 21 (12 files, all CTE-unpivot the same table). */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_DRDEBTINFO]')
                 AND name = N'IX_RC_DRDEBTINFO_ClientCode_FullDebtCode')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_DRDEBTINFO_ClientCode_FullDebtCode
        ON dbo.RC_DRDEBTINFO (Client_Code, Full_Debt_Code);
    PRINT 'Created IX_RC_DRDEBTINFO_ClientCode_FullDebtCode';
END
ELSE
    PRINT 'IX_RC_DRDEBTINFO_ClientCode_FullDebtCode already present';
GO

/* ---- RC_RELATEDPARTY ---------------------------------------------------------------------- */
/* Serves: 29, 34 (join via ZID). 27 filters by Client_Code alone (no join),
   already served by this index's leading column.
   NOT VERIFIED against a schema file - see header note. */
IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID(N'[dbo].[RC_RELATEDPARTY]')
                 AND name = N'IX_RC_RELATEDPARTY_ClientCode_ZID')
BEGIN
    CREATE NONCLUSTERED INDEX IX_RC_RELATEDPARTY_ClientCode_ZID
        ON dbo.RC_RELATEDPARTY (Client_Code, ZID);
    PRINT 'Created IX_RC_RELATEDPARTY_ClientCode_ZID';
END
ELSE
    PRINT 'IX_RC_RELATEDPARTY_ClientCode_ZID already present';
GO
