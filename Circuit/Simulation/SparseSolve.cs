using ComputerAlgebra;
using ComputerAlgebra.LinqCompiler;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using LinqExpr = System.Linq.Expressions.Expression;
using ParamExpr = System.Linq.Expressions.ParameterExpression;

namespace Circuit
{
    /// <summary>
    /// Generates code to solve the linear system of each Newton iteration, specialized for the sparsity pattern of
    /// the system.
    ///
    /// The Jacobians of circuits are sparse, and their sparsity pattern is known when the simulation is compiled. The
    /// generated code does an LU decomposition that only touches the nonzero entries (and the fill-in), in a pivot
    /// order chosen when compiling (a "plan"), without searching for pivots or swapping rows at runtime.
    ///
    /// The values of the Jacobian change as the simulation runs. In particular, the derivatives of device models are
    /// exactly zero in some regions (like a tube in cutoff), so no single pivot order works for every state of the
    /// circuit. To handle this:
    ///  - Each pivot is checked at runtime (threshold pivoting, like SPICE). If a pivot is too small relative to the
    ///    other entries in its column, the plan fails.
    ///  - There can be several plans for a system. A solve first tries the plan that worked last (the state of the
    ///    circuit changes slowly from sample to sample), then the others.
    ///  - If every plan fails, that iteration is solved with the dense solver (with partial pivoting), and the matrix
    ///    is recorded. The next compile adds a plan chosen for that matrix (see PivotPlansNeedUpdate).
    ///  - TrainSolver runs the simulation with a test signal before it is used, to learn plans for the states the
    ///    circuit is likely to be in.
    /// </summary>
    public partial class Simulation
    {
        private bool sparseSolve = true;
        /// <summary>
        /// Use code specialized for the sparsity pattern of the Newton iterations to solve them. If false, a dense
        /// solver is used.
        /// </summary>
        public bool SparseSolve { get { return sparseSolve; } set { sparseSolve = value; InvalidateProcess(); } }

        // A pivot is accepted at runtime if it is greater than this fraction of the largest entry in its column.
        private const double RuntimePivotThreshold = 1e-2;
        // When choosing a plan, only use pivots that are at least this fraction of the largest entry in their column,
        // so the runtime check has some margin.
        private const double PlanPivotThreshold = 0.1;
        // Maximum number of plans for one system.
        private const int MaxPivotPlans = 4;

        /// <summary>
        /// State of the sparse solver for one Newton iteration system. This is kept across compiles of the
        /// simulation (for example, when a component value changes), so the plans learned are kept.
        /// </summary>
        internal sealed class SparseSystem
        {
            public readonly Simulation Owner;
            public readonly int N;
            // Which entries of the matrix are nonzero, and which are constant (don't depend on the state).
            public readonly bool[,] Pattern;
            public readonly bool[,] Constant;

            // The pivot orders. Only modified while compiling (with compileLock held).
            public readonly List<(int Row, int Col)[]> Plans = new List<(int, int)[]>();
            private volatile int planCount = 0;

            // Accessed by the generated code.
            public int Last = 0;
            public long Solves = 0;
            public long Fallbacks = 0;

            // A matrix that no plan could solve, recorded by the generated code for the next compile.
            private readonly double[] snapshot;
            private int snapshotPending = 0;

            public SparseSystem(Simulation Owner, bool[,] Pattern, bool[,] Constant)
            {
                this.Owner = Owner;
                this.Pattern = Pattern;
                this.Constant = Constant;
                N = Pattern.GetLength(0);
                snapshot = new double[N * N];
            }

            public void AddPlan((int, int)[] Plan)
            {
                Plans.Add(Plan);
                planCount = Plans.Count;
            }

            /// <summary>
            /// Called by the generated code (possibly in a real time thread) when no plan could solve Ab. This
            /// doesn't allocate or wait.
            /// </summary>
            public void RecordFallback(double[][] Ab)
            {
                ++Fallbacks;
                if (planCount >= MaxPivotPlans || Volatile.Read(ref snapshotPending) != 0)
                    return;
                for (int i = 0; i < N; ++i)
                {
                    double[] Abi = Ab[i];
                    for (int j = 0; j < N; ++j)
                        snapshot[i * N + j] = Abi[j];
                }
                Volatile.Write(ref snapshotPending, 1);
                Volatile.Write(ref Owner.pivotPlansPending, 1);
            }

