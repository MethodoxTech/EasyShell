using EasyShell.Exceptions;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace EasyShell.Parsing
{
    public static class Tokenizer
    {
        public static List<Token> Tokenize(string line, int lineNo)
        {
            List<Token> tokens = [];
            StringBuilder sb = new();
            bool inQuote = false;
            bool wasQuoted = false;
            int quoteStart = -1;

            // A word may be made of quoted and unquoted parts run together - `--format="%h %s"`, `--name='a b'`, `"$Root"/bin` - and is one argument, as in every other shell; any quoted part makes the whole word a quoted one (a string, never a pattern or a variable). `""` alone is still a word: the empty string.
            void FlushWord()
            {
                if (sb.Length == 0 && !wasQuoted)
                    return;
                string text = sb.ToString();
                sb.Clear();

                if (!wasQuoted && text.StartsWith('$') && text.Length > 1 && IsIdent(text[1..]))
                    tokens.Add(new Token(TokKind.VarRef, text, false));
                else
                    tokens.Add(new Token(TokKind.Word, text, wasQuoted));

                wasQuoted = false;
            }

            static bool TryTwoCharOp(char c1, char c2, out string op)
            {
                op = (c1, c2) switch
                {
                    ('=', '=') => "==",
                    ('!', '=') => "!=",
                    ('>', '=') => ">=",
                    ('<', '=') => "<=",
                    ('>', '>') => ">>",   // append redirection
                    // Compound assignment. Without these, `-= $a 1` tokenized as '-' followed by
                    // '=' and ran as the arithmetic command '-' over the operands '=', $a and 1:
                    // a statement that computed a number, discarded it, and left $a untouched.
                    ('+', '=') => "+=",
                    ('-', '=') => "-=",
                    ('*', '=') => "*=",
                    ('/', '=') => "/=",
                    ('%', '=') => "%=",
                    ('^', '=') => "^=",
                    _ => ""
                };
                return op.Length != 0;
            }

            // A '=' or '!' inside a word is part of the word: `--format=%H`, `-p:Configuration=Release`, `KEY=VALUE` and `hi!` are one argument each, as in every other shell. They used to split the word wherever they appeared, so `git log --format=%H` handed git three arguments. Only at the start of a word - or straight after a variable name, so `$X=5` and `$n+=1` still assign - are they operators.
            bool AtOperatorPosition()
                => sb.Length == 0 || (sb[0] == '$' && sb.Length > 1 && IsIdent(sb.ToString(1, sb.Length - 1)));

            bool At(int index, char expected) => index < line.Length && line[index] == expected;

            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];

                if (inQuote)
                {
                    if (c == '"')
                    {
                        // The word goes on: whatever touches the closing quote is more of it.
                        inQuote = false;
                    }
                    else if (c == '\\' && i + 1 < line.Length)
                    {
                        // Minimal escapes - \" and \\ - with the two exceptions Windows paths need. A string that opens with \\ is a UNC path (`"\\server\share"`, `"\\?\C:\long"`), and keeps both backslashes. A \" with no other quote after it on the line is a folder's trailing backslash and the closing quote (`cd "C:\Program Files\"`), not an escaped quote that leaves the string unterminated.
                        char n = line[i + 1];
                        if (n == '\\' && i == quoteStart + 1)
                        {
                            sb.Append("\\\\");
                            i++;
                        }
                        else if (n == '"' && line.IndexOf('"', i + 2) < 0)
                            sb.Append(c);
                        else if (n == '"' || n == '\\')
                        {
                            sb.Append(n);
                            i++;
                        }
                        else
                            sb.Append(c);
                    }
                    else
                        sb.Append(c);
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    FlushWord();
                    continue;
                }

                if (c == '"')
                {
                    inQuote = true;
                    wasQuoted = true;
                    quoteStart = i;
                    continue;
                }

                // Single quotes, as every other shell has them: everything up to the next ' taken literally, with no escapes at all - which is what makes them the easy way to pass a regular expression or a Windows path. Only where a word or an option's value starts (`'a b'`, `--name='a b'`), so an apostrophe inside a word - `don't`, `O'Brien` - stays the letter it always was.
                if (c == '\'' && (sb.Length == 0 || sb[^1] == '='))
                {
                    int close = line.IndexOf('\'', i + 1);
                    if (close < 0)
                        throw new EasyShellException($"{lineNo}: Unterminated string literal.");
                    sb.Append(line, i + 1, close - i - 1);
                    wasQuoted = true;
                    i = close;
                    continue;
                }

                if (c == '(')
                {
                    // `$(git rev-parse HEAD)` is how every other shell spells a sub-command; here it is the same expression as `(git rev-parse HEAD)`.
                    if (!wasQuoted && sb.Length == 1 && sb[0] == '$')
                        sb.Clear();
                    FlushWord();
                    tokens.Add(new Token(TokKind.LParen, "(", false));
                    continue;
                }

                if (c == ')')
                {
                    FlushWord();
                    tokens.Add(new Token(TokKind.RParen, ")", false));
                    continue;
                }

                // '|' is the pipe operator, but '||' is the string-concatenation COMMAND and must
                // stay one word - the same "longest match first" care the two-char operators get.
                // Out of head position the same word is the "or else" of a command chain; see Executor.
                if (c == '|')
                {
                    if (At(i + 1, '|'))
                    {
                        sb.Append("||");
                        i++;
                        continue;
                    }
                    FlushWord();
                    tokens.Add(new Token(TokKind.Symbol, "|", false));
                    continue;
                }

                // `a && b`: run b only when a succeeded. A lone '&' is an ordinary character - there are no background jobs.
                if (c == '&' && At(i + 1, '&'))
                {
                    FlushWord();
                    tokens.Add(new Token(TokKind.Symbol, "&&", false));
                    i++;
                    continue;
                }

                // Redirections that name a stream - `2>err.txt`, `2>>err.txt`, `2>&1`, `&>all.txt`, `1>out.txt`, `>&2` - where the digit or '&' was read as the start of a word and is really the operator's. `>=` is a comparison and is left to the two-character table.
                if (c == '>' && !At(i + 1, '='))
                {
                    string prefix = wasQuoted ? "quoted" : sb.ToString();
                    if (prefix is "1" or "2" or "&" ||(prefix.Length == 0 && At(i + 1, '&') && At(i + 2, '2')))
                    {
                        sb.Clear();
                        wasQuoted = false;
                        if (prefix.Length == 0) prefix = "1";

                        bool doubled = At(i + 1, '>');
                        if (doubled) i++;

                        if (!doubled && At(i + 1, '&') && (At(i + 2, '1') || At(i + 2, '2')))
                        {
                            // A stream sent to the other one rather than to a file.
                            // `2>&2` and `1>&1` (and `&>&1`) send a stream where it already goes, and say nothing.
                            char to = line[i + 2];
                            i += 2;
                            if ((prefix, to) is ("2", '1'))
                                tokens.Add(new Token(TokKind.Symbol, "2>&1", false));
                            else if ((prefix, to) is ("1", '2'))
                                tokens.Add(new Token(TokKind.Symbol, ">&2", false));
                            continue;
                        }

                        string op = (prefix, doubled) switch
                        {
                            ("2", false) => "2>",
                            ("2", true) => "2>>",
                            ("&", false) => "&>",
                            ("&", true) => "&>>",
                            (_, false) => ">",
                            (_, true) => ">>",
                        };
                        tokens.Add(new Token(TokKind.Symbol, op, false));
                        continue;
                    }
                }

                // IMPORTANT: match 2-char operators before 1-char '='
                if (i + 1 < line.Length && (c is '<' or '>' || AtOperatorPosition()) && TryTwoCharOp(c, line[i + 1], out string? op2))
                {
                    FlushWord();
                    tokens.Add(new Token(TokKind.Symbol, op2, false));
                    i++; // consumed 2 chars
                    continue;
                }

                // Redirection splits a word wherever it appears (`print hi>out.txt`), as in POSIX; '=' and '!' only where a word could start.
                if (c == '<' || c == '>' || ((c == '=' || c == '!') && AtOperatorPosition()))
                {
                    FlushWord();
                    tokens.Add(new Token(TokKind.Symbol, c.ToString(), false));
                    continue;
                }

                sb.Append(c);
            }

            if (inQuote)
                throw new EasyShellException($"{lineNo}: Unterminated string literal.");

            FlushWord();
            return tokens;
        }

        internal static bool IsIdent(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            return s.All(IsIdentChar);
        }

        internal static bool IsIdentChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-';
    }
}
