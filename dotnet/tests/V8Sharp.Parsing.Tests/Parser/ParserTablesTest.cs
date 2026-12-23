namespace V8Sharp.Parsing.Tests;

// ParserTables' constant data against the functions it was computed with.
public class ParserTablesTest
{
    [Fact]
    public void TablesMatchTheirBuilders()
    {
        Assert.Equal(Scanner.BuildScanFlags(), ParserTables.ScanFlags.ToArray());
        Assert.Equal(Scanner.BuildOneCharTokens(), ParserTables.OneCharTokens.ToArray().Select(t => (Token)t));
        Assert.Equal(CharPredicates.BuildOneByteCharFlagsTable(), ParserTables.OneByteCharFlags.ToArray());
        Assert.Equal(TokenInfo.BuildFlags(), ParserTables.TokenFlags.ToArray());
        Assert.Equal(TokenInfo.BuildPrecedence(false), ParserTables.PrecedenceNoIn.ToArray());
        Assert.Equal(TokenInfo.BuildPrecedence(true), ParserTables.PrecedenceIn.ToArray());
        Assert.Equal(TokenInfo.BuildStringLength(), ParserTables.StringLength.ToArray());
    }

    [Fact]
    public void KeywordsMatchTheirBuilder()
    {
        (string Name, Token Value)[] table = Scanner.BuildKeywordTable();
        for (int i = 0; i < table.Length; i++)
        {
            Assert.Equal(table[i].Name, ParserTables.Keywords.Substring(ParserTables.KeywordOffsets[i], ParserTables.KeywordLengths[i]));
            Assert.Equal(table[i].Value, (Token)ParserTables.KeywordTokens[i]);
            if (table[i].Name.Length > 0) Assert.Equal(table[i].Value, Scanner.KeywordOrIdentifierToken(table[i].Name));
        }
        Assert.Equal(Token.Identifier, Scanner.KeywordOrIdentifierToken("functio"));
    }
}
