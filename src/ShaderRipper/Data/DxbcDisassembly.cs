using DXDecompiler;
using DXDecompiler.Chunks.Shex;

namespace ShaderRipper.Data;

/// <summary>
/// The printed assembly and the original words share instruction and operand indices.
/// The disassembler can print the same "1" for 0x00000001, 0x3f800000 and 0x3f800002.
/// Only the shader bytecode can disambiguate them.
/// </summary>
internal sealed class DxbcDisassembly
{
    public string Text { get; }
    public int? InstructionCount { get; }
    public IReadOnlyDictionary<(int Instruction, int Operand), uint[]> Immediates { get; }

    internal DxbcDisassembly(string text, BytecodeContainer container = null)
    {
        Text = text;
        if (container?.Shader == null) return;
        var literals = new Dictionary<(int, int), uint[]>();
        int index = 0;
        foreach (var instruction in container.Shader.InstructionTokens)
        {
            for (int i = 0; i < instruction.Operands.Count; ++i)
            {
                var operand = instruction.Operands[i];
                if (operand?.OperandType != OperandType.Immediate32) continue;
                var words = operand.ImmediateValues;
                literals[(index, i)] = operand.NumComponents switch
                {
                    1 => [unchecked((uint)words.Int0)],
                    4 => [unchecked((uint)words.Int0), unchecked((uint)words.Int1),
                          unchecked((uint)words.Int2), unchecked((uint)words.Int3)],
                    _ => throw new InvalidOperationException("Unsupported DXBC immediate width.")
                };
            }
            ++index;
        }
        InstructionCount = index;
        Immediates = literals;
    }
}
