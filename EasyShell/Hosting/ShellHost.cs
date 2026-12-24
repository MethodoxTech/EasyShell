using System;

namespace EasyShell.Hosting
{
    /// <summary>
    /// The world a Runtime executes in: console, filesystem, processes, environment - plus the
    /// reflection policy. One Runtime, one host.
    ///
    /// <para><b>Why this exists.</b> EasyShell's parser, value system, control flow and .NET
    /// binder never touch the machine; everything that does was concentrated behind these four
    /// interfaces. The default host (<see cref="Default"/>) reproduces the historical behavior
    /// exactly - System.IO, System.Console, real processes, process-global cwd - so `easy` and
    /// every existing script are unaffected. A virtualized host (a VM whose filesystem is a
    /// portable image, whose processes are a virtual process table, whose console is a tty byte
    /// stream) substitutes all four and gets the ENTIRE language, REPL included, inside its
    /// world - same parser, same semantics, zero drift.</para>
    /// </summary>
    public sealed class ShellHost
    {
        public required IShellConsole Console { get; init; }
        public required IShellFileSystem FileSystem { get; init; }
        public required IShellProcessRunner Processes { get; init; }
        public required IShellEnvironment Environment { get; init; }

        /// <summary>
        /// Reflection policy for fully-qualified .NET invocation (`System.IO.File.WriteAllText ...`
        /// and the reflection-backed aliases). Null - the default - permits everything, which is
        /// the right posture for a build tool running with the user's own authority. A sandboxing
        /// host supplies a predicate over the fully-qualified member name; anything refused
        /// becomes a normal script error. Direct .NET access is EasyShell's superpower on the
        /// host and its biggest escape hatch in a sandbox - this is the one switch that
        /// reconciles the two.
        /// </summary>
        public Func<string, bool>? CanInvokeQualified { get; init; }

        /// <summary>
        /// The .NET surface scripts call: the whole runtime by reflection where that works, or a curated library bound at compile time (see <see cref="Binding.ShellLibraries"/>). A sandbox that hands scripts <see cref="Binding.ShellLibraries.Computation"/> has no member to refuse that it did not choose to bind, and a NativeAOT build has no other choice.
        /// </summary>
        public Binding.IShellLibrary Library { get; init; } = Binding.ShellLibraries.Default;

        /// <summary>
        /// The wall clock `getdate` reads. The real one by default; a virtual machine that keeps its own time hands in its own, so a script inside it sees the machine's date rather than the host's - which is also why the curated <see cref="Binding.ShellLibraries.Computation"/> library binds no clock of its own.
        /// </summary>
        public TimeProvider Clock { get; init; } = TimeProvider.System;

        /// <summary>
        /// The utilities that answer to their names ahead of the programs on PATH - `ls`, `cat`, `grep` and the rest, which are not programs at all on Windows. <see cref="Default"/> carries <see cref="global::EasyShell.Utilities.ShellUtilities.Standard"/>, which works on the real disk; any other host carries <see cref="global::EasyShell.Utilities.ShellUtilities.None"/> unless it asks, because a virtual machine has programs of its own and a sandbox must not be handed the disk by default.
        /// </summary>
        public global::EasyShell.Utilities.ShellUtilities Utilities { get; init; } = global::EasyShell.Utilities.ShellUtilities.None;

        /// <summary>
        /// The same world with a different console - how a pipeline stage or a redirection
        /// captures what a built-in writes, without every built-in having to know it is being
        /// captured.
        /// </summary>
        public ShellHost WithConsole(IShellConsole console) => new()
        {
            Console = console,
            FileSystem = FileSystem,
            Processes = Processes,
            Environment = Environment,
            CanInvokeQualified = CanInvokeQualified,
            Library = Library,
            Clock = Clock,
            Utilities = Utilities,
        };

        /// <summary>The historical behavior: real console, real filesystem, real processes.</summary>
        public static ShellHost Default { get; } = new()
        {
            Console = new HostConsole(),
            FileSystem = new HostFileSystem(),
            Processes = new HostProcessRunner(),
            Environment = new HostEnvironment(),
            Utilities = global::EasyShell.Utilities.ShellUtilities.Standard,
        };
    }
}
