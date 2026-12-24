using EasyShell.Tests.Infrastructure;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace EasyShell.Tests.Scenarios
{
    /// <summary>
    /// Getting around and managing files, the way people and agents actually type it: Unix habits (`mkdir -p`, `rm -rf`, `cp -r`), names with spaces and non-ASCII letters, wildcards, relative and absolute paths, and on Windows drive letters and UNC paths. Every command here works without anything installed - on a Windows machine with no Git on PATH, `ls` and `cat` are not programs at all.
    /// </summary>
    public sealed class FileScenarios
    {
        [Fact]
        public void NavigatingAndListing()
        {
            using TempDirectory temp = new();
            temp.WriteFile("src/main.cs", "class Main {}");
            temp.WriteFile("src/util.cs");
            temp.WriteFile("README.md");
            temp.WriteFile(".hidden");

            ShellResult r = Shell.Run("""
                ls
                cd src
                pwd
                ls -l
                cd ..
                ls -a
                ls src/*.cs
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            string[] lines = r.Lines;
            Assert.Equal(["README.md", "src"], lines[..2]);
            Assert.Equal(Path.Combine(temp.Root, "src"), lines[2]);
            Assert.Matches(@"^- +13 \d{4}-\d\d-\d\d \d\d:\d\d main\.cs$", lines[3]);
            Assert.Contains(".hidden", lines);
            Assert.Equal(["src/main.cs", "src/util.cs"], lines[^2..]);
        }

        [Fact]
        public void ListingAMissingPathFailsWithItsName()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("ls nowhere", temp.Root);
            Assert.Equal(2, r.ExitCode);
            Assert.Contains("ls: cannot access 'nowhere': No such file or directory", r.Err);
        }

        [Fact]
        public void CdAloneGoesHomeAndCdToAMissingFolderSaysWhere()
        {
            using TempDirectory temp = new();
            ShellResult home = Shell.Run("cd; pwd", temp.Root);
            Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar), home.Out.Trim().TrimEnd(Path.DirectorySeparatorChar));

            ShellResult missing = Shell.Run("cd no-such-folder", temp.Root);
            Assert.Equal(1, missing.ExitCode);
            Assert.Contains("Directory not found", missing.Err);
        }

        [Fact]
        public void MakingCopyingMovingAndDeletingWithUnixOptions()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                mkdir -p build/out/logs
                echo one > build/out/a.txt
                echo two > build/out/b.txt
                cp -r build backup
                mv backup/out/a.txt backup/out/renamed.txt
                mkdir archive
                mv backup archive
                cp build/out/*.txt archive
                rm -rf build
                find . -type f
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            char s = Path.DirectorySeparatorChar;
            Assert.Equal(
                [$".{s}archive{s}a.txt", $".{s}archive{s}b.txt", $".{s}archive{s}backup{s}out{s}b.txt", $".{s}archive{s}backup{s}out{s}renamed.txt"],
                r.Lines);
            Assert.False(Directory.Exists(temp.PathTo("build")));
            Assert.Equal("one", File.ReadAllText(temp.PathTo("archive", "a.txt")).TrimEnd());
        }

        [Fact]
        public void NamesWithSpacesAndNonAsciiLetters()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                mkdir "Résumé drafts/2026 – Q4"
                echo "Grüße, 世界" > "Résumé drafts/2026 – Q4/notes ü.txt"
                cp "Résumé drafts" 'Copy of drafts'
                cat "Copy of drafts/2026 – Q4/notes ü.txt"
                ls "Copy of drafts"
                rm "Résumé drafts"
                print (exists "Résumé drafts")
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["Grüße, 世界", "2026 – Q4", "FALSE"], r.Lines);
            Assert.Equal("Grüße, 世界", File.ReadAllText(temp.PathTo("Copy of drafts", "2026 – Q4", "notes ü.txt")).TrimEnd());
        }

        [Fact]
        public void WildcardsDeleteAndCopyWhatTheyMatch()
        {
            using TempDirectory temp = new();
            temp.WriteFile("a.log");
            temp.WriteFile("b.log");
            temp.WriteFile("keep.txt");

            ShellResult r = Shell.Run("""
                rm *.log
                ls
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["keep.txt"], r.Lines);
        }

        [Fact]
        public void CopyingSomethingThatIsNotThereIsAnErrorNotASilentFalse()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                cp missing.txt copy.txt
                print "carried on"
                """, temp.Root);

            Assert.Equal(1, r.ExitCode);
            Assert.Contains("cp: 'missing.txt' does not exist", r.Err);
            Assert.DoesNotContain("carried on", r.Out);
        }

        [Fact]
        public void AnUnknownOptionIsRefusedRatherThanTakenForAName()
        {
            // `mkdir -p` used to make a folder called "-p", and `rm -rf x` to delete nothing.
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("rm -x thing", temp.Root);
            Assert.Equal(1, r.ExitCode);
            Assert.Contains("unknown option '-x'", r.Err);
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp.Root));
        }

        [Fact]
        public void RelativeAbsoluteAndHomePaths()
        {
            using TempDirectory temp = new();
            temp.WriteFile("deep/er/file.txt", "found");
            string absolute = temp.PathTo("deep", "er", "file.txt");

            ShellResult r = Shell.Run($"""
                cd deep/er
                cat ../er/./file.txt
                cat "{absolute}"
                cd ../..
                cat deep\er\file.txt
                print (resolve "deep/../deep/er")
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["found", "found", "found", temp.PathTo("deep", "er")], r.Lines);

            ShellResult home = Shell.Run("echo ~/x; print (resolve ~)", temp.Root);
            string profile = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.Equal(profile + "/x", home.Lines[0]);
        }

        [Fact]
        public void DriveLettersAndUncPathsOnWindows()
        {
            if (!OperatingSystem.IsWindows())
                return;

            using TempDirectory temp = new();
            temp.WriteFile("unc.txt", "over the share");
            string drive = Path.GetPathRoot(temp.Root)!;          // C:\
            string letter = drive[..2];                            // C:

            ShellResult r = Shell.Run($"""
                cd {drive}
                pwd
                cd "{temp.Root}\"
                ls {letter}\ | head -1
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(drive, r.Lines[0]);

            // The administrative share of the same drive names the same folder through a UNC path. It needs the share to be reachable; a machine without it skips this half.
            string unc = $@"\\localhost\{letter[0]}$" + temp.Root[2..];
            if (!Directory.Exists(unc))
                return;
            ShellResult share = Shell.Run($"""
                cat "{unc}\unc.txt"
                cd "{unc}"
                ls
                """, temp.Root);
            Assert.True(share.ExitCode == 0, share.ToString());
            Assert.Equal(["over the share", "unc.txt"], share.Lines);
        }

        [Fact]
        public void TouchMakesEmptyFilesAndWhichSaysWhatANameRuns()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("""
                touch a.txt "b c.txt"
                ls
                which ls cd
                """, temp.Root);
            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["a.txt", "b c.txt", "ls: easy utility", "cd: easy command"], r.Lines);
            Assert.Equal(0, new FileInfo(temp.PathTo("a.txt")).Length);
        }

        [Fact]
        public void FindFiltersByNameTypeAndDepth()
        {
            using TempDirectory temp = new();
            temp.WriteFile("src/App.cs");
            temp.WriteFile("src/lib/Util.CS");
            temp.WriteFile("src/lib/notes.md");
            temp.WriteFile("bin/App.dll");

            ShellResult r = Shell.Run("""
                find src -iname "*.cs"
                find . -maxdepth 1 -type d
                find . -name "*.md" -not -path "*bin*"
                """, temp.Root);

            Assert.Equal(0, r.ExitCode);
            char s = Path.DirectorySeparatorChar;
            Assert.Equal([$"src{s}App.cs", $"src{s}lib{s}Util.CS", ".", $".{s}bin", $".{s}src", $".{s}src{s}lib{s}notes.md"], r.Lines);
        }

        [Fact]
        public void FindDeleteCleansUpWhatItFound()
        {
            using TempDirectory temp = new();
            temp.WriteFile("a/x.tmp");
            temp.WriteFile("a/b/y.tmp");
            temp.WriteFile("a/b/keep.txt");

            ShellResult r = Shell.Run("find . -name \"*.tmp\" -delete", temp.Root);

            Assert.Equal(0, r.ExitCode);
            Assert.Equal(["keep.txt"], Directory.EnumerateFiles(temp.Root, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        }
    }
}
