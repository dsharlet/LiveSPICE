using ComputerAlgebra;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Util;

namespace Circuit
{
    /// <summary>
    /// Runs a live simulation of a circuit, and rebuilds it in the background when the circuit or the
    /// simulation settings change.
    ///
    /// Run is meant to be called from a real time audio thread: it never compiles anything and never
    /// waits for a rebuild. While a rebuild is in progress, Run continues with the previous simulation,
    /// and the new one is swapped in once it is completely built.
    ///
    /// Requests made while a build is running are combined into one build with the latest values, which
    /// starts when the running build finishes. So while a knob is being turned, the simulation is updated
    /// as often as it can be built. Requests that make the running build useless (a reset, or a different
    /// sample rate, oversampling or iterations) cancel it instead.
    /// </summary>
    public class CircuitSimulation
    {
        /// <summary>
        /// The circuit being simulated.
        /// </summary>
        public Circuit Circuit { get; }

        /// <summary>
        /// Log for build messages and errors.
        /// </summary>
        public ILog Log { get; set; }

        // Settings for the next build. Changes take effect on the next call to Update.
        public int Oversample { get; set; } = 8;
        public int Iterations { get; set; } = 32;
        public double SampleRate { get; set; } = 48000;
        public IEnumerable<Expression> Input { get; set; } = new Expression[0];
        public IEnumerable<Expression> Output { get; set; } = new Expression[0];

        private volatile Simulation simulation = null;
        /// <summary>
        /// The simulation that is currently running, or null if there is none.
        /// </summary>
        public Simulation Simulation { get { return simulation; } }
        /// <summary>
        /// True if there is a simulation to run.
        /// </summary>
        public bool HaveSimulation { get { return simulation != null; } }

        private int pendingBuilds = 0;
        /// <summary>
        /// True if a build is in progress or queued.
        /// </summary>
        public bool IsBuilding { get { return Volatile.Read(ref pendingBuilds) > 0; } }

        /// <summary>
        /// Raised (on the build thread) as a build progresses.
        /// </summary>
        public event EventHandler<BuildProgress> Progress;

        /// <summary>
        /// Raised (on the build thread) when a build fails. Builds that are cancelled are not failures.
        /// </summary>
        public event EventHandler<Exception> BuildFailed;

        public CircuitSimulation(Circuit Circuit, ILog Log)
        {
            this.Circuit = Circuit;
            this.Log = Log;
            // Start the solver process now, so it's ready for the first build.
            SolverProcess.Prestart();
        }

        /// <summary>
        /// Request a rebuild of the simulation, after the circuit (such as component values) changed. The state of
        /// the running simulation is kept, unless Reset is true or the settings require a new simulation
        /// (different sample rate, oversampling or iterations).
        /// </summary>
        /// <returns>A task that completes when this request has been handled (built, cancelled, or failed).</returns>
        public Task Update(bool Reset = false) { return Request(true, Reset); }

        /// <summary>
        /// Request a recompile of the simulation for new Input or Output expressions, without changing the
        /// circuit. This keeps the state of the running simulation, and doesn't need to solve the circuit again.
        /// </summary>
        public Task UpdateInputOutput() { return Request(false, false); }

        /// <summary>
        /// Stop running the current simulation, for example because it diverged. Run produces nothing until the
        /// next build completes.
        /// </summary>
        public void Clear() { simulation = null; released = null; }

        /// <summary>
        /// Length of the fades (in seconds) when the simulation is replaced by a new one (a new circuit, or new
        /// settings): the old simulation fades out, there is silence while the new one is prepared, and then the new
        /// one fades in, so there is no click, and nothing is heard of a simulation that isn't completely ready.
        /// Updates of the running simulation (such as changing a component value) don't fade, they keep the state
        /// of the simulation.
        /// </summary>
        public double FadeTime { get; set; } = 0.01;

        // State of the audio thread, only used by Run.
        private enum Phase { Steady, FadeOut, Silent, FadeIn }
        private Phase phase = Phase.Silent;
        private Simulation active = null;
        private double gain = 0;
        // Set by the audio thread while it is silent, waiting for a new simulation.
        private volatile bool silent = false;
        // The simulation the audio thread may fade in, set by the build thread when it is ready.
        private volatile Simulation released = null;

