using EasyShell.Exceptions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace EasyShell.Parsing
{
    public sealed class Parser
    {
        #region Construction
        private readonly string? _origin;
        public Parser(string? origin)
            => _origin = origin;
        #endregion

        #region Methods
        public Block Parse(string text)
        {
            List<(int lineNo, string line)> lines = SplitLines(text);
            int idx = 0;
            return ParseBlock(lines, ref idx, untilEndKeywords: true, out _);
        }
        #endregion

        #region Routines
        private Block ParseBlock(List<(int lineNo, string line)> lines, ref int idx, bool untilEndKeywords, out string? stoppedBy)
        {
            stoppedBy = null;
            List<Statement> stmts = [];

            while (idx < lines.Count)
            {
                (int lineNo, string? raw) = lines[idx];
                idx++;

                string trimmed = StripComment(raw).Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                    continue;

                List<Token> tokens = Tokenizer.Tokenize(trimmed, lineNo);
                if (tokens.Count == 0)
                    continue;

                string head = tokens[0].Text;

                if (untilEndKeywords && head.Equals("END", StringComparison.OrdinalIgnoreCase))
                {
                    stoppedBy = "END";
                    break;
                }

                if (untilEndKeywords && head.Equals("ELSE", StringComparison.OrdinalIgnoreCase))
                {
                    stoppedBy = "ELSE";
                    idx--; // Let caller consume
                    break;
                }

                if (untilEndKeywords && head.Equals("ELSEIF", StringComparison.OrdinalIgnoreCase))
                {
                    stoppedBy = "ELSEIF";
                    idx--; // Let caller consume
                    break;
                }

                if (untilEndKeywords && head.Equals("CATCH", StringComparison.OrdinalIgnoreCase))
                {
                    stoppedBy = "CATCH";
                    idx--; // Let caller consume
                    break;
                }

                // Assignment: $NAME = <value...>
                if (tokens[0].Kind == TokKind.VarRef && tokens.Count >= 3 && tokens[1].Text == "=")
                {
                    string varName = tokens[0].Text[1..];
                    Arg valueArg = ParseSingleArg(lineNo, tokens.Skip(2).ToList(), "Assignment");
                    stmts.Add(new AssignStatement(lineNo, varName, valueArg));
                    continue;
                }

                // Compound assignment: $NAME op= <value...>, and the head-first spelling of it
                if (TryParseCompoundAssignment(lineNo, tokens, out Statement? compound))
                {
                    stmts.Add(compound);
                    continue;
                }

                // IF
                if (head.Equals("IF", StringComparison.OrdinalIgnoreCase))
                {
                    if (tokens.Count < 2) throw Err(lineNo, "IF missing condition.");
                    Arg condArg = ParseSingleArg(lineNo, tokens.Skip(1).ToList(), "IF condition");

                    List<(Arg, Block)> branches = [];
                    Block? elseBody = (Block?)null;

                    // Parse IF body
                    Block ifBody = ParseBlock(lines, ref idx, untilEndKeywords: true, out string? stop1);
                    branches.Add((condArg, ifBody));

                    while (stop1 is not null)
                    {
                        if (stop1 == "END")
                            break;

                        // Peek line for ELSE / ELSEIF
                        (int ln2, string? raw2) = lines[idx];
                        List<Token> t2 = Tokenizer.Tokenize(StripComment(raw2).Trim(), ln2);
                        if (t2.Count == 0) { idx++; continue; }

                        if (t2[0].Text.Equals("ELSEIF", StringComparison.OrdinalIgnoreCase))
                        {
                            idx++; // consume ELSEIF line
                            if (t2.Count < 2) throw Err(ln2, "ELSEIF missing condition.");

                            Arg cond2 = ParseSingleArg(ln2, t2.Skip(1).ToList(), "ELSEIF condition");

                            Block body2 = ParseBlock(lines, ref idx, untilEndKeywords: true, out string? stop2);
                            branches.Add((cond2, body2));
                            stop1 = stop2;
                            continue;
                        }

                        if (t2[0].Text.Equals("ELSE", StringComparison.OrdinalIgnoreCase))
                        {
                            // consume ELSE line
                            idx++;
                            Block bodyElse = ParseBlock(lines, ref idx, untilEndKeywords: true, out string? stopE);
                            elseBody = bodyElse;
                            stop1 = stopE;
                            continue;
                        }

                        break;
                    }

                    if (stop1 != "END")
                        throw Err(lineNo, "IF block missing END.");

                    stmts.Add(new IfStatement(lineNo, branches, elseBody));
                    continue;
                }

                // WHILE
                if (head.Equals("WHILE", StringComparison.OrdinalIgnoreCase))
                {
                    if (tokens.Count < 2) throw Err(lineNo, "WHILE missing condition.");
                    Arg condArg = ParseSingleArg(lineNo, tokens.Skip(1).ToList(), "WHILE condition");

                    Block body = ParseBlock(lines, ref idx, untilEndKeywords: true, out string? stop);
                    if (stop != "END")
                        throw Err(lineNo, "WHILE block missing END.");

                    stmts.Add(new WhileStatement(lineNo, condArg, body));
                    continue;
                }

                // FOREACH $Item <value...>
                if (head.Equals("FOREACH", StringComparison.OrdinalIgnoreCase))
                {
                    if (tokens.Count < 3 || tokens[1].Kind != TokKind.VarRef)
                        throw Err(lineNo, "FOREACH syntax: FOREACH $Item <value...>, e.g. FOREACH $File (ls *.txt)");
                    List<Arg> sources = ParseArgTokens(lineNo, tokens.Skip(2).ToList());

                    Block body = ParseBlock(lines, ref idx, untilEndKeywords: true, out string? stop);
                    if (stop != "END")
                        throw Err(lineNo, "FOREACH block missing END.");

                    stmts.Add(new ForEachStatement(lineNo, tokens[1].Text[1..], sources, body));
                    continue;
                }

                // TRY ... CATCH [$Name] ... END
                if (head.Equals("TRY", StringComparison.OrdinalIgnoreCase))
                {
                    if (tokens.Count != 1) throw Err(lineNo, "TRY stands alone on its line; the block runs until CATCH or END.");

                    Block body = ParseBlock(lines, ref idx, untilEndKeywords: true, out string? stop);
                    string errorVar = Executor.ErrorVariable;
                    Block? catchBody = null;

                    if (stop == "CATCH")
                    {
                        (int catchLine, string catchRaw) = lines[idx++];
                        List<Token> catchTokens = Tokenizer.Tokenize(StripComment(catchRaw).Trim(), catchLine);
                        if (catchTokens.Count == 2 && catchTokens[1].Kind == TokKind.VarRef)
                            errorVar = catchTokens[1].Text[1..];
                        else if (catchTokens.Count != 1)
                            throw Err(catchLine, "CATCH syntax: CATCH, or CATCH $Name to choose the variable that receives the message.");

                        catchBody = ParseBlock(lines, ref idx, untilEndKeywords: true, out stop);
                    }

                    if (stop != "END")
                        throw Err(lineNo, "TRY block missing END.");

                    stmts.Add(new TryStatement(lineNo, body, errorVar, catchBody));
                    continue;
                }

                // FUNC
                if (head.Equals("FUNC", StringComparison.OrdinalIgnoreCase))
                {
                    if (tokens.Count != 2) throw Err(lineNo, "FUNC syntax: FUNC <NAME>");
                    string name = tokens[1].Text;

                    Block body = ParseBlock(lines, ref idx, untilEndKeywords: true, out string? stop);
                    if (stop != "END")
                        throw Err(lineNo, "FUNC block missing END.");

                    stmts.Add(new FuncDefinitionStatement(lineNo, name, body));
                    continue;
                }

                // CALL <func>
                if (head.Equals("CALL", StringComparison.OrdinalIgnoreCase) && tokens.Count == 2 && tokens[1].Kind == TokKind.Word)
                {
                    stmts.Add(new CallFuncStatement(lineNo, tokens[1].Text));
                    continue;
                }

                // Otherwise, parse as command line
                List<Arg> args = ParseArgTokens(lineNo, tokens);
                stmts.Add(new CommandStatement(lineNo, args));
            }

            return new Block(stmts);
        }
        #endregion

        #region Compound assignment
        /// <summary>Each compound assignment and the operator command it abbreviates.</summary>
        private static readonly Dictionary<string, string> CompoundAssignments = new(StringComparer.Ordinal)
        {
            ["+="] = "+",
            ["-="] = "-",
            ["*="] = "*",
            ["/="] = "/",
            ["%="] = "%",
            ["^="] = "^",
        };

        /// <summary>
        /// <c>$Count -= 1</c> and <c>-= $Count 1</c>, both shorthand for <c>$Count = (- $Count 1)</c>.
        ///
        /// <para>Two spellings because the language has two shapes and each is the obvious guess
        /// from one of them: assignment is infix (<c>$Name = Value</c>) while every operator is
        /// head-first (<c>(- $a 1)</c>). Accepting only one would leave the other a silent
        /// mistake, which is precisely the failure these were added to remove.</para>
        ///
        /// <para>Desugared into the assignment it abbreviates rather than given a statement kind
        /// of its own, so the semantics come out right for free: the variable must already exist,
        /// <c>+</c> still concatenates when an operand is not a number, and a bad operand reports
        /// the same diagnostic the long form would.</para>
        /// </summary>
        private bool TryParseCompoundAssignment(int line, List<Token> tokens, out Statement statement)
        {
            statement = null!;

            string compound;
            string name;
            List<Token> valueTokens;

            if (tokens.Count >= 2 && tokens[0].Kind == TokKind.VarRef && CompoundAssignments.ContainsKey(tokens[1].Text))
            {
                compound = tokens[1].Text;
                name = tokens[0].Text[1..];
                valueTokens = [.. tokens.Skip(2)];
            }
            else if (CompoundAssignments.ContainsKey(tokens[0].Text))
            {
                compound = tokens[0].Text;
                if (tokens.Count < 2 || tokens[1].Kind != TokKind.VarRef)
                    throw Err(line, $"{compound} assigns to a variable: write `$Name {compound} <value>` or `{compound} $Name <value>`.");
                name = tokens[1].Text[1..];
                valueTokens = [.. tokens.Skip(2)];
            }
            else
                return false;

            Arg value = ParseSingleArg(line, valueTokens, $"'{compound}'");
            statement = new AssignStatement(line, name,
                new ExprArg(line, [
                    new AtomArg(line, CompoundAssignments[compound], false),
                    new VarRefArg(line, name),
                    value]));
            return true;
        }
        #endregion

        #region Helpers
        private static List<(int lineNo, string line)> SplitLines(string s)
        {
            List<(int, string)> list = [];
            using StringReader sr = new(s);
            string? line;
            int ln = 0;
            while ((line = sr.ReadLine()) is not null)
            {
                ln++;
                foreach (string statement in SplitStatements(StripComment(line)))
                    list.Add((ln, statement));
            }
            return list;
        }

        /// <summary>
        /// One line, cut at each ';' that is outside quotes and parentheses, so `cd build; ls` and `IF $Ok; print yes; END` are as good as writing the statements on lines of their own - which is how a whole script fits on the one line `easy -c` takes. Each piece keeps the line number it came from.
        /// </summary>
        internal static List<string> SplitStatements(string line)
        {
            if (!line.Contains(';'))
                return [line];

            List<string> statements = [];
            int start = 0;
            int depth = 0;
            for (int i = 0; i < line.Length; i++)
            {
                int quoteEnd = SkipQuoted(line, i);
                if (quoteEnd != i) { i = quoteEnd; continue; }

                char c = line[i];
                if (c == '(') depth++;
                else if (c == ')') depth = Math.Max(0, depth - 1);
                else if (c == ';' && depth == 0)
                {
                    statements.Add(line[start..i]);
                    start = i + 1;
                }
            }
            statements.Add(line[start..]);
            return statements;
        }

        /// <summary>
        /// Where a quoted string starting at <paramref name="i"/> ends - the index of its closing quote - or <paramref name="i"/> itself when no string starts there. Double quotes take the tokenizer's two escapes; a single quote opens a string only at the start of a word, exactly as the tokenizer reads it, so the apostrophe in `don't` opens nothing.
        /// </summary>
        private static int SkipQuoted(string line, int i)
        {
            char c = line[i];
            if (c == '"')
            {
                for (int j = i + 1; j < line.Length; j++)
                {
                    if (line[j] == '\\' && j + 1 < line.Length && (line[j + 1] == '\\' || (line[j + 1] == '"' && line.IndexOf('"', j + 2) >= 0))) { j++; continue; }
                    if (line[j] == '"') return j;
                }
                return line.Length - 1;   // unterminated: the tokenizer reports it
            }
            if (c == '\'' && (i == 0 || char.IsWhiteSpace(line[i - 1]) || line[i - 1] is '(' or ')' or '|' or '&' or '<' or '>' or '=' or ';'))
            {
                int close = line.IndexOf('\'', i + 1);
                return close < 0 ? line.Length - 1 : close;
            }
            return i;
        }

        /// <summary>
        /// Drops a trailing '#' comment. A '#' inside a quoted string is kept, so
        /// `print "Issue #42"` survives - naive truncation turned that into an unterminated string.
        /// </summary>
        public static string StripComment(string line)
        {
            for (int i = 0; i < line.Length; i++)
            {
                int quoteEnd = SkipQuoted(line, i);
                if (quoteEnd != i) { i = quoteEnd; continue; }

                if (line[i] == '#')
                    return line[..i];
            }

            return line;
        }

        /// <summary>
        /// Reads exactly one value where the grammar allows exactly one - the value of an
        /// assignment, or a condition.
        ///
        /// <para>Forgetting the parentheses (`IF == $X 1` rather than `IF (== $X 1)`) is the easiest
        /// mistake to make in this language, and it used to surface as LINQ's "Sequence contains
        /// more than one element" from SingleOrDefault: an unhandled crash, with no line number and
        /// nothing pointing at the parentheses. It is a script error like any other.</para>
        /// </summary>
        private Arg ParseSingleArg(int line, List<Token> tokens, string what)
        {
            List<Arg> args = ParseArgTokens(line, tokens);

            if (args.Count == 1)
                return args[0];
            if (args.Count == 0)
                throw Err(line, $"{what} is missing its value.");

            // "Wrap the expression in parentheses" is the right advice for `IF == $X 1` and
            // nonsense for someone who already did. The suggestion was built by re-joining every
            // token and putting brackets round the lot, so `WHILE (< $a 3):` was answered with
            // `e.g. (( < $a 3 ) :)` - not valid, not actionable, and pointing away from the actual
            // mistake. When the value is already a single expression, the words after it are what
            // is wrong, so those get named instead.
            if (args[0] is ExprArg)
            {
                string extra = string.Join(" ", args.Skip(1).Select(Describe));
                throw Err(line, $"{what} takes a single value; remove what follows the expression: `{extra}`.{ColonHint(extra)}");
            }

            throw Err(line, $"{what} takes a single value; wrap the expression in parentheses, e.g. ({string.Join(" ", tokens.Select(t => t.Text))}).");
        }

        /// <summary>
        /// A stray ':' at the end of a header line is Python muscle memory, and worth naming - the
        /// generic "remove what follows" leaves someone wondering what the colon was supposed to be.
        /// </summary>
        private static string ColonHint(string extra)
            => extra == ":" ? " EasyShell blocks are not colon-terminated; the block runs until END." : "";

        /// <summary>An argument roughly as it was written, for a message that has to point at one.</summary>
        private static string Describe(Arg arg) => arg switch
        {
            AtomArg a => a.WasQuoted ? $"\"{a.Text}\"" : a.Text,
            VarRefArg v => "$" + v.Name,
            ExprArg => "(...)",
            _ => "?"
        };

        private EasyShellException Err(int line, string msg)
        {
            string prefix = _origin is null ? "" : $"{_origin}:";
            return new EasyShellException($"{prefix}{line}: {msg}");
        }

        /// <summary>
        /// An unquoted word with variables inside it: `$HOME/projects`, `$Root\bin\$Config`, `${Name}-v2.zip`, `$env:APPDATA\Code`. Such a word used to be taken literally, so `cd $HOME/projects` went looking for a folder called `$HOME/projects`; a whole word that is one variable was always a reference, and this extends the same reading to a variable inside one. A name runs over letters, digits, '_' and '-', as a whole-word reference does; braces end it anywhere; `$env:NAME` is the environment variable NAME, for whoever arrives with PowerShell's spelling. A '$' that starts no name - `C$`, `$$`, `\\server\c$\share` - stays a dollar sign. Quoted text is never interpolated.
        /// </summary>
        private static bool TryParseInterpolation(int line, string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out InterpolatedArg? result)
        {
            result = null;
            if (!text.Contains('$'))
                return false;

            List<Arg> parts = [];
            System.Text.StringBuilder literal = new();
            System.Text.StringBuilder literalOnly = new();
            bool found = false;

            void FlushLiteral()
            {
                if (literal.Length == 0) return;
                parts.Add(new AtomArg(line, literal.ToString(), true));
                literal.Clear();
            }

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '$' && i + 1 < text.Length)
                {
                    string? name = null;
                    int end = i;
                    // `$?`, the last exit code, as in every POSIX shell.
                    if (text[i + 1] == '?')
                    {
                        name = Executor.LastExitCodeVariable;
                        end = i + 1;
                    }
                    else
                    if (text[i + 1] == '{')
                    {
                        int close = text.IndexOf('}', i + 2);
                        if (close > i + 2)
                        {
                            name = text[(i + 2)..close];
                            end = close;
                        }
                    }
                    else
                    {
                        int j = i + 1;
                        while (j < text.Length && Tokenizer.IsIdentChar(text[j])) j++;
                        if (j > i + 1)
                        {
                            name = text[(i + 1)..j];
                            end = j - 1;
                            // $env:NAME
                            if (name.Equals("env", StringComparison.OrdinalIgnoreCase) && j < text.Length && text[j] == ':')
                            {
                                int k = j + 1;
                                while (k < text.Length && (char.IsLetterOrDigit(text[k]) || text[k] == '_')) k++;
                                if (k > j + 1)
                                {
                                    name = "env:" + text[(j + 1)..k];
                                    end = k - 1;
                                }
                            }
                        }
                    }

                    if (name is not null)
                    {
                        FlushLiteral();
                        parts.Add(new VarRefArg(line, name));
                        found = true;
                        i = end;
                        continue;
                    }
                }

                literal.Append(c);
                literalOnly.Append(c);
            }

            if (!found)
                return false;
            FlushLiteral();
            result = new InterpolatedArg(line, parts, literalOnly.ToString());
            return true;
        }

        private static List<Arg> ParseArgTokens(int line, List<Token> tokens)
        {
            // Convert tokens into Args, but also fold parenthesized sub-commands into ExprArg.
            List<Arg> args = [];
            for (int i = 0; i < tokens.Count; i++)
            {
                Token t = tokens[i];

                if (t.Kind == TokKind.LParen)
                {
                    // read until matching RParen
                    int depth = 1;
                    List<Token> inner = [];
                    i++;
                    for (; i < tokens.Count; i++)
                    {
                        if (tokens[i].Kind == TokKind.LParen) depth++;
                        else if (tokens[i].Kind == TokKind.RParen)
                        {
                            depth--;
                            if (depth == 0) break;
                        }
                        inner.Add(tokens[i]);
                    }
                    if (depth != 0)
                        throw new EasyShellException($"{line}: Unmatched '(' in expression.");

                    List<Arg> innerArgs = ParseArgTokens(line, inner);
                    args.Add(new ExprArg(line, innerArgs));
                    continue;
                }

                if (t.Kind == TokKind.VarRef)
                {
                    args.Add(new VarRefArg(line, t.Text[1..]));
                    continue;
                }

                if (t.Kind == TokKind.Word && !t.WasQuoted && TryParseInterpolation(line, t.Text, out InterpolatedArg? interpolated))
                {
                    args.Add(interpolated);
                    continue;
                }

                if (t.Kind == TokKind.Word || t.Kind == TokKind.Symbol)
                {
                    args.Add(new AtomArg(line, t.Text, t.WasQuoted));
                    continue;
                }

                // ignore standalone parens handled above
            }
            return args;
        }
        #endregion
    }
}
