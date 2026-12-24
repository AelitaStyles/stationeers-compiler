// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Stationeers.Compiler;

/// <summary>
/// Per-block mini E-Graph (equality saturation with union-find and cost extraction) and
/// exception-safe bounded enumerative superoptimiser for pure IC10 scalar slices.
/// </summary>
internal static class Ic10EGraph {
	private const int MaxNodesPerBlock = 128;
	private const int MaxSaturationRounds = 4;

	private static readonly double[] SuperoptTestVector = {
		double.NaN, double.PositiveInfinity, double.NegativeInfinity,
		0.0, -0.0, 1.0, -1.0, 0.5, -0.5, 2.0, -2.0, 3.0, -3.0,
		0.25, -0.25, 0.75, -0.75, 0.001, -0.001, 10.0, -10.0,
		42.5, -42.5, 100.0, -100.0, 3.141592653589793, -3.141592653589793,
		255.0, -255.0, 1000.0, -1000.0, 65535.0
	};

	private static double BoolToDouble(bool cond) => cond ? 1.0 : 0.0;

	private static readonly (string Op, Func<double, double> Fn)[] UnarySynthesisCandidates = {
		("abs", x => Math.Abs(x)),
		("sgn", EvalSign),
		("floor", x => Math.Floor(x)),
		("ceil", x => Math.Ceiling(x)),
		("round", x => Math.Round(x)),
		("trunc", x => Math.Truncate(x)),
		("seqz", x => BoolToDouble(Ic10Isa.IsZero(x))),
		("snez", x => BoolToDouble(!Ic10Isa.IsZero(x))),
		("sltz", x => BoolToDouble(x < 0.0)),
		("sgtz", x => BoolToDouble(x > 0.0)),
		("slez", x => BoolToDouble(x <= 0.0)),
		("sgez", x => BoolToDouble(x >= 0.0)),
		("snan", x => BoolToDouble(double.IsNaN(x))),
		("snanz", x => BoolToDouble(!double.IsNaN(x)))
	};

	private static double EvalSign(double x) {
		if (x > 0.0) return 1.0;
		if (x < 0.0) return -1.0;
		return 0.0;
	}

	/// <summary>Single expression node inside a <see cref="MiniEGraph"/> e-class.</summary>
	private sealed class ENode {
		public string Op; // "__input", "__const", or IC10 opcode
		public int InputReg = -1;
		public double ConstVal;
		public int[] Children = Array.Empty<int>();
	}

	/// <summary>Lightweight per-block equality-saturation e-graph with union-find and cost extraction.</summary>
	private sealed class MiniEGraph {
		private readonly List<int> _parent = new();
		private readonly List<List<ENode>> _classes = new();
		private readonly Dictionary<string, int> _hashCons = new(StringComparer.Ordinal);
		public int TotalNodes { get; private set; }

		/// <summary>Returns the canonical representative e-class ID for <paramref name="id"/> with path compression.</summary>
		public int Find(int id) {
			while (_parent[id] != id) {
				_parent[id] = _parent[_parent[id]];
				id = _parent[id];
			}
			return id;
		}

		/// <summary>Interns <paramref name="node"/> into the e-graph, returning its existing or new e-class ID.</summary>
		public int AddNode(ENode node) {
			if (TotalNodes >= MaxNodesPerBlock) return -1;
			for (int i = 0; i < node.Children.Length; i++) {
				node.Children[i] = Find(node.Children[i]);
			}
			string key = MakeKey(node);
			if (_hashCons.TryGetValue(key, out int existing)) {
				return Find(existing);
			}
			int id = _parent.Count;
			_parent.Add(id);
			_classes.Add(new List<ENode> { node });
			_hashCons[key] = id;
			TotalNodes++;
			return id;
		}

		/// <summary>Merges e-classes <paramref name="a"/> and <paramref name="b"/>.</summary>
		public void Union(int a, int b) {
			a = Find(a);
			b = Find(b);
			if (a == b) return;
			_parent[b] = a;
			_classes[a].AddRange(_classes[b]);
			_classes[b].Clear();
		}

		/// <summary>Returns all e-nodes currently belonging to the e-class of <paramref name="classId"/>.</summary>
		public List<ENode> GetNodes(int classId) => _classes[Find(classId)];
		public int ClassCount => _classes.Count;

