using EasyShell.Tests.Infrastructure;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Xunit;

namespace EasyShell.Tests.Scenarios
{
    /// <summary>
    /// The `easy` program itself, started as a separate process the way an agent or another program starts it: `easy -c` with one command line, a script file with arguments, its exit code, its two streams read through pipes, and text that is not ASCII.
    /// </summary>
    public sealed class CliScenarios
    {
        /// <summary>The CLI this test project built, beside it in the solution's own bin folder.</summary>
        private static string Easy
        {
            get
            {
                // .../EasyShell.Tests/bin/<Configuration>/<tfm>/
                DirectoryInfo output = new(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
                string tfm = output.Name, configuration = output.Parent!.Name;
                string root = output.Parent!.Parent!.Parent!.Parent!.FullName;
                string folder = Path.Combine(root, "EasyShell.Cli", "bin", configuration, tfm);
                string exe = Path.Combine(folder, OperatingSystem.IsWindows() ? "easy.exe" : "easy");
                return File.Exists(exe) ? exe : Path.Combine(folder, "easy.dll");
            }
        }

        private static ShellResult Start(string workingDirectory, string? input, params string[] arguments)
        {
            string easy = Easy;
            ProcessStartInfo psi = new()
            {
                FileName = easy.EndsWith(".dll", StringComparison.Ordinal) ? "dotnet" : easy,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = new UTF8Encoding(false, throwOnInvalidBytes: true),
                StandardErrorEncoding = new UTF8Encoding(false, throwOnInvalidBytes: true),
                StandardInputEncoding = new UTF8Encoding(false),
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (psi.FileName == "dotnet") psi.ArgumentList.Add(easy);
            foreach (string argument in arguments) psi.ArgumentList.Add(argument);

            using Process process = Process.Start(psi)!;
            if (input is not null) process.StandardInput.Write(input);
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            Assert.True(process.WaitForExit(60_000), "easy did not finish within a minute");
            return new ShellResult(process.ExitCode, stdout.Result.ReplaceLineEndings("\n"), stderr.Result.ReplaceLineEndings("\n"));
        }

        [Fact]
        public void OneCommandLineWithMinusC()
        {
            using TempDirectory temp = new();
            ShellResult r = Start(temp.Root, null, "-c", "mkdir -p a/b && echo made > a/b/x.txt; cat a/b/x.txt; exit 3");
            Assert.Equal(3, r.ExitCode);
            Assert.Equal("made\n", r.Out);
            Assert.Equal("", r.Err);
        }

        [Fact]
        public void AFailedProgramsExitCodeIsEasysExitCode()
        {
            using TempDirectory temp = new();
            ShellResult missing = Start(temp.Root, null, "-c", "no-such-program-anywhere");
            Assert.Equal(127, missing.ExitCode);
            Assert.Contains("is not a command", missing.Err);

            ShellResult grep = Start(temp.Root, null, "-c", "echo abc | grep xyz");
            Assert.Equal(1, grep.ExitCode);

            if (ProgramResolver.Resolve("git") is not null)
            {
                ShellResult git = Start(temp.Root, null, "-c", "git status");
                Assert.Equal(128, git.ExitCode);
                Assert.Contains("not a git repository", git.Err);
                Assert.Equal("", git.Out);
            }
        }

        [Fact]
        public void TextThatIsNotAsciiComesThroughThePipeAsUtf8()
        {
            using TempDirectory temp = new();
            const string text = "héllo wörld — 日本語 ✓ 🎉";
            // The process's streams are read as strict UTF-8, so anything else - the console's old code page, a '?' - fails the read itself.
            ShellResult r = Start(temp.Root, null, "-c", $"print \"{text}\"; echo \"{text}\" > u.txt; cat u.txt");
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal($"{text}\n{text}\n", r.Out);
            Assert.Equal(text + "\n", File.ReadAllText(Path.Combine(temp.Root, "u.txt")));

            if (ProgramResolver.Resolve("git") is not null)
            {
                ShellResult git = Start(temp.Root, null, "-c", $"git init -q; git -c user.name=Zoë -c user.email=z@example.com commit -q --allow-empty -m \"{text}\"; git log -1 --format=\"%an %s\"");
                Assert.True(git.ExitCode == 0, git.ToString());
                Assert.Equal($"Zoë {text}\n", git.Out);
            }
        }

        [Fact]
        public void ACmdBuiltinsNonAsciiOutputArrivesWhole()
        {
            // cmd writes in its console's code page. Each captured child used to get a console of its own, on the OEM code page, so `echo 中` came back as `?` even after easy had switched its own console to UTF-8.
            if (!OperatingSystem.IsWindows())
                return;
            using TempDirectory temp = new();
            ShellResult r = Start(temp.Root, null, "-c", "cmd /c echo 中 é; $x = (cmd /c echo 日本); print $x; cmd /c echo ✓ | cat");
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal("中 é\n日本\n✓\n", r.Out);
        }

        [Fact]
        public void AScriptFileWithArguments()
        {
            using TempDirectory temp = new();
            temp.WriteFile("greet.easy", """
                $who = (argvalue "--name" "world")
                print (|| "hello " $who)
                print $EasyArgCount
                print $2
                IF (hasarg "--fail")
                  exit 5
                END
                """);
            ShellResult ok = Start(temp.Root, null, "greet.easy", "--name", "Zoë");
            Assert.Equal(0, ok.ExitCode);
            Assert.Equal("hello Zoë\n2\nZoë\n", ok.Out);

            ShellResult failed = Start(temp.Root, null, "greet.easy", "--fail");
            Assert.Equal(5, failed.ExitCode);
        }

        [Fact]
        public void InputPipedIntoEasyReachesTheCommand()
        {
            using TempDirectory temp = new();
            ShellResult r = Start(temp.Root, "first\nsecond ✓\n", "-c", "cat | sort -r");
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal("second ✓\nfirst\n", r.Out);
        }

        [Fact]
        public void AScriptErrorGoesToStderrWithItsLine()
        {
            using TempDirectory temp = new();
            ShellResult r = Start(temp.Root, null, "-c", "print ok\ncd nowhere\nprint never");
            Assert.Equal(1, r.ExitCode);
            Assert.Equal("ok\n", r.Out);
            Assert.StartsWith("(Error) 2: Directory not found", r.Err);
        }

        [Fact]
        public void MinusCWithoutCommandsSaysWhatItWants()
        {
            using TempDirectory temp = new();
            ShellResult r = Start(temp.Root, null, "-c");
            Assert.Equal(2, r.ExitCode);
            Assert.Contains("easy -c expects the commands to run", r.Err);
        }
    }
}
