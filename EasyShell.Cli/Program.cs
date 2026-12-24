using EasyShell.Exceptions;
using EasyShell.Interactive;
using System;
using System.IO;
using System.Linq;

namespace EasyShell
{
    public static class Program
    {
        #region Configurations
        private const string Version = "0.2.0";

        private static readonly string HelpText = """
            Easy Shell (easy) - a tiny shell scripting language.

            Usage:
              easy <script.easy> [args...]
              easy -c "<commands>" [args...]   # one command line; ';' separates statements
              easy --help
              easy --version
              easy --build      # Full or Native, and the .NET library scripts call through
              easy --repl

            Exit code: EXIT's code, else the failed program's own, 127 for a name that is not
            a command, 124 for a timeout, 1 for any other script error.

            REPL:
              - Type commands line by line.
              - Multi-line blocks (IF/WHILE/FOREACH/TRY/FUNC) are entered until END.
              - Arrows move the cursor; Up/Down walk the history.
              - Tab completes built-in commands, $variables, programs on PATH, and files and
                folders around the working directory. A folder keeps its trailing separator so
                the next Tab descends into it.
              - REPL commands:
                  :help  :vars  :funcs  :exit   # Exits the REPL

            Language:
              - Lines are commands, utilities, external executables, or fully-qualified C# member
                invocations. ';' separates statements on one line.
              - Comments start with '#'.
              - Variables are global and case-insensitive.

            Shell:
              a | b               pipe; a pipeline fails if any stage fails
              > >> <              redirect stdout to a file, append, read stdin from a file
              2> 2>> 2>&1 &> >&2  stderr to a file, stderr into stdout, both, stdout to stderr
              /dev/null  NUL      the bin, on every platform
              a && b   a || b     b only if a succeeded / failed
              'text'              literal, no escapes; "text" takes \" and \\
              --opt="a b"         quoted and unquoted parts that touch make one word
              $HOME/x  ${Name}.zip  $env:APPDATA  $PATH  $1  $?  ~/x
                                  variables inside unquoted words, the environment, script
                                  arguments, the last exit code, the home folder
              $(cmd)              the same sub-command as (cmd)
              $EasyNewline $EasyTab  a newline and a tab ("\n" is not an escape: Windows paths)
              export NAME=value   setenv NAME value

            Utilities (built in, the same on every machine; RUN <name> reaches a program instead):
              echo pwd ls dir cat head tail grep find wc sort uniq diff touch tee basename dirname
              which env sleep json csv unzip
              e.g.  grep -rn TODO src --include "*.cs"     find . -name "*.log" -delete
                    curl -s $Url | json .items[0].name     csv data.csv name | sort | uniq -c

            Files:
              mkdir -p a/b   rm -rf dir   cp -r src dst   mv a dst/   exists <path>
              removeall <folder> <pattern> [recursive]   joinpath a b   resolve <path>

            Variable declarations (strongly typed):
              INTVAR    Name Value
              BOOLVAR   Name Value
              STRINGVAR Name Value
              DOUBLEVAR Name Value
              HANDLEVAR Name <any>   # stores an object (e.g., System.DateTime.Now)

            Variable reference:
              $Name

            Variable assignment:
              $Name = ValueOrExpression

            Compound assignment:
              $Name += Value      # and -= *= /= %= ^=
              += $Name Value      # the head-first spelling means the same thing
                Both are shorthand for $Name = (+ $Name Value), so the variable must exist.

            Expressions (sub-commands):
              Parenthesized command that evaluates to a value:
                (== $X 10)
                (CALL $h ToString)
                (System.String.Format "Time: {0}" (CALL $now ToString))

            Control flow:
              IF <condition>
                ...
              ELSEIF <condition>
                ...
              ELSE
                ...
              END

              WHILE <condition>
                ...
              END

              FOREACH $Item <value...>      # each line of each value; wildcards expand
                ...
              END

              TRY
                ...
              CATCH [$Name]                 # the message; $EasyError when unnamed
                ...
              END

              FUNC <Name>
                ...
                # RETURN exits the function early
              END

              CALL <FuncName>
              CALL <HandleExpr> <MethodName> [args...]

            Execution control:
              EXIT [code]
                Immediately aborts script execution.
                An optional integer code becomes the process exit code.

              RETURN
                Exits the current function only.
                Has no effect outside of FUNC blocks.

            Conditions:
              - boolean literal TRUE/FALSE
              - boolean-equivalent string ("true"/"false")
              - expression in parentheses, e.g.: (== $X 10)

            Built-in comparison commands:
              ==  !=  >  <  >=  <=

            Built-in arithmetic commands:
              +  -  *  /  %  ^
                Head-first, any number of operands: (+ 1 2 3)
                '+' concatenates instead when an operand is not a number; every other
                operator reports one rather than treating it as 0. Text that parses as a
                number still counts as one.

            Built-in string commands:
              ||  CONCAT  APPEND
                Concatenates every argument: (|| $Name "-" $Version)

            Built-in logic commands:
              NOT AND OR XOR ?? ?:

            Calling .NET:
              System.String.Format "x={0}" 42     # static method
              System.DateTime.Now                 # static property
              System.DateTime.AddDays $When 15    # instance method - $When is the target
              System.DateTime.Year $When          # instance property - $When is the target
              CALL $When ToString "yyyyMMdd"      # instance call on a handle

              The assembly a type lives in is loaded on demand, so types the process has not
              touched yet are still reachable:
                System.Text.RegularExpressions.Regex.IsMatch $Text "^v[0-9]"
                System.Diagnostics.FileVersionInfo.GetVersionInfo $Exe

              LOADASSEMBLY <name-or-path>
                Loads an assembly outright and answers with its simple name. Needed only when
                the type name does not predict its assembly - a plugin DLL beside the script,
                or a library whose assembly name shares nothing with its namespaces:
                  LOADASSEMBLY "System.Text.Json"
                  LOADASSEMBLY "./Plugins/Contoso.Tooling.dll"

            External programs:
              A command that is not built-in is run as an external program. Its output is
              streamed live when used as a statement (stderr to stderr), or captured as a
              string when used as an expression: $text = (git rev-parse HEAD). Its arguments
              are passed as typed: 1.10 stays 1.10.

              A non-zero exit code aborts the script by default, with the program's own code.

              RUN <program> [args...]
                Runs a program even when a built-in, alias or utility has the same name, which
                is the only way to reach the real `print`, `rm`, `cp`, `mv`, `zip`, `find` or
                `sort` on PATH.

              At the REPL a statement-context program runs in the FOREGROUND, on this terminal,
              so `python`, `pwsh`, `vim` and anything else interactive work as they should.
              Scripts capture through pipes instead - see $EasyInteractive below.

            Script arguments:
              easy Publish.easy --incremental
                HASARG "--incremental"      TRUE when that flag was passed (case-insensitive)
                ARG 0                       The argument at that position, or "" when absent
                $1                          The same, counted from 1
                ARGVALUE "--channel" Steam  The word after a flag, or the default

            Global variables:
              $EasyScriptRoot $IsWindows $IsLinux $IsMacOS
              $EasyArgs $EasyArgCount     Arguments passed to the script, joined and counted.

              $LAST_EXIT_CODE             Exit code of the last external program.
              $EasyContinueOnError        Set TRUE to let non-zero exit codes through
                                          instead of aborting. Default FALSE.
              $EasyProcessTimeoutSeconds  Wall-clock limit per external program; the
                                          process tree is killed on expiry. 0/unset = no limit.
              $EasyInteractive            TRUE to run statement-context programs in the
                                          foreground on this terminal instead of capturing
                                          them. Set by the REPL; FALSE in scripts, where a
                                          closed stdin is what stops a prompting tool from
                                          blocking forever. Expression context always captures.
            """;
        #endregion

