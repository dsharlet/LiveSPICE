using ComputerAlgebra;
using ComputerAlgebra.LinqCompiler;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading;
using Util;
using LinqExpr = System.Linq.Expressions.Expression;
using ParamExpr = System.Linq.Expressions.ParameterExpression;

namespace Circuit
{
    /// <summary>
    /// Exception thrown when a simulation does not converge.
    /// </summary>
    public class SimulationDiverged : FailedToConvergeException
    {
        private long at;
        /// <summary>
        /// Sample number at which the simulation diverged.
        /// </summary>
        public long At { get { return at; } }

        public SimulationDiverged(string Message, long At) : base(Message) { at = At; }

        public SimulationDiverged(int At) : base("Simulation diverged.") { at = At; }
    }

    /// <summary>
    /// Simulate a circuit.
    /// </summary>
    public partial class Simulation
    {
        protected static readonly Variable t = TransientSolution.t;

        // Largest delay we expect to see. BDF6 is the largest possible
        // realistic (or theoretically possible?) method.
        protected const int MaxDelay = -6;

        private long n = 0;
        /// <summary>
        /// Get which sample the simulation is at.
        /// </summary>
        public long At { get { return n; } }
        /// <summary>
        /// Get the simulation time.
        /// </summary>
        public double Time { get { return At * TimeStep; } }

        /// <summary>
        /// Get the timestep for the simulation.
        /// </summary>
        public double TimeStep { get { return compiled.TimeStep; } }

        private ILog log = new NullLog();
        /// <summary>
        /// Log associated with this simulation.
        /// </summary>
        public ILog Log { get { return log; } set { log = value; } }

        // The solution, inputs and outputs, and the process compiled for them. These are swapped together
        // atomically, so Run always sees a process that matches its solution and buffers.
        private sealed class CompiledSolution
        {
            public readonly TransientSolution Solution;
            public readonly Expression[] Input;
            public readonly Expression[] Output;
            public readonly Action<int, double, double[][], double[][]> Process;
            // The time step of one output sample.
            public readonly double TimeStep;
            // Buffer arrays reused by Run, to avoid allocating on every call.
            public readonly double[][] InputBuffers;
            public readonly double[][] OutputBuffers;

            public CompiledSolution(TransientSolution Solution, int Oversample, Expression[] Input, Expression[] Output, Action<int, double, double[][], double[][]> Process)
            {
                this.Solution = Solution;
                this.Input = Input;
                this.Output = Output;
                this.Process = Process;
                TimeStep = (double)(Solution.TimeStep * Oversample);
                InputBuffers = new double[Input.Length][];
                OutputBuffers = new double[Output.Length][];
            }
        }
        private volatile CompiledSolution compiled;
        // The output expressions of the process being run.
        internal Expression[] RunningOutput { get { return compiled.Output; } }
        // Serializes compiling processes, which also modifies the globals.
        private readonly object compileLock = new object();

        /// <summary>
        /// Solution of the circuit we are simulating. Setting this invalidates the compiled process, which will be
        /// compiled on the next call to Run. Use UpdateSolution to compile the new solution on another thread instead.
        /// </summary>
        public TransientSolution Solution
        {
            get { return compiled.Solution; }
            set { compiled = new CompiledSolution(value, oversample, input, output, null); }
        }

        private int oversample = 8;
        /// <summary>
        /// Oversampling factor for this simulation.
        /// </summary>
        public int Oversample { get { return oversample; } set { oversample = value; InvalidateProcess(); } }

        private int iterations = 32;
        /// <summary>
        /// Maximum number of iterations allowed for the simulation to converge.
        /// </summary>
        public int Iterations { get { return iterations; } set { iterations = value; InvalidateProcess(); } }

        /// <summary>
        /// The sampling rate of this simulation, the sampling rate of the transient solution divided by the oversampling factor.
        /// </summary>
        public Expression SampleRate { get { return 1 / (Solution.TimeStep * oversample); } }

        private Expression[] input = new Expression[] { };
        /// <summary>
        /// Expressions representing input samples.
        /// </summary>
        public IEnumerable<Expression> Input { get { return input; } set { input = value.ToArray(); InvalidateProcess(); } }

        private Expression[] output = new Expression[] { };
        /// <summary>
        /// Expressions for output samples.
        /// </summary>
        public IEnumerable<Expression> Output { get { return output; } set { output = value.ToArray(); InvalidateProcess(); } }

        // Stores any global state in the simulation (previous state values, mostly).
        private Dictionary<Expression, GlobalExpr<double>> globals = new Dictionary<Expression, GlobalExpr<double>>();

        private bool extrapolateGuesses = true;
        /// <summary>
        /// Start Newton's method from a linear extrapolation of the two previous values of the unknowns, instead of the
        /// previous value.
        /// </summary>
        public bool ExtrapolateGuesses { get { return extrapolateGuesses; } set { extrapolateGuesses = value; InvalidateProcess(); } }
        // Add a new global and set it to 0 if it didn't already exist.
        private void AddGlobal(Expression Name)
        {
            if (!globals.ContainsKey(Name))
                globals.Add(Name, new GlobalExpr<double>(0.0));
        }

