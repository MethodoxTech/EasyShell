using EasyShell.Tests.Infrastructure;
using System.IO;
using Xunit;

namespace EasyShell.Tests.Scenarios
{
    /// <summary>
    /// Scripts as people write them: variables, functions, loops and conditionals, error handling, a script that takes arguments, statements chained on one line, and the quoting habits people bring from other shells.
    /// </summary>
    public sealed class ScriptingScenarios
    {
        [Fact]
        public void ABuildScriptWithArgumentsFunctionsAndLoops()
        {
            using TempDirectory temp = new();
            temp.WriteFile("src/a.cs");
            temp.WriteFile("src/b.cs");
            temp.WriteFile("src/notes.md");

            const string script = """
                # Publish the sources for one configuration
                $Config = (argvalue "--config" "Debug")
                $Out = (joinpath "out" $Config)

                FUNC Clean
                  IF (exists $Out)
                    rm -rf $Out
                  END
                  mkdir -p $Out
                END

                CALL Clean
                $count = 0
                FOREACH $file src/*.cs
                  cp $file $Out
                  $count += 1
                END
                IF (hasarg "--verbose")
                  ls $Out
                END
                print (|| "copied " $count " file(s) for " $Config)
                """;
            File.WriteAllText(temp.PathTo("publish.easy"), script);

            ShellResult r = Shell.Run(File.ReadAllText(temp.PathTo("publish.easy")), temp.Root, null, "--config", "Release", "--verbose");

            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["a.cs", "b.cs", "copied 2 file(s) for Release"], r.Lines);
            Assert.True(File.Exists(temp.PathTo("out", "Release", "a.cs")));
        }

