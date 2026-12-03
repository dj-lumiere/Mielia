using Builder.Formatting;
using TypeModel.Enums;

namespace Mielia.Tests.Formatting;

/// <summary>
/// The source formatter on Mielia files: each <c>tests/Fixtures/Format/*.mie</c> input formats to its sibling
/// <c>.expected.txt</c>, and formatting that output again changes nothing.
/// </summary>
public sealed class FormatterTests
{
    private static readonly string FixturesDir = Path.Combine(path1: LocateProjectRoot(), path2: "tests",
        path3: "Fixtures", path4: "Format");

    /// <summary>The fixture inputs, by file name.</summary>
    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (string path in Directory.EnumerateFiles(path: FixturesDir, searchPattern: "*.mie")
                                         .Order(comparer: StringComparer.Ordinal))
        {
            data.Add(p: Path.GetFileName(path: path));
        }

        return data;
    }

    /// <summary>Verifies that a fixture formats to its expected text.</summary>
    [Theory]
    [MemberData(memberName: nameof(Fixtures))]
    public void Fixture_FormatsToExpected(string fixture)
    {
        string input = File.ReadAllText(path: Path.Combine(path1: FixturesDir, path2: fixture));
        string expected = File.ReadAllText(path: Path.Combine(path1: FixturesDir,
                                path2: Path.ChangeExtension(path: fixture, extension: ".expected.txt")))
                              .Replace(oldValue: "\r\n", newValue: "\n");

        FormatResult result = SourceFormatter.Format(source: input, fileName: fixture, language: Language.Mielia);

        Assert.True(condition: result.Succeeded, userMessage: result.Refusal);
        Assert.Equal(expected: expected, actual: result.Output);
    }

    /// <summary>Verifies that formatted text is a fixed point: formatting it again changes nothing.</summary>
    [Theory]
    [MemberData(memberName: nameof(Fixtures))]
    public void Fixture_FormattingIsIdempotent(string fixture)
    {
        string input = File.ReadAllText(path: Path.Combine(path1: FixturesDir, path2: fixture));
        FormatResult once = SourceFormatter.Format(source: input, fileName: fixture, language: Language.Mielia);
        Assert.True(condition: once.Succeeded, userMessage: once.Refusal);

        FormatResult twice = SourceFormatter.Format(source: once.Output!, fileName: fixture, language: Language.Mielia);

        Assert.True(condition: twice.Succeeded, userMessage: twice.Refusal);
        Assert.Equal(expected: once.Output, actual: twice.Output);
    }

    /// <summary>Verifies that a Mielia file that does not parse is refused, not rewritten.</summary>
    [Fact]
    public void Refuses_FileThatDoesNotParse()
    {
        FormatResult result = SourceFormatter.Format(source: "routine start()\n    unless true\n        return\n",
            fileName: "broken.mie", language: Language.Mielia);

        Assert.False(condition: result.Succeeded);
        Assert.Contains(expectedSubstring: "does not parse", actualString: result.Refusal);
    }

    private static string LocateProjectRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!File.Exists(path: Path.Combine(path1: dir, path2: "Mielia.csproj")))
        {
            dir = Path.GetDirectoryName(path: dir) ?? throw new DirectoryNotFoundException(message: "Mielia.csproj not found");
        }

        return dir;
    }
}
