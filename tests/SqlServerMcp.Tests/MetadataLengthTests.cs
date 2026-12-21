using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class MetadataLengthTests
{
    [Theory]
    [InlineData("nvarchar", 100, "nvarchar(50)")]
    [InlineData("varchar", -1, "varchar(max)")]
    [InlineData("varbinary", -1, "varbinary(max)")]
    [InlineData("binary", 16, "binary(16)")]
    [InlineData("numeric", 9, "numeric(18,4)")]
    [InlineData("datetime2", 7, "datetime2(4)")]
    [InlineData("sysname", 256, "sysname")]
    public void CompactColumn_UsesDeclaredCapacityAndScale(string type, short bytes, string expected)
    {
        var row = new SqlMetadataService.ColumnInfo(
            1, "value", type, bytes, SqlMetadataService.NormalizeMaxLengthCharacters(bytes, type),
            18, 4, true, false, false, null, null, null, null);

        Assert.Equal($"value: {expected} NULL", SqlMetadataService.FormatCompactColumn(row, false, false));
    }

    [Theory]
    [InlineData(8, "bigint")]
    [InlineData(4, "int")]
    [InlineData(16, "uniqueidentifier")]
    [InlineData(8, "datetime2")]
    [InlineData(32, "varbinary")]
    public void NormalizeMaxLengthCharacters_ReturnsNullForNonCharacterTypes(short maxLength, string dataType)
    {
        Assert.Null(SqlMetadataService.NormalizeMaxLengthCharacters(maxLength, dataType));
    }

    [Theory]
    [InlineData(200, "nvarchar", 100)]
    [InlineData(100, "varchar", 100)]
    [InlineData(-1, "nvarchar", -1)]
    [InlineData(-1, "varchar", -1)]
    public void NormalizeMaxLengthCharacters_ReturnsDeclaredCharacterCapacity(
        short maxLength,
        string dataType,
        int expected)
    {
        Assert.Equal(expected, SqlMetadataService.NormalizeMaxLengthCharacters(maxLength, dataType));
    }

    [Theory]
    [InlineData(8, "bigint")]
    [InlineData(17, "decimal(18,2)")]
    [InlineData(16, "uniqueidentifier")]
    public void NormalizeResultMaxLengthCharacters_ReturnsNullForNonCharacterTypes(
        int maxLength,
        string systemTypeName)
    {
        Assert.Null(SqlMetadataService.NormalizeResultMaxLengthCharacters(maxLength, systemTypeName));
    }

    [Theory]
    [InlineData(200, "nvarchar(100)", 100)]
    [InlineData(100, "varchar(100)", 100)]
    [InlineData(-1, "nvarchar(max)", -1)]
    public void NormalizeResultMaxLengthCharacters_ReturnsCharacterCapacity(
        int maxLength,
        string systemTypeName,
        int expected)
    {
        Assert.Equal(expected, SqlMetadataService.NormalizeResultMaxLengthCharacters(maxLength, systemTypeName));
    }
}
