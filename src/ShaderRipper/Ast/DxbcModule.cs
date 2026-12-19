using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Tree;

namespace ShaderRipper.Ast
{
    internal enum RegKind
    {
        R, V, O, T, S, Cb, Icb, U, X, A, G, M, Null, Literal,

        /// <summary>
        /// `oDepth` / `oMask`: output registers the disassembler names instead of
        /// numbering.  They carry SV_Depth and SV_Coverage, so they are not a
        /// colour target and cannot share the oN handling.
        /// </summary>
        OSpecial,

        /// <summary>
        /// A compute system value (`vThreadID`, `vGroupID`, ...).  Named, not
        /// numbered: the identity of the value is the whole declaration, and the
        /// emitter resolves it to the matching <c>SV_*</c> entry point argument.
        /// </summary>
        VSv,
    }

    /// <summary>
    /// One instruction operand, read off the tree: kind, register number, an
    /// optional constant-buffer row, the swizzle, and the sign/abs modifiers.
    /// Nothing here re-scans text -- the grammar already split the operand into
    /// these parts, and <see cref="Raw"/> is only kept for diagnostics.
    /// </summary>
    internal sealed class Operand
    {
        public RegKind Kind;
        public int Index;
        public int Row = -1;
        public string Swizzle;
        public bool Negate;
        public bool Abs;

        /// <summary>The literal's components as floats (what a float opcode sees).</summary>
        public float[] Lit;

        /// <summary>
        /// The literal's 32-bit patterns.
        ///
        /// A DXBC literal is four raw bytes; the disassembler prints them in the
        /// domain of the instruction, so `ieq r0, r0, l(1)` is the INTEGER 1
        /// (0x00000001) while `lt r0, r0, l(1.000000)` is the float 1.0
        /// (0x3F800000).  Reading the integer form through <see cref="Lit"/> turns it
        /// into 1065353216, and an integer compare against that never matches -- fxc
        /// then proves the branch dead and deletes the rest of the shader.
        /// </summary>
        public uint[] LitBits;

        /// <summary>
        /// True when the disassembler printed the literal as integers (`l(1)`), false
        /// for floats (`l(1.000000)`).  The two spell different bit patterns, so a
        /// literal in a FLOAT context has to be emitted as `asfloat(1)`, not `1.0f`.
        /// </summary>
        public bool IntLit;

        public string Raw;

        /// <summary>
        /// For <see cref="RegKind.OSpecial"/>: the register's own name
        /// (`oDepth` / `oMask`).  These have no number, so <see cref="Index"/> is
        /// meaningless and the name is what identifies them.
        /// </summary>
        public string Special;

        /// <summary>
        /// A relative address such as r2.z + 3. Constant indices live in <see cref="Row"/>.
        /// An indexable temp is an ARRAY, so dropping the expression writes every
        /// element into element 0 -- a 25-entry lookup table became one cell, which
        /// compiles and reads garbage.
        /// </summary>
        public readonly record struct Address(RegKind Kind, int Register, string Symbol, char Lane, int Offset);
        public Address? Relative;
        public bool Indexed => Relative.HasValue || Row >= 0;
    }

    internal enum QueryResult { Float, Int, UInt, ReciprocalFloat }

    internal sealed class Instruction
    {
        public string Opcode;       // "add", "sample_indexable(...)(...)" reduced to its base
        public QueryResult Result;
        public bool Saturate;
        public bool Precise;
        public List<Operand> Args = new();
        public string Raw;
    }

    internal sealed class Decl
    {
        public string Kind;         // temps / input / output / output_special / cbuffer / sampler / texture / other
        public int Register;
        public int Count;
        public int Dimension;
        public bool RawBuffer;

        /// <summary>
        /// `dcl_resource_structured t0, 32` -- the record stride in bytes.  A load
        /// address is <c>index * stride + byteOffset</c>, so without it the element
        /// index of a 32-byte record is off by a factor of two.
        /// </summary>
        public int Stride;

        /// <summary>A <c>dcl_resource_structured</c>, which HLSL spells StructuredBuffer.</summary>
        public bool Structured;

        /// <summary>
        /// A multisampled resource (<c>dcl_resource_texture2dms</c>).  Its
        /// <c>GetDimensions</c> overload takes no mip level, so the shape of the
        /// query has to know about it.
        /// </summary>
        public bool Ms;