            /// <summary>
            /// Get the recorded matrix, if there is one, and allow recording another one.
            /// </summary>
            public double[,] TakeSnapshot()
            {
                if (Volatile.Read(ref snapshotPending) == 0)
                    return null;
                double[,] A = new double[N, N];
                for (int i = 0; i < N; ++i)
                    for (int j = 0; j < N; ++j)
                        A[i, j] = snapshot[i * N + j];
                Volatile.Write(ref snapshotPending, 0);
                return A;
            }
        }

        // Sparse systems by their sparsity pattern. Only accessed with compileLock held.
        private readonly Dictionary<string, SparseSystem> sparseSystems = new Dictionary<string, SparseSystem>();
        private int pivotPlansPending = 0;

        /// <summary>
        /// True if the running process found states of the circuit that none of its pivot plans could solve, so a
        /// compile (UpdatePivotPlans) would add plans for them. The simulation is correct either way, but faster
        /// after the update.
        /// </summary>
        public bool PivotPlansNeedUpdate { get { return Volatile.Read(ref pivotPlansPending) != 0; } }

        /// <summary>
        /// Recompile the process with plans for the states recorded since the last compile. Like Update, this can
        /// be called from any thread while another thread calls Run.
        /// </summary>
        public void UpdatePivotPlans()
        {
            // Read the current solution with the lock held, so this doesn't replace a newer solution being compiled
            // on another thread with an older one.
            lock (compileLock)
            using (new NoGCRegion(NoGCRegion.UpdateBytes))
            {
                CompiledSolution c = compiled;
                Update(c.Solution, c.Input, c.Output);
            }
        }

        /// <summary>
        /// Statistics of the sparse solver: the number of systems solved, and the number of those that needed the
        /// dense solver because no plan could solve them.
        /// </summary>
        public (long Solves, long Fallbacks, int Plans) SparseSolveStats
        {
            get
            {
                lock (compileLock)
                    return (
                        sparseSystems.Values.Sum(i => Interlocked.Read(ref i.Solves)),
                        sparseSystems.Values.Sum(i => Interlocked.Read(ref i.Fallbacks)),
                        sparseSystems.Values.Sum(i => i.Plans.Count));
            }
        }

        /// <summary>
        /// Run the simulation with a test signal, to find states of the circuit that the pivot plans can't solve, and
        /// compile plans for them. The state of the simulation is restored afterwards. This should be done before
        /// the simulation is used, not while another thread is running it.
        /// </summary>
        /// <param name="Seconds">Duration of the test signal.</param>
        /// <param name="Cancel"></param>
        public void TrainSolver(double Seconds, CancellationToken Cancel)
        {
            CompiledSolution c = CompileProcess();
            lock (compileLock)
            {
                if (!sparseSolve || sparseSystems.Count == 0)
                    return;
            }

            // Save the state.
            long n0 = n;
            var state = globals.Select(i => new KeyValuePair<GlobalExpr<double>, double>(i.Value, i.Value.Value)).ToList();
            try
            {
                double rate = 1.0 / c.TimeStep;
                int total = (int)(Seconds * rate);
                const int chunk = 64;
                double[] input = new double[chunk];
                double[][] inputs = c.Input.Select(i => input).ToArray();
                double[][] outputs = c.Output.Select(i => new double[chunk]).ToArray();
                bool learned = false;
                for (int s = 0; s < total; s += chunk)
                {
                    Cancel.ThrowIfCancellationRequested();
                    // A guitar-like signal (a few notes and their harmonics), growing from very quiet to very loud and
                    // back, to drive the circuit through all of its regions of operation.
                    for (int i = 0; i < chunk; ++i)
                    {
                        double t = (s + i) / rate;
                        double x = (double)(s + i) / total;
                        double level = 1e-3 * Math.Pow(3000.0, 1 - Math.Abs(2 * x - 1));
                        input[i] = level * (
                            Math.Sin(2 * Math.PI * 82.4 * t) + 0.5 * Math.Sin(2 * Math.PI * 164.8 * t) +
                            0.7 * Math.Sin(2 * Math.PI * 196.0 * t) + 0.3 * Math.Sin(2 * Math.PI * 659.3 * t) +
                            0.2 * Math.Sin(2 * Math.PI * 1318.5 * t));
                    }
                    try
                    {
                        Run(c, chunk, inputs, outputs);
                    }
                    catch (SimulationDiverged)
                    {
                        break;
                    }
                    if (PivotPlansNeedUpdate)
                    {
                        lock (compileLock)
                            learned |= LearnPivotPlans();
                    }
                }
                if (learned)
                    Update(c.Solution, c.Input, c.Output);
            }
            finally
            {
                // Restore the state.
                foreach (var i in state)
                    i.Key.Value = i.Value;
                n = n0;
            }
        }

