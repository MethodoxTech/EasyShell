using EasyShell.Hosting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace EasyShell.Utilities
{
    /// <summary>
    /// One built-in utility: what <c>ls</c>, <c>cat</c> or <c>grep</c> is when nothing has to be installed for it. It reads its arguments and input from the context, writes through it, and returns an exit code exactly as a program would, so the language treats it as one - statement, expression, pipeline stage, redirection, <c>$LAST_EXIT_CODE</c> and all.
    /// </summary>
    public delegate int ShellUtility(UtilityContext context);

    /// <summary>
    /// The utilities a host answers to by name, ahead of PATH.
    ///
    /// <para><b>Why they exist.</b> A shell is mostly its utilities, and on Windows there are none: <c>echo</c>, <c>ls</c>, <c>cat</c> and <c>grep</c> are not programs there at all, and the <c>find</c> and <c>sort</c> that are on PATH are Windows' own, which take different arguments and fail in their own words. A script or an agent that wrote <c>ls</c> worked on one machine and not the next depending on whether Git happened to put its copies on PATH. These are the same everywhere because they are part of <c>easy</c>.</para>
    ///
    /// <para><b>Precedence.</b> A utility wins over a program of the same name, so <c>find . -name "*.cs"</c> means this <c>find</c> on every machine. <c>RUN find ...</c> reaches the program instead, as it reaches past every other built-in, and so does a name written with its path or extension (<c>find.exe</c>).</para>
    ///
    /// <para><b>Where they work.</b> On the real machine: they read and write the disk through System.IO. <see cref="ShellHost.Default"/> carries <see cref="Standard"/>; a host built any other way carries <see cref="None"/> unless it asks, because a virtual machine has programs of its own and a sandbox must not be handed the disk by default.</para>
    /// </summary>
    public sealed class ShellUtilities
    {
        private readonly Dictionary<string, ShellUtility> _utilities;

        private ShellUtilities(Dictionary<string, ShellUtility> utilities) => _utilities = utilities;

        /// <summary>No utilities: every name goes on to the host's programs.</summary>
        public static ShellUtilities None { get; } = new(new(StringComparer.OrdinalIgnoreCase));

        /// <summary>The utilities <c>easy</c> ships; see the README's "Utilities" section for what each accepts.</summary>
        public static ShellUtilities Standard { get; } = new(new(StringComparer.OrdinalIgnoreCase)
        {
            ["echo"] = FileUtilities.Echo,
            ["pwd"] = FileUtilities.Pwd,
            ["ls"] = FileUtilities.Ls,
            ["dir"] = FileUtilities.Dir,
            ["cat"] = FileUtilities.Cat,
            ["head"] = FileUtilities.Head,
            ["tail"] = FileUtilities.Tail,
            ["touch"] = FileUtilities.Touch,
            ["find"] = FileUtilities.Find,
            ["basename"] = FileUtilities.Basename,
            ["dirname"] = FileUtilities.Dirname,
            ["which"] = FileUtilities.Which,
            ["env"] = FileUtilities.Env,
            ["sleep"] = FileUtilities.Sleep,
            ["tee"] = FileUtilities.Tee,
            ["grep"] = TextUtilities.Grep,
            ["wc"] = TextUtilities.Wc,
            ["sort"] = TextUtilities.Sort,
            ["uniq"] = TextUtilities.Uniq,
            ["diff"] = TextUtilities.Diff,
            ["json"] = DataUtilities.Json,
            ["csv"] = DataUtilities.Csv,
            ["unzip"] = DataUtilities.Unzip,
        });

        /// <summary>Every name, for completion and <c>which</c>.</summary>
        public IEnumerable<string> Names => _utilities.Keys.OrderBy(n => n, StringComparer.Ordinal);

        public bool TryGet(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ShellUtility? utility)
            => _utilities.TryGetValue(name, out utility);

        public bool Contains(string name) => _utilities.ContainsKey(name);

        /// <summary>This set with one utility added or replaced - how a host adds its own command, or swaps one of these for a better one.</summary>
        public ShellUtilities With(string name, ShellUtility utility)
            => new(new Dictionary<string, ShellUtility>(_utilities, StringComparer.OrdinalIgnoreCase) { [name] = utility });

        /// <summary>This set without the named utilities, so those names reach the programs on PATH again.</summary>
        public ShellUtilities Without(params string[] names)
        {
            Dictionary<string, ShellUtility> copy = new(_utilities, StringComparer.OrdinalIgnoreCase);
            foreach (string name in names) copy.Remove(name);
            return new(copy);
        }
    }

    /// <summary>
    /// What a utility sees: its name and arguments, the text piped into it (if any), and where its output and diagnostics go. Output goes straight to the console when the utility runs as a statement, and into a buffer when its text is a value or feeds the next stage of a pipeline - the utility cannot tell which, and does not need to.
    /// </summary>
    public sealed class UtilityContext
    {
        private readonly StringBuilder? _buffer;
        private readonly IShellConsole _console;

        public UtilityContext(ShellHost host, string name, IReadOnlyList<string> arguments, string? input, bool streamToConsole)
        {
            Host = host;
            Name = name;
            Arguments = arguments;
            Input = input;
            _console = host.Console;
            _buffer = streamToConsole ? null : new StringBuilder();
        }

        /// <summary>The same run with other arguments - output, input and name shared - for a utility that is another one under a different spelling (`dir` is `ls`).</summary>
        public UtilityContext(UtilityContext run, IReadOnlyList<string> arguments)
        {
            Host = run.Host;
            Name = run.Name;
            Arguments = arguments;
            Input = run.Input;
            _console = run._console;
            _buffer = run._buffer;
        }

        public ShellHost Host { get; }
        public string Name { get; }
        public IReadOnlyList<string> Arguments { get; }
        /// <summary>The previous pipeline stage's output, or the file a <c>&lt;</c> named; null when nothing was piped in.</summary>
        public string? Input { get; }
        /// <summary>What was written, when not streaming to the console.</summary>
        public string Output => _buffer?.ToString() ?? string.Empty;

        public void Write(string text)
        {
            if (_buffer is not null) _buffer.Append(text);
            else _console.Write(text);
        }

        public void WriteLine(string text)
        {
            if (_buffer is not null) _buffer.Append(text).Append('\n');
            else _console.WriteLine(text);
        }

        /// <summary>A diagnostic, prefixed with the utility's name the way every Unix tool does it: <c>cat: notes.txt: No such file or directory</c>.</summary>
        public void Error(string message) => _console.WriteErrorLine($"{Name}: {message}");

        /// <summary>The input to read when no file was named: what was piped in, or else the console's own input until it ends.</summary>
        public string ReadInput()
        {
            if (Input is not null) return Input;
            StringBuilder text = new();
            while (_console.ReadLine() is { } line)
                text.Append(line).Append('\n');
            return text.ToString();
        }

        /// <summary>A path as typed, made absolute against the working directory, with `~` and both separators understood.</summary>
        public string FullPath(string path) => Path.GetFullPath(ExpandPath(path));

        internal static string ExpandPath(string path)
        {
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
                path = HomeDirectory() + path[1..];
            return Commands.CommonUtilities.NormalizeSeparators(path);
        }

        internal static string HomeDirectory()
            => Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        /// <summary>A file's text for a utility that reads files: '-' is the input, a missing file or a folder is reported and gives null.</summary>
        public string? ReadFile(string path)
        {
            if (path == "-") return ReadInput();
            string full = FullPath(path);
            if (Directory.Exists(full)) { Error($"{path}: Is a directory"); return null; }
            if (!File.Exists(full)) { Error($"{path}: No such file or directory"); return null; }
            try { return File.ReadAllText(full); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Error($"{path}: {e.Message}"); return null; }
        }
    }

    /// <summary>Text as lines, the way every line-oriented tool needs it: '\r\n' and '\n' both end a line, and a final newline does not make an empty last line.</summary>
    internal static class Lines
    {
        public static List<string> Split(string text)
        {
            List<string> lines = [.. text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l)];
            if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            return lines;
        }
    }

    /// <summary>
    /// The usual Unix option grammar, so the utilities agree on it: single-letter flags that combine (<c>-rn</c>), options that take a value either attached or as the next word (<c>-n5</c>, <c>-n 5</c>, <c>--lines=5</c>), <c>-NUM</c> for a count where a tool takes one (<c>head -5</c>), <c>--</c> to end the options, and a lone <c>-</c> as an operand (the input). An option the utility does not know is an error that names it, never something silently ignored.
    /// </summary>
    internal sealed class Options
    {
        public readonly HashSet<char> Flags = [];
        public readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);
        public readonly List<(string Name, string Value)> Repeated = [];
        public readonly List<string> Operands = [];
        public string? Error;

        /// <param name="flags">Single-letter options that take no value.</param>
        /// <param name="valued">Single-letter options that take a value.</param>
        /// <param name="longNames">Long options: name to its short letter (or to itself when it has none), a trailing '=' meaning it takes a value.</param>
        /// <param name="numberOption">The valued letter a bare <c>-NUM</c> stands for, if any.</param>
        public static Options Parse(IReadOnlyList<string> args, string flags, string valued = "", IReadOnlyDictionary<string, string>? longNames = null, char? numberOption = null, bool stopAtFirstOperand = false)
        {
            Options o = new();
            for (int i = 0; i < args.Count; i++)
            {
                string a = args[i];
                if (a == "--")
                {
                    o.Operands.AddRange(args.Skip(i + 1));
                    break;
                }
                if (a.StartsWith("--", StringComparison.Ordinal) && a.Length > 2)
                {
                    string name = a[2..];
                    string? value = null;
                    int eq = name.IndexOf('=');
                    if (eq >= 0) { value = name[(eq + 1)..]; name = name[..eq]; }
                    if (longNames is null || !(longNames.TryGetValue(name, out string? target) || longNames.TryGetValue(name + "=", out target)))
                    {
                        o.Error = $"unknown option '--{name}'";
                        return o;
                    }
                    bool takesValue = longNames.ContainsKey(name + "=");
                    if (takesValue)
                    {
                        if (value is null)
                        {
                            if (i + 1 >= args.Count) { o.Error = $"option '--{name}' needs a value"; return o; }
                            value = args[++i];
                        }
                        o.Set(target, value);
                    }
                    else
                    {
                        if (value is not null) { o.Error = $"option '--{name}' takes no value"; return o; }
                        if (target.Length == 1) o.Flags.Add(target[0]); else o.Values[target] = "";
                    }
                    continue;
                }
                if (a.Length > 1 && a[0] == '-' && !(stopAtFirstOperand && o.Operands.Count > 0))
                {
                    if (numberOption is { } letter && a.Skip(1).All(char.IsDigit))
                    {
                        o.Set(letter.ToString(), a[1..]);
                        continue;
                    }
                    for (int j = 1; j < a.Length; j++)
                    {
                        char c = a[j];
                        if (valued.Contains(c))
                        {
                            string value;
                            if (j + 1 < a.Length) value = a[(j + 1)..];
                            else if (i + 1 < args.Count) value = args[++i];
                            else { o.Error = $"option '-{c}' needs a value"; return o; }
                            o.Set(c.ToString(), value);
                            break;
                        }
                        if (!flags.Contains(c))
                        {
                            o.Error = $"unknown option '-{c}'";
                            return o;
                        }
                        o.Flags.Add(c);
                    }
                    continue;
                }
                o.Operands.Add(a);
            }
            return o;
        }

        private void Set(string name, string value)
        {
            Values[name] = value;
            Repeated.Add((name, value));
        }

        public bool Has(char flag) => Flags.Contains(flag);

        public string? Value(string name) => Values.TryGetValue(name, out string? v) ? v : null;

        /// <summary>Reports a bad command line and gives the exit code for it, 2 as in POSIX.</summary>
        public static int Usage(UtilityContext context, string message, string usage)
        {
            context.Error(message);
            context.Host.Console.WriteErrorLine($"usage: {usage}");
            return 2;
        }
    }
}
