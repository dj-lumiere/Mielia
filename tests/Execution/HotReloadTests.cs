using System.Diagnostics;
using System.Text;

namespace Mielia.Tests.Execution;

/// <summary>
/// <c>hot-reload = true</c> with <c>mode = "debug-jit"</c>: <c>mielia run</c> keeps the JIT session open, and a saved
/// source file's routines replace the running ones while the program's values stay. The program runs as a child
/// process in a temporary project, the test saves a new version of the file once the files are watched, and the
/// program ends by itself when it sees the new routine's result.
/// </summary>
public sealed class HotReloadTests
{
    /// <summary>Counts in an entity until <c>greet</c> says "two", which only the saved version does.</summary>
    private const string Before = """
                                  entity Counter
                                      n: Int

                                  routine greet(c: Counter) -> Text
                                      c.n += 1
                                      return f"one {c.n}"

                                  routine start()
                                      var c = Counter(n: 0)
                                      var said = ""
                                      var turns = 0
                                      until said.starts_with(prefix: "two") or turns == 1200
                                          said = greet(c: c)
                                          show(said)
                                          turns += 1
                                          waitfor(duration: 100ms)
                                  """;

    /// <summary>A team of players, each holding a tag only it keeps. The saved version drops <c>name</c> and
    /// <c>tag</c> and adds <c>title</c> and <c>rank</c>.</summary>
    private const string TeamBefore = """
                                      import ObjectHacker

                                      entity Tag
                                          label: Text

                                      entity Player
                                          hp: S64
                                          name: Text
                                          tag: Tag

                                      routine tick(team: List[Player], seen: Watched[Tag]) -> Text
                                          var total: S64 = 0
                                          for p in team
                                              p.hp += 1
                                              total += p.hp
                                          return f"one {total} {seen.is_alive()}"

                                      routine make_team() -> List[Player]
                                          var team: List[Player] = []
                                          var i: S64 = 0
                                          until i == 3
                                              var tag = Tag(label: f"t{i}")
                                              team.add_last(Player(hp: i, name: f"p{i}", tag: tag))
                                              i += 1
                                          return team

                                      routine start()
                                          var team = make_team()
                                          var seen = watch(target: team[0].tag)
                                          var said = ""
                                          var turns = 0
                                          until said.starts_with(prefix: "two") or turns == 1200
                                              said = tick(team: team, seen: seen)
                                              show(said)
                                              turns += 1
                                              waitfor(duration: 100ms)
                                      """;

    private const string TeamAfter = """
                                     import ObjectHacker

                                     entity Tag
                                         label: Text

                                     entity Player
                                         hp: S64
                                         title: Text
                                         rank: S32

                                     routine tick(team: List[Player], seen: Watched[Tag]) -> Text
                                         var total: S64 = 0
                                         var titles = ""
                                         for p in team
                                             p.hp += 1
                                             p.rank += 1
                                             total += p.hp
                                             titles += f"[{p.title}]"
                                         return f"two {total} {team[2].rank} {titles} {seen.is_alive()}"

                                     routine make_team() -> List[Player]
                                         var team: List[Player] = []
                                         return team

                                     routine start()
                                         var team = make_team()
                                         var seen = watch(target: Tag(label: "new"))
                                         var said = ""
                                         var turns = 0
                                         until said.starts_with(prefix: "two") or turns == 1200
                                             said = tick(team: team, seen: seen)
                                             show(said)
                                             turns += 1
                                             waitfor(duration: 100ms)
                                     """;