        // Add plans for the recorded matrices. Returns true if any plans were added. Requires compileLock.
        private bool LearnPivotPlans()
        {
            Volatile.Write(ref pivotPlansPending, 0);
            bool added = false;
            foreach (SparseSystem sys in sparseSystems.Values)
            {
                double[,] A = sys.TakeSnapshot();
                if (A == null || sys.Plans.Count >= MaxPivotPlans)
                    continue;
                // If an existing plan can solve this matrix, the plan that failed was probably just tried first.
                if (sys.Plans.Any(p => PlanWorks(p, sys.Pattern, A)))
                    continue;
                var plan = ChoosePivots(sys.Pattern, A, sys.Constant);
                if (plan != null && PlanWorks(plan, sys.Pattern, A))
                {
                    sys.AddPlan(plan);
                    added = true;
                }
            }
            return added;
        }

        /// <summary>
        /// Get the sparse systems for the Newton iterations of Solution, with their plans. Systems that can't be
        /// solved with the sparse solver (not square) are not included. Requires compileLock.
        /// </summary>
        private Dictionary<NewtonIteration, SparseSystem> PlanSparseSolves(TransientSolution Solution)
        {
            var systems = new Dictionary<NewtonIteration, SparseSystem>();
            if (!sparseSolve)
                return systems;

            LearnPivotPlans();

            // Find the systems, and the patterns of their matrices.
            var newSystems = new List<NewtonIteration>();
            foreach (NewtonIteration S in Solution.Solutions.OfType<NewtonIteration>())
            {
                LinearCombination[] eqs = S.Equations.ToArray();
                Expression[] deltas = S.UnknownDeltas.ToArray();
                int N = deltas.Length;
                if (eqs.Length != N || N == 0)
                    continue;

                bool[,] pattern = new bool[N, N];
                bool[,] constant = new bool[N, N];
                var key = new System.Text.StringBuilder();
                key.Append(N).Append(':');
                for (int i = 0; i < N; ++i)
                {
                    for (int j = 0; j < N; ++j)
                    {
                        Expression aij = eqs[i][deltas[j]];
                        pattern[i, j] = !aij.EqualsZero();
                        constant[i, j] = aij is Constant;
                        key.Append(pattern[i, j] ? '1' : '0');
                    }
                }

                if (!sparseSystems.TryGetValue(key.ToString(), out SparseSystem sys))
                {
                    sys = new SparseSystem(this, pattern, constant);
                    sparseSystems[key.ToString()] = sys;
                    newSystems.Add(S);
                }
                systems[S] = sys;
            }

            // Plan new systems using estimates of the matrices at the current state.
            if (newSystems.Count > 0)
            {
                Dictionary<NewtonIteration, double[,]> estimates = EstimateJacobians(Solution, newSystems);
                foreach (NewtonIteration S in newSystems)
                {
                    SparseSystem sys = systems[S];
                    var plan = ChoosePivots(sys.Pattern, estimates[S], sys.Constant);
                    if (plan != null)
                        sys.AddPlan(plan);
                }
            }

            foreach (NewtonIteration S in systems.Keys.ToList())
                if (systems[S].Plans.Count == 0)
                    systems.Remove(S);
            return systems;
        }

