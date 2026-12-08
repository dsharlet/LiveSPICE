namespace Circuit
{
    /// <summary>
    /// Stages of building a simulation from a circuit.
    /// </summary>
    public enum BuildStage
    {
        /// <summary>Building the system of equations describing the circuit.</summary>
        Analyzing,
        /// <summary>Finding the steady state (DC) solution, used for initial conditions.</summary>
        SteadyState,
        /// <summary>Solving the discretized system for transient simulation.</summary>
        Transient,
        /// <summary>Generating and compiling code for the simulation.</summary>
        Compiling,
        /// <summary>The simulation is ready.</summary>
        Done,
    }

    /// <summary>
    /// Describes the progress of building a simulation.
    /// </summary>
    public readonly struct BuildProgress
    {
        /// <summary>
        /// The current stage.
        /// </summary>
        public BuildStage Stage { get; }
        /// <summary>
        /// Progress within the current stage, in [0, 1].
        /// </summary>
        public double StageProgress { get; }
        /// <summary>
        /// Estimate of the overall progress, in [0, 1].
        /// </summary>
        public double Progress { get; }
        /// <summary>
        /// Human readable description of what is being done.
        /// </summary>
        public string Message { get; }

        public BuildProgress(BuildStage Stage, double StageProgress, string Message)
        {
            this.Stage = Stage;
            this.StageProgress = StageProgress < 0 ? 0 : StageProgress > 1 ? 1 : StageProgress;
            this.Message = Message;
            Progress = Overall(Stage, this.StageProgress);
        }

        // Rough fraction of the total build time spent before and in each stage. The transient
        // solve dominates for most circuits.
        private static readonly double[] StageStart = { 0.00, 0.05, 0.15, 0.85, 1.00 };
        private static double Overall(BuildStage Stage, double StageProgress)
        {
            int s = (int)Stage;
            if (s >= StageStart.Length - 1)
                return 1.0;
            return StageStart[s] + (StageStart[s + 1] - StageStart[s]) * StageProgress;
        }

        public override string ToString() { return string.Format("{0} ({1:P0})", Message, Progress); }
    }
}
