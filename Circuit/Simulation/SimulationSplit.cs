using ComputerAlgebra;
using ComputerAlgebra.LinqCompiler;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using Util;
using LinqExpr = System.Linq.Expressions.Expression;
using LinqExprs = System.Linq.Expressions;
using ParamExpr = System.Linq.Expressions.ParameterExpression;

namespace Circuit
{
    /// <summary>
    /// Compiles the simulation into several small methods instead of one large one.
    ///
    /// The .NET JIT compiler doesn't optimize methods that are too large (more than 60 KB of IL, or too many locals,
    /// basic blocks...), it compiles them with "MinOpts" instead, which keeps every variable in memory and doesn't
    /// inline anything. The code generated for a large circuit easily exceeds these limits, and runs 2-3x slower than
    /// the same code optimized. Here, the code is split into methods that are small enough to be optimized:
    ///
    ///  - The variables of the simulation (unknowns, state, Newton deltas, the matrix entries of the Newton systems)
    ///    are kept in one array, shared by all of the methods.
    ///  - Each part of a timestep (a chunk of linear solutions, the initial guesses of a Newton iteration, evaluating
    ///    its system, solving it, ...) is compiled into its own method. Parts that are too large are split into
    ///    chunks.
    ///  - A loop written in C# calls the methods for each sample.
    ///
    /// The results are exactly the same as the single method version, the same operations are done in the same order.
    /// </summary>
    public partial class Simulation
    {
        private bool splitProcess = true;
        /// <summary>
        /// Compile the simulation into several methods that the JIT can optimize, instead of one large method.
        /// </summary>
        public bool SplitProcess { get { return splitProcess; } set { splitProcess = value; InvalidateProcess(); } }

        /// <summary>
        /// Approximate size of each method of a split process, in expression nodes.
        /// </summary>
        public static int SplitMethodSize { get; set; } = 5000;

        private abstract class SplitStep
        {
            public abstract void Run(double[] S);
        }

        private sealed class LinearStep : SplitStep
        {
            public Action<double[]>[] Chunks;
            public override void Run(double[] S)
            {
                foreach (Action<double[]> i in Chunks)
                    i(S);
            }
        }

        private sealed class NewtonStep : SplitStep
        {
            // Prepare computes the parts of the system that don't change during the iterations, once per sample.
            public Action<double[]>[] Prepare, Guess, Evaluate, Known;
            public Action<double[]> Solve;
            public Func<double[], bool> Update;
            public int Iterations;

            public override void Run(double[] S)
            {
                foreach (Action<double[]> i in Prepare)
                    i(S);
                foreach (Action<double[]> i in Guess)
                    i(S);
                int it = Iterations;
                do
                {
                    foreach (Action<double[]> i in Evaluate)
                        i(S);
                    Solve(S);
                    foreach (Action<double[]> i in Known)
                        i(S);
                    if (Update(S))
                        break;
                    --it;
                } while (it > 0);
            }
        }

        // The compiled simulation, and the loop that runs it.
        private sealed class SplitProgram
        {
            // The variables of the simulation.
            public double[] S;
            // Slot of the time variable.
            public int T;
            public double H, InvOversample;
            public int Oversample;
            // The globals of the simulation, loaded into S at the start of a call to Run, and stored at the end.
            public GlobalExpr<double>[] Globals;
            public int[] GlobalSlots;
            // Distinct inputs: the slot of the input, of its previous value, and the input buffers that are summed.
            public int[] InputSlots, InputPreviousSlots;
            public int[][] InputBuffers;
            // Distinct outputs: the slot computed by Finish, and for each output buffer, its distinct output.
            public int[] OutputSlots;
            public int[] OutputOfBuffer;
            public SplitStep[] Steps;
            // Updates the state for the next timestep, and computes the outputs.
            public Action<double[]> Finish;

            private double[] dV, Vo;

