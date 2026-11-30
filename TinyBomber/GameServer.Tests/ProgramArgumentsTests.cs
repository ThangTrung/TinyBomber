namespace GameServer.Tests;

public sealed class ProgramArgumentsTests
{
    [Theory]
    [InlineData("1", true)]
    [InlineData("2", true)]
    [InlineData("4", true)]
    [InlineData("8", true)]
    [InlineData("0", false)]
    [InlineData("3", false)]
    public void ValidatesWorkerCountAlongsideConnectionLimit(string value, bool valid)
    {
        Assert.Equal(valid, Program.TryParseOptions(["--max-connections", "128", "--workers", value],
            out int limit, out _, out int workers));
        if (valid) Assert.Equal((128, int.Parse(value)), (limit, workers));
        Assert.False(Program.TryParseOptions(["--workers", value, "--workers", value], out _, out _, out _));
    }

    [Fact]
    public void NoArgumentsUsesEightConnections()
    {
        Assert.True(Program.TryParseMaxConnections(Array.Empty<string>(), out int limit));
        Assert.Equal(8, limit);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("2", 2)]
    [InlineData("16", 16)]
    [InlineData("2048", 2048)]
    public void AcceptsLimitsWithinResourceBound(string value, int expected)
    {
        Assert.True(Program.TryParseMaxConnections(new[] { "--max-connections", value }, out int limit));
        Assert.Equal(expected, limit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("2.5")]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("2147483648")]
    [InlineData("2049")]
    public void RejectsInvalidLimits(string value)
    {
        Assert.False(Program.TryParseMaxConnections(new[] { "--max-connections", value }, out _));
    }

    [Fact]
    public void RejectsMissingUnknownOrDuplicateArguments()
    {
        Assert.False(Program.TryParseMaxConnections(new[] { "--max-connections" }, out _));
        Assert.False(Program.TryParseMaxConnections(new[] { "--unknown", "2" }, out _));
        Assert.False(Program.TryParseMaxConnections(
            new[] { "--max-connections", "2", "--max-connections", "4" }, out _));
    }
}
