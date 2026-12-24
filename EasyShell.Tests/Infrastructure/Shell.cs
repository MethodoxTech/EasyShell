using EasyShell.Exceptions;
using System;
using System.IO;

namespace EasyShell.Tests.Infrastructure
{
    /// <summary>What a run left behind: the exit code `easy` would have returned, and its two output streams apart.</summary>
    public readonly record struct ShellResult(int ExitCode, string Out, string Err)
    {
        public string[] Lines => Out.Length == 0 ? [] : Out.TrimEnd('\n').Split('\n');
        public override string ToString() => $"exit {ExitCode}\n--- out\n{Out}--- err\n{Err}";
    }

    /// <summary>
    /// Runs a script the way `easy -c` and `easy script.easy` run one - non-interactive, from a working directory, with stdout and stderr captured apart and a script error turned into the exit code and the message the CLI would print - so a scenario can assert on exactly what a person or an agent would see.
    /// </summary>
    public static class Shell
    {
        public static ShellResult Run(string script, string? workingDirectory = null, string? input = null, params string[] arguments)
        {
            TextWriter originalOut = Console.Out, originalErr = Console.Error;
            TextReader originalIn = Console.In;
            string previous = Environment.CurrentDirectory;
            StringWriter output = new(), error = new();
            try
            {
                Console.SetOut(output);
                Console.SetError(error);
                Console.SetIn(new StringReader(input ?? string.Empty));
                if (workingDirectory is not null)
                    Environment.CurrentDirectory = workingDirectory;

                Runtime rt = new() { ScriptArguments = arguments };
                rt.InjectString("$EasyScriptRoot", Environment.CurrentDirectory);
                rt.InjectString("$EasyArgs", string.Join(" ", arguments));
                rt.InjectInt("$EasyArgCount", arguments.Length);
                int code;
                try
                {
                    code = new EasyShellEngine(rt).Run(script, "<scenario>");
                }
                catch (EasyShellException e)
                {
                    Console.Error.WriteLine($"(Error) {e.Message}");
                    code = e.ExitCode;
                }
                return new ShellResult(code, Normalize(output), Normalize(error));
            }
            finally
            {
                Console.SetOut(originalOut);
                Console.SetError(originalErr);
                Console.SetIn(originalIn);
                Environment.CurrentDirectory = previous;
            }
        }

        private static string Normalize(StringWriter writer) => writer.ToString().ReplaceLineEndings("\n");
    }
}
