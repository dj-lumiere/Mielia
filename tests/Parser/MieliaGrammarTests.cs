using SyntaxTree;

namespace Mielia.Tests.Parser;

using static TestHelpers;

/// <summary>
/// What the parser builds from a Mielia file: the words Mielia leaves free, <c>global</c>, script mode, loops that
/// carry values or have names, lambdas, <c>RV::</c> names, program annotations and recovery after an error.
/// </summary>
public sealed class MieliaGrammarTests
{
    private static List<string> Errors(Builder.Parser.Parser parser)
    {
        return parser.GetStructuredErrors().Select(selector: e => e.Message).ToList();
    }

    private static List<T> All<T>(object node)
    {
        var found = new List<T>();
        Visit(current: node);
        return found;

        void Visit(object current)
        {
            if (current is T match)
            {
                found.Add(item: match);
            }

            foreach (object child in AstWalker.EnumerateChildren(node: current))
            {
                Visit(current: child);
            }
        }
    }

    private static RoutineDeclaration Routine(Program program, string name)
    {
        return program.Declarations.OfType<RoutineDeclaration>().Single(predicate: r => r.Name == name);
    }

    /// <summary>Words that are keywords only in Revare name variables in Mielia.</summary>
    [Theory]
    [InlineData("steal")]
    [InlineData("drop")]
    [InlineData("viewing")]
    [InlineData("modifying")]
    [InlineData("bundle")]
    [InlineData("expand")]
    public void Parse_RevareOnlyWord_IsAName(string word)
    {
        Program program = AssertParsesMielia(source: $"""
                                                      routine start()
                                                          var {word} = 1
                                                          show({word})
                                                          return
                                                      """);

        RoutineDeclaration start = Routine(program: program, name: "start");
        Assert.Contains(collection: All<VariableDeclaration>(node: start), filter: v => v.Name == word);
        Assert.Contains(collection: All<IdentifierExpression>(node: start), filter: i => i.Name == word);
    }

    /// <summary><c>drop f()</c> is a grammar error that says a result needs no marker in Mielia.</summary>
    [Fact]
    public void Parse_DropBeforeCall_SaysItIsNotAMieliaWord()
    {
        (Program _, Builder.Parser.Parser parser) = ParseMieliaWithErrors(source: """
                                                                               routine start()
                                                                                   drop compute()
                                                                                   return
                                                                               """);

        Assert.Contains(collection: Errors(parser: parser),
            filter: m => m.Contains(value: "'drop' is not a Mielia word", comparisonType: StringComparison.Ordinal));
    }

    /// <summary><c>global</c> declares a module-level variable with its type and initializer.</summary>
    [Fact]
    public void Parse_Global_IsAGlobalVariable()
    {
        Program program = AssertParsesMielia(source: """
                                                     global hits: Int = 0

                                                     routine start()
                                                         hits += 1
                                                         return
                                                     """);

        VariableDeclaration hits = Assert.Single(collection: program.Declarations.OfType<VariableDeclaration>());
        Assert.True(condition: hits.IsGlobal);
        Assert.Equal(expected: "hits", actual: hits.Name);
        Assert.Equal(expected: "Int", actual: hits.Type?.Name);
        Assert.IsType<LiteralExpression>(@object: hits.Initializer);
    }

    /// <summary><c>global</c> inside a type is a grammar error that points at member variables.</summary>
    [Fact]
    public void Parse_GlobalInsideEntity_IsRejected()
    {
        (Program _, Builder.Parser.Parser parser) = ParseMieliaWithErrors(source: """
                                                                               entity Counter
                                                                                   global n: Int = 0
                                                                               """);

        Assert.Contains(collection: Errors(parser: parser),
            filter: m => m.Contains(value: "cannot use 'global'", comparisonType: StringComparison.Ordinal));
    }

    /// <summary>A script's routines stay declarations, and its statements go into the script's entry routine.</summary>
    [Fact]
    public void Parse_ScriptWithRoutine_KeepsRoutineAndMarksEntry()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine double(x: Int) -> Int
                                                         return x * 2