        /// <summary>
        /// Create a simulation using the given solution and the specified inputs/outputs.
        /// </summary>
        /// <param name="Solution">Transient solution to run.</param>
        /// <param name="Input">Expressions in the solution to be defined by input samples.</param>
        /// <param name="Output">Expressions describing outputs to be saved from the simulation.</param>
        public Simulation(TransientSolution Solution)
        {
            compiled = new CompiledSolution(Solution, oversample, input, output, null);

            // If any system depends on the previous value of an unknown, we need a global variable for it.
            for (int n = -1; n >= MaxDelay; n--)
            {
                Arrow t_tn = Arrow.New(t, t + n * Solution.TimeStep);
                IEnumerable<Expression> unknowns_tn = Solution.Solutions.SelectMany(i => i.Unknowns).Select(i => i.Evaluate(t_tn));
                if (!Solution.Solutions.Any(i => i.DependsOn(unknowns_tn)))
                    break;
                
                foreach (Expression i in Solution.Solutions.SelectMany(i => i.Unknowns))
                    AddGlobal(i.Evaluate(t_tn));
            }

            // Also need globals for any Newton's method unknowns, for the two previous timesteps (the initial guesses
            // extrapolate from them).
            Arrow t_t1 = Arrow.New(t, t - Solution.TimeStep);
            Arrow t_t2 = Arrow.New(t, t - 2 * Solution.TimeStep);
            foreach (Expression i in Solution.Solutions.OfType<NewtonIteration>().SelectMany(i => i.Unknowns))
            {
                AddGlobal(i.Evaluate(t_t1));
                AddGlobal(i.Evaluate(t_t2));
            }

            // Set the global values to the initial conditions of the solution.
            foreach (KeyValuePair<Expression, GlobalExpr<double>> i in globals)
            {
                // Dumb hack to get f[t - x] -> f[0] for any x.
                Expression i_t0 = i.Key.Evaluate(t, Real.Infinity).Substitute(Real.Infinity, 0);
                Expression init = i_t0.Evaluate(Solution.InitialConditions);
                i.Value.Value = init is Constant ? (double)init : 0.0;
            }

            InvalidateProcess();
        }

        /// <summary>
        /// Process some samples with this simulation. The Input and Output buffers must match the enumerations provided
        /// at initialization.
        /// </summary>
        /// <param name="N">Number of samples to process.</param>
        /// <param name="Input">Buffers that describe the input samples.</param>
        /// <param name="Output">Buffers to receive output samples.</param>
        public void Run(int N, IEnumerable<double[]> Input, IEnumerable<double[]> Output)
        {
            CompiledSolution c = compiled;
            if (c.Process == null)
                c = CompileProcess();
            Run(c, N, Input.AsArray(), Output.AsArray());
        }

        /// <summary>
        /// Process some samples with this simulation. The buffers are found by calling Input and Output for
        /// each input and output expression of the process being run, so they always match it, even if the
        /// process is concurrently replaced with Update.
        /// </summary>
        /// <param name="N">Number of samples to process.</param>
        /// <param name="Input">Returns the buffer for an input expression.</param>
        /// <param name="Output">Returns the buffer for an output expression.</param>
        public void Run(int N, Func<Expression, double[]> Input, Func<Expression, double[]> Output)
        {
            CompiledSolution c = compiled;
            if (c.Process == null)
                c = CompileProcess();
            for (int i = 0; i < c.Input.Length; ++i)
                c.InputBuffers[i] = Input(c.Input[i]);
            for (int i = 0; i < c.Output.Length; ++i)
                c.OutputBuffers[i] = Output(c.Output[i]);
            Run(c, N, c.InputBuffers, c.OutputBuffers);
        }

        private void Run(CompiledSolution c, int N, double[][] Input, double[][] Output)
        {
            try
            {
                try
                {
                    c.Process(N, n * c.TimeStep, Input, Output);
                    n += N;
                }
                catch (TargetInvocationException Ex)
                {
                    throw Ex.InnerException;
                }
            }
            catch (SimulationDiverged Ex)
            {
                throw new SimulationDiverged("Simulation diverged near t = " + Quantity.ToString(Time, Units.s) + " + " + Ex.At, n + Ex.At);
            }
        }
        public void Run(int N, IEnumerable<double[]> Output) { Run(N, new double[][] { }, Output); }
        public void Run(double[] Input, IEnumerable<double[]> Output) { Run(Input.Length, new[] { Input }, Output); }
        public void Run(double[] Input, double[] Output) { Run(Input.Length, new[] { Input }, new[] { Output }); }

        // Force rebuilding of the process function.
        private void InvalidateProcess()
        {
            compiled = new CompiledSolution(compiled.Solution, oversample, input, output, null);
        }

        // Compile the process for the current solution, if it isn't compiled already.
        private CompiledSolution CompileProcess()
        {
            lock (compileLock)
            {
                CompiledSolution c = compiled;
                if (c.Process == null)
                {
                    Action<int, double, double[][], double[][]> process = DefineProcess(c.Solution);
                    c = new CompiledSolution(c.Solution, oversample, input, output, process);
                    compiled = c;
                }
                return c;
            }
        }

        /// <summary>
        /// Compile the process for the current solution now, instead of on the next call to Run. This can be called
        /// from any thread, so the (slow) compilation can happen away from the thread calling Run.
        /// </summary>
        public void Compile() { CompileProcess(); }

        /// <summary>
        /// Replace the solution being simulated, keeping the state of the simulation. The new solution is compiled
        /// on the calling thread, and then swapped in atomically. This can be called from a background thread while
        /// another thread is calling Run: Run continues with the previous solution until the new one is ready.
        /// The new solution should have the same time step as the current one.
        /// </summary>
        public void UpdateSolution(TransientSolution Solution) { Update(Solution, input, output); }

        /// <summary>
        /// Like UpdateSolution, but also changes the inputs and outputs of the simulation. Buffers passed to Run
        /// must match the Input and Output of the process that is running: use the Run overload taking functions
        /// to get the buffers, which matches them to the running process.
        /// </summary>
        public void Update(TransientSolution Solution, IEnumerable<Expression> Input, IEnumerable<Expression> Output)
        {
            lock (compileLock)
            {
                // Set the fields directly, the property setters would invalidate the running process.
                input = Input.ToArray();
                output = Output.ToArray();
                Action<int, double, double[][], double[][]> process = DefineProcess(Solution);
                compiled = new CompiledSolution(Solution, oversample, input, output, process);
            }
        }

