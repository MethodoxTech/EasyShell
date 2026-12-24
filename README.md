# Easy Shell (`easy`)

Type: Shell Scripting Language  
Program: `easy`  
Extension: `.easy`
Version: 0.1.0

> A simple shell that works cross-platform. It can't get easier.

`EasyShell` brings simplicity to process automation - with a handful of syntax, it enables automating common build tasks.

Easy Shell is a minimal shell scripting language implemented in C#. It combines:

* Shell-like “one command per line” scripting
* Strongly-typed **global variables**
* Control-flow keywords (`IF/ELSE/WHILE/FUNC/CALL`)
* Direct invocation of fully-qualified .NET members (methods, fields, properties)
* **Sub-command expressions** using parentheses for inline evaluation

## Design Notes

* It's minimal and for lazy people - no advanced bash like functions and mostly for scripting use. Also less risk of "forgetting some keyword/syntax" (like often with PowerShell).
* Serve as a successor to `MiniParcel` for shell purpose so `MiniParcel` can focus more on a "human-readable graph language".

* **Default value interchange format is string**, but variables enforce a declared type.
* Reflection invocation attempts to **match overloads by argument count + best conversion fit**.
* External executable calls return **stdout** (or stderr when stdout is empty) when used as an expression; at an interactive prompt a bare command instead takes the terminal, so `python`, `pwsh` and `vim` work.

## Features

* **Strongly typed variables** via `INT`, `BOOL`, `STRING`, `DOUBLE`, `HANDLE`
* **Interactive prompts** - `PROMPT` and `CHOOSE`, with `ARGVALUE` to skip them unattended
* **Case-insensitive variable names**
* **Global scope** for all variables (no function parameters needed)
* **Expressions** as parenthesized sub-commands: `(== $X 10)` or `(System.String.Format "x={0}" $X)`
* **Control flow**
  * `IF ... ELSEIF ... ELSE ... END`
  * `WHILE ... END`
  * `FOREACH $Item <values...> ... END` - over lines of output, files a wildcard matches, words
  * `TRY ... CATCH [$Name] ... END`
  * `FUNC name ... END` and `CALL name`
