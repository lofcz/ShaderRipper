using Antlr4.Runtime;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static ShaderRipper.HlslParser;

namespace ShaderRipper.Emit;

/// <summary>Edits are expressed in the original document's offsets. No replacement is parsed as a second match.</summary>
internal sealed class HlslEdits(string source)
{
    private readonly List<(int Start, int End, string Text)> edits = [];

    public void Replace(int start, int end, string text) => edits.Add((start, end, text));
    public void Replace(IToken token, string text) => Replace(token.StartIndex, token.StopIndex + 1, text);
    public void Replace(ParserRuleContext node, string text) => Replace(node.Start.StartIndex, node.Stop.StopIndex + 1, text);

    public string Apply() => Apply(0, source.Length);

    public string Apply(int start, int end)
    {
        if (edits.Count == 0) return source[start..end];
        var result = new StringBuilder(end - start);
        int next = start;
        foreach (var edit in edits.OrderBy(e => e.Start).ThenBy(e => e.End))
        {
            if (next > edit.Start) throw new InvalidOperationException("Overlapping HLSL edits");
            result.Append(source, next, edit.Start - next).Append(edit.Text);
            next = edit.End;
        }
        return result.Append(source, next, end - next).ToString();
    }
}

internal static class HlslSyntax
{
    internal static StructDeclContext Structure(HlslTree.Document doc, string name)
    {
        if (doc.Errors != 0) return null;
        var matches = doc.Root.externalItem().Select(n => n.declaration()?.structDecl())
            .Where(s => s?.IDENT().GetText() == name).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    // Strip only precedence layers with a single child. An operator, cast or
    // comma expression may change the meaning of an otherwise familiar name.
    internal static PostfixExpressionContext Postfix(ParserRuleContext expression)
    {
        while (expression != null)
        {
            if (expression is PostfixExpressionContext value) return value;
            if (expression.ChildCount != 1) return null;
            expression = expression.GetChild(0) as ParserRuleContext;
        }
        return null;
    }

    internal static IEnumerable<IdentifierExprContext> FreeReferences(HlslTree.Document doc)
    {
        foreach (var item in doc.Root.externalItem())
        {
            if (item.functionDefinition() is { } function)
            {
                foreach (var (reference, binding) in References(function))
                    if (binding == null) yield return reference;
            }
            else if (item.declaration()?.variableDecl() is { } declaration)
            {
                foreach (var variable in declaration.variableDeclaratorList().variableDeclarator())
                    if (variable.initializer() is { } value)
                        foreach (var reference in HlslTree.Descendants<IdentifierExprContext>(value)) yield return reference;
            }
        }
    }

    // A reference is the expression's base identifier, never the spelling after a dot.
    // Each declaration shadows earlier declarations only up to the end of its lexical scope.
    internal static IEnumerable<(IdentifierExprContext Reference, ParserRuleContext Binding)> References(
        FunctionDefinitionContext function)
    {
        var locals = new Dictionary<string, List<(ParserRuleContext Node, int End)>>(StringComparer.Ordinal);
        void Declare(string name, ParserRuleContext declaration, ParserRuleContext scope)
        {
            if (name == null || scope == null) return;
            if (!locals.TryGetValue(name, out var entries)) locals[name] = entries = [];
            entries.Add((declaration, scope.Stop.TokenIndex));
        }

        foreach (var parameter in function.parameterList()?.parameter() ?? [])
            Declare(parameter.IDENT()?.GetText(), parameter, function);
        if (function.compoundStatement() is not { } body) yield break;
        foreach (var node in HlslTree.Descendants<ParserRuleContext>(body))
        {
            switch (node)
            {
                case VariableDeclaratorContext variable when variable.Parent is VariableDeclaratorListContext:
                    var parent = variable.Parent.Parent.Parent.Parent;
                    if (parent is SimpleStatementContext) parent = parent.Parent.Parent;
                    // A declaration as the sole body of a loop or conditional does not escape that statement.
                    Declare(variable.IDENT().GetText(), variable, parent switch
                    {
                        ForInitContext init => init.Parent as ForStmtContext,
                        CompoundStatementContext block => block,
                        SwitchBodyContext cases => cases,
                        _ => variable
                    });
                    break;
                case ConditionContext condition when condition.IDENT() != null:
                    Declare(condition.IDENT().GetText(), condition, condition.Parent as ParserRuleContext);
                    break;
                case IdentifierExprContext reference:
                    locals.TryGetValue(reference.GetText(), out var bindings);
                    yield return (reference, bindings?.LastOrDefault(b => b.End >= reference.Start.TokenIndex).Node);
                    break;
            }
        }
    }

    internal static string RewriteInterface(HlslTree.Document doc, StructDeclContext original,
        string mergedName, string declaration, IReadOnlyDictionary<string, string> members = null,
        StructDeclContext output = null, string outputName = null)
    {
        var edits = new HlslEdits(doc.Source);
        string old = original.IDENT().GetText();
        edits.Replace(original, declaration);
        if (output != null) edits.Replace(output.IDENT().Symbol, outputName);
        foreach (var type in doc.Nodes<TypeNameContext>())
        {
            if (type.Start.TokenIndex >= original.Start.TokenIndex && type.Stop.TokenIndex <= original.Stop.TokenIndex) continue;
            if (type.GetText() == old) edits.Replace(type, mergedName);
            else if (output != null && type.GetText() == output.IDENT().GetText()) edits.Replace(type, outputName);
        }

        foreach (var function in doc.Nodes<FunctionDefinitionContext>())
        foreach (var (reference, binding) in References(function))
        {
            if (binding == null && reference.Parent.Parent is CallExprContext)
            {
                if (reference.GetText() == old) edits.Replace(reference, mergedName);
                else if (output != null && reference.GetText() == output.IDENT().GetText()) edits.Replace(reference, outputName);
            }
            if (members == null || reference.Parent.Parent is not FieldExprContext field) continue;
            var type = binding switch
            {
                ParameterContext param => param.typeSpecifier(),
                VariableDeclaratorContext local => ((VariableDeclContext)local.Parent.Parent).fullySpecifiedType().typeSpecifier(),
                _ => null
            };
            if (type?.GetText() == old && members.TryGetValue(field.IDENT().GetText(), out var target))
                edits.Replace(field.IDENT().Symbol, target);
        }
        return edits.Apply();
    }
}
