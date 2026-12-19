using System;
using System.Collections.Generic;
using System.Linq;
using Antlr4.Runtime;

namespace ShaderRipper.Emit
{
    /// <summary>HLSL source, token stream and syntax for transformations that retain trivia.</summary>
    internal static class HlslTree
    {
        public sealed class Item
        {
            /// <summary>"pp" | "cbuffer" | "struct" | "decl" | "func" | "semi"</summary>
            public string Kind = "decl";
            public string Text = "";
            public string Name = "";
            public int StartLine;
            public HlslParser.ExternalItemContext Node;
            /// <summary>cbuffer register when the tree names one, -1 otherwise.</summary>
            public int Register = -1;
        }

        public sealed record Document(string Source, CommonTokenStream Tokens,
            HlslParser.TranslationUnitContext Root, int Errors)
        {
            public string Text(ParserRuleContext node) => Source[node.Start.StartIndex..(node.Stop.StopIndex + 1)];

            public IEnumerable<T> Nodes<T>() where T : ParserRuleContext => Descendants<T>(Root);
        }

        public static IEnumerable<T> Descendants<T>(ParserRuleContext root) where T : ParserRuleContext
        {
            var pending = new Stack<ParserRuleContext>();
            pending.Push(root);
            while (pending.TryPop(out var node))
            {
                if (node is T match) yield return match;
                for (int i = node.ChildCount - 1; i >= 0; --i)
                    if (node.GetChild(i) is ParserRuleContext child) pending.Push(child);
            }
        }

        private static HlslParser Parser(string hlsl, Collector errors, out CommonTokenStream tokens)
        {
            var lexer = new HlslLexer(new AntlrInputStream(hlsl));
            lexer.RemoveErrorListeners();
            lexer.AddErrorListener(errors);
            tokens = new CommonTokenStream(lexer);
            var parser = new HlslParser(tokens);
            parser.RemoveErrorListeners();
            parser.AddErrorListener(errors);
            return parser;
        }

        public static bool Identifier(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            var lexer = new HlslLexer(new AntlrInputStream(text));
            lexer.RemoveErrorListeners();
            var token = lexer.NextToken();
            return token.Type == HlslLexer.IDENT && token.Text == text;
        }

        public static string Include(string directive)
        {
            if (string.IsNullOrEmpty(directive) || directive[0] != '#') return null;
            var errors = new Collector();
            var parsed = Parser(directive[1..], errors, out _).includeDirective();
            return errors.Count == 0 && parsed.IDENT().GetText() == "include"
                ? parsed.STRING().GetText()[1..^1] : null;
        }

        public static Dictionary<string, bool> Guard(string guard)
        {
            var errors = new Collector();
            var parsed = Parser(guard, errors, out _).variantGuard();
            if (errors.Count != 0) return null;
            var result = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var test in parsed.keywordTest())
            {
                if (test.IDENT(0).GetText() != "defined") return null;
                string name = test.IDENT(1).GetText();
                bool value = test.BANG() == null;
                if (result.TryGetValue(name, out bool previous) && previous != value) return null;
                result[name] = value;
            }
            return result;
        }

        public static Document Parse(string hlsl)
        {
            hlsl ??= "";
            var errors = new Collector();
            var parser = Parser(hlsl, errors, out var tokens);
            var tree = parser.translationUnit();
            return new Document(hlsl, tokens, tree, errors.Count);
        }

        public static List<Item> Split(string hlsl, out int parseErrors)
        {
            var document = Parse(hlsl);
            parseErrors = document.Errors;
            return Split(document);
        }

        public static List<Item> Split(Document document)
        {
            if (document.Errors != 0) return [new() { Kind = "raw", Text = document.Source }];

            var items = new List<Item>();
            foreach (var node in document.Root.externalItem())
            {
                var it = new Item { Node = node, StartLine = node.Start.Line - 1, Text = document.Text(node) };
                if (node.ppLine() != null) it.Kind = "pp";
                else if (node.functionDefinition() is { } fn)
                {
                    it.Kind = "func";
                    it.Name = fn.IDENT().GetText();
                }
                else if (node.declaration()?.cbufferDecl() is { } cb)
                {
                    it.Kind = "cbuffer";
                    it.Name = cb.IDENT().GetText();
                    string slot = cb.registerSpec()?.registerSlot(0)?.GetText();
                    if (slot != null && slot.StartsWith('b') && int.TryParse(slot.AsSpan(1), out int n))
                        it.Register = n;
                }
                else if (node.declaration()?.structDecl() is { } structure)
                {
                    it.Kind = "struct";
                    it.Name = structure.IDENT().GetText();
                }
                else if (node.SEMI() != null) it.Kind = "semi";
                items.Add(it);
            }
            return items;
        }

        private sealed class Collector : BaseErrorListener, IAntlrErrorListener<int>
        {
            public int Count { get; private set; }
            public override void SyntaxError(System.IO.TextWriter output, IRecognizer recognizer,
                IToken offendingSymbol, int line, int column, string msg, RecognitionException e) => Count++;
            public void SyntaxError(System.IO.TextWriter output, IRecognizer recognizer,
                int offendingSymbol, int line, int column, string msg, RecognitionException e) => Count++;
        }
    }
}