                                                     var total = double(x: 4)
                                                     show(total)
                                                     """);

        Assert.Contains(collection: program.Declarations, filter: d => d is RoutineDeclaration { Name: "double" });
        RoutineDeclaration start = Routine(program: program, name: "start");
        Assert.True(condition: start.IsScriptEntry);
        Assert.Contains(collection: All<VariableDeclaration>(node: start), filter: v => v.Name == "total");
    }

    /// <summary>An explicit <c>start()</c> is not a script entry.</summary>
    [Fact]
    public void Parse_ExplicitStart_IsNotScriptEntry()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine start()
                                                         show(1)
                                                         return
                                                     """);

        Assert.False(condition: Routine(program: program, name: "start").IsScriptEntry);
    }

    /// <summary><c>until ... with</c> carries values, <c>continue with</c> passes them, and <c>then</c> follows.</summary>
    [Fact]
    public void Parse_UntilWithCarriedValues_KeepsThemAndThen()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine collatz_steps(start: Int) -> Int
                                                         until n <= 1 with n: Int = start, steps: Int = 0
                                                             var after = if n % 2 == 0 then n // 2 else 3 * n + 1
                                                             continue with n: after, steps: steps + 1
                                                         then
                                                             return steps
                                                     """);

        RoutineDeclaration routine = Routine(program: program, name: "collatz_steps");
        WhileStatement loop = Assert.Single(collection: All<WhileStatement>(node: routine));
        Assert.True(condition: loop.IsUntil);
        Assert.Equal(expected: 2, actual: loop.With?.Count);
        Assert.NotNull(@object: loop.ThenBranch);
        ContinueStatement next = Assert.Single(collection: All<ContinueStatement>(node: routine),
            predicate: c => c.With != null);
        Assert.Equal(expected: ["n", "steps"], actual: next.With!.Select(selector: w => w.Name));
    }

    /// <summary>A named loop keeps its name, and <c>break to</c> / <c>continue to</c> keep the name they target.</summary>
    [Fact]
    public void Parse_NamedLoop_KeepsNameAndTargets()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine grid()
                                                         for y in 0 til 3 as rows
                                                             for x in 0 til 3
                                                                 if x == y
                                                                     continue to rows
                                                                 if x > y
                                                                     break to rows
                                                         return
                                                     """);

        RoutineDeclaration routine = Routine(program: program, name: "grid");
        Assert.Contains(collection: All<ForStatement>(node: routine), filter: f => f.Name == "rows");
        Assert.Contains(collection: All<BreakStatement>(node: routine), filter: b => b.TargetName == "rows");
        Assert.Contains(collection: All<ContinueStatement>(node: routine), filter: c => c.TargetName == "rows");
    }

    /// <summary>A lambda takes one bare parameter or several in parentheses.</summary>
    [Fact]
    public void Parse_Lambdas_HaveTheirParameters()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine start()
                                                         var evens = [1, 2, 3].where(predicate: x => x % 2 == 0).to[List]()
                                                         var sum = [1, 2].fold(initial: 0, combine: (a, b) => a + b)
                                                         return
                                                     """);

        List<LambdaExpression> lambdas = All<LambdaExpression>(node: Routine(program: program, name: "start"));
        Assert.Equal(expected: [1, 2], actual: lambdas.Select(selector: l => l.Parameters.Count).Order());
    }

    /// <summary>A <c>when</c> arm with a guard keeps the guard, and a block arm keeps its statements.</summary>
    [Fact]
    public void Parse_WhenGuardAndBlockArm_AreKept()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine describe(v: S64 | Text) -> Text
                                                         when v
                                                             is S64 as n and n > 100 => return f"big {n}"
                                                             is Text as t =>
                                                                 show(t)
                                                                 return t
                                                             else => return "other"
                                                     """);

        WhenStatement when = Assert.Single(collection: All<WhenStatement>(node: Routine(program: program, name: "describe")));
        Assert.Equal(expected: 3, actual: when.Clauses.Count);
        Assert.IsType<GuardPattern>(@object: when.Clauses[0].Pattern);
        BlockStatement block = Assert.IsType<BlockStatement>(@object: when.Clauses[1].Body);
        Assert.Equal(expected: 2, actual: block.Statements.Count);
    }

    /// <summary><c>RV::</c> marks a Revare name in a type and in an expression.</summary>
    [Fact]
    public void Parse_RealmQualifiedNames_KeepTheRealm()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine total(values: RV::List[Int]) -> Int
                                                         return values.count()

                                                     routine start()
                                                         var xs = [1, 2]
                                                         show(total(values: xs.to[RV::List]()))
                                                         return
                                                     """);

        RoutineDeclaration total = Routine(program: program, name: "total");
        Assert.Equal(expected: "RV", actual: total.Parameters.Single().Type?.Realm);
        Assert.Contains(collection: All<TypeExpression>(node: Routine(program: program, name: "start")),
            filter: t => t.Realm == "RV");
    }

    /// <summary>An annotation named like a type is the program's own and keeps its arguments.</summary>
    [Fact]
    public void Parse_ProgramAnnotation_IsKept()
    {
        Program program = AssertParsesMielia(source: """
                                                     @Memoize(limit: 100)
                                                     routine slow(n: Int) -> Int
                                                         return n
                                                     """);

        RoutineDeclaration slow = Routine(program: program, name: "slow");
        Assert.Contains(collection: slow.Annotations ?? [],
            filter: a => a.Contains(value: "Memoize", comparisonType: StringComparison.Ordinal));
    }

    /// <summary>Identity comparison parses as a binary expression.</summary>
    [Fact]
    public void Parse_IdentityComparison_IsBinary()
    {
        Program program = AssertParsesMielia(source: """
                                                     routine same(a: Node, b: Node) -> Bool
                                                         return a === b
                                                     """);

        Assert.Single(collection: All<BinaryExpression>(node: Routine(program: program, name: "same")));
    }

    /// <summary>A bracket left open in one routine is reported at the bracket and does not hide the routines after it.</summary>
    [Fact]
    public void Parse_ErrorInOneRoutine_KeepsTheNext()
    {
        (Program program, Builder.Parser.Parser parser) = ParseMieliaWithErrors(source: """
                                                                                     routine broken() -> Int
                                                                                         return (1 +

                                                                                     routine fine() -> Int
                                                                                         return 2
                                                                                     """);

        Assert.Contains(collection: Errors(parser: parser),
            filter: m => m.Contains(value: "This '(' is never closed", comparisonType: StringComparison.Ordinal));
        Assert.Contains(collection: program.Declarations, filter: d => d is RoutineDeclaration { Name: "fine" });
    }
}