        // Estimate the Jacobians of the systems at the current state of the simulation, by evaluating the solutions
        // in order, starting from the global state (the previous time steps). Entries that can't be evaluated are 1.
        private Dictionary<NewtonIteration, double[,]> EstimateJacobians(TransientSolution Solution, IEnumerable<NewtonIteration> Systems)
        {
            var result = new Dictionary<NewtonIteration, double[,]>();
            var values = new Dictionary<Expression, Expression>();
            foreach (KeyValuePair<Expression, GlobalExpr<double>> i in globals)
                values[i.Key] = Constant.New(i.Value.Value);
            foreach (Expression i in Input.Distinct())
                if (!values.ContainsKey(i))
                    values[i] = Constant.New(0.0);
            values[t] = Constant.New(0.0);

            var remaining = new HashSet<NewtonIteration>(Systems);
            foreach (SolutionSet ss in Solution.Solutions)
            {
                if (remaining.Count == 0)
                    break;
                if (ss is LinearSolutions L)
                {
                    foreach (Arrow i in L.Solutions)
                        Estimate(i.Left, i.Right, values);
                }
                else if (ss is NewtonIteration S)
                {
                    foreach (Arrow i in S.Guesses)
                        Estimate(i.Left, i.Right, values);
                    if (!remaining.Remove(S))
                        continue;

                    LinearCombination[] eqs = S.Equations.ToArray();
                    Expression[] deltas = S.UnknownDeltas.ToArray();
                    int N = deltas.Length;
                    double[,] A = new double[N, N];
                    for (int i = 0; i < N; ++i)
                    {
                        for (int j = 0; j < N; ++j)
                        {
                            Expression aij = eqs[i][deltas[j]];
                            if (aij.EqualsZero())
                                continue;
                            double v = EvaluateEstimate(aij, values);
                            A[i, j] = double.IsNaN(v) ? 1.0 : v;
                        }
                    }
                    result[S] = A;
                }
            }
            return result;
        }

        private static void Estimate(Expression Var, Expression Value, Dictionary<Expression, Expression> Values)
        {
            double v = EvaluateEstimate(Value, Values);
            if (!double.IsNaN(v))
                Values[Var] = Constant.New(v);
        }

        // Evaluate x numerically, or NaN if it can't be evaluated.
        private static double EvaluateEstimate(Expression x, Dictionary<Expression, Expression> Values)
        {
            try
            {
                if (x.Evaluate(Values) is Constant c)
                {
                    double v = (double)c;
                    if (!double.IsInfinity(v))
                        return v;
                }
            }
            catch (Exception) { }
            return double.NaN;
        }

