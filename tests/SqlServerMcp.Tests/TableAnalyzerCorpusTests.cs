using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class TableAnalyzerCorpusTests
{
    private const string Create = "CREATE TABLE dbo.T (id int);";
    private const string Property = " @name=N'MS_Description', @level0type=N'SCHEMA', @level0name=N'dbo'," +
        " @level1type=N'TABLE', @level1name=N'T', @value=";
    private const string Add = "EXEC sys.sp_addextendedproperty" + Property;
    private const string Update = "EXEC sys.sp_updateextendedproperty" + Property;
    private const string Column = ", @level2type=N'COLUMN', @level2name=N'ID';";

    // The digests come from 7ca41b9. Preserve array order, nulls, diagnostic positions and scope callbacks.
    [Theory]
    [InlineData("quoted", """CREATE TABLE "DBO"."t" ("select" int, [a]]b] nvarchar(12), c AS "select" + 1);""",
        "", "zjgrUGXKeWTMThzXI1D47kDQOCe4BNIOxk3BruC/53k=")]
    [InlineData("syntax", Create + "\nGO\nALTER TABLE dbo.T ADD ;", "syntax_error", "Zx6G9A7bj/HzM9JFCzYqkoloYg9qD9Nffld4oKax6LQ=")]
    [InlineData("sql160", "CREATE TABLE T (a int CHECK (a IS NOT DISTINCT FROM 2));", "",
        "TgdJNjVUwMVFQHmwjUNJQyhESC5+YmH2bUtMEGOE1Aw=")]
    [InlineData("sql170-rejected", "CREATE TABLE T (doc JSON NOT NULL); CREATE JSON INDEX IX ON T(doc);",
        "syntax_error", "cf2ryNHbyE13l4dyoaIoBJQrXu5ea5E1uVGTmR41Qqg=")]
    [InlineData("missing", "SELECT 'CREATE TABLE T (id int)'; CREATE TABLE other.T (id int);",
        "create_table_missing", "ULsSxe33mDJVmQMRcuCRnvNv43yFTqKYu/t64flBg8I=")]
    [InlineData("multiple", Create + "\nGO\nCREATE TABLE OtherDb.dbo.t (x bigint);",
        "multiple_create_table_statements", "YNAandQ8onWkuDgHgl56SHtaYnWfUpzxZriv8MpC+KU=")]
    [InlineData("target-selection", """
        ALTER TABLE T ADD early int;
        CREATE INDEX ignored ON dbo.T(early);
        CREATE TABLE other.T(id bigint);
        CREATE TABLE T(id int);
        ALTER TABLE other.T ADD otherCol bit;
        ALTER TABLE dbo.Elsewhere ADD unrelated int;
        ALTER TABLE DBO.t ADD late int;
        """, "", "b+nYaLTMrbwNOC6JERtEarNyOgYNpT1lt6rhifSq9PY=")]
    [InlineData("column-replay", """
        CREATE TABLE dbo.T (a int, b int, c int, d bigint NOT NULL);
        ALTER TABLE T DROP COLUMN b;
        ALTER TABLE T ADD e bit NULL;
        ALTER TABLE T ALTER COLUMN d int;
        GO
        ALTER TABLE T ALTER COLUMN c nvarchar(4) NOT NULL;
        ALTER TABLE T ALTER COLUMN d bit NULL;
        ALTER TABLE T ADD b int IDENTITY(5, 2);
        """, "", "I7Bux8UaN/2YTu+uhmMF8cwU52GmO1rvZDNUMpX68/Q=")]
    [InlineData("defaults-and-computed", """
        CREATE TABLE T (x int DEFAULT (01), y AS (x + 1) PERSISTED, z decimal);
        ALTER TABLE T ADD CONSTRAINT DF_Z DEFAULT (3.50) FOR z;
        ALTER TABLE T DROP CONSTRAINT df_z;
        ALTER TABLE T ADD CONSTRAINT DF_Fresh DEFAULT ((4)) FOR Z;
        """, "", "+Bi0j1QZag3qSnYATMNPQjQVeuglunaAcQeLQs++L7M=")]
    [InlineData("xml-types", "CREATE TABLE T (a xml, b xml(CONTENT [dbo].[XmlSchema]));", "",
        "iJNI4SE9NwgY8zDIHSrgEA/XeRHvoxOuAXVAJ4CfCXA=")]
    [InlineData("inline-elements", """
        CREATE TABLE T (
            id int CONSTRAINT P PRIMARY KEY NONCLUSTERED,
            a int CONSTRAINT U UNIQUE,
            b int CONSTRAINT F REFERENCES Parent(id) ON UPDATE CASCADE,
            c int CONSTRAINT C CHECK (c > 0),
            d int INDEX IX_D NONCLUSTERED
        );
        """, "", "p/t3qFcVT06s/kArfC1JXmn0lcofyDzKbJvKZ1x9rdU=")]
    [InlineData("composite-elements", """
        CREATE TABLE T (a int, b int, c int,
            CONSTRAINT PK PRIMARY KEY (a DESC, b ASC),
            CONSTRAINT UQ UNIQUE CLUSTERED (c, a DESC),
            CONSTRAINT CK CHECK (a IN (3, 2) AND b IS NOT NULL),
            CONSTRAINT FK FOREIGN KEY (c, b) REFERENCES sales.P(x,y) ON DELETE SET NULL ON UPDATE SET DEFAULT);
        ALTER TABLE T ADD FOREIGN KEY (a) REFERENCES P(x) ON DELETE CASCADE;
        """, "", "eMuUMxlRYp1b3HlMUQcNb8NE44OtTEFEaDo9XVO1qaU=")]
    [InlineData("index-replay", """
        CREATE TABLE T (id int, a int, b int, INDEX ix (a, b DESC), INDEX gone (id));
        CREATE INDEX stayed ON T(b DESC) INCLUDE (a, id);
        DROP INDEX ix ON dbo.T, absent ON OtherDb.dbo.U, gone ON T;
        CREATE UNIQUE NONCLUSTERED INDEX ix ON T(a DESC, id) INCLUDE(b) WHERE a IS NOT NULL;
        """, "", "BjVW5bK7qhHl0LX4IuOcaa5DjQOD5N5FFjXGguPKJ6s=")]
    [InlineData("constraint-removal", """
        CREATE TABLE T (id int CONSTRAINT PK PRIMARY KEY, x int CONSTRAINT DF DEFAULT 0,
            CONSTRAINT FK FOREIGN KEY(x) REFERENCES P(id), CONSTRAINT CK CHECK (x > 0), INDEX IX (x));
        ALTER TABLE T DROP CONSTRAINT pk, CONSTRAINT df, CONSTRAINT fk, CONSTRAINT ck;
        ALTER TABLE T DROP INDEX ix;
        DROP INDEX absent ON T;
        """, "", "xlR3mIKp76BpsBk82J3YqMHLoR0JfdEEr10OEpnpMSY=")]
    [InlineData("untyped-drop", "CREATE TABLE T(a int, b int); ALTER TABLE T DROP COLUMN a, b;",
        "drop_element_unresolved", "I2Xe88BuM9ZhkNZqS09Dk629yomfW58+I1L8c5TTom4=")]
    [InlineData("duplicates", """
        CREATE TABLE T (id int CONSTRAINT DF DEFAULT 0, ID bigint,
            CONSTRAINT df CHECK(id > 0), INDEX ix (id), INDEX IX (id));
        ALTER TABLE dbo.T ADD CONSTRAINT iX UNIQUE (id);
        EXEC sys.sp_addextendedproperty @name=N'MS_Description', @Name=N'other';
        """, "duplicate_column duplicate_constraint duplicate_index duplicate_index duplicate_parameter",
        "T+tPWJYEnfGnGbc8+HdF/KPy0zcSuXCXM6yjEd6MWrY=")]
    [InlineData("diagnostic-order", Add + "@variable;\n" + Create + "\n" +
        "ALTER TABLE T ALTER COLUMN absent int; ALTER TABLE T DROP COLUMN missing;" +
        "ALTER TABLE T DROP CONSTRAINT unknown;",
        "description_value_unresolved alter_column_missing drop_element_unresolved drop_element_unresolved",
        "gLEpgPwq0LAXEUeeR4xzJsz4Er2gsRlWLoFrlLE7bXA=")]
    [InlineData("description-replay", Add + "N'first';" + Add + "N'early'" + Column +
        Create + Update + "N'表说明';" + Update + "N'列说明'" + Column +
        "EXEC sys.sp_dropextendedproperty @name=N'MS_Description';", "", "huCwQO7pZ7AF3TUooGBQDdh8OlDBp6UjaiiXSrnY6Ig=")]
    [InlineData("description-literals", Create + Add + "42;" + Update + "3.50" + Column +
        Update + "NULL;" + Add + "@unresolved;", "description_value_unresolved",
        "xh7jznwnbp1plNJrmW5uWmcIbwA4Wy5SCvUehpoLWnI=")]
    [InlineData("description-targets", Create + "USE OtherDb;" +
        "EXEC sys.sp_addextendedproperty @name='other', @value=N'unrelated';" +
        "EXEC sys.sp_updateextendedproperty @name='MS_Description', @value='foreign'," +
        " @level0type='SCHEMA', @level0name='dbo', @level1type='TABLE', @level1name='U';" +
        "EXEC sys.sp_addextendedproperty 'MS_Description', 'positional';", "", "QmuinNKOv1vNT8Bucn9ajBa1lF0A60NoHhhAqIu8L4U=")]
    [InlineData("catalog-precedence", """
        USE FirstDb;
        GO
        CREATE TABLE T (id int);
        USE SecondDb;
        ALTER TABLE [IgnoredDb]..T ADD y int;
        ALTER TABLE [ExplicitDb].dbo.T ADD x int;
        USE ThirdDb;
        CREATE INDEX IX ON T(x);
        DROP INDEX IX ON [FourthDb].[dbo].T;
        """ + Add + "N'implicit';" + "EXEC [ServerA].[DbA].sys.sp_updateextendedproperty" + Property + "N'explicit';",
        "", "/0ydROAhhOMJRgPsuM2ReLBoSmxi3FOZfz5RLRvZXGI=")]
    public void AnalysisMatchesOriginal(string id, string script, string categories, string digest)
    {
        var scope = new List<object>();
        // ScriptDom localizes syntax errors. Use the same resource culture on all test hosts.
        var saved = CultureInfo.CurrentUICulture;
        TableScriptAnalysis result;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            result = TableScriptAnalyzer.Analyze(script.ReplaceLineEndings("\n"), "dbo", "T", (target, database) =>
                scope.Add(new { database, target.StartOffset, parts = target.Identifiers.Select(i => i.Value).ToArray() }));
        }
        finally
        {
            CultureInfo.CurrentUICulture = saved;
        }

        Assert.Equal(categories, string.Join(' ', result.Diagnostics.Select(d => d.Category)));
        AssertOriginal(id, digest, new { result, scope });
    }

    [Theory]
    [InlineData("column-order", "CREATE TABLE T(a int, b int);", "CREATE TABLE T(b int, a int);",
        "column.a.changed column.b.changed", "Ird/aplggGrOTxT2I73VQ1bJ5DAw9Gc8hOpPrHYFSH4=")]
    [InlineData("column-differences",
        "CREATE TABLE T(a bigint, b int NOT NULL, c int IDENTITY, d AS a+2, e int);",
        "CREATE TABLE T(a int, b int, c int, d AS a+1, f int, g int);",
        "column.a.changed column.b.changed column.c.changed column.d.changed column.e.missing " +
        "column.f.unexpected column.g.unexpected", "hgFsHThLucrX84e6u/S885mVYqPJHKfVfNtfD2qcDFs=")]
    [InlineData("normalized",
        "CREATE TABLE T(a numeric, b AS (a + 1), c int DEFAULT (01) CHECK(c IN (2,3)));",
        "CREATE TABLE T(A decimal(18,0), B AS [a]+1.0, C int CONSTRAINT DF DEFAULT 1 CONSTRAINT CK CHECK(3=C OR C=2));",
        "", "J7glcCDImWXoYVaaPVjwMFuSgU7vXVdMEJL/VTgNggA=")]
    [InlineData("generated-names", "CREATE TABLE T(id int PRIMARY KEY, x int UNIQUE REFERENCES P(id));",
        "CREATE TABLE T(ID int CONSTRAINT PK PRIMARY KEY, X int CONSTRAINT UQ UNIQUE CONSTRAINT FK REFERENCES dbo.P(id));",
        "", "UTL8aGH/oShyJUXa1nzk4nSj/UHF8s/yxvejPyXSXZo=")]
    [InlineData("renamed",
        "CREATE TABLE T(id int CONSTRAINT p PRIMARY KEY, x int CONSTRAINT d DEFAULT 0 " +
        "CONSTRAINT c CHECK(x>=0) CONSTRAINT f REFERENCES P(id));",
        "CREATE TABLE T(id int CONSTRAINT p2 PRIMARY KEY, x int CONSTRAINT d2 DEFAULT 0 " +
        "CONSTRAINT c2 CHECK(x>=0) CONSTRAINT f2 REFERENCES P(id));",
        "column.x.changed index.p.name_changed key_constraint.p.name_changed default_constraint.d.name_changed " +
        "check_constraint.c.name_changed foreign_key.f.name_changed", "zgBdeDldDNxhzMo23py0VNP8U2YwQxg+cRBrknWPHgU=")]
    [InlineData("key-direction",
        "CREATE TABLE T(a int, b int, CONSTRAINT pk PRIMARY KEY (a, b DESC));",
        "CREATE TABLE T(a int, b int, CONSTRAINT pk PRIMARY KEY (a, b ASC));",
        "index.pk.missing_or_changed index.pk.unexpected key_constraint.pk.missing_or_changed key_constraint.pk.unexpected",
        "466Ay0KSYe43vqis/KrHvbpwhiUi3QUdHnk5lLMvB2U=")]
    [InlineData("index-options",
        "CREATE TABLE T(a int, b int, c int); CREATE INDEX IX ON T(a) INCLUDE (b,c) WHERE a>0;",
        "CREATE TABLE T(a int, b int, c int); CREATE INDEX IX ON T(a) INCLUDE (c,b) WHERE a>0;",
        "index.IX.missing_or_changed index.IX.unexpected", "RL0J5nAWzNAy8sYY5o6MFtsQvkyGEXETzo+s0LfWfuY=")]
    [InlineData("filter",
        Create + "CREATE INDEX IX ON T(id) WHERE id>0;",
        Create + "CREATE INDEX IX ON T(id) WHERE id>1;",
        "index.IX.missing_or_changed index.IX.unexpected", "kAPQXx3FcV2tghURzx/wMJjdUgOSzCW6LMY4w0Utk7U=")]
    [InlineData("anonymous-default", "CREATE TABLE T(x int DEFAULT 1);", "CREATE TABLE T(x int);",
        "column.x.changed default_constraint.X|RAW:SCALAR:NUMBER(1).missing_or_changed",
        "KMnt3ejZ2c1+mfOT5CfUfMN3Wjr/eWGm/QA0ErHsuug=")]
    [InlineData("constraint-definitions",
        "CREATE TABLE T(x int CONSTRAINT d DEFAULT 0 CONSTRAINT c CHECK(x>=0) CONSTRAINT f REFERENCES P(id));",
        "CREATE TABLE T(x int CONSTRAINT d DEFAULT 1 CONSTRAINT c CHECK(x>0) CONSTRAINT f REFERENCES P(id) ON UPDATE CASCADE);",
        "column.x.changed default_constraint.d.missing_or_changed default_constraint.d.unexpected " +
        "check_constraint.c.missing_or_changed check_constraint.c.unexpected foreign_key.f.missing_or_changed foreign_key.f.unexpected",
        "JC9Jo31WrHrRtqTNPAzNDZ6vlCWobLXBvNenedOZb9I=")]
    [InlineData("matching-order",
        "CREATE TABLE T(a int, CONSTRAINT c1 CHECK(a>0), CONSTRAINT c2 CHECK(a>0));",
        "CREATE TABLE T(a int, CONSTRAINT c2 CHECK(a>0), CONSTRAINT c1 CHECK(a>0));",
        "check_constraint.c1.name_changed check_constraint.c2.name_changed", "koMzjQIxhm+VjuOFAFolBZ3n3QwlwINCfwabszuXCX0=")]
    [InlineData("description-whitespace",
        Create + Add + "N' one\r\ntwo ';" + Add + "N' '" + Column,
        Create + Add + "N'one\ntwo';", "", "lYbWKtKh4cXpjQOMArPDsfFE6HMqXx/CNdzGpvNVeZw=")]
    [InlineData("description-changes",
        Create + Add + "N'A';" + Add + "N'B'" + Column,
        Create + Add + "N'a';" + Add + "NULL" + Column,
        "table_description.dbo.T.changed column_description.id.changed", "u1uBgXav14Zrp1GzKOgF1riB0d66Bk5yOnRBVFn+9BA=")]
    public void ComparisonMatchesOriginal(string id, string localSql, string otherSql, string changes, string digest)
    {
        var local = Model(localSql);
        var other = Model(otherSql);
        var standard = TableScriptAnalyzer.Compare(local, other);
        var detailed = TableScriptAnalyzer.Compare(local, other, includeDescriptions: true);
        Assert.Equal(changes, string.Join(' ', detailed.Differences.Select(d => $"{d.Section}.{d.Name}.{d.Kind}")));
        AssertOriginal(id, digest, new { local, other, standard, detailed });
    }

    private static TableSchemaModel Model(string sql)
    {
        var analysis = TableScriptAnalyzer.Analyze(sql, "dbo", "T");
        Assert.Empty(analysis.Diagnostics);
        return Assert.IsType<TableSchemaModel>(analysis.Table);
    }

    [Theory]
    [InlineData("USE OtherDb;" + Create, "OtherDb.T")]
    [InlineData("CREATE TABLE OtherDb.dbo.T (id int);", "OtherDb.T")]
    [InlineData(Create + "ALTER TABLE OtherDb.dbo.T ADD x int;", "MainDb.T OtherDb.T")]
    [InlineData(Create + "USE OtherDb; CREATE INDEX ix ON T(id);", "MainDb.T OtherDb.T")]
    [InlineData(Create + "USE OtherDb; DROP INDEX ix ON T;", "MainDb.T OtherDb.T")]
    [InlineData(Create + "USE OtherDb;" + Add + "@variable;", "MainDb.T OtherDb.sp_addextendedproperty")]
    [InlineData(Create + "EXEC OtherDb.sys.sp_updateextendedproperty" + Property + "N'x';",
        "MainDb.T OtherDb.sp_updateextendedproperty")]
    [InlineData(Add + "N'early';" + Create + "USE OtherDb; ALTER TABLE T ADD x int;", "MainDb.T OtherDb.T")]
    public void ScopeRejectionStopsReplayAndPropagates(string sql, string expectedCalls)
    {
        var calls = new List<string>();
        var denied = new InvalidOperationException();
        var error = Assert.Throws<InvalidOperationException>(() =>
            TableScriptAnalyzer.Analyze("USE MainDb;" + sql, "dbo", "T", (target, database) =>
            {
                calls.Add($"{database}.{target.BaseIdentifier.Value}");
                if (database == "OtherDb") throw denied;
            }));
        Assert.Same(denied, error);
        Assert.Equal(expectedCalls, string.Join(' ', calls));
    }

    [Fact]
    public void SchemaAndTableAreSelectedIndependentlyOfCase()
    {
        var result = TableScriptAnalyzer.Analyze("""
            CREATE TABLE dbo.Orders(id bigint);
            CREATE TABLE [sales].[ORDERS](id int);
            ALTER TABLE Orders ADD ignored int;
            ALTER TABLE SALES.orders ADD Applied bit;
            """, "Sales", "Orders");
        Assert.Empty(result.Diagnostics);
        var model = Assert.IsType<TableSchemaModel>(result.Table);
        Assert.Equal(("Sales", "Orders"), (model.Schema, model.Name));
        Assert.Equal(["id", "Applied"], model.Columns.Select(c => c.Name));
    }

    [Fact]
    public void ComputedTypeAndUnspecifiedNullabilityAreIgnoredOnTheScriptSide()
    {
        var script = Model("CREATE TABLE T(a int, b AS a+1);");
        var computed = script.Columns[1];
        Assert.Null(computed.Nullable);
        var catalog = script with
        {
            Columns = [script.Columns[0], computed with { TypeSignature = "int", Nullable = true }]
        };
        Assert.True(TableScriptAnalyzer.Compare(script, catalog).Equivalent);
        var difference = Assert.Single(TableScriptAnalyzer.Compare(catalog, script).Differences);
        Assert.Equal(("column", "b", "changed"), (difference.Section, difference.Name, difference.Kind));
    }

    [Fact]
    public void DuplicateActualColumnsRetainFirstMatch()
    {
        var expected = Model(Create + Add + "N'first'" + Column);
        var duplicate = expected.Columns[0] with { Name = "ID", Description = "second" };
        var actual = expected with { Columns = [expected.Columns[0], duplicate] };
        var comparison = TableScriptAnalyzer.Compare(expected, actual, includeDescriptions: true);
        Assert.False(comparison.Equivalent);
        Assert.Equal(new TableStructureDifference("column", "ID", "duplicate", null, duplicate),
            Assert.Single(comparison.Differences));
    }

    [Theory]
    [InlineData("nvarchar(20)", "NVARCHAR", 40, 0, 0, "nvarchar(20)")]
    [InlineData("nvarchar(max)", "nvarchar", -1, 0, 0, "nvarchar(max)")]
    [InlineData("nchar", "nchar", 2, 0, 0, "nchar(1)")]
    [InlineData("varchar", "varchar", 1, 0, 0, "varchar(1)")]
    [InlineData("char(4)", "char", 4, 0, 0, "char(4)")]
    [InlineData("varbinary(max)", "varbinary", -1, 0, 0, "varbinary(max)")]
    [InlineData("binary", "binary", 1, 0, 0, "binary(1)")]
    [InlineData("NUMERIC", "numeric", 9, 18, 0, "decimal(18,0)")]
    [InlineData("decimal(9,3)", "decimal", 5, 9, 3, "decimal(9,3)")]
    [InlineData("float(53)", "float", 8, 53, 0, "float")]
    [InlineData("float(24)", "float", 4, 24, 0, "float(24)")]
    [InlineData("time", "time", 5, 0, 7, "time(7)")]
    [InlineData("datetime2", "DateTime2", 8, 0, 7, "datetime2(7)")]
    [InlineData("datetimeoffset(4)", "datetimeoffset", 9, 0, 4, "datetimeoffset(4)")]
    [InlineData("timestamp", "timestamp", 8, 0, 0, "rowversion")]
    [InlineData("sql_variant", "SQL_VARIANT", 8016, 0, 0, "sql_variant")]
    [InlineData("[Sales].[Code]", "Code", 64, 0, 0, "sales.code", true)]
    public void ScriptAndCatalogTypeSignaturesMatchOriginal(string sql, string name, int bytes,
        byte precision, byte scale, string expected, bool userDefined = false)
    {
        var table = Model($"CREATE TABLE T (c {sql});");
        Assert.Equal(expected, Assert.Single(table.Columns).TypeSignature);
        Assert.Equal(expected, TableScriptAnalyzer.BuildDatabaseTypeSignature(
            "Sales", name, userDefined, bytes, precision, scale));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    [InlineData("((+01.0));", "SCALAR:NUMBER(1)")]
    [InlineData("N'A''b'", "SCALAR:STRING(N:3:A'b)")]
    [InlineData("a IN (2, 01)", "BOOL:OR(EQ(COLUMN(A),NUMBER(1)),EQ(COLUMN(A),NUMBER(2)))")]
    [InlineData("[a] IS NULL AND 1 = b", "BOOL:AND(EQ(COLUMN(B),NUMBER(1)),ISNULL(COLUMN(A)))")]
    [InlineData("bad +", "RAW:BAD +")]
    public void NormalizedExpressionsMatchOriginal(string? sql, string expected) =>
        Assert.Equal(expected, TableScriptAnalyzer.NormalizeExpression(sql));

    private static void AssertOriginal(string id, string digest, object value)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value);
        var actual = Convert.ToBase64String(SHA256.HashData(json));
        Assert.True(actual == digest, $"{id} expected {digest}, got {actual}\n{Encoding.UTF8.GetString(json)}");
    }
}
