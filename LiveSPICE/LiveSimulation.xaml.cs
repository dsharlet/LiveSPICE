using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AvalonDock.Layout;
using Circuit;
using SchematicControls;
using Util;

namespace LiveSPICE
{
    /// <summary>
    /// Interaction logic for LiveSimulation.xaml
    /// </summary>
    partial class LiveSimulation : Window, INotifyPropertyChanged
    {
        public Log Log { get { return (Log)log.Content; } }
        public Scope Scope { get { return (Scope)scope.Content; } }

        protected int oversample = 8;
        /// <summary>
        /// Simulation oversampling rate.
        /// </summary>
        public int Oversample
        {
            get { return oversample; }
            set { oversample = Math.Max(1, value); RebuildSolution(); NotifyChanged(nameof(Oversample)); }
        }

        protected int iterations = 32;
        /// <summary>
        /// Max iterations for numerical algorithms.
        /// </summary>
        public int Iterations
        {
            get { return iterations; }
            set { iterations = Math.Max(1, value); RebuildSolution(); NotifyChanged(nameof(Iterations)); }
        }

        private double inputGain = 1.0;
        /// <summary>
        /// Overall input gain.
        /// </summary>
        public double InputGain { get { return inputGain; } set { inputGain = value; NotifyChanged(nameof(InputGain)); } }

        private double outputGain = 1.0;
        /// <summary>
        /// Overall output gain.
        /// </summary>
        public double OutputGain { get { return outputGain; } set { outputGain = value; NotifyChanged(nameof(OutputGain)); } }

        private SimulationSchematic Schematic { get { return (SimulationSchematic)schematic.Schematic; } set { schematic.Schematic = value; } }

        protected Circuit.Circuit circuit = null;
        protected CircuitSimulation simulation = null;

        // The probes, replaced (not modified) when probes are added or removed, so the audio thread can use it without locking.
        private volatile Probe[] probes = new Probe[0];

        private object sync = new object();

        protected Audio.Stream stream = null;

        protected ObservableCollection<InputChannel> _inputChannels = new ObservableCollection<InputChannel>();
        protected ObservableCollection<OutputChannel> _outputChannels = new ObservableCollection<OutputChannel>();
        public ObservableCollection<InputChannel> InputChannels { get { return _inputChannels; } }
        public ObservableCollection<OutputChannel> OutputChannels { get { return _outputChannels; } }

        // The input channels. This is replaced (not modified) when an input changes, so the audio thread can use it without locking.
        private volatile Dictionary<ComputerAlgebra.Expression, Channel> inputs = new Dictionary<ComputerAlgebra.Expression, Channel>();
        private void SetInput(ComputerAlgebra.Expression Input, Channel Channel)
        {
            inputs = new Dictionary<ComputerAlgebra.Expression, Channel>(inputs) { [Input] = Channel };
        }

        // Events from the audio thread, handled by the UI timer so the audio thread doesn't need to wait for anything.
        private int rebuildRequested = 0;
        private Exception audioError = null;

        // A timer for continuously refreshing controls.
        protected System.Timers.Timer timer;