		/// <summary>Retrieves a constant value from <paramref name="classId"/> if a constant e-node is present.</summary>
		public bool TryGetConst(int classId, out double val) {
			List<ENode> nodes = GetNodes(classId);
			for (int i = 0; i < nodes.Count; i++) {
				if (nodes[i].Op == "__const") {
					val = nodes[i].ConstVal;
					return true;
				}
			}
			val = 0.0;
			return false;
		}

		/// <summary>Computes the minimum-cost representative node for every e-class.</summary>
		public (int Cost, ENode BestNode)[] ExtractBest() {
			int n = _classes.Count;
			(int Cost, ENode BestNode)[] best = new (int, ENode)[n];
			for (int i = 0; i < n; i++) best[i] = (1000000, null);

			bool changed = true;
			int guard = 0;
			while (changed && guard++ < 16) {
				changed = RunExtractPass(best);
			}
			return best;
		}

		private bool RunExtractPass((int Cost, ENode BestNode)[] best) {
			bool changed = false;
			for (int c = 0; c < _classes.Count; c++) {
				if (Find(c) != c) continue;
				changed |= RelaxClassBest(c, _classes[c], best);
			}
			return changed;
		}

		private bool RelaxClassBest(int classId, List<ENode> nodes, (int Cost, ENode BestNode)[] best) {
			bool changed = false;
			for (int i = 0; i < nodes.Count; i++) {
				if (TryComputeNodeCost(nodes[i], best, out int cost) && cost < best[classId].Cost) {
					best[classId] = (cost, nodes[i]);
					changed = true;
				}
			}
			return changed;
		}

		private bool TryComputeNodeCost(ENode node, (int Cost, ENode BestNode)[] best, out int cost) {
			cost = (node.Op == "__input" || node.Op == "__const") ? 0 : 1;
			for (int k = 0; k < node.Children.Length; k++) {
				int childCost = best[Find(node.Children[k])].Cost;
				if (childCost >= 1000000) return false;
				cost += childCost;
			}
			return true;
		}

		/// <summary>Builds a hash-consing key for a canonicalised e-node.</summary>
		private static string MakeKey(ENode node) {
			if (node.Op == "__input") return "I:" + node.InputReg;
			if (node.Op == "__const") return "C:" + BitConverter.DoubleToInt64Bits(node.ConstVal);
			if (node.Children.Length == 1) return $"{node.Op}({node.Children[0]})";
			if (node.Children.Length == 2) return $"{node.Op}({node.Children[0]},{node.Children[1]})";
			if (node.Children.Length == 3) return $"{node.Op}({node.Children[0]},{node.Children[1]},{node.Children[2]})";
			return node.Op;
		}
	}

	/// <summary>Runs mini e-graph equality saturation and bounded superoptimisation. Returns <c>true</c> if IR changed.</summary>
	public static bool Run(Ic10Program program) {
		if (program.HasIndirectRegisters || program.HasDynamicJumps || program.Instructions.Count < 2) return false;
		bool changed = false;
		changed |= SaturatePureSlices(program);
		changed |= SuperoptimiseSlices(program);
		return changed;
	}

