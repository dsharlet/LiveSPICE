using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Circuit;
using ComputerAlgebra;
using Util;
using ButtonWrapper = LiveSPICEVst.ComponentWrapper<Circuit.IButtonControl>;

namespace LiveSPICEVst
{

    /// <summary>
    /// Manages single-channel audio circuit simulation
    /// </summary>
    public class SimulationProcessor
    {
        public ObservableCollection<IComponentWrapper> InteractiveComponents { get; private set; }

        public Schematic Schematic { get; private set; }
        public string SchematicPath { get; private set; }
        public string SchematicName { get { return System.IO.Path.GetFileNameWithoutExtension(SchematicPath); } }

        public double SampleRate
        {
            get { return sampleRate; }
            set
            {
                if (sampleRate != value)
                {
                    sampleRate = value;

                    needRebuild = true;
                }
            }
        }

        public int Oversample
        {
            get { return oversample; }
            set
            {
                if (oversample != value)
                {
                    oversample = value;

                    needRebuild = true;
                }
            }
        }

        public int Iterations
        {
            get { return iterations; }
            set
            {
                if (iterations != value)
                {
                    iterations = value;

                    needRebuild = true;
                }
            }
        }

        double sampleRate;
        int oversample = 2;
        int iterations = 32;

        Circuit.Circuit circuit = null;
        CircuitSimulation simulation = null;
        bool needUpdate = false;
        bool needRebuild = false;
        Exception simulationUpdateException = null;

        /// <summary>
        /// The most recent progress of building the simulation.
        /// </summary>
        public BuildProgress BuildProgress { get; private set; } = new BuildProgress(BuildStage.Done, 1, "No circuit");

        /// <summary>
        /// True while the simulation is being built in the background.
        /// </summary>
        public bool IsBuilding { get { return simulation != null && simulation.IsBuilding; } }

        /// <summary>
        /// Raised (on a background thread) when BuildProgress changes.
        /// </summary>
        public event EventHandler<BuildProgress> BuildProgressChanged;

        public SimulationProcessor()
        {
            InteractiveComponents = new ObservableCollection<IComponentWrapper>();

            SampleRate = 44100;
        }

        public void LoadSchematic(string path)
        {
            Schematic newSchematic = Circuit.Schematic.Load(path);

            Circuit.Circuit circuit = newSchematic.Build();

            SetCircuit(circuit);

            Schematic = newSchematic;

            SchematicPath = path;
        }

        public void ClearSchematic()
        {
            Schematic = null;
            SchematicPath = "";
            circuit = null;
            simulation = null;
            InteractiveComponents.Clear();
            components = new IComponentWrapper[0];
        }

        void SetCircuit(Circuit.Circuit circuit)
        {
            this.circuit = circuit;
            simulation = null;

            InteractiveComponents.Clear();

            Dictionary<string, ButtonWrapper> buttonGroups = new Dictionary<string, ButtonWrapper>();
            Dictionary<string, PotWrapper> potGroups = new Dictionary<string, PotWrapper>();

            foreach (Circuit.Component i in circuit.Components)
            {
                if (i is IPotControl pot)
                {
                    if (string.IsNullOrEmpty(pot.Group))
                    {
                        InteractiveComponents.Add(new PotWrapper(pot, i.Name));
                    }
                    else if (potGroups.TryGetValue(pot.Group, out var wrapper))
                    {
                        wrapper.AddSection(pot);
                    }
                    else
                    {
                        wrapper = new PotWrapper(pot, pot.Group);
                        potGroups.Add(pot.Group, wrapper);
                        InteractiveComponents.Add(wrapper);
                    }
                }
                else if (i is IButtonControl button)
                {
                    ButtonWrapper wrapper;
                    if (string.IsNullOrEmpty(button.Group))
                    {
                        if (button.NumPositions == 2)
                        {
                            wrapper = new DoubleThrowWrapper(button, i.Name);
                            InteractiveComponents.Add(wrapper);
                        }
                        else
                        {
                            wrapper = new MultiThrowWrapper(button, i.Name);
                            InteractiveComponents.Add(wrapper);
                        }
                    }
                    else if (buttonGroups.ContainsKey(button.Group))
                    {
                        wrapper = buttonGroups[button.Group];
                        wrapper.AddSection(button);
                    }
                    else
                    {
                        if (button.NumPositions == 2)
                        {
                            wrapper = new DoubleThrowWrapper(button, button.Group);
                        }
                        else
                        {
                            wrapper = new MultiThrowWrapper(button, i.Name);
                        }

                        buttonGroups[button.Group] = wrapper;

                        InteractiveComponents.Add(wrapper);
                    }
                }
            }

            Expression inputExpression = circuit.Components.OfType<Input>().Select(i => i.In).SingleOrDefault();
            if (inputExpression == null)
            {
                simulationUpdateException = new NotSupportedException("Circuit has no inputs.");
                return;
            }

            // Output is voltage drop across the speakers
            Expression outputExpression = 0;
            foreach (Speaker speaker in circuit.Components.OfType<Speaker>())
                outputExpression += speaker.Out;
            if (outputExpression.EqualsZero())
            {
                simulationUpdateException = new NotSupportedException("Circuit has no speaker outputs.");
                return;
            }

            var sim = new CircuitSimulation(circuit, new NullLog())
            {
                Input = new[] { inputExpression },
                Output = new[] { outputExpression },
            };
            sim.Progress += (o, p) =>
            {
                BuildProgress = p;
                BuildProgressChanged?.Invoke(this, p);
            };
            sim.BuildFailed += (o, ex) => simulationUpdateException = ex;
            components = InteractiveComponents.ToArray();
            simulation = sim;

            needRebuild = true;
        }