        #region Entry
        public static int Main(string[] args)
        {
            UseUtf8Console();

            // easy's own options are the ones before the script path; everything after it belongs to the script, so `easy BuildEasyShell.easy --build Native` hands --build to the script instead of answering it here.
            string[] options = [.. args.TakeWhile(a => a.StartsWith("--", StringComparison.Ordinal))];

            if (options.Contains("--help", StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine(HelpText);
                return 0;
            }

            if (options.Contains("--version", StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine(Version);
                return 0;
            }

            if (options.Contains("--build", StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine(Build);
                return 0;
            }

            // Repl
            if (args.Length == 0 || options.Contains("--repl", StringComparer.OrdinalIgnoreCase))
            {
                Runtime rt = GetPresetRuntime(Directory.GetCurrentDirectory(), []);
                Console.WriteLine($"Easy Shell {Version}, {Build}  (:help for help)");
                return EasyShellRepl.Run(new ReplOptions
                {
                    Runtime = rt,
                    HelpText = HelpText,
                    // The prompt is a person at a terminal, so it gets the line editor and Tab.
                    // Both halves are needed: the editor only appears because HostConsole can
                    // deliver keys, and Tab only offers anything because of this.
                    Completions = new ShellCompletionSource(rt),
                });
            }

            // easy -c "<commands>" [args...]: one command line - or several, separated by ';' or newlines - run as a script from the working directory, which is how a program or an agent hands a shell one thing to do.
            if (args[0] is "-c" or "--command")
            {
                if (args.Length < 2)
                {
                    Console.Error.WriteLine("easy -c expects the commands to run, e.g. easy -c \"ls; git status\"");
                    return 2;
                }
                return RunScript(args[1], "<command>", Directory.GetCurrentDirectory(), [.. args.Skip(2)]);
            }

            // Process shell script
            string scriptPath = args[0];
            if (!File.Exists(scriptPath))
            {
                Console.Error.WriteLine($"Script not found: {scriptPath}");
                return 2;
            }
            string scriptRoot = Path.GetDirectoryName(Path.GetFullPath(scriptPath)) ?? "";
            // Everything after the script path belongs to the script, not to easy itself
            return RunScript(File.ReadAllText(scriptPath), scriptPath, scriptRoot, [.. args.Skip(1)]);
        }

        /// <summary>
        /// Runs a script and turns how it ended into an exit code: EXIT's own code, a failed program's code when that is what stopped it (so a caller can tell `git`'s 128 from `grep`'s 1), 127 for a command that does not exist, 1 for any other script error, 3 for a fault in easy itself.
        /// </summary>
        private static int RunScript(string text, string origin, string scriptRoot, string[] scriptArguments)
        {
            try
            {
                Runtime rt = GetPresetRuntime(scriptRoot, scriptArguments);
                EasyShellEngine engine = new(rt);
                return engine.Run(text, origin);
            }
            catch (EasyShellException ex)
            {
                Console.Error.WriteLine($"(Error) {ex.Message}");
                return ex.ExitCode == 0 ? 1 : ex.ExitCode;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Unhandled error: {ex}");
                return 3;
            }
        }
        #endregion

        #region Console
        /// <summary>
        /// UTF-8 in and out on Windows, for the run of this process. A Windows console starts on an OEM code page (437, 850, 936...), so `print "héllo"` reached the screen as "h?llo" and every non-ASCII name a program printed through a pipe was mangled - and an agent reading easy's output through a pipe got the same mangled text. Setting the console to UTF-8 fixes both halves at once: what easy writes, and what the programs it starts write, since they share the console and a program decodes and encodes with its code page. The code pages are put back when easy exits, so the terminal it was started from is left as it was found.
        /// </summary>
        private static void UseUtf8Console()
        {
            if (!OperatingSystem.IsWindows())
                return;
            try
            {
                uint input = GetConsoleCP(), output = GetConsoleOutputCP();
                System.Text.UTF8Encoding utf8 = new(encoderShouldEmitUTF8Identifier: false);
                Console.OutputEncoding = utf8;
                Console.InputEncoding = utf8;
                if (input != 0 && output != 0)
                    AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                    {
                        SetConsoleOutputCP(output);
                        SetConsoleCP(input);
                    };
            }
            catch (Exception e) when (e is IOException or PlatformNotSupportedException or ArgumentException)
            {
                // No console to set: output goes where it goes, as it always did.
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetConsoleCP();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetConsoleOutputCP();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetConsoleCP(uint codePage);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool SetConsoleOutputCP(uint codePage);
        #endregion

        #region Helpers
        /// <summary>
        /// Which of the two builds this is, by what it can call: the Full build reaches any .NET type by reflection, and the Native build (NativeAOT) only what the curated Standard library bound when it was compiled. `--version` stays the bare number, because build scripts name packages after it.
        /// </summary>
        private static string Build => Binding.ShellLibraries.IsReflectionSupported
            ? "Full build (reflection: any .NET type)"
            : $"Native build ({Binding.ShellLibraries.Standard.Name} library: {Binding.ShellLibraries.Standard.Types.Count()} .NET types)";

        private static Runtime GetPresetRuntime(string scriptRoot, string[] scriptArguments)
        {
            Runtime rt = new();
            rt.InjectString("$EasyScriptRoot", scriptRoot);
            rt.InjectBool("$IsWindows", System.OperatingSystem.IsWindows());
            rt.InjectBool("$IsLinux", System.OperatingSystem.IsLinux());
            rt.InjectBool("$IsMacOS", System.OperatingSystem.IsMacOS());

            // Injected as a string for the common "did they pass anything at all" check; HASARG and ARG read the list itself
            Commands.CommonUtilities.SetScriptArguments(scriptArguments);   // legacy static path
            rt.ScriptArguments = scriptArguments;                            // HASARG/ARG built-ins
            rt.InjectString("$EasyArgs", string.Join(" ", scriptArguments));
            rt.InjectInt("$EasyArgCount", scriptArguments.Length);
            return rt;
        }
        #endregion
    }
}