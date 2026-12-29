using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SqlServerMcp.Configuration;
using SqlServerMcp.Core;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class ReadonlyGuardCorpusTests
{
    public enum Profile { Local, Cross, Linked, NoDmv, ServerDmv, SingleDatabase, PlanPeers }

    private static ReadonlySqlGuard Guard(Profile profile, string database)
    {
        var databases = new Dictionary<string, DatabaseBinding>
        {
            [database] = new() { Profile = "current" }
        };
        if (profile != Profile.SingleDatabase)
        {
            databases.Add("ReadDb", new() { Profile = profile == Profile.PlanPeers ? "plan" : "read" });
            databases.Add("PlanDb", new() { Profile = "plan" });
            databases.Add("ClosedDb", new() { Profile = "metadata-only" });
        }

        var config = new V4Config
        {
            ConfigVersion = 1,
            Profiles = new()
            {
                ["current"] = new()
                {
                    Permissions = ["SELECT", "SHOWPLAN"],
                    AllowCrossDatabase = profile is Profile.Cross or Profile.PlanPeers,
                    AllowDmvQueries = profile != Profile.NoDmv,
                    AllowServerLevelDmv = profile == Profile.ServerDmv,
                    LinkedReadServers = profile == Profile.Linked ? ["SampleLink"] : []
                },
                ["read"] = new() { Permissions = ["SELECT"] },
                ["plan"] = new() { Permissions = ["SELECT", "SHOWPLAN"] }
            },
            Connections = new()
            {
                ["corpus"] = new() { Server = "corpus.invalid", CredentialId = "unused", Databases = databases }
            }
        };
        var catalog = ConfigCompiler.Compile(config, "test.json");
        return new ReadonlySqlGuard(catalog.Targets.Single(t => t.Database == database));
    }

    [Fact]
    public void OriginalCorpusHasNoMissingOrDuplicateInputs()
    {
        var inputs = Samples().Select(s => (s.Sql, s.Profile, s.Database)).ToArray();
        Assert.Equal(241, inputs.Length);
        Assert.Distinct(inputs);
    }

    // Snapshots from 7ca41b9 with compiled V4 profiles, in query / showplan / batch order.
    // A = allowed, R = guard rejection, P = parse failure. The SHA-256 covers
    // the complete diagnostics for all three calls, including nulls for successes.
    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesOriginalGuard(string sql, string expected, Profile profile, string database)
    {
        var (actual, diagnostics) = Observe(Guard(profile, database), sql);
        Assert.True(expected == actual,
            $"{profile} (database={database})\n{sql}\nExpected {expected}\nActual {actual}\n{diagnostics}");
    }

    private static (string Summary, string Diagnostics) Observe(ReadonlySqlGuard guard, string sql)
    {
        // ScriptDom localizes its parser errors. Change only this test's execution context.
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var results = new[]
            {
                Check(() => guard.ValidateReadonlyQuery(sql)),
                Check(() => guard.ValidateShowplanQuery(sql)),
                Check(() => guard.ValidateReadonlyBatch(sql))
            };
            var status = string.Concat(results.Select(r => r.Status));
            var json = JsonSerializer.Serialize(results.Select(r => r.Error));
            if (status == Allowed)
                return (status, json);
            var digest = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            return ($"{status} {digest}", json);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }

        static (string Status, object? Error) Check(Action validate)
        {
            try
            {
                validate();
                return ("A", null);
            }
            catch (SqlMcpException ex) when (ex.ErrorCode is ErrorCodes.SqlParseFailed or ErrorCodes.SqlGuardRejected)
            {
                var error = new
                {
                    ex.ErrorCode, ex.Message, ex.Detail, ex.Hint, ex.SqlErrorNumber, ex.LineNumber, ex.Suggestions,
                    ErrorDetails = Ordered(JsonSerializer.SerializeToNode(ex.ErrorDetails))
                };
                return (ex.ErrorCode == ErrorCodes.SqlParseFailed ? "P" : "R", error);
            }
        }

        // JSON field order is immaterial. Keep every reason, including repeats and their order.
        static object? Ordered(JsonNode? node) => node switch
        {
            JsonObject obj => obj.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(p => p.Key, p => Ordered(p.Value)),
            JsonArray array => array.Select(Ordered).ToArray(),
            _ => node
        };
    }

    private sealed record Sample(string Sql, string Expected, Profile Profile = Profile.Local, string Database = "HomeDb");

    public static IEnumerable<object?[]> Cases() =>
        Samples().Select(s => new object?[] { s.Sql, s.Expected, s.Profile, s.Database });

    private const string Allowed = "AAA";
    private const string EmptyInput = "PPP ieLVznJLIlElrxcfeJidTIqLmJTmCDWx2m4q8gpJWhA=";
    private const string IfBatch = "RRA pwc0IM17aQZRSdQNLk4tQ6rMYNBH2m4ircVEsrDqcDU=";
    private const string MultipleStatements = "RRA zUN0eQD1Do0biCpKsL5rQ3P5hguC7ExFomKg7WlEYMo=";
    private const string OpenRowset = "RRR 2ptKm/v2HD8o5NY7lC7TY+fLFTUEK72O8tPnkjjo0js=";
    private const string UserType = "RRR kwkfk7wAzeGulbD6YQ+VMIFAWPCSOV4zv786DYIrXOw=";
    private const string TypeProperty = "RRR wYpFlYjhwroKSQGyCoSgMCF0GHZeQpfErnA3sINPFgM=";
    private const string SelectOnly = "ARA m6UZowrPhIepo9VVe48MKJK4IqzJvVEAvqVwHLpN4Zc=";
    private const string MetadataOnly = "RRR pdomD9kp0Ttp7Li5Wa3CBxleunBus3c/yat79FUXLRE=";
    private const string CurrentDatabase = "RRR DUMMe0K1l7pSe0c7dS1FUnRg02FM3hpBCXLClMXfuh0=";
    private const string ReadDbQualifier = "RRR rXvrbOWmXOWBceRsTJveFDgFzU4rL9+P8aeLPyX8Txg=";
    private const string CaseMismatch = "RRR yybNL5FNB3+nFjn6f/jfkobbeH2ScCbRfcUshFLiTzk=";
    private const string ServerQualifier = "RRR hOybreqVBSMjTW6oOlovCUfJwNb64NOT9rl/dj7eGjE=";
    private const string SystemDatabase = "RRR uPcRzxdYtzOALHNPbywSE2a0X1qOTheh9fAq4qwJR0A=";
    private const string QualifiedXmlColumn = "RRR o22PCa9UM15n1arIrm+fJpjge2ZZLLIwsDg2elVr4hk=";
    private const string GlobalTemp = "RRR AhKt1NFTG5GSfvmkclK3X61Ao/w3vETkaOiwZcAqlZo=";
    private const string AmbiguousValue = "RRR Uz1WdJQfgg4jJ68nSlvWL3ln4+or4UsD2CdMDuG7W+4=";
    private const string AmbiguousQuery = "RRR DSd7qNboJZL0SQH9s9tGa4xB0WgrowipwYS352gSLAA=";
    private const string QualifiedValue = "RRR HQb78LvSJMDwBzIAnpeLyxdZbQTj0vkBXrbUXeOUjEQ=";
    private const string UnsupportedXmlMethod = "RRR CKKGd969JxO4syVdkolWNuLvX7u1vmyRZQOUDD++zNE=";
    private const string SingleQueryOnly = "AAR 2PSGekISB48lTdgcUKMV1oyOVFfee6V3BR87LiuhzCY=";
    private const string UnlistedLink = "RRR U4swVEpqfpfxj6TTLReQVM/1gblZqnHO8eXKSBNanQ0=";
    private const string UnsafeUpdate = "RRR k0nyQD37OKUytNAersi02kAwerKA450+7vcXdcDVQ1A=";
    private const string UnsafeDelete = "RRR wE+gmCksiH8kizTnhZZn1KqeHiKNf+fFKIHPEDf/WEc=";
    private const string TooManyStatements = "RRR 9G7sIUlYL8kpOVXdqEqHB3mYaj5LLg5S1Jk0fmF3N0Y=";

    private static IEnumerable<Sample> Samples()
    {
        // Parse settings, statement boundaries and error priority.
        yield return new("", EmptyInput);
        yield return new("   \t\n", EmptyInput);
        yield return new("-- only a comment",
            "RRR 9rJ0CCHoR2cfGnEbd1PuScUgoS9+/vwKiBDopwn9Lsw=");
        yield return new("SELECT FROM",
            "PPP kinyLOBECAMB7oh+nckowMddVkC7d+r3Ykhy4I46g6c=");
        yield return new("SELECT 1;\nSELECT FROM;\nGO\nSELECT FROM;",
            "PPP iE45fT8KCK/QhZA1Q6B7RuEuR3Uz+p8ud/h22+LnMow=");
        yield return new("SELECT \"a string\", N'中文', N'-- EXEC dbo.p;' /* DELETE dbo.T */", Allowed);
        yield return new("SELECT * FROM \"dbo\".\"T\"",
            "PPP 14qMxeOZl3hiavngJTvp3P1zD4sf2o//SORczGslKhM=");
        yield return new("SELECT 1;\nGO\nSELECT 2;",
            "RRR m16USGGVzPIhPdsEyphzHUeDRTA1VlUvYoU38CdmTeE=");
        yield return new("SELECT 1; SELECT 2;", MultipleStatements);
        yield return new("SELECT 1 INTO #t;",
            "RRR sHeO/eOQW/TKMKhcF4AdYU8qV6/5PQcvqNaMDnsBpJA=");
        yield return new("SELECT id INTO dbo.T FROM OtherDb.dbo.Items;",
            "RRR VINI6WC5U3sIOi7vDzVl2LfC9tdtLvi34UpU+6VpTg0=");
        yield return new("DELETE FROM dbo.T",
            "RRR M/lYR2/ASvT59rJPLA0y9syCfs0qZKio/I+2r0EuHzc=");
        yield return new("EXEC dbo.p",
            "RRR LAX2AIjXbxyvDZb5bSpmxHwAkkgzaG7D/gnt1CluLGo=");
        yield return new("SELECT @id = 1",
            "AAR 7f9YmrPJx2Qqw88Mlzt4EC+Zc4QUvCIjb/FW/4tWX/o=");
        yield return new("(SELECT 1 UNION ALL SELECT 2)", Allowed);

        // Local rowsets and expressions, plus unsupported sources and types.
        foreach (var sql in new[]
        {
            "SELECT TOP (5) i.id, i.* FROM dbo.Items AS i LEFT JOIN dbo.Other AS o ON o.id=i.id",
            "WITH x AS (SELECT id FROM dbo.Items) SELECT * FROM x JOIN (VALUES (1)) v(id) ON x.id=v.id",
            "SELECT * FROM (SELECT id FROM #t) AS q CROSS JOIN @t AS v",
            "SELECT * FROM OPENJSON(N'[1]') j CROSS APPLY STRING_SPLIT('a,b', ',') s CROSS JOIN GENERATE_SERIES(1,2) g",
            "SELECT * FROM OPENXML(@n, '/x') WITH (id int)",
            "SELECT * FROM dbo.Items PIVOT (SUM(id) FOR label IN ([x])) p",
            "SELECT * FROM dbo.Items UNPIVOT (v FOR label IN ([x],[y])) u",
            "SELECT * FROM dbo.fn(1) f CROSS APPLY dbo.fn(f.id) t",
            "SELECT * FROM CHANGETABLE(CHANGES dbo.Items, 0) c",
            "SELECT * FROM CHANGETABLE(VERSION dbo.Items, (id), (1)) c",
            "SELECT * FROM FREETEXTTABLE(dbo.Items, label, 'sample') f",
            "SELECT * FROM SEMANTICKEYPHRASETABLE(dbo.Items, *) s",
            "SELECT CAST('x' AS SYSNAME), CONVERT([SyS].[SySnAmE], 'y'), dbo.f(1), $PARTITION.p(1)"
        })
            yield return new(sql, Allowed);

        yield return new("SELECT * FROM PREDICT(MODEL = @m, DATA = dbo.Items AS i) WITH (score float) AS p",
            "RRR rjhaU5Xwb7JfhjJ0JGlICqiShpAVe95PdiWkn4GkZjA=");
        yield return new("SELECT * FROM ::fn_sample(1)",
            "RRR UizIw0ZsU63xQpdOuTEjvV3N/89sRdI18VZoefxkgPI=");
        yield return new("SELECT * FROM OPENROWSET(BULK 'unused.txt', SINGLE_CLOB) AS t", OpenRowset);
        yield return new("SELECT * FROM OPENROWSET(PROVIDER='CosmosDB', CONNECTION='sample', OBJECT='items') AS r", OpenRowset);
        yield return new("SELECT * FROM OPENROWSET(SAMPLE, 1) AS r", OpenRowset);
        yield return new("SELECT * FROM OPENDATASOURCE('sample', 'sample').HomeDb.dbo.Items",
            "RRR esin5othNsXrxlA8TNf5IOgJ4j2dVkQUZyjj0RusarQ=");
        yield return new("SELECT NEXT VALUE FOR dbo.Seq",
            "RRR qvvvBvOTMjvqxwMZmQAmLBXmmdKkPyOpwLSMpaAqTSo=");
        yield return new("SELECT CAST('x' AS dbo.sysname)", UserType);
        yield return new("SELECT * FROM OPENJSON(N'[]') WITH (x dbo.Kind)", UserType);
        yield return new("SELECT dbo.Kind::Parse('x')",
            "RRR O/epMo5EC2jfL2YZgdHUqraREqi9tpWzq2s6H08lAaQ=");
        yield return new("SELECT dbo.Kind::Label", TypeProperty);

        // The same permission difference must surface through every kind of reference.
        foreach (var template in new[]
        {
            "SELECT * FROM {0}.dbo.Items",
            "SELECT * FROM {0}..Items",
            "SELECT 1 WHERE EXISTS (SELECT 1 FROM {0}.dbo.Items)",
            "SELECT (SELECT {0}.dbo.Items.id) FROM dbo.Items",
            "SELECT {0}.dbo.Items.* FROM dbo.Items",
            "SELECT {0}.dbo.f(1)",
            "SELECT * FROM {0}.dbo.f(1)",
            "SELECT {0}.$PARTITION.p(1)",
            "SELECT * FROM dbo.Items PIVOT ({0}.dbo.f(id) FOR label IN ([x])) p",
            "SELECT * FROM CHANGETABLE(CHANGES {0}.dbo.Items, 0) c",
            "SELECT * FROM CHANGETABLE(VERSION {0}.dbo.Items, (id), (1)) c",
            "SELECT * FROM OPENXML(@n, '/x') WITH {0}.dbo.Items",
            "SELECT * FROM CONTAINSTABLE({0}.dbo.Items, label, 'sample') f",
            "SELECT * FROM SEMANTICKEYPHRASETABLE({0}.dbo.Items, *) s",
            "SELECT {0}.doc.value('(/x)[1]', 'int') FROM dbo.Items AS {0}"
        })
        {
            yield return new(string.Format(template, "ReadDb"), SelectOnly, Profile.Cross);
            yield return new(string.Format(template, "PlanDb"), Allowed, Profile.Cross);
            yield return new(string.Format(template, "ClosedDb"), MetadataOnly, Profile.Cross);
        }

        yield return new("SELECT * FROM [HomeDb].[dbo].[Items]", CurrentDatabase);
        yield return new("SELECT * FROM [HomeDb].[dbo].[Items]", CurrentDatabase, Profile.SingleDatabase);
        yield return new("SELECT * FROM [HomeDb].[dbo].[Items]",
            "RRR MxsgsFeplOMBMnwqbY7NuAmpdlxrsqpr6j0CCw0H2EA=", Profile.SingleDatabase, "ReadDb");
        yield return new("SELECT * FROM ReadDb.dbo.Items",
            "RRR uKWOtYf+AlBRCC3VNI6nxWhgheiS/VVDuy1k1CKelUo=", Profile.SingleDatabase, "ReadDb");
        yield return new("SELECT * FROM ReadDb.dbo.Items", ReadDbQualifier);
        yield return new("SELECT * FROM ReadDb.dbo.Items", ReadDbQualifier, Profile.SingleDatabase, "readdb");
        yield return new("SELECT * FROM HomeDb..Items", Allowed, Profile.Cross);
        yield return new("SELECT * FROM ReadDb.dbo.Items", ReadDbQualifier, Profile.SingleDatabase);
        yield return new("SELECT * FROM ReadDb.dbo.Items", Allowed, Profile.PlanPeers);
        yield return new("SELECT * FROM readdb.dbo.Items", CaseMismatch, Profile.Cross);
        yield return new("SELECT * FROM readdb.dbo.Items", CaseMismatch, Profile.PlanPeers);
        yield return new("SELECT * FROM OtherDb.dbo.Items",
            "RRR ZVXzmJnU0o9FkXgYk1B83uAKnu2Cq4inZPKm1TGR6u4=", Profile.Cross);
        yield return new("SELECT * FROM [ ].dbo.Items",
            "RRR ygqFdBMAraPwWMlXAJ8wm38RVzWbKqpHLRCcBmnbUhc=", Profile.Cross);
        yield return new("SELECT * FROM dbo.[ ]",
            "RRR t5HmAI74z9AJVPhcRg/vOFN72WLa6a8prTPaN9waFTo=");
        yield return new("SELECT * FROM Link.PlanDb.dbo.Items", ServerQualifier, Profile.Cross);
        yield return new("SELECT Link.PlanDb.dbo.Items.id FROM dbo.Items", ServerQualifier, Profile.Cross);
        yield return new("SELECT Link.PlanDb.dbo.Items.* FROM dbo.Items",
            "PPP Ir9xuOxBxy0MsXUypbfARQvSb3Qab+zrnANUzpTrXVM=", Profile.Cross);
        yield return new("SELECT Link.PlanDb.dbo.fn(1)",
            "RRR ZEy6jqEy0C9lVDcK59Msm/7yFqFahM8JR7vTWwvi70E=", Profile.Cross);
        yield return new("SELECT * FROM master.sys.objects", SystemDatabase, Profile.Cross);
        yield return new("SELECT * FROM master.sys.objects", SystemDatabase);
        yield return new("SELECT * FROM [MaStEr ].sys.objects",
            "RRR GZFObCEDCvlYShuwCrzW1YSAq3AgTWJEsw5YLgK4O74=", Profile.Cross);
        yield return new("SELECT * FROM tempdb..#t",
            "RRR t3PkFXq0EJGa8kd7HCqcwMoUAfVzqPOsgOJwElcL1Q8=");
        yield return new("SELECT * FROM ##shared", GlobalTemp);
        yield return new("SELECT * FROM Link.PlanDb.dbo.##shared", GlobalTemp, Profile.Cross);

        // XML aliases depend on the enclosing FROM, method name, arity and argument shape.
        foreach (var (sql, expected) in new[]
        {
            ("SELECT i.doc.value('(/x)[1]', 'int') FROM dbo.Items AS i", AmbiguousValue),
            ("SELECT i.doc.value(\".\", \"int\") FROM dbo.Items AS i", AmbiguousValue),
            ("SELECT i.doc.query('/x') FROM dbo.Items AS i", AmbiguousQuery),
            ("SELECT i.doc.exist('/x') FROM (dbo.Items i JOIN dbo.Other o ON o.id=i.id)",
                "RRR 3hpy7sIJgp+rkVYhViLiaKiYU9XoLx+lp+3uMBYyyWs="),
            ("SELECT n.item.value('.', 'int') FROM @doc.nodes('/x') n(item)",
                "RRR Ok9VkKNlWM8FoF4KDv+yvDyTTomACIUxnRhBJYyoPM4="),
            ("SELECT (SELECT 1 FROM dbo.Other o), i.doc.query('/x') FROM dbo.Items i", AmbiguousQuery)
        })
        {
            yield return new(sql, expected);
            yield return new(sql, expected, Profile.SingleDatabase);
        }
        yield return new("SELECT (i.doc).value('(/x)[1]', 'int'), (i.doc).exist('/x'), (i.doc).query('/x') FROM dbo.Items i", Allowed);
        yield return new("SELECT @doc.exist('/x'), (n.item).value('.', 'int') FROM @doc.nodes('/x') n(item)", Allowed);
        yield return new("SELECT dbo.Items.doc.value('.', 'int') FROM dbo.Items", QualifiedXmlColumn, Profile.SingleDatabase);
        yield return new("SELECT dbo.Items.doc.value('.', 'int') FROM dbo.Items", QualifiedXmlColumn);
        yield return new("SELECT i.doc.value('.', 'int') FROM dbo.Items i",
            "RRR zzSZ4V2wqHRroSMx8tzhaBwfeoiNbTVByThhcbtMsz4=", Profile.Cross);
        yield return new("SELECT i.doc.value('.', 'int') FROM dbo.Items i",
            "RRR wDcqMvQshAv7LTgPgHENZOJhzjMzuwGb2OdFAjZxHgw=", Profile.SingleDatabase, "i");
        yield return new("SELECT i.doc.value(1) FROM dbo.Items i", QualifiedValue);
        yield return new("SELECT i.doc.value(@path, 'int') FROM dbo.Items i", QualifiedValue);
        yield return new("SELECT i.doc.Value('.', 'int') FROM dbo.Items i",
            "RRR MMfedX4PePIGOnpxyILvpxwhCC9buSZhMFLAQRUwX38=");
        yield return new("SELECT i.doc.value('.', 'int') WHERE EXISTS (SELECT 1 FROM dbo.Items i)", QualifiedValue);
        yield return new("SELECT (i.doc).custom() FROM dbo.Items i", UnsupportedXmlMethod);
        yield return new("SELECT @doc.modify('/x')", UnsupportedXmlMethod);
        yield return new("SELECT * FROM dbo.Items i CROSS APPLY ClosedDb.doc.nodes('/x') AS n(item)",
            "RRR 3uvbUQg8EHGdVCRuVnJJdPCpNCsAwEMB3ZcBePHp2vE=");

        yield return new("SELECT i.doc.query('/x') FROM dbo.Items AS I",
            "RRR 6F3Lyh/lrEWWBrBPv/uTUqBiz8syYVYAg8c3FRk4yDg=", Profile.SingleDatabase);
        yield return new("SELECT i.doc.value('.', 'int') FROM dbo.Items i WHERE EXISTS (SELECT 1 FROM dbo.Items o)", AmbiguousValue);
        yield return new("SELECT i.doc.query('/x') FROM dbo.Items i; SELECT i.doc.query('/x')",
            "RRR gGZEFxNR2kHhnbaK2f8YCEFkZQmEmvTwkwYrh3hWmI8=");
        yield return new("SELECT @item.Label", TypeProperty);

        // DMV policies and their exceptions.
        foreach (var name in new[] { "exec_requests", "os_wait_stats", "server_services", "io_pending_io_requests", "tran_locks" })
            yield return new($"SELECT * FROM sys.dm_{name}", Allowed, Profile.ServerDmv);
        yield return new("SELECT * FROM SYS.DM_EXEC_REQUESTS",
            "RRR l46RImA9WaEYB1B6C00ityYfGEoG+KJr0MzRI5uT2TU=");
        yield return new("SELECT * FROM sys.dm_os_wait_stats",
            "RRR smtInZ432jmupf9V3s5UI4Q7Tk8Fsgdm3FM2p/hN418=");
        yield return new("SELECT * FROM sys.dm_server_services",
            "RRR ts6lCi5KO1w6iaeH1LJclDVQVJUnkz42v1hil0HVDZI=");
        yield return new("SELECT * FROM sys.dm_io_pending_io_requests",
            "RRR 6khrC+q0QHWbAFA5G6Ua0VcT70S43tLCdquEcEloMfc=");
        yield return new("SELECT * FROM sys.dm_tran_locks",
            "RRR CuH3hlAnqwEk5/B8PfNaMwc3eHpwazVguzB6yED067Q=");
        yield return new("SELECT * FROM sys.dm_db_partition_stats", Allowed);
        yield return new("SELECT * FROM sys.dm_db_partition_stats",
            "RRR kFveOSyUMQxd5obunMWi/PzCY85EXyUcGc+taEKm3Ws=", Profile.NoDmv);
        yield return new("SELECT * FROM sys.dm_exec_describe_first_result_set(N'SELECT 1',NULL,0)", Allowed);
        yield return new("SELECT * FROM sys.dm_exec_describe_first_result_set(N'SELECT 1',NULL,0)",
            "RRR GtOqPaOBMMoc6ykrr4y6XTuDDm7nc67/8Qwm2i5XP1k=", Profile.NoDmv);
        yield return new("SELECT * FROM PlanDb.sys.dm_exec_requests",
            "RRR joSybgzoIQzkBqW8HTbEyy/3Hnue2oXaUqSC8YSEZiQ=", Profile.Cross);

        yield return new("SELECT * FROM sys.dm_exec_requests",
            "RRR vB7BB9nw6ENF5ajkl8C+cu2KqHA3vjTkgJwytQqWueo=", Profile.NoDmv);
        yield return new("SELECT * FROM sys.dm_db_index_usage_stats", Allowed);

        // Recursive validation is local to each OPENQUERY sibling. A batch never recurses.
        foreach (var remote in new[]
        {
            "SELECT 1",
            "SELECT * FROM RemoteDb.dbo.Items",
            "WITH c AS (SELECT * FROM ClosedDb.dbo.Items) SELECT * FROM c"
        })
            yield return new($"SELECT * FROM OPENQUERY(SampleLink, '{remote}')", SingleQueryOnly, Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1')", UnlistedLink, Profile.SingleDatabase);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1')", UnlistedLink);
        yield return new("SELECT * FROM OPENQUERY(samplelink, 'SELECT 1')", UnlistedLink, Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1') a CROSS JOIN OPENQUERY(SampleLink, 'SELECT 2') b", SingleQueryOnly, Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1') a CROSS JOIN OPENQUERY(OtherLink, 'SELECT 2') b", UnlistedLink, Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM OPENQUERY(SampleLink, ''SELECT 1'')')",
            "RRR sKmFwopj77pxN/xoalmRpTsJDQOx3NM30tKc9qRF7nk=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM master.sys.objects')",
            "RRR HVZeNNG4gAOsJc/uwtpXU8yMrOY0X4dq0U9iH8GNA4I=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM Link.RemoteDb.dbo.Items')",
            "RRR xo6z8/BhWvwM4MAN0iZIni8Qd5LwdDFnEB57tisdtko=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM ReadDb.dbo.Items')", UnlistedLink, Profile.PlanPeers);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT NEXT VALUE FOR dbo.Seq')",
            "RRR 3DsGoB64xUtRnfkh0h778r5S7L4vuuUJ82LBdQgkBI0=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1 INTO #t')",
            "RRR PnsC5TiJLL7uf+c+G3Q3JKMAj/bdR2/zS4t3Mc05wWg=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT 1; SELECT 2')",
            "RRR Ry+jfd/5fjC4PfoKwPtEH7rfxxQbZWscQCaJUp0om/c=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'DELETE FROM dbo.T')",
            "RRR MdJWhpKylbrqnvN56hM0AdP5fuLj9eC06fOyJsrgZ5w=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT FROM')",
            "RRR x6eb7ZeclI4pv+y6jom7AGrkOcf/9kt6IKizg9+dRcY=", Profile.Linked);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, '')",
            "RRR Phtg/BHDvWb10QAnGYNLqlkt6ynXaaDcLum5hIQ5YWI=", Profile.Linked);

        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM OtherDb.dbo.Items')", UnlistedLink, Profile.PlanPeers);
        yield return new("SELECT * FROM OPENQUERY(SampleLink, 'SELECT * FROM RemoteDb.dbo.T') a JOIN OtherDb.dbo.T b ON 1=1",
            "RRR tsWkE92oENjaCVUp3bwFV2XbYCTJqhABdMRxSOdxgGo=", Profile.Linked);

        // The statement visitor checks both branches and allows only local temporary state.
        foreach (var sql in new[]
        {
            "DECLARE @v int; SET @v = 2; SELECT @v",
            "DECLARE @v sysname; CREATE TABLE #t (s Sys.SysName); SELECT @v FROM #t",
            "SET NOCOUNT, ANSI_NULLS, ARITHABORT, CONCAT_NULL_YIELDS_NULL, XACT_ABORT OFF; SET QUOTED_IDENTIFIER ON; SELECT 1",
            "CREATE TABLE #t(id int); CREATE INDEX ix ON #t(id); INSERT #t VALUES(1); SELECT * FROM #t",
            "SELECT 1 AS id INTO #t; TRUNCATE TABLE #t; SELECT * FROM #t; DROP TABLE IF EXISTS #t, [#u]",
            "DECLARE @t TABLE (id int); INSERT @t VALUES(1); UPDATE @t SET id=2; DELETE FROM @t; SELECT * FROM @t",
            "INSERT #t OUTPUT inserted.id INTO @u SELECT id FROM dbo.Items; SELECT 1",
            "UPDATE #t SET id=2 OUTPUT inserted.id INTO #u; SELECT 1",
            "UPDATE t SET id=2 FROM (#t t JOIN dbo.Items i ON t.id=i.id); SELECT 1",
            "DELETE t FROM @t t WHERE t.id=1; SELECT 1",
            "WITH c AS (SELECT id FROM #t) UPDATE c SET id=2; SELECT 1",
            "WITH c AS (SELECT id FROM @t) DELETE FROM c; SELECT 1",
            "WITH c AS (SELECT id FROM #t) UPDATE t SET id=2 FROM c AS t; SELECT 1",
            "WITH c AS (SELECT id FROM #t) DELETE c FROM c; SELECT 1"
        })
            yield return new(sql, MultipleStatements);

        yield return new("DECLARE @v int; SELECT @v=1;",
            "RRR 1RgE1An9obaFCsfWq7Sal+wb2ad347rgHQbbH9ywMfo=");
        yield return new("IF 1=1 BEGIN SELECT 1 INTO #t; END",
            "RRR sA6Bne4Pm5tFnqbTNSaZbmVSRAjyRmrIsH+HmpIFU4Q=");
        yield return new("BEGIN TRAN; SELECT 1; ROLLBACK TRAN;",
            "RRR PhVQOzMDvj+uY68QLJsJK/0HPixpX8N4vPeNltgIfCI=");
        yield return new("DECLARE @s nvarchar(max)=N'SELECT 1'; EXEC(@s); SELECT 1;",
            "RRR j9dmXeDJAJ9o9d/ZbpcymrMdZnMKqdhIEYZrfTS4Brk=");
        yield return new("IF 1=1 SELECT 1; ELSE BEGIN DELETE FROM dbo.T; END",
            "RRR 46e72IwoIJJJyMPx7uBU4c35dPo4VhBdzFXXPmC6Q5I=");
        yield return new("IF EXISTS (SELECT 1 FROM OtherDb.dbo.Items) SELECT 1;",
            "RRR SPTbCGXqUfh153290VhmF9Ur4drn3uDfLA6WfSNv+/w=");
        yield return new("WHILE 1=1 SELECT 1;",
            "RRR CPjcOYKfF3jnmtKhBmvZlUeAryn7VLmqyftBX5do1/4=");
        yield return new("SET NOCOUNT, FORCEPLAN ON; SELECT 1;",
            "RRR WADxWUFOGL0GHI2/4U+LW+ek0Z12fG0wfAX5uzutmOw=");
        yield return new("SET LOCK_TIMEOUT 0; SELECT 1;",
            "RRR kGfBbOmimJ/QK/eM+Z1HntlBCDKKvXglPwMPPF/VDio=");
        yield return new("CREATE TABLE dbo.#t (id int); SELECT 1;",
            "RRR orxRLavoegzqgl4mmNlZFFfyExXI6qVmBNjRH7oUhqA=");
        yield return new("CREATE INDEX ix ON dbo.T(id); SELECT 1;",
            "RRR 2NeU5a69fuRi0IHEzCUgqHC2M1SdNMCBK6EhNPQLt9Q=");
        yield return new("TRUNCATE TABLE [#]; SELECT 1;",
            "RRR X0McQTPNQwFO/FSumFlGo66+9874jITO4c6ZJnVgv2A=");
        yield return new("DROP TABLE #t, dbo.T; SELECT 1;",
            "RRR wi8cEKLUric2Etac9NU3CVuPWvKVdBRZrY4HhviJrPY=");
        yield return new("SELECT 1 AS id INTO dbo.#t; SELECT 1;",
            "RRR 5whD7npnzblxr1ZrSNCpFIV6jnppKFFo1SNX+uZFA/4=");
        yield return new("CREATE TABLE ##t(id int); SELECT * FROM ##t;",
            "RRR 5H7MpnQbdLAgRLdWnOGciPARhLfqWmO/TSzOBNFi3Os=");
        yield return new("INSERT ##t VALUES(1); SELECT 1;",
            "RRR gBHWWT11ZOsPicVCZfijsK216DqHDvJyMAjDv/7X/1g=");
        yield return new("INSERT dbo.T VALUES(1); SELECT 1;",
            "RRR JY8Dk8fKN8OI52c7qleW5Y3rjRDZ2tXni+UkYtaKHjo=");
        yield return new("INSERT #t EXEC dbo.p; SELECT 1;",
            "RRR vZep5NW8THaHQRs4cEUdvBDt/xEbzCl+F4YgfSJsvUk=");
        yield return new("INSERT #t SELECT id FROM (DELETE FROM #u OUTPUT deleted.id) AS d(id); SELECT 1;",
            "RRR hsRQ875Xh7cLZMOC0Z4F5uywO/bOMjzA+e677R3uUCI=");
        yield return new("UPDATE #t SET id=2 OUTPUT inserted.id INTO dbo.T; SELECT 1;",
            "RRR GhOFkkCVi9TJ3IStunaxm//odpqj21LcnPH8HiGt9U8=");
        yield return new("UPDATE #t SET id=2 FROM dbo.T AS [#t]; SELECT 1;",
            "RRR lcSiFB93u5Mr7Ea6qoBgZiMfaWJfrLGU+Qu2fxBiVRs=");
        yield return new("WITH [#t] AS (SELECT id FROM dbo.T) DELETE FROM #t; SELECT 1;",
            "RRR 9XcDWnqLgLt14io32dJKMKxCGxeNW+sVV2+uJkiQWkg=");
        foreach (var sql in new[]
        {
            "UPDATE dbo.T SET id=1; SELECT 1;",
            "UPDATE T SET id=1 FROM #t AS t; SELECT 1;",
            "UPDATE t SET id=1 FROM #t t JOIN #u t ON t.id=t.id; SELECT 1;",
            "UPDATE t SET id=1 FROM dbo.T a CROSS APPLY (SELECT id FROM #u t) nested; SELECT 1;",
            "WITH t AS (SELECT id FROM #t) UPDATE t SET id=1 FROM (SELECT id FROM dbo.T) t; SELECT 1;"
        })
            yield return new(sql, UnsafeUpdate);

        foreach (var sql in new[]
        {
            "DELETE t FROM dbo.T t; SELECT 1;",
            "WITH t AS (SELECT id FROM #t) DELETE FROM T; SELECT 1;",
            "WITH t AS (SELECT id FROM #t) DELETE t FROM dbo.T AS T; SELECT 1;",
            "WITH t AS (SELECT id FROM dbo.T) DELETE FROM t; SELECT 1;",
            "WITH t AS (SELECT id FROM #t), u AS (SELECT id FROM t) DELETE FROM u; SELECT 1;",
            "WITH t AS (SELECT id FROM #t UNION ALL SELECT id FROM #u) DELETE FROM t; SELECT 1;",
            "WITH t AS (SELECT * FROM #t JOIN #u ON #t.id=#u.id) DELETE FROM t; SELECT 1;"
        })
            yield return new(sql, UnsafeDelete);

        var limit = "IF 1=1 BEGIN " + string.Concat(Enumerable.Repeat("SELECT 1; ", 147)) + "END ELSE SELECT 2;";
        yield return new("IF 1=1 BEGIN SELECT 1 INTO #t; END ELSE SELECT 2", IfBatch);
        yield return new(limit, IfBatch);
        yield return new(limit + " SELECT 3;", TooManyStatements);
        yield return new(limit + " DELETE FROM dbo.T;", TooManyStatements);

        yield return new("CREATE TABLE #t (id dbo.Kind); SELECT * FROM #t;",
            "RRR Us/+3guR1rTTZ6FVDpaq5WIJ+pOe99yFXYMi5CK62d4=");
        yield return new("DECLARE @i int; IF EXISTS (SELECT 1) BEGIN SELECT @i=2; END",
            "RRR zqBDgFPilSlEOXtJOu+kj69gV2gjbkcnqZHInXGPGmw=");
        yield return new("WITH t AS (SELECT id FROM #t) UPDATE t SET id=1; DELETE FROM t; SELECT 1;",
            "RRR NuLv8j+tpee4ok/8/yuCV2hRzUwVt5T8nvO023QiILA=");
        yield return new("WITH c AS (SELECT id FROM #t), c AS (SELECT id FROM #u) DELETE FROM c; SELECT 1;", UnsafeDelete);
        yield return new("SET QUOTED_IDENTIFIER ON; SELECT * FROM \"dbo\".\"Items\";", MultipleStatements);
        yield return new("SELECT 1;\nGO\nDELETE FROM dbo.T; EXEC dbo.p;",
            "RRR ZRlGT0BPP1pGbICen7aQchDRrx41m2b6SRXkAdSTR70=");
        yield return new("SELECT id FROM ##t; SELECT id FROM ##t;",
            "RRR q8osWRUAGpXXxiXflPqET0096vdvD75TrT/8yLRoEUw=");
        yield return new("IF EXISTS (SELECT 1 FROM sys.dm_exec_requests) SELECT 1;",
            "RRR gWVRO1vXoxdfHgsAV1nDsIcglPzmRXlgN/TfWvFsBg4=");

        yield return new("TRUNCATE TABLE Link.HomeDb.dbo.#t; SELECT 1;",
            "PPP B2tBivbN7de7fazTtv+rYYmfPnmNHMrZx1hS5kwumYk=");
        yield return new("UPDATE #t SET id=2 OUTPUT inserted.id INTO ##u; SELECT 1;",
            "RRR Nrg8i6v9AzqFrgd/dDZUFL3zieFqP7DGYHvEUPrSzzk=");

        // Query errors retain duplicates. Batch errors are statement-first and de-duplicated.
        yield return new("SELECT NEXT VALUE FOR dbo.S, NEXT VALUE FOR dbo.S FROM ##t",
            "RRR ZMbWHaVEKVLPdVEQUbmUQDmlwjDFidoIC32xcVDWjFo=");
        yield return new("SELECT i.doc.query('/x'), ClosedDb.dbo.f(1) FROM dbo.Items i",
            "RRR emdiMvnJeesWqQjPnk38F4NKQKtL20ocK4tqnuDjJZ4=", Profile.Cross);
        yield return new("SELECT ClosedDb.dbo.f(1), i.doc.query('/x') FROM dbo.Items i",
            "RRR gM3Z4wMjwjknc2ggfaxGDQj60m8U2x4HvpNc0EHQ/+Q=", Profile.Cross);
        yield return new("UPDATE dbo.T SET id=1; DELETE FROM dbo.U; UPDATE dbo.T SET id=2; SELECT * FROM OtherDb.dbo.T JOIN ##u ON 1=1",
            "RRR Ixnp+pByd5yPjURXgarS5FYHG1QhrGOvcPfDiK775qg=");
        yield return new("INSERT dbo.T EXEC dbo.p; UPDATE ##t SET id=1; DELETE FROM dbo.T;",
            "RRR aUzhV8EQ15jzDVmmODbhFCOmXHpE3rob4JUdzLeKcQw=");
    }
}
