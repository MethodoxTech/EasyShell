using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EasyShell
{
    /// <summary>
    /// Two ways to run an external program, because a build tool and a shell want opposite things.
    ///
    /// <para><b>Captured</b> (<see cref="RunOnce"/>, <see cref="Run"/>, <see cref="RunStreaming"/>,
    /// <see cref="RunAsync"/>): stdout and stderr come back through pipes and stdin is closed
    /// immediately. This is what a script needs - the text becomes a value, and a tool that decides
    /// to prompt sees EOF and moves on instead of blocking a CI job forever.</para>
    ///
    /// <para><b>Foreground</b> (<see cref="RunForeground"/>): the child inherits our stdin, stdout
    /// and stderr untouched. This is what a shell needs, and the two are not interchangeable.
    /// Through pipes, <c>isatty(0)</c> is false, so `python` and `pwsh` skip their REPL, read the
    /// closed pipe, see EOF and exit before a character can be typed; `vim` refuses to drive a pipe,
    /// falls back to opening <c>/dev/tty</c> and hangs; and line-at-a-time reassembly destroys
    /// cursor addressing even for a program that survived that. Inheriting the descriptors gives
    /// the child a real terminal, which is the only thing any of them will accept.</para>
    ///
    /// <para><see cref="Executor"/> picks between them: expression context always captures, because
    /// the caller wants the text; statement context runs in the foreground when the runtime is in
    /// interactive mode (see <see cref="Executor.InteractiveVariable"/>), and captures otherwise.</para>
    /// </summary>
    public static class ProcessInvoker
    {
        #region Subtypes
        public enum ProcessStream { StdOut, StdErr }
        public readonly record struct ProcessOutput(ProcessStream Stream, string Line);
        public readonly record struct ProcessResult(int ExitCode, string StdOut, string StdErr)
        {
            /// <summary>Both streams in the order their lines arrived, for `2>&1`; null from a runner that does not keep it, when stdout followed by stderr is the best that can be done.</summary>
            public string? Interleaved { get; init; }

            /// <summary>
            /// Shell-ish: prefer stdout, but surface stderr when stdout produced nothing.
            /// </summary>
            public string BestText
            {
                get
                {
                    string outText = StdOut.TrimEnd();
                    if (string.IsNullOrEmpty(outText) && !string.IsNullOrWhiteSpace(StdErr))
                        return StdErr.TrimEnd();
                    return outText;
                }
            }
        }
        #endregion

        #region Configurations
        /// <summary>
        /// How long to keep draining stdout/stderr after the child process has already exited.
        ///
        /// This bound is the whole point: a grandchild process that inherited our pipe handles
        /// (for example the persistent MSBuild nodes that Godot's `dotnet build` leaves behind)
        /// keeps the pipe open long after the child is gone. `Process.WaitForExit()` with no
        /// argument waits for the pipes to reach EOF as well as for the process, so in that
        /// situation it blocks forever and the build looks "stuck". We wait for the process
        /// itself, then give the readers only this long to drain whatever is still buffered.
        /// </summary>
        public static TimeSpan StreamDrainGrace { get; set; } = TimeSpan.FromSeconds(10);
        /// <summary>
        /// Slice length used when waiting for a process with no overall timeout. See
        /// <see cref="WaitForProcessExit"/> for why we never wait "infinitely" in one call.
        /// </summary>
        private const int ProcessPollIntervalMilliseconds = 250;
        #endregion

        #region Methods
        public static ProcessResult RunOnce(string exe, List<string> args)
            => RunStreaming(exe, args, onLine: null);
        public static string Run(string exe, List<string> args)
           => RunStreaming(exe, args, onLine: null).BestText;
        /// <param name="onLine">Optional streaming hook. Callers can ignore it, or pass Console.WriteLine / logger / UI appender.</param>
        /// <param name="timeout">Optional wall-clock limit. When it elapses the whole process tree is killed and a TimeoutException is raised.</param>
        public static ProcessResult RunStreaming(string exe, List<string> args, Action<string>? onLine, TimeSpan? timeout = null)
            => RunStreaming(exe, args, onLine, onLine, timeout);
        /// <summary>The same, with the two streams kept apart: <paramref name="onOutput"/> gets stdout lines and <paramref name="onError"/> stderr lines, so a shell can show a program's errors on its own stderr rather than mixed into what it prints.</summary>
        public static ProcessResult RunStreaming(string exe, List<string> args, Action<string>? onOutput, Action<string>? onError, TimeSpan? timeout)
        {
            ProcessStartInfo psi = new()
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Redirect stdin and close it immediately (below). Without this the child inherits
                // our console: any tool that decides to read stdin - a prompt, a "press any key",
                // an interactive fallback - blocks forever instead of seeing EOF and moving on.
                // When the child is SUPPOSED to read the console, use RunForeground instead.
                RedirectStandardInput = true,
                CreateNoWindow = CreateNoWindow
            };
            SetProgram(psi, exe, args);

            StringBuilder stdout = new();
            StringBuilder stderr = new();
            StringBuilder both = new();

            // Completed when the respective pipe reports EOF (a null Data payload).
            TaskCompletionSource outDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource errDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

            using Process p = new() { StartInfo = psi, EnableRaisingEvents = true };

            // Line handlers, fed by PumpLines once the process has started; null is end-of-stream.
            Action<string?> onStdout = data =>
            {
                if (data is null)
                {
                    outDone.TrySetResult();
                    return;
                }
                lock (stdout)
                    stdout.AppendLine(data);
                lock (both) both.AppendLine(data);
                onOutput?.Invoke(data);
            };
            Action<string?> onStderr = data =>
            {
                if (data is null)
                {
                    errDone.TrySetResult();
                    return;
                }
                lock (stderr)
                    stderr.AppendLine(data);
                lock (both) both.AppendLine(data);
                onError?.Invoke(data);
            };

            if (!p.Start())
                throw new InvalidOperationException($"Failed to start process: {exe}");

            // Hand the child an already-closed stdin so it reads EOF rather than blocking.
            try { p.StandardInput.Close(); } catch { /* best-effort */ }

            Task stdoutPump = PumpLines(p.StandardOutput.BaseStream, onStdout);
            Task stderrPump = PumpLines(p.StandardError.BaseStream, onStderr);

            // Wait for the PROCESS ONLY; draining the pipes is bounded separately below.
            if (!WaitForProcessExit(p, timeout))
            {
                TryKillTree(p);
                throw new TimeoutException($"Process did not finish within {timeout!.Value.TotalSeconds:0} seconds and was terminated: {exe}");
            }

            // Bounded drain: collect whatever is still buffered, then move on regardless.
            Task.WaitAll([outDone.Task, errDone.Task], StreamDrainGrace);

            // Best-effort: stop async reads (prevents rare hangs if readers lag).
            try { p.CancelOutputRead(); } catch { }
            try { p.CancelErrorRead(); } catch { }

            lock (stdout)
                lock (stderr)
                    lock (both)
                        return new ProcessResult(p.ExitCode, stdout.ToString(), stderr.ToString()) { Interleaved = both.ToString() };
        }
        /// <summary>
        /// Run a program with its standard input supplied as text - one stage of a pipeline.
        ///
        /// The difference from <see cref="RunStreaming"/> is the one that matters for a pipe:
        /// stdin is written and then closed, rather than closed immediately. Writing happens on a
        /// background task because a child that never drains its input (`head -n 1` on a large
        /// feed) would otherwise fill the pipe buffer and deadlock the writer against a reader
        /// that has already stopped reading - and a broken pipe there is normal, not an error.
        /// </summary>
        public static ProcessResult RunPiped(string exe, List<string> args, string? standardInput, TimeSpan? timeout = null)
        {
            ProcessStartInfo psi = new()
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = CreateNoWindow
            };
            SetProgram(psi, exe, args);

            StringBuilder stdout = new();
            StringBuilder stderr = new();
            StringBuilder both = new();
            TaskCompletionSource outDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource errDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

            using Process p = new() { StartInfo = psi, EnableRaisingEvents = true };

            Action<string?> onStdout = data =>
            {
                if (data is null) { outDone.TrySetResult(); return; }
                lock (stdout) stdout.AppendLine(data);
                lock (both) both.AppendLine(data);
            };
            Action<string?> onStderr = data =>
            {
                if (data is null) { errDone.TrySetResult(); return; }
                lock (stderr) stderr.AppendLine(data);
                lock (both) both.AppendLine(data);
            };

            if (!p.Start())
                throw new InvalidOperationException($"Failed to start process: {exe}");

            Task feeding = Task.Run(() =>
            {
                try
                {
                    if (!string.IsNullOrEmpty(standardInput))
                        p.StandardInput.Write(standardInput);
                }
                catch (IOException) { /* the child stopped reading: SIGPIPE, and that is fine */ }
                finally
                {
                    try { p.StandardInput.Close(); } catch { }
                }
            });

            Task stdoutPump = PumpLines(p.StandardOutput.BaseStream, onStdout);
            Task stderrPump = PumpLines(p.StandardError.BaseStream, onStderr);

            if (!WaitForProcessExit(p, timeout))
            {
                TryKillTree(p);
                throw new TimeoutException($"Process did not finish within {timeout!.Value.TotalSeconds:0} seconds and was terminated: {exe}");
            }

            Task.WaitAll([outDone.Task, errDone.Task], StreamDrainGrace);
            feeding.Wait(StreamDrainGrace);

            try { p.CancelOutputRead(); } catch { }
            try { p.CancelErrorRead(); } catch { }

            lock (stdout)
                lock (stderr)
                    lock (both)
                        return new ProcessResult(p.ExitCode, stdout.ToString(), stderr.ToString()) { Interleaved = both.ToString() };
        }

        /// <summary>
        /// Run a program as a foreground job: no redirection at all, so the child inherits this
        /// process's stdin, stdout and stderr and is talking to whatever terminal we are.
        ///
        /// Nothing is captured, because there is nothing to capture - the child writes to the
        /// terminal directly, cursor motions and all. The call blocks for as long as the program
        /// runs, which is the behaviour a standalone `vim` or `nano` line has in bash or pwsh: the
        /// session belongs to the child until the user quits it, and only then does the next line
        /// of script run. The return value is the exit code.
        ///
        /// Not supported, and deliberately so: job control. There is no Ctrl+Z, no background `&`
        /// and no `fg` - a foreground job here runs to completion.
        /// </summary>
        /// <param name="timeout">Optional wall-clock limit. On expiry the process tree is killed
        /// and a TimeoutException is raised, exactly as in <see cref="RunStreaming"/>.</param>
        public static int RunForeground(string exe, List<string> args, TimeSpan? timeout = null)
        {
            ProcessStartInfo psi = new()
            {
                // No Redirect* at all: that single omission is what makes the child interactive.
                UseShellExecute = false,
            };
            SetProgram(psi, exe, args);

            // While the child owns the foreground, Ctrl+C is addressed to it. On Unix the tty
            // signals the whole foreground process group, so without this the shell would exit
            // alongside every program its user interrupts.
            ConsoleCancelEventHandler ignoreCtrlC = (_, e) => e.Cancel = true;
            Console.CancelKeyPress += ignoreCtrlC;

            // Snapshot the terminal before handing it over, so a program that dies without
            // unwinding cannot leave the prompt in raw mode. See TerminalState.
            TerminalState terminal = TerminalState.Capture();

            try
            {
                try { Console.Out.Flush(); } catch { }

                using Process p = Process.Start(psi)
                    ?? throw new InvalidOperationException($"Failed to start process: {exe}");

                if (!WaitForProcessExit(p, timeout))
                {
                    TryKillTree(p);
                    throw new TimeoutException($"Process did not finish within {timeout!.Value.TotalSeconds:0} seconds and was terminated: {exe}");
                }

                return p.ExitCode;
            }
            finally
            {
                Console.CancelKeyPress -= ignoreCtrlC;
                terminal.Restore();
            }
        }

        /// <summary>
        /// Convenience wrapper that mimics old behavior (returns "best" text).
        /// </summary>
        public static async Task<string> RunTextAsync(string exe, IEnumerable<string> args, Action<ProcessOutput>? onOutput = null, CancellationToken ct = default)
        {
            ProcessResult r = await RunAsync(exe, args, onOutput, ct).ConfigureAwait(false);
            return r.BestText;
        }
        /// <summary>
        /// Streams output as it arrives (stdout/stderr), and also returns captured text.
        /// </summary>
        public static async Task<ProcessResult> RunAsync(string exe, IEnumerable<string> args, Action<ProcessOutput>? onOutput = null, CancellationToken ct = default)
        {
            ProcessStartInfo psi = new()
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };
            SetProgram(psi, exe, args);

            StringBuilder stdout = new();
            StringBuilder stderr = new();

            TaskCompletionSource outDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource errDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

            using Process p = new()
            {
                StartInfo = psi,
                EnableRaisingEvents = true
            };

            p.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    outDone.TrySetResult();
                    return;
                }
                lock (stdout)
                    stdout.AppendLine(e.Data);
                onOutput?.Invoke(new ProcessOutput(ProcessStream.StdOut, e.Data));
            };
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    errDone.TrySetResult();
                    return;
                }
                lock (stderr)
                    stderr.AppendLine(e.Data);
                onOutput?.Invoke(new ProcessOutput(ProcessStream.StdErr, e.Data));
            };

            if (!p.Start())
                throw new InvalidOperationException($"Failed to start process: {exe}");

            try { p.StandardInput.Close(); } catch { /* best-effort */ }

            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            // Cancellation: try to kill the whole process tree.
            using CancellationTokenRegistration reg = ct.Register(() => TryKillTree(p));

            // Same rationale as RunStreaming: wait for the process, not for the pipes.
            await Task.Run(() => WaitForProcessExit(p, timeout: null), CancellationToken.None).ConfigureAwait(false);

            // Bounded drain, same rationale as RunStreaming.
            await Task.WhenAny(
                Task.WhenAll(outDone.Task, errDone.Task),
                Task.Delay(StreamDrainGrace, CancellationToken.None)).ConfigureAwait(false);

            lock (stdout)
                lock (stderr)
                    return new ProcessResult(p.ExitCode, stdout.ToString(), stderr.ToString());
        }
        #endregion

        #region Routines
        /// <summary>
        /// Reads a program's output stream line by line, handing each line to <paramref name="onLine"/> and null at the end. Lines are split on the raw bytes and each is decoded on its own: as UTF-8 when it is valid UTF-8, which is what git, node, Python in UTF-8 mode, Rust and Go programs - and .NET programs under a UTF-8 console - write, and otherwise in the console's legacy code page, which is what an older Windows tool writes. Decoding everything one way or the other got one of those groups wrong: `git log` with an accented author came out as "GrÃ¼ÃŸe" under the code page, and a tool writing the code page came out as replacement characters under UTF-8. A line of plain ASCII is the same either way.
        /// </summary>
        private static Task PumpLines(Stream stream, Action<string?> onLine) => Task.Run(() =>
        {
            byte[] buffer = new byte[16 * 1024];
            MemoryStream line = new();
            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    int start = 0;
                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] != (byte)'\n') continue;
                        line.Write(buffer, start, i - start);
                        onLine(DecodeLine(line));
                        line.SetLength(0);
                        start = i + 1;
                    }
                    line.Write(buffer, start, read - start);
                }
            }
            catch (IOException) { /* the pipe broke: what arrived is what there is */ }
            catch (ObjectDisposedException) { }
            if (line.Length > 0)
                onLine(DecodeLine(line));
            onLine(null);
        });

        /// <summary>
        /// Whether a captured child gets a console of its own. On Windows a child started with CreateNoWindow gets a NEW, hidden console on the system's OEM code page, rather than this process's - so `cmd /c echo 中` printed `?` even after `easy` had set its console to UTF-8, because cmd wrote for a console nobody had touched. A child of a process that has a console therefore shares it, as it would under any other shell; only a process without one (a GUI host) asks for a hidden console, so that no window appears.
        /// </summary>
        private static bool CreateNoWindow => !OperatingSystem.IsWindows() || GetConsoleOutputCP() == 0;

        private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        private static string DecodeLine(MemoryStream line)
        {
            ReadOnlySpan<byte> bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
            if (bytes.Length > 0 && bytes[^1] == (byte)'\r') bytes = bytes[..^1];
            try { return StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) { return LegacyEncoding.Value.GetString(bytes); }
        }

        /// <summary>The code page a program that does not write UTF-8 writes in: the console's, or the system's OEM page when the console is already UTF-8 (as `easy` sets it). Latin-1 where neither can be had, which at least keeps every byte.</summary>
        private static readonly Lazy<Encoding> LegacyEncoding = new(() =>
        {
            if (!OperatingSystem.IsWindows())
                return Encoding.Latin1;
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                uint codePage = GetConsoleOutputCP();
                if (codePage is 0 or 65001) codePage = GetOEMCP();
                return Encoding.GetEncoding((int)codePage);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
            {
                return Encoding.Latin1;
            }
        });

        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetConsoleOutputCP();
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern uint GetOEMCP();

        /// <summary>
        /// Decides what is actually launched, which is not always what was typed.
        ///
        /// <para>The name goes through <see cref="ProgramResolver"/> first and the resolved path is
        /// what starts, because the OS launcher does not do the same lookup we do. On Windows,
        /// CreateProcess appends ".exe" only to a name with no extension at all, so `python3.12`
        /// and `vim.tiny` - the very names ProgramResolver exists to recognize - would be found and
        /// then fail to start. Handing over the full path skips that entire question.</para>
        ///
        /// <para>A .bat or .cmd is not an executable image at all: CreateProcess cannot run one, and
        /// UseShellExecute is off (deliberately - it defeats redirection). Those go through
        /// `cmd.exe /c`, which is what makes a Windows build script reachable as a command.</para>
        /// </summary>
        private static void SetProgram(ProcessStartInfo psi, string exe, IEnumerable<string> args)
        {
            string? resolved = ProgramResolver.Resolve(exe);
            // Nothing by that name anywhere: say so before the operating system says "cannot find the file specified" about a working directory. A file that exists but will not run (no execute bit) goes on, so its own error - permission denied - is the one reported.
            if (resolved is null && !File.Exists(exe))
                throw new Exceptions.ProgramNotFoundException(exe);
            string target = resolved ?? exe;

            if (OperatingSystem.IsWindows() && IsBatchScript(target))
            {
                psi.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                psi.Arguments = BuildCommandProcessorArguments(target, args);
                return;
            }

            psi.FileName = target;
            foreach (string a in args)
                psi.ArgumentList.Add(a);
        }
        private static bool IsBatchScript(string path)
            => path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        /// <summary>
        /// The tail of a `cmd.exe /c` invocation, which is not an argv and cannot be built like one.
        ///
        /// <para>ArgumentList joins with the ordinary Windows rule - quote an argument only when it
        /// contains whitespace - and cmd.exe then applies its own, which counts quotes: with
        /// exactly two on the line it keeps them, and with any other number it strips the first one
        /// and the last one. So
        /// <c>cmd /c "C:\Program Files\p\build.cmd" "a value"</c> arrived at the interpreter as
        /// <c>C:\Program Files\p\build.cmd" "a value</c>, cmd tried to run <c>C:\Program</c>, and
        /// the caller saw a batch script that "exited with code 1" having printed nothing at all.
        /// Two things had to be true at once - a space in the script's path AND a space in one of
        /// the arguments - which is how it survived every machine whose temp folder had neither.</para>
        ///
        /// <para>/S removes the counting entirely: it means "strip the first and last character if
        /// the first is a quote", unconditionally. One outer pair wrapped around a command line we
        /// quoted ourselves therefore reaches the interpreter exactly as written, however many
        /// quotes are inside it.</para>
        ///
        /// <para>Out of reach from here, and left alone: <c>%VAR%</c> and delayed-expansion
        /// <c>!VAR!</c> still expand inside those quotes, because cmd does that after we are gone.</para>
        /// </summary>
        internal static string BuildCommandProcessorArguments(string target, IEnumerable<string> args)
        {
            StringBuilder command = new();
            command.Append(QuoteForCommandProcessor(target));
            foreach (string argument in args)
                command.Append(' ').Append(QuoteForCommandProcessor(argument));

            return $"/s /c \"{command}\"";
        }
        /// <summary>
        /// Quoting for cmd.exe: whitespace, the characters it would otherwise read as
        /// redirection or command chaining rather than as part of an argument, and the ones a batch file splits its %1, %2... at besides spaces - `=`, `,` and `;` - so `--format=%H` reaches a script as one argument rather than as `--format` and `%H`.
        /// </summary>
        private static string QuoteForCommandProcessor(string value)
            => value.Length != 0 && value.IndexOfAny(CommandProcessorSpecials) < 0
                ? value
                : '"' + value.Replace("\"", "\\\"") + '"';
        private static readonly char[] CommandProcessorSpecials =
            [' ', '\t', '"', '&', '|', '^', '<', '>', '(', ')', '=', ',', ';'];
        /// <summary>
        /// Waits for the process to exit, and ONLY for that.
        ///
        /// Subtlety worth preserving: Process.WaitForExit(int) additionally blocks until the
        /// redirected pipes reach EOF whenever the argument is Timeout.Infinite - the no-argument
        /// WaitForExit() is literally WaitForExit(Timeout.Infinite). So "wait forever for the
        /// process" and "wait forever for the pipes" are the same call, and a grandchild holding an
        /// inherited pipe hangs the build indefinitely. Waiting in finite slices avoids that branch
        /// entirely while still being an unbounded wait overall.
        /// </summary>
        /// <returns>False only when <paramref name="timeout"/> elapsed first.</returns>
        private static bool WaitForProcessExit(Process p, TimeSpan? timeout)
        {
            if (timeout.HasValue)
                return p.WaitForExit((int)timeout.Value.TotalMilliseconds);

            while (!p.WaitForExit(ProcessPollIntervalMilliseconds))
            {
                // Keep slicing: never pass Timeout.Infinite.
            }
            return true;
        }
        private static void TryKillTree(Process p)
        {
            try
            {
                if (!p.HasExited)
                    p.Kill(entireProcessTree: true);
            }
            catch { /* best-effort */ }
        }
        #endregion
    }
}