	/// <summary>
	/// Builds a mini e-graph over pure single-output slices (2..6 instructions), saturates with
	/// exact IC10 rewrite rules, and replaces the slice whenever extraction yields strictly fewer lines.
	/// </summary>
	public static bool SaturatePureSlices(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		bool changed = false;

		for (int start = 0; start + 1 < insns.Count; start++) {
			if (IsPureEGraphInsn(insns[start]) && TrySaturateSliceAt(insns, start, liveness)) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool TrySaturateSliceAt(List<Ic10Instruction> insns, int start, Ic10Cfg.LivenessInfo liveness) {
		for (int len = Math.Min(4, insns.Count - start); len >= 2; len--) {
			int end = start + len - 1;
			if (!IsPureSliceRange(insns, start, end)) continue;

			int outReg = insns[end].Args[0].RegisterIndex;
			if (HasLiveIntermediateTemp(insns, start, end, outReg, liveness.LiveOut[end])) continue;

			if (TrySaturateAndExtract(insns, start, len, outReg, out List<Ic10Instruction> replacement) && replacement.Count < len) {
				insns.RemoveRange(start, len);
				insns.InsertRange(start, replacement);
				return true;
			}
		}
		return false;
	}

	private static bool IsPureSliceRange(List<Ic10Instruction> insns, int start, int end) {
		for (int k = start; k <= end; k++) {
			if (!IsPureEGraphInsn(insns[k])) return false;
		}
		return true;
	}

	private static bool HasLiveIntermediateTemp(List<Ic10Instruction> insns, int start, int end, int outReg, uint liveOutAtEnd) {
		uint writtenInSlice = 0u;
		for (int k = start; k <= end; k++) {
			writtenInSlice |= 1u << insns[k].Args[0].RegisterIndex;
		}
		uint deadMask = writtenInSlice & ~(1u << outReg);
		return (liveOutAtEnd & deadMask) != 0u;
	}

	/// <summary>
	/// Bounded enumerative superoptimiser: searches exception-free 1-instruction IC10 replacements
	/// for 2..4 instruction single-input, single-output pure slices verified on 32 edge+random floats.
	/// </summary>
	public static bool SuperoptimiseSlices(Ic10Program program) {
		List<Ic10Instruction> insns = program.Instructions;
		Ic10Cfg.LivenessInfo liveness = Ic10Cfg.ComputeLiveness(program);
		bool changed = false;

		for (int start = 0; start + 1 < insns.Count; start++) {
			if (IsPureEGraphInsn(insns[start]) && TrySuperoptimiseSliceAt(insns, start, liveness)) {
				changed = true;
				liveness = Ic10Cfg.ComputeLiveness(program);
			}
		}
		return changed;
	}

	private static bool TrySuperoptimiseSliceAt(List<Ic10Instruction> insns, int start, Ic10Cfg.LivenessInfo liveness) {
		for (int len = Math.Min(4, insns.Count - start); len >= 2; len--) {
			int end = start + len - 1;
			if (!IsPureSliceRange(insns, start, end)) continue;
			if (!TryAnalyseSingleInputSlice(insns, start, end, liveness.LiveOut[end], out int inReg, out int outReg, out List<double> sliceConsts)) {
				continue;
			}
			if (TrySynthesiseSingleInstruction(insns, start, len, inReg, outReg, sliceConsts, out Ic10Instruction synth)) {
				insns.RemoveRange(start, len);
				insns.Insert(start, synth);
				return true;
			}
		}
		return false;
	}

	private static bool TryAnalyseSingleInputSlice(
		List<Ic10Instruction> insns,
		int start,
		int end,
		uint liveOutAtEnd,
		out int inReg,
		out int outReg,
		out List<double> sliceConsts
	) {
		inReg = -1;
		outReg = insns[end].Args[0].RegisterIndex;
		sliceConsts = new List<double>();
		uint writtenMask = 0u;
		uint readBeforeWrite = 0u;

		for (int k = start; k <= end; k++) {
			CollectSliceInputs(insns[k], writtenMask, ref readBeforeWrite, sliceConsts);
			writtenMask |= 1u << insns[k].Args[0].RegisterIndex;
		}

		if (PopCount(readBeforeWrite) != 1) return false;
		uint deadMask = writtenMask & ~(1u << outReg);
		if ((liveOutAtEnd & deadMask) != 0u) return false;

		inReg = FirstSetBit(readBeforeWrite);
		return true;
	}

	private static void CollectSliceInputs(
		Ic10Instruction insn,
		uint writtenMask,
		ref uint readBeforeWrite,
		List<double> sliceConsts
	) {
		for (int a = 1; a < insn.Args.Count; a++) {
			Ic10Operand op = insn.Args[a];
			if (op.IsRegister0To15) {
				int r = op.RegisterIndex;
				if ((writtenMask & (1u << r)) == 0u) readBeforeWrite |= 1u << r;
			} else if (op.IsNumber) {
				sliceConsts.Add(op.NumberValue);
			}
		}
	}

	/// <summary>Saturates a pure slice in a mini e-graph and extracts a shorter instruction sequence if found.</summary>
	private static bool TrySaturateAndExtract(
		List<Ic10Instruction> insns,
		int start,
		int len,
		int outReg,
		out List<Ic10Instruction> emitted
	) {
		emitted = null;
		MiniEGraph eg = new();
		if (!TryPopulateEGraph(eg, insns, start, len, outReg, out int rootClass)) return false;

		for (int round = 0; round < MaxSaturationRounds && eg.TotalNodes < MaxNodesPerBlock; round++) {
			ApplyExactRewrites(eg);
		}

		var best = eg.ExtractBest();
		rootClass = eg.Find(rootClass);
		if (best[rootClass].Cost >= len || best[rootClass].BestNode == null) return false;

		return TryEmitExtractedRoot(eg, best, rootClass, outReg, insns[start].Origin, out emitted);
	}

	private static bool TryPopulateEGraph(
		MiniEGraph eg,
		List<Ic10Instruction> insns,
		int start,
		int len,
		int outReg,
		out int rootClass
	) {
		rootClass = -1;
		Dictionary<int, int> regClass = new();
		for (int k = start; k < start + len; k++) {
			if (!TryAddInstructionToEGraph(eg, insns[k], regClass)) return false;
		}
		return regClass.TryGetValue(outReg, out rootClass);
	}

	private static bool TryAddInstructionToEGraph(MiniEGraph eg, Ic10Instruction cur, Dictionary<int, int> regClass) {
		int[] childIds = new int[cur.Args.Count - 1];
		for (int a = 1; a < cur.Args.Count; a++) {
			int cls = AddOperandToEGraph(eg, cur.Args[a], regClass);
			if (cls < 0) return false;
			childIds[a - 1] = cls;
		}

		int dstReg = cur.Args[0].RegisterIndex;
		if (cur.Opcode == "move" && childIds.Length == 1) {
			regClass[dstReg] = childIds[0];
			return true;
		}

		int resCls = eg.AddNode(new ENode { Op = cur.Opcode, Children = childIds });
		if (resCls < 0) return false;
		regClass[dstReg] = resCls;
		return true;
	}

	private static int AddOperandToEGraph(MiniEGraph eg, Ic10Operand op, Dictionary<int, int> regClass) {
		if (op.IsNumber) {
			return eg.AddNode(new ENode { Op = "__const", ConstVal = op.NumberValue });
		}
		if (!op.IsRegister0To15) return -1;

		int r = op.RegisterIndex;
		if (!regClass.TryGetValue(r, out int cls)) {
			cls = eg.AddNode(new ENode { Op = "__input", InputReg = r });
			if (cls >= 0) regClass[r] = cls;
		}
		return cls;
	}

	private static bool TryEmitExtractedRoot(
		MiniEGraph eg,
		(int Cost, ENode BestNode)[] best,
		int rootClass,
		int outReg,
		Ic10SourceLocation origin,
		out List<Ic10Instruction> emitted
	) {
		emitted = null;
		ENode rootNode = best[rootClass].BestNode;
		if (TryCreateLeafOperand(rootNode, out Ic10Operand leafSrc)) {
			emitted = new List<Ic10Instruction> {
				new() {
					Opcode = "move",
					Args = new List<Ic10Operand> { Ic10Operand.FromRegister(outReg), leafSrc },
					Origin = origin
				}
			};
			return true;
		}
		if (best[rootClass].Cost != 1) return false;
		return TryEmitSingleOpFromLeaves(eg, best, rootNode, outReg, origin, out emitted);
	}

	private static bool TryEmitSingleOpFromLeaves(
		MiniEGraph eg,
		(int Cost, ENode BestNode)[] best,
		ENode rootNode,
		int outReg,
		Ic10SourceLocation origin,
		out List<Ic10Instruction> emitted
	) {
		emitted = null;
		List<Ic10Operand> args = new(rootNode.Children.Length + 1) { Ic10Operand.FromRegister(outReg) };
		for (int c = 0; c < rootNode.Children.Length; c++) {
			ENode child = best[eg.Find(rootNode.Children[c])].BestNode;
			if (!TryCreateLeafOperand(child, out Ic10Operand argOp)) return false;
			args.Add(argOp);
		}
		emitted = new List<Ic10Instruction> {
			new() { Opcode = rootNode.Op, Args = args, Origin = origin }
		};
		return true;
	}

	private static bool TryCreateLeafOperand(ENode node, out Ic10Operand operand) {
		if (node != null && node.Op == "__input") {
			operand = Ic10Operand.FromRegister(node.InputReg);
			return true;
		}
		if (node != null && node.Op == "__const") {
			operand = Ic10Operand.FromNumber(node.ConstVal);
			return true;
		}
		operand = null;
		return false;
	}

	/// <summary>Applies exact algebraic, min/max, and clamp rewrite rules across the mini e-graph.</summary>
	private static void ApplyExactRewrites(MiniEGraph eg) {
		int classCount = eg.ClassCount;
		for (int c = 0; c < classCount && eg.TotalNodes < MaxNodesPerBlock; c++) {
			if (eg.Find(c) != c) continue;
			List<ENode> snapshot = new(eg.GetNodes(c));
			for (int i = 0; i < snapshot.Count && eg.TotalNodes < MaxNodesPerBlock; i++) {
				ApplyNodeRewrites(eg, c, snapshot[i]);
			}
		}
	}

	private static void ApplyNodeRewrites(MiniEGraph eg, int classId, ENode n) {
		switch (n.Op) {
			case "abs": RewriteAbsIdempotence(eg, classId, n); break;
			case "min": RewriteMinMaxNode(eg, classId, n, isMin: true); break;
			case "max": RewriteMinMaxNode(eg, classId, n, isMin: false); break;
			case "snez": RewriteSnezNode(eg, classId, n); break;
			case "seqz": RewriteSeqzNode(eg, classId, n); break;
			case "select": RewriteSelectNode(eg, classId, n); break;
			case "not": RewriteNotOrToNor(eg, classId, n); break;
			case "sub": RewriteDoubleNegation(eg, classId, n); break;
		}
	}

	private static void RewriteAbsIdempotence(MiniEGraph eg, int classId, ENode n) {
		if (n.Children.Length != 1) return;
		List<ENode> inners = new(eg.GetNodes(n.Children[0]));
		for (int i = 0; i < inners.Count; i++) {
			if (inners[i].Op == "abs") eg.Union(classId, n.Children[0]);
		}
	}

	private static void RewriteMinMaxNode(MiniEGraph eg, int classId, ENode n, bool isMin) {
		if (n.Children.Length != 2) return;
		if (eg.Find(n.Children[0]) == eg.Find(n.Children[1])) {
			eg.Union(classId, n.Children[0]);
		}
		TryUnionClamp(eg, classId, n.Children[0], n.Children[1], outerIsMin: isMin);
		TryUnionClamp(eg, classId, n.Children[1], n.Children[0], outerIsMin: isMin);
	}

	private static void RewriteSnezNode(MiniEGraph eg, int classId, ENode n) {
		if (n.Children.Length != 1) return;
		List<ENode> inners = new(eg.GetNodes(n.Children[0]));
		for (int i = 0; i < inners.Count; i++) {
			if (inners[i].Op == "snez" || inners[i].Op == "seqz") {
				eg.Union(classId, n.Children[0]);
			}
		}
	}

	private static void RewriteSeqzNode(MiniEGraph eg, int classId, ENode n) {
		if (n.Children.Length != 1) return;
		List<ENode> inners = new(eg.GetNodes(n.Children[0]));
		for (int i = 0; i < inners.Count; i++) {
			ENode inner = inners[i];
			if (inner.Op == "seqz") {
				UnionAddedNode(eg, classId, "snez", new[] { inner.Children[0] });
			} else if (inner.Op == "snez") {
				UnionAddedNode(eg, classId, "seqz", new[] { inner.Children[0] });
			}
		}
	}

	private static void RewriteSelectNode(MiniEGraph eg, int classId, ENode n) {
		if (n.Children.Length != 3) return;
		if (eg.Find(n.Children[1]) == eg.Find(n.Children[2])) {
			eg.Union(classId, n.Children[1]);
		}
		List<ENode> conds = new(eg.GetNodes(n.Children[0]));
		for (int i = 0; i < conds.Count; i++) {
			ENode cond = conds[i];
			if (cond.Op == "seqz") {
				UnionAddedNode(eg, classId, "select", new[] { cond.Children[0], n.Children[2], n.Children[1] });
			} else if (cond.Op == "snez") {
				UnionAddedNode(eg, classId, "select", new[] { cond.Children[0], n.Children[1], n.Children[2] });
			}
		}
	}

	private static void RewriteNotOrToNor(MiniEGraph eg, int classId, ENode n) {
		if (n.Children.Length != 1) return;
		List<ENode> inners = new(eg.GetNodes(n.Children[0]));
		for (int i = 0; i < inners.Count; i++) {
			ENode inner = inners[i];
			if (inner.Op == "or" && inner.Children.Length == 2) {
				UnionAddedNode(eg, classId, "nor", new[] { inner.Children[0], inner.Children[1] });
			}
		}
	}

	private static void RewriteDoubleNegation(MiniEGraph eg, int classId, ENode n) {
		if (n.Children.Length != 2 || !eg.TryGetConst(n.Children[0], out double z1) || !Ic10Isa.IsZero(z1)) return;
		List<ENode> inners = new(eg.GetNodes(n.Children[1]));
		for (int i = 0; i < inners.Count; i++) {
			ENode inner = inners[i];
			if (inner.Op == "sub" && inner.Children.Length == 2
				&& eg.TryGetConst(inner.Children[0], out double z2) && Ic10Isa.IsZero(z2)) {
				eg.Union(classId, inner.Children[1]);
			}
		}
	}

	private static void UnionAddedNode(MiniEGraph eg, int classId, string op, int[] children) {
		int rep = eg.AddNode(new ENode { Op = op, Children = children });
		if (rep >= 0) eg.Union(classId, rep);
	}

	/// <summary>Merges nested <c>min</c>/<c>max</c> bounds into a single <c>clamp</c> e-node when valid.</summary>
	private static void TryUnionClamp(MiniEGraph eg, int outerClass, int innerCand, int boundCand, bool outerIsMin) {
		if (!eg.TryGetConst(boundCand, out double outerBound) || double.IsNaN(outerBound)) return;
		string expectedInnerOp = outerIsMin ? "max" : "min";

		List<ENode> inners = new(eg.GetNodes(innerCand));
		for (int i = 0; i < inners.Count; i++) {
			ENode inner = inners[i];
			if (inner.Op == expectedInnerOp && inner.Children.Length == 2) {
				TryUnionClampSides(eg, outerClass, inner, boundCand, outerBound, outerIsMin);
			}
		}
	}

	/// <summary>Tries both child orderings of an inner <c>min</c>/<c>max</c> node to synthesise a <c>clamp</c>.</summary>
	private static void TryUnionClampSides(
		MiniEGraph eg,
		int outerClass,
		ENode inner,
		int boundCand,
		double outerBound,
		bool outerIsMin
	) {
		for (int side = 0; side < 2; side++) {
			TryUnionClampSide(eg, outerClass, inner.Children[side], inner.Children[1 - side], boundCand, outerBound, outerIsMin);
		}
	}

	/// <summary>Unions a <c>clamp(x, lo, hi)</c> node when the inner and outer constant bounds are ordered.</summary>
	private static void TryUnionClampSide(
		MiniEGraph eg,
		int outerClass,
		int innerBoundCls,
		int xCls,
		int boundCand,
		double outerBound,
		bool outerIsMin
	) {
		if (!eg.TryGetConst(innerBoundCls, out double innerBound) || double.IsNaN(innerBound)) {
			return;
		}
		(double lo, double hi, int loCls, int hiCls) = outerIsMin
			? (innerBound, outerBound, innerBoundCls, boundCand)
			: (outerBound, innerBound, boundCand, innerBoundCls);
		if (lo <= hi) {
			UnionAddedNode(eg, outerClass, "clamp", new[] { xCls, loCls, hiCls });
		}
	}

	/// <summary>Searches single-instruction IC10 candidates that match the slice across all probe inputs.</summary>
	private static bool TrySynthesiseSingleInstruction(
		List<Ic10Instruction> insns,
		int start,
		int len,
		int inReg,
		int outReg,
		List<double> sliceConsts,
		out Ic10Instruction synthesised
	) {
		synthesised = null;
		List<double> testInputs = BuildSuperoptInputs(sliceConsts);
		if (!TryEvaluateOriginalSlice(insns, start, len, inReg, outReg, testInputs, out double[] expected)) {
			return false;
		}

		List<double> pool = BuildCandidateConstantPool(sliceConsts);
		Ic10SourceLocation origin = insns[start].Origin;

		return TrySynthesiseConstantMove(testInputs, expected, pool, outReg, origin, out synthesised)
			|| TrySynthesiseIdentityMove(testInputs, expected, inReg, outReg, origin, out synthesised)
			|| TrySynthesiseUnaryOp(testInputs, expected, inReg, outReg, origin, out synthesised)
			|| TrySynthesiseTernaryOp(testInputs, expected, pool, inReg, outReg, origin, out synthesised);
	}

	private static List<double> BuildSuperoptInputs(List<double> sliceConsts) {
		List<double> testInputs = new(SuperoptTestVector.Length + sliceConsts.Count * 5);
		for (int t = 0; t < SuperoptTestVector.Length; t++) {
			testInputs.Add(SuperoptTestVector[t]);
		}
		for (int i = 0; i < sliceConsts.Count; i++) {
			double c = sliceConsts[i];
			if (double.IsNaN(c) || double.IsInfinity(c)) continue;
			double eps = Math.Max(Math.Abs(c) * 1e-6, 1e-12);
			testInputs.Add(c);
			testInputs.Add(-c);
			testInputs.Add(c * 0.5);
			testInputs.Add(c + eps);
			testInputs.Add(c - eps);
		}
		return testInputs;
	}

	private static bool TryEvaluateOriginalSlice(
		List<Ic10Instruction> insns,
		int start,
		int len,
		int inReg,
		int outReg,
		List<double> testInputs,
		out double[] expected
	) {
		expected = new double[testInputs.Count];
		double[] regs = new double[16];
		for (int t = 0; t < testInputs.Count; t++) {
			if (!TryEvaluateSliceForInput(insns, start, len, inReg, outReg, testInputs[t], regs, out expected[t])) {
				return false;
			}
		}
		return true;
	}

	private static bool TryEvaluateSliceForInput(
		List<Ic10Instruction> insns,
		int start,
		int len,
		int inReg,
		int outReg,
		double input,
		double[] regs,
		out double output
	) {
		Array.Clear(regs, 0, regs.Length);
		regs[inReg] = input;
		for (int k = start; k < start + len; k++) {
			if (!TryEvalInsn(insns[k], regs)) {
				output = 0.0;
				return false;
			}
		}
		output = regs[outReg];
		return true;
	}

	private static List<double> BuildCandidateConstantPool(List<double> sliceConsts) {
		List<double> pool = new() { 0.0, 1.0, -1.0 };
		for (int i = 0; i < sliceConsts.Count && pool.Count < 8; i++) {
			double c = sliceConsts[i];
			if (!double.IsNaN(c) && !double.IsInfinity(c) && !pool.Contains(c)) pool.Add(c);
		}
		return pool;
	}

	private static bool TrySynthesiseConstantMove(
		List<double> testInputs,
		double[] expected,
		List<double> pool,
		int outReg,
		Ic10SourceLocation origin,
		out Ic10Instruction synthesised
	) {
		for (int i = 0; i < pool.Count; i++) {
			double c = pool[i];
			if (MatchesAll(testInputs, expected, _ => c)) {
				synthesised = new Ic10Instruction {
					Opcode = "move",
					Args = new List<Ic10Operand> { Ic10Operand.FromRegister(outReg), Ic10Operand.FromNumber(c) },
					Origin = origin
				};
				return true;
			}
		}
		synthesised = null;
		return false;
	}

	private static bool TrySynthesiseIdentityMove(
		List<double> testInputs,
		double[] expected,
		int inReg,
		int outReg,
		Ic10SourceLocation origin,
		out Ic10Instruction synthesised
	) {
		if (MatchesAll(testInputs, expected, x => x)) {
			synthesised = new Ic10Instruction {
				Opcode = "move",
				Args = new List<Ic10Operand> { Ic10Operand.FromRegister(outReg), Ic10Operand.FromRegister(inReg) },
				Origin = origin
			};
			return true;
		}
		synthesised = null;
		return false;
	}

	private static bool TrySynthesiseUnaryOp(
		List<double> testInputs,
		double[] expected,
		int inReg,
		int outReg,
		Ic10SourceLocation origin,
		out Ic10Instruction synthesised
	) {
		for (int u = 0; u < UnarySynthesisCandidates.Length; u++) {
			if (MatchesAll(testInputs, expected, UnarySynthesisCandidates[u].Fn)) {
				synthesised = new Ic10Instruction {
					Opcode = UnarySynthesisCandidates[u].Op,
					Args = new List<Ic10Operand> { Ic10Operand.FromRegister(outReg), Ic10Operand.FromRegister(inReg) },
					Origin = origin
				};
				return true;
			}
		}
		synthesised = null;
		return false;
	}

	private static bool TrySynthesiseTernaryOp(
		List<double> testInputs,
		double[] expected,
		List<double> pool,
		int inReg,
		int outReg,
		Ic10SourceLocation origin,
		out Ic10Instruction synthesised
	) {
		for (int a = 0; a < pool.Count; a++) {
			for (int b = 0; b < pool.Count; b++) {
				if (TrySynthesiseClampOrSelect(testInputs, expected, pool[a], pool[b], inReg, outReg, origin, out synthesised)) {
					return true;
				}
			}
		}
		synthesised = null;
		return false;
	}

	private static bool TrySynthesiseClampOrSelect(
		List<double> testInputs,
		double[] expected,
		double va,
		double vb,
		int inReg,
		int outReg,
		Ic10SourceLocation origin,
		out Ic10Instruction synthesised
	) {
		if (va <= vb && MatchesAll(testInputs, expected, x => Math.Min(Math.Max(x, va), vb))) {
			synthesised = CreateTernaryRegConstInsn("clamp", outReg, inReg, va, vb, origin);
			return true;
		}
		if (MatchesAll(testInputs, expected, x => !Ic10Isa.IsZero(x) ? va : vb)) {
			synthesised = CreateTernaryRegConstInsn("select", outReg, inReg, va, vb, origin);
			return true;
		}
		synthesised = null;
		return false;
	}

	private static Ic10Instruction CreateTernaryRegConstInsn(
		string opcode,
		int outReg,
		int inReg,
		double va,
		double vb,
		Ic10SourceLocation origin
	) => new() {
		Opcode = opcode,
		Args = new List<Ic10Operand> {
			Ic10Operand.FromRegister(outReg),
			Ic10Operand.FromRegister(inReg),
			Ic10Operand.FromNumber(va),
			Ic10Operand.FromNumber(vb)
		},
		Origin = origin
	};

	/// <summary>Checks whether <paramref name="candidate"/> reproduces <paramref name="expected"/> bit-for-bit on all inputs.</summary>
	private static bool MatchesAll(List<double> testInputs, double[] expected, Func<double, double> candidate) {
		for (int i = 0; i < testInputs.Count; i++) {
			double actual = candidate(testInputs[i]);
			double exp = expected[i];
			if (double.IsNaN(exp)) {
				if (!double.IsNaN(actual)) return false;
			} else if (double.IsNaN(actual) || !Ic10Isa.AreNumbersEqual(exp, actual)) {
				return false;
			}
		}
		return true;
	}

	/// <summary>Evaluates a single pure IC10 instruction against a scratch register file.</summary>
	private static bool TryEvalInsn(Ic10Instruction insn, double[] regs) {
		int dst = insn.Args[0].RegisterIndex;
		double Read(int idx) => insn.Args[idx].IsNumber ? insn.Args[idx].NumberValue : regs[insn.Args[idx].RegisterIndex];

		if (insn.Opcode == "move" && insn.Args.Count == 2) {
			regs[dst] = Read(1);
			return true;
		}
		if (insn.Args.Count == 2 && Ic10Isa.TryEvalUnary(insn.Opcode, Read(1), out double u)) {
			regs[dst] = u;
			return true;
		}
		if (insn.Args.Count == 3 && Ic10Isa.TryEvalBinary(insn.Opcode, Read(1), Read(2), out double b)) {
			regs[dst] = b;
			return true;
		}
		if (insn.Args.Count == 4 && Ic10Isa.TryEvalTernary(insn.Opcode, Read(1), Read(2), Read(3), out double t)) {
			regs[dst] = t;
			return true;
		}
		return false;
	}

	/// <summary>Returns <c>true</c> if <paramref name="insn"/> is a pure scalar instruction supported by the mini e-graph.</summary>
	private static bool IsPureEGraphInsn(Ic10Instruction insn) {
		if (insn.IsLabel || insn.Keep || !Ic10Isa.IsPure(insn.Opcode) || insn.Opcode == "ins") return false;
		if (insn.Args.Count < 2 || !insn.Args[0].IsRegister0To15) return false;
		for (int a = 1; a < insn.Args.Count; a++) {
			if (!insn.Args[a].IsRegister0To15 && !insn.Args[a].IsNumber) return false;
		}
		return true;
	}

	/// <summary>Returns the number of set bits in <paramref name="v"/>.</summary>
	private static int PopCount(uint v) {
		int c = 0;
		while (v != 0u) { v &= v - 1u; c++; }
		return c;
	}

	/// <summary>Returns the zero-based index of the lowest set bit in <paramref name="v"/>, or -1 if zero.</summary>
	private static int FirstSetBit(uint v) {
		for (int i = 0; i < 16; i++) {
			if ((v & (1u << i)) != 0u) return i;
		}
		return -1;
	}
}
