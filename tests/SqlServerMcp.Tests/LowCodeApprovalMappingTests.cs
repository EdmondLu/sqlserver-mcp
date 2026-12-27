using System.Text.Json;
using SqlServerMcp.Extensions.LowCode;

namespace SqlServerMcp.Tests;

public sealed class LowCodeApprovalMappingTests
{
    [Fact]
    public void SeparatesSourceAndTargetColumnsEvenWhenTheirNamesOverlap()
    {
        const string script = """
            DECLARE lines CURSOR LOCAL FOR SELECT d.mass, d.units FROM dbo.Detail d;
            FETCH NEXT FROM lines INTO @weight, @qty;
            INSERT @new (id, label, pieces) SELECT NEWID(), N'label', @qty;
            EXEC dbo.CreateLine @rows = @new;
            INSERT @changes (id, units, extra) SELECT id, @weight, 0 FROM dbo.Stock WHERE pieces = @qty;
            EXEC dbo.ChangeLine @mode = N'update', @rows = @changes;
            """;
        var result = DepAdapter.InspectApproval(script, false);
        Assert.Equal("parsed", result.Status);
        Assert.Equal([("mass", "@weight"), ("units", "@qty")],
            result.Mappings.Fetches.Select(f => (f.Column, f.Variable)));
        Assert.Equal([("@new", "pieces", "@qty", 3), ("@changes", "units", "@weight", 2)],
            result.Mappings.Inserts.Select(i => (i.TableVariable, i.Column, i.Variable, i.Ordinal)));
        Assert.Equal([("dbo.CreateLine", "@new", 1), ("dbo.ChangeLine", "@changes", 2)],
            result.Mappings.Arguments.Select(a => (a.Procedure, a.Variable, a.Ordinal)));
        Assert.Empty(DepAdapter.InspectApproval(script, true).Mappings.Inserts);
    }

    [Fact]
    public void RealVariablesNamedLikeTemplateTokensStillMap()
    {
        const string script = "INSERT @rows (a, b, c) SELECT :[Site], @dep_0, :[User]; EXEC dbo.ApplyRows @rows;";
        var result = DepAdapter.InspectApproval(script, false);
        Assert.True(result.TemplateParameters);
        Assert.Equal("@dep_0", Assert.Single(result.Mappings.Inserts).Variable);
        Assert.Equal("@rows", Assert.Single(result.Mappings.Arguments).Variable);
    }

    [Fact]
    public void TracksApprovalStepsByOriginalPositionAndLine()
    {
        var result = DepAdapter.InspectApproval("""
            DECLARE @pending TABLE (BillId int, Note nvarchar(80), ActorId int);
            DECLARE bills CURSOR LOCAL FAST_FORWARD FOR
                SELECT b.BillId AS EntryId,
                       COALESCE(b.Note, N'private_note'),
                       b.ActorId
                FROM dbo.Bills AS b;
            OPEN bills;
            FETCH NEXT FROM bills INTO @id, @note, @actor;
            WHILE @@FETCH_STATUS = 0
            BEGIN
                INSERT INTO @pending (BillId, Note, ActorId)
                SELECT @id,
                       CONCAT(@note, N', @actor'),
                       @actor;
                EXEC
                    dbo.ApplyBill
                        @id, N'private_note', @user = @actor, @site = :[Site];
                FETCH NEXT FROM bills INTO @id, @note, @actor;
            END;
            """, false);

        Assert.Equal([new ProcedureCall("dbo.ApplyBill", 16)], result.StaticCalls);
        var mappings = result.Mappings;
        Assert.False(mappings.Truncated);
        Assert.Equal(
            [("bills", "BillId", "@id", 1, 8, 3), ("bills", "ActorId", "@actor", 3, 8, 5),
             ("bills", "BillId", "@id", 1, 18, 3), ("bills", "ActorId", "@actor", 3, 18, 5)],
            mappings.Fetches.Select(f => (f.Cursor, f.Column, f.Variable, f.Ordinal, f.Line, f.SourceLine)));
        Assert.Equal(
            [("@pending", "BillId", "@id", 1, 11, 12), ("@pending", "ActorId", "@actor", 3, 11, 14)],
            mappings.Inserts.Select(i => (i.TableVariable, i.Column, i.Variable, i.Ordinal, i.Line, i.ValueLine)));
        Assert.Equal(
            [("dbo.ApplyBill", (string?)null, "@id", 1, 16), ("dbo.ApplyBill", "@user", "@actor", 3, 16)],
            mappings.Arguments.Select(a => (a.Procedure, a.Parameter, a.Variable, a.Ordinal, a.Line)));
        Assert.DoesNotContain("private_note", JsonSerializer.Serialize(result));
    }