        /// <summary>
        /// Sample count from <c>dcl_resource_texture2dms(N)</c>; 0 means the
        /// disassembly did not say, which leaves HLSL unable to size the type.
        /// </summary>
        public int Samples;

        /// <summary>For <see cref="Kind"/> <c>output_special</c>: <c>oDepth</c> / <c>oMask</c>.</summary>
        public string Special;
    }

    /// <summary>
    /// A whole disassembly, as the grammar sees it.
    ///
    /// This is the project's only program representation: there is no
    /// hand-written text scanner anywhere in it.  <see cref="Read(string)"/> parses with
    /// SLL prediction first (the disassembly is machine-written; a mis-guess
    /// raises and the parse is retried with full LL), then walks the tree once to
    /// fill the typed nodes below.
    /// </summary>
    internal sealed class Module
    {
        public string Profile = "";
        public string Stage = "";       // "ps" / "vs" / "gs" / ...
        public int Temps;
        public int ParseErrors;
        public string Source = "";
        public List<Decl> Decls = new();
        public List<Instruction> Code = new();

        /// <summary>
        /// Length of each <c>dcl_indexableTemp</c> array, by register number.
        /// A program may declare several (<c>x0[25], 4</c> and <c>x1[8], 4</c>), and
        /// each is a separate array in the emitted source.
        /// </summary>
        public Dictionary<int, int> TempArrays = new();

        /// <summary>
        /// <c>dcl_immediateConstantBuffer</c> rows, in order: the constant table
        /// fxc bakes into the program for things like a blur kernel.  Read from
        /// the declaration itself, because it is the only place the values exist.
        /// </summary>
        public List<float[]> Icb = new();

        /// <summary>
        /// <c>dcl_thread_group x, y, z</c>: the compute kernel's thread-group size.
        /// Empty for the graphics stages, which have no such declaration.
        /// </summary>
        public int[] ThreadGroup = System.Array.Empty<int>();

        /// <summary>
        /// The stage's input and output signature tables, read from the leading
        /// comments of the disassembly (see <see cref="SignatureReader"/>).  Null
        /// when the program has none, which is what a synthetic or truncated
        /// disassembly looks like.
        /// </summary>
        public List<SigEntry> InputSig;
        public List<SigEntry> OutputSig;

        /// <summary>
        /// The constant-buffer analysis for this program, when the game reader ran
        /// one.  Null for a bare <c>--asm</c> file, where nothing outside the
        /// disassembly is known and every buffer stays numeric.
        ///
        /// The disassembly carries no RDEF (Unity strips it), so the identity of
        /// <c>cb1</c> and the name of each of its rows can only come from the
        /// asset: the pass's name table, the program's parameter blob and the
        /// shader's Properties block.  <see cref="Resolve.CbResolver"/> combines
        /// those; this field is where the answer travels to the emitter.
        /// </summary>
        public Resolve.CbResolver Cb;

        public static readonly Module Empty = new();

        public static Module Read(string asm) => Read(new Data.DxbcDisassembly(asm));

        public static Module Read(Data.DxbcDisassembly disassembly)
        {
            string asm = disassembly.Text;
            var m = new Module { Source = asm ?? "" };
            if (string.IsNullOrWhiteSpace(asm)) return m;

            var root = Parse(m);
            if (root == null) return m;

            int bound = 0;
            foreach (var line in root.line())
            {
                var content = line.content();
                if (content == null) continue;

                var profile = content.profile();
                if (profile != null)
                {
                    m.Profile = profile.GetText();
                    m.Stage = m.Profile.Length >= 2 ? m.Profile[..2] : "";
                    continue;
                }

                var decl = content.declaration();
                if (decl != null) { m.ReadDecl(decl); continue; }

                var ins = content.instruction();
                if (ins != null) m.ReadInstruction(ins, disassembly, ref bound);
            }

            if (disassembly.InstructionCount is int count &&
                (count != m.Code.Count || bound != disassembly.Immediates.Count))
                throw new InvalidOperationException("DXBC instructions do not match the shader token stream.");
            SignatureReader.Read(root.line(), m);
            return m;
        }

        // ---------------------------------------------------------------- parse

