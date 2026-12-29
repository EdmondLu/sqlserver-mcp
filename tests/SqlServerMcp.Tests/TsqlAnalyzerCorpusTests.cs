using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class TsqlAnalyzerCorpusTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new OrderedColumnSetConverter() }
    };

    public static TheoryData<string> CaseNames => new(Cases.Keys);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Analyze_MatchesOriginalOutput(string name)
    {
        var (sql, changes) = Cases[name];
        var expected = JsonNode.Parse(EmptyAnalysis)!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(changes)!.AsObject())
        {
            expected[key] = value?.DeepClone();
        }

        var actual = Normalize(sql);
        if (!JsonNode.DeepEquals(expected, actual))
        {
            Assert.Fail($"{name} differs from 7ca41b9.\nExpected {expected}\nActual {actual}");
        }
    }

    // Preserve source offsets, diagnostic text, nulls and array order. Only column sets are unordered.
    private static JsonNode Normalize(string sql)
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            return JsonSerializer.SerializeToNode(TsqlScriptAnalyzer.Analyze(sql), Options)!;
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    private sealed class OrderedColumnSetConverter : JsonConverter<IReadOnlySet<string>>
    {
        public override void Write(Utf8JsonWriter writer, IReadOnlySet<string> value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value.Order(StringComparer.Ordinal).ToArray(), options);

        public override IReadOnlySet<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();
    }

    // Frozen from 7ca41b9. Each case replaces only properties that differed from the empty script.
    // Expand those properties before comparing so missing or additional fields also fail the test.
    private const string EmptyAnalysis = """
        {
            "SyntaxValid":true, "HasCreateOrAlter":false, "Modules":[], "ObjectReferences":[],
            "ColumnReferences":[], "UserTypes":[], "TempTables":[], "ExternalTempTables":[],
            "TableVariables":[], "CteNames":[], "Diagnostics":[], "Module":null, "Parameters":[]
        }
        """;

    private static readonly Dictionary<string, (string Sql, string Changes)> Cases = new()
    {
        ["empty"] = (
            "",
            """{}"""),
        ["quoted_identifiers"] = (
            "SELECT \"q\".\"value\", \"value\", q.* FROM \"lab\".\"items\" AS \"q\";",
            """
            {
                "ObjectReferences": [{"Schema":"lab","Name":"items","Kind":"table_or_view","Line":1,"Column":39,"Database":null,"Server":null}],
                "ColumnReferences": [
                    {"Identifiers":["q","value"],"Line":1,"Column":8,"Binding":{"Kind":"database_object","Schema":"lab","Name":"items","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["value"],"Line":1,"Column":21,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}
                ]
            }
            """),
        ["syntax_invalid_module"] = (
            "CREATE OR ALTER PROCEDURE lab.Bad AS SELECT FROM;",
            """
            {
                "SyntaxValid": false,
                "HasCreateOrAlter": true,
                "Diagnostics": [
                    {"Category":"syntax_error","Severity":"error","Message":"Incorrect syntax near 'FROM'.","Line":1,"Column":45,"Reference":null,"Suggestion":null},
                    {"Category":"syntax_error","Severity":"error","Message":"An internal parser error occurred.","Line":1,"Column":50,"Reference":null,"Suggestion":null}
                ]
            }
            """),
        ["syntax_batch_recovery"] = (
            "SELECT 1;\nGO\nSELECT FROM;\nGO\nSELECT @unknown;\nGO\nSELECT WHERE;",
            """
            {
                "SyntaxValid": false,
                "Diagnostics": [
                    {"Category":"syntax_error","Severity":"error","Message":"Incorrect syntax near 'FROM'.","Line":3,"Column":8,"Reference":null,"Suggestion":null},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@unknown' is referenced but not declared.","Line":5,"Column":8,"Reference":"@unknown","Suggestion":"Declare the variable or add it to the module parameter list."},
                    {"Category":"syntax_error","Severity":"error","Message":"Incorrect syntax near 'SELECT'.","Line":7,"Column":1,"Reference":null,"Suggestion":null}
                ]
            }
            """),
        ["module_regex_in_comment"] = (
            "-- CREATE OR ALTER VIEW lab.Example\nCREATE VIEW v AS SELECT 1 AS v;",
            """
            {
                "HasCreateOrAlter": true,
                "Modules": [{"Target":{"Schema":"dbo","Name":"v","Type":"view","Line":2,"Column":1},"Parameters":[]}],
                "Module": {"Schema":"dbo","Name":"v","Type":"view","Line":2,"Column":1}
            }
            """),
        ["module_create_proc"] = (
            "CREATE PROC Collect @id int, @ID bigint, @t lab.Rows READONLY AS SELECT @Id, @missing, @@ROWCOUNT;",
            """
            {
                "Modules": [{"Target":{"Schema":"dbo","Name":"Collect","Type":"procedure","Line":1,"Column":1},"Parameters":[{"Name":"@id","DataType":"Int","Line":1,"Column":21},{"Name":"@ID","DataType":"BigInt","Line":1,"Column":30},{"Name":"@t","DataType":"lab.Rows","Line":1,"Column":42}]}],
                "UserTypes": [{"Schema":"lab","Name":"Rows","Line":1,"Column":45}],
                "Diagnostics": [
                    {"Category":"create_or_alter_recommended","Severity":"warning","Message":"Module script uses CREATE without OR ALTER.","Line":1,"Column":1,"Reference":null,"Suggestion":"Use CREATE OR ALTER for idempotent deployment."},
                    {"Category":"duplicate_parameter","Severity":"error","Message":"Parameter '@ID' is declared more than once in 'dbo.Collect'.","Line":1,"Column":30,"Reference":"@ID","Suggestion":"Use a unique name for each module parameter."},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@missing' is referenced but not declared.","Line":1,"Column":78,"Reference":"@missing","Suggestion":"Declare the variable or add it to the module parameter list."}
                ],
                "Module": {"Schema":"dbo","Name":"Collect","Type":"procedure","Line":1,"Column":1},
                "Parameters": [
                    {"Name":"@id","DataType":"Int","Line":1,"Column":21},
                    {"Name":"@ID","DataType":"BigInt","Line":1,"Column":30},
                    {"Name":"@t","DataType":"lab.Rows","Line":1,"Column":42}
                ]
            }
            """),
        ["module_create_view_and_function"] = (
            "CREATE VIEW lab.v AS SELECT s.n FROM lab.Source s;\nGO\nCREATE FUNCTION f(@n int) RETURNS int AS BEGIN " +
            "RETURN @n; END",
            """
            {
                "Modules": [
                    {"Target":{"Schema":"lab","Name":"v","Type":"view","Line":1,"Column":1},"Parameters":[]},
                    {"Target":{"Schema":"dbo","Name":"f","Type":"function","Line":3,"Column":1},"Parameters":[{"Name":"@n","DataType":"Int","Line":3,"Column":19}]}
                ],
                "ObjectReferences": [{"Schema":"lab","Name":"Source","Kind":"table_or_view","Line":1,"Column":38,"Database":null,"Server":null}],
                "ColumnReferences": [{"Identifiers":["s","n"],"Line":1,"Column":29,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Source","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":21}],
                "Diagnostics": [{"Category":"create_or_alter_recommended","Severity":"warning","Message":"Module script uses CREATE without OR ALTER.","Line":1,"Column":1,"Reference":null,"Suggestion":"Use CREATE OR ALTER for idempotent deployment."}],
                "Module": {"Schema":"lab","Name":"v","Type":"view","Line":1,"Column":1}
            }
            """),
        ["module_create_or_alter"] = (
            "CREATE OR ALTER PROC lab.p @a int AS SELECT @a;\nGO\nCREATE OR ALTER FUNCTION lab.f(@b int) RETURNS int " +
            "AS BEGIN RETURN @b + @a; END",
            """
            {
                "HasCreateOrAlter": true,
                "Modules": [
                    {"Target":{"Schema":"lab","Name":"p","Type":"procedure","Line":1,"Column":1},"Parameters":[{"Name":"@a","DataType":"Int","Line":1,"Column":28}]},
                    {"Target":{"Schema":"lab","Name":"f","Type":"function","Line":3,"Column":1},"Parameters":[{"Name":"@b","DataType":"Int","Line":3,"Column":32}]}
                ],
                "Diagnostics": [{"Category":"undeclared_variable","Severity":"error","Message":"Variable '@a' is referenced but not declared.","Line":3,"Column":73,"Reference":"@a","Suggestion":"Declare the variable or add it to the module parameter list."}],
                "Module": {"Schema":"lab","Name":"p","Type":"procedure","Line":1,"Column":1},
                "Parameters": [{"Name":"@a","DataType":"Int","Line":1,"Column":28}]
            }
            """),
        ["module_mixed_view_trigger"] = (
            "CREATE OR ALTER VIEW lab.v AS SELECT 1 AS x;\nGO\nCREATE TRIGGER lab.tr ON lab.T AFTER INSERT AS SELECT " +
            "i.id FROM inserted i;",
            """
            {
                "Modules": [
                    {"Target":{"Schema":"lab","Name":"v","Type":"view","Line":1,"Column":1},"Parameters":[]},
                    {"Target":{"Schema":"lab","Name":"tr","Type":"trigger","Line":3,"Column":1},"Parameters":[]}
                ],
                "ObjectReferences": [{"Schema":"dbo","Name":"inserted","Kind":"table_or_view","Line":3,"Column":65,"Database":null,"Server":null}],
                "ColumnReferences": [{"Identifiers":["i","id"],"Line":3,"Column":55,"Binding":{"Kind":"database_object","Schema":"dbo","Name":"inserted","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":95}],
                "Diagnostics": [{"Category":"create_or_alter_recommended","Severity":"warning","Message":"Module script uses CREATE without OR ALTER.","Line":1,"Column":1,"Reference":null,"Suggestion":"Use CREATE OR ALTER for idempotent deployment."}],
                "Module": {"Schema":"lab","Name":"v","Type":"view","Line":1,"Column":1}
            }
            """),
        ["module_create_or_alter_trigger"] = (
            "CREATE OR ALTER TRIGGER lab.tr ON lab.T AFTER DELETE AS SELECT d.id FROM deleted d;",
            """
            {
                "HasCreateOrAlter": true,
                "Modules": [{"Target":{"Schema":"lab","Name":"tr","Type":"trigger","Line":1,"Column":1},"Parameters":[]}],
                "ObjectReferences": [{"Schema":"dbo","Name":"deleted","Kind":"table_or_view","Line":1,"Column":74,"Database":null,"Server":null}],
                "ColumnReferences": [{"Identifiers":["d","id"],"Line":1,"Column":64,"Binding":{"Kind":"database_object","Schema":"dbo","Name":"deleted","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":56}],
                "Module": {"Schema":"lab","Name":"tr","Type":"trigger","Line":1,"Column":1}
            }
            """),
        ["module_alter_only"] = (
            "ALTER PROCEDURE lab.p @n int AS SELECT @n, @notDeclared;",
            """
            {
                "Diagnostics": [{"Category":"undeclared_variable","Severity":"error","Message":"Variable '@notDeclared' is referenced but not declared.","Line":1,"Column":44,"Reference":"@notDeclared","Suggestion":"Declare the variable or add it to the module parameter list."}]
            }
            """),
        ["variables_and_types"] = (
            "DECLARE @x lab.Code, @y lab.Code, @n int = 1; SELECT @X, @Y, @N, @@SPID, @lost;",
            """
            {
                "UserTypes": [{"Schema":"lab","Name":"Code","Line":1,"Column":12},{"Schema":"lab","Name":"Code","Line":1,"Column":25}],
                "Diagnostics": [{"Category":"undeclared_variable","Severity":"error","Message":"Variable '@lost' is referenced but not declared.","Line":1,"Column":74,"Reference":"@lost","Suggestion":"Declare the variable or add it to the module parameter list."}]
            }
            """),
        ["exec_labels_values"] = (
            "DECLARE @ret int, @arg int; EXEC @ret = lab.ApplyIt @label=@arg, @other=@absent OUTPUT; SELECT @label;",
            """
            {
                "ObjectReferences": [{"Schema":"lab","Name":"ApplyIt","Kind":"procedure_call","Line":1,"Column":41,"Database":null,"Server":null}],
                "Diagnostics": [
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@absent' is referenced but not declared.","Line":1,"Column":73,"Reference":"@absent","Suggestion":"Declare the variable or add it to the module parameter list."},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@label' is referenced but not declared.","Line":1,"Column":96,"Reference":"@label","Suggestion":"Declare the variable or add it to the module parameter list."}
                ]
            }
            """),
        ["dynamic_first_location"] = (
            "EXEC(N'SELECT 1'); EXEC(N'SELECT 2');\nGO\nDECLARE @sql nvarchar(50); EXEC(@sql);",
            """
            {
                "Diagnostics": [{"Category":"dynamic_sql_unverified","Severity":"warning","Message":"Dynamic SQL was detected and cannot be fully resolved by static validation.","Line":1,"Column":6,"Reference":null,"Suggestion":"Review generated SQL separately or validate a concrete expanded statement."}]
            }
            """),
        ["object_qualifiers"] = (
            "SELECT x.k, y.k FROM [remote].[archive].[lab].[Items] x JOIN store..Items y ON x.k=y.k; EXEC " +
            "[remote].store.lab.Rebuild;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"Items","Kind":"table_or_view","Line":1,"Column":22,"Database":"archive","Server":"remote"},
                    {"Schema":"","Name":"Items","Kind":"table_or_view","Line":1,"Column":62,"Database":"store","Server":null},
                    {"Schema":"lab","Name":"Rebuild","Kind":"procedure_call","Line":1,"Column":94,"Database":"store","Server":"remote"}
                ],
                "ColumnReferences": [
                    {"Identifiers":["x","k"],"Line":1,"Column":8,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Items","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["y","k"],"Line":1,"Column":13,"Binding":{"Kind":"database_object","Schema":"","Name":"Items","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["x","k"],"Line":1,"Column":80,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Items","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["y","k"],"Line":1,"Column":84,"Binding":{"Kind":"database_object","Schema":"","Name":"Items","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0}
                ]
            }
            """),
        ["unicode_and_crlf"] = (
            "-- 备注\r\nSELECT t.[名称], t.[编号], @不存在 FROM [仓库].[样例] AS t;\r\nGO\r\nEXEC [仓库].[刷新];",
            """
            {
                "ObjectReferences": [
                    {"Schema":"仓库","Name":"样例","Kind":"table_or_view","Line":2,"Column":34,"Database":null,"Server":null},
                    {"Schema":"仓库","Name":"刷新","Kind":"procedure_call","Line":4,"Column":6,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["t","名称"],"Line":2,"Column":8,"Binding":{"Kind":"database_object","Schema":"仓库","Name":"样例","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":7},
                    {"Identifiers":["t","编号"],"Line":2,"Column":16,"Binding":{"Kind":"database_object","Schema":"仓库","Name":"样例","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":7}
                ],
                "Diagnostics": [{"Category":"undeclared_variable","Severity":"error","Message":"Variable '@不存在' is referenced but not declared.","Line":2,"Column":24,"Reference":"@不存在","Suggestion":"Declare the variable or add it to the module parameter list."}]
            }
            """),
        ["session_temp_batches"] = (
            "CREATE TABLE #Z (k int, n int); DECLARE @x int;\nGO\nSELECT a.K, a.missing, @x FROM #z AS a;\nGO\nCREATE " +
            "TABLE #a (b int);",
            """
            {
                "ColumnReferences": [
                    {"Identifiers":["a","K"],"Line":3,"Column":8,"Binding":{"Kind":"temporary_table","Schema":null,"Name":"#Z","Columns":["k","n"]},"InconclusiveReason":null,"ScopeStartOffset":51},
                    {"Identifiers":["a","missing"],"Line":3,"Column":13,"Binding":{"Kind":"temporary_table","Schema":null,"Name":"#Z","Columns":["k","n"]},"InconclusiveReason":null,"ScopeStartOffset":51}
                ],
                "TempTables": [{"Name":"#a","Line":5,"Column":1,"Columns":["b"]},{"Name":"#Z","Line":1,"Column":1,"Columns":["k","n"]}],
                "Diagnostics": [
                    {"Category":"unresolved_column","Severity":"error","Message":"Temporary table '#Z' has no column 'missing'.","Line":3,"Column":13,"Reference":"missing","Suggestion":"Available columns: k, n"},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@x' is referenced but not declared.","Line":3,"Column":24,"Reference":"@x","Suggestion":"Declare the variable or add it to the module parameter list."}
                ]
            }
            """),
        ["session_late_temp"] = (
            "SELECT p.firstCol, p.lastCol FROM #p p;\nGO\nCREATE TABLE #p (firstCol int);\nGO\nCREATE TABLE #P " +
            "(lastCol int);",
            """
            {
                "ColumnReferences": [
                    {"Identifiers":["p","firstCol"],"Line":1,"Column":8,"Binding":{"Kind":"temporary_table","Schema":null,"Name":"#P","Columns":["lastCol"]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["p","lastCol"],"Line":1,"Column":20,"Binding":{"Kind":"temporary_table","Schema":null,"Name":"#P","Columns":["lastCol"]},"InconclusiveReason":null,"ScopeStartOffset":0}
                ],
                "TempTables": [{"Name":"#P","Line":5,"Column":1,"Columns":["lastCol"]}],
                "Diagnostics": [{"Category":"unresolved_column","Severity":"error","Message":"Temporary table '#P' has no column 'firstCol'.","Line":1,"Column":8,"Reference":"firstCol","Suggestion":"Available columns: lastCol"}]
            }
            """),
        ["module_temp_isolation"] = (
            "CREATE TABLE #T (caller int);\nGO\nCREATE PROC lab.A AS CREATE TABLE #T (localCol int); SELECT t.caller " +
            "FROM #T t;\nGO\nCREATE PROC lab.B AS SELECT t.localCol FROM #T t;\nGO\nSELECT t.caller FROM #T t;",
            """
            {
                "Modules": [
                    {"Target":{"Schema":"lab","Name":"A","Type":"procedure","Line":3,"Column":1},"Parameters":[]},
                    {"Target":{"Schema":"lab","Name":"B","Type":"procedure","Line":5,"Column":1},"Parameters":[]}
                ],
                "ColumnReferences": [
                    {"Identifiers":["t","caller"],"Line":3,"Column":61,"Binding":{"Kind":"temporary_table","Schema":null,"Name":"#T","Columns":["localCol"]},"InconclusiveReason":null,"ScopeStartOffset":86},
                    {"Identifiers":["t","localCol"],"Line":5,"Column":29,"Binding":{"Kind":"external_temp_table_contract","Schema":null,"Name":"#T","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":137},
                    {"Identifiers":["t","caller"],"Line":7,"Column":8,"Binding":{"Kind":"temporary_table","Schema":null,"Name":"#T","Columns":["caller"]},"InconclusiveReason":null,"ScopeStartOffset":169}
                ],
                "TempTables": [{"Name":"#T","Line":1,"Column":1,"Columns":["caller"]},{"Name":"#T","Line":3,"Column":22,"Columns":["localCol"]}],
                "ExternalTempTables": [{"Name":"#T","Line":5,"Column":45}],
                "Diagnostics": [
                    {"Category":"create_or_alter_recommended","Severity":"warning","Message":"Module script uses CREATE without OR ALTER.","Line":1,"Column":1,"Reference":null,"Suggestion":"Use CREATE OR ALTER for idempotent deployment."},
                    {"Category":"unresolved_column","Severity":"error","Message":"Temporary table '#T' has no column 'caller'.","Line":3,"Column":61,"Reference":"caller","Suggestion":"Available columns: localCol"},
                    {"Category":"external_temp_table","Severity":"warning","Message":"Temporary table '#T' is referenced but not created by this script; it is treated as a caller-provided contract.","Line":5,"Column":45,"Reference":"#T","Suggestion":"Verify that every caller creates the temporary table with the required columns before invoking this module."}
                ],
                "Module": {"Schema":"lab","Name":"A","Type":"procedure","Line":3,"Column":1}
            }
            """),
        ["external_temp_contracts"] = (
            "SELECT t.k FROM #Zoo t; SELECT u.v FROM #zoo u;\nGO\nSELECT p.n FROM ##Alpha p;",
            """
            {
                "ColumnReferences": [
                    {"Identifiers":["t","k"],"Line":1,"Column":8,"Binding":{"Kind":"external_temp_table_contract","Schema":null,"Name":"#Zoo","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["u","v"],"Line":1,"Column":32,"Binding":{"Kind":"external_temp_table_contract","Schema":null,"Name":"#zoo","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":24},
                    {"Identifiers":["p","n"],"Line":3,"Column":8,"Binding":{"Kind":"external_temp_table_contract","Schema":null,"Name":"##Alpha","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":51}
                ],
                "ExternalTempTables": [{"Name":"##Alpha","Line":3,"Column":17},{"Name":"#Zoo","Line":1,"Column":17}],
                "Diagnostics": [
                    {"Category":"external_temp_table","Severity":"warning","Message":"Temporary table '#Zoo' is referenced but not created by this script; it is treated as a caller-provided contract.","Line":1,"Column":17,"Reference":"#Zoo","Suggestion":"Verify that every caller creates the temporary table with the required columns before invoking this module."},
                    {"Category":"external_temp_table","Severity":"warning","Message":"Temporary table '##Alpha' is referenced but not created by this script; it is treated as a caller-provided contract.","Line":3,"Column":17,"Reference":"##Alpha","Suggestion":"Verify that every caller creates the temporary table with the required columns before invoking this module."}
                ]
            }
            """),
        ["select_into_temp"] = (
            "SELECT 1 AS k INTO #created; SELECT a.k FROM #created a;",
            """
            {
                "ColumnReferences": [{"Identifiers":["a","k"],"Line":1,"Column":37,"Binding":{"Kind":"external_temp_table_contract","Schema":null,"Name":"#created","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":29}],
                "ExternalTempTables": [{"Name":"#created","Line":1,"Column":46}],
                "Diagnostics": [{"Category":"external_temp_table","Severity":"warning","Message":"Temporary table '#created' is referenced but not created by this script; it is treated as a caller-provided contract.","Line":1,"Column":46,"Reference":"#created","Suggestion":"Verify that every caller creates the temporary table with the required columns before invoking this module."}]
            }
            """),
        ["table_variables"] = (
            "DECLARE @T TABLE (z int, a int); SELECT t.Z,t.absent FROM @t t;\nGO\nDECLARE @t TABLE (y int); SELECT " +
            "t.y FROM @t t;",
            """
            {
                "ColumnReferences": [
                    {"Identifiers":["t","Z"],"Line":1,"Column":41,"Binding":{"Kind":"table_variable","Schema":null,"Name":"@T","Columns":["a","z"]},"InconclusiveReason":null,"ScopeStartOffset":33},
                    {"Identifiers":["t","absent"],"Line":1,"Column":45,"Binding":{"Kind":"table_variable","Schema":null,"Name":"@T","Columns":["a","z"]},"InconclusiveReason":null,"ScopeStartOffset":33},
                    {"Identifiers":["t","y"],"Line":3,"Column":34,"Binding":{"Kind":"table_variable","Schema":null,"Name":"@t","Columns":["y"]},"InconclusiveReason":null,"ScopeStartOffset":93}
                ],
                "TableVariables": [{"Name":"@T","Line":1,"Column":1,"Columns":["a","z"]},{"Name":"@t","Line":3,"Column":1,"Columns":["y"]}],
                "Diagnostics": [{"Category":"unresolved_column","Severity":"error","Message":"Table variable '@T' has no column 'absent'.","Line":1,"Column":45,"Reference":"absent","Suggestion":"Available columns: a, z"}]
            }
            """),
        ["unknown_table_variable"] = (
            "SELECT t.k FROM @missing t;",
            """
            {
                "ColumnReferences": [{"Identifiers":["t","k"],"Line":1,"Column":8,"Binding":null,"InconclusiveReason":"Alias 't' refers to a derived, CTE, or otherwise statically unresolved row source.","ScopeStartOffset":0}],
                "Diagnostics": [
                    {"Category":"analysis_inconclusive","Severity":"warning","Message":"Static analysis could not conclusively bind 1 column reference across 1 alias and 1 query scope.","Line":1,"Column":8,"Reference":"t","Suggestion":"These references were not treated as unresolved; inspect the first location when derived, CTE, or APPLY projections must be verified manually."},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@missing' is referenced but not declared.","Line":1,"Column":17,"Reference":"@missing","Suggestion":"Declare the variable or add it to the module parameter list."}
                ]
            }
            """),
        ["insert_values"] = (
            "INSERT lab.T(a,b) VALUES (1),(2),(3,4,5); INSERT lab.T DEFAULT VALUES;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":8,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":50,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["a"],"Line":1,"Column":14,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["b"],"Line":1,"Column":16,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}
                ],
                "Diagnostics": [
                    {"Category":"insert_column_count_mismatch","Severity":"error","Message":"INSERT target has 2 columns but source has 1.","Line":1,"Column":1,"Reference":null,"Suggestion":"Make the INSERT target column list and SELECT/VALUES projection counts equal."},
                    {"Category":"insert_column_count_mismatch","Severity":"error","Message":"INSERT target has 2 columns but source has 3.","Line":1,"Column":1,"Reference":null,"Suggestion":"Make the INSERT target column list and SELECT/VALUES projection counts equal."}
                ]
            }
            """),
        ["insert_set_operators"] = (
            "INSERT lab.T (a,b) SELECT 1 UNION ALL (SELECT 2,3,4 UNION ALL SELECT * FROM lab.U);",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":8,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"U","Kind":"table_or_view","Line":1,"Column":77,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["a"],"Line":1,"Column":15,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["b"],"Line":1,"Column":17,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}
                ],
                "Diagnostics": [
                    {"Category":"insert_column_count_mismatch","Severity":"error","Message":"INSERT target has 2 columns but source has 1.","Line":1,"Column":1,"Reference":null,"Suggestion":"Make the INSERT target column list and SELECT/VALUES projection counts equal."},
                    {"Category":"insert_column_count_mismatch","Severity":"error","Message":"INSERT target has 2 columns but source has 3.","Line":1,"Column":1,"Reference":null,"Suggestion":"Make the INSERT target column list and SELECT/VALUES projection counts equal."}
                ]
            }
            """),
        ["insert_exec"] = (
            "INSERT INTO #r (id,name) EXEC lab.Fill @id=@missing;",
            """
            {
                "ObjectReferences": [{"Schema":"lab","Name":"Fill","Kind":"procedure_call","Line":1,"Column":31,"Database":null,"Server":null}],
                "ColumnReferences": [
                    {"Identifiers":["id"],"Line":1,"Column":17,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["name"],"Line":1,"Column":20,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}
                ],
                "ExternalTempTables": [{"Name":"#r","Line":1,"Column":13}],
                "Diagnostics": [
                    {"Category":"external_temp_table","Severity":"warning","Message":"Temporary table '#r' is referenced but not created by this script; it is treated as a caller-provided contract.","Line":1,"Column":13,"Reference":"#r","Suggestion":"Verify that every caller creates the temporary table with the required columns before invoking this module."},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@missing' is referenced but not declared.","Line":1,"Column":44,"Reference":"@missing","Suggestion":"Declare the variable or add it to the module parameter list."}
                ]
            }
            """),
        ["cte_explicit_projection"] = (
            "WITH rowsCte(k,v) AS (SELECT 1, 2) SELECT x.k,x.missing FROM rowsCte x;",
            """
            {
                "ObjectReferences": [{"Schema":"dbo","Name":"rowsCte","Kind":"table_or_view","Line":1,"Column":62,"Database":null,"Server":null}],
                "ColumnReferences": [
                    {"Identifiers":["x","k"],"Line":1,"Column":43,"Binding":{"Kind":"cte","Schema":null,"Name":"rowsCte","Columns":["k","v"]},"InconclusiveReason":null,"ScopeStartOffset":35},
                    {"Identifiers":["x","missing"],"Line":1,"Column":47,"Binding":{"Kind":"cte","Schema":null,"Name":"rowsCte","Columns":["k","v"]},"InconclusiveReason":null,"ScopeStartOffset":35}
                ],
                "CteNames": ["rowsCte"],
                "Diagnostics": [{"Category":"unresolved_column","Severity":"error","Message":"CTE 'rowsCte' has no column 'missing'.","Line":1,"Column":47,"Reference":"missing","Suggestion":"Available columns: k, v"}]
            }
            """),
        ["cte_nearest"] = (
            "WITH item AS (SELECT 1 AS x) SELECT i.x FROM item i; WITH item AS (SELECT 2 AS y) SELECT i.y FROM item i;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"dbo","Name":"item","Kind":"table_or_view","Line":1,"Column":46,"Database":null,"Server":null},
                    {"Schema":"dbo","Name":"item","Kind":"table_or_view","Line":1,"Column":99,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["i","x"],"Line":1,"Column":37,"Binding":{"Kind":"cte","Schema":null,"Name":"item","Columns":["x"]},"InconclusiveReason":null,"ScopeStartOffset":29},
                    {"Identifiers":["i","y"],"Line":1,"Column":90,"Binding":{"Kind":"cte","Schema":null,"Name":"item","Columns":["y"]},"InconclusiveReason":null,"ScopeStartOffset":82}
                ],
                "CteNames": ["item"]
            }
            """),
        ["cte_incomplete"] = (
            "WITH c AS (SELECT s.* FROM lab.S s) SELECT c.k, c.v FROM c;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"dbo","Name":"c","Kind":"table_or_view","Line":1,"Column":58,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"S","Kind":"table_or_view","Line":1,"Column":28,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["c","k"],"Line":1,"Column":44,"Binding":null,"InconclusiveReason":"Alias 'c' refers to a derived, CTE, or otherwise statically unresolved row source.","ScopeStartOffset":36},
                    {"Identifiers":["c","v"],"Line":1,"Column":49,"Binding":null,"InconclusiveReason":"Alias 'c' refers to a derived, CTE, or otherwise statically unresolved row source.","ScopeStartOffset":36}
                ],
                "CteNames": ["c"],
                "Diagnostics": [{"Category":"analysis_inconclusive","Severity":"warning","Message":"Static analysis could not conclusively bind 2 column references across 1 alias and 1 query scope.","Line":1,"Column":44,"Reference":"c","Suggestion":"These references were not treated as unresolved; inspect the first location when derived, CTE, or APPLY projections must be verified manually."}]
            }
            """),
        ["derived_explicit_columns"] = (
            "SELECT d.id, d.unknown FROM (SELECT 1,2) d(id,v); SELECT v.unknown FROM (VALUES (1,2)) v(k,n);",
            """
            {
                "ColumnReferences": [
                    {"Identifiers":["d","id"],"Line":1,"Column":8,"Binding":{"Kind":"derived_table","Schema":null,"Name":"d","Columns":["id","v"]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["d","unknown"],"Line":1,"Column":14,"Binding":{"Kind":"derived_table","Schema":null,"Name":"d","Columns":["id","v"]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["v","unknown"],"Line":1,"Column":58,"Binding":{"Kind":"derived_table","Schema":null,"Name":"v","Columns":["k","n"]},"InconclusiveReason":null,"ScopeStartOffset":50}
                ],
                "Diagnostics": [
                    {"Category":"unresolved_column","Severity":"error","Message":"Derived table 'd' has no column 'unknown'.","Line":1,"Column":14,"Reference":"unknown","Suggestion":"Available columns: id, v"},
                    {"Category":"unresolved_column","Severity":"error","Message":"Derived table 'v' has no column 'unknown'.","Line":1,"Column":58,"Reference":"unknown","Suggestion":"Available columns: k, n"}
                ]
            }
            """),
        ["derived_binary_projection"] = (
            "SELECT t.a, t.b FROM ((SELECT 1 AS a) UNION ALL SELECT 2 AS b) t;",
            """
            {
                "ColumnReferences": [
                    {"Identifiers":["t","a"],"Line":1,"Column":8,"Binding":{"Kind":"derived_table","Schema":null,"Name":"t","Columns":["a"]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["t","b"],"Line":1,"Column":13,"Binding":{"Kind":"derived_table","Schema":null,"Name":"t","Columns":["a"]},"InconclusiveReason":null,"ScopeStartOffset":0}
                ],
                "Diagnostics": [{"Category":"unresolved_column","Severity":"error","Message":"Derived table 't' has no column 'b'.","Line":1,"Column":13,"Reference":"b","Suggestion":"Available columns: a"}]
            }
            """),
        ["derived_partial_projection"] = (
            "SELECT x.k, y.v FROM (SELECT 1) x CROSS APPLY (SELECT x.*) y;",
            """
            {
                "ColumnReferences": [
                    {"Identifiers":["x","k"],"Line":1,"Column":8,"Binding":null,"InconclusiveReason":"Alias 'x' refers to a derived, CTE, or otherwise statically unresolved row source.","ScopeStartOffset":0},
                    {"Identifiers":["y","v"],"Line":1,"Column":13,"Binding":null,"InconclusiveReason":"Alias 'y' refers to a derived, CTE, or otherwise statically unresolved row source.","ScopeStartOffset":0}
                ],
                "Diagnostics": [{"Category":"analysis_inconclusive","Severity":"warning","Message":"Static analysis could not conclusively bind 2 column references across 2 aliases and 1 query scope.","Line":1,"Column":8,"Reference":"x, y","Suggestion":"These references were not treated as unresolved; inspect the first location when derived, CTE, or APPLY projections must be verified manually."}]
            }
            """),
        ["correlated_apply"] = (
            "SELECT p.id, s.v FROM lab.Parent p OUTER APPLY (SELECT c.v FROM lab.Child c WHERE c.pid=p.id) s;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"Parent","Kind":"table_or_view","Line":1,"Column":23,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"Child","Kind":"table_or_view","Line":1,"Column":65,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["p","id"],"Line":1,"Column":8,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Parent","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["s","v"],"Line":1,"Column":14,"Binding":{"Kind":"derived_table","Schema":null,"Name":"s","Columns":["v"]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["c","v"],"Line":1,"Column":56,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Child","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":48},
                    {"Identifiers":["c","pid"],"Line":1,"Column":83,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Child","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":48},
                    {"Identifiers":["p","id"],"Line":1,"Column":89,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Parent","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0}
                ]
            }
            """),
        ["scope_shadowing"] = (
            "SELECT t.id, (SELECT MAX(t.value) FROM lab.Child t) AS n FROM lab.Parent t; SELECT t.id FROM lab.Other t;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"Child","Kind":"table_or_view","Line":1,"Column":40,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"Parent","Kind":"table_or_view","Line":1,"Column":63,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"Other","Kind":"table_or_view","Line":1,"Column":94,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["t","id"],"Line":1,"Column":8,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Parent","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["t","value"],"Line":1,"Column":26,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Child","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":14},
                    {"Identifiers":["t","id"],"Line":1,"Column":84,"Binding":{"Kind":"database_object","Schema":"lab","Name":"Other","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":76}
                ]
            }
            """),
        ["scope_ambiguous_unbound"] = (
            "SELECT a.x, z.y, k FROM lab.A a CROSS JOIN lab.B A;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"A","Kind":"table_or_view","Line":1,"Column":25,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"B","Kind":"table_or_view","Line":1,"Column":44,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["a","x"],"Line":1,"Column":8,"Binding":null,"InconclusiveReason":"Alias 'a' has multiple possible sources in the same query scope.","ScopeStartOffset":0},
                    {"Identifiers":["z","y"],"Line":1,"Column":13,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["k"],"Line":1,"Column":18,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}
                ],
                "Diagnostics": [{"Category":"analysis_inconclusive","Severity":"warning","Message":"Static analysis could not conclusively bind 1 column reference across 1 alias and 1 query scope.","Line":1,"Column":8,"Reference":"a","Suggestion":"These references were not treated as unresolved; inspect the first location when derived, CTE, or APPLY projections must be verified manually."}]
            }
            """),
        ["update_alias"] = (
            "DECLARE @changed TABLE (k int); UPDATE a SET a.k=b.k FROM lab.A a JOIN @changed b ON a.k=b.k;",
            """
            {
                "ObjectReferences": [{"Schema":"lab","Name":"A","Kind":"table_or_view","Line":1,"Column":59,"Database":null,"Server":null}],
                "ColumnReferences": [
                    {"Identifiers":["a","k"],"Line":1,"Column":86,"Binding":{"Kind":"database_object","Schema":"lab","Name":"A","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":32},
                    {"Identifiers":["b","k"],"Line":1,"Column":90,"Binding":{"Kind":"table_variable","Schema":null,"Name":"@changed","Columns":["k"]},"InconclusiveReason":null,"ScopeStartOffset":32},
                    {"Identifiers":["a","k"],"Line":1,"Column":46,"Binding":{"Kind":"database_object","Schema":"lab","Name":"A","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":32},
                    {"Identifiers":["b","k"],"Line":1,"Column":50,"Binding":{"Kind":"table_variable","Schema":null,"Name":"@changed","Columns":["k"]},"InconclusiveReason":null,"ScopeStartOffset":32}
                ],
                "TableVariables": [{"Name":"@changed","Line":1,"Column":1,"Columns":["k"]}]
            }
            """),
        ["delete_alias"] = (
            "DELETE a FROM lab.A a JOIN #b b ON b.k=a.k WHERE a.k=@unknown;",
            """
            {
                "ObjectReferences": [{"Schema":"lab","Name":"A","Kind":"table_or_view","Line":1,"Column":15,"Database":null,"Server":null}],
                "ColumnReferences": [
                    {"Identifiers":["b","k"],"Line":1,"Column":36,"Binding":{"Kind":"external_temp_table_contract","Schema":null,"Name":"#b","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["a","k"],"Line":1,"Column":40,"Binding":{"Kind":"database_object","Schema":"lab","Name":"A","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0},
                    {"Identifiers":["a","k"],"Line":1,"Column":50,"Binding":{"Kind":"database_object","Schema":"lab","Name":"A","Columns":[]},"InconclusiveReason":null,"ScopeStartOffset":0}
                ],
                "ExternalTempTables": [{"Name":"#b","Line":1,"Column":28}],
                "Diagnostics": [
                    {"Category":"external_temp_table","Severity":"warning","Message":"Temporary table '#b' is referenced but not created by this script; it is treated as a caller-provided contract.","Line":1,"Column":28,"Reference":"#b","Suggestion":"Verify that every caller creates the temporary table with the required columns before invoking this module."},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@unknown' is referenced but not declared.","Line":1,"Column":54,"Reference":"@unknown","Suggestion":"Declare the variable or add it to the module parameter list."}
                ]
            }
            """),
        ["catch_read_only"] = (
            "BEGIN TRY SELECT 1; END TRY BEGIN CATCH SELECT ERROR_MESSAGE(); THROW; END CATCH;",
            """{}"""),
        ["catch_guard_first"] = (
            "BEGIN TRY BEGIN TRAN; COMMIT; END TRY BEGIN CATCH IF XACT_STATE() = -1 THROW; EXEC lab.LogIt; END CATCH;",
            """
            {
                "ObjectReferences": [{"Schema":"lab","Name":"LogIt","Kind":"procedure_call","Line":1,"Column":84,"Database":null,"Server":null}]
            }
            """),
        ["catch_guard_after_write"] = (
            "BEGIN TRY SELECT 1; END TRY BEGIN CATCH DROP TABLE #t; EXEC lab.LogIt; IF XACT_STATE() = - 1 BEGIN " +
            "THROW; END; DELETE FROM lab.T; END CATCH;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"LogIt","Kind":"procedure_call","Line":1,"Column":61,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":124,"Database":null,"Server":null}
                ],
                "Diagnostics": [{"Category":"doomed_transaction_write_before_guard","Severity":"warning","Message":"CATCH executes 2 potential write operations before checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.","Line":1,"Column":41,"Reference":"DROP TABLE, EXECUTE","Suggestion":"Move `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."}]
            }
            """),
        ["catch_guard_without_throw"] = (
            "BEGIN TRY SELECT 1; END TRY BEGIN CATCH IF XACT_STATE() = -1 ROLLBACK; UPDATE lab.T SET k=1; UPDATE " +
            "lab.T SET k=2; END CATCH;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":79,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":101,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["k"],"Line":1,"Column":89,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["k"],"Line":1,"Column":111,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}
                ],
                "Diagnostics": [{"Category":"doomed_transaction_write_without_guard","Severity":"warning","Message":"CATCH executes 2 potential write operations without first checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.","Line":1,"Column":72,"Reference":"UPDATE","Suggestion":"Add `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."}]
            }
            """),
        ["catch_write_kinds"] = (
            "BEGIN TRY SELECT 1; END TRY BEGIN CATCH SELECT 1 AS k INTO #a; CREATE TABLE #b(k int); INSERT #b " +
            "VALUES(1); TRUNCATE TABLE #b; DELETE lab.T; THROW; END CATCH;",
            """
            {
                "ObjectReferences": [{"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":135,"Database":null,"Server":null}],
                "TempTables": [{"Name":"#b","Line":1,"Column":64,"Columns":["k"]}],
                "Diagnostics": [{"Category":"doomed_transaction_write_without_guard","Severity":"warning","Message":"CATCH executes 5 potential write operations without first checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.","Line":1,"Column":41,"Reference":"SELECT INTO, CREATE TABLE, INSERT, TRUNCATE TABLE, DELETE","Suggestion":"Add `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."}]
            }
            """),
        ["catch_merge"] = (
            "BEGIN TRY SELECT 1; END TRY BEGIN CATCH MERGE lab.T AS t USING lab.U AS u ON t.id=u.id WHEN MATCHED " +
            "THEN UPDATE SET t.x=u.x; END CATCH;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"T","Kind":"table_or_view","Line":1,"Column":47,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"U","Kind":"table_or_view","Line":1,"Column":64,"Database":null,"Server":null}
                ],
                "ColumnReferences": [
                    {"Identifiers":["t","id"],"Line":1,"Column":78,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["u","id"],"Line":1,"Column":83,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["t","x"],"Line":1,"Column":117,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["u","x"],"Line":1,"Column":121,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}
                ],
                "Diagnostics": [{"Category":"doomed_transaction_write_without_guard","Severity":"warning","Message":"CATCH executes 1 potential write operation without first checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.","Line":1,"Column":41,"Reference":"MERGE","Suggestion":"Add `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."}]
            }
            """),
        ["catch_nested"] = (
            "BEGIN TRY SELECT 1; END TRY BEGIN CATCH EXEC lab.OuterLog; BEGIN TRY SELECT 2; END TRY BEGIN CATCH " +
            "INSERT lab.Log(n) VALUES (1); THROW; END CATCH; THROW; END CATCH;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"OuterLog","Kind":"procedure_call","Line":1,"Column":46,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"Log","Kind":"table_or_view","Line":1,"Column":107,"Database":null,"Server":null}
                ],
                "ColumnReferences": [{"Identifiers":["n"],"Line":1,"Column":115,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null}],
                "Diagnostics": [
                    {"Category":"doomed_transaction_write_without_guard","Severity":"warning","Message":"CATCH executes 1 potential write operation without first checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.","Line":1,"Column":41,"Reference":"EXECUTE","Suggestion":"Add `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."},
                    {"Category":"doomed_transaction_write_without_guard","Severity":"warning","Message":"CATCH executes 1 potential write operation without first checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.","Line":1,"Column":100,"Reference":"INSERT","Suggestion":"Add `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."}
                ]
            }
            """),
        ["catch_nested_guard"] = (
            "BEGIN TRY SELECT 1; END TRY BEGIN CATCH IF XACT_STATE()=-1 THROW; EXEC lab.LogOuter; BEGIN TRY SELECT " +
            "2; END TRY BEGIN CATCH EXEC lab.LogInner; END CATCH; END CATCH;",
            """
            {
                "ObjectReferences": [
                    {"Schema":"lab","Name":"LogOuter","Kind":"procedure_call","Line":1,"Column":72,"Database":null,"Server":null},
                    {"Schema":"lab","Name":"LogInner","Kind":"procedure_call","Line":1,"Column":131,"Database":null,"Server":null}
                ],
                "Diagnostics": [{"Category":"doomed_transaction_write_without_guard","Severity":"warning","Message":"CATCH executes 1 potential write operation without first checking XACT_STATE() = -1 and rethrowing. An uncommittable transaction can raise SQL error 3930 here and hide the original exception.","Line":1,"Column":126,"Reference":"EXECUTE","Suggestion":"Add `IF XACT_STATE() = -1 THROW;` before DROP, DML, SELECT INTO, CREATE TABLE, or logging procedure calls; roll back before any required logging write."}]
            }
            """),
        ["diagnostic_order"] = (
            "CREATE PROC lab.p @x int,@X int AS CREATE TABLE #t(v int); INSERT #t(v) SELECT 1,2; SELECT t.k,@z " +
            "FROM #t t; EXEC(N'SELECT 1');",
            """
            {
                "Modules": [{"Target":{"Schema":"lab","Name":"p","Type":"procedure","Line":1,"Column":1},"Parameters":[{"Name":"@x","DataType":"Int","Line":1,"Column":19},{"Name":"@X","DataType":"Int","Line":1,"Column":26}]}],
                "ColumnReferences": [
                    {"Identifiers":["v"],"Line":1,"Column":70,"Binding":null,"InconclusiveReason":null,"ScopeStartOffset":null},
                    {"Identifiers":["t","k"],"Line":1,"Column":92,"Binding":{"Kind":"temporary_table","Schema":null,"Name":"#t","Columns":["v"]},"InconclusiveReason":null,"ScopeStartOffset":84}
                ],
                "TempTables": [{"Name":"#t","Line":1,"Column":36,"Columns":["v"]}],
                "Diagnostics": [
                    {"Category":"create_or_alter_recommended","Severity":"warning","Message":"Module script uses CREATE without OR ALTER.","Line":1,"Column":1,"Reference":null,"Suggestion":"Use CREATE OR ALTER for idempotent deployment."},
                    {"Category":"duplicate_parameter","Severity":"error","Message":"Parameter '@X' is declared more than once in 'lab.p'.","Line":1,"Column":26,"Reference":"@X","Suggestion":"Use a unique name for each module parameter."},
                    {"Category":"insert_column_count_mismatch","Severity":"error","Message":"INSERT target has 1 columns but source has 2.","Line":1,"Column":60,"Reference":null,"Suggestion":"Make the INSERT target column list and SELECT/VALUES projection counts equal."},
                    {"Category":"unresolved_column","Severity":"error","Message":"Temporary table '#t' has no column 'k'.","Line":1,"Column":92,"Reference":"k","Suggestion":"Available columns: v"},
                    {"Category":"undeclared_variable","Severity":"error","Message":"Variable '@z' is referenced but not declared.","Line":1,"Column":96,"Reference":"@z","Suggestion":"Declare the variable or add it to the module parameter list."},
                    {"Category":"dynamic_sql_unverified","Severity":"warning","Message":"Dynamic SQL was detected and cannot be fully resolved by static validation.","Line":1,"Column":115,"Reference":null,"Suggestion":"Review generated SQL separately or validate a concrete expanded statement."}
                ],
                "Module": {"Schema":"lab","Name":"p","Type":"procedure","Line":1,"Column":1},
                "Parameters": [{"Name":"@x","DataType":"Int","Line":1,"Column":19},{"Name":"@X","DataType":"Int","Line":1,"Column":26}]
            }
            """),
    };
}
