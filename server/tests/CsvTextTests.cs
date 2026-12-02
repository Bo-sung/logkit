using LogServer;
using Xunit;

namespace LogKit.Tests;

/// <summary>
/// CsvText(RFC 4180 파서)의 인용·탈출·개행 처리 회귀 테스트.
/// 파서가 버퍼(1 &lt;&lt; 16자) 단위로 읽으므로 따옴표가 버퍼 경계에 걸려도 내용이 무너지지 않는지 함께 본다.
/// </summary>
public sealed class CsvTextTests
{
    /// <summary>CsvText.ReadRows의 읽기 버퍼 크기.</summary>
    private const int BufferChars = 1 << 16;

    /// <summary>인용 안의 쉼표는 구분자가 아니다.</summary>
    [Fact]
    public void ParseRows_KeepsCommaInsideQuotedField()
    {
        List<string[]> rows = CsvText.ParseRows("a,\"b,c\",d\n");

        string[] row = Assert.Single(rows);
        Assert.Equal(new[] { "a", "b,c", "d" }, row);
    }

    /// <summary>인용 안의 개행(LF와 CRLF)은 줄 바꿈으로 취급하지 않는다.</summary>
    [Fact]
    public void ParseRows_KeepsNewlineInsideQuotedField()
    {
        List<string[]> rows = CsvText.ParseRows("1,\"first\nsecond\",x\r\n2,\"third\r\nfourth\",y\r\n");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "first\nsecond", "x" }, rows[0]);
        Assert.Equal(new[] { "2", "third\r\nfourth", "y" }, rows[1]);
    }

    /// <summary>겹쳐 쓴 따옴표(")는 하나의 따옴표로 복원한다.</summary>
    [Fact]
    public void ParseRows_UnescapesDoubledQuotes()
    {
        List<string[]> rows = CsvText.ParseRows("a,\"he said \"\"hi\"\"\",z\n");

        string[] row = Assert.Single(rows);
        Assert.Equal("he said \"hi\"", row[1]);
        Assert.Equal("z", row[2]);
    }

    /// <summary>마지막 줄에 개행이 없어도 그 행을 읽는다.</summary>
    [Theory]
    [InlineData("a,b\nc,d", 2)]
    [InlineData("a,b\nc,d\n", 2)]
    [InlineData("a,b", 1)]
    [InlineData("\"unclosed\",tail", 1)]
    public void ParseRows_AcceptsLastRowWithoutTrailingNewline(string text, int expectedRows)
    {
        Assert.Equal(expectedRows, CsvText.ParseRows(text).Count);
    }

    /// <summary>인용 밖의 CR은 무시하므로 CRLF·LF 혼용에서도 같은 결과가 나온다.</summary>
    [Fact]
    public void ParseRows_IgnoresCarriageReturnsOutsideQuotes()
    {
        List<string[]> rows = CsvText.ParseRows("a,b\r\nc,d\r\n");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "a", "b" }, rows[0]);
        Assert.Equal(new[] { "c", "d" }, rows[1]);
        Assert.Equal(rows[1], CsvText.ParseRows("a,b\nc,d\n")[1]);
    }

    /// <summary>빈 줄은 건너뛰고, 빈 필드는 빈 문자열로 남긴다.</summary>
    [Fact]
    public void ParseRows_SkipsBlankRowsAndKeepsEmptyFields()
    {
        List<string[]> rows = CsvText.ParseRows("a,,b\n\nc,d,\n");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "a", string.Empty, "b" }, rows[0]);
        Assert.Equal(new[] { "c", "d", string.Empty }, rows[1]);
    }

    /// <summary>빈 입력과 헤더만 있는 입력은 행이 없다.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n\r\n")]
    public void ParseRows_ReturnsNothingForBlankInput(string text)
    {
        Assert.Empty(CsvText.ParseRows(text));
    }

    /// <summary>버퍼(65536자)보다 긴 인용 필드도 하나의 값으로 이어 붙는다.</summary>
    [Fact]
    public void ParseRows_ReadsFieldLongerThanBuffer()
    {
        string longValue = new string('a', BufferChars + 4464);

        List<string[]> rows = CsvText.ParseRows("\"" + longValue + "\",tail\n");

        string[] row = Assert.Single(rows);
        Assert.Equal(2, row.Length);
        Assert.Equal(longValue, row[0]);
        Assert.Equal("tail", row[1]);
    }

    public static TheoryData<int> BoundaryLengths => new()
    {
        BufferChars - 6,
        BufferChars - 3,
        BufferChars - 2,
        BufferChars - 1,
        BufferChars,
    };

    /// <summary>닫는 따옴표가 버퍼 경계 근처·정상에 있어도 내용과 열 수가 유지된다.</summary>
    [Theory]
    [MemberData(nameof(BoundaryLengths))]
    public void ParseRows_KeepsFieldsAcrossBufferBoundary(int contentLength)
    {
        string value = new string('a', contentLength);

        List<string[]> rows = CsvText.ParseRows("\"" + value + "\",tail\n");

        string[] row = Assert.Single(rows);
        Assert.Equal(2, row.Length);
        Assert.Equal(value, row[0]);
        Assert.Equal("tail", row[1]);
    }

    /// <summary>버퍼 경계에서 갈라진 겹쳐 쓴 따옴표("")도 따옴표 하나로 복원된다.</summary>
    [Fact]
    public void ParseRows_KeepsEscapedQuoteSplitAcrossBufferBoundary()
    {
        string value = new string('a', BufferChars - 2);
        string text = "\"" + value + "\"\"" + "\",x\n";

        List<string[]> rows = CsvText.ParseRows(text);

        string[] row = Assert.Single(rows);
        Assert.Equal(2, row.Length);
        Assert.Equal(value + "\"", row[0]);
        Assert.Equal("x", row[1]);
    }

    /// <summary>버퍼 경계에서 열린 인용이 다음 버퍼에서 이어져도 여러 행을 정확히 읽는다.</summary>
    [Fact]
    public void ParseRows_KeepsRowsAcrossBufferBoundary()
    {
        string value = new string('b', BufferChars + 17);
        string text = "1,\"" + value + "\"\n2,short\n3,\"tail\"";

        List<string[]> rows = CsvText.ParseRows(text);

        Assert.Equal(3, rows.Count);
        Assert.Equal(value, rows[0][1]);
        Assert.Equal(new[] { "2", "short" }, rows[1]);
        Assert.Equal(new[] { "3", "tail" }, rows[2]);
    }

    /// <summary>7열 세션 CSV 형태를 인용·개행 혼용으로도 잃는 필드 없이 읽는다.</summary>
    [Fact]
    public void ParseRows_ReadsSevenColumnSessionShape()
    {
        const string Row = "2024-06-01 10:00:00.000,Error,Network,Battle,\"boom, again\",\"{\"\"hp\"\":1}\",\"at Line\r\n1\"";

        List<string[]> rows = CsvText.ParseRows(Row + "\r\n");

        string[] row = Assert.Single(rows);
        Assert.Equal(7, row.Length);
        Assert.Equal("boom, again", row[4]);
        Assert.Equal("{\"hp\":1}", row[5]);
        Assert.Equal("at Line\r\n1", row[6]);
    }
}
