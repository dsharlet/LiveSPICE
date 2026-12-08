using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Media;

namespace LiveSPICE
{
    /// <summary>
    /// Properties and methods associated with a particular signal.
    ///
    /// Samples are added by the audio thread (AddSamples, Truncate, Clear), and read by the UI thread with CopyTo.
    /// These never block the audio thread: the samples are stored in a ring buffer with a single writer, and the
    /// reader retries its copy if the writer changed the buffer while it was copying.
    ///
    /// Count, the indexer and enumeration access the samples of a signal that was the target of CopyTo.
    /// </summary>
    public class Signal : IEnumerable<double>
    {
        // Ring buffer written by the audio thread. Large enough for 1/4 s at 192 kHz, with room to spare.
        private const int Capacity = 1 << 17;
        private const long Mask = Capacity - 1;
        private readonly double[] ring;
        // Total number of samples written, and the first sample that hasn't been truncated or cleared.
        private long written = 0;
        private long start = 0;
        // Odd while the writer is modifying the signal (a sequence lock).
        private long version = 0;

        // Samples copied by CopyTo.
        private List<double> samples = new List<double>();

        public Signal() : this(true) { }
        private Signal(bool Live)
        {
            // Allocate the ring buffer here, not in the audio thread.
            ring = Live ? new double[Capacity] : null;
        }

        /// <summary>
        /// Create a signal to use as the target of CopyTo. It doesn't have a buffer for adding samples.
        /// </summary>
        public static Signal CreateCopyTarget() { return new Signal(false); }

        private string name;
        /// <summary>
        /// Name of this signal.
        /// </summary>
        public string Name { get { return name; } set { name = value; } }
        public override string ToString() { return name; }

        private Pen pen = new Pen(Brushes.White, 1.0);
        /// <summary>
        /// Pen to draw this signal with.
        /// </summary>
        public Pen Pen { get { return pen; } set { pen = value; } }

        private object tag;
        public object Tag { get { return tag; } set { tag = value; } }

        private long clock = 0;
        public long Clock { get { return Volatile.Read(ref clock); } }

        // Writer side of the sequence lock. Interlocked operations are full fences, so the writes in between
        // can't be reordered outside of them.
        private void BeginWrite() { Interlocked.Increment(ref version); }
        private void EndWrite() { Interlocked.Increment(ref version); }

        /// <summary>
        /// Add new samples to this signal. Only the audio thread should call this.
        /// </summary>
        /// <param name="Clock"></param>
        /// <param name="Samples"></param>
        public void AddSamples(long Clock, double[] Samples)
        {
            if (ring == null)
                throw new InvalidOperationException("Can't add samples to a copy of a signal.");

            BeginWrite();
            int n = Samples.Length;
            int skip = Math.Max(0, n - Capacity);
            for (int i = skip; i < n; ++i)
                ring[(written + i) & Mask] = Samples[i];
            written += n;
            if (written - start > Capacity)
                start = written - Capacity;
            clock = Clock;
            EndWrite();
        }

        /// <summary>
        /// Truncate samples older than NewCount. Only the audio thread should call this.
        /// </summary>
        /// <param name="Truncate"></param>
        public void Truncate(int NewCount)
        {
            if (written - start <= NewCount)
                return;
            BeginWrite();
            start = written - NewCount;
            EndWrite();
        }

        /// <summary>
        /// Remove all samples. Only the audio thread should call this.
        /// </summary>
        public void Clear()
        {
            BeginWrite();
            start = written;
            clock = 0;
            EndWrite();
        }

        public int Count { get { return samples.Count; } }
        public double this[int i]
        {
            get
            {
                if (0 <= i && i < samples.Count)
                    return samples[(int)i];
                else
                    return double.NaN;
            }
        }

        /// <summary>
        /// Lock for the samples copied by CopyTo.
        /// </summary>
        public object Lock { get { return samples; } }

        /// <summary>
        /// Copy the current samples and clock of this signal to Target, so they can be used (like drawing them)
        /// without blocking the audio thread adding samples. Target's storage is reused, so this doesn't allocate
        /// once Target has grown to size.
        /// </summary>
        public void CopyTo(Signal Target)
        {
            Target.name = name;
            Target.pen = pen;
            Target.tag = tag;

            lock (Target.Lock)
            {
                SpinWait spin = new SpinWait();
                while (true)
                {
                    long v = Volatile.Read(ref version);
                    if ((v & 1) == 0)
                    {
                        long w = written, s = start, c = clock;
                        double[] r = ring;
                        Target.samples.Clear();
                        if (r != null)
                        {
                            for (long i = s; i < w; ++i)
                                Target.samples.Add(r[i & Mask]);
                        }
                        // If the writer didn't change anything while we copied, the copy is consistent.
                        Interlocked.MemoryBarrier();
                        if (Volatile.Read(ref version) == v)
                        {
                            Target.clock = c;
                            return;
                        }
                    }
                    spin.SpinOnce();
                }
            }
        }

        // IEnumerable<double> interface
        IEnumerator<double> IEnumerable<double>.GetEnumerator() { return samples.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() { return samples.GetEnumerator(); }
    }
}