        // The resulting lambda processes N samples, using buffers provided for Input and Output:
        //  void Process(int N, double t0, double T, double[] Input0 ..., double[] Output0 ...)
        //  { ... }
        private Action<int, double, double[][], double[][]> DefineProcess(TransientSolution Solution)
        {
            // Map expressions to identifiers in the syntax tree.
            var inputs = new List<KeyValuePair<Expression, LinqExpr>>();
            var outputs = new List<KeyValuePair<Expression, LinqExpr>>();

            // Lambda code generator.
            CodeGen code = new CodeGen();

            // Create parameters for the basic simulation info (N, t, Iterations).
            ParamExpr SampleCount = code.Decl<int>(Scope.Parameter, "SampleCount");
            ParamExpr t = code.Decl(Scope.Parameter, Simulation.t);
            var ins = code.Decl<double[][]>(Scope.Parameter, "ins");
            var outs = code.Decl<double[][]>(Scope.Parameter, "outs");

            // Create buffer parameters for each input...
            for (int i = 0; i < input.Length; i++)
            {
                inputs.Add(new KeyValuePair<Expression, LinqExpr>(input[i], LinqExpr.ArrayAccess(ins, LinqExpr.Constant(i))));
            }

            // ... and output.
            for (int i = 0; i < output.Length; i++)
            {
                outputs.Add(new KeyValuePair<Expression, LinqExpr>(output[i], LinqExpr.ArrayAccess(outs, LinqExpr.Constant(i))));
            }

            Arrow t_t1 = Arrow.New(Simulation.t, Simulation.t - Solution.TimeStep);
            Arrow t_t2 = Arrow.New(Simulation.t, Simulation.t - 2 * Solution.TimeStep);

            // Create globals to store previous values of inputs.
            foreach (Expression i in Input.Distinct())
                AddGlobal(i.Evaluate(t_t1));

            // Define lambda body.

            // int Zero = 0
            LinqExpr Zero = LinqExpr.Constant(0);

            // double h = T / Oversample
            LinqExpr h = LinqExpr.Constant((double)(Solution.TimeStep * oversample) / (double)Oversample);

            // double invOversample = 1 / Oversample
            LinqExpr invOversample = LinqExpr.Constant(1.0 / (double)Oversample);

            // Load the globals to local variables and add them to the map.
            foreach (KeyValuePair<Expression, GlobalExpr<double>> i in globals)
                code.DeclInit(i.Key, i.Value);

            foreach (KeyValuePair<Expression, LinqExpr> i in inputs)
                code.DeclInit(i.Key, code[i.Key.Evaluate(t_t1)]);

            // Create arrays for linear systems.
            int M = Solution.Solutions.OfType<NewtonIteration>().Max(i => i.Equations.Count(), 0);
            int N = Solution.Solutions.OfType<NewtonIteration>().Max(i => i.UnknownDeltas.Count(), 0);
            // If there is an underdetermined system of equations, avoid out of bounds reads.
            M = Math.Max(M, N);
            // Add a column for the solution vector.
            ++N;
            Log.WriteLine(MessageType.Verbose, Vector.IsHardwareAccelerated ? "Vector hardware acceleration enabled" : "No vector hardware acceleration");

            // Plan how to solve the Newton iterations, using the sparsity of the systems.
            Dictionary<NewtonIteration, SparseSystem> sparseSystems = PlanSparseSolves(Solution);

            // The arrays are allocated once here, so running the process doesn't allocate.
            double[][] jxf = new double[M][];
            for (int j = 0; j < M; ++j)
                jxf[j] = new double[Vector.IsHardwareAccelerated ? N + Vector<double>.Count - 1 : N];
            LinqExpr JxF = LinqExpr.Constant(jxf);
            LinqExpr piv = LinqExpr.Constant(new int[M]);
            LinqExpr rhs = LinqExpr.Constant(new double[M]);

            // for (int n = 0; n < SampleCount; ++n)
            ParamExpr n = code.Decl<int>("n");
            code.For(
                () => code.Add(LinqExpr.Assign(n, Zero)),
                LinqExpr.LessThan(n, SampleCount),
                () => code.Add(LinqExpr.PreIncrementAssign(n)),
                () =>
                {
                    // Prepare input samples for oversampling interpolation.
                    Dictionary<Expression, LinqExpr> dVi = new Dictionary<Expression, LinqExpr>();
                    foreach (Expression i in Input.Distinct())
                    {
                        LinqExpr Va = code[i];
                        // Sum all inputs with this key.
                        IEnumerable<LinqExpr> Vbs = inputs.Where(j => j.Key.Equals(i)).Select(j => j.Value);
                        LinqExpr Vb = LinqExpr.ArrayAccess(Vbs.First(), n);
                        foreach (LinqExpr j in Vbs.Skip(1))
                            Vb = LinqExpr.Add(Vb, LinqExpr.ArrayAccess(j, n));

                        // dVi = (Vb - Va) / Oversample
                        code.Add(LinqExpr.Assign(
                            Decl<double>(code, dVi, i, "d" + i.ToString().Replace("[t]", "")),
                            LinqExpr.Multiply(LinqExpr.Subtract(Vb, Va), invOversample)));
                    }

                    // Prepare output sample accumulators for low pass filtering.
                    Dictionary<Expression, LinqExpr> Vo = new Dictionary<Expression, LinqExpr>();
                    foreach (Expression i in Output.Distinct())
                        code.Add(LinqExpr.Assign(
                            Decl<double>(code, Vo, i, i.ToString().Replace("[t]", "")),
                            LinqExpr.Constant(0.0)));

                    // int ov = Oversample; 
                    // do { -- ov; } while(ov > 0)
                    ParamExpr ov = code.Decl<int>("ov");
                    code.Add(LinqExpr.Assign(ov, LinqExpr.Constant(Oversample)));
                    code.DoWhile(() =>
                    {
                        // t += h
                        code.Add(LinqExpr.AddAssign(t, h));

                        // Interpolate the input samples.
                        foreach (Expression i in Input.Distinct())
                            code.Add(LinqExpr.AddAssign(code[i], dVi[i]));

                        // Compile all of the SolutionSets in the solution.
                        foreach (SolutionSet ss in Solution.Solutions)
                        {
                            if (ss is LinearSolutions)
                            {
                                // Linear solutions are easy.
                                LinearSolutions S = (LinearSolutions)ss;
                                foreach (Arrow i in S.Solutions)
                                    code.DeclInit(i.Left, i.Right);
                            }
                            else if (ss is NewtonIteration)
                            {
                                NewtonIteration S = (NewtonIteration)ss;

                                // Start with the initial guesses from the solution (the previous value). If enabled, extrapolate
                                // linearly from the two previous values instead, which is usually closer, so Newton's
                                // method needs fewer iterations.
                                foreach (Arrow i in S.Guesses)
                                {
                                    Expression prev1 = i.Left.Evaluate(t_t1), prev2 = i.Left.Evaluate(t_t2);
                                    if (ExtrapolateGuesses && i.Right.Equals(prev1) && globals.ContainsKey(prev2))
                                        code.DeclInit(i.Left, LinqExpr.Subtract(LinqExpr.Multiply(LinqExpr.Constant(2.0), code[prev1]), code[prev2]));
                                    else
                                        code.DeclInit(i.Left, i.Right);
                                }

                                // int it = iterations
                                LinqExpr it = code.ReDeclInit<int>("it", Iterations);
                                LinearCombination[] sEqs = S.Equations.ToArray();
                                Expression[] sDeltas = S.UnknownDeltas.ToArray();
                                bool useShamanskii = !sparseSystems.ContainsKey(S) && sEqs.Length == sDeltas.Length && sDeltas.Length >= 4;
                                LinqExpr reuse = useShamanskii ? code.ReDeclInit<bool>("reuse", false) : null;

                                // do { ... --it } while(it > 0)
                                code.DoWhile((Break) =>
                                {
                                    // Solve the un-solved system.
                                    if (sparseSystems.TryGetValue(S, out SparseSystem sparse))
                                        SolveSparse(code, JxF, S.Equations, S.UnknownDeltas, sparse);
                                    else if (useShamanskii)
                                        SolveShamanskii(code, JxF, piv, rhs, reuse, sEqs, sDeltas);
                                    else
                                        Solve(code, JxF, sEqs, sDeltas);

                                    // Compile the pre-solved solutions.
                                    if (S.KnownDeltas != null)
                                        foreach (Arrow i in S.KnownDeltas)
                                            code.DeclInit(i.Left, i.Right);

                                    // bool done = true
                                    LinqExpr done = code.ReDeclInit("done", true);
                                    foreach (Expression i in S.Unknowns)
                                    {
                                        LinqExpr v = code[i];
                                        LinqExpr dv = code[NewtonIteration.Delta(i)];
                                        LinqExpr absV = code.ReDeclInit<double>("absV", Abs(v));
                                        LinqExpr absDv = code.ReDeclInit<double>("absDv", Abs(dv));

                                        // done &= (|dv| < |v|*epsilon)
                                        code.Add(LinqExpr.AndAssign(done, LinqExpr.LessThan(absDv, MultiplyAdd(absV, LinqExpr.Constant(1e-4), LinqExpr.Constant(1e-6)))));
                                        // Only reuse the Jacobian on the next step if this step stayed in the local basin.
                                        if (useShamanskii)
                                            code.Add(LinqExpr.AndAssign(reuse, LinqExpr.LessThan(absDv, MultiplyAdd(absV, LinqExpr.Constant(0.05), LinqExpr.Constant(0.05)))));
                                        // v += dv
                                        code.Add(LinqExpr.AddAssign(v, dv));
                                    }
                                    // if (done) break
                                    code.Add(LinqExpr.IfThen(done, Break));

                                    // --it;
                                    code.Add(LinqExpr.PreDecrementAssign(it));
                                }, LinqExpr.GreaterThan(it, Zero));

                                //// bool failed = false
                                //LinqExpr failed = Decl(code, code, "failed", LinqExpr.Constant(false));
                                //for (int i = 0; i < eqs.Length; ++i)
                                //    // failed |= |JxFi| > epsilon
                                //    code.Add(LinqExpr.OrAssign(failed, LinqExpr.GreaterThan(Abs(eqs[i].ToExpression().Compile(map)), LinqExpr.Constant(1e-3))));

                                //code.Add(LinqExpr.IfThen(failed, ThrowSimulationDiverged(n)));
                            }
                        }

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

                        // Vo += i
                        foreach (Expression i in Output.Distinct())
                        {
                            LinqExpr Voi = LinqExpr.Constant(0.0);
                            try
                            {
                                Voi = code.Compile(i);
                            }
                            catch (Exception Ex)
                            {
                                Log.WriteLine(MessageType.Warning, Ex.Message);
                            }
                            code.Add(LinqExpr.AddAssign(Vo[i], Voi));
                        }

                        // Vi_t0 = Vi
                        foreach (Expression i in Input.Distinct())
                            code.Add(LinqExpr.Assign(code[i.Evaluate(t_t1)], code[i]));

                        // --ov;
                        code.Add(LinqExpr.PreDecrementAssign(ov));
                    }, LinqExpr.GreaterThan(ov, Zero));

                    // Output[i][n] = Vo / Oversample
                    foreach (KeyValuePair<Expression, LinqExpr> i in outputs)
                        code.Add(LinqExpr.Assign(LinqExpr.ArrayAccess(i.Value, n), LinqExpr.Multiply(Vo[i.Key], invOversample)));

                    // Every 256 samples, check for divergence.
                    if (Vo.Any())
                        code.Add(LinqExpr.IfThen(LinqExpr.Equal(LinqExpr.And(n, LinqExpr.Constant(0xFF)), Zero),
                            LinqExpr.Block(Vo.Select(i => LinqExpr.IfThenElse(IsNotReal(i.Value),
                                ThrowSimulationDiverged(n),
                                LinqExpr.Assign(i.Value, RoundDenormToZero(i.Value)))))));
                });

            // Copy the global state variables back to the globals.
            foreach (KeyValuePair<Expression, GlobalExpr<double>> i in globals)
                code.Add(LinqExpr.Assign(i.Value, code[i.Key]));

            var lambda = code.Build<Action<int, double, double[][], double[][]>>();

            // If the JIT wouldn't optimize this method because it is too large, compile the process into several
            // methods instead (see SimulationSplit.cs).
            if (splitProcess && !JitSize.Of(lambda).Optimizable)
            {
                try
                {
                    return DefineSplitProcess(Solution);
                }
                catch (NotSupportedException Ex)
                {
                    Log.WriteLine(MessageType.Verbose, "Compiling the simulation as one method: {0}", Ex.Message);
                }
            }
            return lambda.Compile();
        }