            public void Run(int N, double t0, double[][] ins, double[][] outs)
            {
                double[] S = this.S;
                if (dV == null)
                {
                    dV = new double[InputSlots.Length];
                    Vo = new double[OutputSlots.Length];
                }

                for (int i = 0; i < Globals.Length; ++i)
                    S[GlobalSlots[i]] = Globals[i].Value;
                for (int i = 0; i < InputSlots.Length; ++i)
                    S[InputSlots[i]] = S[InputPreviousSlots[i]];
                S[T] = t0;

                for (int n = 0; n < N; ++n)
                {
                    // Prepare input samples for oversampling interpolation.
                    for (int i = 0; i < InputSlots.Length; ++i)
                    {
                        int[] buffers = InputBuffers[i];
                        double Vb = ins[buffers[0]][n];
                        for (int j = 1; j < buffers.Length; ++j)
                            Vb += ins[buffers[j]][n];
                        dV[i] = (Vb - S[InputSlots[i]]) * InvOversample;
                    }
                    for (int i = 0; i < Vo.Length; ++i)
                        Vo[i] = 0.0;

                    for (int ov = Oversample; ov > 0; --ov)
                    {
                        S[T] += H;
                        for (int i = 0; i < InputSlots.Length; ++i)
                            S[InputSlots[i]] += dV[i];
                        foreach (SplitStep i in Steps)
                            i.Run(S);
                        Finish(S);
                        for (int i = 0; i < Vo.Length; ++i)
                            Vo[i] += S[OutputSlots[i]];
                    }

                    for (int i = 0; i < OutputOfBuffer.Length; ++i)
                        outs[i][n] = Vo[OutputOfBuffer[i]] * InvOversample;

                    // Every 256 samples, check for divergence.
                    if ((n & 0xFF) == 0)
                        foreach (double v in Vo)
                            if (double.IsNaN(v) | double.IsInfinity(v))
                                throw new SimulationDiverged(n);
                }

                for (int i = 0; i < Globals.Length; ++i)
                    Globals[i].Value = S[GlobalSlots[i]];
            }
        }