        public LiveSimulation(Schematic Simulate, Audio.Device Device, Audio.Channel[] Inputs, Audio.Channel[] Outputs)
        {
            try
            {
                InitializeComponent();
                DataContext = this;

                // Make a clone of the schematic so we can mess with it.
                var clone = Circuit.Schematic.Deserialize(Simulate.Serialize(), Log);
                clone.Elements.ItemAdded += OnElementAdded;
                clone.Elements.ItemRemoved += OnElementRemoved;
                Schematic = new SimulationSchematic(clone);
                Schematic.SelectionChanged += OnProbeSelected;

                // Build the circuit from the schematic.
                circuit = Schematic.Schematic.Build(Log);

                // Create the input and output controls.                
                IEnumerable<Circuit.Component> components = circuit.Components;

                // Create audio input channels.
                for (int i = 0; i < Inputs.Length; ++i)
                    InputChannels.Add(new InputChannel(i) { Name = Inputs[i].Name });

                ComputerAlgebra.Expression speakers = 0;

                foreach (Circuit.Component i in components)
                {
                    Symbol S = i.Tag as Symbol;
                    if (S == null)
                        continue;

                    SymbolControl tag = (SymbolControl)S.Tag;
                    if (tag == null)
                        continue;

                    // Create potentiometers.
                    if (i is IPotControl potentiometer)
                    {
                        var potControl = new PotControl()
                        {
                            Width = 80,
                            Height = 80,
                            Opacity = 0.5,
                            FontSize = 15,
                            FontWeight = FontWeights.Bold,
                        };
                        Schematic.Overlays.Children.Add(potControl);
                        Canvas.SetLeft(potControl, Canvas.GetLeft(tag) - potControl.Width / 2 + tag.Width / 2);
                        Canvas.SetTop(potControl, Canvas.GetTop(tag) - potControl.Height / 2 + tag.Height / 2);

                        var binding = new Binding
                        {
                            Source = potentiometer,
                            Path = new PropertyPath("(0)", typeof(IPotControl).GetProperty(nameof(IPotControl.PotValue))),
                            Mode = BindingMode.TwoWay,
                            NotifyOnSourceUpdated = true
                        };

                        potControl.SetBinding(PotControl.ValueProperty, binding);

                        potControl.AddHandler(Binding.SourceUpdatedEvent, new RoutedEventHandler((o, args) =>
                        {
                            if (!string.IsNullOrEmpty(potentiometer.Group))
                            {
                                foreach (var p in components.OfType<IPotControl>().Where(p => p != potentiometer && p.Group == potentiometer.Group))
                                {
                                    p.PotValue = (o as PotControl).Value;
                                }
                            }
                            UpdateSimulation(false);
                        }));

                        potControl.MouseEnter += (o, e) => potControl.Opacity = 0.95;
                        potControl.MouseLeave += (o, e) => potControl.Opacity = 0.5;
                    }

                    // Create Buttons.
                    if (i is IButtonControl b)
                    {
                        Button button = new Button()
                        {
                            Width = tag.Width,
                            Height = tag.Height,
                            Opacity = 0.5,
                            Background = Brushes.White,
                        };
                        Schematic.Overlays.Children.Add(button);
                        Canvas.SetLeft(button, Canvas.GetLeft(tag));
                        Canvas.SetTop(button, Canvas.GetTop(tag));

                        button.Click += (o, e) =>
                        {
                            b.Click();
                            // Click all the buttons in the group.
                            if (!string.IsNullOrEmpty(b.Group))
                            {
                                foreach (var j in components.OfType<IButtonControl>().Where(x => x != b && x.Group == b.Group))
                                    j.Click();
                            }
                            UpdateSimulation(true);
                        };

                        button.MouseEnter += (o, e) => button.Opacity = 0.95;
                        button.MouseLeave += (o, e) => button.Opacity = 0.5;
                    }

                    if (i is Speaker output)
                        speakers += output.Out;

                    // Create input controls.
                    if (i is Input input)
                    {
                        tag.ShowText = false;

                        ComboBox combo = new ComboBox()
                        {
                            Width = 80,
                            Height = 24,
                            Opacity = 0.5,
                            IsEditable = true,
                            SelectedValuePath = "Tag",
                        };

                        foreach (InputChannel j in InputChannels)
                        {
                            combo.Items.Add(new ComboBoxItem()
                            {
                                Tag = j,
                                Content = j.Name
                            });
                        }

                        Schematic.Overlays.Children.Add(combo);
                        Canvas.SetLeft(combo, Canvas.GetLeft(tag) - combo.Width / 2 + tag.Width / 2);
                        Canvas.SetTop(combo, Canvas.GetTop(tag) - combo.Height / 2 + tag.Height / 2);

                        ComputerAlgebra.Expression In = input.In;
                        SetInput(In, new SignalChannel(0));

                        combo.SelectionChanged += (o, e) =>
                        {
                            if (combo.SelectedItem != null)
                            {
                                ComboBoxItem it = (ComboBoxItem)combo.SelectedItem;
                                SetInput(In, new InputChannel(((InputChannel)it.Tag).Index));
                            }
                        };

                        combo.AddHandler(TextBox.KeyDownEvent, new KeyEventHandler((o, e) =>
                        {
                            try
                            {
                                SetInput(In, new SignalChannel(ComputerAlgebra.Expression.Parse(combo.Text)));
                            }
                            catch (Exception)
                            {
                                // If there is an error in the expression, zero out the signal.
                                SetInput(In, new SignalChannel(0));
                            }
                        }));

                        if (combo.Items.Count > 0)
                            combo.SelectedItem = combo.Items[0];
                        else
                            combo.Text = "0 V";

                        combo.MouseEnter += (o, e) => combo.Opacity = 0.95;
                        combo.MouseLeave += (o, e) => combo.Opacity = 0.5;
                    }
                }

                // Create audio output channels.
                for (int i = 0; i < Outputs.Length; ++i)
                {
                    OutputChannel c = new OutputChannel(i) { Name = Outputs[i].Name, Signal = speakers };
                    c.PropertyChanged += (o, e) => { if (e.PropertyName == "Signal") UpdateInputOutput(); };
                    OutputChannels.Add(c);
                }


                // Create the simulation, it is built in the background when the window is shown.
                var sim = new CircuitSimulation(circuit, Log);
                sim.Progress += (o, p) => Dispatcher.InvokeAsync(() => OnBuildProgress(p));
                sim.BuildFailed += (o, ex) => Dispatcher.InvokeAsync(() => OnBuildFailed(ex));

                // Begin audio processing.
                if (Inputs.Any() || Outputs.Any())
                    stream = Device.Open(ProcessSamples, Inputs, Outputs);
                else
                    stream = new NullStream(ProcessSamples);
                simulation = sim;

                ContentRendered += (o, e) => RebuildSolution();

                Closed += (s, e) => stream.Stop();

                timer = new System.Timers.Timer()
                {
                    Interval = 100,
                    AutoReset = true,
                    Enabled = true,
                };
                timer.Elapsed += timer_Elapsed;
                timer.Start();
            }
            catch (Exception Ex)
            {
                MessageBox.Show(Ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // Copy the current settings of the window to the simulation.
        private void UpdateSimulationSettings()
        {
            simulation.Oversample = Oversample;
            simulation.Iterations = Iterations;
            simulation.SampleRate = stream.SampleRate;
            simulation.Input = inputs.Keys.ToArray();
            simulation.Output = probes.Select(i => i.V).Concat(OutputChannels.Select(i => i.Signal)).Distinct().ToArray();
        }

        // Rebuild the simulation from scratch.
        private void RebuildSolution() { UpdateSimulation(true); }

        // Rebuild the simulation in the background. The current simulation keeps running until the new one is ready.
        private void UpdateSimulation(bool Reset)
        {
            if (simulation == null)
                return;
            UpdateSimulationSettings();
            simulation.Update(Reset);
        }

        // Recompile the simulation for changed inputs or outputs, keeping its state.
        private void UpdateInputOutput()
        {
            if (simulation == null)
                return;
            UpdateSimulationSettings();
            simulation.UpdateInputOutput();
        }

        private void OnBuildProgress(BuildProgress Progress)
        {
            if (Progress.Stage == BuildStage.Done && !simulation.IsBuilding)
            {
                statusBuildProgress.Visibility = Visibility.Collapsed;
                statusBuild.Text = "Ready";
            }
            else
            {
                statusBuildProgress.Visibility = Visibility.Visible;
                statusBuildProgress.Value = Progress.Progress;
                statusBuild.Text = Progress.Message + "...";
            }
        }

        private void OnBuildFailed(Exception Ex)
        {
            statusBuildProgress.Visibility = Visibility.Collapsed;
            statusBuild.Text = "Failed to build simulation: " + Ex.Message;
        }

        private void ProcessSamples(int Count, Audio.SampleBuffer[] In, Audio.SampleBuffer[] Out, double Rate)
        {
            // The time covered by these samples.
            double timespan = Count / Rate;

            // Apply input gain.
            for (int i = 0; i < In.Length; ++i)
            {
                Channel ch = InputChannels[i];
                double peak = In[i].Amplify(inputGain);
                ch.SampleSignalLevel(peak, timespan);
            }

            // Run the simulation.
            if (simulation == null || !RunSimulation(Count, In, Out, Rate))
                foreach (Audio.SampleBuffer i in Out)
                    i.Clear();

            // Apply output gain.
            for (int i = 0; i < Out.Length; ++i)
            {
                Channel ch = OutputChannels[i];
                double peak = Out[i].Amplify(outputGain);
                ch.SampleSignalLevel(peak, timespan);
            }

            // Tick oscilloscope.
            Scope.Signals.TickClock(Count, Rate);
        }

        // State used only by the audio thread. The functions giving the simulation its buffers are created once,
        // to avoid allocating in the audio thread.
        readonly Dictionary<ComputerAlgebra.Expression, double[]> outputBuffers = new Dictionary<ComputerAlgebra.Expression, double[]>();
        private double[] zeros = new double[0];
        private int runCount;
        private Audio.SampleBuffer[] runIn;
        private double runT0, runDt;
        private Func<ComputerAlgebra.Expression, double[]> inputBuffer, outputBuffer;
        private double[] InputBuffer(ComputerAlgebra.Expression e)
        {
            if (inputs.TryGetValue(e, out Channel i))
            {
                if (i is InputChannel input)
                    return runIn[input.Index].Samples;
                else if (i is SignalChannel channel)
                    return channel.Buffer(runCount, runT0, runDt);
            }
            Array.Clear(zeros, 0, runCount);
            return zeros;
        }
        private double[] OutputBuffer(ComputerAlgebra.Expression e)
        {
            if (!outputBuffers.TryGetValue(e, out double[] buffer) || buffer.Length < runCount)
                outputBuffers[e] = buffer = new double[runCount];
            return buffer;
        }
        // Returns false if the simulation did not produce any samples.
        private bool RunSimulation(int Count, Audio.SampleBuffer[] In, Audio.SampleBuffer[] Out, double Rate)
        {
            try
            {
                // If the sample rate changed, we need to rebuild the simulation.
                if (Rate != simulation.SampleRate)
                {
                    Volatile.Write(ref rebuildRequested, 1);
                    return false;
                }

                Simulation s = simulation.Simulation;
                if (s == null)
                    return false;
                double t0 = s.Time, dt = s.TimeStep;

                if (zeros.Length < Count)
                    zeros = new double[Count];

                // The simulation asks for the buffers of the inputs and outputs it has. These might not be the
                // inputs and outputs we have right now, if the simulation is being rebuilt.
                runCount = Count;
                runIn = In;
                runT0 = t0;
                runDt = dt;
                if (inputBuffer == null)
                {
                    inputBuffer = InputBuffer;
                    outputBuffer = OutputBuffer;
                }
                bool ran = simulation.Run(Count, inputBuffer, outputBuffer);
                if (!ran)
                    return false;

                // Copy the results to the outputs and probes.
                for (int i = 0; i < Out.Length; ++i)
                {
                    if (outputBuffers.TryGetValue(OutputChannels[i].Signal, out double[] buffer))
                        Array.Copy(buffer, Out[i].Samples, Count);
                    else
                        Out[i].Clear();
                }

                // Show the samples on the oscilloscope.
                long clock = Scope.Signals.Clock;
                foreach (Probe i in probes)
                {
                    double[] probe = i.AllocBuffer(Count);
                    if (outputBuffers.TryGetValue(i.V, out double[] buffer))
                        Array.Copy(buffer, probe, Count);
                    else
                        Array.Clear(probe, 0, Count);
                    i.Signal.AddSamples(clock, i.Buffer);
                }
                return true;
            }
            catch (SimulationDiverged Ex)
            {
                // If the simulation diverged more than one second ago, reset it and hope it doesn't happen again.
                simulation.Clear();
                Volatile.Write(ref audioError, Ex);
                if ((double)Ex.At > Rate)
                    Volatile.Write(ref rebuildRequested, 1);
                return false;
            }
            catch (Exception Ex)
            {
                // If there was a more serious error, kill the simulation so the user can fix it.
                simulation.Clear();
                Volatile.Write(ref audioError, Ex);
                return false;
            }
        }

        private void OnElementAdded(object sender, ElementEventArgs e)
        {
            if (e.Element is Symbol && ((Symbol)e.Element).Component is Probe)
            {
                Probe probe = (Probe)((Symbol)e.Element).Component;
                probe.Signal = new Signal()
                {
                    Name = probe.V.ToString(),
                    Pen = MapToSignalPen(probe.Color)
                };
                Scope.Signals.Add(probe.Signal);
                Scope.SelectedSignal = probe.Signal;
                lock (sync)
                    probes = probes.Concat(new[] { probe }).ToArray();
                UpdateInputOutput();
            }
        }

        private void OnElementRemoved(object sender, ElementEventArgs e)
        {
            if (e.Element is Symbol && ((Symbol)e.Element).Component is Probe)
            {
                Probe probe = (Probe)((Symbol)e.Element).Component;
                Scope.Signals.Remove(probe.Signal);
                lock (sync)
                    probes = probes.Where(i => i != probe).ToArray();
                UpdateInputOutput();
            }
        }

        private void OnProbeSelected(object sender, EventArgs e)
        {
            IEnumerable<Symbol> selected = SimulationSchematic.ProbesOf(Schematic.Selected);
            if (selected.Any())
                Scope.SelectedSignal = ((Probe)selected.First().Component).Signal;
        }

        private void Simulate_Executed(object sender, ExecutedRoutedEventArgs e) { RebuildSolution(); }

        private void Exit_Executed(object sender, ExecutedRoutedEventArgs e) { Close(); }

        private void ViewScope_Click(object sender, RoutedEventArgs e) { ToggleVisible(scope); }
        private void ViewAudio_Click(object sender, RoutedEventArgs e) { ToggleVisible(audio); }
        private void ViewLog_Click(object sender, RoutedEventArgs e) { ToggleVisible(log); }

        private void BindSignal_Click(object sender, RoutedEventArgs e)
        {
            OutputChannel ch = (OutputChannel)((FrameworkElement)sender).Tag;

            SchematicTool tool = Schematic.Tool;

            Schematic.Tool = new FindRelevantTool(Schematic)
            {
                Relevant = (x) => x is Symbol symbol && symbol.Component is TwoTerminal,
                Clicked = (x) =>
                {
                    if (x.Any())
                    {
                        ComputerAlgebra.Expression init = (Keyboard.Modifiers & ModifierKeys.Control) != 0 ? ch.Signal : 0;
                        ch.Signal = x.OfType<Symbol>()
                            .Select(i => i.Component)
                            .OfType<TwoTerminal>()
                            .Aggregate(init, (sum, c) => sum + c.V);
                    }
                    Schematic.Tool = tool;
                }
            };
        }

        private void timer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            Dispatcher.InvokeAsync(() =>
            {
                // Handle events from the audio thread.
                Exception error = Interlocked.Exchange(ref audioError, null);
                if (error is SimulationDiverged)
                    Log.WriteLine(MessageType.Error, "Error: " + error.Message);
                else if (error != null)
                    Log.WriteException(error);
                if (Interlocked.Exchange(ref rebuildRequested, 0) != 0)
                    RebuildSolution();

                // TODO: Figure out how to calculate the processing speed to set statusSampleRate.Text.
                foreach (Channel i in InputChannels)
                    i.SignalStatus = MapSignalToBrush(i.SignalLevel);
                foreach (Channel i in OutputChannels)
                    i.SignalStatus = MapSignalToBrush(i.SignalLevel);
            });
        }

        private static void ToggleVisible(LayoutAnchorable Anchorable)
        {
            if (Anchorable.IsVisible)
                Anchorable.Hide();
            else
                Anchorable.Show();
        }

        private static Pen MapToSignalPen(EdgeType Color)
        {
            switch (Color)
            {
                // These two need to be brighter than the normal colors.
                case Circuit.EdgeType.Red: return new Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 80, 80)), 1.0);
                case Circuit.EdgeType.Blue: return new Pen(new SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 180, 255)), 1.0);
                default: return ElementControl.MapToPen(Color);
            }
        }

        private static Brush MapSignalToBrush(double Peak)
        {
            if (Peak < 1e-3) return Brushes.Transparent;
            if (Peak < 0.5) return Brushes.Green;
            if (Peak < 0.75) return Brushes.Yellow;
            if (Peak < 0.95) return Brushes.Orange;
            return Brushes.Red;
        }

        // INotifyPropertyChanged.
        private void NotifyChanged(string p)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
        }
        public event PropertyChangedEventHandler PropertyChanged;
    }
}