        /// <summary>
        /// Run the current simulation. The buffers are found by calling Input and Output with the input and output
        /// expressions of the running simulation.
        /// </summary>
        /// <returns>false if there is no simulation to hear (there is none, or a new one is being prepared), in which
        /// case nothing was written to the output buffers, and the output should be silent.</returns>
        public bool Run(int N, Func<Expression, double[]> Input, Func<Expression, double[]> Output)
        {
            Simulation target = simulation;
            if (target != active && (phase == Phase.Steady || phase == Phase.FadeIn))
                phase = active != null ? Phase.FadeOut : Phase.Silent;

            if (phase == Phase.Silent)
            {
                active = null;
                silent = true;
                if (target == null || released != target)
                    return false;
                // Fade in the new simulation.
                silent = false;
                active = target;
                gain = 0;
                phase = Phase.FadeIn;
            }

            Simulation s = active;
            s.Run(N, Input, Output);
            if (phase != Phase.Steady)
                Fade(s, N, Output);

            // If the simulation found states its solver isn't optimized for, recompile it in the background. This
            // only queues the work, it doesn't wait for it.
            if (s.PivotPlansNeedUpdate && Interlocked.CompareExchange(ref pivotPlanUpdateQueued, 1, 0) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(UpdatePivotPlans, s);
            return true;
        }

        // Apply the fade in or out to the output of the simulation.
        private void Fade(Simulation s, int N, Func<Expression, double[]> Output)
        {
            double step = 1.0 / Math.Max(1.0, FadeTime * SampleRate);
            if (phase == Phase.FadeOut)
                step = -step;
            double g = gain;
            foreach (Expression i in s.RunningOutput)
            {
                double[] buffer = Output(i);
                g = gain;
                for (int n = 0; n < N; ++n)
                {
                    g = Math.Max(0.0, Math.Min(1.0, g + step));
                    buffer[n] *= g;
                }
            }
            gain = g;
            if (phase == Phase.FadeIn && gain >= 1.0)
                phase = Phase.Steady;
            else if (phase == Phase.FadeOut && gain <= 0.0)
                phase = Phase.Silent;
        }

        // Called by the build thread: stop hearing the current simulation, and wait until the audio thread has faded it
        // out (or the timeout, if the audio thread isn't running).
        private void FadeOut()
        {
            simulation = null;
            Stopwatch wait = Stopwatch.StartNew();
            while (!silent && wait.ElapsedMilliseconds < 500)
                Thread.Sleep(2);
        }

        private int pivotPlanUpdateQueued = 0;
        private void UpdatePivotPlans(object State)
        {
            try
            {
                ((Simulation)State).UpdatePivotPlans();
            }
            catch (Exception Ex)
            {
                Log.WriteLine(MessageType.Warning, "Error optimizing simulation: {0}", Ex.Message);
            }
            finally
            {
                Volatile.Write(ref pivotPlanUpdateQueued, 0);
            }
        }

        /// <summary>
        /// Duration of the test signal used to optimize the solver of a new simulation (see Simulation.TrainSolver).
        /// </summary>
        public double TrainingSeconds { get; set; } = 0.25;

        // Settings captured when a build is requested.
        private sealed class Settings
        {
            public readonly int Oversample, Iterations;
            public readonly double SampleRate;
            public readonly Expression[] Input, Output;

            public Settings(CircuitSimulation S)
            {
                Oversample = Math.Max(1, S.Oversample);
                Iterations = Math.Max(1, S.Iterations);
                SampleRate = S.SampleRate;
                Input = S.Input.ToArray();
                Output = S.Output.ToArray();
            }

            public bool SameTimeStep(Settings Other)
            {
                return Other != null && Oversample == Other.Oversample && SampleRate == Other.SampleRate;
            }
        }

        private readonly object sync = new object();
        private Task worker = Task.CompletedTask;
        private CancellationTokenSource cancel = new CancellationTokenSource();
        // The most recent request. Only the build for this request runs, earlier queued builds are skipped.
        private long requested = 0;
        private Settings requestedSettings = null;
        // Work requested that hasn't been done yet. Protected by sync.
        private bool needSolve = false, needReset = false;
        // Time of the most recent request (Stopwatch timestamp).
        private long lastRequest = 0;

        /// <summary>
        /// Builds wait until there have been no requests for this long (in milliseconds), so a circuit that is changing
        /// continuously (a knob being turned) isn't rebuilt for every small change.
        /// </summary>
        public int UpdateDelay { get; set; } = 100;
        /// <summary>
        /// Maximum time (in milliseconds) a build waits for requests to stop.
        /// </summary>
        public int MaxUpdateDelay { get; set; } = 1000;

        // Only touched by the build thread (builds are serialized).
        private TransientSolution solution = null;
        private Settings solutionSettings = null;
        // Whether solution includes initial conditions, needed to start a new simulation.
        private bool solutionHasInitialConditions = false;
        private Settings simulationSettings = null;

        private Task Request(bool Solve, bool Reset)
        {
            lock (sync)
            {
                needSolve |= Solve;
                needReset |= Reset;

                Settings settings = new Settings(this);
                // If the running build would be thrown away, cancel it.
                bool sameSimulation = requestedSettings != null && settings.SameTimeStep(requestedSettings) && settings.Iterations == requestedSettings.Iterations;
                if (Reset || !sameSimulation)
                {
                    cancel.Cancel();
                    cancel = new CancellationTokenSource();
                }
                requestedSettings = settings;
                Interlocked.Exchange(ref lastRequest, Stopwatch.GetTimestamp());
                long id = ++requested;
                CancellationToken token = cancel.Token;

                Interlocked.Increment(ref pendingBuilds);
                // Builds run one at a time, in the order requested.
                worker = worker.ContinueWith(
                    _ => Build(settings, id, token),
                    CancellationToken.None,
                    TaskContinuationOptions.DenyChildAttach,
                    TaskScheduler.Default);
                return worker;
            }
        }

        private void Build(Settings S, long Id, CancellationToken Cancel)
        {
            try
            {
                // While the circuit is changing (a knob is being turned), wait for it to settle, so it's rebuilt once
                // instead of for every small change, unless that would take too long.
                Stopwatch waiting = Stopwatch.StartNew();
                while (!Cancel.IsCancellationRequested && waiting.ElapsedMilliseconds < MaxUpdateDelay)
                {
                    long quiet = (Stopwatch.GetTimestamp() - Interlocked.Read(ref lastRequest)) * 1000 / Stopwatch.Frequency;
                    if (quiet >= UpdateDelay)
                        break;
                    Thread.Sleep((int)Math.Max(1, UpdateDelay - quiet));
                }

                // If a newer request was made, let it do the work.
                if (Id != Interlocked.Read(ref requested) || Cancel.IsCancellationRequested)
                    return;

                bool solve, reset;
                lock (sync)
                {
                    solve = needSolve;
                    reset = needReset;
                    needSolve = needReset = false;
                }

                try
                {
                    Build(S, solve, reset, Cancel);
                }
                catch (OperationCanceledException)
                {
                    // Put the work back for the next build.
                    lock (sync)
                    {
                        needSolve |= solve;
                        needReset |= reset;
                    }
                }
                catch (Exception Ex)
                {
                    Log.WriteLine(MessageType.Error, "Error building simulation: {0}", Ex.Message);
                    BuildFailed?.Invoke(this, Ex);
                }
            }
            finally
            {
                Interlocked.Decrement(ref pendingBuilds);
            }
        }

        // Analyze and solve the circuit. This is done in the solver process if possible, so the garbage the solver
        // produces doesn't cause garbage collection pauses in this process (see SolverProcess).
        private TransientSolution SolveCircuit(Expression TimeStep, bool SteadyState, bool Background, CancellationToken Cancel)
        {
            IProgress<BuildProgress> progress = Progress != null ? new Reporter(this) : null;
            SolverProcess solver = UseSolverProcess ? SolverProcess.Shared : null;
            if (solver != null)
            {
                try
                {
                    return solver.Solve(Circuit, TimeStep, SteadyState, Background, Cancel, progress);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception Ex)
                {
                    Log.WriteLine(MessageType.Warning, "Solving in the solver process failed ({0}), solving in this process.", Ex.Message);
                }
            }

            Analysis analysis = Circuit.Analyze();
            Cancel.ThrowIfCancellationRequested();
            return TransientSolution.Solve(analysis, TimeStep, new Arrow[] { }, Log, Cancel, progress, SteadyState: SteadyState);
        }

        /// <summary>
        /// Solve circuits in a separate process (see SolverProcess), if it is available.
        /// </summary>
        public bool UseSolverProcess { get; set; } = true;

        private void Report(BuildStage Stage, double StageProgress, string Message)
        {
            Progress?.Invoke(this, new BuildProgress(Stage, StageProgress, Message));
        }

        private void Build(Settings S, bool Solve, bool Reset, CancellationToken Cancel)
        {
            Simulation current = simulation;
            bool newSimulation = Reset || current == null ||
                !S.SameTimeStep(simulationSettings) || S.Iterations != simulationSettings.Iterations;

            // Solve the circuit, unless we only need to recompile for new inputs/outputs.
            if (Solve || solution == null || !S.SameTimeStep(solutionSettings) || (newSimulation && !solutionHasInitialConditions))
            {
                // A new simulation is prepared while the output is silent: fade out the running simulation now, so the
                // circuit can be solved as quickly as possible. Otherwise, the running simulation continues, and the
                // circuit is solved in the background, so it doesn't take time from the running simulation.
                if (newSimulation)
                    FadeOut();
                Report(BuildStage.Analyzing, 0, "Analyzing circuit");
                Expression h = (Expression)1 / (S.SampleRate * S.Oversample);
                // Initial conditions (from the steady state analysis) are only needed to start a new simulation, a
                // running simulation keeps its state.
                solution = SolveCircuit(h, newSimulation, !newSimulation, Cancel);
                solutionSettings = S;
                solutionHasInitialConditions = newSimulation;
            }
            Cancel.ThrowIfCancellationRequested();

            Report(BuildStage.Compiling, 0, "Compiling simulation");
            // Compiling allocates memory that is only used while compiling. A garbage collection while compiling would
            // pause all threads (including the audio thread) for a long time, because all that memory is still in use.
            // Avoid collections while compiling, the garbage is collected later, when collecting it is cheap.
            using (new NoGCRegion(newSimulation ? 256L * 1024 * 1024 : NoGCRegion.UpdateBytes))
            if (newSimulation)
            {
                // Prepare the new simulation while the output is silent, so the work (and the garbage collections it
                // causes) can't be heard as dropouts.
                FadeOut();
                Simulation s = new Simulation(solution)
                {
                    Log = Log,
                    Input = S.Input,
                    Output = S.Output,
                    Oversample = S.Oversample,
                    Iterations = S.Iterations,
                };
                s.Compile();
                if (TrainingSeconds > 0)
                {
                    Report(BuildStage.Compiling, 0.5, "Optimizing simulation");
                    s.TrainSolver(TrainingSeconds, Cancel);
                }
                simulationSettings = S;
                // Clean up the garbage of building the simulation now, while it's silent, instead of later while the
                // simulation is heard.
                GC.Collect();
                released = s;
                simulation = s;
            }
            else
            {
                current.Update(solution, S.Input, S.Output);
                simulationSettings = S;
            }
            Report(BuildStage.Done, 1, "Simulation ready");
        }

        // Forwards progress from the solver to the Progress event, synchronously (Progress<T> would post it
        // to a synchronization context).
        private sealed class Reporter : IProgress<BuildProgress>
        {
            private readonly CircuitSimulation owner;
            public Reporter(CircuitSimulation Owner) { owner = Owner; }
            public void Report(BuildProgress Value) { owner.Progress?.Invoke(owner, Value); }
        }
    }
}