        private static DxbcAsmParser.ProgramContext Parse(Module m)
        {
            var tokens = new CommonTokenStream(new DxbcAsmLexer(new AntlrInputStream(m.Source)));
            try
            {
                var fast = new DxbcAsmParser(tokens) { ErrorHandler = new BailErrorStrategy() };
                fast.RemoveErrorListeners();
                fast.Interpreter.PredictionMode = PredictionMode.SLL;
                return fast.program();
            }
            catch (Exception)
            {
                // SLL guessed wrong: re-parse the same token stream with LL.
                tokens.Reset();
                var full = new DxbcAsmParser(tokens);
                var errors = new Counter();
                full.RemoveErrorListeners();
                full.AddErrorListener(errors);
                var root = full.program();
                m.ParseErrors = errors.Count;
                return root;
            }
        }

        private sealed class Counter : BaseErrorListener
        {
            public int Count;
            public override void SyntaxError(System.IO.TextWriter output, IRecognizer recognizer,
                                             IToken offendingSymbol, int line, int charPositionInLine,
                                             string msg, RecognitionException e) => Count++;
        }

        // ---------------------------------------------------------- declarations

        private void ReadDecl(DxbcAsmParser.DeclarationContext ctx)
        {
            var d = new Decl();
            var reg = ctx.regToken();
            switch (ctx.Start.Type)
            {
                case DxbcAsmParser.DCL_TEMPS:
                    d.Kind = "temps";
                    var temps = ctx.number();
                    d.Count = temps != null && temps.Length > 0 ? Number(temps[0]) : 0;
                    Temps = Math.Max(Temps, d.Count);
                    break;
                // `dcl_indexableTemp x0[25], 4` -- a 25-element array of 4-component
                // vectors.  The length is what sizes the declaration; without it the
                // emitter guessed 512 and every `x0[k]` write collapsed into slot 0.
                case DxbcAsmParser.DCL_INDEXABLETEMP:
                    d.Kind = "indexableTemp";
                    var xToken = ctx.REG_X();
                    d.Register = xToken == null ? 0 : IndexOf(xToken.GetText());
                    var xNums = ctx.number();
                    if (xNums != null && xNums.Length > 0) d.Count = Number(xNums[0]);
                    if (xNums != null && xNums.Length > 1) d.Dimension = Number(xNums[1]);
                    TempArrays[d.Register] = d.Count;
                    break;
                case DxbcAsmParser.DCL_CONSTANTBUFFER:
                    d.Kind = "cbuffer";
                    // The slot is the inline REG_CB token (`CB3`), not a regToken:
                    // this alternative spells the register itself.
                    d.Register = IndexOf(ctx.REG_CB().GetText());
                    var rows = ctx.number();
                    d.Count = rows != null && rows.Length > 0 ? Number(rows[0]) : 0;
                    break;
                case DxbcAsmParser.DCL_ICB:
                    d.Kind = "icb";                    var body = ctx.icbBody();
                    if (body != null)
                        foreach (var row in body.icbRow())
                        {
                            var nums = row.number();
                            var vals = new float[nums.Length];
                            for (int i = 0; i < nums.Length; i++) vals[i] = Float(nums[i]);
                            Icb.Add(vals);
                        }
                    d.Count = Icb.Count;
                    break;
                case DxbcAsmParser.DCL_SAMPLER:
                    d.Kind = "sampler";
                    d.Register = ctx.REG_S() == null ? 0 : IndexOf(ctx.REG_S().GetText());
                    break;
                case DxbcAsmParser.DCL_RESOURCE:
                case DxbcAsmParser.DCL_UAV:
                    d.Kind = ctx.DCL_RESOURCE() != null ? "texture" : "uav";
                    d.Register = reg == null ? 0 : IndexOf(reg.GetText());
                    ReadResource(ctx.Start, d);
                    if (ctx.sampleCount()?.number() is { } samples) d.Samples = Number(samples);
                    if (d.Structured && ctx.dclArgs() is { } stride)
                        foreach (var arg in stride.dclArg())
                            foreach (var atom in arg.dclAtom())
                                if (atom.number() != null) d.Stride = Number(atom.number());
                    break;
                case DxbcAsmParser.DCL_TGSM:
                    d.Kind = "groupshared";
                    if (reg == null) break;
                    d.Register = IndexOf(reg.GetText());
                    d.Structured = ctx.Start.Text == "dcl_tgsm_structured";
                    var dimensions = ctx.dclArgs()?.dclArg().SelectMany(x => x.dclAtom())
                                        .Select(a => a.number()).Where(n => n != null)
                                        .Select(Number).ToArray();
                    if (d.Structured && dimensions?.Length == 2)
                    {
                        d.Stride = dimensions[0];
                        long bytes = (long)d.Stride * dimensions[1];
                        if (d.Stride > 0 && d.Stride % 4 == 0 && bytes is > 0 and <= 32768)
                            d.Count = (int)(bytes / 4);
                    }
                    else if (!d.Structured && dimensions?.Length == 1 &&
                             dimensions[0] is > 0 and <= 32768 && dimensions[0] % 4 == 0)
                        d.Count = dimensions[0] / 4;
                    break;
                case DxbcAsmParser.DCL_THREADGROUP:
                    // `dcl_thread_group 8, 4, 1`: the compute kernel's numthreads.
                    d.Kind = "threadgroup";
                    var sizes = new List<int>();
                    foreach (var n in ctx.number()) sizes.Add(Number(n));
                    if (sizes.Count == 3) ThreadGroup = sizes.ToArray();
                    break;
                case DxbcAsmParser.DCL_INPUT:
                case DxbcAsmParser.DCL_INPUT_PS:
                case DxbcAsmParser.DCL_INPUT_SIV:
                case DxbcAsmParser.DCL_INPUT_SGV:
                case DxbcAsmParser.DCL_INPUT_PS_SIV:
                case DxbcAsmParser.DCL_INPUT_PS_SGV:
                    // `dcl_input vThreadID.xy`: the compute stage's system value,
                    // which shares the `v` register kind with the vertex inputs but is
                    // not one.  Its register index is meaningless (the operands are
                    // spelled by name), so the name is what the declaration carries.
                    d.Kind = "input";
                    var svOp = ctx.operand() == null ? null : OperandOf(ctx.operand());
                    if (svOp != null && svOp.Kind == RegKind.VSv)
                    {
                        d.Special = svOp.Special;
                        d.Register = -1;
                    }
                    else d.Register = svOp?.Index ?? 0;
                    break;
                case DxbcAsmParser.DCL_OUTPUT:
                case DxbcAsmParser.DCL_OUTPUT_SIV:
                case DxbcAsmParser.DCL_OUTPUT_SGV:
                    var outOp = ctx.operand();
                    if (outOp != null && OperandOf(outOp).Kind == RegKind.OSpecial)
                    {
                        d.Kind = "output_special";
                        d.Special = OperandOf(outOp).Special;
                        break;
                    }
                    d.Kind = "output";
                    d.Register = outOp == null ? 0 : OperandOf(outOp).Index;
                    break;
                default:
                    d.Kind = "other";
                    break;
            }
            Decls.Add(d);
        }

