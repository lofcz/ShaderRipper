using System;
using System.Collections.Generic;
using System.Globalization;

namespace ShaderRipper.Ast
{
    /// <summary>One row of a DXBC input/output signature block.</summary>
    internal sealed class SigEntry
    {
        public string Name;
        public int Index;
        public string Mask;
        public int Register;
        public string SysValue;
        public string Format;
        public string Used;

        public bool IsSystem => SysValue != null &&
                                !SysValue.Equals("NONE", StringComparison.OrdinalIgnoreCase);

        /// <summary>Component count implied by the declaration mask.</summary>
        public int Comps => string.IsNullOrEmpty(Mask) ? 4 : Mask.Length;

        public string HlslType => Comps == 1 ? "float" : "float" + Comps;
    }

    /// <summary>
    /// Reads the input and output signature tables that D3DDisassemble emits as
    /// leading comments.
    ///
    /// Only parsed COMMENT tokens are eligible. The table's sparse masks
    /// contain spaces between lanes, unlike ordinary DXBC swizzles.
    /// </summary>
    internal static class SignatureReader
    {
        public static void Read(IEnumerable<DxbcAsmParser.LineContext> lines, Module m)
        {
            List<SigEntry> section = null;
            foreach (var line in lines)
            {
                if (line.content()?.COMMENT() is not { } comment) continue;
                string[] fields = comment.GetText()[2..].Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0) continue;
                if (fields.Length == 2 && fields[1].TrimEnd(':').Equals("signature", StringComparison.OrdinalIgnoreCase))
                {
                    section = fields[0].ToLowerInvariant() switch
                    {
                        "input" => m.InputSig ??= new List<SigEntry>(),
                        "output" => m.OutputSig ??= new List<SigEntry>(),
                        _ => null
                    };
                    continue;
                }
                if (section == null || fields[0] == "Name" || fields[0][0] == '-') continue;
                if (ParseRow(fields) is { } entry) section.Add(entry);
                else section = null;
            }
        }

        private static SigEntry ParseRow(string[] fields)
        {
            static bool Integer(string token, out int n) =>
                int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out n);
            int i = 2;
            string Mask()
            {
                string result = "";
                while (i < fields.Length && fields[i].All(c => c is 'x' or 'y' or 'z' or 'w'))
                    result += fields[i++];
                return result;
            }

            if (fields.Length < 6 || !Integer(fields[1], out int index)) return null;
            string mask = Mask();
            if (mask.Length is 0 or > 4 || i + 3 > fields.Length || !Integer(fields[i++], out int register)) return null;
            var entry = new SigEntry
            {
                Name = fields[0], Index = index, Mask = mask, Register = register,
                SysValue = fields[i++], Format = fields[i++], Used = Mask()
            };
            return i == fields.Length && entry.Used.Length <= 4 ? entry : null;
        }
    }
}
