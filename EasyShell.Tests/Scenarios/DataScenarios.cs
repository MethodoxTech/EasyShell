using EasyShell.Tests.Infrastructure;
using System.IO;
using System.IO.Compression;
using Xunit;

namespace EasyShell.Tests.Scenarios
{
    /// <summary>
    /// Data a script receives: archives, a file downloaded over HTTP, a JSON web API, and CSV. The web scenarios talk to a server on the loopback address that the test starts, never to the internet, and use the curl that ships with Windows 10 and later, macOS and nearly every Linux.
    /// </summary>
    public sealed class DataScenarios
    {
        [Fact]
        public void ZippingAndUnzipping()
        {
            using TempDirectory temp = new();
            temp.WriteFile("site/index.html", "<h1>hi</h1>");
            temp.WriteFile("site/css/app.css", "body {}");

            ShellResult r = Shell.Run("""
                zip site site.zip
                unzip -l site.zip | grep -c html
                unzip site.zip -d restored
                find restored -type f
                diff -r site restored && print "same"
                """, temp.Root);

            Assert.True(r.ExitCode == 0, r.ToString());
            char s = Path.DirectorySeparatorChar;
            Assert.Equal(["1", $"restored{s}css{s}app.css", $"restored{s}index.html", "same"], r.Lines);
        }

        [Fact]
        public void UnzippingSomethingThatIsNotThereFails()
        {
            using TempDirectory temp = new();
            ShellResult r = Shell.Run("unzip nothing.zip", temp.Root);
            Assert.Equal(9, r.ExitCode);
            Assert.Contains("unzip: cannot find 'nothing.zip'", r.Err);
        }

        [Fact]
        public void DownloadingAFile()
        {
            if (ProgramResolver.Resolve("curl") is null)
                return;   // no curl on this machine

            using TempDirectory temp = new();
            byte[] archive = MakeZip(("data/readme.txt", "downloaded"));
            using LocalWebServer server = new();
            server.Serve("/files/data.zip", "application/zip", archive);

            ShellResult r = Shell.Run($"""
                curl -sSfL -o data.zip {server.BaseUrl}/files/data.zip
                unzip data.zip
                cat data/readme.txt
                curl -sSf -o missing.zip {server.BaseUrl}/files/missing.zip 2>/dev/null || print "404 noticed"
                """, temp.Root);

            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["downloaded", "404 noticed"], r.Lines);
        }

        [Fact]
        public void CallingAJsonWebApi()
        {
            if (ProgramResolver.Resolve("curl") is null)
                return;

            using TempDirectory temp = new();
            using LocalWebServer server = new();
            server.Serve("/api/releases", "application/json", """
                { "project": "easy", "releases": [
                    { "version": "0.3.0", "assets": [ { "name": "easy-win-x64.zip", "size": 5300000 } ], "draft": false },
                    { "version": "0.2.0", "assets": [], "draft": false },
                    { "version": "0.4.0-preview", "assets": [], "draft": true } ],
                  "maintainer": { "name": "Zoë" } }
                """);

            ShellResult r = Shell.Run($$"""
                $reply = (curl -s {{server.BaseUrl}}/api/releases)
                curl -s {{server.BaseUrl}}/api/releases > releases.json
                json .releases[0].version releases.json
                json '.releases[].version' releases.json
                json --length .releases releases.json
                json .maintainer.name releases.json
                json -c .releases[0].assets releases.json
                $latest = (curl -s {{server.BaseUrl}}/api/releases | json .releases[0].version)
                print (|| "latest: " $latest)
                curl -s -X POST -H "Content-Type: application/json" -d '{"name":"build","ok":true}' {{server.BaseUrl}}/echo | json .body | json .name
                json .nothing releases.json || print "no such field"
                """, temp.Root);

            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal([
                "0.3.0",
                "0.3.0", "0.2.0", "0.4.0-preview",
                "3",
                "Zoë",
                """[{"name":"easy-win-x64.zip","size":5300000}]""",
                "latest: 0.3.0",
                "build",
                "no such field"], r.Lines);
            Assert.Contains("json: no value at '.nothing'", r.Err);
        }

        [Fact]
        public void LoopingOverJsonArrayElements()
        {
            using TempDirectory temp = new();
            temp.WriteFile("people.json", """[{"name":"Ada","age":36},{"name":"Linus","age":28}]""");
            ShellResult r = Shell.Run("""
                FOREACH $name (json '.[].name' people.json)
                  print (|| "hello " $name)
                END
                $count = (json --length . people.json)
                print $count
                """, temp.Root);
            Assert.True(r.ExitCode == 0, r.ToString());
            Assert.Equal(["hello Ada", "hello Linus", "2"], r.Lines);
        }

        [Fact]
        public void ReadingCsv()
        {
            using TempDirectory temp = new();
            temp.WriteFile("sales.csv", "region,product,amount\nNorth,\"Widget, large\",120\nSouth,Gadget,80\nNorth,Gadget,45\n\"East \"\"new\"\"\",Widget,10\n");

            ShellResult r = Shell.Run("""
                csv sales.csv region | sort | uniq -c
                csv sales.csv product amount | head -1
                csv --header sales.csv 1 3 | head -2
                csv --json sales.csv region amount | json .[3].region
                csv sales.csv nope
                """, temp.Root);

            Assert.Equal(2, r.ExitCode);
            Assert.Equal([
                "      1 \"East \"\"new\"\"\"",
                "      2 North",
                "      1 South",
                "\"Widget, large\",120",
                "region,amount",
                "North,120",
                "East \"new\""], r.Lines);
            Assert.Contains("no column 'nope'; the columns are region, product, amount", r.Err);
        }

        private static byte[] MakeZip(params (string Name, string Text)[] entries)
        {
            using MemoryStream buffer = new();
            using (ZipArchive zip = new(buffer, ZipArchiveMode.Create, leaveOpen: true))
                foreach ((string name, string text) in entries)
                    using (StreamWriter writer = new(zip.CreateEntry(name).Open()))
                        writer.Write(text);
            return buffer.ToArray();
        }
    }
}
