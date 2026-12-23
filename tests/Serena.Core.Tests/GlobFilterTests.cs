using Serena.Core.Tools;

namespace Serena.Core.Tests;

public sealed class GlobFilterTests
{
    [Theory]
    [InlineData("app.cs", "*.{cs,html,js,json}", true)]
    [InlineData("app.html", "*.{cs,html,js,json}", true)]
    [InlineData("app.txt", "*.{cs,html,js,json}", false)]
    [InlineData("Tools/sshjobs/README.md", "README.md", true)]
    [InlineData("src/sub/nested.cs", "src/sub/*.cs", true)]
    [InlineData("src/other/nested.cs", "src/sub/*.cs", false)]
    [InlineData("src/sub/nested.cs", "sub/*.cs", false)]
    public void GlobFilter_MatchesNameOrPath(string relativePath, string pattern, bool expected)
    {
        Assert.Equal(expected, FileSystemHelpers.MatchesGlob(relativePath, pattern));
    }

    [Theory]
    [InlineData("*.{cs,json")]
    [InlineData("*.cs,json}")]
    [InlineData("[")]
    public void GlobFilter_InvalidPattern_ThrowsArgumentException(string pattern)
    {
        Assert.ThrowsAny<ArgumentException>(() => GlobFilter.Compile(pattern));
    }

    [Fact]
    public void NestedBraces_AreSupported()
    {
        Assert.True(FileSystemHelpers.MatchesGlob("file.cs", "*.{cs,{js,ts}}"));
        Assert.True(FileSystemHelpers.MatchesGlob("file.ts", "*.{cs,{js,ts}}"));
        Assert.False(FileSystemHelpers.MatchesGlob("file.py", "*.{cs,{js,ts}}"));
    }
}
