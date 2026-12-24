using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace EasyShell.Utilities
{
    /// <summary>The utilities that look at files and folders, and the small ones that print something about the session.</summary>
    internal static class FileUtilities
    {
        #region echo, pwd, env, sleep
        /// <summary>echo [-n] [-e] [text...]: the words, one space apart. -n leaves off the newline, -e reads \n, \t and \\ in them.</summary>
        public static int Echo(UtilityContext c)
        {
            bool newline = true, escapes = false;
            int first = 0;
            // As in GNU echo, only a leading word made of n and e alone is an option; `echo -x` prints -x.
            while (first < c.Arguments.Count && c.Arguments[first] is { Length: > 1 } a && a[0] == '-' && a.Skip(1).All(ch => ch is 'n' or 'e'))
            {
                if (a.Contains('n')) newline = false;
                if (a.Contains('e')) escapes = true;
                first++;
            }
            string text = string.Join(" ", c.Arguments.Skip(first));
            if (escapes)
                text = text.Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\\", "\\");
            if (newline) c.WriteLine(text);
            else c.Write(text);
            return 0;
        }

        /// <summary>pwd: the working directory.</summary>
        public static int Pwd(UtilityContext c)
        {
            c.WriteLine(c.Host.Environment.CurrentDirectory);
            return 0;
        }

        /// <summary>env: every environment variable as NAME=value, sorted by name. Setting one is `setenv`; running a program under a changed environment is not offered.</summary>
        public static int Env(UtilityContext c)
        {
            if (c.Arguments.Count > 0)
                return Options.Usage(c, "takes no arguments here; set a variable with setenv NAME value, read one with $NAME", "env");
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().OrderBy(e => (string)e.Key, StringComparer.OrdinalIgnoreCase))
                c.WriteLine($"{entry.Key}={entry.Value}");
            return 0;
        }

        /// <summary>sleep SECONDS: waits. A number may carry s, m or h.</summary>
        public static int Sleep(UtilityContext c)
        {
            if (c.Arguments.Count != 1 || !TryParseDuration(c.Arguments[0], out TimeSpan wait))
                return Options.Usage(c, "expects one duration", "sleep SECONDS  (or 2m, 1.5h)");
            Thread.Sleep(wait);
            return 0;
        }

        private static bool TryParseDuration(string text, out TimeSpan span)
        {
            double scale = 1;
            if (text.EndsWith('s')) text = text[..^1];
            else if (text.EndsWith('m')) { scale = 60; text = text[..^1]; }
            else if (text.EndsWith('h')) { scale = 3600; text = text[..^1]; }
            bool ok = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds >= 0;
            span = ok ? TimeSpan.FromSeconds(seconds * scale) : default;
            return ok;
        }
        #endregion

        #region ls
        private static readonly Dictionary<string, string> LsLong = new() { ["all"] = "a", ["recursive"] = "R", ["directory"] = "d", ["classify"] = "F", ["human-readable"] = "h" };

        /// <summary>ls [-a] [-l] [-h] [-t] [-R] [-d] [-F] [-1] [path...]: one name per line, folders and files together in name order (newest first with -t). -l adds the type, size and time; -h writes sizes as 1.2K; -F marks folders with a slash; -R descends; -d lists a folder itself.</summary>
        public static int Ls(UtilityContext c)
        {
            const string usage = "ls [-alhtRdF1] [path...]";
            Options o = Options.Parse(c.Arguments, "alhRdF1At", longNames: LsLong);
            if (o.Error is not null) return Options.Usage(c, o.Error, usage);

            List<string> operands = o.Operands.Count == 0 ? ["."] : o.Operands;
            bool all = o.Has('a') || o.Has('A');
            int exit = 0;

            List<(string Shown, FileSystemInfo Info)> files = [];
            List<(string Shown, DirectoryInfo Info)> folders = [];
            foreach (string operand in operands)
            {
                string full = c.FullPath(operand);
                if (Directory.Exists(full))
                {
                    if (o.Has('d')) files.Add((operand, new DirectoryInfo(full)));
                    else folders.Add((operand, new DirectoryInfo(full)));
                }
                else if (File.Exists(full)) files.Add((operand, new FileInfo(full)));
                else
                {
                    c.Error($"cannot access '{operand}': No such file or directory");
                    exit = 2;
                }
            }

            foreach ((string shown, FileSystemInfo info) in files)
                c.WriteLine(Describe(info, shown, o));

            bool headers = folders.Count + files.Count > 1 || o.Has('R');
            bool firstBlock = files.Count == 0;
            foreach ((string shown, DirectoryInfo info) in folders)
                exit = Math.Max(exit, ListFolder(c, info, shown, o, all, headers, ref firstBlock));
            return exit;
        }

        private static int ListFolder(UtilityContext c, DirectoryInfo folder, string shown, Options o, bool all, bool headers, ref bool firstBlock)
        {
            List<FileSystemInfo> entries;
            try
            {
                IEnumerable<FileSystemInfo> visible = folder.EnumerateFileSystemInfos().Where(e => all || !e.Name.StartsWith('.'));
                entries = o.Has('t')
                    ? [.. visible.OrderByDescending(e => e.LastWriteTimeUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)]
                    : [.. visible.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                c.Error($"cannot open directory '{shown}': {e.Message}");
                return 2;
            }

            if (headers)
            {
                if (!firstBlock) c.WriteLine("");
                c.WriteLine(shown + ":");
            }
            firstBlock = false;

            foreach (FileSystemInfo entry in entries)
                c.WriteLine(Describe(entry, entry.Name, o));

            int exit = 0;
            if (o.Has('R'))
                foreach (DirectoryInfo sub in entries.OfType<DirectoryInfo>())
                    if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        exit = Math.Max(exit, ListFolder(c, sub, JoinShown(shown, sub.Name), o, all, headers: true, ref firstBlock));
            return exit;
        }

        private static string Describe(FileSystemInfo info, string shown, Options o)
        {
            bool folder = info is DirectoryInfo;
            string name = o.Has('F') && folder && !shown.EndsWith('/') && !shown.EndsWith('\\') ? shown + "/" : shown;
            if (!o.Has('l'))
                return name;

            string size = folder ? "-" : o.Has('h') ? HumanSize(((FileInfo)info).Length) : ((FileInfo)info).Length.ToString(CultureInfo.InvariantCulture);
            string when = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            return $"{(folder ? 'd' : '-')} {size,10} {when} {name}";
        }

        internal static string HumanSize(long bytes)
        {
            string[] units = ["B", "K", "M", "G", "T"];
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
            return unit == 0 ? $"{bytes}B" : value.ToString(value < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + units[unit];
        }

        /// <summary>A path below one the person typed, written with the separator they used - or the platform's when they used none.</summary>
        internal static string JoinShown(string shown, string name)
        {
            if (shown.EndsWith('/') || shown.EndsWith('\\')) return shown + name;
            char separator = shown.Contains('/') && !shown.Contains('\\') ? '/' : Path.DirectorySeparatorChar;
            return shown + separator + name;
        }

        /// <summary>
        /// dir [/b] [/s] [/a] [/o:d] [path...]: `ls` under the name Windows people type, taking cmd's switches - /s descends (-R), /a shows hidden names (-a), /o:d and /o-d sort by time (-t) - and ls's own options too. /b is accepted and changes nothing, since every listing here is bare names already. A switch it does not know is refused, as an unknown option is.
        /// </summary>
        public static int Dir(UtilityContext c)
        {
            List<string> translated = [];
            foreach (string argument in c.Arguments)
            {
                if (argument.Length < 2 || argument[0] != '/' || argument.IndexOf('/', 1) >= 0 || argument.Contains('\\'))
                {
                    translated.Add(argument);
                    continue;
                }
                string option = argument[1..].ToLowerInvariant();
                switch (option)
                {
                    case "b" or "w" or "p": break;
                    case "s": translated.Add("-R"); break;
                    case "a" or "ah" or "a:h": translated.Add("-a"); break;
                    case "o:d" or "od" or "o-d" or "o:-d": translated.Add("-t"); break;
                    case "o" or "o:n" or "on": break;
                    default: return Options.Usage(c, $"unknown switch '{argument}'", "dir [/b] [/s] [/a] [/o:d] [path...]  (or ls's options)");
                }
            }
            return Ls(new UtilityContext(c, translated));
        }
        #endregion

        #region cat, head, tail, tee, touch
        /// <summary>cat [-n] [file...]: the files' text, one after the other; no file, or '-', reads the input.</summary>
        public static int Cat(UtilityContext c)
        {
            Options o = Options.Parse(c.Arguments, "n", longNames: new Dictionary<string, string> { ["number"] = "n" });
            if (o.Error is not null) return Options.Usage(c, o.Error, "cat [-n] [file...]");

            int exit = 0, number = 1;
            foreach (string operand in o.Operands.Count == 0 ? ["-"] : o.Operands)
            {
                string? text = c.ReadFile(operand);
                if (text is null) { exit = 1; continue; }
                foreach (string line in Lines.Split(text))
                    c.WriteLine(o.Has('n') ? $"{number++,6}\t{line}" : line);
            }
            return exit;
        }

        private static readonly Dictionary<string, string> HeadTailLong = new() { ["lines="] = "n", ["bytes="] = "c", ["quiet"] = "q", ["silent"] = "q", ["verbose"] = "v" };

        /// <summary>head [-n COUNT | -COUNT] [-c BYTES] [file...]: the first ten lines, or as many as asked.</summary>
        public static int Head(UtilityContext c) => HeadOrTail(c, head: true);

        /// <summary>tail [-n COUNT | -COUNT | -n +FROM] [-c BYTES] [file...]: the last ten lines, or as many as asked; +FROM starts at that line.</summary>
        public static int Tail(UtilityContext c) => HeadOrTail(c, head: false);

        private static int HeadOrTail(UtilityContext c, bool head)
        {
            string usage = head ? "head [-n COUNT] [-c BYTES] [file...]" : "tail [-n COUNT|+FROM] [-c BYTES] [file...]";
            Dictionary<string, string> longNames = new(HeadTailLong);
            if (!head) longNames["follow"] = "f";
            Options o = Options.Parse(c.Arguments, head ? "qv" : "qvf", "nc", longNames, numberOption: 'n');
            if (o.Error is not null) return Options.Usage(c, o.Error, usage);
            if (o.Has('f')) return Options.Usage(c, "-f (follow) is not supported: a command that never ends would hold the shell", usage);

            string countText = o.Value("c") ?? o.Value("n") ?? "10";
            bool fromStart = !head && countText.StartsWith('+');
            if (!int.TryParse(fromStart ? countText[1..] : countText.TrimStart('-'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 0)
                return Options.Usage(c, $"invalid count '{countText}'", usage);
            bool bytes = o.Value("c") is not null;

            List<string> operands = o.Operands.Count == 0 ? ["-"] : o.Operands;
            bool headers = o.Has('v') || (operands.Count > 1 && !o.Has('q'));
            int exit = 0;
            for (int i = 0; i < operands.Count; i++)
            {
                string? text = c.ReadFile(operands[i]);
                if (text is null) { exit = 1; continue; }
                if (headers)
                {
                    if (i > 0) c.WriteLine("");
                    c.WriteLine($"==> {(operands[i] == "-" ? "standard input" : operands[i])} <==");
                }

                if (bytes)
                {
                    string part = head ? text[..Math.Min(count, text.Length)]
                        : fromStart ? text[Math.Min(Math.Max(count - 1, 0), text.Length)..]
                        : text[Math.Max(0, text.Length - count)..];
                    c.Write(part);
                    if (part.Length > 0 && !part.EndsWith('\n')) c.WriteLine("");
                    continue;
                }

                List<string> lines = Lines.Split(text);
                IEnumerable<string> selected = head ? lines.Take(count)
                    : fromStart ? lines.Skip(Math.Max(count - 1, 0))
                    : lines.Skip(Math.Max(0, lines.Count - count));
                foreach (string line in selected)
                    c.WriteLine(line);
            }
            return exit;
        }

        /// <summary>tee [-a] [file...]: the input, written to each file and passed on.</summary>
        public static int Tee(UtilityContext c)
        {
            Options o = Options.Parse(c.Arguments, "a", longNames: new Dictionary<string, string> { ["append"] = "a" });
            if (o.Error is not null) return Options.Usage(c, o.Error, "tee [-a] [file...]");
            string text = c.ReadInput();
            int exit = 0;
            foreach (string operand in o.Operands)
            {
                try
                {
                    string full = c.FullPath(operand);
                    if (o.Has('a')) File.AppendAllText(full, text);
                    else File.WriteAllText(full, text);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    c.Error($"{operand}: {e.Message}");
                    exit = 1;
                }
            }
            c.Write(text);
            return exit;
        }

        /// <summary>touch [-c] file...: makes each file that does not exist, and marks each one that does as changed now.</summary>
        public static int Touch(UtilityContext c)
        {
            Options o = Options.Parse(c.Arguments, "c", longNames: new Dictionary<string, string> { ["no-create"] = "c" });
            if (o.Error is not null || o.Operands.Count == 0) return Options.Usage(c, o.Error ?? "missing file operand", "touch [-c] file...");
            int exit = 0;
            foreach (string operand in o.Operands)
            {
                string full = c.FullPath(operand);
                try
                {
                    if (File.Exists(full) || Directory.Exists(full))
                        File.SetLastWriteTime(full, DateTime.Now);
                    else if (!o.Has('c'))
                        File.WriteAllBytes(full, []);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    c.Error($"cannot touch '{operand}': {(e is DirectoryNotFoundException ? "No such file or directory" : e.Message)}");
                    exit = 1;
                }
            }
            return exit;
        }
        #endregion

        #region find
        /// <summary>
        /// find [path...] [-name GLOB] [-iname GLOB] [-path GLOB] [-ipath GLOB] [-type f|d] [-maxdepth N] [-mindepth N] [-empty] [-newer FILE] [-not|!] [-delete] [-print]: every file and folder under each path (the working directory when none is named), in name order, that passes every test. Tests combine with AND only. Links to folders are listed but not descended into.
        /// </summary>
        public static int Find(UtilityContext c)
        {
            const string usage = "find [path...] [-name GLOB] [-iname GLOB] [-path GLOB] [-type f|d] [-maxdepth N] [-mindepth N] [-empty] [-newer FILE] [-not] [-delete]";
            List<string> roots = [];
            int i = 0;
            while (i < c.Arguments.Count && !(c.Arguments[i].StartsWith('-') && c.Arguments[i].Length > 1) && c.Arguments[i] != "!" && c.Arguments[i] != "(")
                roots.Add(c.Arguments[i++]);
            if (roots.Count == 0) roots.Add(".");

            List<Func<FileSystemInfo, string, bool>> tests = [];
            int maxDepth = int.MaxValue, minDepth = 0;
            bool delete = false, negateNext = false;

            for (; i < c.Arguments.Count; i++)
            {
                string a = c.Arguments[i];
                string NextValue()
                {
                    if (i + 1 >= c.Arguments.Count) throw new FormatException($"'{a}' needs a value");
                    return c.Arguments[++i];
                }

                Func<FileSystemInfo, string, bool>? test = null;
                try
                {
                    switch (a)
                    {
                        case "-name": { Regex r = Glob.ToRegex(NextValue(), crossSeparators: true, ignoreCase: false); test = (info, _) => r.IsMatch(info.Name); break; }
                        case "-iname": { Regex r = Glob.ToRegex(NextValue(), crossSeparators: true, ignoreCase: true); test = (info, _) => r.IsMatch(info.Name); break; }
                        case "-path" or "-wholename": { Regex r = Glob.ToRegex(NextValue().Replace('\\', '/'), crossSeparators: true, ignoreCase: false); test = (_, shown) => r.IsMatch(shown.Replace('\\', '/')); break; }
                        case "-ipath" or "-iwholename": { Regex r = Glob.ToRegex(NextValue().Replace('\\', '/'), crossSeparators: true, ignoreCase: true); test = (_, shown) => r.IsMatch(shown.Replace('\\', '/')); break; }
                        case "-type":
                            {
                                string type = NextValue();
                                if (type is not ("f" or "d")) throw new FormatException($"-type takes f or d, not '{type}'");
                                test = type == "f" ? (info, _) => info is FileInfo : (info, _) => info is DirectoryInfo;
                                break;
                            }
                        case "-maxdepth": maxDepth = ParseDepth(NextValue()); continue;
                        case "-mindepth": minDepth = ParseDepth(NextValue()); continue;
                        case "-empty":
                            test = (info, _) => info is FileInfo f ? f.Length == 0 : !((DirectoryInfo)info).EnumerateFileSystemInfos().Any();
                            break;
                        case "-newer":
                            {
                                string reference = NextValue();
                                string full = c.FullPath(reference);
                                if (!File.Exists(full) && !Directory.Exists(full)) throw new FormatException($"'{reference}': No such file or directory");
                                DateTime since = File.GetLastWriteTimeUtc(full);
                                test = (info, _) => info.LastWriteTimeUtc > since;
                                break;
                            }
                        case "-not" or "!": negateNext = !negateNext; continue;
                        case "-print": continue;
                        case "-delete": delete = true; continue;
                        case "-a" or "-and": continue;
                        case "-o" or "-or" or "(" or ")":
                            throw new FormatException($"'{a}' is not supported: the tests here combine with AND only");
                        case "-exec" or "-execdir" or "-ok":
                            throw new FormatException($"'{a}' is not supported: loop over the result instead, FOREACH $f (find ...) ... END");
                        default:
                            throw new FormatException($"unknown test '{a}'");
                    }
                }
                catch (FormatException e) { return Options.Usage(c, e.Message, usage); }

                if (negateNext)
                {
                    Func<FileSystemInfo, string, bool> inner = test!;
                    test = (info, shown) => !inner(info, shown);
                    negateNext = false;
                }
                tests.Add(test!);
            }

            int exit = 0;
            foreach (string root in roots)
            {
                string full = c.FullPath(root);
                FileSystemInfo? start = Directory.Exists(full) ? new DirectoryInfo(full) : File.Exists(full) ? new FileInfo(full) : null;
                if (start is null)
                {
                    c.Error($"'{root}': No such file or directory");
                    exit = 1;
                    continue;
                }
                List<(FileSystemInfo Info, string Shown)> found = [];
                Walk(start, root, 0);

                void Walk(FileSystemInfo info, string shown, int depth)
                {
                    if (depth >= minDepth && tests.All(t => t(info, shown)))
                        found.Add((info, shown));
                    if (depth >= maxDepth || info is not DirectoryInfo folder || (depth > 0 && folder.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                        return;
                    IEnumerable<FileSystemInfo> children;
                    try { children = [.. folder.EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal)]; }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        c.Error($"'{shown}': {e.Message}");
                        exit = 1;
                        return;
                    }
                    foreach (FileSystemInfo child in children)
                        Walk(child, JoinShown(shown, child.Name), depth + 1);
                }

                foreach ((FileSystemInfo info, string shown) in found)
                    c.WriteLine(shown);

                if (delete)
                {
                    // Deepest first, so a folder is empty by the time its turn comes - which is the only kind -delete removes.
                    foreach ((FileSystemInfo info, string shown) in found.AsEnumerable().Reverse())
                    {
                        try
                        {
                            if (info is FileInfo) Commands.CommonUtilities.DeleteFileResilient(info.FullName);
                            else if (!((DirectoryInfo)info).EnumerateFileSystemInfos().Any()) Directory.Delete(info.FullName);
                            else { c.Error($"cannot delete '{shown}': Directory not empty"); exit = 1; }
                        }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Exceptions.EasyShellException)
                        {
                            c.Error($"cannot delete '{shown}': {e.Message}");
                            exit = 1;
                        }
                    }
                }
            }
            return exit;
        }

        private static int ParseDepth(string text)
            => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int depth) && depth >= 0
                ? depth
                : throw new FormatException($"invalid depth '{text}'");
        #endregion

        #region basename, dirname, which
        /// <summary>basename PATH [SUFFIX]: the last part of a path, without SUFFIX when it ends with it.</summary>
        public static int Basename(UtilityContext c)
        {
            if (c.Arguments.Count is < 1 or > 2) return Options.Usage(c, "expects a path and an optional suffix", "basename PATH [SUFFIX]");
            string path = c.Arguments[0].TrimEnd('/', '\\');
            if (path.Length == 0) { c.WriteLine(c.Arguments[0].Length > 0 ? "/" : ""); return 0; }
            int cut = path.LastIndexOfAny(['/', '\\']);
            string name = cut >= 0 ? path[(cut + 1)..] : path;
            if (c.Arguments.Count == 2 && name.Length > c.Arguments[1].Length && name.EndsWith(c.Arguments[1], StringComparison.Ordinal))
                name = name[..^c.Arguments[1].Length];
            c.WriteLine(name);
            return 0;
        }

        /// <summary>dirname PATH: the path without its last part, or '.' when there is nothing before it.</summary>
        public static int Dirname(UtilityContext c)
        {
            if (c.Arguments.Count != 1) return Options.Usage(c, "expects one path", "dirname PATH");
            string path = c.Arguments[0].TrimEnd('/', '\\');
            int cut = path.LastIndexOfAny(['/', '\\']);
            string parent = cut < 0 ? "." : cut == 0 ? path[..1] : path[..cut];
            if (parent.Length == 2 && parent[1] == ':') parent += path[cut];   // C:\x -> C:\, not the drive-relative C:
            c.WriteLine(parent);
            return 0;
        }

        /// <summary>which [-a] NAME...: what each name runs - a command of the language, one of these utilities, or the program on PATH and where it is.</summary>
        public static int Which(UtilityContext c)
        {
            Options o = Options.Parse(c.Arguments, "a");
            if (o.Error is not null || o.Operands.Count == 0) return Options.Usage(c, o.Error ?? "expects a name", "which [-a] NAME...");
            int exit = 0;
            foreach (string name in o.Operands)
            {
                bool found = false;
                if (Executor.BuiltinCommandNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    c.WriteLine($"{name}: easy command");
                    found = true;
                }
                else if (c.Host.Utilities.Contains(name))
                {
                    c.WriteLine($"{name}: easy utility");
                    found = true;
                }
                if (!found || o.Has('a'))
                {
                    if (c.Host.Processes.Resolve(name) is { } path)
                    {
                        c.WriteLine(path);
                        found = true;
                    }
                }
                if (!found)
                {
                    c.Error($"no {name} in PATH");
                    exit = 1;
                }
            }
            return exit;
        }
        #endregion
    }

    /// <summary>A shell wildcard as a regular expression, for the utilities that match names and paths (<c>find -name</c>, <c>grep --include</c>).</summary>
    internal static class Glob
    {
        public static Regex ToRegex(string pattern, bool crossSeparators, bool ignoreCase)
        {
            StringBuilder r = new("^");
            for (int i = 0; i < pattern.Length; i++)
            {
                char ch = pattern[i];
                switch (ch)
                {
                    case '*': r.Append(crossSeparators ? ".*" : "[^/]*"); break;
                    case '?': r.Append(crossSeparators ? "." : "[^/]"); break;
                    case '[':
                        int close = pattern.IndexOf(']', i + 2);
                        if (close < 0) { r.Append("\\["); break; }
                        string set = pattern[(i + 1)..close];
                        if (set.StartsWith('!')) set = "^" + set[1..];
                        r.Append('[').Append(set.Replace("\\", "\\\\")).Append(']');
                        i = close;
                        break;
                    default: r.Append(Regex.Escape(ch.ToString())); break;
                }
            }
            r.Append('$');
            return new Regex(r.ToString(), RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None));
        }
    }
}