        /// <summary>
        /// Choose a pivot order for the LU decomposition of a matrix with the given pattern and values: at each step,
        /// among the pivots that are not too small relative to their column, pick the one with the smallest
        /// Markowitz cost (a bound on the fill-in it causes). Ties are broken in favor of constant entries (which
        /// can't become small as the circuit changes), then larger entries.
        /// </summary>
        /// <returns>The pivots, or null if the matrix is structurally singular.</returns>
        private static (int, int)[] ChoosePivots(bool[,] Pattern, double[,] Values, bool[,] Constant)
        {
            int N = Pattern.GetLength(0);
            bool[,] P = (bool[,])Pattern.Clone();
            bool[,] C = (bool[,])Constant.Clone();
            double[,] A = (double[,])Values.Clone();
            bool[] rowDone = new bool[N], colDone = new bool[N];
            var pivots = new (int, int)[N];

            for (int k = 0; k < N; ++k)
            {
                int[] rowCount = new int[N], colCount = new int[N];
                for (int i = 0; i < N; ++i)
                    for (int j = 0; j < N; ++j)
                        if (!rowDone[i] && !colDone[j] && P[i, j])
                        {
                            ++rowCount[i];
                            ++colCount[j];
                        }

                int pr = -1, pc = -1;
                long bestCost = long.MaxValue;
                bool bestConstant = false;
                double bestRelative = 0;
                for (int j = 0; j < N; ++j)
                {
                    if (colDone[j])
                        continue;
                    double colMax = 0;
                    for (int i = 0; i < N; ++i)
                        if (!rowDone[i] && P[i, j])
                            colMax = Math.Max(colMax, Math.Abs(A[i, j]));

                    for (int i = 0; i < N; ++i)
                    {
                        if (rowDone[i] || !P[i, j])
                            continue;
                        double relative = colMax > 0 ? Math.Abs(A[i, j]) / colMax : 1.0;
                        if (relative < PlanPivotThreshold)
                            continue;
                        long cost = (long)(rowCount[i] - 1) * (colCount[j] - 1);
                        bool better =
                            cost < bestCost ||
                            (cost == bestCost && C[i, j] && !bestConstant) ||
                            (cost == bestCost && C[i, j] == bestConstant && relative > bestRelative);
                        if (better)
                        {
                            pr = i;
                            pc = j;
                            bestCost = cost;
                            bestConstant = C[i, j];
                            bestRelative = relative;
                        }
                    }
                }
                if (pr < 0)
                    return null;

                pivots[k] = (pr, pc);
                rowDone[pr] = true;
                colDone[pc] = true;

                // Eliminate the pivot column from the remaining rows, tracking the fill-in.
                double p = A[pr, pc];
                for (int i = 0; i < N; ++i)
                {
                    if (rowDone[i] || !P[i, pc])
                        continue;
                    double l = p != 0 ? A[i, pc] / p : 0;
                    for (int j = 0; j < N; ++j)
                    {
                        if (colDone[j] || !P[pr, j])
                            continue;
                        if (!P[i, j])
                        {
                            P[i, j] = true;
                            C[i, j] = false;
                        }
                        else
                        {
                            C[i, j] = C[i, j] && C[pr, j] && C[i, pc] && C[pr, pc];
                        }
                        A[i, j] -= l * A[pr, j];
                    }
                }
            }
            return pivots;
        }

