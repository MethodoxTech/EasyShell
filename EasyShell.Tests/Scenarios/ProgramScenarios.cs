using EasyShell.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace EasyShell.Tests.Scenarios
{
    /// <summary>
    /// Running real programs: git and dotnet as a developer does, a program whose path has spaces in it, exit codes and stderr, long output, a program that waits for input, a program that never ends, and a name that is not a program at all.
    /// </summary>
    public sealed class ProgramScenarios
    {
        [Fact]
        public void WorkingInAGitRepository()
        {
            if (ProgramResolver.Resolve("git") is null)
                return;   // git is not installed here; nothing to test against

            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                git init -q -b main
                git config user.name "Grüße Tester"
                git config user.email tester@example.com
                echo "hello" > README.md
                git add README.md
                git commit -q -m "First commit: déjà vu"
                $sha = (git rev-parse HEAD)
                print (System.String.Length $sha)
                git log -1 --format=%s
                git log -1 --format="%an <%ae>"
                git status --porcelain
                git branch --show-current
                git log --oneline | wc -l
                git show --stat HEAD 2>&1 | grep -c README
                git checkout -q no-such-branch 2>/dev/null || print "no such branch"
                """, temp.Root);

            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["40", "First commit: déjà vu", "Grüße Tester <tester@example.com>", "main", "1", "1", "no such branch"], r.Lines);
        }

        [Fact]
        public void AFailingGitCommandPassesItsExitCodeAndItsMessageOn()
        {
            if (ProgramResolver.Resolve("git") is null)
                return;
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("git log", temp.Root);
            Assert.Equal(128, r.ExitCode);
            Assert.Contains("not a git repository", r.Err);
            Assert.Contains("'git' exited with code 128", r.Err);
        }

        [Fact]
        public void RunningDotnet()
        {
            ShellResult r = Shell.Run("""
                $version = (dotnet --version)
                print (System.Text.RegularExpressions.Regex.IsMatch $version "^[0-9]+\.[0-9]+")
                dotnet --list-sdks | head -1 | grep -c "\["
                """);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["TRUE", "1"], r.Lines);
        }

        [Fact]
        public void AProgramWhosePathHasSpaces()
        {
            using ProgramProbe probe = new(onPath: false);
            string program = probe.Echo("es-spaced", "banner");
            Assert.Contains(' ', program);

            ShellResult r = Shell.Run($"""
                "{program}" one "two words" 1.10
                $out = ("{program}" x)
                print (|| "captured: " $out)
                """);

            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["banner", "one", "two words", "1.10", "captured: banner", "x"], r.Lines);
        }

        [Fact]
        public void ExitCodesStderrAndCarryingOn()
        {
            using ProgramProbe probe = new();
            probe.Fail("es-fails", 3, "it broke");
            probe.Stderr("es-warns", "careful now");

            ShellResult r = Shell.Run($"""
                es-warns
                ${Executor.ContinueOnErrorVariable} = TRUE
                es-fails
                print (|| "exit code " $LAST_EXIT_CODE)
                ${Executor.ContinueOnErrorVariable} = FALSE
                es-fails
                print "never"
                """);

            Assert.Equal(3, r.ExitCode);
            Assert.Equal(["it broke", "exit code 3", "it broke"], r.Lines);
            Assert.StartsWith("careful now", r.Err);
            Assert.Contains("'es-fails' exited with code 3", r.Err);
        }

        [Fact]
        public void LongOutputArrivesWhole()
        {
            using ProgramProbe probe = new();
            probe.Create("es-long",
                unixBody: "i=1; while [ $i -le 3000 ]; do echo \"line $i\"; i=$((i+1)); done",
                windowsBody: "for /L %%i in (1,1,3000) do @echo line %%i");

            ShellResult r = Shell.Run("""
                es-long | wc -l
                es-long | tail -1
                $all = (es-long)
                print (System.String.Length $all)
                es-long > long.txt
                """, Path.GetTempPath());
            try
            {
                Assert.True(r.ExitCode == 0, r.ToString());
                int expectedLength = Enumerable.Range(1, 3000).Sum(i => $"line {i}".Length) + 2999 * Environment.NewLine.Length;
                Assert.Equal(["3000", "line 3000", expectedLength.ToString()], r.Lines);
                Assert.Equal(3000, File.ReadAllLines(Path.Combine(Path.GetTempPath(), "long.txt")).Length);
            }
            finally
            {
                File.Delete(Path.Combine(Path.GetTempPath(), "long.txt"));
            }
        }

        [Fact]
        public void AProgramThatWaitsForInputGetsThePipeOrAnEndOfInput()
        {
            using ProgramProbe probe = new();
            probe.Create("es-asks", "read line; echo \"got [$line]\"", "set LINE=\r\nset /p LINE=\r\necho got [%LINE%]");

            ShellResult r = Shell.Run("""
                es-asks
                echo "an answer" | es-asks
                """);

            // A script does not hand its own stdin to a program: the program reads end-of-input and goes on, rather than waiting forever for an answer nobody is there to type.
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["got []", "got [an answer]"], r.Lines);
        }

        [Fact]
        public void AProgramThatNeverEndsIsStoppedByTheTimeout()
        {
            using ProgramProbe probe = new();
            probe.Sleep("es-forever", 60);

            DateTime started = DateTime.UtcNow;
            ShellResult r = Shell.Run($"""
                ${Executor.ProcessTimeoutVariable} = 1
                TRY
                  es-forever
                CATCH
                  print "stopped"
                END
                es-forever
                """);

            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(30));
            Assert.Equal(124, r.ExitCode);
            Assert.Equal(["stopped"], r.Lines);
            Assert.Contains("did not finish within 1 seconds", r.Err);
        }

        [Fact]
        public void ANameThatIsNotAProgramSaysSoAndIsWorth127()
        {
            ShellResult r = Shell.Run("""
                no-such-tool --help
                """);
            Assert.Equal(127, r.ExitCode);
            Assert.Contains("'no-such-tool' is not a command", r.Err);
        }

        [Fact]
        public void RunReachesTheProgramBehindAUtility()
        {
            using ProgramProbe probe = new();
            probe.Echo("echo", "the program");
            ShellResult r = Shell.Run("""
                echo the utility
                RUN echo
                echo piped | RUN echo
                """);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["the utility", "the program", "the program"], r.Lines);
        }

        [Fact]
        public void TheEnvironmentAScriptSetsIsTheOneItsProgramsSee()
        {
            using ProgramProbe probe = new();
            probe.Create("es-env", "echo \"[$ES_SCENARIO]\"", "echo [%ES_SCENARIO%]");
            try
            {
                ShellResult r = Shell.Run("""
                    setenv ES_SCENARIO "set by the script"
                    es-env
                    print $ES_SCENARIO
                    print $env:ES_SCENARIO
                    print (|| "[" $env:ES_NOT_SET_ANYWHERE "]")
                    """);
                Assert.True(r.ExitCode == 0, r.ToString());
                Assert.Equal(["[set by the script]", "set by the script", "set by the script", "[]"], r.Lines);
            }
            finally
            {
                Environment.SetEnvironmentVariable("ES_SCENARIO", null);
            }
        }

        [Fact]
        public void VariablesInsideWordsAndTheHomeFolder()
        {
            using TempDirectory temp = new();
            temp.WriteFile("out/Release/app.txt", "built");
            ShellResult r = Shell.Run("""
                $Config = "Release"
                cat out/$Config/app.txt
                $Name = "app"
                cat out/${Config}/${Name}.txt
                ls out/$Config/*.txt
                print $HOME
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            string home = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetEnvironmentVariable("USERPROFILE")!;
            Assert.Equal(["built", "built", "out/Release/app.txt", home], r.Lines);
        }
    }
}
