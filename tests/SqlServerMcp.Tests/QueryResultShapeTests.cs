using SqlServerMcp.Sql;

namespace SqlServerMcp.Tests;

public sealed class QueryResultShapeTests
{
    [Fact]
    public void DuplicateColumns_DoNotOverwriteValuesOrStealExistingNames()
    {
        string[] names = ["id", "ID", "id_2", "", "column4", "", "name"];
        var keys = QueryResultShape.BuildColumnKeys(names);
        Assert.Equal(new[] { "id", "ID_3", "id_2", "column4_2", "column4", "column6", "name" }, keys);
        var row = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < keys.Length; i++)
        {
            row.Add(keys[i], i);
        }
        Assert.Equal(names.Length, row.Count);
        Assert.Equal(1, row["ID_3"]);
        Assert.Equal(2, row["id_2"]);
    }

    [Fact]
    public void DistinctColumns_KeepOriginalKeysAndOrder()
    {
        string[] names = ["id", "名称", "two words", "amount"];
        Assert.Equal(names, QueryResultShape.BuildColumnKeys(names));
    }

    [Theory]
    [InlineData("A😀B", 2, "A...<truncated>")]
    [InlineData("A😀B", 3, "A😀...<truncated>")]
    [InlineData("A😀B", 4, "A😀B")]
    [InlineData("ABC", 2, "AB...<truncated>")]
    [InlineData("", 1, "")]
    public void Truncation_DoesNotSplitSurrogatePairs(string text, int limit, string expected)
    {
        Assert.Equal(expected, QueryResultShape.TruncateText(text, limit));
    }
}
