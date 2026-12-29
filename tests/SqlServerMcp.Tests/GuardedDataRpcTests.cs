using System.Data;
using System.Data.SqlTypes;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlServerMcp.Configuration;
using SqlServerMcp.DataAccess;
using SqlServerMcp.Infrastructure;
using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class GuardedDataRpcTests
{
    private static readonly DatabasePolicy Execute = new("sample", new PermissionProfile
    {
        Permissions = ["EXECUTE"],
        AllowedProcedures = ["demo.Seed"],
        ProcedureSchemas = ["jobs"]
    }, []);

    private static GuardedDataProcedure Call(string json)
        => GuardedDataProcedure.Authorize("demo.Seed", JsonSerializer.Deserialize<JsonElement>(json), Execute);

    [Theory]
    [InlineData("demo.Seed", "[demo].[Seed]")]
    [InlineData("[demo].[Seed]", "[demo].[Seed]")]
    [InlineData("[jobs].Stage", "[jobs].[Stage]")]
    [InlineData("jobs.导入", "[jobs].[导入]")]
    public void BindsOnlyTheAuthorizedTwoPartNameAsAnRpc(string name, string expected)
    {
        var call = GuardedDataProcedure.Authorize(name, null, Execute);
        using var connection = new SqlConnection();
        using var command = Assert.IsType<SqlCommand>(WriteCommands.Create(connection, null, string.Empty, 19));
        var status = WriteCommands.ConfigureRpc(command, call.Schema, call.Name, call.Parameters);
        Assert.Equal(CommandType.StoredProcedure, command.CommandType);
        Assert.Equal(expected, command.CommandText);
        Assert.Equal(19, command.CommandTimeout);
        Assert.Same(status, Assert.Single(command.Parameters.Cast<SqlParameter>()));
        Assert.Equal("@__returnCode", status.ParameterName);
        Assert.Equal(SqlDbType.Int, command.Parameters[0].SqlDbType);
        Assert.Equal(ParameterDirection.ReturnValue, status.Direction);
        Assert.Empty(call.Parameters);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Seed")]
    [InlineData("demo.seed")]
    [InlineData("demo.NotListed")]
    [InlineData("other.Seed")]
    [InlineData("db.jobs.Stage")]
    [InlineData("server.db.jobs.Stage")]
    [InlineData("jobs..Stage")]
    [InlineData("[jobs].[db.dbo.Stage]")]
    [InlineData("jobs.[Stage]]extra]")]
    [InlineData("jobs.[Stage ]")]
    [InlineData("jobs.#Stage")]
    [InlineData("jobs.Stage;1")]
    [InlineData("jobs.Stage\0")]
    [InlineData("jobs.Stage --")]
    [InlineData("jobs.Stage; EXEC jobs.Other")]
    [InlineData("jobs./* comment */Stage")]
    [InlineData("jobs.Stage @x=1")]
    public void RejectsAmbiguousNamesExtraTokensAndUnlistedTargets(string name)
    {
        var error = Assert.Throws<SqlMcpException>(() => GuardedDataProcedure.Authorize(name, null, Execute));
        Assert.Equal(ErrorCodes.SqlGuardRejected, error.ErrorCode);
    }

    [Fact]
    public void NeitherProcedureDeploymentNorSystemSchemaGrantsAuthorizeSystemCalls()
    {
        var deployment = new DatabasePolicy("example", new PermissionProfile
        {
            Permissions = ["PROCEDURE"], AllowedProcedures = ["demo.Seed"]
        }, []);
        var system = new DatabasePolicy("example", new PermissionProfile
        {
            Permissions = ["EXECUTE"], ProcedureSchemas = ["sys"]
        }, []);

        Assert.Throws<SqlMcpException>(() => GuardedDataProcedure.Authorize("demo.Seed", null, null));
        Assert.Throws<SqlMcpException>(() => GuardedDataProcedure.Authorize("demo.Seed", null, deployment));
        Assert.Throws<SqlMcpException>(() => GuardedDataProcedure.Authorize("sys.sp_executesql", null, system));
    }

    [Fact]
    public void ScalarsAreTypedAndValuesAreNeverAppendedToCommandText()
    {
        var call = Call("""
            {"id":1,"@other":4294967297,"flag":true,"missing":null,"text":"'; EXEC jobs.Other --",
             "amount":12345678901234567890.123456789012345678}
            """);
        using var command = new SqlCommand();
        var status = WriteCommands.ConfigureRpc(command, call.Schema, call.Name, call.Parameters);
        Assert.Equal("[demo].[Seed]", command.CommandText);
        Assert.Same(status, command.Parameters[0]);
        var inputs = command.Parameters.Cast<SqlParameter>().Skip(1).ToArray();
        Assert.Equal(["@id", "@other", "@flag", "@missing", "@text", "@amount"], inputs.Select(p => p.ParameterName));
        Assert.Equal([SqlDbType.Int, SqlDbType.BigInt, SqlDbType.Bit, SqlDbType.NVarChar, SqlDbType.NVarChar,
            SqlDbType.Decimal], inputs.Select(p => p.SqlDbType));
        Assert.All(inputs, p => Assert.Equal(ParameterDirection.Input, p.Direction));
        Assert.Equal(1, command.Parameters["@id"].Value);
        Assert.Equal(4294967297L, command.Parameters["@other"].Value);
        Assert.Equal(true, command.Parameters["@flag"].Value);
        Assert.Null(call.Parameters[3].Value);
        Assert.Same(DBNull.Value, command.Parameters["@missing"].Value);
        Assert.Equal(-1, command.Parameters["@missing"].Size);
        Assert.Equal("'; EXEC jobs.Other --", command.Parameters["@text"].Value);
        Assert.Equal(-1, command.Parameters["@text"].Size);
        var amount = command.Parameters["@amount"];
        Assert.Equal(38, amount.Precision);
        Assert.Equal(18, amount.Scale);
        Assert.Equal("12345678901234567890.123456789012345678", Assert.IsType<SqlDecimal>(amount.Value).ToString());
    }

    [Fact]
    public void ExplicitTypesSupportSqlNullDatesOffsetsBinaryAndGuids()
    {
        var call = Call("""
            {"id":{"type":"int","value":null},"day":{"type":"date","value":"2024-02-29"},
             "time":{"type":"datetime2","value":"2025-01-02T03:04:05.1234567"},
             "at":{"type":"datetimeoffset","value":"2025-01-02T03:04:05+08:00"},
             "binary":{"type":"varbinary","value":"AQID"},
             "ref":{"type":"uniqueidentifier","value":"00000000-0000-0000-0000-000000000000"},
             "ratio":{"type":"float","value":1e-4}}
            """);
        using var command = new SqlCommand();
        WriteCommands.ConfigureRpc(command, call.Schema, call.Name, call.Parameters);
        var inputs = command.Parameters;
        Assert.Equal([SqlDbType.Int, SqlDbType.Date, SqlDbType.DateTime2, SqlDbType.DateTimeOffset,
            SqlDbType.VarBinary, SqlDbType.UniqueIdentifier, SqlDbType.Float],
            inputs.Cast<SqlParameter>().Skip(1).Select(p => p.SqlDbType));
        Assert.Same(DBNull.Value, inputs["@id"].Value);
        Assert.Equal(new DateTime(2024, 2, 29), inputs["@day"].Value);
        Assert.Equal(7, inputs["@time"].Scale);
        Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5).AddTicks(1234567), inputs["@time"].Value);
        Assert.Equal(7, inputs["@at"].Scale);
        Assert.Equal(TimeSpan.FromHours(8), Assert.IsType<DateTimeOffset>(inputs["@at"].Value).Offset);
        Assert.Equal(-1, inputs["@binary"].Size);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<byte[]>(inputs["@binary"].Value));
        Assert.Equal(Guid.Empty, inputs["@ref"].Value);
        Assert.Equal(0.0001d, inputs["@ratio"].Value);
    }

    [Fact]
    public void EachCommandOwnsItsParametersAndPreservesTypedNullAndDecimalMetadata()
    {
        var call = Call("""
            {"price":{"type":"decimal","value":-12.3400},"missing":{"type":"decimal","value":null},
             "whenMissing":{"type":"datetimeoffset","value":null},"bytes":{"type":"varbinary","value":null}}
            """);
        using var first = new SqlCommand();
        using var second = new SqlCommand();
        var firstStatus = WriteCommands.ConfigureRpc(first, call.Schema, call.Name, call.Parameters);
        var secondStatus = WriteCommands.ConfigureRpc(second, call.Schema, call.Name, call.Parameters);
        Assert.NotSame(firstStatus, secondStatus);
        Assert.NotSame(first.Parameters["@price"], second.Parameters["@price"]);
        var price = second.Parameters["@price"];
        Assert.Equal(SqlDbType.Decimal, price.SqlDbType);
        Assert.Equal(6, price.Precision);
        Assert.Equal(4, price.Scale);
        Assert.Equal("-12.3400", Assert.IsType<SqlDecimal>(price.Value).ToString());
        Assert.Equal(SqlDbType.Decimal, second.Parameters["@missing"].SqlDbType);
        Assert.Equal(0, second.Parameters["@missing"].Precision);
        Assert.Equal(0, second.Parameters["@missing"].Scale);
        Assert.Equal(7, second.Parameters["@whenMissing"].Scale);
        Assert.Equal(-1, second.Parameters["@bytes"].Size);
        Assert.All(second.Parameters.Cast<SqlParameter>().Skip(2), p => Assert.Same(DBNull.Value, p.Value));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("1")]
    [InlineData("""{"bad key":1}""")]
    [InlineData("""{"x":1,"@X":2}""")]
    [InlineData("""{"x":1,"x":2}""")]
    [InlineData("""{"@@x":2}""")]
    [InlineData("""{"__returnCode":42}""")]
    [InlineData("""{"@__RETURNCODE":42}""")]
    [InlineData("""{"x":[1,2]}""")]
    [InlineData("""{"x":{"value":false}}""")]
    [InlineData("""{"x":{"type":"int","value":1,"value":2}}""")]
    [InlineData("""{"x":{"type":"sql","value":"SELECT 1"}}""")]
    [InlineData("""{"x":{"type":"nvarchar","value":1}}""")]
    [InlineData("""{"x":{"type":"bit","value":1}}""")]
    [InlineData("""{"x":{"type":"int","value":2147483648}}""")]
    [InlineData("""{"x":{"type":"int","value":1,"direction":"output"}}""")]
    [InlineData("""{"x":{"type":"date","value":"2025-02-29"}}""")]
    [InlineData("""{"x":{"type":"datetime2","value":"2025-02-01T20:00:00.12345678"}}""")]
    [InlineData("""{"x":{"type":"datetime2","value":"2025-02-01T20:00:00Z"}}""")]
    [InlineData("""{"x":{"type":"datetimeoffset","value":"2025-02-01T20:00:00.12345678Z"}}""")]
    [InlineData("""{"x":{"type":"datetimeoffset","value":"2025-02-01T20:00:00"}}""")]
    [InlineData("""{"x":{"type":"varbinary","value":"?"}}""")]
    [InlineData("""{"x":{"type":"float","value":1e500}}""")]
    [InlineData("""{"x":{"type":"decimal","value":1e-4}}""")]
    [InlineData("""{"x":123456789012345678901234567890123456789}""")]
    public void RejectsMalformedUnrepresentableOrDuplicateParameters(string json)
    {
        var error = Assert.Throws<SqlMcpException>(() => Call(json));
        Assert.Equal(ErrorCodes.SqlParameterMismatch, error.ErrorCode);
    }
}
