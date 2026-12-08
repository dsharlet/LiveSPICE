using Circuit;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Serialization;

namespace LiveSPICEVst
{
    /// <summary>
    /// One instance of the plugin, used by the native VST3 plugin through NativeExports.
    ///
    /// Process is called from the host's audio thread, and doesn't allocate or wait. The other methods are called
    /// from the host's UI/main thread.
    /// </summary>
    public sealed class PluginInstance
    {
        /// <summary>
        /// Number of circuit controls exposed as host parameters. Circuits with more controls only expose the first
        /// ones as parameters.
        /// </summary>
        public const int MaxControls = 16;

        public readonly SimulationProcessor Processor = new SimulationProcessor();

        private double[][] inputs = { new double[0] };
        private double[][] outputs = { new double[0] };

        // The controls of the circuit exposed as parameters. Replaced (not modified) when the circuit changes.
        private volatile IComponentWrapper[] controls = new IComponentWrapper[0];
        private int controlsVersion = 0;

        private volatile string error = null;

        /// <summary>
        /// Incremented when the controls (and their names) change, so the native plugin can tell the host.
        /// </summary>
        public int ControlsVersion { get { return Volatile.Read(ref controlsVersion); } }

        public IComponentWrapper[] Controls { get { return controls; } }

        public string Error { get { return error; } }

        public void Setup(double SampleRate, int MaxBlockSize)
        {
            Processor.SampleRate = SampleRate;
            if (inputs[0].Length < MaxBlockSize)
            {
                inputs = new[] { new double[MaxBlockSize] };
                outputs = new[] { new double[MaxBlockSize] };
            }
        }

        public unsafe void Process(float* In, float* Out, int N)
        {
            double[] input = inputs[0], output = outputs[0];
            if (N > input.Length)
            {
                // The host gave a block larger than it promised. Pass it through rather than allocating here.
                for (int i = 0; i < N; ++i)
                    Out[i] = In[i];
                return;
            }
            for (int i = 0; i < N; ++i)
                input[i] = In[i];
            Run(N);
            for (int i = 0; i < N; ++i)
                Out[i] = (float)output[i];
        }

        public unsafe void Process(double* In, double* Out, int N)
        {
            double[] input = inputs[0], output = outputs[0];
            if (N > input.Length)
            {
                for (int i = 0; i < N; ++i)
                    Out[i] = In[i];
                return;
            }
            for (int i = 0; i < N; ++i)
                input[i] = In[i];
            Run(N);
            for (int i = 0; i < N; ++i)
                Out[i] = output[i];
        }

        private void Run(int N)
        {
            try
            {
                Processor.RunSimulation(inputs, outputs, N);
            }
            catch (Exception Ex)
            {
                // Errors building or running the simulation: report it, and output silence (rather than something
                // that isn't the circuit).
                error = Ex.Message;
                Array.Clear(outputs[0], 0, N);
            }
        }

        /// <summary>
        /// Report an error (shown by the editor).
        /// </summary>
        public void SetError(string Message) { error = Message; }

        public void LoadSchematic(string Path)
        {
            error = null;
            Processor.LoadSchematic(Path);
            UpdateControls();
        }

        private void UpdateControls()
        {
            controls = Processor.InteractiveComponents.Take(MaxControls).ToArray();
            Interlocked.Increment(ref controlsVersion);
        }

        /// <summary>
        /// Number of steps of a control, 0 if it is continuous.
        /// </summary>
        public static int ControlSteps(IComponentWrapper Control)
        {
            switch (Control)
            {
                case DoubleThrowWrapper _: return 1;
                case MultiThrowWrapper m: return Math.Max(1, m.NumPositions - 1);
                default: return 0;
            }
        }

        /// <summary>
        /// Value of a control, normalized to [0, 1].
        /// </summary>
        public static double GetControl(IComponentWrapper Control)
        {
            switch (Control)
            {
                case PotWrapper p: return p.PotValue;
                case DoubleThrowWrapper d: return d.Engaged ? 1 : 0;
                case MultiThrowWrapper m: return m.NumPositions > 1 ? (double)m.Position / (m.NumPositions - 1) : 0;
                default: return 0;
            }
        }

        /// <summary>
        /// Set the value of a control from a normalized value. This can be called from the audio thread.
        /// </summary>
        public static void SetControl(IComponentWrapper Control, double Value)
        {
            Value = Math.Max(0, Math.Min(1, Value));
            switch (Control)
            {
                case PotWrapper p: p.PotValue = Value; break;
                case DoubleThrowWrapper d: d.Engaged = Value >= 0.5; break;
                case MultiThrowWrapper m: m.Position = (int)Math.Round(Value * Math.Max(0, m.NumPositions - 1)); break;
            }
        }

        /// <summary>
        /// Save the state of the plugin, in the same format as the Windows plugin.
        /// </summary>
        public byte[] SaveState()
        {
            VstProgramParameters parameters = new VstProgramParameters
            {
                SchematicPath = Processor.SchematicPath,
                OverSample = Processor.Oversample,
                Iterations = Processor.Iterations
            };
            foreach (var control in Processor.InteractiveComponents)
                parameters.ControlParameters.Add(new VSTProgramControlParameter { Name = control.Name, Value = RawValue(control) });

            using (MemoryStream stream = new MemoryStream())
            {
                new XmlSerializer(typeof(VstProgramParameters)).Serialize(stream, parameters);
                return stream.ToArray();
            }
        }

        public void RestoreState(byte[] State)
        {
            VstProgramParameters parameters;
            using (MemoryStream stream = new MemoryStream(State))
                parameters = (VstProgramParameters)new XmlSerializer(typeof(VstProgramParameters)).Deserialize(stream);

            Processor.Oversample = parameters.OverSample;
            Processor.Iterations = parameters.Iterations;
            if (string.IsNullOrEmpty(parameters.SchematicPath))
            {
                Processor.ClearSchematic();
                UpdateControls();
            }
            else
            {
                LoadSchematic(parameters.SchematicPath);
            }

            foreach (VSTProgramControlParameter parameter in parameters.ControlParameters)
            {
                var control = Processor.InteractiveComponents.FirstOrDefault(i => i.Name == parameter.Name);
                if (control != null)
                    SetRawValue(control, parameter.Value);
            }
        }

        // The values saved in the state are the same as the Windows plugin: pot value, 0/1, or switch position.
        private static double RawValue(IComponentWrapper Control)
        {
            switch (Control)
            {
                case PotWrapper p: return p.PotValue;
                case DoubleThrowWrapper d: return d.Engaged ? 1 : 0;
                case MultiThrowWrapper m: return m.Position;
                default: return 0;
            }
        }

        private static void SetRawValue(IComponentWrapper Control, double Value)
        {
            switch (Control)
            {
                case PotWrapper p: p.PotValue = Value; break;
                case DoubleThrowWrapper d: d.Engaged = Value == 1; break;
                case MultiThrowWrapper m: m.Position = (int)Value; break;
            }
        }
    }
}