        // Shamanskii-2 Newton solve for square systems (N >= 4):
        // Odd iterations evaluate J + b and factor LU; even iterations evaluate only b and back-solve.
        private static void SolveShamanskii(
            CodeGen code,
            LinqExpr LU,
            LinqExpr piv,
            LinqExpr rhs,
            LinqExpr reuse,
            LinearCombination[] eqs,
            Expression[] deltas)
        {
            int N = deltas.Length;

            code.SyncPoint();
            code.If(reuse,
                () =>
                {
                    code.SyncPoint();
                    for (int i = 0; i < N; ++i)
                        code.Add(LinqExpr.Assign(
                            LinqExpr.ArrayAccess(rhs, LinqExpr.Constant(i)),
                            code.Compile(eqs[i][1])));
                    code.Add(LinqExpr.Call(
                        GetMethod<Simulation>(nameof(BackSolve), LU.Type, piv.Type, rhs.Type, typeof(int)),
                        LU, piv, rhs, LinqExpr.Constant(N)));
                    code.Add(LinqExpr.Assign(reuse, LinqExpr.Constant(false)));
                    code.SyncPoint();
                },
                () =>
                {
                    code.SyncPoint();
                    for (int i = 0; i < N; ++i)
                    {
                        LinqExpr LUi = code.ReDeclInit<double[]>("LUi", LinqExpr.ArrayAccess(LU, LinqExpr.Constant(i)));
                        for (int x = 0; x < N; ++x)
                            code.Add(LinqExpr.Assign(
                                LinqExpr.ArrayAccess(LUi, LinqExpr.Constant(x)),
                                code.Compile(eqs[i][deltas[x]])));
                        code.Add(LinqExpr.Assign(
                            LinqExpr.ArrayAccess(rhs, LinqExpr.Constant(i)),
                            code.Compile(eqs[i][1])));
                    }
                    code.Add(LinqExpr.Call(
                        GetMethod<Simulation>(Vector.IsHardwareAccelerated ? nameof(FactorAndSolveVector) : nameof(FactorAndSolve), LU.Type, piv.Type, rhs.Type, typeof(int)),
                        LU, piv, rhs, LinqExpr.Constant(N)));
                    code.Add(LinqExpr.Assign(reuse, LinqExpr.Constant(true)));
                    code.SyncPoint();
                });

            for (int j = 0; j < N; ++j)
                code.DeclInit(deltas[j], LinqExpr.Negate(LinqExpr.ArrayAccess(rhs, LinqExpr.Constant(j))));
        }

