using System;

namespace EasyShell.Exceptions
{
    public sealed class EasyShellException : Exception
    {
        public EasyShellException(string message) : base(message) { }

        /// <param name="exitCode">What `easy` should exit with when this ends the script: a failed program's own exit code, 127 for a command that does not exist, 1 for everything else.</param>
        public EasyShellException(string message, int exitCode) : base(message) => ExitCode = exitCode;

        /// <summary>The exit code this failure is worth to whoever started the shell. A program that failed passes its own code on, as every other shell does, so a caller can tell `git`'s 128 from `grep`'s 1.</summary>
        public int ExitCode { get; } = 1;
    }
}