* **Shell plumbing** - pipes `|`, redirection `>` `>>` `<` `2>` `2>&1` `&>` `>&2`, chains `&&` `||`, statements separated by `;`
* **Utilities built in** - `ls`, `cat`, `head`, `tail`, `grep`, `find`, `wc`, `sort`, `uniq`, `diff`, `echo`, `touch`, `tee`, `which`, `json`, `csv`, `unzip` and more, the same on every machine, Windows included - see [Utilities](#utilities)
* **`easy -c "<commands>"`** - one command line run from the working directory, for programs and agents
* **Arithmetic** with `+`, `-`, `*`, `/`, `%`, `^` - head first, any number of operands
* **Compound assignment** with `+=`, `-=`, `*=`, `/=`, `%=`, `^=`, in either spelling
* **String concatenation** with `||` (or `CONCAT`/`APPEND`), any number of arguments
* **Reflection-based .NET invocation**
  * Static: `System.IO.File.WriteAllText "path" "content"`
  * Instance: `System.DateTime.AddDays $Now 15` (first argument is the target)
  * Instance on a handle: `CALL $handle MethodName [args...]`
  * In the Native build, or in a sandbox, through a curated library bound at compile time instead - see [Two builds](#two-builds-full-and-native) and [Docs/NativeAOT.md](Docs/NativeAOT.md)
* **External process execution** for non-keyword, non-qualified commands, captured in scripts
  and run in the foreground at an interactive prompt
* **A line-editing prompt** with history, cursor motion and Tab completion
* **Script arguments** via `HASARG` / `ARG` / `ARGVALUE`, `$1`, `$2`... and `$EasyArgs`
* **File system commands** - `mkdir -p`, `rm -rf`, `cp -r`, `mv`, and `REMOVEALL` for deleting by wildcard
* **Wildcards** - `cat pets/*`, `ls docs/*/notes*.txt`, `rm *.log`: unquoted program and file arguments expand to the files they match
* **Variables everywhere a shell has them** - `$HOME/projects`, `${Name}.zip`, `$env:APPDATA`, `$PATH`, `$?`, `~/x`
* **Comments** with `#`

## Repository Layout

| Project | |
|---|---|
| `EasyShell/` | The library: parser, runtime, executor, pipelines, reflection, process invocation, terminal state, the built-in utilities under `Utilities/`, and the shared interactive prompt loop under `Interactive/`. |
| `EasyShell.Cli/` | The `easy` executable - argument handling and the help text, and nothing else. |
| `EasyShell.Generators/` | The source generator that turns `[assembly: ShellBindType(typeof(T))]` into a curated library of direct calls, which is how `easy` calls .NET under NativeAOT. It runs inside the compiler and ships nothing. |
| `Docs/` | Design notes: [NativeAOT.md](Docs/NativeAOT.md). |
| `EasyShell.Tests/` | The unit tests. See [Testing](#testing). |

The library has no dependencies beyond the .NET runtime, and that is a constraint worth keeping:
`easy` is a build tool that has to clone and build on its own, and a host that embeds the engine
should not inherit that host's own dependency graph in return. Terminal handling is the case where
this was tempting to break - it is why `TerminalState` is 150 lines of self-contained P/Invoke here
rather than a reference to somebody's terminal library.

Anything that a host embedding EasyShell could want belongs in the library. The prompt loop is the
clearest case: HeadlessTerm's RetroShell wants an EasyShell prompt with its own banner, prompt
string and built-ins, and nothing else of its own - so block accumulation, `exit` codes, error
reporting and result printing live in `Interactive/EasyShellRepl.cs` and the differences are
`ReplOptions`.

## Usage Guide

### Example Script

```easy
# Get time as handle
HANDLEVAR NOW (System.DateTime.Now)

# Convert time to string via instance call
STRINGVAR DATE (CALL $NOW ToString)

# Prepare content via static call
STRINGVAR VALUE (System.String.Format "Current time: {0}" $DATE)

# Write file
STRINGVAR PATH "C:/Value"
System.IO.File.WriteAllText $PATH $VALUE
```

### Distinguish between argument and expression

```easy
easy> $Date = (format "{0:yyyyMMdd}" (GetDate))
easy> print $date
20251214
```

```easy
easy> $Date = (format "{0:yyyyMMdd}" GetDate)
easy> print $date
GetDate
```

## Quick Start

### Run

```bash
easy # REPL
easy path/to/script.easy [args...]
easy -c "mkdir -p out && dotnet build 2>&1 | tail -5" [args...]
```

`easy -c` runs one command line - or several, separated by `;` or newlines - from the working directory, exactly as a script would run them. It is how another program, or an agent, hands the shell one thing to do, so its contract is the usual one:

* **stdout** is what the commands printed, and **stderr** is what went wrong - a program's own error output stays on stderr, and a script error is reported there as `(Error) <line>: <message>`.
* **The exit code** is `EXIT`'s code, or the exit code of the program that stopped the script (`git`'s 128, `grep`'s 1), **127** for a name that is not a command, **124** for a program stopped by `$EasyProcessTimeoutSeconds`, **126** for one that could not be started, **1** for any other script error, and **2** for a bad `easy` command line.
* **Text is UTF-8** on every platform. On Windows `easy` switches its console to UTF-8 for as long as it runs and puts the old code pages back when it exits, so what it prints - through a terminal or through a pipe - and what the programs it starts print come out right; see [Text and encodings](#text-and-encodings).
* Nothing waits for input that is not coming: a program run from a script gets an empty stdin (or the pipe's text), so a tool that decides to prompt reads end-of-input and goes on.

### The REPL

`easy` with no arguments (or `easy --repl`) is a line-editing prompt: arrow keys move the cursor,
Up and Down walk the history, and **Tab completes**. One pool of candidates is offered for every
word, with no special case for the first one - a program name can come out of a variable and `RUN`
takes one as an argument, so a grammar-shaped guess would be wrong as often as it was right:

| Typed | Offered |
| --- | --- |
| `pri` | built-in commands and block keywords: `print` |
| `$Easy` | variables bound in this session: `$EasyArgs`, `$EasyScriptRoot`, ... |
| `dotn` | programs on PATH: `dotnet` (on Windows, without the PATHEXT suffix) |
| `Scri` | files and folders around the working directory: `Scripts/` |

A folder keeps its trailing separator so the next Tab descends into it. A word that already
contains a separator is a path and nothing else - `bin/pri` will not offer `print`. An empty word
lists the working directory rather than several thousand commands.

Piped input (`echo 'print hi' | easy --repl`) keeps reading whole lines, because keys cannot be
read from a pipe.

### Help / Version

```bash
easy --help
easy --version
easy --build      # which of the two builds this is: Full or Native
```

`easy`'s own options come before the script path; everything after the script path belongs to the script, `--help` and `--version` included.

## Language Overview

### Comments

Anything after `#` is ignored.

```easy
# This is a comment
STRINGVAR Name "Charles"  # trailing comment
```

### Variables

Declare variables with a type command:

```easy
INTVAR Count 10
BOOLVAR Enabled TRUE
DOUBLEVAR Pi 3.14159
STRINGVAR Title "Hello"
HANDLEVAR Now (System.DateTime.Now)
```

Rules:

* Variable names are **case-insensitive**
* Variables are **strongly typed**
* `HANDLE` stores an object instance (from .NET calls or other results)
* Empty strings are supported, e.g. `STRINGVAR VALUE ""`

### Variable Reference and Assignment

Reference: `$Name`

A name the script has not defined reads the **environment variable** of that name, so `$PATH`, `$USERPROFILE` and `$HOME` work as they do in every other shell (on Windows, where `HOME` is usually unset, `$HOME` is the profile folder). `$env:NAME` asks the environment only, and is empty when it is not set; a bare `$Name` that is neither a variable nor in the environment is an error, because it is usually a typo. `$1`, `$2`... are the script's arguments by position, and `$?` is the last exit code.

Inside an unquoted word, variables are replaced by their values, so paths read as they would anywhere else:

```easy
cd $HOME/projects
cp out/$Config/app.dll ${Name}-v2.dll
ls $env:APPDATA\Code
```

A name runs over letters, digits, `_` and `-`; braces end it anywhere. A `$` that starts no name - `C$`, `\\server\c$\share`, `$$` - is a dollar sign. **Quoted text is never interpolated**: `"$Name"` is those five characters, as it always was. `~` and `~/rest` at the start of a word are the home folder.

Assignment:

```easy
$Count = 11
$Title = "Updated"
```

Values can be literals or expressions:

```easy
$Title = (System.String.Format "Count={0}" $Count)
```

Compound assignment - `+=`, `-=`, `*=`, `/=`, `%=`, `^=` - abbreviates reading a variable,
applying an operator and writing it back. Both spellings mean the same thing, because the language
has two shapes and each is the obvious guess from one of them:

```easy
$Count -= 1        # infix, like the assignment above
-= $Count 1        # head first, like every other operator
```

Either is exactly `$Count = (- $Count 1)`, so the variable has to exist already, integer
arithmetic stays integer, and `+=` concatenates as soon as an operand is not a number:

```easy
$Tag = "build"
$Tag += "-42"      # build-42
```

### Literals

* Strings: `"hello world"`
* Booleans: `TRUE`, `FALSE` (also accepts `YES`/`NO`)
* Integers: `123`
* Doubles: `3.14`

An unquoted word that looks like a number **is** a number, `0` and `1` included, so `$i = 0`
declares an INT and counts the way you would expect. They still read as conditions where one is
wanted - `IF 1`, and `(== $Flag 1)` against a boolean - because a non-zero number is true and a
comparison falls back to comparing both sides as booleans when they are not both numeric.

Quoting is what keeps a literal a string: `"1.0"` is a version, `1.0` is the number one. That is a rule about *values*: an argument to a program or a utility is passed exactly as it was typed, so `dotnet add package X --version 1.10` passes `1.10`, and `echo yes` prints `yes` rather than `TRUE`.

### Quoting

* `"double quotes"` hold spaces and take two escapes, `\"` and `\\`. Any other backslash is itself, so `"C:\temp"` is what it looks like - and so are two Windows cases the escapes would otherwise spoil: a string that **starts** with `\\` keeps both (`"\\server\share"`), and a `\"` with no other quote after it on the line is a folder's trailing backslash and the closing quote (`cd "C:\Program Files\"`). There is no `\n` or `\t`: in a Windows path - `"C:\new\tools"` - they would be a line break and a tab, so a newline is `$EasyNewline` (`(|| "a" $EasyNewline "b")`), a tab `$EasyTab`, and `echo -e "a\nb"` reads both.
* `'single quotes'` take everything literally up to the next `'`, with no escapes at all - the easy way to pass a regular expression or a JSON body. A single quote opens a string only where a word, or an option's value after `=`, starts, so the apostrophe in `don't` or `O'Brien` is a letter.
* Quoted and unquoted parts that touch make **one** word, as in every shell: `--format="%h %s"` and `--name='a b'` are one argument each. Any quoted part makes the word a string: never a wildcard, never a variable.
* `=` and `!` inside a word are part of it - `--format=%H`, `-p:Configuration=Release`, `KEY=VALUE`, `hi!` - and are operators only at the start of a word or straight after a variable name (`$X=5` assigns).

### Statements, chains and sub-commands

`;` separates statements on one line, outside quotes and parentheses, so a whole script fits on the line `easy -c` takes - blocks included:

```easy
mkdir out; cd out; ls
IF (exists build); print "built"; END
```

`a && b` runs `b` only when `a` succeeded, and `a || b` only when it failed, left to right as in every POSIX shell. A command fails when it raises an error - a non-zero exit code, a missing file - or answers `FALSE`, so `exists build && print "built"` reads as it should. A failure that `||` handles does not end the script. The words `&&` and `||` are chain operators only out of head position: `(|| $a $b)` is still concatenation.

```easy
git pull && dotnet build || print "build failed"
cd logs || mkdir logs
```

`$(command)` is the same sub-command as `(command)`, for whoever arrives with the other shells' spelling. `export NAME=value` is `setenv NAME value`.

### Pipes and redirection

```easy
cat app.log | grep ERROR | sort | uniq -c
dotnet build 2>&1 | tail -20
print "report" > out.txt          # >> appends
wc -l < out.txt
git status 2> errors.txt          # 2>> appends
ls missing 2>/dev/null || print "not there"
dotnet test &> test.log           # both streams to one file
print "warning" >&2               # to stderr
```

* Every stage can be a program, a utility or one of the language's own commands - `print hi | wc -c` works - and a stage's stderr goes to the console unless `2>`, `2>&1` or `&>` sends it elsewhere.
* `/dev/null` and `NUL` are the bin on every platform.
* A stage that exits non-zero still passes its output on, and then the **pipeline fails** if any of its commands failed (what bash calls `pipefail`), so `dotnet build 2>&1 | tail -20` shows the tail and still reports the failed build.
* The operators are operators only out of head position and unquoted: `(> $a $b)` is still a comparison and `echo ">"` prints a bracket.
* The text that flows through a pipe is collected, not streamed: a stage starts when the one before it has finished. Fine for a build log; not for `tail -f` (which is refused for that reason).

### Commands

A line is generally a command invocation, and a name is looked up in this order:

1. **Keywords and built-in commands** (the language's own: `print`, `cd`, `cp`, `IF`, `+` ...)
2. **Utilities** - `ls`, `cat`, `grep` and the rest of [Utilities](#utilities), ahead of any program of the same name
3. **Fully-qualified .NET members** (reflection invoked), for a dotted name no program answers to
4. **External executables** on PATH (e.g. `git`, `dotnet`, `curl`) or by path

A name nothing answers to is reported as `'<name>' is not a command` (exit code 127), before anything is started. `RUN <program> [args...]` skips the first three and goes straight to the program, so `RUN find` is Windows' `find.exe` and `RUN echo` the `echo` on PATH, if there is one.

A program used as a statement streams its output as it runs, stdout to stdout and stderr to stderr; used as an expression - `$sha = (git rev-parse HEAD)` - its output is the value. A non-zero exit code stops the script with the program's own exit code unless `$EasyContinueOnError` is TRUE, and is in `$LAST_EXIT_CODE` (or `$?`) either way.

### Expressions (Sub-Commands)

Any argument may be an expression: a parenthesized command that is evaluated first and yields a value.

```easy
STRINGVAR X "10"
BOOLVAR IsTen (== $X 10)
```

### Built-in Comparison Commands

* `==`, `!=`, `>`, `<`, `>=`, `<=`

Examples:

```easy
BOOLVAR A (== 5 5)
BOOLVAR B (> 10 2)
BOOLVAR C (<= 3 3)
```

### Built-in Arithmetic Commands

* `+`, `-`, `*`, `/`, `%`, `^`

Every operator is head first and takes as many operands as you like:

```easy
$Sum = (+ 1 2 3)      # 6
$Neg = (- 5)          # -5, unary
$Pow = (^ 2 10)       # 1024
```

The result stays an `INT` when every operand is an `INT` and the operator cannot produce a
fraction (`+`, `-`, `*`, `%`); otherwise it is a `DOUBLE`.

An operand that is not a number is an error rather than a zero:

```easy
$n = (- 10 "ten")  # (Error) 1: - expects numbers; 'ten' is not one.
```

Text that parses as a number still counts as one, so a count read out of a file or an environment
variable is fine. `+` is the deliberate exception: it concatenates instead, which is what `+=`
above relies on. Use `||` when joining text is what you always mean.

### Built-in String Commands

* `||`, `CONCAT`, `APPEND` - the same command under three names

```easy
$Name = "EasyShell"
$Version = "0.1.0"

$Archive = (|| $Name "_v" $Version ".zip")     # EasyShell_v0.1.0.zip
$Archive = (CONCAT $Name "_v" $Version ".zip") # identical
```

Every argument is converted to its string form first, so numbers, booleans and handles
can be mixed in freely:

```easy
print (|| "Built " 3 " packages, ok=" TRUE)    # Built 3 packages, ok=TRUE
```

`+` doubles as concatenation when an operand is not a number, which keeps the common case short:

```easy
$Tag = (+ "build-" 42)     # build-42
$Total = (+ "10" 1)        # 11 - both operands are numeric, so this is still arithmetic
```

> Prefer `||` whenever you mean concatenation regardless of what the values look like -
> `+` only falls back once something is genuinely non-numeric.

### Script Arguments

Everything after the script path belongs to the script:

```bash
easy Publish.easy --incremental
```

```easy
IF (hasarg "--incremental")
  print "Skipping the clean step."
END

print (|| "Called with " $EasyArgCount " argument(s): " $EasyArgs)
print (arg 0)     # "--incremental"; an index that is not there reads as ""
```

`HASARG` ignores case. `ARG` returns an empty string rather than failing when the index is out of
range, so an optional argument needs no guard around it.

`ARGVALUE <flag> [default]` reads the value that *follows* a named flag, which is the shape most
build scripts actually want:

```easy
easy Publish.easy --channel Steam
```

```easy
$Channel = (argvalue "--channel" "Steam")
```

A flag that is absent - or present with nothing after it - yields the default, so there is nothing
to guard.

`$1`, `$2`... read the arguments by position too, for a script written with another shell's habits: `$1` is `(arg 0)`, and an argument that was not passed is empty.

### Asking the User

* `PROMPT <message> [default]` - one line of free text
* `CHOOSE <message> <option> [option...]` - a numbered menu

```easy
$Name = (prompt "Release name?" "Nightly")

$Channel = (choose "Publish to which store?" "Steam" "Itch.io" "Mac App Store")
print (|| "Building for " $Channel)
```

```
Publish to which store?
  1) Steam
  2) Itch.io
  3) Mac App Store
Enter 1-3 or a name: 2
Building for Itch.io
```

`CHOOSE` accepts the index, the full name (case-insensitively) or any **unambiguous** prefix, and
asks again when it gets anything else. A prefix shared by two options is refused rather than
resolved to whichever was listed first.

The two differ deliberately in what they do when nobody is there to answer - a piped session, a CI
job, a redirected stdin:

| | End-of-input |
| --- | --- |
| `PROMPT` | Takes the default. An optional question should not stop an unattended run. |
| `CHOOSE` | **Fails**, naming the options. |

`CHOOSE` has no default on purpose. The question it exists for - which store is this build for -
has no safe guess, and quietly picking the first option is how a Steam build ends up uploaded to
Itch.io. Pair it with `ARGVALUE` to make the prompt the interactive fallback rather than the only
path:

```easy
# Asks when run by hand; silent when run as `easy Publish.easy --channel Steam`
$Channel = (?? (argvalue "--channel") (choose "Publish to which store?" "Steam" "Itch.io"))
```

Both are host-routed, so they follow a virtualized `ShellHost` into its own console like every
other built-in.

### File System Commands

* `MKDIR <path...>` - makes each folder and every parent it needs, so `-p` is accepted and changes nothing
* `REMOVE`/`RM <path...>` - deletes files, and folders with everything in them; `-r`, `-f` and `-rf` are accepted and change nothing. Something already gone is not an error, since the result is what was asked for. Answers TRUE when it deleted anything
* `CP <source...> <target>`, `MV <source...> <target>` - files or whole folders (`-r` is accepted and changes nothing). A target that is an existing folder receives the sources **inside** it, as `cp` and `mv` do everywhere; several sources need one. A source that does not exist is an error - it used to be a silent FALSE that let a script carry on as if the copy had happened. To merge a folder's contents into another, copy its contents: `cp build/* out`
* An option these do not know (`rm -x`) is refused rather than taken for a file name - `mkdir -p` used to make a folder called `-p`. A name that really starts with `-` can follow `--`
* `EXISTS <path>` - true for a file or a directory
* `JOINPATH <part> <part> [...]`, `RESOLVE <path>` - `JOINPATH` accepts either separator and joins with the host's own, so a virtual machine's prompt joins with its `/` even on Windows
* `REMOVEALL <folder> <pattern> [recursive]` - deletes every **file** matching a wildcard and
  answers with how many went, recursively unless told otherwise

```easy
# Strip XML documentation out of a publish folder, at any depth
$Removed = (removeall $PublishFolder "*.xml")
print (|| "Deleted " $Removed " XML file(s).")

# Only the top folder
removeall $PublishFolder "*.log" FALSE
```

Directories are never matched, so a pattern like `*` cannot quietly take a folder with it, and a
folder that does not exist deletes nothing rather than failing - it is already in the state the
caller asked for.

### Wildcards

An unquoted word with `*`, `?` or `[...]` in it, given to a program, becomes the list of paths it matches - the same pathname expansion every shell does:

```easy
cat pets/*                 # cat pets/cat.txt pets/dog.txt
ls docs/*/notes*.txt       # a pattern can sit in any segment of a path
wc -l chapter[1-3].md      # [abc], [a-z], and [!a-z] or [^a-z] for "not these"
echo "*"                   # quoted: a star, never a file list
```

* `*` matches any run of characters within one name, `?` exactly one, and `[...]` one of a set; none of them crosses a `/`.
* A name that starts with `.` is matched only by a pattern that starts with `.` too, so `*` leaves hidden files alone and `.*` asks for them.
* Matches are sorted (ordinally, so the order is the same on every machine), and the parts of the path you typed literally come back exactly as you typed them.
* A pattern that matches nothing is passed on unchanged, so `cat x*` has `cat` report the missing file in its own words, rather than running `cat` with no arguments to sit waiting on its input.

The rule for *when* a word expands is one sentence: **only an argument that is a list of files - to a program, a utility, or `rm`, `cp`, `mv` and `mkdir` - only in non-head position, and only unquoted.** It is the pipe rule with one more clause, and the extra clause is what keeps the rest of the language as it was. `*` is also the multiplication command, and `(* 2 3)` is still 6 - the `*` there is the head, and an operator is not a program. Arithmetic, comparisons, declarations, keywords, functions, .NET calls and the other built-ins (`print`, `removeall` and the rest) take their words verbatim, because their arguments are values rather than file lists: `removeall $Folder *.xml` means the pattern, as it always has, not whatever the working directory happens to hold. `rm *.log` deletes the logs - it used to look for a file called `*.log`, find none, and quietly do nothing. A `$variable` or a `(sub-expression)` is never expanded, because its value was not typed as a pattern; a word with a variable inside it expands by its literal part, so `ls $Out/*.dll` lists the DLLs. `RUN <program> <args...>`, `FOREACH`'s values and every stage of a pipeline expand too.

Expansion looks through the host's filesystem, so `easy` expands against the real disk and an embedded shell - a virtual machine's prompt - against its own.

### Utilities

A shell is mostly its utilities, and on Windows there are none: `echo`, `ls`, `cat` and `grep` are not programs there at all, and the `find` and `sort` on PATH are Windows' own, with other arguments and other answers. So `easy` carries the everyday ones itself. They are the same on every machine, need nothing installed, and work in the Native build too. They behave like programs - they stream as statements, are values as expressions, take part in pipes and redirections, take wildcards, set `$LAST_EXIT_CODE` and stop a script with a non-zero exit code - and take the options people actually type, in the usual grammar (`-rn` combined, `-n 5` or `-n5` or `--lines=5`, `--` to end the options). An option a utility does not know is an error that names it, never something silently ignored.

| Utility | Options | |
|---|---|---|
| `echo [text...]` | `-n` no newline, `-e` read `\n` `\t` `\\` | The words, one space apart |
| `pwd` | | The working directory |
| `dir [path...]` | cmd's `/s` (recursive), `/a` (hidden too), `/o:d` (by time), `/b` (accepted); or ls's options | `ls` under the name Windows people type |
| `ls [path...]` | `-a` hidden too, `-l` type/size/time, `-h` sizes as 1.2K, `-t` newest first, `-R` recursive, `-d` the folder itself, `-F` mark folders | One name per line, in name order |
| `cat [file...]` | `-n` number lines | No file, or `-`, reads the input |
| `head` / `tail [file...]` | `-n COUNT`, `-COUNT`, `-c BYTES`; `tail -n +FROM` | Ten lines by default; `tail -f` is refused, since a command that never ends would hold the shell |
| `grep PATTERN [file...]` | `-i -v -n -c -l -L -o -w -x -q -s -h -H`, `-r` (no file: the working directory), `-E` extended, `-P` Perl-style, `-F` plain text, `-e PATTERN` (repeatable), `-m N`, `-A`/`-B`/`-C N` context, `--include`/`--exclude`/`--exclude-dir GLOB` | Basic regular expressions by default, as in POSIX (`(` is a character, `\(` a group). Exit 0 matched, 1 nothing matched, 2 error. Files holding binary data report "Binary file ... matches" |
| `find [path...] [tests]` | `-name`/`-iname GLOB`, `-path`/`-ipath GLOB`, `-type f\|d`, `-maxdepth N`, `-mindepth N`, `-empty`, `-newer FILE`, `-not`/`!`, `-delete` | Tests combine with AND; `-o` and `-exec` are refused - loop with `FOREACH` instead. Links to folders are listed, not followed |
| `wc [file...]` | `-l -w -c -m` | `wc -l < file` is the bare number |
| `sort [file...]` | `-r`, `-n` numeric, `-V` versions (1.9 before 1.10), `-u`, `-f` ignore case, `-b`, `-k FIELD[,END]`, `-t SEP`, `-o FILE` | By character code, so the order is the same on every machine; stable |
| `uniq [file]` | `-c` count, `-d` repeated only, `-u` unrepeated only, `-i` | Folds neighbours: sort first |
| `diff FROM TO` | `-u` (the format always), `-U N`, `-q`, `-r` folders, `-N`, `-i`, `-w`, `-b` | Unified format. Exit 0 same, 1 different, 2 error |
| `touch file...` | `-c` do not create | Makes empty files, or marks existing ones as changed now |
| `tee [file...]` | `-a` append | The input to each file and on |
| `basename PATH [SUFFIX]`, `dirname PATH` | | The last part of a path, and the rest |
| `which NAME...` | `-a` | What a name runs: an easy command, an easy utility, or the program and its path |
| `env` | | Every environment variable, sorted |
| `sleep SECONDS` | `2m`, `1.5h` | Waits |
| `json [PATH] [file]` | `-c` one line, `--keys`, `--length` | The value at PATH - `.name`, `.items[0].id`, `.items[].name` (one line per element), `.["odd key"]`, `.` - from the file or the input. Text prints bare, so `$id = (json .id reply.json)` is the id; everything else prints as JSON. Exit 1 when the path leads nowhere, 2 when it is not JSON |
| `csv FILE [COLUMN...]` | `-d SEP` (`tab` for TSV), `--header`, `--json` | The rows (`-` for the input) with quoted fields handled; columns by header name or number from 1; output is CSV without the header, so it pipes into `sort`, `uniq` and `wc`, or with `--json` an array of objects for `json` |
| `unzip ARCHIVE` | `-d FOLDER`, `-l` list | Extracts, replacing what is there. `zip <path> <archive.zip>` is the other half |

A web download or a web API is `curl`, which Windows 10 and later, macOS and nearly every Linux ship: `curl -sSfL -o data.zip https://...`, then `curl -s https://api.example.com/items | json .items[0].name`.

`print` is the language's own: one argument prints as it is, several print as a format string and its values when the first has a `{0}` in it - `print "{0} of {1}" $Done $Total` - and otherwise the words joined by spaces, as `echo` does.

**Precedence.** A utility wins over a program of the same name, so `find . -name "*.cs"` means this `find` on every machine. `RUN find ...` reaches the program, and so does the name written with its extension or path (`find.exe`). `which find` says which is which.

**Hosts.** The utilities work on the real disk, so they belong to `easy` and to any host built on `ShellHost.Default`. A host constructed any other way - a virtual machine with programs of its own, a sandbox - carries none unless it asks, by setting `ShellHost.Utilities` to `ShellUtilities.Standard` or to a set it builds with `With` and `Without`.

### Text and encodings

* Scripts are read as UTF-8, and files the utilities and redirections write are UTF-8 without a byte-order mark.
* On Windows, `easy` switches its console to UTF-8 (code page 65001) for as long as it runs and restores the previous code pages when it exits. That fixes what `easy` prints - `print "héllo"` used to reach the screen as `h?llo`, and a pipe got the same - and what the programs it starts print, since a program writes in its console's code page.
* A program's output is decoded a line at a time: as UTF-8 when the line is valid UTF-8, which is what git, node, Rust and Go programs, and .NET programs under a UTF-8 console write, and otherwise in the console's legacy code page, which is what an older Windows tool writes. Either way comes out right, without a setting.
* A program that reads its input in its own encoding reads what `easy` pipes into it as UTF-8.

### Control Flow

#### IF / ELSEIF / ELSE / END

```easy
INTVAR X 10

IF (>= $X 10)
  STRINGVAR Msg "X is at least 10"
ELSEIF (== $X 9)
  STRINGVAR Msg "X is 9"
ELSE
  STRINGVAR Msg "X is something else"
END
```

#### WHILE / END

```easy
INTVAR I 0

WHILE (< $I 3)
  System.Console.WriteLine (System.String.Format "I={0}" $I)
  $I = (+ $I 1)
END
```

#### FOREACH / END

`FOREACH $Item <value...>` runs the body once for each item. Every line of every value is an item, so the output of a command iterates line by line; an unquoted wildcard is the files it matches; a .NET collection handle is its elements; several values are several lists, one after another. Empty lines are skipped.

```easy
FOREACH $File *.csproj
  dotnet build $File
END

FOREACH $Config Debug Release
  dotnet publish -c $Config
END

FOREACH $Branch (git branch --format "%(refname:short)")
  print (|| "branch: " $Branch)
END

FOREACH $Name (json '.items[].name' reply.json)
  print $Name
END
```

The items are gathered before the body runs, so a body that deletes the files it loops over does not change the loop, and the variable is bound afresh to each item, whatever it held before.

#### TRY / CATCH / END

```easy
TRY
  dotnet test
CATCH $Why
  print (|| "tests failed: " $Why)
END
```

A failure in the body - a program's non-zero exit code, a missing file, a failed `ASSERT`, a timeout - stops the body and runs the `CATCH` block with the message in the named variable, or in `$EasyError` when `CATCH` names none. Without a `CATCH` block the failure is simply ignored. `EXIT` and `RETURN` are not failures and pass straight through. For one command, `||` is shorter: `dotnet test || print "tests failed"`.

### Functions

Functions are named blocks with global variable access. They do not take arguments; “return values” are done by setting variables.

#### Define a function

```easy
FUNC WriteGreeting
  System.Console.WriteLine "Hello from a function"
END
```

#### Call a function

```easy
CALL WriteGreeting
```

### Calling .NET

#### Static members (fully qualified)

```easy
System.Console.WriteLine "Hello"
STRINGVAR S (System.String.Format "X={0}" 42)
```

Static property/field access (no arguments):

```easy
HANDLEVAR Now (System.DateTime.Now)
```

#### Instance members as command names

A fully-qualified name may also be an *instance* member. The first argument is the instance it
runs on, so the syntax stays head first:

```easy
HANDLEVAR Now (System.DateTime.Now)

# Same as $Now.AddDays(15)
HANDLEVAR Later (System.DateTime.AddDays $Now 15)

# Instance properties work the same way: $Now.Year
INTVAR ThisYear (System.DateTime.Year $Now)

# The target does not have to be a handle - anything convertible works
STRINGVAR Shout (System.String.ToUpper "hello")
```

Resolution order for `Type.Member <args...>`:

1. static field
2. static property (no arguments)
3. static method whose overload accepts all the arguments
4. instance member, using the **first** argument as the target

So a static member always wins when one fits; the instance form is what happens next rather
than something you have to ask for.

#### Instance calls via HANDLE

`CALL <handle> <method> [args...]` names the method separately, which is handy when the method
name itself comes from a variable, or when the type name is long:

```easy
HANDLEVAR Now (System.DateTime.Now)
STRINGVAR Stamp (CALL $Now ToString)
System.Console.WriteLine $Stamp
```

#### Overload matching

Overloads are matched by argument count and conversion fit. Optional parameters may be omitted,
and `params` arrays are filled from the remaining arguments:

```easy
print (System.String.Format "{0}-{1}-{2}-{3}" 1 2 3 4)   # params object[]
```

## Publish

### Prerequisites

* .NET SDK (recommended: .NET 8+)
* Powershell 7 (for first build)
* Alternatively, EasyShell binary
* Alternatively, build directly with `dotnet`

### Testing

```bash
dotnet test
```

`EasyShell.Tests` is an xUnit project covering the parser and tokenizer, value and variable
semantics, every built-in command and alias, control flow including `EXIT` and `RETURN`, the
reflection binder, external process execution (capture, foreground, exit codes and the wall-clock
timeout) and the interactive prompt loop. It has no dependencies of its own beyond the test runner,
and it runs in well under a minute.

`Scenarios/` is the other half: what people and agents actually do in a shell, written as they would type it and checked against what they would see - stdout and stderr apart, and the exit code `easy` would return (`Infrastructure/Shell.cs`). Getting around and managing files (names with spaces and non-ASCII letters, drive letters and UNC paths on Windows), reading and searching text, pipes and redirection of both streams, environment variables, git and dotnet, a program with spaces in its path, long output, a program that waits for input or never ends, archives, a download and a JSON web API (from a server on the loopback address the test starts - never the internet), CSV, scripts with functions, loops, error handling and arguments, and Unicode. `CliScenarios` starts the `easy` the solution built as a separate process and reads its streams as strict UTF-8, which is the only way to test `-c`, exit codes and the Windows console. A scenario that needs `git` or `curl` returns early on a machine without it.

Two things about it are worth knowing before adding to it:

* **Tests do not run in parallel**, deliberately. A shell is made of process-global state -
  `Console.In`/`Console.Out`, the working directory, `PATH`, the script-argument table - and the
  tests borrow all of it. See `AssemblyInfo.cs`.
* **External programs are written by the tests themselves** (`Infrastructure/ProgramProbe.cs`),
  as `sh` scripts on Unix and `.cmd` on Windows, in a temporary folder placed on `PATH`. Borrowing
  a system program instead would make the tests depend on what happens to be installed.

The publish scripts run the tests before publishing. Pass `--skip-tests` to skip that.

### Build

Use `pwsh` from the `BuildScripts` folder:

```powershell
pwsh ./BuildEasyShell.ps1
```

Or using `easy` itself:

```easy
easy ./BuildEasyShell.easy
```

Or using `dotnet`:

```easy
dotnet run -- ./BuildScripts/BuildEasyShell.easy
```

Each of these builds the Full `easy`; see [Two builds](#two-builds-full-and-native) for the Native one.

### Two builds: Full and Native

`easy` comes in two builds, made from the same source and running the same language:

| | Full | Native |
|---|---|---|
| What it is | Self-contained .NET on the JIT, the distribution as it always was | One NativeAOT executable |
| How scripts call .NET | By reflection: any type a script names, any assembly `LOADASSEMBLY` loads | Through the curated **Standard** library its source generator bound at compile time: 25 types (strings, numbers, dates, regular expressions, paths, files, directories, environment, archives) |
| A type outside that | Works | Does not exist: the name goes to the program path, so it is "command not found" |
| `LOADASSEMBLY` | Loads | Refused: the surface was fixed when the program was built |
| Size on win-x64 | 77.6 MB in 192 files | 5.2 MB, one file |
| Who ships it | The EasyShell distribution, for build automation where reaching any type is the point, and Divooka Compute: Parcel NExT's `BuildDivooka.ps1` publishes this build (it passes no `EasyShellBuild`), and Divooka Assistant relies on its `LOADASSEMBLY` | The Elder Machine, where a fixed surface is the point. Divooka Compute decided on it in round 5, but its build does not publish it today |
| Package | `Utility_EasyShell_<rid>_v<version>_B<date>.zip` | `Utility_EasyShellNative_<rid>_v<version>_B<date>.zip` |
| Published to | `<build-root>/Publish/Utilities/EasyShell/Current` | `<build-root>/Publish/Utilities/EasyShellNative/Current` |

Both build scripts take the build's name, Full by default:

```powershell
pwsh ./BuildEasyShell.ps1 -Build Native
```

```bash
easy ./BuildEasyShell.easy --build Native
```

Or with `dotnet`, where `EasyShellBuild` is the switch:

```bash
dotnet publish EasyShell.Cli -c Release -r win-x64 -p:EasyShellBuild=Native
```

The Native build treats every trim and AOT warning as an error, because each one would be a script call that fails at run time. It needs the platform's C/C++ linker: on Windows, Visual Studio's C++ build tools. (Visual Studio 18's `vcvarsall.bat` runs `vswhere.exe` by bare name, so the build scripts put the Visual Studio installer folder on PATH when it is not; a plain `dotnet publish` without it fails to link with MSB3073.) `easy --build` says which build a binary is.

`BuildScripts/VerifyNative.ps1` is the check that a Native build is right. It publishes both builds from a clean intermediate folder, requires the Native publish to report no warnings at all, runs every script in `Examples/` with each build and requires a zero exit code and identical output from both, and checks the one intended difference - a type outside the Standard library (`System.Uri`) works in Full and does not exist in Native, and `LOADASSEMBLY` is refused. Run it after changing the binder, the libraries or the generator:

```powershell
pwsh ./BuildScripts/VerifyNative.ps1
```

Expected folder structure:

```txt
<build-root>/
├─ External/
│  └─ EasyShell/
│     ├─ BuildScripts/
│     │  ├─ BuildEasyShell.easy
│     │  └─ BuildEasyShell.ps1
│     ├─ EasyShell/              # the library - engine, parser, runtime, process invocation
│     │  └─ EasyShell.csproj
│     ├─ EasyShell.Generators/   # the binding generator for curated libraries
│     │  └─ EasyShell.Generators.csproj
│     ├─ EasyShell.Cli/          # the `easy` executable
│     │  └─ EasyShell.Cli.csproj
│     ├─ EasyShell.Tests/        # the unit tests
│     │  └─ EasyShell.Tests.csproj
│     ├─ Examples/
│     └─ EasyShell.sln
├─ Publish/
│  ├─ Utilities/
│  │  └─ EasyShell/
│  │     └─ Current/
│  └─ Packages/
```

The build scripts live directly under `External/EasyShell/BuildScripts`.

It uses:

```powershell
$BuildRoot = (Get-Item -LiteralPath $PSScriptRoot).Parent.Parent.Parent.FullName
```

So `BuildScripts` must be three levels below `<repo-root>`:

```txt
<build-root>/External/EasyShell/BuildScripts
```

The script publishes `External/EasyShell/EasyShell.Cli` into:

```txt
<build-root>/Publish/Utilities/EasyShell/Current         # Full
<build-root>/Publish/Utilities/EasyShellNative/Current   # Native
```

Then creates a package in:

```txt
<build-root>/Publish/Packages
```

## Changelog

* v0.1.0: Initial setup.
* v0.1.1 (Unreleased):
  * Script arguments: `HASARG`, `ARG`, `$EasyArgs`, `$EasyArgCount`
  * `REMOVEALL <folder> <pattern> [recursive]` for deleting files by wildcard
  * String concatenation: `||` / `CONCAT` / `APPEND`, and `+` when an operand is not a number
  * Instance members as command names: `System.DateTime.AddDays $Now 15`
  * Overload matching honors optional parameters and `params` arrays
  * Errors from .NET calls report the script line, and report what the callee complained about
  * `#` inside a quoted string is no longer treated as a comment

* v0.2.0 (Unreleased):
  * Split into a library (`EasyShell/`) and the `easy` CLI (`EasyShell.Cli/`), so other projects
    can join the solution and so hosts can reference the engine without pulling in an executable
  * `ProcessInvoker.RunForeground` and `$EasyInteractive`: at an interactive prompt, a
    statement-context external program inherits stdin/stdout/stderr instead of being captured
    through pipes. Without it `python` and `pwsh` see a non-tty, skip their REPL and exit
    immediately, and `vim` hangs on `/dev/tty`. Scripts are unchanged - a closed stdin is exactly
    what keeps a prompting tool from blocking CI - and expression context always captures
  * `RUN <program> [args...]` runs a program even when a built-in or alias shadows its name
  * `TerminalState` snapshots and restores the tty around every foreground child, so a program
    that dies without unwinding cannot leave the prompt in raw mode
  * Dotted names are resolved against PATH before being treated as .NET calls, so `vim.tiny`,
    `python3.12`, `node.exe` and every Windows `.cmd`/`.bat` are reachable at all
  * The REPL loop moved into the library as `EasyShell.Interactive.EasyShellRepl` and takes
    `ReplOptions`, so a host supplies only its banner, prompt and built-ins

* v0.3.0 (Unreleased):
  * `EasyShell.Hosting`: the virtualization seam. A `Runtime` now carries a `ShellHost` -
    console, filesystem, process runner, environment - defaulting to the real machine with
    behavior unchanged. A host that substitutes all four (a virtual machine whose filesystem is
    a portable image, whose processes are a virtual process table, whose console is a tty) gets
    the entire language and REPL inside its world: same parser, same semantics, zero drift
  * The machine-touching aliases (cd, cwd, resolve, exists, setenv, getenv, hasarg, arg, mkdir,
    remove/rm, removeall, cp, mv, print, rpl, regrpl) became host-routed built-ins; only pure or
    deliberately host-only targets (joinpath, format, sqrt, getdate, zip) remain reflection
    aliases. Behavior on the default host is unchanged and pinned by the alias tests
  * `ShellHost.CanInvokeQualified`: reflection policy. Direct .NET invocation is EasyShell's
    superpower on the host and its biggest escape hatch in a sandbox; a virtualizing host can
    refuse or allowlist fully-qualified names, and refusals read as ordinary script errors
  * Script arguments (`HASARG`/`ARG`) are per-Runtime, so embedded sessions cannot see each
    other's flags
  * **Both** reflection paths are gated. `CALL <receiver> <member>` reached
    `ReflectionInvoker.InvokeInstance` without consulting the policy, so `CALL "" GetType`
    walked String -> Type -> Assembly -> `GetType("System.IO.File")` -> `Invoke` and escaped a
    sandbox that correctly refused the same call written as `System.IO.File.WriteAllText ...`.
    Instance calls are now gated on the concrete receiver type plus member name
  * Separator normalization moved onto `IShellFileSystem.NormalizeSeparators`. The file
    built-ins folded '/' onto `Path.DirectorySeparatorChar`, which is right for the real machine
    and wrong for a virtual filesystem with its own convention: on Windows a pocket path
    `/home/x` became `\home\x` and silently matched nothing. The default host keeps the old
    behavior; a virtual host returns the path unchanged
  * **Tab completion at the `easy` prompt.** The line editor and its completion plumbing already
    existed, and were used only by PocketOS - the CLI never implemented `IShellLineInput`, so the
    REPL read whole lines and Tab reached the line discipline and inserted a tab character.
    `HostConsole` now delivers keys, and `ShellCompletionSource` offers built-in commands, the
    session's variables, programs on PATH, and files and folders around the working directory.
    `IShellLineInput.IsInteractive` keeps a piped session on the whole-line path
  * **Compound assignment**: `$a -= 1` and `-= $a 1`, for every arithmetic operator. `-=` was not
    a token, so `-= $a 1` ran as `-` applied to `=`, `$a` and `1` - a statement that computed a
    number, discarded it, and left `$a` alone, which made a countdown loop run forever in silence
  * **Arithmetic refuses a non-numeric operand** instead of coercing it to 0, so a typo or an
    unset variable is reported rather than quietly contributing a zero. `+` still concatenates
  * **cmd.exe `/c` quoting.** A `.bat`/`.cmd` invoked with an argument containing a space failed
    on Windows whenever the script's own path also contained one - cmd preserves quotes only when
    there are exactly two on the line and otherwise strips the outermost pair, so the command line
    came apart and the caller saw "exited with code 1" with no output. The line is now built
    explicitly under `/S`
  * The "takes a single value" diagnostic no longer suggests re-wrapping an expression that is
    already parenthesized; it names the leftover words instead, and calls out a trailing `:`
  * **Asking the user**: `PROMPT <message> [default]` and `CHOOSE <message> <option...>`, plus
    `ARGVALUE <flag> [default]` for the value after a named flag. Both prompts are host-routed, so
    they work inside a virtualized host. `CHOOSE` deliberately has no default and fails on
    end-of-input rather than picking the first option - a publish script that guesses which store
    it is building for is worse than one that stops
  * **Wildcards**: `*`, `?` and `[...]` in an unquoted program argument expand to the matching paths, sorted, through the host's filesystem - so `cat pets/*` works at `easy`'s prompt and inside a virtual machine alike, where it used to hand `cat` the literal `pets/*`. Only program arguments expand: `(* 2 3)`, `removeall $dir *.xml` and every other language command see their words exactly as before. Hidden names need a pattern starting with `.`, and a pattern that matches nothing is passed on as typed, as in POSIX
  * **Two builds, Full and Native.** The Full build is the distribution as it was; the Native build is the NativeAOT `easy` meant for The Elder Machine (and decided on for Divooka Compute, whose build still publishes Full - see [Two builds](#two-builds-full-and-native)), chosen with `-Build Native` / `--build Native` / `-p:EasyShellBuild=Native`, packaged as `Utility_EasyShellNative_...`, published with trim and AOT warnings as errors, and checked against the Full build by `BuildScripts/VerifyNative.ps1`. `easy --build` says which one is running. See [Two builds](#two-builds-full-and-native)
  * **`joinpath` and `getdate` belong to the host.** They were aliases onto `CommonUtilities.JoinPath` and `System.DateTime.Now`, so inside a virtual machine `joinpath` joined with the real machine's separator (a backslash on Windows) and `getdate` read the real machine's clock. They are host-routed built-ins now: `joinpath` joins through `IShellFileSystem.Join` (`Path.Join` on the default host, so nothing changes there) and `getdate` reads `ShellHost.Clock` (`TimeProvider.System` by default). The Computation library lost `CommonUtilities` and `DateTime.Now`/`UtcNow`/`Today` accordingly, so it holds nothing of the machine it runs on; HostMachine binds all of `DateTime`, so Standard is unchanged
  * An alias whose target the host's library does not bind is not a command: on a Computation host `zip` is whatever program answers to it, or "command not found"
  * The prompt is `easy>`, and the help text says `easy <script.easy>`: the program, the language and the extension are all `easy`
  * `easy`'s own options are read only before the script path, so `easy Build.easy --build Native` passes `--build` to the script
  * **NativeAOT.** A script's .NET calls go through its host's `ShellHost.Library`: the whole runtime by reflection where that works, or a curated library whose members `EasyShell.Generators` bound at compile time. A NativeAOT `easy` used to build with nine trim warnings and then fail every .NET call at run time, because the trimmer kept nothing a script names only by string; it now publishes with none and calls the Standard library (Computation and HostMachine, 25 types). The binder's rules are shared by both libraries and a parity test holds them to the same results; under the JIT nothing changes. See [Docs/NativeAOT.md](Docs/NativeAOT.md)

* v0.4.0 (Unreleased): a shell people and agents can do everyday work in, on Windows first
  * **`easy -c "<commands>"`** runs one command line from the working directory, with the exit code a caller can act on: the failed program's own (`git`'s 128, `grep`'s 1), 127 for a name that is not a command, 124 for a timeout, 126 for a program that could not start
  * **Utilities built in**: `echo`, `pwd`, `ls`, `cat`, `head`, `tail`, `grep`, `find`, `wc`, `sort`, `uniq`, `diff`, `touch`, `tee`, `basename`, `dirname`, `which`, `env`, `sleep`, `json`, `csv` and `unzip`, the same on every machine and in the Native build. On Windows `echo`, `ls` and `cat` were "command not found" unless Git happened to be on PATH, and `find` and `sort` were Windows' own. They win over a program of the same name; `RUN` reaches the program. A host other than `ShellHost.Default` carries none unless it asks (`ShellHost.Utilities`), so a virtual machine keeps its own programs
  * **`&&`, `||` and `;`**: `cd src && dotnet build || print "failed"` and `mkdir out; cd out` - `cd x && ls` used to hand `&&` and `ls` to `cd` as arguments and ignore them
  * **Redirection of the error stream**: `2>`, `2>>`, `2>&1`, `&>`, `>&2`, and `/dev/null` and `NUL` as the bin on every platform. `cmd 2>&1` used to send stdout to a file called `&1`. A program's stderr stays on stderr when it streams, where it used to be mixed into stdout
  * **A pipeline delivers its output before it reports a failure**, so `git log 2>&1` that fails still shows why, and fails as a whole if any stage failed
  * **`FOREACH $Item <values...> ... END`** over lines of output, wildcard matches, words and collections, and **`TRY ... CATCH [$Name] ... END`**
  * **Quoting**: `'single quotes'`, literal; quoted and unquoted parts that touch make one word (`--format="%h %s"`); `=` and `!` inside a word stay in it, where `git log --format=%H` used to reach git as three arguments; `"\\server\share"` keeps its UNC prefix and `cd "C:\Program Files\"` its closing quote
  * **Variables in words and the environment**: `$HOME/x`, `${Name}.zip`, `$env:APPDATA`, `$PATH`, `$1`, `$?`, `~/x`, `$(command)` and `export NAME=value`. An unquoted `$HOME/projects` used to be taken literally, and `$PATH` was an undefined variable
  * **Program arguments are passed as typed**: `1.10`, `007` and `yes` used to reach a program as `1.1`, `7` and `TRUE`
  * **`mkdir -p`, `rm -rf`, `cp -r` and `mv` as their Unix namesakes**: several paths, wildcards, the usual options, and into an existing folder. `mkdir -p x` used to make a folder called `-p`, `rm -rf x` and `rm *.log` deleted nothing, and `cp` of a missing file was a silent FALSE; an unknown option and a missing source are errors now. **Behaviour change**: `cp folder existing-folder` and `mv folder existing-folder` put the folder *inside* the existing one, where they used to merge into it or replace it; `cp folder/* existing-folder` merges
  * **`print a b c`** joins its words when the first has no `{0}` placeholder, where it used to print `a` alone
  * **A name that is not a command says so** - `'echo' is not a command` - instead of the operating system's "cannot find the file specified" about a working directory; a failed built-in reports its line instead of a stack trace
  * **UTF-8 on Windows**: `easy` switches its console to UTF-8 while it runs and restores it after, and decodes each line a program prints as UTF-8 when it is UTF-8 and in the legacy code page otherwise. `print "héllo"` printed `h?llo`, and `git log` with an accented author was mangled
  * A `.cmd` or `.bat` gets arguments containing `=`, `,` or `;` quoted, so a batch file's `%1` is the whole argument
  * `ls -t`, `dir` (ls with cmd's /s, /a, /b and /o:d), `cd` with no argument (home), and Tab completion of the utilities
  * `$EasyNewline` and `$EasyTab`, since a double-quoted string takes no `\n` (it would break `"C:\new"`)
  * An array or list handle prints its elements one per line, where it printed `System.String[]`; `LOADASSEMBLY` as a statement prints nothing (its value is still the name), and a dotted name that resolves to nothing says it did not resolve as a .NET member rather than "cannot find the file"
  * A program started from a process that has a console shares that console, so it writes in the UTF-8 code page `easy` set: `cmd /c echo 中` printed `?`, because every captured child got a new console of its own on the OEM code page
  * `Scenarios/` in the tests, and `CliScenarios`, which run the real `easy`: see [Testing](#testing)

## License

MIT

## Contributing

1. Fork / branch
2. Add tests for new language features
3. Keep scripts in `Examples/` small and focused
4. Open a PR with a short description of behavior changes

## See Also

* [Methodox Tutorials on EasyShell (YouTube)](https://www.youtube.com/playlist?list=PLZFRaSxvnUEdnlB1-spH2cDQ-Paq3P3gZ)
* [Visual Studio Code syntax highlight extension](https://marketplace.visualstudio.com/items?itemName=Methodox.easyshell)