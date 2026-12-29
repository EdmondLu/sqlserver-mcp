using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlServerMcp.Sql;

internal sealed record DdlBatchSlice(int StartLine, string SqlText);

internal static class DdlBatchSlicer
{
    internal static List<DdlBatchSlice> SliceExecutableBatches(
        string scriptText,
        TSqlScript script,
        List<DdlRejection> rejections)
    {
        var tokens = script.ScriptTokenStream;
        if (tokens is null || tokens.Count == 0)
        {
            return script.Batches
                .Select(b => new DdlBatchSlice(b.StartLine, scriptText.Substring(b.StartOffset, b.FragmentLength)))
                .ToList();
        }

        var slices = new List<DdlBatchSlice>();
        var segStartTokenIndex = 0;
        var segStartOffset = 0;
        var i = 0;
        while (i < tokens.Count)
        {
            var token = tokens[i];
            if (token.TokenType == TSqlTokenType.EndOfFile)
            {
                AddExecutableSegmentIfAny(scriptText, tokens, segStartTokenIndex, i - 1, segStartOffset, scriptText.Length, slices);
                break;
            }

            if (token.TokenType != TSqlTokenType.Go)
            {
                i++;
                continue;
            }

            var goLine = token.Line;
            var endOffsetBeforeGo = TrimLineBreakBeforeGo(scriptText, segStartOffset, token.Offset);
            AddExecutableSegmentIfAny(scriptText, tokens, segStartTokenIndex, i - 1, segStartOffset, endOffsetBeforeGo, slices);

            var j = i + 1;
            while (j < tokens.Count && tokens[j].TokenType != TSqlTokenType.EndOfFile && tokens[j].Line == goLine)
            {
                if (tokens[j].TokenType is not (TSqlTokenType.WhiteSpace
                    or TSqlTokenType.SingleLineComment
                    or TSqlTokenType.MultilineComment))
                {
                    rejections.Add(new DdlRejection(
                        tokens[j].Line,
                        tokens[j].Column,
                        $"Batch repeat count or trailing token '{tokens[j].Text}' after GO is not allowed."));
                }

                j++;
            }

            var nextOffset = j < tokens.Count && tokens[j].TokenType != TSqlTokenType.EndOfFile
                ? tokens[j].Offset
                : scriptText.Length;
            segStartTokenIndex = j;
            segStartOffset = nextOffset;
            i = j;
        }

        return slices;
    }

    private static int TrimLineBreakBeforeGo(string scriptText, int minOffset, int goOffset)
    {
        var cursor = goOffset;
        while (cursor > minOffset && scriptText[cursor - 1] is ' ' or '\t')
        {
            cursor--;
        }

        if (cursor > minOffset && scriptText[cursor - 1] == '\n')
        {
            cursor--;
            if (cursor > minOffset && scriptText[cursor - 1] == '\r')
            {
                cursor--;
            }
        }

        return cursor;
    }

    private static void AddExecutableSegmentIfAny(
        string scriptText,
        IList<TSqlParserToken> tokens,
        int firstTokenIndex,
        int lastTokenIndex,
        int startOffset,
        int endOffset,
        List<DdlBatchSlice> slices)
    {
        if (firstTokenIndex > lastTokenIndex || endOffset <= startOffset)
        {
            return;
        }

        TSqlParserToken? firstExecutable = null;
        for (var idx = firstTokenIndex; idx <= lastTokenIndex; idx++)
        {
            var tok = tokens[idx];
            if (tok.TokenType is not (TSqlTokenType.WhiteSpace
                or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment
                or TSqlTokenType.Semicolon
                or TSqlTokenType.EndOfFile))
            {
                firstExecutable = tok;
                break;
            }
        }

        if (firstExecutable is null)
        {
            return;
        }

        var startLine = tokens[firstTokenIndex].Line;
        slices.Add(new DdlBatchSlice(startLine, scriptText[startOffset..endOffset]));
    }
}
