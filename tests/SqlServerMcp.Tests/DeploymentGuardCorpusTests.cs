using System.Globalization;
using System.Text.Json;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class DeploymentGuardCorpusTests
{
    private const string Modules = "PROCEDURE|FUNCTION|VIEW|TRIGGER|TYPE";
    private const string All = Modules + "|CREATE TABLE|ALTER TABLE|MANAGE INDEX|DROP INDEX";
    private const string Index = "CREATE INDEX IX ON dbo.T(Id)";
    private const string Property = "EXEC sys.sp_addextendedproperty N'Note', 1, N'SCHEMA', N'dbo', ";

    private sealed record Example(string Id, string Sql, string Expected,
        string Grants = All, string Schemas = "dbo");

    // Snapshots from 7ca41b9 with compiled V4 profiles. Statement, target and diagnostic order are significant.
    // B<batch>@<start line>[start..end] uses UTF-16 offsets in Sql.
    private static readonly Example[] Corpus =
    [
        new("empty", " \t\n ",
            "SQL_PARSE_FAILED: T-SQL deployment script is required."),
        new("comments", "-- only\n/* note */\nGO\n",
            "deployment_ast_guard[0]: Line 1, Column 1: Script contains no executable T-SQL batches."),
        new("semicolons", ";;;\nGO\n;;;",
            "deployment_ast_guard[0]: Line 1, Column 1: Script contains no executable T-SQL batches."),
        new("syntax", "\n  CREATE TABLE dbo.T (Id int,\n);\nGO\n  CREATE VIEW dbo.V AS SELECT ;",
            "parse: Line 5, Column 31: Incorrect syntax near ';'."),
        new("repeat", "SET ANSI_NULLS ON;\r\nGO 2",
            "parse: Line 2, Column 4: Incorrect syntax near '2'."),
        new("trailing-token", "SET NOCOUNT ON;\nGO SET ANSI_NULLS ON;\n",
            "deployment_ast_guard[2]: Line 2, Column 4: Batch repeat count or trailing token 'SET' after GO is not allowed.; " +
                "Line 2, Column 8: Batch repeat count or trailing token 'ANSI_NULLS' after GO is not allowed.; " +
                "Line 2, Column 19: Batch repeat count or trailing token 'ON' after GO is not allowed.; " +
                "Line 2, Column 21: Batch repeat count or trailing token ';' after GO is not allowed."),
        new("leading-go", "GO\nGO\n-- keep\nSET NOCOUNT ON;\nGO\nGO\n",
            "B1@3[6..29] SET NoCount ON"),
        new("go-and-comments", "/* intro */\r\nSET ANSI_NULLS ON;\r\n  go -- split\r\n\r\n-- 标题\r\nCREATE VIEW dbo.V AS SELECT 'GO' AS Id;\r\nGO\r\n",
            "B1@1[0..31] SET AnsiNulls ON | " +
                "B2@4[48..96] CREATE VIEW View:dbo.V | ANSI_NULLS | modules=View:dbo.V"),
        new("multi-line", "CREATE VIEW dbo.V AS SELECT N'one\nGO\ntwo' AS Id;\nGO\n/*\nGO\n*/\nEXEC sp_refreshview 'dbo.V';",
            "B1@1[0..48] CREATE VIEW View:dbo.V | " +
                "B2@5[52..89] EXEC sp_refreshview View:dbo.V | modules=View:dbo.V"),
        new("empty-segments", "-- pre\nGO\nSET NOCOUNT ON;\nGO\n; /* skip */ ;\nGO\nSET ANSI_NULLS ON;\nGO\n-- tail",
            "B1@3[10..25] SET NoCount ON | " +
                "B2@7[47..65] SET AnsiNulls ON | ANSI_NULLS"),
        new("indentation", "  SET NOCOUNT ON;  \n\tGO /* batch */\n  -- note\n  SET ANSI_NULLS ON;  ",
            "B1@1[0..19] SET NoCount ON | " +
                "B2@3[36..68] SET AnsiNulls ON | ANSI_NULLS"),
        new("quoted-identifier", "CREATE TABLE \"dbo\".\"order details\" (\"select\" int);",
            "B1@1[0..50] CREATE TABLE Table:dbo.order details | tables=Table:dbo.order details"),
        new("set-options", "SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;\nGO\nSET NOCOUNT ON;",
            "B1@1[0..44] SET AnsiNulls ON, SET QuotedIdentifier ON | " +
                "B2@3[48..63] SET NoCount ON | ANSI_NULLS | QUOTED_IDENTIFIER"),
        new("set-combined", "SET ANSI_NULLS, QUOTED_IDENTIFIER, NOCOUNT ON;",
            "B1@1[0..46] SET QuotedIdentifier, NoCount, AnsiNulls ON | ANSI_NULLS | QUOTED_IDENTIFIER"),
        new("set-off", "SET ANSI_NULLS OFF;\n SET NOCOUNT OFF;\n  SET QUOTED_IDENTIFIER OFF;",
            "deployment_ast_guard[1]: Line 1, Column 1: SET AnsiNulls OFF is rejected because modules compiled with OFF fail at runtime (SQL Error 1934) on tables with filtered indexes, indexed views, or computed columns.; " +
                "Line 2, Column 2: SET NoCount OFF is not allowed; only SET NOCOUNT ON is permitted.; " +
                "Line 3, Column 3: SET QuotedIdentifier OFF is rejected because modules compiled with OFF fail at runtime (SQL Error 1934) on tables with filtered indexes, indexed views, or computed columns."),
        new("set-rejected", "SET XACT_ABORT ON; SET ARITHABORT ON;",
            "deployment_ast_guard[1]: Line 1, Column 1: Top-level SET option 'XactAbort' is not allowed; only SET ANSI_NULLS ON, SET QUOTED_IDENTIFIER ON, and SET NOCOUNT ON are permitted.; " +
                "Line 1, Column 20: Top-level SET option 'ArithAbort' is not allowed; only SET ANSI_NULLS ON, SET QUOTED_IDENTIFIER ON, and SET NOCOUNT ON are permitted."),
        new("max-batches", string.Join("\nGO\n", Enumerable.Repeat("SET NOCOUNT ON;", 50)),
            string.Join(" | ", Enumerable.Range(0, 50).Select(i =>
                $"B{i + 1}@{i * 2 + 1}[{i * 19}..{i * 19 + 15}] SET NoCount ON"))),
        new("too-many-batches", string.Join("\nGO\n", Enumerable.Repeat("SET NOCOUNT ON;", 51)),
            "deployment_ast_guard[51]: Line 1, Column 1: Batch count 51 exceeds the allowed limit of 50."),
        new("max-statements", string.Concat(Enumerable.Repeat("SET NOCOUNT ON;", 200)),
            "B1@1[0..3000] " + string.Join(", ", Enumerable.Repeat("SET NoCount ON", 200))),
        new("too-many-statements", string.Concat(Enumerable.Repeat("SET NOCOUNT ON;", 201)),
            "deployment_ast_guard[1]: Line 1, Column 1: Top-level statement count 201 is outside the allowed range 1..200."),

        new("procedure", "CREATE PROCEDURE dbo.P AS BEGIN SET NOCOUNT ON; DELETE dbo.T; EXEC dbo.Run; END;",
            "B1@1[0..80] CREATE PROCEDURE Procedure:dbo.P | modules=Procedure:dbo.P", "PROCEDURE"),
        new("alter-procedure", "ALTER PROCEDURE dbo.P AS SELECT 1;",
            "B1@1[0..34] ALTER PROCEDURE Procedure:dbo.P | modules=Procedure:dbo.P"),
        new("numbered", "CREATE PROCEDURE dbo.P;2 AS SELECT 1;",
            "deployment_ast_guard[1]: Line 1, Column 1: Numbered stored procedures are not allowed."),
        new("replication", "CREATE PROCEDURE dbo.P FOR REPLICATION AS SELECT 1;",
            "deployment_ast_guard[1]: Line 1, Column 1: FOR REPLICATION procedures are not allowed."),
        new("external-procedure", "CREATE PROCEDURE dbo.P AS EXTERNAL NAME A.B.C;",
            "deployment_ast_guard[1]: Line 1, Column 1: CLR EXTERNAL NAME procedures are not allowed."),
        new("external-function", "CREATE FUNCTION dbo.F() RETURNS int AS EXTERNAL NAME A.B.C;",
            "deployment_ast_guard[1]: Line 1, Column 1: CLR EXTERNAL NAME functions are not allowed."),
        new("external-trigger", "CREATE TRIGGER dbo.Tr ON dbo.T AFTER INSERT AS EXTERNAL NAME A.B.C;",
            "deployment_ast_guard[1]: Line 1, Column 1: CLR EXTERNAL NAME triggers are not allowed."),
        new("database-trigger", "CREATE TRIGGER Tr ON DATABASE FOR DROP_TABLE AS SELECT 1;",
            "deployment_ast_guard[1]: Line 1, Column 1: Database-level or server-level DDL triggers are not allowed; only table/view DML triggers are permitted."),
        new("drop-database-trigger", "DROP TRIGGER Tr ON DATABASE;",
            "deployment_ast_guard[1]: Line 1, Column 1: Database-level or server-level DDL triggers are not allowed."),
        new("trigger-targets", "CREATE TRIGGER bad.Tr ON other.T FOR INSERT AS SELECT 1;",
            "deployment_ast_guard[1]: Line 1, Column 26: Target schema 'other' is not in deployment.allowedSchemas (dbo).; " +
                "Line 1, Column 16: Target schema 'bad' is not in deployment.allowedSchemas (dbo)."),
        new("module-batch", "CREATE VIEW dbo.V AS SELECT 1 AS Id; SET NOCOUNT ON;",
            "parse: Line 1, Column 38: Incorrect syntax near 'SET'."),
        new("module-kinds", "CREATE FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1; END;\nGO\nALTER VIEW dbo.V AS SELECT 1 AS Id;\nGO\nALTER TRIGGER dbo.Tr ON dbo.T AFTER INSERT AS SELECT 1;",
            "B1@1[0..59] CREATE FUNCTION Function:dbo.F | " +
                "B2@3[63..98] ALTER VIEW View:dbo.V | " +
                "B3@5[102..157] ALTER TRIGGER Trigger:dbo.Tr | modules=Function:dbo.F,View:dbo.V,Trigger:dbo.Tr"),
        new("pair-case", "DROP PROC IF EXISTS dbo.Sample;\nGO\nCREATE OR ALTER PROCEDURE dbo.sample AS SELECT 1;",
            "B1@1[0..31] DROP PROCEDURE Procedure:dbo.Sample | " +
                "B2@3[35..84] CREATE OR ALTER PROCEDURE Procedure:dbo.sample | modules=Procedure:dbo.Sample"),
        new("pair-function", "DROP FUNCTION IF EXISTS dbo.F;\nGO\nCREATE OR ALTER FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1; END;",
            "B1@1[0..30] DROP FUNCTION Function:dbo.F | " +
                "B2@3[34..102] CREATE OR ALTER FUNCTION Function:dbo.F | modules=Function:dbo.F"),
        new("pair-view", "IF OBJECT_ID('dbo.V') IS NOT NULL DROP VIEW dbo.V;\nGO\nCREATE VIEW dbo.V AS SELECT 1 AS Id;\nGO\nEXEC sys.sp_refreshview N'[dbo].[v]';",
            "B1@1[0..50] DROP VIEW View:dbo.V | " +
                "B2@3[54..90] CREATE VIEW View:dbo.V | " +
                "B3@5[94..131] EXEC sp_refreshview View:dbo.v | modules=View:dbo.V"),
        new("pair-trigger", "DROP TRIGGER IF EXISTS dbo.Tr;\nGO\nCREATE OR ALTER TRIGGER dbo.Tr ON dbo.T AFTER INSERT AS SELECT 1;",
            "B1@1[0..30] DROP TRIGGER Trigger:dbo.Tr | " +
                "B2@3[34..99] CREATE OR ALTER TRIGGER Trigger:dbo.Tr | modules=Trigger:dbo.Tr"),
        new("pair-type", "IF TYPE_ID('dbo.L') IS NOT NULL DROP TYPE dbo.L;\nGO\nCREATE TYPE dbo.L AS TABLE (Id int);",
            "B1@1[0..48] DROP TYPE UserTableType:dbo.L | " +
                "B2@3[52..88] CREATE TYPE AS TABLE UserTableType:dbo.L | types=UserTableType:dbo.L"),
        new("same-batch-type", "DROP TYPE IF EXISTS dbo.L; CREATE TYPE dbo.L AS TABLE (Id int);",
            "B1@1[0..63] DROP TYPE, CREATE TYPE AS TABLE UserTableType:dbo.L | types=UserTableType:dbo.L"),
        new("drop-after-create", "CREATE VIEW dbo.V AS SELECT 1 AS Id;\nGO\n  DROP VIEW IF EXISTS dbo.V;",
            "deployment_ast_guard[2]: Line 3, Column 3: Unpaired DROP VIEW 'dbo.V' is not allowed; a DROP is permitted only when the exact same VIEW is recreated unconditionally in a subsequent batch of the same script."),
        new("different-kind", "DROP PROCEDURE IF EXISTS dbo.V;\nGO\nCREATE VIEW dbo.V AS SELECT 1 AS Id;",
            "deployment_ast_guard[2]: Line 1, Column 1: Unpaired DROP PROCEDURE 'dbo.V' is not allowed; a DROP is permitted only when the exact same PROCEDURE is recreated unconditionally in a subsequent batch of the same script."),
        new("different-name", "DROP TYPE IF EXISTS dbo.L;\nGO\nCREATE TYPE dbo.M AS TABLE (Id int);",
            "deployment_ast_guard[2]: Line 1, Column 1: Unpaired DROP TYPE 'dbo.L' is not allowed; a DROP is permitted only when the exact same TYPE is recreated unconditionally in a subsequent batch of the same script."),
        new("different-schema", "DROP TYPE IF EXISTS dbo.L;\nGO\nCREATE TYPE app.L AS TABLE (Id int);",
            "deployment_ast_guard[2]: Line 1, Column 1: Unpaired DROP TYPE 'dbo.L' is not allowed; a DROP is permitted only when the exact same TYPE is recreated unconditionally in a subsequent batch of the same script.", Schemas: "dbo|app"),
        new("alter-not-recreate", "DROP PROC IF EXISTS dbo.P;\nGO\nALTER PROC dbo.P AS SELECT 1;",
            "deployment_ast_guard[2]: Line 1, Column 1: Unpaired DROP PROCEDURE 'dbo.P' is not allowed; a DROP is permitted only when the exact same PROCEDURE is recreated unconditionally in a subsequent batch of the same script."),
        new("unconditional-drops", "DROP VIEW dbo.V;\nDROP TYPE dbo.L;",
            "deployment_ast_guard[1]: Line 1, Column 1: DROP VIEW must use IF EXISTS or an IF OBJECT_ID(...) IS NOT NULL guard so deployment remains idempotent when the target does not yet exist.; " +
                "Line 2, Column 1: DROP TYPE must use IF EXISTS or an IF EXISTS(SELECT ... FROM sys.types ...) / IF TYPE_ID(...) IS NOT NULL guard."),
        new("multiple-objects", "DROP VIEW IF EXISTS dbo.V, dbo.W;",
            "deployment_ast_guard[1]: Line 1, Column 1: DROP VIEW must target exactly one object per statement."),
        new("ordered-errors", "\n  DROP PROC IF EXISTS dbo.P;\nGO\n  DROP TABLE dbo.T;\n  DROP TYPE IF EXISTS dbo.L;\nGO\n TRUNCATE TABLE dbo.T;",
            "deployment_ast_guard[3]: Line 4, Column 3: Top-level DROP TABLE is strictly forbidden to prevent persistent table data loss.; " +
                "Line 7, Column 2: Top-level TRUNCATE TABLE is strictly forbidden.; " +
                "Line 2, Column 3: Unpaired DROP PROCEDURE 'dbo.P' is not allowed; a DROP is permitted only when the exact same PROCEDURE is recreated unconditionally in a subsequent batch of the same script.; " +
                "Line 5, Column 3: Unpaired DROP TYPE 'dbo.L' is not allowed; a DROP is permitted only when the exact same TYPE is recreated unconditionally in a subsequent batch of the same script."),
        new("paired-block", "IF OBJECT_ID('dbo.P') IS NOT NULL BEGIN DROP PROC dbo.P; DROP TYPE dbo.L; END;\nGO\nCREATE TYPE dbo.L AS TABLE (Id int);\nGO\nCREATE PROC dbo.P AS SELECT 1;",
            "B1@1[0..78] DROP PROCEDURE, DROP TYPE Procedure:dbo.P,UserTableType:dbo.L | " +
                "B2@3[82..118] CREATE TYPE AS TABLE UserTableType:dbo.L | " +
                "B3@5[122..152] CREATE PROCEDURE Procedure:dbo.P | modules=Procedure:dbo.P | types=UserTableType:dbo.L"),

        new("table", "CREATE TABLE dbo.T (Id int, Label nvarchar(20), CONSTRAINT PK_T PRIMARY KEY (Id));",
            "B1@1[0..82] CREATE TABLE Table:dbo.T | tables=Table:dbo.T"),
        new("filetable", "CREATE TABLE dbo.T AS FILETABLE;",
            "deployment_ast_guard[1]: Line 1, Column 1: FILETABLE and CREATE TABLE AS SELECT are not allowed."),
        new("alter", "ALTER TABLE dbo.T ADD Label int; ALTER TABLE dbo.t ALTER COLUMN Label bigint; ALTER TABLE dbo.T CHECK CONSTRAINT ALL; ALTER TABLE dbo.T DROP CONSTRAINT CK_T;",
            "B1@1[0..157] ALTER TABLE ADD, ALTER TABLE ALTER COLUMN, ALTER TABLE CONSTRAINT, ALTER TABLE DROP CONSTRAINT Table:dbo.T | tables=Table:dbo.T"),
        new("drop-column", "ALTER TABLE dbo.T\n DROP COLUMN Label;",
            "deployment_ast_guard[1]: Line 2, Column 14: ALTER TABLE ... DROP COLUMN is forbidden to prevent column data loss; only explicit DROP CONSTRAINT is permitted."),
        new("ambiguous-drop", "ALTER TABLE dbo.T DROP CK_T;",
            "deployment_ast_guard[1]: Line 1, Column 24: ALTER TABLE ... DROP NOTSPECIFIED is forbidden to prevent column data loss; only explicit DROP CONSTRAINT is permitted."),
        new("switch", "ALTER TABLE dbo.T SWITCH TO dbo.T2;",
            "deployment_ast_guard[1]: Line 1, Column 1: AlterTableSwitchStatement is not allowed; destructive or partition-switching ALTER TABLE operations are blocked."),
        new("foreign-keys", "CREATE TABLE dbo.T (Id int REFERENCES X.dbo.P(Id),\n FOREIGN KEY (Id) REFERENCES Y.dbo.P(Id));",
            "deployment_ast_guard[1]: Line 2, Column 2: Cross-database foreign key references are not allowed.; " +
                "Line 1, Column 28: Cross-database foreign key references are not allowed."),
        new("foreign-key-add", "ALTER TABLE dbo.T ADD CONSTRAINT F FOREIGN KEY (Id) REFERENCES X.dbo.P(Id);",
            "deployment_ast_guard[1]: Line 1, Column 23: Cross-database foreign key references are not allowed."),
        new("index-targets", Index + "; ALTER INDEX ALL ON dbo.T REBUILD; DROP INDEX IX ON dbo.t, IX ON dbo.U;",
            "B1@1[0..100] CREATE INDEX, ALTER INDEX, DROP INDEX Index:dbo.T.IX,Index:dbo.T.ALL,Index:dbo.U.IX | tables=Table:dbo.T,Table:dbo.U"),
        new("old-drop-index", "DROP INDEX dbo.T.IX;",
            "deployment_ast_guard[1]: Line 1, Column 12: Use standard DROP INDEX <index_name> ON <schema.table> syntax."),
        new("disabled", "CREATE TABLE dbo.T (Id int); ALTER TABLE dbo.T ADD Label int; " + Index + "; ALTER INDEX IX ON dbo.T REBUILD; DROP INDEX IX ON dbo.T;",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks CREATE TABLE.; " +
                "Line 1, Column 30: Deployment profile lacks ALTER TABLE.; " +
                "Line 1, Column 63: Deployment profile lacks MANAGE INDEX.; " +
                "Line 1, Column 93: Deployment profile lacks MANAGE INDEX.; " +
                "Line 1, Column 126: Deployment profile lacks DROP INDEX.", Modules),
        new("schema-required", "CREATE TABLE T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 1: Use an explicit schema.object deployment target."),
        new("schema-case", "CREATE TABLE DBO.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 14: Target schema 'DBO' is not in deployment.allowedSchemas (dbo)."),
        new("schema-fallback", "CREATE TABLE T (Id int); EXEC sp_refreshview 'V';",
            "deployment_ast_guard[1]: Line 1, Column 1: Use an explicit schema.object deployment target.; " +
                "Line 1, Column 26: Object literal for sp_refreshview must be schema.view with no empty parts.", Schemas: "app|sales"),
        new("schema-dbo", "CREATE TABLE T (Id int); EXEC sp_refreshview 'V';",
            "deployment_ast_guard[1]: Line 1, Column 1: Use an explicit schema.object deployment target.; " +
                "Line 1, Column 26: Object literal for sp_refreshview must be schema.view with no empty parts.", Schemas: "app|DBO"),
        new("legacy-case", "CREATE TABLE DBO.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 14: Target schema 'DBO' is not in deployment.allowedSchemas (dbo).", "CREATE TABLE"),
        new("temp", "CREATE TABLE #T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 1: Use an explicit schema.object deployment target."),
        new("qualified", "CREATE TABLE X.dbo.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 14: Cross-database or server-qualified target 'X.dbo.T' is not allowed; use schema.object and specify target 'database' explicitly."),
        new("dml", "USE Sample; INSERT dbo.T VALUES (1);\nUPDATE dbo.T SET Id=2; DELETE dbo.T; GRANT SELECT ON dbo.T TO public;",
            "deployment_ast_guard[1]: Line 1, Column 1: Top-level UseStatement is not allowed in controlled DDL deployment.; " +
                "Line 1, Column 13: Top-level InsertStatement is not allowed in controlled DDL deployment.; " +
                "Line 2, Column 1: Top-level UpdateStatement is not allowed in controlled DDL deployment.; " +
                "Line 2, Column 24: Top-level DeleteStatement is not allowed in controlled DDL deployment.; " +
                "Line 2, Column 38: Top-level GrantStatement is not allowed in controlled DDL deployment."),

        new("missing-module", "CREATE OR ALTER VIEW bad.V AS SELECT 1 AS Id;",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks VIEW.", "PROCEDURE"),
        new("missing-pair", "DROP PROC IF EXISTS dbo.P;\nGO\nCREATE PROC dbo.P AS SELECT 1;",
            "deployment_ast_guard[2]: Line 1, Column 1: Deployment profile lacks PROCEDURE.; " +
                "Line 3, Column 1: Deployment profile lacks PROCEDURE.", "VIEW"),
        new("missing-kind", "CREATE FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1; END;\nGO\nCREATE TYPE dbo.L AS TABLE (Id int);",
            "deployment_ast_guard[2]: Line 1, Column 1: Deployment profile lacks FUNCTION.; " +
                "Line 3, Column 1: Deployment profile lacks TYPE.", "VIEW"),
        new("missing-create", "CREATE TABLE bad.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks CREATE TABLE.", "VIEW"),
        new("missing-alter", "ALTER TABLE dbo.T DROP COLUMN Label;",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks ALTER TABLE.", "CREATE TABLE"),
        new("missing-index", Index + " WITH (DROP_EXISTING=ON);",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks MANAGE INDEX, DROP INDEX.", "VIEW"),
        new("replace-index", Index + " WITH (DROP_EXISTING=ON);",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks DROP INDEX.", "MANAGE INDEX"),
        new("new-index", Index + " WITH (DROP_EXISTING=OFF);",
            "B1@1[0..54] CREATE INDEX Index:dbo.T.IX | tables=Table:dbo.T", "MANAGE INDEX"),
        new("disable-index", "ALTER INDEX ALL ON dbo.T DISABLE;",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks MANAGE INDEX.", "DROP INDEX"),
        new("drop-index", "DROP INDEX IX ON dbo.T;",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks DROP INDEX.", "MANAGE INDEX"),
        new("enable-trigger", "ALTER TABLE dbo.T ENABLE TRIGGER Tr;",
            "B1@1[0..36] ALTER TABLE TRIGGER Table:dbo.T | tables=Table:dbo.T", "ALTER TABLE|TRIGGER"),
        new("disable-trigger", "ALTER TABLE dbo.T DISABLE TRIGGER Tr;",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks TRIGGER.", "ALTER TABLE"),
        new("nested-grants", "SET NOCOUNT ON;\r\nGO\r\nIF OBJECT_ID('dbo.T') IS NOT NULL\r\nBEGIN\r\n  ALTER TABLE dbo.T ADD Id int;\r\n  CREATE INDEX IX ON dbo.T(Id);\r\nEND;",
            "deployment_ast_guard[2]: Line 5, Column 3: Deployment profile lacks ALTER TABLE.; " +
                "Line 6, Column 3: Deployment profile lacks MANAGE INDEX.", "CREATE TABLE"),

        new("catalogs", "IF EXISTS (SELECT 1 FROM sys.objects) CREATE TABLE dbo.T (Id int); IF EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.TABLES) ALTER TABLE dbo.T ADD Note int; IF EXISTS (SELECT 1 FROM sysobjects) CREATE INDEX IX ON dbo.T(Id);",
            "B1@1[0..217] CREATE TABLE, ALTER TABLE ADD, CREATE INDEX Table:dbo.T,Index:dbo.T.IX | tables=Table:dbo.T"),
        new("catalog-function", "IF COL_LENGTH('dbo.T', 'Id') IS NULL ALTER TABLE dbo.T ADD Id int;",
            "B1@1[0..66] ALTER TABLE ADD Table:dbo.T | tables=Table:dbo.T"),
        new("if-else", "IF 1=1 DROP TABLE dbo.T; ELSE TRUNCATE TABLE dbo.T;",
            "deployment_ast_guard[1]: Line 1, Column 31: Top-level IF ... ELSE branching is not allowed; use simple idempotent IF guards without ELSE."),
        new("if-nested", "IF 1=1 BEGIN SET NOCOUNT ON; IF 1=1 DROP TABLE dbo.T; END;",
            "deployment_ast_guard[1]: Line 1, Column 14: Top-level PredicateSetStatement is not allowed in controlled DDL deployment.; " +
                "Line 1, Column 30: Top-level IfStatement is not allowed in controlled DDL deployment."),
        new("if-type", "IF 1=1 CREATE TYPE dbo.L AS TABLE (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 8: CreateTypeTableStatement must be a top-level statement in its own batch, not nested inside IF."),
        new("if-business", "IF EXISTS (SELECT 1 FROM dbo.T)\n  DROP TABLE dbo.T;",
            "deployment_ast_guard[1]: Line 1, Column 26: Top-level IF predicate may query only sys.* or INFORMATION_SCHEMA.* metadata views, not 'T'.; " +
                "Line 2, Column 3: Top-level DROP TABLE is strictly forbidden to prevent persistent table data loss."),
        new("if-remote", "IF EXISTS (SELECT 1 FROM X.sys.tables) CREATE TABLE dbo.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 26: Cross-database table references are not allowed inside top-level IF guard predicates."),
        new("if-literal", "IF OBJECT_ID('X.dbo.T') IS NULL OR TYPE_ID('X..L') IS NULL CREATE TABLE dbo.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 14: Cross-database metadata lookup 'X.dbo.T' is not allowed inside top-level IF guard predicates.; " +
                "Line 1, Column 44: Cross-database metadata lookup 'X..L' is not allowed inside top-level IF guard predicates."),
        new("if-functions", "IF dbo.F()=1 OR GETDATE() IS NULL CREATE TABLE dbo.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 4: User-defined scalar function call 'F' is not allowed inside top-level IF guard predicates.; " +
                "Line 1, Column 17: Function 'GETDATE' is not allowed inside top-level IF guard predicates."),
        new("if-table-function", "IF EXISTS (SELECT 1 FROM dbo.F()) CREATE TABLE dbo.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 26: User-defined table-valued functions are not allowed inside top-level IF guard predicates."),
        new("if-openquery", "IF EXISTS (SELECT 1 FROM OPENQUERY(OtherServer, 'SELECT 1')) CREATE TABLE dbo.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 26: OPENQUERY is not allowed in top-level IF predicates."),
        new("if-sequence", "IF NEXT VALUE FOR dbo.S > 0 CREATE TABLE dbo.T (Id int);",
            "deployment_ast_guard[1]: Line 1, Column 4: NEXT VALUE FOR is not allowed in top-level IF predicates."),

        new("exec-dynamic", "EXEC(N'SELECT 1');",
            "deployment_ast_guard[1]: Line 1, Column 1: Top-level EXEC / dynamic SQL is forbidden; only literal calls to sys.sp_refreshview and sys.sp_addextendedproperty / sp_updateextendedproperty / sp_dropextendedproperty are permitted."),
        new("exec-names", "EXEC dbo.P; EXEC sys.sp_other; EXEC X.sys.sp_refreshview 'dbo.V';",
            "deployment_ast_guard[1]: Line 1, Column 1: Top-level EXEC 'dbo.P' is forbidden; business stored procedures cannot be executed by the deployment tool.; " +
                "Line 1, Column 13: Top-level EXEC 'sp_other' is forbidden; only sys.sp_refreshview and sys.sp_addextendedproperty / sp_updateextendedproperty / sp_dropextendedproperty are allowed.; " +
                "Line 1, Column 32: Cross-database or server-qualified EXEC is forbidden."),
        new("refresh", "EXEC sys.sp_refreshview N' [dbo] . [V] ';",
            "B1@1[0..41] EXEC sp_refreshview View:dbo.V | modules=View:dbo.V", "VIEW"),
        new("refresh-grant", "EXEC sp_refreshview 'dbo.V';",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks VIEW.", "PROCEDURE"),
        new("refresh-invalid", "EXEC sp_refreshview 'V'; EXEC sp_refreshview 'dbo..V'; EXEC sp_refreshview 'app.V';",
            "deployment_ast_guard[1]: Line 1, Column 1: Object literal for sp_refreshview must be schema.view with no empty parts.; " +
                "Line 1, Column 26: Object literal for sp_refreshview must be schema.view with no empty parts.; " +
                "Line 1, Column 56: Target schema 'app' is not in deployment.allowedSchemas.", "PROCEDURE"),
        new("refresh-args", "EXEC sp_refreshview 5; EXEC sys.sp_refreshview @name=@v;",
            "deployment_ast_guard[1]: Line 1, Column 1: sp_refreshview requires exactly one string literal view name.; " +
                "Line 1, Column 48: Parameters to 'sp_refreshview' must be compile-time literals without OUTPUT."),
        new("property-index", Property + "N'TABLE', N'T', N'index  ', N'IX';",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks MANAGE INDEX.", "ALTER TABLE"),
        new("property-column", Property + "N'TABLE', N'T', N'COLUMN', N'Id';",
            "B1@1[0..96] EXEC sp_addextendedproperty", "ALTER TABLE"),
        new("property-trigger", "EXEC sys.sp_dropextendedproperty N'N', N'SCHEMA', N'dbo', @level2name=N'Tr', @level1name=N'V', @level2type=N'TRIGGER ', @level1type=N'VIEW';",
            "deployment_ast_guard[1]: Line 1, Column 1: Deployment profile lacks TRIGGER.", "VIEW"),
        new("property-parameter", "EXEC sys.sp_updateextendedproperty N'Note', NULL, N'SCHEMA', N'dbo', N'FUNCTION', N'F', N'PARAMETER', N'@Id';",
            "B1@1[0..109] EXEC sp_updateextendedproperty", "FUNCTION"),
        new("property-default", Property + "N'VIEW', N'V', @level2type=NULL, @level2name=DEFAULT;",
            "B1@1[0..116] EXEC sp_addextendedproperty", "VIEW"),
        new("property-type", Property + "N'TYPE', N'L';",
            "B1@1[0..77] EXEC sp_addextendedproperty", "TYPE"),
        new("property-invalid", Property + "N'PROCEDURE', N'P', N'COLUMN', N'Id';",
            "deployment_ast_guard[1]: Line 1, Column 1: Extended properties require valid literal arguments, a permitted schema and a supported object hierarchy."),
        new("property-duplicate", Property + "N'VIEW', N'V', @level1type=N'VIEW';",
            "deployment_ast_guard[1]: Line 1, Column 1: Extended properties require valid literal arguments, a permitted schema and a supported object hierarchy."),
        new("property-nonliteral", Property + "N'TABLE', @name;",
            "deployment_ast_guard[1]: Line 1, Column 74: Parameters to 'sp_addextendedproperty' must be compile-time literals without OUTPUT."),
    ];

    public static IEnumerable<object[]> Ids => Corpus.Select(item => new object[] { item.Id });

    [Fact]
    public void SchemaAuthorizationPreservesCaseWhileDiagnosticsGroupCaseVariants()
    {
        var guard = new DdlDeploymentSqlGuard(TestTarget.Create("Corpus", profile: new()
        {
            Permissions = ["CREATE TABLE"],
            AllowedSchemas = ["dbo", "DBO", "app"]
        }));
        Assert.Equal("B1@1[0..28] CREATE TABLE Table:dbo.T | tables=Table:dbo.T",
            Observe(guard, "CREATE TABLE dbo.T (Id int);"));
        Assert.Equal("B1@1[0..28] CREATE TABLE Table:DBO.T | tables=Table:DBO.T",
            Observe(guard, "CREATE TABLE DBO.T (Id int);"));
        Assert.Equal("deployment_ast_guard[1]: Line 1, Column 14: Target schema 'Dbo' is not in deployment.allowedSchemas (dbo, app).",
            Observe(guard, "CREATE TABLE Dbo.T (Id int);"));
    }

    [Fact]
    public void ExplicitSchemaStillRejectsTemporaryDeploymentTargets()
    {
        var guard = new DdlDeploymentSqlGuard(TestTarget.Create("Corpus", profile: new()
        {
            Permissions = ["CREATE TABLE"]
        }));
        Assert.Equal("deployment_ast_guard[1]: Line 1, Column 14: Top-level temporary object '#T' is not allowed in deploy_tsql_script.",
            Observe(guard, "CREATE TABLE dbo.#T (Id int);"));
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void MatchesOriginalDeploymentDecision(string id)
    {
        var item = Corpus.Single(c => c.Id == id);
        var guard = new DdlDeploymentSqlGuard(TestTarget.Create("Corpus", profile: new()
        {
            Permissions = item.Grants.Split('|'),
            AllowedSchemas = item.Schemas.Split('|')
        }));

        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            // ScriptDom localizes syntax errors.
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            Assert.Equal(item.Expected, Observe(guard, item.Sql));
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    private static string Observe(DdlDeploymentSqlGuard guard, string sql)
    {
        DdlDeploymentPlan plan;
        try
        {
            plan = guard.ValidateAndBuildPlan(sql);
        }
        catch (SqlMcpException error)
        {
            return Diagnostic(error);
        }

        static string Targets(DdlTargetIdentity[] targets) =>
            string.Join(",", targets.Select(t => $"{t.Kind}:{t.QualifiedName}"));

        // A range identifies the exact original SQL, including whitespace and comments.
        var parts = new List<string>();
        var offset = 0;
        foreach (var batch in plan.Batches)
        {
            var start = sql.IndexOf(batch.SqlText, offset, StringComparison.Ordinal);
            Assert.True(start >= 0 && batch.SqlText.Length > 0);
            offset = start + batch.SqlText.Length;
            var kinds = string.Join(", ", batch.StatementKinds);
            var targets = batch.TouchedTargets.Length == 0 ? "" : " " + Targets(batch.TouchedTargets);
            parts.Add($"B{batch.BatchIndex}@{batch.StartLine}[{start}..{offset}] {kinds}{targets}");
        }

        if (plan.HasExplicitAnsiNullsOn) parts.Add("ANSI_NULLS");
        if (plan.HasExplicitQuotedIdentifierOn) parts.Add("QUOTED_IDENTIFIER");
        if (plan.ModulesToSnapshot.Length != 0) parts.Add("modules=" + Targets(plan.ModulesToSnapshot));
        if (plan.TableTypesToSnapshot.Length != 0) parts.Add("types=" + Targets(plan.TableTypesToSnapshot));
        if (plan.TablesToSnapshot.Length != 0) parts.Add("tables=" + Targets(plan.TablesToSnapshot));
        return string.Join(" | ", parts);
    }

    private static string Diagnostic(SqlMcpException error)
    {
        Assert.Null(error.SqlErrorNumber);
        Assert.Empty(error.Suggestions);
        if (error.ErrorDetails is null)
        {
            Assert.Null(error.Hint);
            Assert.Null(error.Detail);
            Assert.Null(error.LineNumber);
            return $"{error.ErrorCode}: {error.Message}";
        }

        var details = JsonSerializer.SerializeToElement(error.ErrorDetails);
        var stage = details.GetProperty("stage").GetString();
        var reasons = details.GetProperty("reasons").EnumerateArray().ToArray();
        var parse = error.ErrorCode == "SQL_PARSE_FAILED";
        var reasonKey = parse ? "Message" : "Reason";
        var summary = string.Join("; ", reasons.Select(r =>
            $"Line {r.GetProperty("Line")}, Column {r.GetProperty("Column")}: {r.GetProperty(reasonKey)}"));
        Assert.Equal(summary, error.Detail);
        if (parse)
        {
            Assert.Null(error.LineNumber);
            Assert.Equal("T-SQL deployment script failed syntax parsing.", error.Message);
            Assert.Equal("Fix syntax errors or verify file encoding before deploying.", error.Hint);
            return $"{stage}: {summary}";
        }

        Assert.Equal("DEPLOYMENT_GUARD_REJECTED", error.ErrorCode);
        Assert.Equal(reasons[0].GetProperty("Line").GetInt32(), error.LineNumber);
        Assert.Equal("T-SQL script was rejected by the controlled DDL deployment guard.", error.Message);
        Assert.Equal(Hint, error.Hint);
        return $"{stage}[{details.GetProperty("batchCount")}]: {summary}";
    }

    private const string Hint =
        "Allowed top-level statements: SET ANSI_NULLS/QUOTED_IDENTIFIER/NOCOUNT ON, " +
        "CREATE/ALTER/CREATE OR ALTER PROCEDURE/FUNCTION/VIEW/TRIGGER (table/view DML), CREATE TYPE AS TABLE, " +
        "paired IF EXISTS DROP for recreated modules/types, and (when allowAdditiveTableDdl=true) CREATE TABLE, " +
        "non-destructive ALTER TABLE (no DROP COLUMN), CREATE/ALTER/DROP INDEX, sp_refreshview, and sp_*extendedproperty. " +
        "Top-level DROP TABLE, TRUNCATE, DML, arbitrary EXEC, USE, GRANT/DENY/REVOKE, and three-part target names are blocked.";
}
