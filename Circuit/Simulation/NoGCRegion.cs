using System;
using System.Runtime;

namespace Circuit
{
    /// <summary>
    /// Prevents garbage collections while it exists, if possible: for up to Bytes of allocations, and only one at a time
    /// in the process (if another one is active, this does nothing).
    ///
    /// Compiling a simulation allocates memory that is only used while compiling. A garbage collection while compiling
    /// pauses all threads (including the audio thread) for a long time, because all of that memory is still in use.
    /// Preventing collections while compiling means the garbage is collected later, when collecting it is cheap.
    /// </summary>
    internal sealed class NoGCRegion : IDisposable
    {
        /// <summary>
        /// Set to false to never prevent garbage collections.
        /// </summary>
        public static bool Enabled { get; set; } = true;

        /// <summary>
        /// Size of the region for updating (recompiling) a running simulation.
        /// </summary>
        public static long UpdateBytes { get; set; } = 64L * 1024 * 1024;

        private readonly bool started = false;

        public NoGCRegion(long Bytes)
        {
            if (!Enabled || Bytes <= 0)
                return;
            try
            {
                started = GC.TryStartNoGCRegion(Bytes);
            }
            catch (InvalidOperationException) { }
            catch (ArgumentOutOfRangeException) { }
        }

        public void Dispose()
        {
            if (started && GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
            {
                try { GC.EndNoGCRegion(); }
                catch (InvalidOperationException) { }
            }
        }
    }
}