    /// <summary>Saving this replaces <c>greet</c>. The count goes on from where the running program had it.</summary>
    [Fact]
    public void SavedRoutine_ReplacesTheRunningOne_AndValuesStay()
    {
        (string output, string errors, int exitCode) = RunAndSave(before: Before,
            after: Before.Replace(oldValue: "one {c.n}", newValue: "two {c.n * 10}"));
        Assert.Contains(expectedSubstring: "routines replaced", actualString: errors);
        Assert.Equal(expected: 0, actual: exitCode);

        string[] lines = output.Split(separator: '\n', options: StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith(expectedStartString: "one 1", actualString: lines[0]);
        string last = lines[^1];
        Assert.StartsWith(expectedStartString: "two ", actualString: last);
        // The count went on: the last "one" line's count, plus one, times ten.
        string lastOne = lines.Last(predicate: line => line.StartsWith(value: "one ", comparisonType: StringComparison.Ordinal));
        int counted = int.Parse(s: lastOne["one ".Length..]);
        Assert.Equal(expected: $"two {(counted + 1) * 10}", actual: last);
    }

    /// <summary>The member variables of <c>Player</c> change while three players live: each keeps <c>hp</c>, starts
    /// <c>title</c> as "" and <c>rank</c> as 0, and the tag only its removed member variable held goes away.</summary>
    [Fact]
    public void ChangedMemberVariables_MoveTheLiveEntities()
    {
        (string output, string errors, int exitCode) = RunAndSave(before: TeamBefore, after: TeamAfter);
        Assert.Contains(expectedSubstring: "3 entities moved", actualString: errors);
        Assert.Equal(expected: 0, actual: exitCode);

        string[] lines = output.Split(separator: '\n', options: StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string lastOne = lines.Last(predicate: line => line.StartsWith(value: "one ", comparisonType: StringComparison.Ordinal));
        Assert.EndsWith(expectedEndString: " true", actualString: lastOne);
        // Every turn adds 3 to the total (one per player), so the first "two" line is the last "one" total plus 3.
        int total = int.Parse(s: lastOne.Split(separator: ' ')[1]);
        Assert.Equal(expected: $"two {total + 3} 1 [][][] false", actual: lines[^1]);
    }

    /// <summary>A new member variable that can't start as zero bytes (a list) is refused with its name, and the program
    /// keeps the code it has.</summary>
    [Fact]
    public void NewListMemberVariable_IsRefused()
    {
        // A Windows checkout gives the source file, and so the text above, CRLF line ends.
        string before = TeamBefore.ReplaceLineEndings(replacementText: "\n");
        string after = before
            .Replace(oldValue: "    tag: Tag\n", newValue: "    tag: Tag\n    items: List[S64]\n")
            .Replace(oldValue: "tag: tag))", newValue: "tag: tag, items: []))");
        Assert.NotEqual(expected: before, actual: after);
        (_, string errors, _) = RunAndSave(before: before, after: after, stopAfterReload: true);
        Assert.Contains(expectedSubstring: "the new member variable 'items' of Main.Player has no value to start from",
            actualString: errors);
        Assert.DoesNotContain(expectedSubstring: "Roamed", actualString: errors);
    }

    /// <summary>Runs <paramref name="before"/> as a hot reload project, saves <paramref name="after"/> over it once the
    /// files are watched, and waits for the program to end (or, with <paramref name="stopAfterReload"/>, for the
    /// reload's report, then stops it).</summary>
    private static (string Output, string Errors, int ExitCode) RunAndSave(string before, string after,
        bool stopAfterReload = false)
    {
        string dir = Path.Combine(path1: Path.GetTempPath(), path2: "mie-hot-" + Guid.NewGuid().ToString(format: "N")[..12]);
        Directory.CreateDirectory(path: dir);
        try
        {
            string entry = Path.Combine(path1: dir, path2: "main.mie");
            File.WriteAllText(path: entry, contents: before);
            File.WriteAllText(path: Path.Combine(path1: dir, path2: "config.toml"), contents: """
                [package]
                name = "hotprobe"

                [target]
                executable = "main.mie"
                mode = "debug-jit"
                hot-reload = true
                """);

            var psi = new ProcessStartInfo
            {
                FileName = "dotnet",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                WorkingDirectory = dir,
                Environment = { [key: "RV_NO_DAEMON"] = "1", [key: "DOTNET_gcServer"] = "0" }
            };
            psi.ArgumentList.Add(item: TestHelpers.ToolchainDll(sourcePath: entry));
            psi.ArgumentList.Add(item: "run");
            psi.ArgumentList.Add(item: entry);

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var watching = new ManualResetEventSlim(initialState: false);
            using var reported = new ManualResetEventSlim(initialState: false);
            using var p = new Process();
            p.StartInfo = psi;
            p.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (stdout)
                    {
                        stdout.AppendLine(value: e.Data);
                    }
                }
            };
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null)
                {
                    return;
                }

                lock (stderr)
                {
                    stderr.AppendLine(value: e.Data);
                }

                if (e.Data.StartsWith(value: "[hot reload] watching", comparisonType: StringComparison.Ordinal))
                {
                    watching.Set();
                }

                if (e.Data.Contains(value: "routines replaced", comparisonType: StringComparison.Ordinal) ||
                    e.Data.Contains(value: "not applied", comparisonType: StringComparison.Ordinal))
                {
                    reported.Set();
                }
            };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            int limit = TestHelpers.ChildTimeoutMs(baseMs: 120_000);
            bool started = watching.Wait(millisecondsTimeout: limit);
            if (started)
            {
                File.WriteAllText(path: entry, contents: after);
            }

            if (stopAfterReload)
            {
                reported.Wait(millisecondsTimeout: limit);
                p.Kill(entireProcessTree: true);
            }
            else if (!p.WaitForExit(milliseconds: limit))
            {
                p.Kill(entireProcessTree: true);
            }

            p.WaitForExit();
            Assert.True(condition: started, userMessage: $"the program never started watching:\n{stderr}");
            return (stdout.ToString(), stderr.ToString(), p.ExitCode);
        }
        finally
        {
            try
            {
                Directory.Delete(path: dir, recursive: true);
            }
            catch (IOException)
            {
                // A file the child still had open: the temporary folder is cleaned later.
            }
        }
    }
}