    [Fact]
    public void MapsSingleRowValuesWithoutTreatingSlotsOrSqlTextAsVariables()
    {
        var result = DepAdapter.InspectApproval("""
            -- INSERT @items (Id) VALUES (@fake);
            INSERT @items (Site, Note, Id)
            VALUES (:[Site], N'EXEC dbo.Fake @fake', @id);
            EXEC(N'EXEC dbo.Fake @fake');
            EXEC dbo.LogStep N'private_note';
            """, false);

        var insert = Assert.Single(result.Mappings.Inserts);
        Assert.Equal(("@items", "Id", "@id", 3, 2, 3),
            (insert.TableVariable, insert.Column, insert.Variable, insert.Ordinal, insert.Line, insert.ValueLine));
        Assert.Empty(result.Mappings.Arguments);
        Assert.Equal([new ProcedureCall("dbo.LogStep", 5)], result.StaticCalls);
    }

    [Fact]
    public void SkipsInsertsWithoutUnambiguousColumnPositions()
    {
        var result = DepAdapter.InspectApproval("""
            INSERT dbo.Items (Id) SELECT @id;
            INSERT @items SELECT @id;
            INSERT @items (Id, Qty) SELECT @id;
            INSERT @items (Id) VALUES (@id, @qty);
            INSERT @items (Id, Id) SELECT @id, @other;
            INSERT @items (Id, Qty) SELECT *, @qty FROM dbo.Items;
            INSERT @items (Id) SELECT @id UNION ALL SELECT @other;
            INSERT @items (Id) SELECT (SELECT @id);
            INSERT @items (Id) VALUES (@id), (@other);
            """, false);

        Assert.Equal("parsed", result.Status);
        Assert.Empty(result.Mappings.Inserts);
    }

    [Fact]
    public void DoesNotGuessCursorColumnsAcrossBatchesOrDuplicateDeclarations()
    {
        var result = DepAdapter.InspectApproval("""
            DECLARE prior_batch CURSOR FOR SELECT Id FROM dbo.Items;
            GO
            FETCH NEXT FROM prior_batch INTO @id;
            DECLARE duplicate_cursor CURSOR FOR SELECT Id FROM dbo.Items;
            DECLARE duplicate_cursor CURSOR FOR SELECT Qty FROM dbo.Items;
            FETCH NEXT FROM duplicate_cursor INTO @value;
            """, false);

        Assert.Equal("parsed", result.Status);
        Assert.Empty(result.Mappings.Fetches);
    }

    [Fact]
    public void ParseFailureReturnsEmptyMappingsEvenAfterValidStatements()
    {
        var result = DepAdapter.InspectApproval("""
            INSERT @items (Id) VALUES (@id);
            EXEC dbo.ApplyBill @id;
            SELECT (
            """, false);

        Assert.Equal("unparsed", result.Status);
        Assert.Empty(result.StaticCalls);
        Assert.NotNull(result.Mappings);
        Assert.Empty(result.Mappings.Inserts);
        Assert.Empty(result.Mappings.Arguments);
        Assert.Empty(result.Mappings.Fetches);
    }

    [Theory]
    [InlineData(64, 64, 64, false)]
    [InlineData(65, 64, 64, true)]
    [InlineData(64, 65, 64, true)]
    [InlineData(64, 64, 65, true)]
    public void LimitsEachMappingKindIndependentlyPerEvent(int inserts, int arguments, int fetches, bool truncated)
    {
        var script = "DECLARE bills CURSOR FOR SELECT Id FROM dbo.Bills;\n"
            + string.Concat(Enumerable.Repeat("INSERT @items (Id) VALUES (@id);\n", inserts))
            + "EXEC dbo.ApplyBill " + string.Join(", ", Enumerable.Repeat("@id", arguments)) + ";\n"
            + string.Concat(Enumerable.Repeat("FETCH NEXT FROM bills INTO @id;\n", fetches));

        var mappings = DepAdapter.InspectApproval(script, false).Mappings;
        Assert.Equal(truncated, mappings.Truncated);
        Assert.Equal(64, mappings.Inserts.Length);
        Assert.Equal(64, mappings.Arguments.Length);
        Assert.Equal(64, mappings.Fetches.Length);
    }
}