        private static int Number(DxbcAsmParser.NumberContext ctx)
        {
            if (ctx == null) return 0;
            string t = ctx.GetText();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return int.Parse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
        }

        private static int IndexOf(string tokenText)
        {
            int i = 0;
            while (i < tokenText.Length && (char.IsLetter(tokenText[i]))) i++;
            return int.TryParse(tokenText[i..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
        }

        // Only the declaration token names the resource. Type arguments and
        // operands cannot change the declaration's shape.
        private static void ReadResource(IToken token, Decl d)
        {
            int prefix = token.Type == DxbcAsmParser.DCL_RESOURCE ? "dcl_resource_".Length : "dcl_uav_".Length;
            foreach (var part in token.Text[prefix..].ToLowerInvariant().Split('_'))
            {
                switch (part)
                {
                    case "structured": d.Structured = true; break;
                    case "raw": d.RawBuffer = true; break;
                    case "texture1d": d.Dimension = 1; break;
                    case "texture2d": d.Dimension = 2; break;
                    case "texture3d": d.Dimension = 3; break;
                    case "texturecube": d.Dimension = 4; break;
                    case "texture2darray": d.Dimension = 5; break;
                    case "texture1darray": d.Dimension = 6; break;
                    case "buffer": d.Dimension = 7; break;
                    case "texturecubearray": d.Dimension = 8; break;
                    case "texture2dms": d.Dimension = 2; d.Ms = true; break;
                    case "texture2dmsarray":
                    case "texture2darrayms": d.Dimension = 5; d.Ms = true; break;
                }
            }
            if (d.Dimension == 0) d.Dimension = 2;
        }

        // ---------------------------------------------------------- instructions

        private void ReadInstruction(DxbcAsmParser.InstructionContext ctx, Data.DxbcDisassembly source,
                                     ref int bound)
        {
            var header = ctx.opcodeHeader();
            if (header == null) return;

            var ins = new Instruction { Raw = Text(ctx) };
            var identifiers = header.IDENT();
            ins.Opcode = DecodeOpcode(identifiers[0].GetText(), ins);
            if (identifiers.Length > 1) DecodeOpcode(identifiers[1].GetText(), ins);

            var list = ctx.operandList();
            if (list != null)
            {
                foreach (var op in list.operand())
                {
                    uint[] words = null;
                    if (source.Immediates != null)
                    {
                        var literal = op.operandAtom()?.literal();
                        bool immediate = source.Immediates.TryGetValue((Code.Count, ins.Args.Count), out words);
                        if (immediate != (literal != null && literal.DOUBLE_LIT() == null) ||
                            immediate && words.Length != literal.number().Length)
                            throw new InvalidOperationException(
                                $"DXBC operand mismatch at instruction {Code.Count}, argument {ins.Args.Count}.");
                        if (immediate) ++bound;
                    }
                    ins.Args.Add(OperandOf(op, words));
                }
            }

            Code.Add(ins);
        }

        /// <summary>
        /// `sample_indexable(texture2d)(float,float,float,float)` -> `sample`;
        /// `add_sat` -> `add` with Saturate set.  Keeping the base name is what
        /// lets one handler serve the indexable/non-indexable spellings of the
        /// same instruction.
        /// </summary>
        private static string DecodeOpcode(string symbol, Instruction ins)
        {
            // The grammar separates type groups and the optional trailing
            // modifier token. Opcode stems may themselves contain underscores.
            int split;
            while ((split = symbol.LastIndexOf('_')) >= 0)
            {
                switch (symbol[(split + 1)..].ToLowerInvariant())
                {
                    case "indexable": break;
                    case "uint": ins.Result = QueryResult.UInt; break;
                    case "int": ins.Result = QueryResult.Int; break;
                    case "rcpfloat": ins.Result = QueryResult.ReciprocalFloat; break;
                    case "sat": ins.Saturate = true; break;
                    case "precise": ins.Precise = true; break;
                    default: return symbol;
                }
                symbol = symbol[..split];
            }
            return symbol;
        }

        internal static Operand OperandOf(DxbcAsmParser.OperandContext ctx, uint[] words = null)
        {
            var o = new Operand { Raw = ctx.GetText(), Negate = ctx.MINUS() != null };
            o.Abs = ctx.PIPE() != null && ctx.PIPE().Length > 0;

            var atom = ctx.operandAtom();
            if (atom == null) return o;
            if (atom.NULL() != null) { o.Kind = RegKind.Null; return o; }

            var lit = atom.literal();
            if (lit != null)
            {
                o.Kind = RegKind.Literal;
                if (lit.DOUBLE_LIT() != null)
                {
                    // A double occupies two little-endian lanes. A scalar immediate
                    // supplies both pairs of a four-word DXBC register.
                    var values = lit.doubleNumber();
                    o.LitBits = new uint[4];
                    for (int i = 0; i < values.Length; i++)
                    {
                        var value = values[i];
                        string magnitude = value.LONG_NUMBER()?.GetText()[..^1] ?? value.NUMBER()?.GetText();
                        if (!double.TryParse(magnitude, NumberStyles.Float, CultureInfo.InvariantCulture, out double n))
                            throw new FormatException("Invalid DXBC double immediate.");
                        ulong bits = BitConverter.DoubleToUInt64Bits(value.MINUS() == null ? n : -n);
                        o.LitBits[2*i] = unchecked((uint)bits);
                        o.LitBits[2*i+1] = (uint)(bits >> 32);
                    }
                    if (values.Length == 1) Array.Copy(o.LitBits, 0, o.LitBits, 2, 2);
                    o.Lit = Array.ConvertAll(o.LitBits, BitConverter.UInt32BitsToSingle);
                    return o;
                }
                var numbers = lit.number();
                if (words != null)
                {
                    o.LitBits = words;
                    o.Lit = Array.ConvertAll(words, BitConverter.UInt32BitsToSingle);
                    o.IntLit = words.Any(word => word != 0) && numbers.All(Integral) &&
                               numbers.Select(Bits).SequenceEqual(words);
                    return o;
                }
                o.Lit = new float[numbers.Length];
                o.LitBits = new uint[numbers.Length];
                o.IntLit = numbers.Length > 0;
                for (int i = 0; i < numbers.Length; i++)
                {
                    o.Lit[i] = Float(numbers[i]);
                    o.LitBits[i] = Bits(numbers[i]);
                    if (!Integral(numbers[i])) o.IntLit = false;
                }
                return o;
            }

            var reg = atom.register();
            var token = reg?.regToken();
            if (token == null)
            {
                // A declaration whose operand does not start with a register (a
                // `dcl_*` spelling this grammar's register rule does not cover).
                // One unreadable declaration must not take the whole program down:
                // the declaration is skipped and the body still translates.
                o.Kind = RegKind.Null;
                return o;
            }
            string text = token.GetText();
            o.Kind = KindOf(token.Start.Type);
            o.Index = IndexOf(text);
            if (o.Kind == RegKind.OSpecial || o.Kind == RegKind.VSv) o.Special = text;
            o.Swizzle = reg.SWIZZLE()?.GetText();
            var idx = reg.indexExpr();
            if (idx != null)
            {
                if (idx.register() is { } address)
                {
                    string symbol = address.regToken().GetText();
                    char lane = address.SWIZZLE()?.GetText()[1] ?? 'x';
                    o.Relative = new Operand.Address(KindOf(address.regToken().Start.Type), IndexOf(symbol), symbol, lane,
                        idx.number() is { } offset ? Number(offset) : 0);
                }
                // A register inside the brackets means a RUNTIME row index
                // (`cb1[r1.x + 25]`); the trailing `+ 25` is a direct child of
                // `indexExpr`, so reading `number()` alone would take 25 as a
                // constant row and silently pin a dynamic read to one row.
                if (idx.register() == null)
                {
                    var num = idx.number();
                    if (num != null) o.Row = Number(num);
                }
            }
            return o;
        }

        /// <summary>The line as it was written, spacing preserved.</summary>
        private string Text(ParserRuleContext ctx) =>
            Source.Substring(ctx.Start.StartIndex, ctx.Stop.StopIndex - ctx.Start.StartIndex + 1);

        /// <summary>Was this number printed as a plain integer (`1`, not `1.0`)?</summary>
        private static bool Integral(DxbcAsmParser.NumberContext ctx)
        {
            string t = ctx.GetText();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return false;
            return t.Length > 0 && t.All(c => char.IsDigit(c) || c == '-' || c == '+');
        }

        private static uint Bits(DxbcAsmParser.NumberContext ctx)
        {
            string t = ctx.GetText();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return uint.TryParse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                                     out uint hex) ? hex : 0u;
            bool integral = t.Length > 0 && t.All(c => char.IsDigit(c) || c == '-' || c == '+');
            if (integral &&
                long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v))
                return unchecked((uint)v);
            return BitConverter.SingleToUInt32Bits(Float(ctx));
        }