        /// <summary>
        /// Run the circuit simulation on a buffer of audio samples
        /// </summary>
        /// <param name="audioInputs">Arrays of input samples</param>
        /// <param name="audioOutputs">Arrays of output samples</param>
        /// <param name="numSamples">Number of samples to process</param>
        public void RunSimulation(double[][] audioInputs, double[][] audioOutputs, int numSamples)
        {
            // Throw any exception generated by asynchronous simulation updates
            if (simulationUpdateException != null)
            {
                Exception toThrow = simulationUpdateException;

                simulationUpdateException = null;

                throw toThrow;
            }

            CircuitSimulation sim = simulation;
            if (sim == null)
            {
                audioInputs[0].CopyTo(audioOutputs[0], 0);
                return;
            }

            // The audio thread uses an array of the components, which is replaced (not modified) when the circuit
            // changes, so it doesn't see the collection being modified by another thread.
            foreach (var component in components)
            {
                if (component.NeedUpdate)
                {
                    needUpdate = true;
                    component.NeedUpdate = false;
                }

                if (component.NeedRebuild)
                {
                    needRebuild = true;
                    component.NeedRebuild = false;
                }
            }

            // Request a rebuild in the background. The current simulation keeps running until the new one
            // is ready, and requests made while a build is running are combined into one build.
            if (needUpdate || needRebuild)
            {
                RequestBuild(sim, needRebuild);

                needRebuild = false;
                needUpdate = false;
            }

            currentInputs = audioInputs;
            currentOutputs = audioOutputs;
            if (inputs == null)
            {
                inputs = e => currentInputs[0];
                outputs = e => currentOutputs[0];
            }
            // While the circuit is being prepared, the output is silent (the circuit is only heard once it is ready).
            if (!sim.Run(numSamples, inputs, outputs))
                Array.Clear(audioOutputs[0], 0, numSamples);
        }

        // Build requests from the audio thread. The audio thread only sets these fields and queues a worker if
        // there isn't one already, it never waits. Only one worker runs at a time, and it always uses the latest
        // settings, so requests can't be applied out of order (like a build for an old sample rate finishing last).
        const int RequestUpdate = 1, RequestReset = 2;
        int pendingRequests = 0;
        int requestWorkerQueued = 0;
        double requestedSampleRate;
        int requestedOversample, requestedIterations;
        CircuitSimulation requestedSimulation;

        void RequestBuild(CircuitSimulation sim, bool reset)
        {
            requestedSampleRate = sampleRate;
            requestedOversample = oversample;
            requestedIterations = iterations;
            Volatile.Write(ref requestedSimulation, sim);
            Interlocked.Or(ref pendingRequests, reset ? RequestUpdate | RequestReset : RequestUpdate);
            if (Interlocked.Exchange(ref requestWorkerQueued, 1) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(_ => RequestWorker(), null);
        }

        void RequestWorker()
        {
            while (true)
            {
                int requests = Interlocked.Exchange(ref pendingRequests, 0);
                if (requests == 0)
                {
                    // Nothing left to do. Check again after clearing the queued flag, in case a request was made
                    // just before it was cleared (that request didn't queue a worker).
                    Volatile.Write(ref requestWorkerQueued, 0);
                    if (Volatile.Read(ref pendingRequests) == 0 || Interlocked.Exchange(ref requestWorkerQueued, 1) != 0)
                        return;
                    continue;
                }

                CircuitSimulation sim = Volatile.Read(ref requestedSimulation);
                sim.SampleRate = requestedSampleRate;
                sim.Oversample = requestedOversample;
                sim.Iterations = requestedIterations;
                // This only queues the build, it doesn't wait for it.
                sim.Update((requests & RequestReset) != 0);
            }
        }

        volatile IComponentWrapper[] components = new IComponentWrapper[0];

        // Buffers for the current call to RunSimulation, used by the cached delegates below to avoid allocating.
        double[][] currentInputs, currentOutputs;
        Func<Expression, double[]> inputs, outputs;
    }
}
