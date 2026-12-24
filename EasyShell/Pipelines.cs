using EasyShell.Exceptions;
using EasyShell.Hosting;
using EasyShell.Parsing;
using EasyShell.Types;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace EasyShell
{
    /// <summary>
    /// Pipelines (<c>a | b</c>) and redirection (<c>&gt;</c>, <c>&gt;&gt;</c>, <c>&lt;</c>, and for the error stream <c>2&gt;</c>, <c>2&gt;&gt;</c>, <c>2&gt;&amp;1</c>, <c>&amp;&gt;</c> and <c>&gt;&amp;2</c>).
    ///
    /// <para>The disambiguation rule is the whole design, and it is one sentence: <b>these symbols
    /// are operators only in NON-head position, and only unquoted.</b> EasyShell's comparisons and
    /// concatenation are ordinary commands that happen to be named <c>&gt;</c>, <c>&lt;</c> and
    /// <c>||</c>, and a command name is always the head of its argument list - so
    /// <c>(&gt; $a $b)</c> stays a comparison, <c>(|| "a" "b")</c> stays concatenation, and
    /// <c>echo "&gt;"</c> still prints a bracket, while <c>ls | wc</c> and <c>print hi &gt; f.txt</c>
    /// mean what every shell user expects. (<c>||</c> is additionally safe by construction: the
    /// tokenizer keeps it a single word, so it can never be read as two pipes.)</para>
    ///
    /// <para>Recognition happens in <see cref="Executor.ExecuteCommand"/>, the one funnel both
    /// statements and parenthesized expressions pass through, so <c>ls | wc -l</c> behaves
    /// identically as a statement and as <c>$n = (ls | wc -l)</c>.</para>
    ///
    /// <para><c>/dev/null</c> and <c>NUL</c> are the bin on every platform, so <c>2&gt;/dev/null</c> written on a Mac works on Windows and <c>&gt; NUL</c> written on Windows works on a Mac.</para>
    /// </summary>
    internal static class Pipelines
    {
        public const string Pipe = "|";
        public const string Write = ">";
        public const string Append = ">>";
        public const string Read = "<";
        public const string ErrorWrite = "2>";
        public const string ErrorAppend = "2>>";
        public const string ErrorToOutput = "2>&1";
        public const string OutputToError = ">&2";
        public const string BothWrite = "&>";
        public const string BothAppend = "&>>";

        private static readonly HashSet<string> Operators = [Pipe, Write, Append, Read, ErrorWrite, ErrorAppend, ErrorToOutput, OutputToError, BothWrite, BothAppend];

        /// <summary>An operator token, as opposed to a quoted argument that merely looks like one.</summary>
        private static bool IsOperator(Arg arg, out string op)
        {
            op = arg is AtomArg { WasQuoted: false } atom ? atom.Text : "";
            return Operators.Contains(op);
        }

        /// <summary>Does this command line use any pipe or redirection? Head position never counts.</summary>
        public static bool Uses(List<Arg> args)
        {
            for (int i = 1; i < args.Count; i++)
                if (IsOperator(args[i], out _)) return true;
            return false;
        }

        /// <summary>Whether a redirection target is the bin rather than a file.</summary>
        internal static bool IsNullDevice(string path)
            => path is "/dev/null" or "\\dev\\null" || path.Equals("NUL", StringComparison.OrdinalIgnoreCase) || path.Equals("NUL:", StringComparison.OrdinalIgnoreCase);

        private sealed class Stage
        {
            public List<Arg> Args = new();
            public Arg? StdinFrom;
            public Arg? StdoutTo;
            public bool AppendStdout;
            public Arg? StderrTo;
            public bool AppendStderr;
            public bool StderrToStdout;
            public bool StdoutToStderr;
        }

        // ------------------------------------------------------------------ splitting

        private static List<Stage> Split(List<Arg> args, int line)
        {
            List<Stage> stages = new() { new Stage() };

            for (int i = 0; i < args.Count; i++)
            {
                // Head position is never an operator: `(> $a $b)` is a comparison command.
                if (i > 0 && IsOperator(args[i], out string op))
                {
                    Stage stage = stages[^1];
                    if (op == Pipe)
                    {
                        if (stage.Args.Count == 0)
                            throw new EasyShellException($"{line}: '|' with no command before it.");
                        stages.Add(new Stage());
                        continue;
                    }
                    if (op == ErrorToOutput) { stage.StderrToStdout = true; continue; }
                    if (op == OutputToError) { stage.StdoutToStderr = true; continue; }

                    if (i + 1 >= args.Count)
                        throw new EasyShellException($"{line}: '{op}' needs a file name after it.");
                    if (IsOperator(args[i + 1], out string next))
                        throw new EasyShellException($"{line}: '{op}' needs a file name after it, not '{next}'.");

                    Arg target = args[++i];
                    switch (op)
                    {
                        case Read:
                            if (stage.StdinFrom is not null)
                                throw new EasyShellException($"{line}: more than one '<' for one command.");
                            stage.StdinFrom = target;
                            break;
                        case ErrorWrite or ErrorAppend:
                            stage.StderrTo = target;
                            stage.AppendStderr = op == ErrorAppend;
                            break;
                        default:   // > >> &> &>>
                            if (stage.StdoutTo is not null)
                                throw new EasyShellException($"{line}: more than one output redirection for one command.");
                            stage.StdoutTo = target;
                            stage.AppendStdout = op is Append or BothAppend;
                            if (op is BothWrite or BothAppend) stage.StderrToStdout = true;
                            break;
                    }
                    continue;
                }

                stages[^1].Args.Add(args[i]);
            }

            if (stages[^1].Args.Count == 0)
                throw new EasyShellException($"{line}: '|' with no command after it.");

            // Reading into a later stage or writing out of an earlier one would silently discard
            // the pipe that connects them; say so instead of doing something surprising.
            for (int i = 0; i < stages.Count; i++)
            {
                if (i > 0 && stages[i].StdinFrom is not null)
                    throw new EasyShellException(
                        $"{line}: '<' belongs on the first command of a pipeline - the pipe already feeds the rest.");
                if (i < stages.Count - 1 && stages[i].StdoutTo is not null)
                    throw new EasyShellException(
                        $"{line}: '>' belongs on the last command of a pipeline - the pipe already carries the rest.");
            }

            return stages;
        }

        // ------------------------------------------------------------------ execution

        public static Value Execute(Runtime rt, List<Arg> args, int line, bool statementContext)
        {
            List<Stage> stages = Split(args, line);
            IShellFileSystem fs = rt.Host.FileSystem;

            string? flowing = null;
            if (stages[0].StdinFrom is { } source)
            {
                string path = Executor.EvaluateArg(rt, source).AsString();
                if (IsNullDevice(path))
                    flowing = string.Empty;
                else
                {
                    string full = fs.GetFullPath(fs.NormalizeSeparators(path));
                    if (!fs.FileExists(full))
                        throw new EasyShellException($"{line}: cannot read '{path}': no such file.");
                    flowing = fs.ReadAllText(full);
                }
            }

            // A stage that exits non-zero does not stop its output: it flows on to the next stage and on to where the last one sends it - `git log 2>&1` that fails still shows git saying why - and then the first failure is reported, so the pipeline as a whole fails if any part of it did (bash calls this pipefail).
            (string Name, int ExitCode)? failed = null;
            for (int i = 0; i < stages.Count; i++)
            {
                (flowing, string name, int exitCode) = RunStage(rt, stages[i], flowing, line);
                if (exitCode != 0 && failed is null) failed = (name, exitCode);
            }

            Stage last = stages[^1];
            Value value = Value.Null;
            if (last.StdoutToStderr)
            {
                string text = (flowing ?? string.Empty).TrimEnd('\n', '\r');
                if (text.Length > 0)
                    rt.Host.Console.WriteErrorLine(text);
            }
            else if (last.StdoutTo is { } destination)
                WriteTo(rt, destination, flowing ?? string.Empty, last.AppendStdout);
            else
            {
                // No redirection: hand the text back. In statement context ExecuteStatement prints it;
                // in expression context it IS the value - so the trailing newline goes, exactly as it
                // does for a captured external program.
                string result = (flowing ?? string.Empty).TrimEnd('\n', '\r');
                if (result.Length > 0) value = new Value(ValueKind.String, result);
            }

            if (failed is { } failure)
            {
                // Shown before the failure is raised, since raising it discards the value.
                if (value.Kind != ValueKind.Null && statementContext && !Executor.IsContinueOnError(rt))
                    rt.Host.Console.WriteLine(value.AsString());
                Executor.CheckExitCode(rt, failure.Name, failure.ExitCode, line);
            }
            else
                Executor.SetLastExitCode(rt, 0);
            return value;
        }

        private static void WriteTo(Runtime rt, Arg destination, string text, bool append)
        {
            string target = Executor.EvaluateArg(rt, destination).AsString();
            if (IsNullDevice(target))
                return;
            IShellFileSystem fs = rt.Host.FileSystem;
            string path = fs.GetFullPath(fs.NormalizeSeparators(target));
            fs.WriteAllText(path, append && fs.FileExists(path)
                ? fs.ReadAllText(path) + text
                : text);
        }

        /// <summary>
        /// Run one stage with its stdin supplied as text, returning its stdout as text and its exit code. Utilities and the language's own commands run with their console captured, which is what makes <c>print hello &gt; f.txt</c> work as naturally as it reads; external programs go through the host's piped runner. A name the language or the host's utilities answer to is never looked for on PATH - `sort` here is the utility, not Windows' sort.exe - exactly as outside a pipeline.
        /// </summary>
        private static (string Output, string Name, int ExitCode) RunStage(Runtime rt, Stage stage, string? input, int line)
        {
            bool forceProgram = false;
            Value nameValue = Executor.EvaluateArg(rt, stage.Args[0]);
            string name = nameValue.AsString();

            // `RUN sort` in a pipeline is the program sort, fed by the pipe like any other.
            if (name.Equals("RUN", StringComparison.OrdinalIgnoreCase) && stage.Args.Count >= 2)
            {
                string program = Executor.EvaluateArg(rt, stage.Args[1]).AsString();
                stage.Args = [new AtomArg(stage.Args[1].Line, program, true), .. stage.Args.Skip(2)];
                name = program;
                forceProgram = true;
            }

            // Where this stage's diagnostics go: the console (the default), the stage's own output (2>&1), a file (2>), or nowhere (2>/dev/null).
            StringBuilder? errorFile = stage.StderrTo is not null ? new StringBuilder() : null;
            StringBuilder? merged = stage.StderrToStdout ? new StringBuilder() : null;

            bool isProgram = forceProgram || !string.IsNullOrWhiteSpace(name)
                && !rt.Host.Utilities.Contains(name)
                && !Executor.IsLanguageCommand(rt, name)
                && rt.Host.Processes.Resolve(name) is not null;

            try
            {
                if (isProgram)
                {
                    List<string> arguments = Executor.ProgramArguments(rt, stage.Args.Skip(1));

                    ProcessInvoker.ProcessResult result;
                    try
                    {
                        result = rt.Host.Processes.RunPiped(name, arguments, input, Executor.GetProcessTimeout(rt));
                    }
                    catch (Exception e)
                    {
                        throw Executor.FailedToStart(name, e, line);
                    }

                    string stderr = result.StdErr ?? string.Empty;
                    string output = result.StdOut ?? string.Empty;
                    if (merged is not null)
                        output = result.Interleaved ?? output + stderr;
                    else if (errorFile is not null)
                        errorFile.Append(stderr);
                    // A stage's stderr is NOT part of the pipe - it belongs on the terminal, or the
                    // one message explaining why the pipeline failed disappears into the next stage.
                    else if (!string.IsNullOrWhiteSpace(stderr))
                        rt.Host.Console.WriteErrorLine(stderr.TrimEnd('\n', '\r'));

                    return (output, name, result.ExitCode);
                }

                // A utility, a built-in, a function or a .NET call: capture what it writes.
                ShellHost saved = rt.Host;
                Action<string> onError = merged is not null ? text => merged.Append(text).Append('\n')
                    : errorFile is not null ? text => errorFile.Append(text).Append('\n')
                    : saved.Console.WriteErrorLine;
                CapturingConsole capture = new(saved.Console, input, onError);
                rt.Host = saved.WithConsole(capture);
                try
                {
                    if (!string.IsNullOrWhiteSpace(name) && saved.Utilities.TryGet(name, out Utilities.ShellUtility? utility))
                    {
                        (string output, int exitCode) = Executor.RunUtilityCaptured(rt, name, utility, Executor.ProgramArguments(rt, stage.Args.Skip(1)), input, line);
                        return (merged is null ? output : output + merged, name, exitCode);
                    }

                    Value produced = Executor.ExecuteCommand(rt, stage.Args, line, statementContext: false);

                    // A built-in may write (print), return a value (arithmetic), or both.
                    if (produced.Kind != ValueKind.Null)
                    {
                        string text = produced.AsString();
                        if (text.Length > 0) capture.Output.Append(text).Append('\n');
                    }
                    return (merged is null ? capture.Output.ToString() : capture.Output.ToString() + merged, name, 0);
                }
                finally
                {
                    rt.Host = saved;
                }
            }
            finally
            {
                // Written whether or not the stage succeeded: the reason it failed is usually what is in there.
                if (stage.StderrTo is { } target && errorFile is not null)
                    WriteTo(rt, target, errorFile.ToString(), stage.AppendStderr);
            }
        }

        /// <summary>
        /// A console whose output is collected rather than shown, and whose input is the text
        /// arriving from the previous stage. Errors go wherever the stage's redirections send them - by default still the real console: a diagnostic swallowed into a pipe is a diagnostic nobody reads.
        /// </summary>
        private sealed class CapturingConsole : IShellConsole
        {
            private readonly IShellConsole _inner;
            private readonly Action<string> _onError;
            private readonly string[]? _lines;
            private int _next;

            public readonly StringBuilder Output = new();

            public CapturingConsole(IShellConsole inner, string? input, Action<string> onError)
            {
                _inner = inner;
                _onError = onError;
                _lines = input?.Split('\n');
            }

            public void Write(string text) => Output.Append(text);
            public void WriteLine(string text) => Output.Append(text).Append('\n');
            public void WriteErrorLine(string text) => _onError(text);

            public string? ReadLine()
            {
                if (_lines is null) return _inner.ReadLine();
                // A trailing newline produces one empty tail element; that is EOF, not a line.
                while (_next < _lines.Length)
                {
                    string line = _lines[_next++];
                    if (_next == _lines.Length && line.Length == 0) break;
                    return line.TrimEnd('\r');
                }
                return null;
            }
        }
    }
}
