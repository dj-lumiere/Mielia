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

    /// <summary>Saving this replaces <c>greet</c>. The count goes on from where the running program had it.</summary>
    [Fact]
    public void SavedRoutine_ReplacesTheRunningOne_AndValuesStay()
    {
        string dir = Path.Combine(path1: Path.GetTempPath(), path2: "mie-hot-" + Guid.NewGuid().ToString(format: "N")[..12]);
        Directory.CreateDirectory(path: dir);
        try
        {
            string entry = Path.Combine(path1: dir, path2: "main.mie");
            File.WriteAllText(path: entry, contents: Before);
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
            };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            int limit = TestHelpers.ChildTimeoutMs(baseMs: 120_000);
            bool started = watching.Wait(millisecondsTimeout: limit);
            if (started)
            {
                File.WriteAllText(path: entry, contents: Before.Replace(oldValue: "one {c.n}", newValue: "two {c.n * 10}"));
            }

            if (!p.WaitForExit(milliseconds: limit))
            {
                p.Kill(entireProcessTree: true);
            }

            p.WaitForExit();
            string output = stdout.ToString();
            string errors = stderr.ToString();
            Assert.True(condition: started, userMessage: $"the program never started watching:\n{errors}");
            Assert.Contains(expectedSubstring: "routines replaced", actualString: errors);
            Assert.Equal(expected: 0, actual: p.ExitCode);

            string[] lines = output.Split(separator: '\n', options: StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.StartsWith(expectedStartString: "one 1", actualString: lines[0]);
            string last = lines[^1];
            Assert.StartsWith(expectedStartString: "two ", actualString: last);
            // The count went on: the last "one" line's count, plus one, times ten.
            string lastOne = lines.Last(predicate: line => line.StartsWith(value: "one ", comparisonType: StringComparison.Ordinal));
            int counted = int.Parse(s: lastOne["one ".Length..]);
            Assert.Equal(expected: $"two {(counted + 1) * 10}", actual: last);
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