        private static float Float(DxbcAsmParser.NumberContext ctx)
        {
            string t = ctx.GetText();
            // `0x3f800000` in a DXBC literal is a bit pattern, not a number: the
            // value it stands for is the float those 32 bits spell.  Reading it as
            // an integer and then converting loses that entirely -- 0x3f800000 is
            // 1.0f, but as an integer it is 1065353216, and `asuint` of the result
            // is a different bit pattern, so a mask like `and r, r, l(0x3f800000)`
            // ends up clearing the value instead of keeping it.
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!uint.TryParse(t[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture,
                                   out uint bits)) return 0f;
                return BitConverter.Int32BitsToSingle(unchecked((int)bits));
            }
            return float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
        }

        private static RegKind KindOf(int type) => type switch
        {
            DxbcAsmLexer.REG_CB => RegKind.Cb,
            DxbcAsmLexer.REG_ICB => RegKind.Icb,
            DxbcAsmLexer.REG_R => RegKind.R,
            DxbcAsmLexer.REG_V or DxbcAsmLexer.REG_V_INDEXED => RegKind.V,
            DxbcAsmLexer.REG_V_SYSTEM => RegKind.VSv,
            DxbcAsmLexer.REG_O => RegKind.O,
            DxbcAsmLexer.REG_ONAME => RegKind.OSpecial,
            DxbcAsmLexer.REG_T => RegKind.T,
            DxbcAsmLexer.REG_S => RegKind.S,
            DxbcAsmLexer.REG_U => RegKind.U,
            DxbcAsmLexer.REG_X => RegKind.X,
            DxbcAsmLexer.REG_A => RegKind.A,
            DxbcAsmLexer.REG_G => RegKind.G,
            DxbcAsmLexer.REG_M => RegKind.M,
            _ => RegKind.Null
        };
    }
}