        private static void FactorAndSolve(double[][] LU, int[] piv, double[] b, int N)
        {
            for (int j = 0; j < N; ++j)
            {
                int pi = j;
                double max = Math.Abs(LU[j][j]);
                for (int i = j + 1; i < N; ++i)
                {
                    double v = Math.Abs(LU[i][j]);
                    if (v > max) { pi = i; max = v; }
                }
                piv[j] = pi;
                if (pi != j)
                {
                    var tmp = LU[pi]; LU[pi] = LU[j]; LU[j] = tmp;
                    double tb = b[pi]; b[pi] = b[j]; b[j] = tb;
                }
                double[] LUj = LU[j];
                double p = LUj[j];
                if (p == 0.0) continue;
                double invP = 1.0 / p;
                double bj = b[j];
                for (int i = j + 1; i < N; ++i)
                {
                    double[] LUi = LU[i];
                    double aij = LUi[j];
                    if (aij == 0.0) continue;
                    double s = aij * invP;
                    LUi[j] = s;
                    for (int k = j + 1; k < N; ++k)
                        LUi[k] -= LUj[k] * s;
                    b[i] -= bj * s;
                }
            }
            for (int c = N - 1; c >= 0; --c)
            {
                double p = LU[c][c];
                if (p == 0.0) continue;
                double xc = b[c] / p;
                b[c] = xc;
                if (xc != 0.0)
                {
                    for (int r = 0; r < c; ++r)
                        b[r] -= LU[r][c] * xc;
                }
            }
        }

