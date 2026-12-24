using EasyShell.Binding;
using EasyShell.Exceptions;
using EasyShell.Parsing;
using EasyShell.Types;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace EasyShell
{
    public static class Executor
    {
        #region Configurations
        /// <summary>
        /// Script-settable variable. When TRUE, a non-zero exit code from an external program is
        /// recorded in $LAST_EXIT_CODE but does not abort the script.
        /// </summary>
        public const string ContinueOnErrorVariable = "EasyContinueOnError";
        /// <summary>
        /// Script-settable variable. Wall-clock limit in seconds for a single external program;
        /// 0 or unset means no limit. On expiry the whole process tree is killed.
        /// </summary>
        public const string ProcessTimeoutVariable = "EasyProcessTimeoutSeconds";
        /// <summary>Set after every external program invocation.</summary>
        public const string LastExitCodeVariable = "LAST_EXIT_CODE";
        /// <summary>
        /// Script-settable variable. When TRUE, an external program used as a STATEMENT runs in the
        /// foreground on the host's own terminal instead of being captured through pipes - which is
        /// the difference between `python`, `pwsh` and `vim` working and them exiting immediately or
        /// hanging. Expression context is unaffected: `$sha = (git rev-parse HEAD)` must still
        /// capture, whatever this is set to.
        ///
        /// Default FALSE, because the captured path is the right one for a build script: closing
        /// the child's stdin is what stops a tool that decides to prompt from blocking CI forever.
        /// An interactive host turns it on - <see cref="Interactive.EasyShellRepl"/> does.
        /// </summary>
        public const string InteractiveVariable = "EasyInteractive";
        /// <summary>Where `TRY ... CATCH` puts the failure's message when CATCH names no variable of its own.</summary>
        public const string ErrorVariable = "EasyError";
        #endregion

        #region Command Mapping
        private static readonly HashSet<string> OperatorCmds =
            new(StringComparer.OrdinalIgnoreCase) { "+", "-", "*", "/", "%", "^" };
        private static readonly HashSet<string> ComparisonCmds =
            new(StringComparer.OrdinalIgnoreCase) { "==", "!=", ">", "<", ">=", "<=" };
        private static readonly HashSet<string> ConcatCmds =
            new(StringComparer.OrdinalIgnoreCase) { "||", "CONCAT", "APPEND" };
        private static readonly HashSet<string> DeclarationCmds =
            new(StringComparer.OrdinalIgnoreCase) { "INTVAR", "BOOLVAR", "STRINGVAR", "DOUBLEVAR", "HANDLEVAR" };
        /// <summary>Recognized inline by <see cref="ExecuteCommand"/>, so listed here only for the completion view.</summary>
        private static readonly HashSet<string> KeywordCmds =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "NOT", "AND", "OR", "XOR", "??", "?:",
                "RUN", "CALL", "ASSERT", "RETURN", "EXIT", "LOADASSEMBLY",
                "IF", "ELSEIF", "ELSE", "WHILE", "FOREACH", "TRY", "CATCH", "FUNC", "END",
            };

        /// <summary>
        /// The member name LOADASSEMBLY presents to <see cref="Hosting.ShellHost.CanInvokeQualified"/>.
        /// Loading an assembly is not itself a member call, but it grants exactly the authority
        /// that policy exists to govern, so it is checked against the same predicate rather than
        /// quietly bypassing it.
        /// </summary>
        private const string AssemblyLoadPolicyName = "System.Reflection.Assembly.Load";

        /// <summary>
        /// Every name the language itself answers to, for a host that needs to offer them - Tab
        /// completion is the reason this exists. Assembled from the very tables the dispatcher
        /// consults, so a command added to one of them appears here without a second edit, and the
        /// block keywords are included because they are things you type at a prompt too.
        ///
        /// <para>Built on demand rather than in a field initializer: the tables it reads live in
        /// several regions of this class, and static initializers run in declaration order.</para>
        /// </summary>
        public static IReadOnlyList<string> BuiltinCommandNames => _builtinCommandNames ??= BuildBuiltinCommandNames();
        private static IReadOnlyList<string>? _builtinCommandNames;
        private static IReadOnlyList<string> BuildBuiltinCommandNames()
        {
            SortedSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            names.UnionWith(OperatorCmds);
            names.UnionWith(ComparisonCmds);
            names.UnionWith(ConcatCmds);
            names.UnionWith(DeclarationCmds);
            names.UnionWith(KeywordCmds);
            names.UnionWith(HostBuiltins);
            names.UnionWith(Aliases.Keys);
            return [.. names];
        }
        /// <summary>
        /// Library-backed aliases: short names for a member of the host's .NET library. Only names whose targets are pure computation or deliberately host-only (zip) remain here; everything that touches the filesystem, the console, the environment, the working directory or the clock - `joinpath` and `getdate` included, since a path's separator and the time of day belong to the machine - is a host-routed built-in, see <see cref="ExecuteHostBuiltin"/>, so that a virtualized <see cref="Hosting.ShellHost"/> carries the whole command set with it.
        /// </summary>
        /// <remarks>An alias whose target the host's library does not bind does not exist either: the name goes on to the program path, so `zip` on a host that binds no archive code is that machine's own `zip`, or "command not found", rather than a complaint about a type the script never named.</remarks>
        private static readonly Dictionary<string, string> Aliases =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // String
                ["format"] = "System.String.Format",
                // Zip (host-only by design: operates on real archives, and only the HostMachine library binds it)
                ["zip"] = "EasyShell.Commands.ZipUtil.CompressArchive",
                // Math
                ["sqrt"] = "System.Math.Sqrt",
            };
        #endregion

        #region Methods
        public static void ExecuteBlock(Runtime rt, Block block)
        {
            foreach (Statement s in block.Statements)
                ExecuteStatement(rt, s);
        }
        public static void ExecuteStatement(Runtime rt, Statement stmt)
        {
            switch (stmt)
            {
                case FuncDefinitionStatement f:
                    rt.Functions[f.Name] = f.Body;
                    return;

                case CallFuncStatement c:
                    InvokeFunction(rt, c.Name, c.Line);
                    return;

                case AssignStatement a:
                    {
                        Value v = EvaluateArg(rt, a.ValueArg);
                        rt.AssignOrDeclare(a.VarName, v);
                        return;
                    }

                case IfStatement iff:
                    {
                        foreach ((Arg? cond, Block? body) in iff.Branches)
                        {
                            if (EvaluateCondition(rt, cond))
                            {
                                ExecuteBlock(rt, body);
                                return;
                            }
                        }
                        if (iff.ElseBody is not null)
                            ExecuteBlock(rt, iff.ElseBody);
                        return;
                    }

                case WhileStatement w:
                    {
                        while (EvaluateCondition(rt, w.Condition))
                            ExecuteBlock(rt, w.Body);
                        return;
                    }

                case ForEachStatement f:
                    {
                        // The items are gathered before the body runs, so a body that changes what the source would say - deleting the files it is looping over - does not change the loop.
                        foreach (Value item in ForEachItems(rt, f.Sources))
                        {
                            rt.Rebind(f.VarName, item);
                            ExecuteBlock(rt, f.Body);
                        }
                        return;
                    }

                case TryStatement t:
                    {
                        try
                        {
                            ExecuteBlock(rt, t.Body);
                        }
                        catch (EasyShellException e)
                        {
                            // EXIT and RETURN are not failures and pass straight through; everything a script can get wrong - a program's exit code, a missing file, a failed ASSERT - lands here.
                            rt.Rebind(t.ErrorVarName, new Value(ValueKind.String, e.Message));
                            if (t.CatchBody is not null)
                                ExecuteBlock(rt, t.CatchBody);
                        }
                        return;
                    }

                case CommandStatement cmd:
                    // Statement context: an external program streams its output live, so there is
                    // nothing left to echo afterwards (doing both printed everything twice).
                    Value output = ExecuteCommand(rt, cmd.Args, cmd.Line, statementContext: true);
                    if (output.Kind == ValueKind.String && output.Data is string text && !string.IsNullOrEmpty(text))
                        rt.Host.Console.WriteLine(text);
                    return;

                default:
                    throw new EasyShellException($"Unsupported statement at line {stmt.Line}.");
            }
        }

        private static bool EvaluateCondition(Runtime rt, Arg cond)
        {
            Value v = EvaluateArg(rt, cond);
            return v.AsBool();
        }

        public static Value EvaluateArg(Runtime rt, Arg arg)
        {
            return arg switch
            {
                VarRefArg vr => ResolveVariable(rt, vr.Name, vr.Line),
                AtomArg a => Value.FromLiteralToken(a.Text, a.WasQuoted),
                ExprArg e => ExecuteCommand(rt, e.InnerCommandArgs, e.Line),
                InterpolatedArg i => new Value(ValueKind.String, string.Concat(i.Parts.Select(p => EvaluateArg(rt, p).AsString()))),
                _ => Value.Null
            };
        }

        /// <summary>
        /// `$Name`: the script's variable when there is one, and otherwise the environment variable of that name - so `$PATH`, `$USERPROFILE` and `$HOME` read the way they do in every other shell rather than failing as undefined. `$env:Name` asks the environment only. On Windows, where HOME is usually not set, `$HOME` is the user's profile folder.
        /// </summary>
        public static Value ResolveVariable(Runtime rt, string name, int line = 0)
        {
            bool environmentOnly = name.StartsWith("env:", StringComparison.OrdinalIgnoreCase);
            if (environmentOnly)
                name = name[4..];
            else if (rt.TryGetVar(name, out Variable? variable))
                return variable.Value;

            // Before any program has run, the last exit code is the 0 of nothing having failed.
            if (!environmentOnly && name.Equals(LastExitCodeVariable, StringComparison.OrdinalIgnoreCase))
                return new Value(ValueKind.Int, 0);

            // A newline and a tab, since a double-quoted string takes no \n or \t: those would turn `"C:\new\tools"` into a line break and a tab, and a Windows path is far more often what was meant. `echo -e` reads them too.
            if (!environmentOnly && name.Equals("EasyNewline", StringComparison.OrdinalIgnoreCase))
                return new Value(ValueKind.String, "\n");
            if (!environmentOnly && name.Equals("EasyTab", StringComparison.OrdinalIgnoreCase))
                return new Value(ValueKind.String, "\t");

            // `$1`, `$2`...: the script's arguments by position, as a script from another shell expects - `$1` is `(arg 0)`, and one that was not passed is empty.
            if (!environmentOnly && name.Length > 0 && name.All(char.IsAsciiDigit) && int.TryParse(name, out int position) && position >= 1)
                return new Value(ValueKind.String, position <= rt.ScriptArguments.Length ? rt.ScriptArguments[position - 1] : string.Empty);

            string? value = rt.Host.Environment.GetVariable(name);
            if (value is null && name.Equals("HOME", StringComparison.OrdinalIgnoreCase))
                value = rt.Host.Environment.GetVariable("USERPROFILE");
            if (value is not null)
                return new Value(ValueKind.String, value);

            // Unset is empty in the environment's own spelling, as in PowerShell; a bare name that is neither is the typo it usually is.
            if (environmentOnly)
                return new Value(ValueKind.String, string.Empty);
            throw new EasyShellException(line > 0 ? $"{line}: Undefined variable: {name}" : $"Undefined variable: {name}");
        }

        /// <summary>FOREACH's items: every non-empty line of every value, with an unquoted wildcard expanded to the files it matches and a collection handle taken element by element.</summary>
        private static List<Value> ForEachItems(Runtime rt, List<Arg> sources)
        {
            List<Value> items = [];
            foreach (Arg source in sources)
            {
                if (source is AtomArg { WasQuoted: false } word && Globbing.Expand(rt.Host.FileSystem, word.Text) is { Count: > 0 } matches)
                {
                    items.AddRange(matches.Select(m => new Value(ValueKind.String, m)));
                    continue;
                }

                Value value = EvaluateArg(rt, source);
                if (value.Kind == ValueKind.Handle && value.Data is System.Collections.IEnumerable sequence and not string)
                {
                    foreach (object? element in sequence)
                        items.Add(ShellCallBinder.WrapResult(element));
                    continue;
                }
                if (value.Kind is ValueKind.Null)
                    continue;
                if (value.Kind is not ValueKind.String)
                {
                    items.Add(value);
                    continue;
                }
                foreach (string line in value.AsString().Split('\n'))
                {
                    string item = line.TrimEnd('\r');
                    if (item.Length > 0) items.Add(new Value(ValueKind.String, item));
                }
            }
            return items;
        }

        private static List<Value> EvalArgs(Runtime rt, IEnumerable<Arg> args)
            => args.Select(a => EvaluateArg(rt, a)).ToList();

        public static Value ExecuteCommand(Runtime rt, List<Arg> args, int line, bool statementContext = false)
        {
            if (args.Count == 0)
                return Value.Null;

            // `a && b` and `a || b`, before anything else: each side is a whole command line of its own, pipes included. Out of head position only, so `(|| $a $b)` is still concatenation.
            if (TrySplitChain(args, out List<(string? Operator, List<Arg> Command)>? chain))
                return ExecuteChain(rt, chain, line, statementContext);

            // Pipes and redirection are recognized here, in the one funnel both statements and
            // parenthesized expressions pass through, so `ls | wc -l` reads the same as a
            // statement and as `$n = (ls | wc -l)`. See Pipelines for the head-position rule
            // that keeps `(> $a $b)` a comparison.
            if (Pipelines.Uses(args))
                return Pipelines.Execute(rt, args, line, statementContext);

            // Command name must be an AtomArg or VarRefArg resolving to string.
            Value cmdNameVal = EvaluateArg(rt, args[0]);
            string cmdName = cmdNameVal.AsString();

            if (string.IsNullOrWhiteSpace(cmdName))
                return Value.Null;

            // Built-in: RUN <program> [args...]
            // The escape hatch past our own table: `print`, `rm`, `cp`, `mv` and `zip` are aliases
            // here and real programs on PATH, so without RUN an alias shadows its program forever.
            if (cmdName.Equals("RUN", StringComparison.OrdinalIgnoreCase) && args.Count >= 2)
            {
                string program = EvaluateArg(rt, args[1]).AsString();
                return ExecuteExternal(rt, program, ProgramArguments(rt, args.Skip(2)), line, statementContext);
            }

            // Host-routed built-ins: filesystem, console, environment, working directory.
            if (IsHostBuiltin(cmdName))
                return ExecuteHostBuiltin(rt, cmdName, args.Skip(1).ToList(), line);

            // Command alias, when the host's library has its target
            if (Aliases.TryGetValue(cmdName, out string? target) && ShellCallBinder.CanResolveQualified(rt.Host.Library, target))
            {
                // Replace command name with fully-qualified target and invoke as usual
                // Equivalent to: target <args...>
                return InvokeQualified(rt, target, EvalArgs(rt, args.Skip(1)), line);
            }

            // The host's utilities - ls, cat, grep and the rest - ahead of PATH; see ShellUtilities for why.
            if (rt.Host.Utilities.TryGet(cmdName, out Utilities.ShellUtility? utility))
                return RunUtility(rt, cmdName, utility, ProgramArguments(rt, args.Skip(1)), input: null, line, statementContext);

            // Built-in: variable declarations
            if (IsDeclarateTypedVariableCommand(cmdName))
            {
                if (args.Count < 3)
                    throw new EasyShellException($"{line}: {cmdName} syntax: {cmdName} <NAME> <VALUE>");

                string name = EvaluateArg(rt, args[1]).AsString();
                Value value = EvaluateArg(rt, args[2]);
                rt.Declare(cmdName[..^3] /*Remove "VAR"*/, name, value);
                return Value.Null;
            }

            // Built-in: CALL method on handle...
            if (cmdName.Equals("CALL", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count == 2)
                {
                    // CALL <funcName> handled earlier in parser; still allow here.
                    string fn = EvaluateArg(rt, args[1]).AsString();
                    InvokeFunction(rt, fn, line);
                    return Value.Null;
                }

                if (args.Count >= 3)
                {
                    // A handle is the usual target, but any non-null value can take an instance
                    // call - CALL $someString ToUpper is perfectly reasonable.
                    Value receiver = EvaluateArg(rt, args[1]);
                    object handle = receiver.AsHandle() ?? receiver.Data
                                 ?? throw new EasyShellException($"{line}: CALL target is null.");

                    string method = EvaluateArg(rt, args[2]).AsString();
                    List<Value> callArgs = EvalArgs(rt, args.Skip(3));

                    return InvokeOnHandle(rt, handle, method, callArgs, line);
                }

                throw new EasyShellException($"{line}: CALL syntax: CALL <funcName> OR CALL <handle> <method> [args]");
            }

            // Built-in comparisons: == != > < >= <=
            if (IsComparison(cmdName))
            {
                if (args.Count != 3)
                    throw new EasyShellException($"{line}: {cmdName} expects exactly 2 arguments.");

                Value a = EvaluateArg(rt, args[1]);
                Value b = EvaluateArg(rt, args[2]);
                bool ok = Compare(cmdName, a, b);
                return new Value(ValueKind.Bool, ok);
            }

            // Built-in string concatenation: || <a> <b> [...]  (also CONCAT / APPEND)
            if (IsConcat(cmdName))
            {
                if (args.Count < 2)
                    throw new EasyShellException($"{line}: {cmdName} expects at least 1 argument.");

                return Concat(EvalArgs(rt, args.Skip(1)));
            }

            // Built-in arithmetic shorthands: + - * / % ^
            if (OperatorCmds.Contains(cmdName))
            {
                if (args.Count < 3 && cmdName != "-")
                    throw new EasyShellException($"{line}: {cmdName} expects at least 2 arguments.");

                List<Value> vs = EvalArgs(rt, args.Skip(1));

                // '+' doubles as string concatenation the moment an operand is not a number, so
                // (+ "Build-" $Tag) reads the way people expect. Adding non-numbers used to
                // silently produce 0. Use || when concatenation is what you always mean.
                if (cmdName == "+" && !vs.All(IsNumeric))
                    return Concat(vs);

                // Every remaining operator is arithmetic and nothing else, so an operand that is
                // not a number is a mistake and gets said out loud. Coercing it to 0 instead is
                // how `-= $a 1` used to look like it worked before `-=` was a token: the stray
                // '=' became 0 and the subtraction went ahead. A shell that quietly invents an
                // operand computes the wrong answer without ever admitting to it.
                foreach (Value operand in vs)
                    if (!IsNumeric(operand))
                        throw new EasyShellException(
                            $"{line}: {cmdName} expects numbers; {Describe(operand)} is not one.");

                // unary minus: (- 5)
                if (cmdName == "-" && vs.Count == 1)
                    return new Value(ValueKind.Double, -vs[0].AsDouble());

                double acc = vs[0].AsDouble();
                for (int i = 1; i < vs.Count; i++)
                {
                    double b = vs[i].AsDouble();
                    acc = cmdName switch
                    {
                        "+" => acc + b,
                        "-" => acc - b,
                        "*" => acc * b,
                        "/" => acc / b,
                        "%" => acc % b,
                        "^" => Math.Pow(acc, b),
                        _ => acc
                    };
                }

                // Return INT if all inputs were ints and operator is integer-safe
                bool allInt = vs.All(v => v.Kind == ValueKind.Int);
                bool intSafe = cmdName is "+" or "-" or "*" or "%";
                if (allInt && intSafe)
                    return new Value(ValueKind.Int, (int)acc);

                return new Value(ValueKind.Double, acc);
            }

            // Built-in: NOT <value>
            if (cmdName.Equals("NOT", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count != 2)
                    throw new EasyShellException($"{line}: NOT expects exactly 1 argument.");

                Value v = EvaluateArg(rt, args[1]);
                return new Value(ValueKind.Bool, !v.AsBool());
            }
            // Built-in: AND <cond1> <cond2>
            if (cmdName.Equals("AND", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count != 3)
                    throw new EasyShellException($"{line}: AND expects exactly 2 arguments.");

                // Short-circuit
                if (!EvaluateArg(rt, args[1]).AsBool())
                    return new Value(ValueKind.Bool, false);

                bool rhs = EvaluateArg(rt, args[2]).AsBool();
                return new Value(ValueKind.Bool, rhs);
            }
            // Built-in: OR <cond1> <cond2>
            if (cmdName.Equals("OR", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count != 3)
                    throw new EasyShellException($"{line}: OR expects exactly 2 arguments.");

                // Short-circuit
                if (EvaluateArg(rt, args[1]).AsBool())
                    return new Value(ValueKind.Bool, true);

                bool rhs = EvaluateArg(rt, args[2]).AsBool();
                return new Value(ValueKind.Bool, rhs);
            }
            // Built-in: XOR <cond1> <cond2>
            if (cmdName.Equals("XOR", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count != 3)
                    throw new EasyShellException($"{line}: XOR expects exactly 2 arguments.");

                bool a = EvaluateArg(rt, args[1]).AsBool();
                bool b = EvaluateArg(rt, args[2]).AsBool();
                return new Value(ValueKind.Bool, a ^ b);
            }
            // Built-in: ?? <lhs> <rhs>
            if (cmdName == "??")
            {
                if (args.Count != 3)
                    throw new EasyShellException($"{line}: ?? expects exactly 2 arguments.");

                Value lhs = EvaluateArg(rt, args[1]);
                if (IsPresent(lhs))
                    return lhs;

                // Short-circuit: rhs only evaluated if needed
                return EvaluateArg(rt, args[2]);
            }
            // Built-in: ?: <condition> <trueValue> <falseValue>
            if (cmdName == "?:")
            {
                if (args.Count != 4)
                    throw new EasyShellException($"{line}: ?: expects exactly 3 arguments.");

                bool cond = EvaluateArg(rt, args[1]).AsBool();

                // Short-circuit: only evaluate selected branch
                return cond
                    ? EvaluateArg(rt, args[2])
                    : EvaluateArg(rt, args[3]);
            }

            // Built-in: ASSERT <condition> [message...]
            if (cmdName.Equals("ASSERT", StringComparison.OrdinalIgnoreCase))
            {
                // Remark: This is better implemented as built-in command than as C# call because this way we have more control over execution flow if we need
                if (args.Count < 2)
                    throw new EasyShellException($"{line}: ASSERT expects at least 1 argument.");

                bool ok = EvaluateArg(rt, args[1]).AsBool();
                if (ok)
                    return Value.Null;

                string msg = args.Count >= 3
                    ? string.Join(" ", args.Skip(2).Select(a => EvaluateArg(rt, a).AsString()))
                    : "Assertion failed.";

                throw new EasyShellException($"{line}: ASSERT failed: {msg}");
            }

            // Built-in: LOADASSEMBLY <name-or-path>
            if (cmdName.Equals("LOADASSEMBLY", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Count < 2)
                    throw new EasyShellException($"{line}: LOADASSEMBLY expects an assembly name or a path to a .dll.");

                string assemblyRef = EvaluateArg(rt, args[1]).AsString();

                // Bringing code in is the same authority as calling it, so it answers to the same
                // switch a sandboxing host already sets for reflection.
                if (rt.Host.CanInvokeQualified is { } permits && !permits(AssemblyLoadPolicyName))
                    throw new EasyShellException($"{line}: Loading assemblies is not permitted here.");

                try
                {
                    // The assembly's name is the value of `(LOADASSEMBLY ...)`; as a statement it is printed by nobody, since a script's output should be what the script means to say.
                    string loaded = rt.Host.Library.LoadAssembly(assemblyRef);
                    return statementContext ? Value.Null : new Value(ValueKind.String, loaded);
                }
                catch (EasyShellException e)
                {
                    throw new EasyShellException($"{line}: {e.Message}");
                }
            }

            // Built-in: return (function-only)
            if (cmdName.Equals("RETURN", StringComparison.OrdinalIgnoreCase))
            {
                throw new ScriptReturnException();
            }
            // Built-in: exit [code]
            if (cmdName.Equals("EXIT", StringComparison.OrdinalIgnoreCase))
            {
                int code = 0;

                if (args.Count >= 2)
                    code = EvaluateArg(rt, args[1]).AsInt();

                throw new ScriptExitException(code);
            }

            // C# fully qualified member invocation or access - static, or instance with the first
            // argument as the target: System.DateTime.AddDays $when 15
            //
            // A dotted name is ambiguous - `vim.tiny`, `python3.12` and `node.exe` are programs -
            // so it is a .NET call only when nothing runnable answers to it AND the name's type
            // half actually resolves. Without the resolution check, a typo'd or not-yet-
            // executable program (greet.wasm before chmod +x) fell into reflection and died as
            // a POLICY refusal - "'greet.wasm' is not permitted" - when the honest errors,
            // "command not found" or "permission denied", live on the process path.
            if (!rt.Host.FileSystem.FileExists(cmdName) && cmdName.Contains('.', StringComparison.Ordinal)
                && rt.Host.Processes.Resolve(cmdName) is null
                && ShellCallBinder.CanResolveQualified(rt.Host.Library, cmdName))
                return InvokeQualified(rt, cmdName, EvalArgs(rt, args.Skip(1)), line);

            // External executable
            return ExecuteExternal(rt, cmdName, ProgramArguments(rt, args.Skip(1)), line, statementContext);
        }

        /// <summary>
        /// The argument vector for an external program (or a utility, or a command that takes a list of files), with wildcards expanded: every unquoted literal word that is a pattern and matches something becomes the sorted list of what it matched. An unquoted word is otherwise passed exactly as it was typed - `1.10`, `007` and `yes` reach the program as those characters, not as the number 1.1, the number 7 or the boolean TRUE they would be as values. A variable or an expression is never expanded, because its value was not typed as a pattern; a word with a variable inside it (`$Root/*.txt`) is, by its literal part. A word that starts with `~/` starts in the home folder.
        /// </summary>
        internal static List<string> ProgramArguments(Runtime rt, IEnumerable<Arg> args)
        {
            List<string> result = [];
            foreach (Arg arg in args)
            {
                string? pattern = arg switch
                {
                    AtomArg { WasQuoted: false } word => ExpandHome(rt, word.Text),
                    InterpolatedArg interpolated when Globbing.HasPattern(interpolated.Literal) => EvaluateArg(rt, interpolated).AsString(),
                    _ => null,
                };
                if (pattern is not null)
                {
                    List<string> matches = Globbing.Expand(rt.Host.FileSystem, pattern);
                    if (matches.Count > 0)
                    {
                        result.AddRange(matches);
                        continue;
                    }
                    if (arg is AtomArg)
                    {
                        result.Add(pattern);
                        continue;
                    }
                }
                result.Add(EvaluateArg(rt, arg).AsString());
            }
            return result;
        }

        /// <summary>`~` and `~/rest` (or `~\rest`) as the home folder, the one tilde expansion every shell does.</summary>
        private static string ExpandHome(Runtime rt, string word)
        {
            if (word != "~" && !word.StartsWith("~/", StringComparison.Ordinal) && !word.StartsWith("~\\", StringComparison.Ordinal))
                return word;
            string? home = rt.Host.Environment.GetVariable("HOME") ?? rt.Host.Environment.GetVariable("USERPROFILE");
            return string.IsNullOrEmpty(home) ? word : home + word[1..];
        }

        /// <summary>
        /// Run an external program, choosing between the foreground and the captured invocation.
        ///
        /// The choice is not a preference, it is a semantic requirement in both directions.
        /// Expression context - `$sha = (git rev-parse HEAD)` - must capture, because the text is
        /// the value. Statement context has no value to produce, so the only question is whether
        /// the child should be given the terminal; an interactive host says yes, and that is the
        /// difference between being able to type `vim` at a prompt and watching it hang.
        /// </summary>
        public static Value ExecuteExternal(Runtime rt, string program, List<string> arguments, int line, bool statementContext)
        {
            if (statementContext && IsInteractive(rt))
            {
                int foregroundExit;
                try
                {
                    foregroundExit = rt.Host.Processes.RunForeground(program, arguments, GetProcessTimeout(rt));
                }
                catch (Exception e)
                {
                    throw FailedToStart(program, e, line);
                }

                CheckExitCode(rt, program, foregroundExit, line);
                return Value.Null;   // the child wrote to the terminal itself; there is nothing to echo
            }

            ProcessInvoker.ProcessResult result;
            try
            {
                // In statement context stream live so long builds show progress - stdout to stdout and stderr to stderr, so whoever reads this shell's output can still tell them apart; in expression context stay quiet, because the caller wants the text as a value.
                Action<string>? sink = statementContext ? rt.Host.Console.WriteLine : null;
                Action<string>? errorSink = statementContext ? rt.Host.Console.WriteErrorLine : null;
                result = rt.Host.Processes.RunCaptured(program, arguments, sink, errorSink, GetProcessTimeout(rt));
            }
            catch (Exception e)
            {
                throw FailedToStart(program, e, line);
            }

            CheckExitCode(rt, program, result.ExitCode, line);

            // Nothing to hand back in statement context - it has already been printed.
            return statementContext
                ? Value.Null
                : new Value(ValueKind.String, result.BestText);
        }

        /// <summary>A name shaped like a .NET member - dots, no path separator, no program extension - so "not a command" can say that it did not resolve as one either.</summary>
        private static bool IsDottedName(string name)
            => name.Contains('.') && name.IndexOfAny(['/', '\\']) < 0
            && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        /// <summary>Why a program did not run, as a script error: "not a command" for a name nothing answers to (exit code 127, as in every shell), the timeout or the operating system's reason otherwise.</summary>
        internal static EasyShellException FailedToStart(string program, Exception e, int line) => e switch
        {
            ProgramNotFoundException when IsDottedName(program) => new EasyShellException($"{line}: '{program}' is not a command: no program on PATH has that name, and it does not resolve as a .NET member of any assembly loaded so far - LOADASSEMBLY the assembly that defines it first (the Full build), or check the spelling.", 127),
            ProgramNotFoundException => new EasyShellException($"{line}: {e.Message}", 127),
            TimeoutException => new EasyShellException($"{line}: Failed to execute '{program}': {e.Message}", 124),
            _ => new EasyShellException($"{line}: Failed to execute '{program}': {e.Message}", 126),
        };

        /// <summary>
        /// Run one of the host's utilities as a program would run: its output streams to the console in statement context and is the value in expression context, its input is the pipe (or nothing), and its exit code is recorded and checked exactly like a program's.
        /// </summary>
        internal static Value RunUtility(Runtime rt, string name, Utilities.ShellUtility utility, List<string> arguments, string? input, int line, bool statementContext)
        {
            Utilities.UtilityContext context = new(rt.Host, name, arguments, input, streamToConsole: statementContext);
            int exitCode;
            try
            {
                exitCode = utility(context);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException or EasyShellException or InvalidOperationException)
            {
                context.Error(e.Message);
                exitCode = 1;
            }

            CheckExitCode(rt, name, exitCode, line);
            if (statementContext)
                return Value.Null;
            string text = context.Output.TrimEnd('\n', '\r');
            return new Value(ValueKind.String, text);
        }

        /// <summary>The text a utility produces when it feeds a pipe or a file - its whole output, newlines kept - and its exit code, for the pipeline to check once its output has gone where it was sent.</summary>
        internal static (string Output, int ExitCode) RunUtilityCaptured(Runtime rt, string name, Utilities.ShellUtility utility, List<string> arguments, string? input, int line)
        {
            Utilities.UtilityContext context = new(rt.Host, name, arguments, input, streamToConsole: false);
            int exitCode;
            try
            {
                exitCode = utility(context);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException or EasyShellException or InvalidOperationException)
            {
                context.Error(e.Message);
                exitCode = 1;
            }
            return (context.Output, exitCode);
        }

        /// <summary>Record the exit code so scripts can inspect it, then abort unless told not to.</summary>
        internal static void CheckExitCode(Runtime rt, string program, int exitCode, int line)
        {
            SetLastExitCode(rt, exitCode);

            if (exitCode != 0 && !IsContinueOnError(rt))
                throw new EasyShellException(
                    $"{line}: '{program}' exited with code {exitCode}. " +
                    $"Set ${ContinueOnErrorVariable} to TRUE to ignore non-zero exit codes.",
                    exitCode);
        }
        #endregion

        #region Command chains
        /// <summary>Splits a command line at its unquoted `&&` and `||` (never the head word, so `(|| $a $b)` stays concatenation).</summary>
        private static bool TrySplitChain(List<Arg> args, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<(string? Operator, List<Arg> Command)>? chain)
        {
            chain = null;
            for (int i = 1; i < args.Count; i++)
            {
                if (args[i] is not AtomArg { WasQuoted: false, Text: "&&" or "||" })
                    continue;

                chain = [];
                string? pending = null;
                List<Arg> current = [];
                for (int j = 0; j < args.Count; j++)
                {
                    if (j > 0 && args[j] is AtomArg { WasQuoted: false, Text: "&&" or "||" } op && current.Count > 0)
                    {
                        chain.Add((pending, current));
                        pending = op.Text;
                        current = [];
                        continue;
                    }
                    current.Add(args[j]);
                }
                if (current.Count == 0)
                    throw new EasyShellException($"{args[0].Line}: '{pending}' with no command after it.");
                chain.Add((pending, current));
                return true;
            }
            return false;
        }

        /// <summary>
        /// `a && b || c`, left to right as in every POSIX shell: `&&` runs its right side only when everything so far succeeded, `||` only when it failed. A command fails when it raises a script error - a non-zero exit code, a missing file - or answers FALSE, so `exists build && print "built"` reads as it should. A failure handled by `||` does not end the script, and its message is still shown unless the failed program already spoke for itself.
        /// </summary>
        private static Value ExecuteChain(Runtime rt, List<(string? Operator, List<Arg> Command)> chain, int line, bool statementContext)
        {
            bool succeeded = true;
            Value last = Value.Null;
            EasyShellException? lastFailure = null;
            for (int i = 0; i < chain.Count; i++)
            {
                (string? op, List<Arg> command) = chain[i];
                if (op == "&&" && !succeeded) continue;
                if (op == "||" && succeeded) continue;

                bool handled = chain.Skip(i + 1).Any(c => c.Operator == "||");
                try
                {
                    // A program that failed with $EasyContinueOnError set raises nothing, so its exit code - if this command recorded one - is asked directly. The code itself is left alone, so `|| echo $?` sees the failure it is handling.
                    int writes = rt.ExitCodeWrites;
                    last = ExecuteCommand(rt, command, line, statementContext);
                    succeeded = !(last.Kind == ValueKind.Bool && !last.AsBool())
                        && !(rt.ExitCodeWrites != writes && rt.TryGetVar(LastExitCodeVariable, out Variable? code) && code.Value.AsInt() != 0);
                    lastFailure = null;
                }
                catch (EasyShellException e) when (handled)
                {
                    succeeded = false;
                    lastFailure = e;
                    last = Value.Null;
                    // A program that failed has usually said why on its own stderr; a built-in that failed has not.
                    if (!e.Message.Contains("' exited with code ", StringComparison.Ordinal))
                        rt.Host.Console.WriteErrorLine($"(Error) {e.Message}");
                }
            }
            // `a && b` where a failed and nothing handled it: the chain failed, and says so the way the command would have.
            if (!succeeded && lastFailure is not null)
                throw lastFailure;
            // A FALSE that nothing handled is a value like any other, not an error: `exists x && print y` simply prints nothing.
            return statementContext && last.Kind == ValueKind.Bool ? Value.Null : last;
        }
        #endregion

        #region Host built-ins
        private static readonly HashSet<string> HostBuiltins = new(StringComparer.OrdinalIgnoreCase)
        {
            "cd", "cwd", "resolve", "exists", "setenv", "getenv", "export", "hasarg", "arg", "argvalue",
            "mkdir", "remove", "rm", "removeall", "cp", "mv", "print", "rpl", "regrpl",
            "prompt", "choose", "joinpath", "getdate",
        };

        /// <summary>The built-ins whose arguments are a list of files - so an unquoted wildcard expands for them as it does for a program, and `-r`, `-f` and `-p` are options rather than names.</summary>
        private static readonly HashSet<string> FileListBuiltins = new(StringComparer.OrdinalIgnoreCase) { "mkdir", "remove", "rm", "cp", "mv" };

        private static bool IsHostBuiltin(string cmdName) => HostBuiltins.Contains(cmdName);

        /// <summary>Whether the language itself answers to this name - a built-in, a keyword, an operator, a declaration or an alias the host can run - so that nothing on PATH is consulted for it, in a pipeline as anywhere else.</summary>
        internal static bool IsLanguageCommand(Runtime rt, string name)
            => HostBuiltins.Contains(name) || DeclarationCmds.Contains(name) || OperatorCmds.Contains(name) || ComparisonCmds.Contains(name)
            || ConcatCmds.Contains(name) || KeywordCmds.Contains(name)
            || (Aliases.TryGetValue(name, out string? target) && ShellCallBinder.CanResolveQualified(rt.Host.Library, target));

        /// <summary>
        /// The commands that touch the machine, routed through <see cref="Runtime.Host"/>. These
        /// were reflection aliases onto System.IO/System.Console statics; as built-ins they behave
        /// identically on the default host and follow the host into any virtual world.
        /// </summary>
        private static Value ExecuteHostBuiltin(Runtime rt, string cmdName, List<Arg> rawArgs, int line)
        {
            try
            {
                if (FileListBuiltins.Contains(cmdName))
                    return ExecuteFileListBuiltin(rt, cmdName.ToLowerInvariant(), ProgramArguments(rt, rawArgs), line);
                return ExecuteHostBuiltin(rt, cmdName, EvalArgs(rt, rawArgs), line);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or FormatException)
            {
                // The machine said no - a locked file, a folder that is not empty, a path that is not a path. That is a script error with a line, not a crash with a stack trace.
                throw new EasyShellException($"{line}: {cmdName}: {e.Message}");
            }
        }

        /// <summary>
        /// mkdir, rm (remove), cp and mv, which take what their Unix namesakes take: several paths, wildcards, and the options people type without thinking - `mkdir -p` (always true here: parents are always made), `rm -r`/`-f`/`-rf` (folders always go recursively; -f is accepted), `cp -r` (folders always copy recursively) and `mv`/`cp` into an existing folder. A missing source for cp or mv is an error, where it used to be a silent FALSE that let a script carry on as if the copy had happened; rm of something already gone is not, since the result is what was asked for. Each answers TRUE when it did something.
        /// </summary>
        private static Value ExecuteFileListBuiltin(Runtime rt, string cmdName, List<string> words, int line)
        {
            Hosting.ShellHost host = rt.Host;
            List<string> paths = [];
            bool endOfOptions = false;
            foreach (string word in words)
            {
                if (!endOfOptions && word == "--") { endOfOptions = true; continue; }
                if (!endOfOptions && word.Length > 1 && word[0] == '-' && !host.FileSystem.FileExists(word) && !host.FileSystem.DirectoryExists(word))
                {
                    string allowed = cmdName switch { "mkdir" => "pv", "rm" or "remove" => "rfRdiv", _ => "rfRaivnpT" };
                    string options = word.TrimStart('-');
                    if (word.StartsWith("--", StringComparison.Ordinal))
                        options = options switch { "recursive" => "r", "force" => "f", "parents" => "p", "verbose" => "v", _ => "?" };
                    if (options.Any(o => !allowed.Contains(o)))
                        throw new EasyShellException($"{line}: {cmdName}: unknown option '{word}'.");
                    continue;
                }
                paths.Add(word);
            }

            string Describe(string what) => $"{line}: {cmdName.ToUpperInvariant()} expects {what}.";
            switch (cmdName)
            {
                case "mkdir":
                    if (paths.Count == 0) throw new EasyShellException(Describe("a directory path"));
                    foreach (string path in paths)
                        host.FileSystem.CreateDirectory(host.FileSystem.GetFullPath(ExpandHome(rt, host.Environment.ExpandVariables(path))));
                    return Value.Null;

                case "rm" or "remove":
                    {
                        if (paths.Count == 0) throw new EasyShellException(Describe("a path"));
                        bool any = false;
                        foreach (string path in paths)
                            any |= Hosting.ShellBuiltins.Remove(host, ExpandHome(rt, path));
                        return new Value(ValueKind.Bool, any);
                    }

                default:   // cp, mv
                    {
                        if (paths.Count < 2) throw new EasyShellException(Describe("a source and a target"));
                        string target = ExpandHome(rt, paths[^1]);
                        List<string> sources = [.. paths.Take(paths.Count - 1).Select(p => ExpandHome(rt, p))];
                        bool intoFolder = Hosting.ShellBuiltins.IsDirectory(host, target);
                        if (sources.Count > 1 && !intoFolder)
                            throw new EasyShellException($"{line}: {cmdName}: the target of several sources has to be an existing folder: '{target}'.");
                        foreach (string source in sources)
                        {
                            if (!Hosting.ShellBuiltins.Exists(host, source))
                                throw new EasyShellException($"{line}: {cmdName}: '{source}' does not exist.");
                            string destination = intoFolder ? Hosting.ShellBuiltins.Into(host, source, target) : target;
                            if (cmdName == "cp") Hosting.ShellBuiltins.Copy(host, source, destination);
                            else Hosting.ShellBuiltins.Move(host, source, destination);
                        }
                        return new Value(ValueKind.Bool, true);
                    }
            }
        }

        private static Value ExecuteHostBuiltin(Runtime rt, string cmdName, List<Value> args, int line)
        {
            Hosting.ShellHost host = rt.Host;

            string Arg(int i, string what)
            {
                if (i >= args.Count)
                    throw new EasyShellException($"{line}: {cmdName.ToUpperInvariant()} expects {what}.");
                return args[i].AsString();
            }

            switch (cmdName.ToLowerInvariant())
            {
                case "cd":
                {
                    // `cd` alone goes home, as everywhere else.
                    string target = args.Count == 0 ? ExpandHome(rt, "~") : ExpandHome(rt, host.Environment.ExpandVariables(Arg(0, "a directory path")));
                    string resolved = host.FileSystem.GetFullPath(host.FileSystem.NormalizeSeparators(target));
                    if (!host.FileSystem.DirectoryExists(resolved))
                        throw new EasyShellException($"{line}: Directory not found: {resolved}");
                    host.Environment.CurrentDirectory = resolved;
                    return Value.Null;
                }
                case "cwd":
                    return new Value(ValueKind.String, host.Environment.CurrentDirectory);
                case "resolve":
                    return new Value(ValueKind.String, host.FileSystem.GetFullPath(
                        ExpandHome(rt, host.Environment.ExpandVariables(Arg(0, "a path")))));
                case "exists":
                    return new Value(ValueKind.Bool, Hosting.ShellBuiltins.Exists(host, ExpandHome(rt, Arg(0, "a path"))));
                case "setenv":
                    host.Environment.SetVariable(Arg(0, "a name and a value"), Arg(1, "a value"));
                    return Value.Null;
                case "export":
                {
                    // `export NAME=value`, as a script from another shell writes it: setenv under the name people already know.
                    Arg(0, "NAME=value");
                    foreach (Value assignment in args)
                    {
                        string text = assignment.AsString();
                        int eq = text.IndexOf('=');
                        if (eq <= 0)
                            throw new EasyShellException($"{line}: EXPORT expects NAME=value, not '{text}'.");
                        host.Environment.SetVariable(text[..eq], text[(eq + 1)..]);
                    }
                    return Value.Null;
                }
                case "getenv":
                {
                    string? value = host.Environment.GetVariable(Arg(0, "a name"));
                    return value is null ? Value.Null : new Value(ValueKind.String, value);
                }
                case "hasarg":
                {
                    string flag = Arg(0, "a flag name");
                    bool has = rt.ScriptArguments.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
                    return new Value(ValueKind.Bool, has);
                }
                case "arg":
                {
                    int index = args.Count > 0 ? args[0].AsInt() : throw new EasyShellException($"{line}: ARG expects an index.");
                    string value = index >= 0 && index < rt.ScriptArguments.Length ? rt.ScriptArguments[index] : string.Empty;
                    return new Value(ValueKind.String, value);
                }
                case "argvalue":
                {
                    // The value AFTER a named flag, e.g. `--channel Steam`. HASARG answers whether
                    // a flag is present; this answers what followed it, which is what turns an
                    // interactive prompt into an optional one for unattended runs.
                    string flag = Arg(0, "a flag name");
                    string fallback = args.Count > 1 ? args[1].AsString() : string.Empty;

                    string[] scriptArgs = rt.ScriptArguments;
                    for (int i = 0; i < scriptArgs.Length - 1; i++)
                        if (string.Equals(scriptArgs[i], flag, StringComparison.OrdinalIgnoreCase))
                            return new Value(ValueKind.String, scriptArgs[i + 1]);

                    return new Value(ValueKind.String, fallback);
                }
                case "prompt":
                {
                    string message = Arg(0, "a message");
                    string fallback = args.Count > 1 ? args[1].AsString() : string.Empty;
                    return new Value(ValueKind.String, Hosting.ShellBuiltins.Prompt(host, message, fallback));
                }
                case "choose":
                {
                    if (args.Count < 2)
                        throw new EasyShellException($"{line}: CHOOSE expects a message and at least one option.");
                    string message = args[0].AsString();
                    List<string> options = [.. args.Skip(1).Select(v => v.AsString())];
                    return new Value(ValueKind.String, Hosting.ShellBuiltins.Choose(host, message, options));
                }
                case "removeall":
                {
                    bool recursive = args.Count < 3 || args[2].AsBool();
                    int removed = Hosting.ShellBuiltins.RemoveAll(host, Arg(0, "a folder and a pattern"), Arg(1, "a pattern"), recursive);
                    return new Value(ValueKind.Int, removed);
                }
                case "print":
                {
                    // One argument prints verbatim. Several are a format string and its values when the first has a {0}-style placeholder in it, as Console.WriteLine has it - and otherwise the words joined by spaces, as echo has it. `print hello world` used to print "hello" alone, the rest taken as values for a format string that had no place to put them.
                    if (args.Count == 0) { host.Console.WriteLine(string.Empty); return Value.Null; }
                    string first = args[0].AsString();
                    string text = args.Count == 1
                        ? first
                        : HasFormatPlaceholder(first)
                            ? string.Format(CultureInfo.InvariantCulture, first, args.Skip(1).Select(v => (object)v.AsString()).ToArray())
                            : string.Join(" ", args.Select(v => v.AsString()));
                    host.Console.WriteLine(text);
                    return Value.Null;
                }
                case "rpl":
                    Hosting.ShellBuiltins.Replace(host, Arg(0, "a file, a search text and a replacement"), Arg(1, "a search text"), Arg(2, "a replacement"));
                    return Value.Null;
                case "regrpl":
                    Hosting.ShellBuiltins.RegexReplace(host, Arg(0, "a file, a pattern and a replacement"), Arg(1, "a pattern"), Arg(2, "a replacement"));
                    return Value.Null;
                case "joinpath":
                    Arg(0, "at least one path part");
                    return new Value(ValueKind.String, Hosting.ShellBuiltins.JoinPath(host, [.. args.Select(v => v.AsString())]));
                case "getdate":
                    return new Value(ValueKind.Handle, Hosting.ShellBuiltins.GetDate(host));
                default:
                    throw new EasyShellException($"{line}: Unknown built-in '{cmdName}'.");
            }
        }

        private static bool HasFormatPlaceholder(string text)
            => System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<!\{)\{\d+(,-?\d+)?(:[^}]*)?\}");
        #endregion

        #region Routines
        /// <summary>
        /// Invokes a fully-qualified .NET member, tagging failures with the script line - reflection
        /// itself has no idea which line asked for it.
        /// </summary>
        private static Value InvokeQualified(Runtime rt, string fullyQualified, List<Value> args, int line)
        {
            // The reflection policy is the sandbox line: a virtualizing host that cannot allow
            // arbitrary .NET access refuses here, and the refusal reads as an ordinary script
            // error rather than a crash.
            if (rt.Host.CanInvokeQualified is { } permits && !permits(fullyQualified))
                throw new EasyShellException($"{line}: '{fullyQualified}' is not permitted in this environment.");

            try
            {
                return ShellCallBinder.InvokeQualified(rt.Host.Library, fullyQualified, args);
            }
            catch (Exception e) when (IsReportableCallFailure(e))
            {
                throw new EasyShellException($"{line}: {e.Message}");
            }
        }
        /// <summary>
        /// Same, for `CALL &lt;handle&gt; &lt;method&gt; [args]`.
        /// </summary>
        private static Value InvokeOnHandle(Runtime rt, object handle, string method, List<Value> args, int line)
        {
            // Instance reflection is the same escape hatch as qualified reflection and MUST go
            // through the same policy - otherwise `CALL "" GetType` walks String -> Type ->
            // Assembly -> GetType("System.IO.File") -> Invoke and reaches arbitrary host members
            // that `System.IO.File.WriteAllText ...` (which routes through InvokeQualified) would
            // have refused. The gate name is the CONCRETE receiver type plus the member, so a
            // policy that allows only pure namespaces stops the pivot at its first hop: the
            // returned Type is a System.RuntimeType, and no further CALL on it is permitted.
            if (rt.Host.CanInvokeQualified is { } permits)
            {
                string qualified = $"{handle.GetType().FullName}.{method}";
                if (!permits(qualified))
                    throw new EasyShellException($"{line}: '{qualified}' is not permitted in this environment.");
            }

            try
            {
                return ShellCallBinder.InvokeInstance(rt.Host.Library, handle, method, args);
            }
            catch (Exception e) when (IsReportableCallFailure(e))
            {
                throw new EasyShellException($"{line}: {e.Message}");
            }
        }
        /// <summary>
        /// A failed .NET call should read as a script error with a line number, not as an unhandled
        /// crash - except for the exceptions that ARE the script's control flow.
        /// </summary>
        private static bool IsReportableCallFailure(Exception e)
            => e is not (ScriptExitException or ScriptReturnException);
        private static void InvokeFunction(Runtime rt, string funcName, int line)
        {
            if (!rt.Functions.TryGetValue(funcName, out Block? body))
                throw new EasyShellException($"{line}: Unknown function: {funcName}");

            try
            {
                ExecuteBlock(rt, body);
            }
            catch (ScriptReturnException)
            {
                // swallow: function-only exit
            }
        }
        #endregion

        #region Helpers
        public static void SetLastExitCode(Runtime rt, int code)
        {
            Value v = new(ValueKind.Int, code);
            rt.ExitCodeWrites++;
            if (rt.TryGetVar(LastExitCodeVariable, out _))
                rt.Assign(LastExitCodeVariable, v);
            else
                rt.Declare("INT", LastExitCodeVariable, v);
        }
        internal static bool IsContinueOnError(Runtime rt)
            => rt.TryGetVar(ContinueOnErrorVariable, out Variable? v) && v.Value.AsBool();
        /// <summary>Whether this runtime is attached to a person at a terminal. See <see cref="InteractiveVariable"/>.</summary>
        public static bool IsInteractive(Runtime rt)
            => rt.TryGetVar(InteractiveVariable, out Variable? v) && v.Value.AsBool();
        internal static TimeSpan? GetProcessTimeout(Runtime rt)
        {
            if (!rt.TryGetVar(ProcessTimeoutVariable, out Variable? v))
                return null;

            double seconds = v.Value.AsDouble();
            return seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
        }
        private static bool IsPresent(Value v)
        {
            if (v.Kind == ValueKind.Null) return false;
            if (v.Kind == ValueKind.Handle) return v.AsHandle() is not null;

            // For shell ergonomics: empty string counts as "missing"
            return !string.IsNullOrEmpty(v.AsString());
        }
        private static bool IsDeclarateTypedVariableCommand(string s) => DeclarationCmds.Contains(s);
        private static bool IsComparison(string s) => ComparisonCmds.Contains(s);
        private static bool IsConcat(string s) => ConcatCmds.Contains(s);
        private static Value Concat(List<Value> values)
            => new(ValueKind.String, string.Concat(values.Select(v => v.AsString())));
        /// <summary>
        /// Whether a value can take part in arithmetic. Strings count when they parse as a number,
        /// which is how "10" has always behaved in (+ "10" 1).
        /// </summary>
        private static bool IsNumeric(Value v) =>
            v.Kind is ValueKind.Int or ValueKind.Double or ValueKind.Bool ||
            (v.Kind == ValueKind.String &&
             double.TryParse(v.AsString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _));
        /// <summary>An operand as a diagnostic should show it: quoted, or named when it has no text at all.</summary>
        private static string Describe(Value v)
        {
            string text = v.Kind == ValueKind.Null ? string.Empty : v.AsString();
            return string.IsNullOrEmpty(text) ? "an empty value" : $"'{text}'";
        }
        private static bool Compare(string op, Value a, Value b)
        {
            // Prefer numeric if both look numeric-ish
            bool aNum = a.Kind is ValueKind.Int or ValueKind.Double || (a.Kind == ValueKind.String && double.TryParse(a.AsString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _));
            bool bNum = b.Kind is ValueKind.Int or ValueKind.Double || (b.Kind == ValueKind.String && double.TryParse(b.AsString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _));

            if (aNum && bNum)
            {
                double da = a.AsDouble();
                double db = b.AsDouble();
                return op switch
                {
                    "==" => da == db,
                    "!=" => da != db,
                    ">" => da > db,
                    "<" => da < db,
                    ">=" => da >= db,
                    "<=" => da <= db,
                    _ => false
                };
            }

            // Bool if both parseable
            if (Value.TryParseBool(a.AsString(), out bool ba) && Value.TryParseBool(b.AsString(), out bool bb))
            {
                return op switch
                {
                    "==" => ba == bb,
                    "!=" => ba != bb,
                    ">" => (ba ? 1 : 0) > (bb ? 1 : 0),
                    "<" => (ba ? 1 : 0) < (bb ? 1 : 0),
                    ">=" => (ba ? 1 : 0) >= (bb ? 1 : 0),
                    "<=" => (ba ? 1 : 0) <= (bb ? 1 : 0),
                    _ => false
                };
            }

            // String ordinal ignore-case comparisons are usually shell-friendly
            string sa = a.AsString();
            string sb = b.AsString();
            int cmp = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);

            return op switch
            {
                "==" => cmp == 0,
                "!=" => cmp != 0,
                ">" => cmp > 0,
                "<" => cmp < 0,
                ">=" => cmp >= 0,
                "<=" => cmp <= 0,
                _ => false
            };
        }
        #endregion
    }
}
