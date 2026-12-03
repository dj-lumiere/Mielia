using Builder.Execution;

namespace Mielia.Tests.Analyzer;

/// <summary>
/// One Mielia program per diagnostic under <c>tests/Fixtures/Diagnostics</c>, checked the way <c>check --json</c>
/// checks it. A fixture is named for the code it must report: <c>S437-text-reads-global.mie</c> is a single file, and
/// a folder such as <c>S443-script-in-import/</c> holds a program of several files entered at <c>main.mie</c>. The
/// check must report that code with the <c>ME-</c> prefix.
/// </summary>
public sealed class DiagnosticFixtureTests
{
    private static readonly string FixturesDir = Path.Combine(path1: LocateProjectRoot(), path2: "tests",
        path3: "Fixtures", path4: "Diagnostics");

    /// <summary>Every fixture by its file or folder name.</summary>
    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (string path in Directory.EnumerateFileSystemEntries(path: FixturesDir).Order(comparer: StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path: path);
            if (Directory.Exists(path: path) || name.EndsWith(value: ".mie", comparisonType: StringComparison.Ordinal))
            {
                data.Add(p: name);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(memberName: nameof(Fixtures))]
    public void Check_Fixture_ReportsItsCode(string fixture)
    {
        string expected = "ME-" + fixture[..fixture.IndexOf(value: '-')];
        string source = Path.Combine(path1: FixturesDir, path2: fixture);
        string dir = Path.Combine(path1: Path.GetTempPath(), path2: "mie-diag-" + Guid.NewGuid().ToString(format: "N"));
        Directory.CreateDirectory(path: dir);
        try
        {
            string entry;
            if (Directory.Exists(path: source))
            {
                foreach (string file in Directory.EnumerateFiles(path: source, searchPattern: "*", searchOption: SearchOption.AllDirectories))
                {
                    string target = Path.Combine(path1: dir, path2: Path.GetRelativePath(relativeTo: source, path: file));
                    Directory.CreateDirectory(path: Path.GetDirectoryName(path: target)!);
                    File.Copy(sourceFileName: file, destFileName: target);
                }

                entry = Path.Combine(path1: dir, path2: "main.mie");
            }
            else
            {
                entry = Path.Combine(path1: dir, path2: fixture);
                File.Copy(sourceFileName: source, destFileName: entry);
            }

            List<Dictionary<string, object?>> diagnostics = Program.CheckDiagnostics(entryFile: entry, projectRoot: dir,
                libraryRoots: null);
            Assert.True(condition: Codes(diagnostics: diagnostics).Contains(item: expected),
                userMessage: $"{fixture}: expected {expected}, got [{Describe(diagnostics: diagnostics)}]");
        }
        finally
        {
            Directory.Delete(path: dir, recursive: true);
        }
    }

    /// <summary>A Revare library type named with <c>RV::</c> is the program's choice, so creating one is no ME-S447.</summary>
    [Fact]
    public void Check_RealmNamedRevareCreator_IsNotUnshared()
    {
        string dir = Path.Combine(path1: Path.GetTempPath(), path2: "mie-diag-" + Guid.NewGuid().ToString(format: "N"));
        Directory.CreateDirectory(path: dir);
        try
        {
            string entry = Path.Combine(path1: dir, path2: "main.mie");
            File.WriteAllText(path: entry, contents: """
                                                   routine start()
                                                       var a = RV::List[Int]()
                                                       return
                                                   """);
            List<Dictionary<string, object?>> diagnostics = Program.CheckDiagnostics(entryFile: entry, projectRoot: dir,
                libraryRoots: null);
            Assert.False(condition: Codes(diagnostics: diagnostics).Contains(item: "ME-S447"),
                userMessage: Describe(diagnostics: diagnostics));
        }
        finally
        {
            Directory.Delete(path: dir, recursive: true);
        }
    }

    /// <summary>An import that finds no module names a module of the same last name in another folder.</summary>
    [Fact]
    public void Check_ImportOfModuleInAnotherFolder_NamesIt()
    {
        string message = ModuleNotFoundMessage(entry: "main.mie", files: ("geo/Shapes.mie", "routine area() -> Int\n    return 1\n"));
        Assert.Contains(expectedSubstring: "`import Geo/Shapes`", actualString: message);
        Assert.DoesNotContain(expectedSubstring: "beside this one", actualString: message);
    }

    /// <summary>A file beside the importing one, both below the project folder, is named from the project folder, and
    /// the message says so.</summary>
    [Fact]
    public void Check_ImportOfFileBesideImporterInAFolder_SaysThePathStartsAtTheProject()
    {
        string message = ModuleNotFoundMessage(entry: "src/main.mie", files: ("src/Shapes.mie", "routine area() -> Int\n    return 1\n"));
        Assert.Contains(expectedSubstring: "`import Src/Shapes`", actualString: message);
        Assert.Contains(expectedSubstring: "The path starts at the project folder even for a file beside this one.",
            actualString: message);
    }

    /// <summary>Checks a program whose entry imports <c>Shapes</c>, which no file of the project folder is, and returns
    /// the ME-S105 message.</summary>
    private static string ModuleNotFoundMessage(string entry, (string Path, string Text) files)
    {
        string dir = Path.Combine(path1: Path.GetTempPath(), path2: "mie-diag-" + Guid.NewGuid().ToString(format: "N"));
        try
        {
            foreach ((string rel, string text) in new[] { files, (entry, "import Shapes\n\nshow(area())\n") })
            {
                string path = Path.Combine(path1: dir, path2: rel);
                Directory.CreateDirectory(path: Path.GetDirectoryName(path: path)!);
                File.WriteAllText(path: path, contents: text);
            }

            List<Dictionary<string, object?>> diagnostics = Program.CheckDiagnostics(
                entryFile: Path.Combine(path1: dir, path2: entry), projectRoot: dir, libraryRoots: null);
            Dictionary<string, object?> found = Assert.Single(collection: diagnostics,
                predicate: d => (string?)d[key: "code"] == "ME-S105");
            return (string?)found[key: "message"] ?? "";
        }
        finally
        {
            Directory.Delete(path: dir, recursive: true);
        }
    }

    private static List<string> Codes(List<Dictionary<string, object?>> diagnostics)
    {
        return diagnostics.Select(selector: d => (string?)d[key: "code"] ?? "").ToList();
    }

    private static string Describe(List<Dictionary<string, object?>> diagnostics)
    {
        return string.Join(separator: ", ", values: diagnostics.Select(selector: d => $"{d[key: "code"]} {d[key: "message"]}"));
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