        // Compile the process as a SplitProgram. Throws NotSupportedException if the solution can't be compiled this way.
        private Action<int, double, double[][], double[][]> DefineSplitProcess(TransientSolution Solution)
        {
            Arrow t_t1 = Arrow.New(Simulation.t, Simulation.t - Solution.TimeStep);
            Arrow t_t2 = Arrow.New(Simulation.t, Simulation.t - 2 * Solution.TimeStep);

            // Create globals to store previous values of inputs.
            Expression[] distinctInputs = Input.Distinct().ToArray();
            foreach (Expression i in distinctInputs)
                AddGlobal(i.Evaluate(t_t1));

            Dictionary<NewtonIteration, SparseSystem> sparseSystems = PlanSparseSolves(Solution);
            if (Solution.Solutions.OfType<NewtonIteration>().Any(i => !sparseSystems.ContainsKey(i)))
                throw new NotSupportedException("Split processes need the sparse solver.");

            // Assign a slot of the state array to each variable.
            var slots = new Dictionary<Expression, int>();
            int next = 0;
            int Slot(Expression x)
            {
                if (!slots.TryGetValue(x, out int s))
                    slots.Add(x, s = next++);
                return s;
            }
            int T = Slot(Simulation.t);
            foreach (Expression i in globals.Keys)
                Slot(i);
            foreach (Expression i in distinctInputs)
                Slot(i);
            foreach (SolutionSet ss in Solution.Solutions)
            {
                if (ss is LinearSolutions L)
                {
                    foreach (Arrow i in L.Solutions)
                        Slot(i.Left);
                }
                else if (ss is NewtonIteration S)
                {
                    foreach (Arrow i in S.Guesses)
                        Slot(i.Left);
                    foreach (Expression i in S.Unknowns)
                    {
                        Slot(i);
                        Slot(NewtonIteration.Delta(i));
                    }
                }
            }
            // Slots that aren't variables: the matrix entries of the Newton systems, and the outputs.
            int Anonymous() { return next++; }

            var steps = new List<SplitStep>();
            foreach (SolutionSet ss in Solution.Solutions)
            {
                if (ss is LinearSolutions L)
                {
                    steps.Add(new LinearStep
                    {
                        Chunks = Chunk(L.Solutions, i => new[] { i.Right })
                            .Select(chunk => CompileSplitMethod(slots, (code, S) =>
                            {
                                foreach (Arrow i in chunk)
                                    code.Add(LinqExpr.Assign(code[i.Left], code.Compile(i.Right)));
                            })).ToArray(),
                    });
                }
                else if (ss is NewtonIteration S)
                {
                    SparseSystem sparse = sparseSystems[S];
                    LinearCombination[] eqs = S.Equations.ToArray();
                    Expression[] deltas = S.UnknownDeltas.ToArray();
                    int N = deltas.Length;

                    // Slots for the matrix entries (column N is the right hand side), -1 for entries that are zero.
                    int[,] entries = new int[N, N + 1];
                    for (int i = 0; i < N; ++i)
                    {
                        for (int j = 0; j < N; ++j)
                            entries[i, j] = sparse.Pattern[i, j] ? Anonymous() : -1;
                        entries[i, N] = Anonymous();
                    }

                    // The dense solver (used when no plan works) needs these arrays.
                    double[][] Ab = new double[Math.Max(eqs.Length, N)][];
                    for (int i = 0; i < Ab.Length; ++i)
                        Ab[i] = new double[Vector.IsHardwareAccelerated ? N + Vector<double>.Count : N + 1];

                    // Expressions of the system, by matrix row (the entries of the row, then the right hand side).
                    Expression[][] rowExprs = Enumerable.Range(0, N)
                        .Select(i => Enumerable.Range(0, N).Where(j => sparse.Pattern[i, j]).Select(j => eqs[i][deltas[j]]).Append(eqs[i][1]).ToArray())
                        .ToArray();
                    Expression[] knownExprs = S.KnownDeltas != null ? S.KnownDeltas.Select(i => i.Right).ToArray() : new Expression[0];

                    // Which subexpressions depend on the unknowns of this system (and so change during the iterations).
                    var newtonVars = new HashSet<Expression>(S.Unknowns.Concat(S.Unknowns.Select(i => NewtonIteration.Delta(i))));
                    var depends = new Dictionary<Expression, bool>(new IdentityComparer());
                    bool Depends(Expression x)
                    {
                        if (depends.TryGetValue(x, out bool d))
                            return d;
                        d = newtonVars.Contains(x) || Children(x).Any(Depends);
                        depends[x] = d;
                        return d;
                    }
                    // Whether computing x once and storing it is worth it: it isn't a variable or a constant, and it is more
                    // than one simple operation.
                    bool Worth(Expression x, Dictionary<Expression, int> Map)
                    {
                        if (x is Constant || Map.ContainsKey(x) || !IsNumeric(x))
                            return false;
                        return x is Call || CountNodes(x, new HashSet<Expression>(new IdentityComparer())) >= 4;
                    }

                    // Subexpressions that don't depend on the unknowns don't change during the iterations: compute them
                    // once per sample (in Prepare), instead of in every iteration.
                    var hoisted = new List<Expression>();
                    var hoistedSet = new HashSet<Expression>();
                    var visited = new HashSet<Expression>(new IdentityComparer());
                    void Hoist(Expression x)
                    {
                        if (!visited.Add(x))
                            return;
                        if (!Depends(x))
                        {
                            if (Worth(x, slots) && hoistedSet.Add(x))
                                hoisted.Add(x);
                            return;
                        }
                        foreach (Expression i in Children(x))
                            Hoist(i);
                    }
                    foreach (Expression x in rowExprs.SelectMany(i => i).Concat(knownExprs))
                        Hoist(x);
                    var evalSlots = new Dictionary<Expression, int>(slots);
                    foreach (Expression i in hoisted)
                        evalSlots.Add(i, Anonymous());
                    Action<double[]>[] prepare = Chunk(hoisted, i => new[] { i })
                        .Select(chunk => CompileSplitMethod(slots, (code, Sv) =>
                        {
                            foreach (Expression i in chunk)
                                code.Add(LinqExpr.Assign(SlotExpr(Sv, evalSlots[i]), code.Compile(i)));
                        })).ToArray();

                    var step = new NewtonStep { Iterations = Iterations, Prepare = prepare };
                    step.Guess = new[] { CompileSplitMethod(slots, (code, Sv) =>
                    {
                        foreach (Arrow i in S.Guesses)
                        {
                            Expression prev1 = i.Left.Evaluate(t_t1), prev2 = i.Left.Evaluate(t_t2);
                            if (ExtrapolateGuesses && i.Right.Equals(prev1) && globals.ContainsKey(prev2))
                                code.Add(LinqExpr.Assign(code[i.Left], LinqExpr.Subtract(LinqExpr.Multiply(LinqExpr.Constant(2.0), code[prev1]), code[prev2])));
                            else
                                code.Add(LinqExpr.Assign(code[i.Left], code.Compile(i.Right)));
                        }
                    }) };

                    // The matrix is evaluated a chunk of rows at a time.
                    List<List<int>> rowChunks = Chunk(Enumerable.Range(0, N), i => rowExprs[i]);

                    // Subexpressions of the known deltas that are also computed while evaluating the matrix (with the same
                    // values of the unknowns): store them while evaluating the matrix, instead of computing them again.
                    var chunkSubexprs = rowChunks.Select(chunk =>
                    {
                        var set = new HashSet<Expression>();
                        var seen = new HashSet<Expression>(new IdentityComparer());
                        void Add(Expression x)
                        {
                            if (!seen.Add(x) || !Depends(x))
                                return;
                            set.Add(x);
                            foreach (Expression i in Children(x))
                                Add(i);
                        }
                        foreach (int i in chunk)
                            foreach (Expression x in rowExprs[i])
                                Add(x);
                        return set;
                    }).ToList();
                    var shared = rowChunks.Select(i => new List<Expression>()).ToList();
                    var sharedSet = new HashSet<Expression>();
                    var visitedKnown = new HashSet<Expression>(new IdentityComparer());
                    void Share(Expression x)
                    {
                        if (!visitedKnown.Add(x) || !Depends(x))
                            return;
                        int chunk = chunkSubexprs.FindIndex(i => i.Contains(x));
                        if (chunk >= 0 && Worth(x, evalSlots))
                        {
                            if (sharedSet.Add(x))
                                shared[chunk].Add(x);
                            return;
                        }
                        foreach (Expression i in Children(x))
                            Share(i);
                    }
                    foreach (Expression x in knownExprs)
                        Share(x);
                    var knownSlots = new Dictionary<Expression, int>(evalSlots);
                    foreach (Expression i in shared.SelectMany(i => i))
                        knownSlots.Add(i, Anonymous());

                    step.Evaluate = rowChunks.Select((rows, c) => CompileSplitMethod(evalSlots, (code, Sv) =>
                    {
                        foreach (int i in rows)
                        {
                            for (int j = 0; j < N; ++j)
                                if (sparse.Pattern[i, j])
                                    code.Add(LinqExpr.Assign(SlotExpr(Sv, entries[i, j]), code.Compile(eqs[i][deltas[j]])));
                            code.Add(LinqExpr.Assign(SlotExpr(Sv, entries[i, N]), code.Compile(eqs[i][1])));
                        }
                        foreach (Expression i in shared[c])
                            code.Add(LinqExpr.Assign(SlotExpr(Sv, knownSlots[i]), code.Compile(i)));
                    })).ToArray();

                    step.Solve = CompileSplitMethod(slots, (code, Sv) =>
                    {
                        LinqExpr[,] a0 = new LinqExpr[N, N + 1];
                        for (int i = 0; i < N; ++i)
                            for (int j = 0; j <= N; ++j)
                                a0[i, j] = entries[i, j] >= 0 ? SlotExpr(Sv, entries[i, j]) : null;
                        ParamExpr[] x = deltas.Select((d, i) => code.Decl<double>("dx" + i)).ToArray();
                        GenerateSparseSolve(code, LinqExpr.Constant(Ab), a0, x, sparse);
                        for (int j = 0; j < N; ++j)
                            code.Add(LinqExpr.Assign(code[deltas[j]], x[j]));
                    });

                    step.Known = S.KnownDeltas == null ? new Action<double[]>[0] :
                        Chunk(S.KnownDeltas, i => new[] { i.Right })
                            .Select(chunk => CompileSplitMethod(knownSlots, (code, Sv) =>
                            {
                                foreach (Arrow i in chunk)
                                    code.Add(LinqExpr.Assign(code[i.Left], code.Compile(i.Right)));
                            })).ToArray();

                    step.Update = CompileSplitFunction(slots, (code, Sv) =>
                    {
                        // bool done = true
                        LinqExpr done = code.ReDeclInit("done", true);
                        foreach (Expression i in S.Unknowns)
                        {
                            LinqExpr v = code[i];
                            LinqExpr dv = code[NewtonIteration.Delta(i)];
                            // done &= (|dv| < |v|*epsilon)
                            code.Add(LinqExpr.AndAssign(done, LinqExpr.LessThan(Abs(dv), MultiplyAdd(Abs(v), LinqExpr.Constant(1e-5), LinqExpr.Constant(1e-6)))));
                            // v += dv
                            code.Add(LinqExpr.AddAssign(v, dv));
                        }
                        code.Return(done);
                    });
                    steps.Add(step);
                }
            }

            // Outputs.
            Expression[] distinctOutputs = Output.Distinct().ToArray();
            int[] outputSlots = distinctOutputs.Select(i => Anonymous()).ToArray();

            Action<double[]> finish = CompileSplitMethod(slots, (code, Sv) =>
            {
                // Update the previous timestep variables.
                foreach (SolutionSet S in Solution.Solutions)
                {
                    for (int m = MaxDelay; m < 0; m++)
                    {
                        Arrow t_tm = Arrow.New(Simulation.t, Simulation.t + m * Solution.TimeStep);
                        Arrow t_tm1 = Arrow.New(Simulation.t, Simulation.t + (m + 1) * Solution.TimeStep);
                        foreach (Expression i in S.Unknowns.Where(i => globals.Keys.Contains(i.Evaluate(t_tm))))
                            code.Add(LinqExpr.Assign(code[i.Evaluate(t_tm)], code[i.Evaluate(t_tm1)]));
                    }
                }

                // The outputs.
                for (int i = 0; i < distinctOutputs.Length; ++i)
                {
                    LinqExpr Voi = LinqExpr.Constant(0.0);
                    try
                    {
                        Voi = code.Compile(distinctOutputs[i]);
                    }
                    catch (Exception Ex)
                    {
                        Log.WriteLine(MessageType.Warning, Ex.Message);
                    }
                    code.Add(LinqExpr.Assign(SlotExpr(Sv, outputSlots[i]), Voi));
                }

                // Vi_t0 = Vi
                foreach (Expression i in distinctInputs)
                    code.Add(LinqExpr.Assign(code[i.Evaluate(t_t1)], code[i]));
            });

            var program = new SplitProgram
            {
                S = new double[next],
                T = T,
                H = (double)(Solution.TimeStep * oversample) / (double)Oversample,
                InvOversample = 1.0 / (double)Oversample,
                Oversample = Oversample,
                Globals = globals.Values.ToArray(),
                GlobalSlots = globals.Keys.Select(i => slots[i]).ToArray(),
                InputSlots = distinctInputs.Select(i => slots[i]).ToArray(),
                InputPreviousSlots = distinctInputs.Select(i => slots[i.Evaluate(t_t1)]).ToArray(),
                InputBuffers = distinctInputs.Select(i => Enumerable.Range(0, input.Length).Where(j => input[j].Equals(i)).ToArray()).ToArray(),
                OutputSlots = outputSlots,
                OutputOfBuffer = output.Select(i => Array.IndexOf(distinctOutputs, i)).ToArray(),
                Steps = steps.ToArray(),
                Finish = finish,
            };
            return program.Run;
        }

