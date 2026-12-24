using System;

namespace EasyShell.Exceptions
{
    /// <summary>No program answers to the name: nothing on PATH, no file at the path. Raised before anything is started, so the message can say that in plain words rather than as the operating system's "cannot find the file specified".</summary>
    public sealed class ProgramNotFoundException : Exception
    {
        public ProgramNotFoundException(string program) : base($"'{program}' is not a command: no easy command or utility, and no program on PATH, has that name.") => Program = program;

        public string Program { get; }
    }
}
