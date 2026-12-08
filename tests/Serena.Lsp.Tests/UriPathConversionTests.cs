using Serena.Lsp.Client;

namespace Serena.Lsp.Tests;

public class UriPathConversionTests
{
    // Windows-style URIs still decode to the OS separator style: backslash on Windows, slash elsewhere.
    [Theory]
    [InlineData("file:///C:/work/project/src/file.cs", "C:/work/project/src/file.cs")]
    [InlineData("file:///c%3A/work/project/src/file.ts", "c:/work/project/src/file.ts")]
    [InlineData("file:///c%3a/work/project/src/file.ts", "c:/work/project/src/file.ts")]
    [InlineData("file:///C:/path%20with%20spaces/file.cs", "C:/path with spaces/file.cs")]
    [InlineData("file:///C:/work/project/file%231.cs", "C:/work/project/file#1.cs")]
    public void UriToPath_HandlesPercentEncoding(string uri, string expectedPath)
    {
        string expected = expectedPath.Replace('/', Path.DirectorySeparatorChar);
        Assert.Equal(expected, LspClient.UriToPath(uri));
    }

    // Paths under test are native to the OS: a Windows drive path is a relative name on Linux.
    public static TheoryData<string, string> PathToUriCases
    {
        get
        {
            var data = new TheoryData<string, string>();
            if (OperatingSystem.IsWindows())
            {
                data.Add(@"C:\work\project\src\file.cs", "file:///C:/work/project/src/file.cs");
                data.Add(@"C:\path with spaces\file.cs", "file:///C:/path%20with%20spaces/file.cs");
                data.Add(@"C:\work\project\file#1.cs", "file:///C:/work/project/file%231.cs");
            }
            else
            {
                data.Add("/work/project/src/file.cs", "file:///work/project/src/file.cs");
                data.Add("/path with spaces/file.cs", "file:///path%20with%20spaces/file.cs");
                data.Add("/work/project/file#1.cs", "file:///work/project/file%231.cs");
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(PathToUriCases))]
    public void PathToUri_ProducesValidUri(string path, string expectedUri)
    {
        Assert.Equal(expectedUri, LspClient.PathToUri(path));
    }

    [Fact]
    public void UriToPath_NonFileUri_ReturnsAsIs()
    {
        string input = "https://example.com/file.cs";
        Assert.Equal(input, LspClient.UriToPath(input));
    }

    [Theory]
    [MemberData(nameof(PathToUriCases))]
    public void Roundtrip_PathToUri_UriToPath(string originalPath, string uri)
    {
        Assert.Equal(uri, LspClient.PathToUri(originalPath));
        Assert.Equal(originalPath.Replace('/', Path.DirectorySeparatorChar), LspClient.UriToPath(uri));
    }

    [Theory]
    [MemberData(nameof(PathToUriCases))]
    public void Roundtrip_UriToPath_PathToUri(string originalPath, string originalUri)
    {
        string path = LspClient.UriToPath(originalUri);
        Assert.Equal(originalPath.Replace('/', Path.DirectorySeparatorChar), path);
        Assert.Equal(originalUri, LspClient.PathToUri(path));
    }

    [Fact]
    public void Roundtrip_PreservesNonAsciiPath()
    {
        string path = OperatingSystem.IsWindows()
            ? @"C:\work\résumé\naïve.cs"
            : "/work/résumé/naïve.cs";

        Assert.Equal(path, LspClient.UriToPath(LspClient.PathToUri(path)));
    }
}