        // Check if the plan passes the runtime pivot checks for the matrix A, like the generated code.
        private static bool PlanWorks((int Row, int Col)[] Plan, bool[,] Pattern, double[,] Values)
        {
            int N = Pattern.GetLength(0);
            bool[,] P = (bool[,])Pattern.Clone();
            double[,] A = (double[,])Values.Clone();
            bool[] rowDone = new bool[N], colDone = new bool[N];
            foreach ((int pr, int pc) in Plan)
            {
                double p = A[pr, pc];
                double colMax = 0;
                for (int i = 0; i < N; ++i)
                    if (!rowDone[i] && i != pr && P[i, pc])
                        colMax = Math.Max(colMax, Math.Abs(A[i, pc]));
                if (!(Math.Abs(p) > RuntimePivotThreshold * colMax))
                    return false;

                rowDone[pr] = true;
                colDone[pc] = true;
                for (int i = 0; i < N; ++i)
                {
                    if (rowDone[i] || !P[i, pc])
                        continue;
                    double l = A[i, pc] / p;
                    for (int j = 0; j < N; ++j)
                    {
                        if (colDone[j] || !P[pr, j])
                            continue;
                        P[i, j] = true;
                        A[i, j] -= l * A[pr, j];
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// Generate code to solve the system of equations sum(Equations[i][Unknowns[j]]*Unknowns[j]) + Equations[i][1] = 0
        /// for the Unknowns, using the plans of System. Falls back to the dense solver if no plan works.
        /// </summary>
        private static void SolveSparse(CodeGen code, LinqExpr Ab, IEnumerable<LinearCombination> Equations, IEnumerable<Expression> Unknowns, SparseSystem System)
        {
            LinearCombination[] eqs = Equations.ToArray();
            Expression[] deltas = Unknowns.ToArray();
            int N = deltas.Length;
            int K = System.Plans.Count;
            LinqExpr sys = LinqExpr.Constant(System);

            // Compute the entries of the matrix. Column N is the right hand side. null entries are zero.
            LinqExpr[,] a0 = new LinqExpr[N, N + 1];
            for (int i = 0; i < N; ++i)
            {
                for (int j = 0; j < N; ++j)
                    if (System.Pattern[i, j])
                        a0[i, j] = code.DeclInit<double>("J" + i + "_" + j, code.Compile(eqs[i][deltas[j]]));
                a0[i, N] = code.DeclInit<double>("F" + i, code.Compile(eqs[i][1]));
            }


            // The solutions, assigned by one of the solvers below.
            ParamExpr[] x = deltas.Select(i => code.Decl(i)).ToArray();
            GenerateSparseSolve(code, Ab, a0, x, System);
        }

        // Generate the code that solves the system with the matrix entries a0 (column N is the right hand side, null
        // entries are zero) using the plans of System, or the dense solver if none of them work, assigning the solution
        // to x.
        private static void GenerateSparseSolve(CodeGen code, LinqExpr Ab, LinqExpr[,] a0, ParamExpr[] x, SparseSystem System)
        {
            int N = x.Length;
            int K = System.Plans.Count;
            LinqExpr sys = LinqExpr.Constant(System);

            string name = code.LabelName();
            var retry = LinqExpr.Label("sparse_retry_" + name);
            var failed = LinqExpr.Label("sparse_failed_" + name);
            var success = LinqExpr.Label("sparse_success_" + name);
            var done = LinqExpr.Label("sparse_done_" + name);
            var planLabels = Enumerable.Range(0, K).Select(i => LinqExpr.Label("sparse_plan_" + name + "_" + i)).ToArray();

            code.Add(LinqExpr.PreIncrementAssign(LinqExpr.Field(sys, nameof(SparseSystem.Solves))));

            // Start with the plan that worked last time.
            LinqExpr plan = code.DeclInit<int>("plan" + name, LinqExpr.Field(sys, nameof(SparseSystem.Last)));
            LinqExpr tries = code.DeclInit<int>("tries" + name, LinqExpr.Constant(0));
            code.Add(LinqExpr.Label(retry));
            for (int p = 1; p < K; ++p)
                code.Add(LinqExpr.IfThen(LinqExpr.Equal(plan, LinqExpr.Constant(p)), LinqExpr.Goto(planLabels[p])));

            for (int p = 0; p < K; ++p)
            {
                code.Add(LinqExpr.Label(planLabels[p]));
                GeneratePlan(code, a0, x, System.Plans[p], failed);
                code.Add(LinqExpr.Goto(success));
            }

            // The plan failed, try the next one.
            code.Add(LinqExpr.Label(failed));
            code.Add(LinqExpr.PreIncrementAssign(tries));
            code.Add(LinqExpr.IfThen(LinqExpr.LessThan(tries, LinqExpr.Constant(K)), LinqExpr.Block(
                LinqExpr.Assign(plan, LinqExpr.Modulo(LinqExpr.Add(plan, LinqExpr.Constant(1)), LinqExpr.Constant(K))),
                LinqExpr.Goto(retry))));

            // No plan worked, use the dense solver, and record the matrix so a plan can be made for it.
            for (int i = 0; i < N; ++i)
            {
                LinqExpr Abi = code.ReDeclInit<double[]>("Abi", LinqExpr.ArrayAccess(Ab, LinqExpr.Constant(i)));
                for (int j = 0; j <= N; ++j)
                    code.Add(LinqExpr.Assign(LinqExpr.ArrayAccess(Abi, LinqExpr.Constant(j)), a0[i, j] ?? LinqExpr.Constant(0.0)));
            }
            code.Add(LinqExpr.Call(sys, typeof(SparseSystem).GetMethod(nameof(SparseSystem.RecordFallback)), Ab));
            code.Add(LinqExpr.Call(
                GetMethod<Simulation>(Vector.IsHardwareAccelerated ? nameof(SolveVector) : nameof(Solve), Ab.Type, typeof(int), typeof(int)),
                Ab,
                LinqExpr.Constant(N),
                LinqExpr.Constant(N + 1)));
            for (int j = 0; j < N; ++j)
                code.Add(LinqExpr.Assign(x[j], LinqExpr.Negate(LinqExpr.ArrayAccess(LinqExpr.ArrayAccess(Ab, LinqExpr.Constant(j)), LinqExpr.Constant(N)))));
            code.Add(LinqExpr.Goto(done));

            code.Add(LinqExpr.Label(success));
            code.Add(LinqExpr.Assign(LinqExpr.Field(sys, nameof(SparseSystem.Last)), plan));
            code.Add(LinqExpr.Label(done));
        }

        // Generate the LU decomposition and back substitution for one plan. Jumps to Failed if a pivot is too small.
        private static void GeneratePlan(CodeGen code, LinqExpr[,] a0, ParamExpr[] x, (int Row, int Col)[] Plan, System.Linq.Expressions.LabelTarget Failed)
        {
            int N = x.Length;

            // The working entries of the decomposition. Entries that start as zero are created by fill-in.
            LinqExpr[,] a = new LinqExpr[N, N + 1];
            for (int i = 0; i < N; ++i)
                for (int j = 0; j <= N; ++j)
                    if (a0[i, j] != null)
                        a[i, j] = code.DeclInit<double>("a" + i + "_" + j, a0[i, j]);

            bool[] rowDone = new bool[N], colDone = new bool[N];
            var inv = new LinqExpr[N];
            for (int k = 0; k < N; ++k)
            {
                (int pr, int pc) = Plan[k];
                LinqExpr p = a[pr, pc];

                List<int> rows = Enumerable.Range(0, N).Where(i => !rowDone[i] && i != pr && a[i, pc] != null).ToList();

                // Check the pivot. Comparisons with NaN are false, so NaNs fail too.
                LinqExpr ok;
                if (rows.Count > 0)
                {
                    LinqExpr colMax = rows.Select(i => Abs(a[i, pc])).Aggregate((l, r) => LinqExpr.Call(GetMethod(typeof(Math), "Max", typeof(double), typeof(double)), l, r));
                    ok = LinqExpr.GreaterThan(Abs(p), LinqExpr.Multiply(LinqExpr.Constant(RuntimePivotThreshold), colMax));
                }
                else
                {
                    ok = LinqExpr.GreaterThan(Abs(p), LinqExpr.Constant(0.0));
                }
                code.Add(LinqExpr.IfThen(LinqExpr.Not(ok), LinqExpr.Goto(Failed)));

                inv[k] = code.DeclInit<double>("inv" + k, LinqExpr.Divide(LinqExpr.Constant(1.0), p));
                rowDone[pr] = true;
                colDone[pc] = true;

                foreach (int i in rows)
                {
                    LinqExpr l = code.DeclInit<double>("l" + i + "_" + pc, LinqExpr.Multiply(a[i, pc], inv[k]));
                    for (int j = 0; j <= N; ++j)
                    {
                        if ((j < N && colDone[j]) || a[pr, j] == null)
                            continue;
                        LinqExpr lu = LinqExpr.Multiply(l, a[pr, j]);
                        if (a[i, j] != null)
                            code.Add(LinqExpr.SubtractAssign(a[i, j], lu));
                        else
                            a[i, j] = code.DeclInit<double>("a" + i + "_" + j, LinqExpr.Negate(lu));
                    }
                }
            }

            // Back substitution. The solution is the negative of the solution y of A*y = F, so the solved x = -y are
            // added instead of subtracted: x[pc] = -(F[pr] + sum(A[pr, c]*x[c]))/A[pr, pc].
            for (int k = N - 1; k >= 0; --k)
            {
                (int pr, int pc) = Plan[k];
                LinqExpr sum = a[pr, N];
                for (int k2 = k + 1; k2 < N; ++k2)
                {
                    int c = Plan[k2].Col;
                    if (a[pr, c] != null)
                        sum = LinqExpr.Add(sum, LinqExpr.Multiply(a[pr, c], x[c]));
                }
                code.Add(LinqExpr.Assign(x[pc], LinqExpr.Negate(LinqExpr.Multiply(sum, inv[k]))));
            }
        }
    }
}