        private static void FactorAndSolveVector(double[][] LU, int[] piv, double[] b, int N)
        {
            int vectorLength = Vector<double>.Count;
            for (int j = 0; j < N; ++j)
            {
                int pi = j;
                double max = Math.Abs(LU[j][j]);
                for (int i = j + 1; i < N; ++i)
                {
                    double v = Math.Abs(LU[i][j]);
                    if (v > max) { pi = i; max = v; }
                }
                piv[j] = pi;
                if (pi != j)
                {
                    var tmp = LU[pi]; LU[pi] = LU[j]; LU[j] = tmp;
                    double tb = b[pi]; b[pi] = b[j]; b[j] = tb;
                }
                double[] LUj = LU[j];
                double p = LUj[j];
                if (p == 0.0) continue;
                double invP = 1.0 / p;
                double bj = b[j];
                for (int i = j + 1; i < N; ++i)
                {
                    double[] LUi = LU[i];
                    double aij = LUi[j];
                    if (aij == 0.0) continue;
                    double s = aij * invP;
                    LUi[j] = s;
                    for (int k = j + 1; k < N; k += vectorLength)
                    {
                        var src = new Vector<double>(LUj, k);
                        var dst = new Vector<double>(LUi, k);
                        (dst - src * s).CopyTo(LUi, k);
                    }
                    b[i] -= bj * s;
                }
            }
            for (int c = N - 1; c >= 0; --c)
            {
                double p = LU[c][c];
                if (p == 0.0) continue;
                double xc = b[c] / p;
                b[c] = xc;
                if (xc != 0.0)
                {
                    for (int r = 0; r < c; ++r)
                        b[r] -= LU[r][c] * xc;
                }
            }
        }

        private static void BackSolve(double[][] LU, int[] piv, double[] b, int N)
        {
            for (int j = 0; j < N; ++j)
            {
                int pi = piv[j];
                if (pi != j)
                {
                    double tb = b[pi]; b[pi] = b[j]; b[j] = tb;
                }
            }
            for (int j = 0; j < N; ++j)
            {
                double bj = b[j];
                if (bj != 0.0)
                {
                    for (int i = j + 1; i < N; ++i)
                        b[i] -= LU[i][j] * bj;
                }
            }
            for (int c = N - 1; c >= 0; --c)
            {
                double p = LU[c][c];
                if (p == 0.0) continue;
                double xc = b[c] / p;
                b[c] = xc;
                if (xc != 0.0)
                {
                    for (int r = 0; r < c; ++r)
                        b[r] -= LU[r][c] * xc;
                }
            }
        }

