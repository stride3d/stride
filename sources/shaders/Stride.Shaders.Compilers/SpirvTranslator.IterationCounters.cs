// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using static Stride.Shaders.Spirv.Specification;

namespace Stride.Shaders.Compilers;

public partial record struct SpirvTranslator
{
    /// <summary>
    /// Gives each for or while loop with a <c>MaxIterations</c> count (<c>[unroll(n)]</c>) a counter that ends it after that many
    /// iterations. SPIRV-Cross writes <c>[unroll]</c> without the count, and FXC can't unroll a loop whose bound it can't find, such
    /// as a cbuffer value; with the counter, the bound is in the code. FXC and DXC also end an <c>[unroll(n)]</c> loop after n
    /// iterations.
    /// </summary>
    /// <returns>The module itself when it has no such loop.</returns>
    private static ReadOnlyMemory<uint> AddIterationCounters(ReadOnlyMemory<uint> module)
    {
        var words = module.Span;
        var instructions = new List<(int Offset, Op Op)>();
        var hasCount = false;
        for (var w = HeaderSize; w < words.Length;)
        {
            var wordCount = (int)(words[w] >> 16);
            if (wordCount == 0)
                break;
            var op = (Op)(words[w] & 0xFFFF);
            instructions.Add((w, op));
            hasCount |= op == Op.OpLoopMerge && (words[w + 3] & (uint)LoopControlMask.MaxIterations) != 0;
            w += wordCount;
        }
        if (!hasCount)
            return module;

        var rewriter = new IterationCounterRewriter(words, instructions);
        return rewriter.Rewrite();
    }

    private const int HeaderSize = 5;

    private sealed class IterationCounterRewriter
    {
        private readonly uint[] words;
        private readonly List<(int Offset, Op Op)> instructions;
        private uint bound;

        // Words to insert before an instruction (by index), and words to change in place
        private readonly Dictionary<int, List<uint>> insertions = [];
        private readonly Dictionary<int, uint> replacements = [];
        private readonly List<uint> globals = [];

        private uint intType, boolType, zero, one;
        private readonly Dictionary<uint, uint> countConstants = [];

        private sealed class Block(uint label, int first, int last)
        {
            public uint Label { get; } = label;
            public int First { get; } = first;
            public int Last { get; } = last;
            public List<uint> Successors { get; } = [];
            public List<Block> Predecessors { get; } = [];
        }

        public IterationCounterRewriter(ReadOnlySpan<uint> words, List<(int Offset, Op Op)> instructions)
        {
            this.words = words.ToArray();
            this.instructions = instructions;
            bound = words[3];
        }

        public ReadOnlyMemory<uint> Rewrite()
        {
            var firstFunction = instructions.FindIndex(x => x.Op == Op.OpFunction);
            foreach (var (offset, op) in instructions.Take(firstFunction))
            {
                if (op == Op.OpTypeInt && words[offset + 2] == 32 && words[offset + 3] == 1)
                    intType = words[offset + 1];
                else if (op == Op.OpTypeBool)
                    boolType = words[offset + 1];
            }

            for (var i = firstFunction; i < instructions.Count; i++)
            {
                if (instructions[i].Op != Op.OpFunction)
                    continue;
                var end = instructions.FindIndex(i, x => x.Op == Op.OpFunctionEnd);
                RewriteFunction(i, end);
                i = end;
            }

            var result = new List<uint>(words.Length + globals.Count + insertions.Values.Sum(x => x.Count));
            result.AddRange(words.AsSpan(0, HeaderSize));
            result[3] = bound;
            for (var i = 0; i < instructions.Count; i++)
            {
                if (i == firstFunction)
                    result.AddRange(globals);
                if (insertions.TryGetValue(i, out var inserted))
                    result.AddRange(inserted);
                var offset = instructions[i].Offset;
                var wordCount = (int)(words[offset] >> 16);
                for (var w = offset; w < offset + wordCount; w++)
                    result.Add(replacements.TryGetValue(w, out var replacement) ? replacement : words[w]);
            }
            return result.ToArray();
        }

        private void RewriteFunction(int start, int end)
        {
            var blocks = new Dictionary<uint, Block>();
            for (var i = start; i < end; i++)
            {
                if (instructions[i].Op != Op.OpLabel)
                    continue;
                var last = i + 1;
                while (!IsTerminator(instructions[last].Op))
                    last++;
                var block = new Block(words[instructions[i].Offset + 1], i, last);
                block.Successors.AddRange(Successors(last));
                blocks.Add(block.Label, block);
                i = last;
            }
            foreach (var block in blocks.Values)
            {
                foreach (var successor in block.Successors)
                    blocks[successor].Predecessors.Add(block);
            }

            foreach (var header in blocks.Values)
            {
                var loopMerge = header.Last - 1;
                if (instructions[loopMerge].Op == Op.OpLoopMerge && (words[instructions[loopMerge].Offset + 3] & (uint)LoopControlMask.MaxIterations) != 0)
                    AddCounter(blocks, header, loopMerge);
            }
        }