        private static LinqExpr SlotExpr(LinqExpr S, int Slot) { return LinqExpr.ArrayAccess(S, LinqExpr.Constant(Slot)); }

        // Split Items into chunks of about SplitMethodSize expression nodes.
        private static List<List<T>> Chunk<T>(IEnumerable<T> Items, Func<T, IEnumerable<Expression>> Exprs)
        {
            var chunks = new List<List<T>>();
            var chunk = new List<T>();
            var seen = new HashSet<Expression>(new IdentityComparer());
            int size = 0;
            foreach (T i in Items)
            {
                int cost = Exprs(i).Sum(x => CountNodes(x, seen));
                if (chunk.Count > 0 && size + cost > SplitMethodSize)
                {
                    chunks.Add(chunk);
                    chunk = new List<T>();
                    seen.Clear();
                    size = Exprs(i).Sum(x => CountNodes(x, seen));
                }
                else
                {
                    size += cost;
                }
                chunk.Add(i);
            }
            if (chunk.Count > 0)
                chunks.Add(chunk);
            return chunks;
        }

        // Whether x has a numeric value (not a comparison or logical expression).
        private static bool IsNumeric(Expression x)
        {
            switch (x)
            {
                case Binary b:
                    return b.Operator == Operator.Add || b.Operator == Operator.Subtract || b.Operator == Operator.Multiply ||
                        b.Operator == Operator.Divide || b.Operator == Operator.Power;
                case Unary u:
                    return u.Operator == Operator.Negate;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Simulations with more expression nodes than this are split into several methods. Smaller simulations are
        /// compiled into one method, which the JIT optimizes, and is faster than the split version.
        /// </summary>
        public static int SplitThreshold { get; set; } = 9000;

        // The size of the expressions of a solution, in nodes.
        private static int SolutionSize(TransientSolution Solution)
        {
            var seen = new HashSet<Expression>(new IdentityComparer());
            int size = 0;
            foreach (SolutionSet ss in Solution.Solutions)
            {
                if (ss is LinearSolutions L)
                    size += L.Solutions.Sum(i => CountNodes(i.Right, seen));
                else if (ss is NewtonIteration S)
                    size += S.Equations.Sum(i => CountNodes(i, seen)) + (S.KnownDeltas != null ? S.KnownDeltas.Sum(i => CountNodes(i.Right, seen)) : 0);
            }
            return size;
        }

        // The subexpressions of x.
        private static IEnumerable<Expression> Children(Expression x)
        {
            switch (x)
            {
                case LinearCombination lc: return lc.SelectMany(i => new[] { i.Key, i.Value });
                case Sum s: return s.Terms;
                case Product p: return p.Terms;
                case Binary b: return new[] { b.Left, b.Right };
                case Unary u: return new[] { u.Operand };
                case Call c: return c.Arguments;
                default: return Enumerable.Empty<Expression>();
            }
        }

        // Count the nodes of x not already in Seen.
        private static int CountNodes(Expression x, HashSet<Expression> Seen)
        {
            if (!Seen.Add(x))
                return 0;
            int n = 1;
            switch (x)
            {
                case LinearCombination lc:
                    foreach (var i in lc)
                        n += CountNodes(i.Key, Seen) + CountNodes(i.Value, Seen);
                    break;
                case Sum s:
                    foreach (Expression i in s.Terms)
                        n += CountNodes(i, Seen);
                    break;
                case Product p:
                    foreach (Expression i in p.Terms)
                        n += CountNodes(i, Seen);
                    break;
                case Binary b:
                    n += CountNodes(b.Left, Seen) + CountNodes(b.Right, Seen);
                    break;
                case Unary u:
                    n += CountNodes(u.Operand, Seen);
                    break;
                case Call c:
                    foreach (Expression i in c.Arguments)
                        n += CountNodes(i, Seen);
                    break;
            }
            return n;
        }

        private sealed class IdentityComparer : IEqualityComparer<Expression>
        {
            public bool Equals(Expression x, Expression y) { return ReferenceEquals(x, y); }
            public int GetHashCode(Expression x) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(x); }
        }

        // Compile a method of a split process: Body generates the code, with the variables mapped to their slots of S.
        private static Action<double[]> CompileSplitMethod(Dictionary<Expression, int> Slots, Action<CodeGen, ParamExpr> Body)
        {
            return CompileSplit<Action<double[]>>(Slots, Body);
        }

        private static Func<double[], bool> CompileSplitFunction(Dictionary<Expression, int> Slots, Action<CodeGen, ParamExpr> Body)
        {
            return CompileSplit<Func<double[], bool>>(Slots, Body);
        }

        private static TDelegate CompileSplit<TDelegate>(Dictionary<Expression, int> Slots, Action<CodeGen, ParamExpr> Body)
        {
            CodeGen code = new CodeGen();
            ParamExpr S = code.Decl<double[]>(Scope.Parameter, "S");
            foreach (KeyValuePair<Expression, int> i in Slots)
                code.Map(Scope.Parameter, i.Key, SlotExpr(S, i.Value));
            Body(code, S);
            LinqExprs.Expression<TDelegate> lambda = code.Build<TDelegate>();
            return CacheSlotReads(lambda, S).Compile();
        }

        // Rewrite the lambda so the slots of S that it only reads are read once, into locals, at the start. The JIT
        // can't do this itself, because it doesn't know that the writes to other slots don't change them. Reading the
        // largest slot first also lets the JIT remove the bounds checks of the other accesses.
        private static LinqExprs.Expression<TDelegate> CacheSlotReads<TDelegate>(LinqExprs.Expression<TDelegate> Lambda, ParamExpr S)
        {
            var finder = new SlotAccessFinder(S);
            finder.Visit(Lambda.Body);
            if (finder.Read.Count == 0 && finder.Written.Count == 0)
                return Lambda;

            var locals = new Dictionary<int, ParamExpr>();
            var init = new List<LinqExpr>();
            int max = finder.Read.Concat(finder.Written).Max();
            init.Add(SlotExpr(S, max));
            foreach (int i in finder.Read.Where(i => !finder.Written.Contains(i)).OrderBy(i => i))
            {
                ParamExpr local = LinqExpr.Parameter(typeof(double), "s" + i);
                locals.Add(i, local);
                init.Add(LinqExpr.Assign(local, SlotExpr(S, i)));
            }
            LinqExpr body = new SlotReadReplacer(S, locals).Visit(Lambda.Body);
            return LinqExpr.Lambda<TDelegate>(LinqExpr.Block(locals.Values, init.Append(body)), Lambda.Parameters);
        }

        private static bool IsSlot(LinqExpr x, ParamExpr S, out int Slot)
        {
            if (x is LinqExprs.IndexExpression index && index.Object == S && index.Arguments.Count == 1 && index.Arguments[0] is LinqExprs.ConstantExpression c)
            {
                Slot = (int)c.Value;
                return true;
            }
            Slot = -1;
            return false;
        }

        private static bool IsAssignment(LinqExprs.ExpressionType Type)
        {
            switch (Type)
            {
                case LinqExprs.ExpressionType.Assign:
                case LinqExprs.ExpressionType.AddAssign:
                case LinqExprs.ExpressionType.SubtractAssign:
                case LinqExprs.ExpressionType.MultiplyAssign:
                case LinqExprs.ExpressionType.DivideAssign:
                case LinqExprs.ExpressionType.AndAssign:
                case LinqExprs.ExpressionType.OrAssign:
                case LinqExprs.ExpressionType.PreIncrementAssign:
                case LinqExprs.ExpressionType.PreDecrementAssign:
                case LinqExprs.ExpressionType.PostIncrementAssign:
                case LinqExprs.ExpressionType.PostDecrementAssign:
                    return true;
                default:
                    return false;
            }
        }

        private sealed class SlotAccessFinder : LinqExprs.ExpressionVisitor
        {
            private readonly ParamExpr S;
            public readonly HashSet<int> Read = new HashSet<int>(), Written = new HashSet<int>();
            public SlotAccessFinder(ParamExpr S) { this.S = S; }

            protected override LinqExpr VisitBinary(LinqExprs.BinaryExpression node)
            {
                if (IsAssignment(node.NodeType) && IsSlot(node.Left, S, out int slot))
                {
                    Written.Add(slot);
                    if (node.NodeType != LinqExprs.ExpressionType.Assign)
                        Read.Add(slot);
                    Visit(node.Right);
                    return node;
                }
                return base.VisitBinary(node);
            }

            protected override LinqExpr VisitUnary(LinqExprs.UnaryExpression node)
            {
                if (IsAssignment(node.NodeType) && IsSlot(node.Operand, S, out int slot))
                {
                    Written.Add(slot);
                    Read.Add(slot);
                    return node;
                }
                return base.VisitUnary(node);
            }

            protected override LinqExpr VisitIndex(LinqExprs.IndexExpression node)
            {
                if (IsSlot(node, S, out int slot))
                    Read.Add(slot);
                return base.VisitIndex(node);
            }
        }

        private sealed class SlotReadReplacer : LinqExprs.ExpressionVisitor
        {
            private readonly ParamExpr S;
            private readonly Dictionary<int, ParamExpr> locals;
            public SlotReadReplacer(ParamExpr S, Dictionary<int, ParamExpr> Locals) { this.S = S; locals = Locals; }

            protected override LinqExpr VisitBinary(LinqExprs.BinaryExpression node)
            {
                // Writes keep writing to the slot.
                if (IsAssignment(node.NodeType) && IsSlot(node.Left, S, out _))
                    return node.Update(node.Left, (LinqExprs.LambdaExpression)Visit(node.Conversion), Visit(node.Right));
                return base.VisitBinary(node);
            }

            protected override LinqExpr VisitIndex(LinqExprs.IndexExpression node)
            {
                if (IsSlot(node, S, out int slot) && locals.TryGetValue(slot, out ParamExpr local))
                    return local;
                return base.VisitIndex(node);
            }
        }
    }
}
