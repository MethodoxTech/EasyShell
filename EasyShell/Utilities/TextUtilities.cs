using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace EasyShell.Utilities
{
    /// <summary>The utilities that read text line by line: searching, counting, sorting, comparing.</summary>
    internal static class TextUtilities
    {
        #region grep
        private static readonly Dictionary<string, string> GrepLong = new()
        {
            ["ignore-case"] = "i", ["invert-match"] = "v", ["line-number"] = "n", ["count"] = "c",
            ["files-with-matches"] = "l", ["files-without-match"] = "L", ["recursive"] = "r",
            ["extended-regexp"] = "E", ["fixed-strings"] = "F", ["perl-regexp"] = "P", ["word-regexp"] = "w", ["line-regexp"] = "x",
            ["only-matching"] = "o", ["no-filename"] = "h", ["with-filename"] = "H", ["quiet"] = "q", ["silent"] = "q", ["no-messages"] = "s",
            ["regexp="] = "e", ["max-count="] = "m", ["context="] = "C", ["after-context="] = "A", ["before-context="] = "B",
            ["include="] = "include", ["exclude="] = "exclude", ["exclude-dir="] = "exclude-dir",
        };

        /// <summary>
        /// grep [-ivnclLrEFPwxohHqs] [-e PATTERN] [-m N] [-A N] [-B N] [-C N] [--include GLOB] [--exclude GLOB] [--exclude-dir GLOB] PATTERN [file...]: the lines that match. Patterns are regular expressions - basic ones by default, as in POSIX (so `(` and `|` are literal and `\(` and `\|` are not), extended with -E, Perl-style with -P, plain text with -F. With -r and no file it searches the working directory, skipping files that hold binary data. The exit code is 0 when something matched, 1 when nothing did, 2 on an error.
        /// </summary>
        public static int Grep(UtilityContext c)
        {
            const string usage = "grep [-ivnclLrEFPwxohHqs] [-e PATTERN] [-m N] [-A N] [-B N] [-C N] PATTERN [file...]";
            Options o = Options.Parse(c.Arguments, "ivnclLrREFPwxohHqsI", "emABC", GrepLong);
            if (o.Error is not null) return Options.Usage(c, o.Error, usage);

            List<string> patterns = [.. o.Repeated.Where(r => r.Name == "e").Select(r => r.Value)];
            List<string> operands = o.Operands;
            if (patterns.Count == 0)
            {
                if (operands.Count == 0) return Options.Usage(c, "no pattern given", usage);
                patterns.Add(operands[0]);
                operands = [.. operands.Skip(1)];
            }

            Regex regex;
            try { regex = BuildRegex(patterns, o); }
            catch (ArgumentException e) { return Options.Usage(c, $"invalid pattern: {e.Message}", usage); }

            bool recursive = o.Has('r') || o.Has('R');
            int after = ParseCount(o.Value("A") ?? o.Value("C"));
            int before = ParseCount(o.Value("B") ?? o.Value("C"));
            int maxCount = o.Value("m") is { } m ? ParseCount(m) : int.MaxValue;
            if (after < 0 || before < 0 || maxCount < 0) return Options.Usage(c, "a count must be a whole number", usage);

            List<Regex> include = [.. o.Repeated.Where(r => r.Name == "include").Select(r => Glob.ToRegex(r.Value, true, OperatingSystem.IsWindows()))];
            List<Regex> exclude = [.. o.Repeated.Where(r => r.Name == "exclude").Select(r => Glob.ToRegex(r.Value, true, OperatingSystem.IsWindows()))];
            List<Regex> excludeDir = [.. o.Repeated.Where(r => r.Name == "exclude-dir").Select(r => Glob.ToRegex(r.Value.TrimEnd('/', '\\'), true, OperatingSystem.IsWindows()))];

            // What to search: (name shown, text or null for the input).
            List<string> targets = operands.Count == 0 ? [recursive ? "." : "-"] : operands;
            bool showNames = !o.Has('h') && (o.Has('H') || recursive || targets.Count > 1);

            bool matchedAny = false, error = false;
            foreach (string target in targets)
            {
                if (target != "-" && recursive && Directory.Exists(c.FullPath(target)))
                {
                    foreach (string file in WalkFiles(c, target, excludeDir, ref error))
                    {
                        string name = Path.GetFileName(file);
                        if (include.Count > 0 && !include.Any(r => r.IsMatch(name))) continue;
                        if (exclude.Any(r => r.IsMatch(name))) continue;
                        string? text = TryRead(c, file, c.FullPath(file), o.Has('s'), ref error);
                        if (text is null || LooksBinary(text) && o.Has('I')) continue;
                        if (SearchOne(c, file, text, regex, o, showNames, before, after, maxCount)) matchedAny = true;
                        if (matchedAny && o.Has('q')) return 0;
                    }
                    continue;
                }

                string? content;
                if (target == "-") content = c.ReadInput();
                else if (Directory.Exists(c.FullPath(target)))
                {
                    if (!o.Has('s')) c.Error($"{target}: Is a directory");
                    error = true;
                    continue;
                }
                else content = TryRead(c, target, c.FullPath(target), o.Has('s'), ref error);
                if (content is null) continue;
                if (SearchOne(c, target == "-" ? "(standard input)" : target, content, regex, o, showNames, before, after, maxCount)) matchedAny = true;
                if (matchedAny && o.Has('q')) return 0;
            }
            return error ? 2 : matchedAny ? 0 : 1;
        }

        private static int ParseCount(string? text)
            => text is null ? 0 : int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 0 ? n : -1;

        private static string? TryRead(UtilityContext c, string shown, string full, bool silent, ref bool error)
        {
            if (!File.Exists(full))
            {
                if (!silent) c.Error($"{shown}: No such file or directory");
                error = true;
                return null;
            }
            try { return File.ReadAllText(full); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!silent) c.Error($"{shown}: {e.Message}");
                error = true;
                return null;
            }
        }

        private static IEnumerable<string> WalkFiles(UtilityContext c, string root, List<Regex> excludeDir, ref bool error)
        {
            List<string> files = [];
            bool failed = false;
            void Walk(string shown, string full)
            {
                IEnumerable<FileSystemInfo> entries;
                try { entries = [.. new DirectoryInfo(full).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal)]; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    c.Error($"{shown}: {e.Message}");
                    failed = true;
                    return;
                }
                foreach (FileSystemInfo entry in entries)
                {
                    string childShown = FileUtilities.JoinShown(shown, entry.Name);
                    if (entry is DirectoryInfo dir)
                    {
                        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || excludeDir.Any(r => r.IsMatch(dir.Name))) continue;
                        Walk(childShown, dir.FullName);
                    }
                    else files.Add(childShown);
                }
            }
            Walk(root, c.FullPath(root));
            if (failed) error = true;
            return files;
        }

        private static bool LooksBinary(string text) => text.AsSpan(0, Math.Min(text.Length, 8000)).Contains('\0');

        private static Regex BuildRegex(List<string> patterns, Options o)
        {
            IEnumerable<string> parts = patterns.Select(p =>
                o.Has('F') ? Regex.Escape(p)
                : o.Has('E') || o.Has('P') ? p
                : BasicToExtended(p));
            string alternation = string.Join("|", parts.Select(p => $"(?:{p})"));
            if (o.Has('w')) alternation = $@"(?<![\w])(?:{alternation})(?![\w])";
            if (o.Has('x')) alternation = $"^(?:{alternation})$";
            return new Regex(alternation, RegexOptions.CultureInvariant | (o.Has('i') ? RegexOptions.IgnoreCase : RegexOptions.None));
        }

        /// <summary>A POSIX basic regular expression in the extended syntax .NET reads: in a basic one `( ) | + ? { }` are ordinary characters and their backslashed forms are the operators, the other way round.</summary>
        internal static string BasicToExtended(string pattern)
        {
            StringBuilder r = new();
            bool inClass = false;
            for (int i = 0; i < pattern.Length; i++)
            {
                char ch = pattern[i];
                if (inClass)
                {
                    r.Append(ch);
                    if (ch == ']') inClass = false;
                    continue;
                }
                if (ch == '[')
                {
                    inClass = true;
                    r.Append(ch);
                    if (i + 1 < pattern.Length && pattern[i + 1] == '^') r.Append(pattern[++i]);
                    if (i + 1 < pattern.Length && pattern[i + 1] == ']') r.Append(pattern[++i]);
                    continue;
                }
                if (ch == '\\' && i + 1 < pattern.Length)
                {
                    char next = pattern[++i];
                    if (next is '(' or ')' or '|' or '+' or '?' or '{' or '}') r.Append(next);
                    else r.Append('\\').Append(next);
                    continue;
                }
                if (ch is '(' or ')' or '|' or '+' or '?' or '{' or '}') r.Append('\\').Append(ch);
                else r.Append(ch);
            }
            return r.ToString();
        }

        /// <summary>Searches one file's text and prints what grep prints for it; true when anything matched.</summary>
        private static bool SearchOne(UtilityContext c, string name, string text, Regex regex, Options o, bool showNames, int before, int after, int maxCount)
        {
            bool invert = o.Has('v');
            List<string> lines = Lines.Split(text);
            List<int> hits = [];
            for (int i = 0; i < lines.Count && hits.Count < maxCount; i++)
                if (regex.IsMatch(lines[i]) != invert)
                    hits.Add(i);

            if (o.Has('q')) return hits.Count > 0;
            if (o.Has('L')) { if (hits.Count == 0) c.WriteLine(name); return hits.Count > 0; }
            if (o.Has('l')) { if (hits.Count > 0) c.WriteLine(name); return hits.Count > 0; }
            if (o.Has('c')) { c.WriteLine(showNames ? $"{name}:{hits.Count}" : hits.Count.ToString(CultureInfo.InvariantCulture)); return hits.Count > 0; }
            if (hits.Count == 0) return false;

            if (LooksBinary(text))
            {
                c.WriteLine($"Binary file {name} matches");
                return true;
            }

            string Prefix(int index, char separator)
                => (showNames ? name + separator : "") + (o.Has('n') ? (index + 1).ToString(CultureInfo.InvariantCulture) + separator : "");

            if (o.Has('o') && !invert)
            {
                foreach (int index in hits)
                    foreach (Match match in regex.Matches(lines[index]))
                        if (match.Length > 0)
                            c.WriteLine(Prefix(index, ':') + match.Value);
                return true;
            }

            HashSet<int> hitSet = [.. hits];
            int lastPrinted = -1;
            foreach (int index in hits)
            {
                int from = Math.Max(index - before, lastPrinted + 1);
                if ((before > 0 || after > 0) && lastPrinted >= 0 && from > lastPrinted + 1)
                    c.WriteLine("--");
                for (int i = from; i < index; i++)
                    c.WriteLine(Prefix(i, '-') + lines[i]);
                if (index > lastPrinted)
                    c.WriteLine(Prefix(index, ':') + lines[index]);
                lastPrinted = Math.Max(lastPrinted, index);
                for (int i = index + 1; i <= Math.Min(index + after, lines.Count - 1); i++)
                {
                    if (hitSet.Contains(i)) break;
                    c.WriteLine(Prefix(i, '-') + lines[i]);
                    lastPrinted = i;
                }
            }
            return true;
        }
        #endregion

        #region wc
        /// <summary>wc [-l] [-w] [-c] [-m] [file...]: lines, words and bytes (or characters with -m), and a total for several files. A single count of the input prints the bare number, so `$n = (wc -l &lt; list.txt)` is a number.</summary>
        public static int Wc(UtilityContext c)
        {
            Options o = Options.Parse(c.Arguments, "lwcm", longNames: new Dictionary<string, string> { ["lines"] = "l", ["words"] = "w", ["bytes"] = "c", ["chars"] = "m" });
            if (o.Error is not null) return Options.Usage(c, o.Error, "wc [-lwcm] [file...]");
            bool any = o.Has('l') || o.Has('w') || o.Has('c') || o.Has('m');
            bool lines = !any || o.Has('l'), words = !any || o.Has('w'), bytes = !any || o.Has('c'), chars = o.Has('m');

            List<string> operands = o.Operands.Count == 0 ? ["-"] : o.Operands;
            long[] total = new long[4];
            int exit = 0;
            foreach (string operand in operands)
            {
                string? text = c.ReadFile(operand);
                if (text is null) { exit = 1; continue; }
                long[] counts =
                [
                    text.Count(ch => ch == '\n'),
                    text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length,
                    operand != "-" && File.Exists(c.FullPath(operand)) ? new FileInfo(c.FullPath(operand)).Length : Encoding.UTF8.GetByteCount(text),
                    text.Length,
                ];
                for (int i = 0; i < 4; i++) total[i] += counts[i];
                c.WriteLine(Format(counts, operand == "-" ? null : operand));
            }
            if (operands.Count > 1) c.WriteLine(Format(total, "total"));
            return exit;

            string Format(long[] counts, string? name)
            {
                List<string> columns = [];
                if (lines) columns.Add(counts[0].ToString(CultureInfo.InvariantCulture));
                if (words) columns.Add(counts[1].ToString(CultureInfo.InvariantCulture));
                if (chars) columns.Add(counts[3].ToString(CultureInfo.InvariantCulture));
                if (bytes) columns.Add(counts[2].ToString(CultureInfo.InvariantCulture));
                if (name is not null) columns.Add(name);
                return string.Join(" ", columns);
            }
        }
        #endregion

        #region sort, uniq
        private static readonly Dictionary<string, string> SortLong = new()
        {
            ["reverse"] = "r", ["numeric-sort"] = "n", ["unique"] = "u", ["ignore-case"] = "f", ["ignore-leading-blanks"] = "b",
            ["version-sort"] = "V", ["key="] = "k", ["field-separator="] = "t", ["output="] = "o",
        };

        /// <summary>sort [-r] [-n] [-V] [-u] [-f] [-b] [-k FIELD[,END]] [-t SEP] [-o FILE] [file...]: the lines in order - by character code (the same on every machine, whatever its language), by number with -n, by version with -V. -k sorts by fields counted from 1, split at -t or at runs of blanks.</summary>
        public static int Sort(UtilityContext c)
        {
            const string usage = "sort [-rnVufb] [-k FIELD[,END]] [-t SEP] [-o FILE] [file...]";
            Options o = Options.Parse(c.Arguments, "rnufbVs", "kto", SortLong);
            if (o.Error is not null) return Options.Usage(c, o.Error, usage);

            List<string> lines = [];
            int exit = 0;
            foreach (string operand in o.Operands.Count == 0 ? ["-"] : o.Operands)
            {
                string? text = c.ReadFile(operand);
                if (text is null) { exit = 2; continue; }
                lines.AddRange(Lines.Split(text));
            }

            string? separator = o.Value("t");
            int keyStart = 0, keyEnd = 0;
            if (o.Value("k") is { } key)
            {
                string[] bounds = key.Split(',');
                if (!int.TryParse(new string(bounds[0].TakeWhile(char.IsDigit).ToArray()), out keyStart) || keyStart < 1
                    || (bounds.Length > 1 && (!int.TryParse(new string(bounds[1].TakeWhile(char.IsDigit).ToArray()), out keyEnd) || keyEnd < keyStart)))
                    return Options.Usage(c, $"invalid key '{key}'", usage);
                if (bounds[0].Contains('n')) o.Flags.Add('n');
                if (bounds[0].Contains('r')) o.Flags.Add('r');
            }

            string KeyOf(string line)
            {
                string k = line;
                if (keyStart > 0)
                {
                    string[] fields = separator is null ? line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : line.Split(separator);
                    int last = keyEnd > 0 ? Math.Min(keyEnd, fields.Length) : fields.Length;
                    k = keyStart <= fields.Length ? string.Join(separator ?? " ", fields[(keyStart - 1)..last]) : "";
                }
                return o.Has('b') ? k.TrimStart() : k;
            }

            StringComparison comparison = o.Has('f') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Comparison<string> compare = o.Has('n') ? (a, b) => LeadingNumber(KeyOf(a)).CompareTo(LeadingNumber(KeyOf(b)))
                : o.Has('V') ? (a, b) => CompareVersions(KeyOf(a), KeyOf(b))
                : (a, b) => string.Compare(KeyOf(a), KeyOf(b), comparison);

            // A stable sort, so lines that compare equal keep their order - which is what makes sorting by one key and then another work.
            List<string> sorted = [.. lines.Select((line, index) => (line, index))
                .OrderBy(x => x, Comparer<(string line, int index)>.Create((x, y) =>
                {
                    int r = compare(x.line, y.line);
                    if (o.Has('r')) r = -r;
                    return r != 0 ? r : x.index.CompareTo(y.index);
                }))
                .Select(x => x.line)];

            if (o.Has('u'))
                sorted = [.. sorted.Where((line, i) => i == 0 || compare(sorted[i - 1], line) != 0)];

            if (o.Value("o") is { } output)
            {
                File.WriteAllText(c.FullPath(output), sorted.Count == 0 ? "" : string.Join("\n", sorted) + "\n");
                return exit;
            }
            foreach (string line in sorted)
                c.WriteLine(line);
            return exit;
        }

        private static double LeadingNumber(string text)
        {
            text = text.TrimStart();
            int end = 0;
            if (end < text.Length && (text[end] == '-' || text[end] == '+')) end++;
            while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.')) end++;
            return double.TryParse(text[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 0;
        }

        /// <summary>1.9 before 1.10: runs of digits compare as numbers, everything else as text.</summary>
        internal static int CompareVersions(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsDigit(a[i])) i++;
                    while (j < b.Length && char.IsDigit(b[j])) j++;
                    string na = a[si..i].TrimStart('0'), nb = b[sj..j].TrimStart('0');
                    int r = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : string.CompareOrdinal(na, nb);
                    if (r != 0) return r;
                }
                else
                {
                    int r = a[i].CompareTo(b[j]);
                    if (r != 0) return r;
                    i++; j++;
                }
            }
            return (a.Length - i).CompareTo(b.Length - j);
        }

        /// <summary>uniq [-c] [-d] [-u] [-i] [file]: the input with each run of identical lines folded to one; -c counts them, -d keeps only repeated ones, -u only unrepeated ones. Only neighbours fold, so sort first to fold them all.</summary>
        public static int Uniq(UtilityContext c)
        {
            Options o = Options.Parse(c.Arguments, "cdui", longNames: new Dictionary<string, string> { ["count"] = "c", ["repeated"] = "d", ["unique"] = "u", ["ignore-case"] = "i" });
            if (o.Error is not null || o.Operands.Count > 1) return Options.Usage(c, o.Error ?? "reads one file", "uniq [-cdui] [file]");
            string? text = c.ReadFile(o.Operands.Count == 0 ? "-" : o.Operands[0]);
            if (text is null) return 1;

            StringComparison comparison = o.Has('i') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            List<string> lines = Lines.Split(text);
            for (int i = 0; i < lines.Count;)
            {
                int j = i + 1;
                while (j < lines.Count && string.Equals(lines[i], lines[j], comparison)) j++;
                int count = j - i;
                if ((!o.Has('d') || count > 1) && (!o.Has('u') || count == 1))
                    c.WriteLine(o.Has('c') ? $"{count,7} {lines[i]}" : lines[i]);
                i = j;
            }
            return 0;
        }
        #endregion

        #region diff
        private static readonly Dictionary<string, string> DiffLong = new()
        {
            ["brief"] = "q", ["recursive"] = "r", ["ignore-case"] = "i", ["ignore-all-space"] = "w", ["ignore-space-change"] = "b",
            ["new-file"] = "N", ["unified"] = "u", ["unified="] = "U",
        };

        /// <summary>diff [-u] [-U N] [-q] [-r] [-N] [-i] [-w] [-b] FROM TO: what changed between two files, always in the unified format (`-u` is accepted and changes nothing). With -r two folders are compared file by file. The exit code is 0 when they are the same, 1 when they differ and 2 on an error, so `diff a b` works as a test.</summary>
        public static int Diff(UtilityContext c)
        {
            const string usage = "diff [-uqrNiwb] [-U LINES] FROM TO";
            Options o = Options.Parse(c.Arguments, "uqrNiwbsa", "U", DiffLong);
            if (o.Error is not null || o.Operands.Count != 2) return Options.Usage(c, o.Error ?? "expects two files to compare", usage);
            int context = 3;
            if (o.Value("U") is { } u && (!int.TryParse(u, out context) || context < 0))
                return Options.Usage(c, $"invalid context length '{u}'", usage);

            string from = o.Operands[0], to = o.Operands[1];
            string fromFull = from == "-" ? "-" : c.FullPath(from), toFull = to == "-" ? "-" : c.FullPath(to);
            bool fromDir = Directory.Exists(fromFull), toDir = Directory.Exists(toFull);

            if (fromDir && toDir)
                return DiffFolders(c, from, fromFull, to, toFull, o, context);
            // `diff file folder` compares with the file of the same name inside the folder.
            if (fromDir) { fromFull = Path.Combine(fromFull, Path.GetFileName(toFull)); from = FileUtilities.JoinShown(from, Path.GetFileName(toFull)); }
            else if (toDir) { toFull = Path.Combine(toFull, Path.GetFileName(fromFull)); to = FileUtilities.JoinShown(to, Path.GetFileName(fromFull)); }
            return DiffFiles(c, from, fromFull, to, toFull, o, context);
        }

        private static int DiffFolders(UtilityContext c, string from, string fromFull, string to, string toFull, Options o, int context)
        {
            SortedSet<string> names = new(StringComparer.Ordinal);
            foreach (string path in Directory.EnumerateFileSystemEntries(fromFull)) names.Add(Path.GetFileName(path));
            foreach (string path in Directory.EnumerateFileSystemEntries(toFull)) names.Add(Path.GetFileName(path));

            int exit = 0;
            foreach (string name in names)
            {
                string a = Path.Combine(fromFull, name), b = Path.Combine(toFull, name);
                string aShown = FileUtilities.JoinShown(from, name), bShown = FileUtilities.JoinShown(to, name);
                bool aExists = File.Exists(a) || Directory.Exists(a), bExists = File.Exists(b) || Directory.Exists(b);
                if (!aExists || !bExists)
                {
                    if (o.Has('N') && (File.Exists(a) || File.Exists(b)))
                    {
                        exit = Math.Max(exit, DiffFiles(c, aShown, a, bShown, b, o, context));
                        continue;
                    }
                    c.WriteLine($"Only in {(aExists ? from : to)}: {name}");
                    exit = Math.Max(exit, 1);
                    continue;
                }
                if (Directory.Exists(a) && Directory.Exists(b))
                {
                    if (o.Has('r')) exit = Math.Max(exit, DiffFolders(c, aShown, a, bShown, b, o, context));
                    else c.WriteLine($"Common subdirectories: {aShown} and {bShown}");
                    continue;
                }
                if (Directory.Exists(a) != Directory.Exists(b))
                {
                    c.WriteLine($"File {(Directory.Exists(a) ? aShown : bShown)} is a directory while file {(Directory.Exists(a) ? bShown : aShown)} is a regular file");
                    exit = Math.Max(exit, 1);
                    continue;
                }
                exit = Math.Max(exit, DiffFiles(c, aShown, a, bShown, b, o, context, header: true));
            }
            return exit;
        }

        private static int DiffFiles(UtilityContext c, string from, string fromFull, string to, string toFull, Options o, int context, bool header = false)
        {
            string? ReadSide(string shown, string full)
            {
                if (full == "-") return c.ReadInput();
                if (File.Exists(full)) return File.ReadAllText(full);
                if (o.Has('N')) return "";
                c.Error($"{shown}: No such file or directory");
                return null;
            }
            string? a = ReadSide(from, fromFull), b = ReadSide(to, toFull);
            if (a is null || b is null) return 2;

            Func<string, string> normalize = line =>
            {
                if (o.Has('w')) line = Regex.Replace(line, @"\s+", "");
                else if (o.Has('b')) line = Regex.Replace(line.TrimEnd(), @"\s+", " ");
                return o.Has('i') ? line.ToLowerInvariant() : line;
            };

            List<string> aLines = Lines.Split(a), bLines = Lines.Split(b);
            List<(char Op, string Line)> edits = LineDiff.Compute(aLines, bLines, normalize);
            if (edits.All(e => e.Op == ' ')) return 0;

            if (o.Has('q'))
            {
                c.WriteLine($"Files {from} and {to} differ");
                return 1;
            }
            if (!o.Has('a') && (LooksBinary(a) || LooksBinary(b)))
            {
                c.WriteLine($"Binary files {from} and {to} differ");
                return 1;
            }

            if (header) c.WriteLine($"diff {string.Join(" ", c.Arguments.Where(x => x.StartsWith('-')))} {from} {to}".Replace("  ", " "));
            c.WriteLine($"--- {from}");
            c.WriteLine($"+++ {to}");
            foreach (string line in LineDiff.Unified(edits, context))
                c.WriteLine(line);
            return 1;
        }
        #endregion
    }

    /// <summary>Myers' difference algorithm over lines, and the unified format's hunks.</summary>
    internal static class LineDiff
    {
        /// <summary>The edit script turning <paramref name="a"/> into <paramref name="b"/>: ' ' kept, '-' removed, '+' added. Lines compare through <paramref name="normalize"/> and print as they were.</summary>
        public static List<(char Op, string Line)> Compute(List<string> a, List<string> b, Func<string, string> normalize)
        {
            Dictionary<string, int> ids = new(StringComparer.Ordinal);
            int[] A = [.. a.Select(l => Id(normalize(l)))], B = [.. b.Select(l => Id(normalize(l)))];
            int Id(string s) { if (!ids.TryGetValue(s, out int id)) ids[s] = id = ids.Count; return id; }

            int prefix = 0;
            while (prefix < A.Length && prefix < B.Length && A[prefix] == B[prefix]) prefix++;
            int suffix = 0;
            while (suffix < A.Length - prefix && suffix < B.Length - prefix && A[^(suffix + 1)] == B[^(suffix + 1)]) suffix++;

            List<(char, string)> edits = [];
            for (int i = 0; i < prefix; i++) edits.Add((' ', a[i]));
            edits.AddRange(Middle(A, B, a, b, prefix, A.Length - suffix, prefix, B.Length - suffix));
            for (int i = A.Length - suffix; i < A.Length; i++) edits.Add((' ', a[i]));
            return edits;
        }

        private static List<(char, string)> Middle(int[] A, int[] B, List<string> a, List<string> b, int aStart, int aEnd, int bStart, int bEnd)
        {
            int n = aEnd - aStart, m = bEnd - bStart, max = n + m;
            List<(char, string)> result = [];
            if (n == 0 || m == 0)
            {
                for (int i = aStart; i < aEnd; i++) result.Add(('-', a[i]));
                for (int j = bStart; j < bEnd; j++) result.Add(('+', b[j]));
                return result;
            }

            // Past this many differences the trace grows too large to keep; the rest is reported as one replacement, which is still a correct diff, only a coarser one.
            const int maxD = 2000;
            int offset = max + 1;
            int[] v = new int[2 * max + 3];
            // Each step keeps only the diagonals the backtrack can read at that step, -(d+1)..d+1, so the trace is O(D²) rather than O(D·(N+M)).
            List<int[]> trace = [];
            int found = -1;
            for (int d = 0; d <= Math.Min(max, maxD); d++)
            {
                trace.Add(v[(offset - d - 1)..(offset + d + 2)]);
                for (int k = -d; k <= d; k += 2)
                {
                    int x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                    int y = x - k;
                    while (x < n && y < m && A[aStart + x] == B[bStart + y]) { x++; y++; }
                    v[offset + k] = x;
                    if (x >= n && y >= m) { found = d; break; }
                }
                if (found >= 0) break;
            }
            if (found < 0)
            {
                for (int i = aStart; i < aEnd; i++) result.Add(('-', a[i]));
                for (int j = bStart; j < bEnd; j++) result.Add(('+', b[j]));
                return result;
            }

            int cx = n, cy = m;
            List<(char, string)> reversed = [];
            for (int d = found; d >= 0; d--)
            {
                int[] pv = trace[d];
                int po = d + 1;   // the slice's own offset
                int k = cx - cy;
                int prevK = k == -d || (k != d && pv[po + k - 1] < pv[po + k + 1]) ? k + 1 : k - 1;
                int prevX = d == 0 ? 0 : pv[po + prevK];
                int prevY = d == 0 ? 0 : prevX - prevK;
                while (cx > prevX && cy > prevY) { reversed.Add((' ', a[aStart + cx - 1])); cx--; cy--; }
                if (d == 0) break;
                if (cx == prevX) reversed.Add(('+', b[bStart + cy - 1]));
                else reversed.Add(('-', a[aStart + cx - 1]));
                cx = prevX; cy = prevY;
            }
            reversed.Reverse();
            return reversed;
        }

        /// <summary>The edit script as unified hunks with <paramref name="context"/> unchanged lines around each change.</summary>
        public static IEnumerable<string> Unified(List<(char Op, string Line)> edits, int context)
        {
            List<int> changes = [.. Enumerable.Range(0, edits.Count).Where(i => edits[i].Op != ' ')];
            int index = 0;
            while (index < changes.Count)
            {
                int start = Math.Max(0, changes[index] - context);
                int end = changes[index];
                while (index + 1 < changes.Count && changes[index + 1] - end <= 2 * context + 1) end = changes[++index];
                end = Math.Min(edits.Count - 1, end + context);
                index++;

                int aLine = 1 + edits.Take(start).Count(e => e.Op != '+');
                int bLine = 1 + edits.Take(start).Count(e => e.Op != '-');
                int aCount = 0, bCount = 0;
                List<string> body = [];
                for (int i = start; i <= end; i++)
                {
                    (char op, string line) = edits[i];
                    if (op != '+') aCount++;
                    if (op != '-') bCount++;
                    body.Add(op + line);
                }
                yield return $"@@ -{Range(aLine, aCount)} +{Range(bLine, bCount)} @@";
                foreach (string line in body) yield return line;
            }

            static string Range(int line, int count)
                => count == 1 ? line.ToString(CultureInfo.InvariantCulture) : $"{(count == 0 ? line - 1 : line)},{count}";
        }
    }
}