        private void AddCounter(Dictionary<uint, Block> blocks, Block header, int loopMerge)
        {
            var offset = instructions[loopMerge].Offset;
            var merge = words[offset + 1];
            var control = words[offset + 3];
            // The literals of DependencyLength and MinIterations come before that of MaxIterations
            var maxIterations = words[offset + 4 + (int)uint.PopCount(control & (uint)(LoopControlMask.DependencyLength | LoopControlMask.MinIterations))];

            // The exit test of a for or a while is in the header. SPIRV-Cross writes other loops (do-while, a loop that ends with
            // a break) as for (;;), which FXC doesn't unroll even with a counter: they keep their count in the SPIR-V only.
            var terminator = instructions[header.Last].Offset;
            if ((Op)(words[terminator] & 0xFFFF) != Op.OpBranchConditional || (words[terminator + 2] == merge) == (words[terminator + 3] == merge)
                || FindBackEdgeBlock(blocks, header, words[offset + 2]) is not { } backEdge)
                return;

            EnsureTypes();
            var count = CountConstant(maxIterations);
            var counter = bound++;
            var next = bound++;

            // counter = 0 when the loop starts, next = counter + 1 on the back edge
            var phi = new List<uint> { Instruction(Op.OpPhi, 3 + 2 * header.Predecessors.Count), intType, counter };
            foreach (var predecessor in header.Predecessors)
            {
                phi.Add(predecessor == backEdge ? next : zero);
                phi.Add(predecessor.Label);
            }
            Insert(header.First + 1, phi);
            Insert(BeforeMerge(backEdge), [Instruction(Op.OpIAdd, 5), intType, next, counter, one]);

            // Stay in the loop while the iterations done are fewer than the count
            var stayWhenTrue = words[terminator + 3] == merge;
            var condition = words[terminator + 1];
            var compare = bound++;
            var combined = bound++;
            var (compareOp, combineOp) = stayWhenTrue ? (Op.OpSLessThan, Op.OpLogicalAnd) : (Op.OpSGreaterThanEqual, Op.OpLogicalOr);
            Insert(loopMerge, [Instruction(compareOp, 5), boolType, compare, counter, count, Instruction(combineOp, 5), boolType, combined, condition, compare]);
            replacements[terminator + 1] = combined;
        }

        // The block of the continue construct that branches back to the header
        private static Block? FindBackEdgeBlock(Dictionary<uint, Block> blocks, Block header, uint continueTarget)
        {
            if (continueTarget == header.Label)
                return header;
            var visited = new HashSet<uint> { continueTarget };
            var pending = new Stack<uint>();
            pending.Push(continueTarget);
            while (pending.TryPop(out var label))
            {
                var block = blocks[label];
                if (header.Predecessors.Contains(block))
                    return block;
                foreach (var successor in block.Successors)
                {
                    if (successor != header.Label && visited.Add(successor))
                        pending.Push(successor);
                }
            }
            return null;
        }

        // Where an instruction goes at the end of a block: before its terminator, and before the merge instruction that precedes it
        private int BeforeMerge(Block block)
            => instructions[block.Last - 1].Op is Op.OpLoopMerge or Op.OpSelectionMerge ? block.Last - 1 : block.Last;

        private void EnsureTypes()
        {
            if (intType == 0)
            {
                intType = bound++;
                globals.AddRange([Instruction(Op.OpTypeInt, 4), intType, 32, 1]);
            }
            if (boolType == 0)
            {
                boolType = bound++;
                globals.AddRange([Instruction(Op.OpTypeBool, 2), boolType]);
            }
            if (zero == 0)
            {
                zero = CountConstant(0);
                one = CountConstant(1);
            }
        }

        private uint CountConstant(uint value)
        {
            if (!countConstants.TryGetValue(value, out var constant))
            {
                constant = bound++;
                globals.AddRange([Instruction(Op.OpConstant, 4), intType, constant, value]);
                countConstants.Add(value, constant);
            }
            return constant;
        }

        private void Insert(int instruction, List<uint> inserted)
        {
            if (!insertions.TryGetValue(instruction, out var list))
                insertions.Add(instruction, list = []);
            list.AddRange(inserted);
        }

        private IEnumerable<uint> Successors(int terminator)
        {
            var offset = instructions[terminator].Offset;
            var wordCount = (int)(words[offset] >> 16);
            switch (instructions[terminator].Op)
            {
                case Op.OpBranch:
                    yield return words[offset + 1];
                    break;
                case Op.OpBranchConditional:
                    yield return words[offset + 2];
                    if (words[offset + 3] != words[offset + 2])
                        yield return words[offset + 3];
                    break;
                case Op.OpSwitch:
                    // Default, then (literal, label) pairs: the selectors of SDSL are 32-bit
                    var targets = new HashSet<uint> { words[offset + 2] };
                    for (var w = offset + 4; w < offset + wordCount; w += 2)
                        targets.Add(words[w]);
                    foreach (var target in targets)
                        yield return target;
                    break;
            }
        }

        private static bool IsTerminator(Op op)
            => op is Op.OpBranch or Op.OpBranchConditional or Op.OpSwitch or Op.OpReturn or Op.OpReturnValue or Op.OpKill
                or Op.OpUnreachable or Op.OpTerminateInvocation;

        private static uint Instruction(Op op, int wordCount) => (uint)wordCount << 16 | (uint)op;
    }
}