        // Solve a system of linear equations
        private static void Solve(CodeGen code, LinqExpr Ab, IEnumerable<LinearCombination> Equations, IEnumerable<Expression> Unknowns)
        {
            LinearCombination[] eqs = Equations.ToArray();
            Expression[] deltas = Unknowns.ToArray();

            int M = eqs.Length;
            int N = deltas.Length;

            if (M == 1 && N == 1)
            {
                LinqExpr a00 = code.Compile(eqs[0][deltas[0]]);
                LinqExpr b0 = code.Compile(eqs[0][1]);
                code.DeclInit(deltas[0], LinqExpr.Condition(
                    LinqExpr.NotEqual(a00, LinqExpr.Constant(0.0)),
                    LinqExpr.Divide(LinqExpr.Negate(b0), a00),
                    LinqExpr.Constant(0.0)));
                return;
            }

            if (M == 2 && N == 2)
            {
                LinqExpr a00 = code.Compile(eqs[0][deltas[0]]);
                LinqExpr a01 = code.Compile(eqs[0][deltas[1]]);
                LinqExpr b0 = code.Compile(eqs[0][1]);
                LinqExpr a10 = code.Compile(eqs[1][deltas[0]]);
                LinqExpr a11 = code.Compile(eqs[1][deltas[1]]);
                LinqExpr b1 = code.Compile(eqs[1][1]);

                LinqExpr det = code.ReDeclInit<double>("det2",
                    LinqExpr.Subtract(LinqExpr.Multiply(a00, a11), LinqExpr.Multiply(a01, a10)));
                LinqExpr invDet = code.ReDeclInit<double>("invDet2",
                    LinqExpr.Condition(
                        LinqExpr.NotEqual(det, LinqExpr.Constant(0.0)),
                        LinqExpr.Divide(LinqExpr.Constant(-1.0), det),
                        LinqExpr.Constant(0.0)));
                code.DeclInit(deltas[0], LinqExpr.Multiply(
                    LinqExpr.Subtract(LinqExpr.Multiply(a11, b0), LinqExpr.Multiply(a01, b1)), invDet));
                code.DeclInit(deltas[1], LinqExpr.Multiply(
                    LinqExpr.Subtract(LinqExpr.Multiply(a00, b1), LinqExpr.Multiply(a10, b0)), invDet));
                return;
            }

            if (M == 3 && N == 3)
            {
                LinqExpr a00 = code.Compile(eqs[0][deltas[0]]);
                LinqExpr a01 = code.Compile(eqs[0][deltas[1]]);
                LinqExpr a02 = code.Compile(eqs[0][deltas[2]]);
                LinqExpr b0 = code.Compile(eqs[0][1]);
                LinqExpr a10 = code.Compile(eqs[1][deltas[0]]);
                LinqExpr a11 = code.Compile(eqs[1][deltas[1]]);
                LinqExpr a12 = code.Compile(eqs[1][deltas[2]]);
                LinqExpr b1 = code.Compile(eqs[1][1]);
                LinqExpr a20 = code.Compile(eqs[2][deltas[0]]);
                LinqExpr a21 = code.Compile(eqs[2][deltas[1]]);
                LinqExpr a22 = code.Compile(eqs[2][deltas[2]]);
                LinqExpr b2 = code.Compile(eqs[2][1]);

                LinqExpr c00 = code.ReDeclInit<double>("c00", LinqExpr.Subtract(LinqExpr.Multiply(a11, a22), LinqExpr.Multiply(a12, a21)));
                LinqExpr c01 = code.ReDeclInit<double>("c01", LinqExpr.Subtract(LinqExpr.Multiply(a12, a20), LinqExpr.Multiply(a10, a22)));
                LinqExpr c02 = code.ReDeclInit<double>("c02", LinqExpr.Subtract(LinqExpr.Multiply(a10, a21), LinqExpr.Multiply(a11, a20)));
                LinqExpr det = code.ReDeclInit<double>("det3",
                    LinqExpr.Add(LinqExpr.Add(LinqExpr.Multiply(a00, c00), LinqExpr.Multiply(a01, c01)), LinqExpr.Multiply(a02, c02)));
                LinqExpr invDet = code.ReDeclInit<double>("invDet3",
                    LinqExpr.Condition(
                        LinqExpr.NotEqual(det, LinqExpr.Constant(0.0)),
                        LinqExpr.Divide(LinqExpr.Constant(-1.0), det),
                        LinqExpr.Constant(0.0)));

                LinqExpr c10 = LinqExpr.Subtract(LinqExpr.Multiply(a02, a21), LinqExpr.Multiply(a01, a22));
                LinqExpr c11 = LinqExpr.Subtract(LinqExpr.Multiply(a00, a22), LinqExpr.Multiply(a02, a20));
                LinqExpr c12 = LinqExpr.Subtract(LinqExpr.Multiply(a01, a20), LinqExpr.Multiply(a00, a21));
                LinqExpr c20 = LinqExpr.Subtract(LinqExpr.Multiply(a01, a12), LinqExpr.Multiply(a02, a11));
                LinqExpr c21 = LinqExpr.Subtract(LinqExpr.Multiply(a02, a10), LinqExpr.Multiply(a00, a12));
                LinqExpr c22 = LinqExpr.Subtract(LinqExpr.Multiply(a00, a11), LinqExpr.Multiply(a01, a10));

                code.DeclInit(deltas[0], LinqExpr.Multiply(
                    LinqExpr.Add(LinqExpr.Add(LinqExpr.Multiply(c00, b0), LinqExpr.Multiply(c10, b1)), LinqExpr.Multiply(c20, b2)), invDet));
                code.DeclInit(deltas[1], LinqExpr.Multiply(
                    LinqExpr.Add(LinqExpr.Add(LinqExpr.Multiply(c01, b0), LinqExpr.Multiply(c11, b1)), LinqExpr.Multiply(c21, b2)), invDet));
                code.DeclInit(deltas[2], LinqExpr.Multiply(
                    LinqExpr.Add(LinqExpr.Add(LinqExpr.Multiply(c02, b0), LinqExpr.Multiply(c12, b1)), LinqExpr.Multiply(c22, b2)), invDet));
                return;
            }

            // Initialize the matrix.
            for (int i = 0; i < M; ++i)
            {
                LinqExpr Abi = code.ReDeclInit<double[]>("Abi", LinqExpr.ArrayAccess(Ab, LinqExpr.Constant(i)));
                for (int x = 0; x < N; ++x)
                    code.Add(LinqExpr.Assign(
                        LinqExpr.ArrayAccess(Abi, LinqExpr.Constant(x)),
                        code.Compile(eqs[i][deltas[x]])));
                code.Add(LinqExpr.Assign(
                    LinqExpr.ArrayAccess(Abi, LinqExpr.Constant(N)),
                    code.Compile(eqs[i][1])));
            }
            // In case we have fewer equations than unknowns, we can avoid dumb failures to converge by just
            // avoiding "uninitialized" memory left over in the buffer from previous solutions.
            for (int i = M; i < N; ++i)
            {
                LinqExpr Abi = code.ReDeclInit<double[]>("Abi", LinqExpr.ArrayAccess(Ab, LinqExpr.Constant(i)));
                code.Add(LinqExpr.Assign(
                    LinqExpr.ArrayAccess(Abi, LinqExpr.Constant(N)), 
                    LinqExpr.Constant(0.0)));
            }

            // Fully solve this system of equations.
            code.Add(LinqExpr.Call(
                GetMethod<Simulation>(Vector.IsHardwareAccelerated ? nameof(SolveVector) : nameof(Solve), Ab.Type, typeof(int), typeof(int)),
                Ab,
                LinqExpr.Constant(M),
                LinqExpr.Constant(N + 1)));

            // Extract the solutions.
            for (int j = 0; j < N; ++j)
                code.DeclInit(deltas[j], LinqExpr.Negate(LinqExpr.ArrayAccess(LinqExpr.ArrayAccess(Ab, LinqExpr.Constant(j)), LinqExpr.Constant(N))));
        }

