using EasyShell.Tests.Infrastructure;
using System.IO;
using Xunit;

namespace EasyShell.Tests.Scenarios
{
    /// <summary>
    /// Reading and searching text, and plumbing it between commands: cat, head, tail, grep, find, wc, sort, uniq and diff, pipes, redirection of both streams, and the bin.
    /// </summary>
    public sealed class TextScenarios
    {
        private const string Log = """
            2026-12-01 INFO  started
            2026-12-01 WARN  disk at 80%
            2026-12-02 ERROR could not open config.json (access denied)
            2026-12-02 INFO  retrying
            2026-12-03 ERROR could not open config.json (access denied)
            2026-12-03 INFO  stopped

            """;

        [Fact]
        public void ReadingPartsOfAFile()
        {
            using TempDirectory temp = new();
            temp.WriteFile("app.log", Log);

            ShellResult r = Shell.Run("""
                head -2 app.log
                tail -n 1 app.log
                tail -n +6 app.log
                cat -n app.log | head -n 1
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            Assert.Equal([
                "2026-12-01 INFO  started",
                "2026-12-01 WARN  disk at 80%",
                "2026-12-03 INFO  stopped",
                "2026-12-03 INFO  stopped",
                "     1\t2026-12-01 INFO  started"], r.Lines);
        }

        [Fact]
        public void SearchingWithGrep()
        {
            using TempDirectory temp = new();
            temp.WriteFile("app.log", Log);
            temp.WriteFile("src/a.cs", "// TODO: tidy\nint x;\n");
            temp.WriteFile("src/sub/b.cs", "int y; // todo later\n");
            temp.WriteFile("src/b.txt", "TODO not code\n");

            ShellResult r = Shell.Run("""
                grep -c ERROR app.log
                grep -n "config.json (access" app.log | head -1
                grep -v -e INFO -e ERROR app.log
                grep -E "WARN|stopped" app.log
                grep -o "[0-9]+%" -E app.log
                grep -ril todo src --include "*.cs"
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            char s = Path.DirectorySeparatorChar;
            Assert.Equal([
                "2",
                "3:2026-12-02 ERROR could not open config.json (access denied)",
                "2026-12-01 WARN  disk at 80%",
                "2026-12-01 WARN  disk at 80%",
                "2026-12-03 INFO  stopped",
                "80%",
                $"src{s}a.cs",
                $"src{s}sub{s}b.cs"], r.Lines);
        }

        [Fact]
        public void GrepThatFindsNothingFailsSoItCanBeTested()
        {
            using TempDirectory temp = new();
            temp.WriteFile("app.log", Log);

            ShellResult r = Shell.Run("""
                grep -q FATAL app.log && print "fatal" || print "clean"
                grep -q ERROR app.log && print "errors"
                grep FATAL app.log
                """, temp.Root);

            Assert.Equal(1, r.ExitCode);
            Assert.Equal(["clean", "errors"], r.Lines);
        }

        [Fact]
        public void GrepShowsContextAroundMatches()
        {
            using TempDirectory temp = new();
            temp.WriteFile("app.log", Log);
            ShellResult r = Shell.Run("grep -n -A 1 WARN app.log", temp.Root);
            Assert.Equal(["2:2026-12-01 WARN  disk at 80%", "3-2026-12-02 ERROR could not open config.json (access denied)"], r.Lines);
        }

        [Fact]
        public void CountingSortingAndFolding()
        {
            using TempDirectory temp = new();
            temp.WriteFile("app.log", Log);
            temp.WriteFile("versions.txt", "1.10\n1.9\n1.2\n10\n9\n");

            ShellResult r = Shell.Run("""
                wc -l < app.log
                wc -l app.log
                cat app.log | grep -o "INFO|WARN|ERROR" -E | sort | uniq -c
                sort -n versions.txt | head -2
                sort -V versions.txt | tail -1
                sort -r -k 2 app.log | head -1
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            Assert.Equal([
                "6",
                "6 app.log",
                "      2 ERROR",
                "      3 INFO",
                "      1 WARN",
                "1.10",
                "1.2",
                "10",
                "2026-12-01 WARN  disk at 80%"], r.Lines);
        }

        [Fact]
        public void ComparingFilesWithDiff()
        {
            using TempDirectory temp = new();
            temp.WriteFile("old.txt", "alpha\nbeta\ngamma\ndelta\n");
            temp.WriteFile("new.txt", "alpha\nBETA\ngamma\ndelta\nepsilon\n");
            temp.WriteFile("same.txt", "alpha\nbeta\ngamma\ndelta\n");

            ShellResult r = Shell.Run("""
                diff old.txt same.txt && print "identical"
                diff -u old.txt new.txt
                """, temp.Root);

            Assert.Equal(1, r.ExitCode);
            Assert.Equal([
                "identical",
                "--- old.txt",
                "+++ new.txt",
                "@@ -1,4 +1,5 @@",
                " alpha",
                "-beta",
                "+BETA",
                " gamma",
                " delta",
                "+epsilon"], r.Lines);
        }

        [Fact]
        public void DiffOfFoldersNamesWhatIsOnlyOnOneSide()
        {
            using TempDirectory temp = new();
            temp.WriteFile("a/same.txt", "x\n");
            temp.WriteFile("a/gone.txt", "x\n");
            temp.WriteFile("b/same.txt", "x\n");
            temp.WriteFile("b/new.txt", "x\n");
            ShellResult r = Shell.Run("diff -rq a b", temp.Root);
            Assert.Equal(1, r.ExitCode);
            Assert.Equal(["Only in a: gone.txt", "Only in b: new.txt"], r.Lines);
        }

        [Fact]
        public void RedirectingBothStreams()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                echo first > out.txt
                echo second >> out.txt
                cat out.txt missing.txt 2> errors.txt > both.txt || print "cat failed"
                ls missing 2>/dev/null || print "quiet"
                ls missing 2> NUL || print "quiet on Windows too"
                echo "to stderr" >&2
                cat out.txt missing.txt &> all.txt || print "all"
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["cat failed", "quiet", "quiet on Windows too", "all"], r.Lines);
            Assert.Equal("first\nsecond\n", File.ReadAllText(temp.PathTo("out.txt")).ReplaceLineEndings("\n"));
            Assert.Equal("first\nsecond\n", File.ReadAllText(temp.PathTo("both.txt")));
            Assert.Equal("cat: missing.txt: No such file or directory\n", File.ReadAllText(temp.PathTo("errors.txt")));
            Assert.Contains("missing.txt: No such file or directory", File.ReadAllText(temp.PathTo("all.txt")));
            Assert.Equal("to stderr\n", r.Err);
            Assert.False(File.Exists(temp.PathTo("NUL")) && new FileInfo(temp.PathTo("NUL")).Length > 0);
        }

        [Fact]
        public void TeeWritesAndPassesOn()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                echo hello | tee copy.txt | wc -c
                """, temp.Root);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["6"], r.Lines);
            Assert.Equal("hello\n", File.ReadAllText(temp.PathTo("copy.txt")));
        }

        [Fact]
        public void APipelineValueCanBeKeptInAVariable()
        {
            using TempDirectory temp = new();
            temp.WriteFile("app.log", Log);
            ShellResult r = Shell.Run("""
                $errors = (grep -c ERROR app.log)
                IF (> $errors 1)
                  print (|| "errors: " $errors)
                END
                $first = (grep ERROR app.log | head -1 | grep -o "[0-9-]{10}" -E)
                print $first
                """, temp.Root);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["errors: 2", "2026-12-02"], r.Lines);
        }

        [Fact]
        public void BasicRegularExpressionsTreatParenthesesAsText()
        {
            // As in POSIX grep: `(` is a character unless -E. In .NET's syntax the same pattern was an unbalanced group and an exception.
            using TempDirectory temp = new();
            temp.WriteFile("code.cs", "Main(args)\nMain args\n");
            ShellResult r = Shell.Run("grep \"Main(\" code.cs", temp.Root);
            Assert.Equal(["Main(args)"], r.Lines);
        }
    }
}
