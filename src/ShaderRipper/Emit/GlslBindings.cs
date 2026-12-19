using System.Runtime.CompilerServices;
using Antlr4.Runtime;
using G = ShaderRipper.GlslParser;

namespace ShaderRipper.Emit;

/// <summary>Lexical value bindings on the original GLSL tree, before HLSL name mapping.</summary>
internal static class GlslBindings
{
    internal sealed record Binding(string Name, G.FullySpecifiedTypeContext Type, bool IsArray,
                                   int VisibleFrom, int StatementIndex = -1)
    {
        public bool IsMatrix => !IsArray && Type.typeSpecifier().Start.Text is "mat4" or "mat4x4";
    }

    // One table per lexical scope. Entries disappear with their parse trees.
    private static readonly ConditionalWeakTable<ParserRuleContext, Dictionary<string, Binding>> Cache = new();

    public static bool IsLocal(ParserRuleContext occurrence, string name) => Lookup(occurrence, name) != null;

    public static Binding Lookup(ParserRuleContext occurrence, string name)
    {
        int position = occurrence.Start.TokenIndex;
        for (var scope = occurrence; scope != null; scope = scope.Parent as ParserRuleContext)
        {
            if (scope is not (G.CompoundStatementContext or G.FunctionDefinitionContext or G.ForStmtContext
                or G.WhileStmtContext or G.SwitchBodyContext)) continue;
            if (Table(scope).TryGetValue(name, out var item) && item.VisibleFrom <= position) return item;
        }
        return null;
    }

    public static IEnumerable<Binding> Locals(G.CompoundStatementContext scope) => Table(scope).Values;

    private static Dictionary<string, Binding> Table(ParserRuleContext scope) => Cache.GetValue(scope, Build);

    private static Dictionary<string, Binding> Build(ParserRuleContext scope)
    {
        var result = new Dictionary<string, Binding>(StringComparer.Ordinal);

        void Add(string name, G.FullySpecifiedTypeContext type, bool array, ParserRuleContext declarator, int index = -1)
        {
            if (name != null)
                result[name] = new Binding(name, type, array || type.typeSpecifier().LBRACK() != null,
                                           declarator.Stop.TokenIndex + 1, index);
        }

        void Declare(G.DeclarationContext declaration, int index = -1)
        {
            if (declaration is not G.VariableDeclContext d) return;
            foreach (var v in d.declaratorList().declarator())
                Add(v.IDENT().GetText(), d.fullySpecifiedType(), v.LBRACK().Length != 0, v, index);
        }

        void Statements(G.StatementContext[] statements)
        {
            for (int i = 0; i < statements.Length; i++)
                if (statements[i] is G.SimpleStmtContext s) Declare(s.simpleStatement().declaration(), i);
        }

        void Condition(G.ConditionContext condition)
        {
            if (condition?.IDENT() is { } id) Add(id.GetText(), condition.fullySpecifiedType(), false, condition);
        }

        switch (scope)
        {
            case G.CompoundStatementContext block: Statements(block.statement()); break;
            case G.SwitchBodyContext cases: Statements(cases.statement()); break;
            case G.ForStmtContext loop:
                Declare(loop.forInitStatement().declaration());
                Condition(loop.condition());
                break;
            case G.WhileStmtContext loop:
                Condition(loop.condition());
                break;
            case G.FunctionDefinitionContext f:
                foreach (var p in f.parameterList()?.parameterDeclaration() ?? [])
                    Add(p.IDENT()?.GetText(), p.fullySpecifiedType(), p.LBRACK() != null, p);
                break;
        }
        return result;
    }
}
