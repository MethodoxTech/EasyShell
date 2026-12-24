using System.Collections.Generic;

namespace EasyShell.Parsing
{
    public abstract record Statement(int Line);

    public sealed record Block(List<Statement> Statements);

    public sealed record CommandStatement(int Line, List<Arg> Args) : Statement(Line);

    public sealed record AssignStatement(int Line, string VarName, Arg ValueArg) : Statement(Line);

    public sealed record IfStatement(int Line, List<(Arg Condition, Block Body)> Branches, Block? ElseBody) : Statement(Line);

    public sealed record WhileStatement(int Line, Arg Condition, Block Body) : Statement(Line);

    /// <summary>`FOREACH $Item <value...>`: the body once per item, each line of each value an item - so `(ls *.txt)` and `(cat list.txt)` iterate the way they read.</summary>
    public sealed record ForEachStatement(int Line, string VarName, List<Arg> Sources, Block Body) : Statement(Line);

    /// <summary>`TRY ... CATCH [$Name] ... END`: a failure in the body runs the catch block with the message in the named variable (`$EasyError` when none is named) instead of ending the script.</summary>
    public sealed record TryStatement(int Line, Block Body, string ErrorVarName, Block? CatchBody) : Statement(Line);

    public sealed record FuncDefinitionStatement(int Line, string Name, Block Body) : Statement(Line);

    public sealed record CallFuncStatement(int Line, string Name) : Statement(Line);

    public abstract record Arg(int Line);
    public sealed record AtomArg(int Line, string Text, bool WasQuoted) : Arg(Line);
    public sealed record VarRefArg(int Line, string Name) : Arg(Line);
    public sealed record ExprArg(int Line, List<Arg> InnerCommandArgs) : Arg(Line);
    /// <summary>An unquoted word with variables inside it - `$HOME/projects`, `${Name}-v2.zip`, `$env:APPDATA` - whose value is its parts' text run together. <see cref="Literal"/> is the word with only its literal parts, which is what decides whether it is a wildcard pattern.</summary>
    public sealed record InterpolatedArg(int Line, List<Arg> Parts, string Literal) : Arg(Line);
}