        // Pivoted Gaussian elimination + back-substitution (N^3/3 flops vs Gauss-Jordan's N^3/2).
        public static void Solve(double[][] Ab, int M, int N)
        {
            int nUnknowns = N - 1;
            int kMax = Math.Min(M, nUnknowns);

            // Forward elimination (upper triangular).
            for (int j = 0; j < kMax; ++j)
            {
                int pi = j;
                double max = Math.Abs(Ab[j][j]);

                for (int i = j + 1; i < M; ++i)
                {
                    double maxj = Math.Abs(Ab[i][j]);
                    if (maxj > max)
                    {
                        pi = i;
                        max = maxj;
                    }
                }

                if (pi != j)
                {
                    var tmp = Ab[pi];
                    Ab[pi] = Ab[j];
                    Ab[j] = tmp;
                }

                double[] Abj = Ab[j];
                double p = Abj[j];
                if (p == 0.0) continue;
                double invP = 1.0 / p;

                for (int i = j + 1; i < M; ++i)
                {
                    double[] Abi = Ab[i];
                    double aij = Abi[j];
                    if (aij == 0.0) continue;

                    double s = aij * invP;
                    for (int k = j + 1; k < N; ++k)
                        Abi[k] -= Abj[k] * s;
                }
            }

            // Back-substitution.
            for (int j = kMax - 1; j >= 0; --j)
            {
                double[] Abj = Ab[j];
                double p = Abj[j];
                if (p == 0.0) continue;

                double sum = Abj[nUnknowns];
                for (int k = j + 1; k < nUnknowns; ++k)
                    sum -= Abj[k] * Ab[k][nUnknowns];
                Abj[nUnknowns] = sum / p;
            }
        }

        // Vectorized pivoted Gaussian elimination + back-substitution (requires padded rows).
        private static void SolveVector(double[][] Ab, int M, int N)
        {
            int nUnknowns = N - 1;
            int kMax = Math.Min(M, nUnknowns);
            int vectorLength = Vector<double>.Count;

            for (int j = 0; j < kMax; ++j)
            {
                int pi = j;
                double max = Math.Abs(Ab[j][j]);

                for (int i = j + 1; i < M; ++i)
                {
                    double maxj = Math.Abs(Ab[i][j]);
                    if (maxj > max)
                    {
                        pi = i;
                        max = maxj;
                    }
                }

                if (pi != j)
                {
                    var tmp = Ab[pi];
                    Ab[pi] = Ab[j];
                    Ab[j] = tmp;
                }

                double[] Abj = Ab[j];
                double p = Abj[j];
                if (p == 0.0) continue;
                double invP = 1.0 / p;

                for (int i = j + 1; i < M; ++i)
                {
                    double[] Abi = Ab[i];
                    double aij = Abi[j];
                    if (aij == 0.0) continue;

                    double s = aij * invP;
                    for (int k = j + 1; k < N; k += vectorLength)
                    {
                        var source = new Vector<double>(Abj, k);
                        var target = new Vector<double>(Abi, k);
                        (target - source * s).CopyTo(Abi, k);
                    }
                }
            }

            // Column-oriented back-substitution (no serial dot-product chain).
            for (int c = kMax - 1; c >= 0; --c)
            {
                double[] Abc = Ab[c];
                double p = Abc[c];
                if (p == 0.0) continue;
                double xc = Abc[nUnknowns] / p;
                Abc[nUnknowns] = xc;
                if (xc != 0.0)
                {
                    for (int r = 0; r < c; ++r)
                        Ab[r][nUnknowns] -= Ab[r][c] * xc;
                }
            }
        }

        // Returns a throw SimulationDiverged expression at At.
        private LinqExpr ThrowSimulationDiverged(LinqExpr At)
        {
            return LinqExpr.Throw(LinqExpr.New(typeof(SimulationDiverged).GetConstructor(new Type[] { At.Type }), At));
        }

        private static ParamExpr Decl<T>(CodeGen Target, ICollection<KeyValuePair<Expression, LinqExpr>> Map, Expression Expr, string Name)
        {
            ParamExpr p = Target.Decl<T>(Name);
            Map.Add(new KeyValuePair<Expression, LinqExpr>(Expr, p));
            return p;
        }

        private static ParamExpr Decl<T>(CodeGen Target, ICollection<KeyValuePair<Expression, LinqExpr>> Map, Expression Expr)
        {
            return Decl<T>(Target, Map, Expr, Expr.ToString());
        }

        private static LinqExpr ConstantExpr(double x, Type T)
        {
            if (T == typeof(double))
                return LinqExpr.Constant(x);
            else if (T == typeof(float))
                return LinqExpr.Constant((float)x);
            else
                throw new NotImplementedException("Constant");
        }

        // Get a method of T with the given name/param types.
        private static MethodInfo GetMethod(Type T, string Name, params Type[] ParamTypes) { return T.GetMethod(Name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, ParamTypes, null); }
        private static MethodInfo GetMethod<T>(string Name, params Type[] ParamTypes) { return GetMethod(typeof(T), Name, ParamTypes); }

        // Returns a * b + c.
        private static LinqExpr MultiplyAdd(LinqExpr a, LinqExpr b, LinqExpr c) { return LinqExpr.Add(LinqExpr.Multiply(a, b), c); }
        // Returns 1 / x.
        private static LinqExpr Reciprocal(LinqExpr x) { return LinqExpr.Divide(ConstantExpr(1.0, x.Type), x); }
        // Returns abs(x).
        private static LinqExpr Abs(LinqExpr x) { return LinqExpr.Call(GetMethod(typeof(Math), "Abs", x.Type), x); }
        // Returns x*x.
        private static LinqExpr Square(LinqExpr x) { return LinqExpr.Multiply(x, x); }

        // Returns true if x is not NaN or Inf
        private static LinqExpr IsNotReal(LinqExpr x)
        {
            return LinqExpr.Or(
                LinqExpr.Call(GetMethod(x.Type, "IsNaN", x.Type), x),
                LinqExpr.Call(GetMethod(x.Type, "IsInfinity", x.Type), x));
        }
        // Round x to zero if it is sub-normal.
        private static LinqExpr RoundDenormToZero(LinqExpr x) { return x; }
    }
}