        [Fact]
        public void WhileLoopsAndConditionals()
        {
            ShellResult r = Shell.Run("""
                $i = 0
                $evens = ""
                WHILE (< $i 10)
                  IF (== (% $i 2) 0)
                    $evens = (|| $evens $i " ")
                  ELSEIF (== $i 7)
                    print "seven"
                  END
                  $i += 1
                END
                print $evens
                """);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["seven", "0 2 4 6 8 "], r.Lines);
        }

        [Fact]
        public void ForEachOverCommandOutputWordsAndLists()
        {
            using TempDirectory temp = new();
            temp.WriteFile("list.txt", "alpha\nbeta\n\ngamma\n");
            ShellResult r = Shell.Run("""
                $config = 0
                FOREACH $config Debug Release
                  print (|| "build " $config)
                END
                FOREACH $line (cat list.txt)
                  print (|| "- " $line)
                END
                FOREACH $part (System.String.Split "x,y" ",")
                  print $part
                END
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["build Debug", "build Release", "- alpha", "- beta", "- gamma", "x", "y"], r.Lines);
        }

        [Fact]
        public void HandlingErrors()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                TRY
                  cat missing.txt
                  print "not reached"
                CATCH
                  print "caught"
                END
                TRY
                  assert (== 1 2) "one is not two"
                CATCH $why
                  print $why
                END
                TRY
                  print "fine"
                END
                cd nowhere || mkdir nowhere
                print (exists nowhere)
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["caught", "8: ASSERT failed: one is not two", "fine", "TRUE"], r.Lines);
            Assert.Contains("cat: missing.txt: No such file or directory", r.Err);
            Assert.Contains("Directory not found", r.Err);
        }

        [Fact]
        public void ExitInsideTryStillEndsTheScriptWithItsCode()
        {
            ShellResult r = Shell.Run("""
                TRY
                  exit 4
                CATCH
                  print "not an error"
                END
                print "not reached"
                """);
            Assert.Equal(4, r.ExitCode);
            Assert.Empty(r.Out);
        }

        [Fact]
        public void StatementsChainedOnOneLine()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                mkdir work; cd work; echo hi > a.txt; ls; cd ..
                exists work && print "made it" || print "missing"
                exists nope && print "unexpected" || print "nope is missing"
                IF (exists work); print "inline if"; END
                print "semicolons; inside quotes; stay"
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["a.txt", "made it", "nope is missing", "inline if", "semicolons; inside quotes; stay"], r.Lines);
        }

        [Fact]
        public void AFailureInAChainStopsTheRestOfIt()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                cd missing && print "should not print"
                print "neither should this"
                """, temp.Root);
            Assert.Equal(1, r.ExitCode);
            Assert.Empty(r.Out);
        }

        [Fact]
        public void QuotingHabitsFromOtherShells()
        {
            using ProgramProbe probe = new();
            probe.Echo("es-args", "args:");
            ShellResult r = Shell.Run("""
                es-args 'single quoted' "double quoted" --format=%H --name='a b' -p:Configuration=Release key=value don't
                echo 'C:\no\escapes\here' "tab\tstays"
                echo it's fine
                """);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal([
                "args:",
                "single quoted",
                "double quoted",
                "--format=%H",
                "--name=a b",
                "-p:Configuration=Release",
                "key=value",
                "don't",
                @"C:\no\escapes\here tab\tstays",
                "it's fine"], r.Lines);
        }

        [Fact]
        public void HabitsFromBash()
        {
            using TempDirectory temp = new();
            try
            {
                ShellResult r = Shell.Run("""
                    export ES_HABIT=on ES_OTHER=two
                    print $ES_HABIT $ES_OTHER
                    echo $(echo nested) "$(not expanded)"
                    $here = $(pwd)
                    print (== $here (cwd))
                    echo $?
                    grep -q x missing.txt 2>/dev/null || echo grep said $?
                    """, temp.Root);
                Assert.True(r.ExitCode == 0, r.ToString());
                Assert.Equal(["on two", "nested $(not expanded)", "TRUE", "0", "grep said 2"], r.Lines);
            }
            finally
            {
                System.Environment.SetEnvironmentVariable("ES_HABIT", null);
                System.Environment.SetEnvironmentVariable("ES_OTHER", null);
            }
        }

        [Fact]
        public void NewlinesArraysAndQuietAssemblyLoads()
        {
            using TempDirectory temp = new();
            temp.WriteFile("hidden/.h");
            temp.WriteFile("hidden/sub/x.txt");
            ShellResult r = Shell.Run("""
                print (|| "a" $EasyNewline "b" $EasyTab "c")
                print (System.String.Split "x,y,z" ",")
                FOREACH $p (System.String.Split "1,2" ",")
                  print $p
                END
                LOADASSEMBLY "System.Text.Json"
                dir /s /a hidden
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            char s = Path.DirectorySeparatorChar;
            Assert.Equal(["a", "b\tc", "x", "y", "z", "1", "2", "hidden:", ".h", "sub", "", $"hidden{s}sub:", "x.txt"], r.Lines);
        }

        [Fact]
        public void ADottedNameThatResolvesToNothingSaysSo()
        {
            ShellResult r = Shell.Run("Contoso.Data.Analysis.CsvFiles.ReadCSV \"x.csv\"");
            Assert.Equal(127, r.ExitCode);
            Assert.Contains("does not resolve as a .NET member", r.Err);
            Assert.DoesNotContain("cannot find the file", r.Err);
        }

        [Fact]
        public void PrintJoinsWordsAndStillFormats()
        {
            ShellResult r = Shell.Run("""
                print hello world
                print "{0} + {1}" 1 2
                print "{\"json\": true}"
                """);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["hello world", "1 + 2", "{\"json\": true}"], r.Lines);
        }

        [Fact]
        public void ProgramArgumentsArePassedAsTyped()
        {
            // As values, 1.10 is the number 1.1, 007 is 7 and yes is TRUE; as arguments to a program they are the characters that were typed.
            using ProgramProbe probe = new();
            probe.Echo("es-args", "args:");
            ShellResult r = Shell.Run("es-args 1.10 007 yes 1e3");
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["args:", "1.10", "007", "yes", "1e3"], r.Lines);
        }

        [Fact]
        public void UnicodeThroughEveryPath()
        {
            using TempDirectory temp = new();
            const string text = "Ünïcödé ✓ — 日本語 — emoji 🎉";
            ShellResult r = Shell.Run($"""
                print "{text}"
                echo "{text}" > u.txt
                cat u.txt
                $v = (cat u.txt)
                print (System.String.Length $v)
                grep "日本語" u.txt | wc -l
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal([text, text, text.Length.ToString(), "1"], r.Lines);
            Assert.Equal(text + "\n", File.ReadAllText(temp.PathTo("u.txt")));
        }
    }
}
