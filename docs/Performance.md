Real-time performance
=====================

This describes the changes made to run circuits faster and more reliably in real time, why they help, and how they
were measured. These changes (and this document) were written by an AI (Anthropic's Claude, using Claude Code),
directed and tested by a human contributor; see the [README](../README.md#about-the-cross-platform-port-and-performance-work)
for what was tested. They are in the `Circuit` library, so they apply to the LiveSPICE application, the Windows
plugin (`LiveSPICEVst`) and the cross-platform VST3 plugin.

Summary
-------

Measured on an Apple M4 Pro (macOS), .NET 8, simulating the example circuits with a 20 second recording of a
guitar (DI) at 96 kHz, oversampling 2, in blocks of 128 samples (1.33 ms). "CPU" is the time spent simulating as a
fraction of real time, on one core. The original uses its default of 8 Newton iterations, the new version its new
default of 32 (see [Newton iterations](#newton-iterations)).

| Circuit | CPU, original | CPU, new | Slowest 0.1% of blocks, original | new | Blocks over 1.33 ms, original | new |
|---|---|---|---|---|---|---|
| 59 Bassman Preamp+Tone Stack | 12.4% | 8.4% | 0.75 ms | 0.52 ms | 0 | 0 |
| Big Muff Pi | 20.6% | 9.9% | 1.24 ms | 0.25 ms | 5 | 0 |
| Boss Super Overdrive SD-1 | 2.9% | 1.7% | 0.15 ms | 0.04 ms | 0 | 0 |
| Dunlop Cry Baby GCB-95 | 5.9% | 2.8% | 0.46 ms | 0.12 ms | 1 | 0 |
| Fender 5e3 | 46.1% | 48.9% | 4.20 ms | 1.12 ms | 55 | 7 |
| Ibanez Tube Screamer TS-9 | 1.8% | 1.2% | 0.06 ms | 0.03 ms | 0 | 0 |
| MXR Distortion + | 3.4% | 2.2% | 0.17 ms | 0.05 ms | 1 | 0 |
| MXR Phase 90 | 53.5% | 17.9% | 3.47 ms | 0.59 ms | 80 | 1 |
| Marshall Blues Breaker | 4.1% | 2.5% | 0.25 ms | 0.09 ms | 1 | 0 |
| Marshall JCM2000 DSL Preamp | 33.5% | 21.6% | 2.08 ms | 0.46 ms | 76 | 1 |
| Marshall JCM800 2203 Preamp | 29.2% | 17.5% | 1.78 ms | 0.37 ms | 105 | 2 |
| Marshall JCM800 2203 preamp modded | 28.9% | 19.4% | 1.80 ms | 0.70 ms | 121 | 1 |
| Orange Rockerverb 50 Preamp | 41.7% | 27.8% | 2.30 ms | 0.55 ms | 66 | 1 |
| Pro Co Rat | 10.1% | 5.7% | 0.68 ms | 0.12 ms | 0 | 0 |

A larger user circuit (a 7 stage tube amp with a cabinet simulation, not included here) went from 82-84% to 34% CPU
with the same setup, with the slowest 0.1% of blocks going from 3.5-3.7 ms to 0.58 ms.

The Fender 5e3 doesn't get faster on average: with this input, the sparse solver's plans (see below) don't work for
97% of its Newton iterations, so it falls back to the dense solver, like the original. Using the dense solver
directly for systems like this, or a sparse solver with pivoting at run time, is left for later.

Besides the simulation itself, the rebuilds that happen when a circuit is loaded, a knob is turned or a setting is
changed don't run on the audio thread anymore: in the original, the audio thread compiled the new simulation, which
stopped the audio for 25-36 ms (for these circuits) each time.

Building simulations in the background
--------------------------------------

`CircuitSimulation` (new) owns the build of a simulation for a circuit:

- Run (on the audio thread) only runs the current simulation. It never compiles, solves, waits or allocates. If there
  is no simulation ready, it returns false (and the callers output silence).
- Builds run on a background thread, one at a time. Requests made while a build is running are combined into one
  build with the latest values, so turning a knob doesn't queue a build for every step. Requests that make the
  running build useless (a new sample rate, oversampling or iterations) cancel it.
- A component value change keeps the state of the running simulation (it is like turning a real knob). A new
  simulation (new circuit, sample rate, oversampling, iterations) is prepared while the output is silent: the old
  simulation fades out, the new one is built, and fades in once it is ready, so nothing is heard of a simulation
  that isn't ready, and there are no clicks.
- Builds wait until the circuit hasn't changed for 100 ms (up to 1 second), so a knob being turned is rebuilt once
  instead of many times.
- Progress is reported (`BuildProgress`), and shown by the application and the plugins.

Solving circuits in a helper process
------------------------------------

Solving a circuit (`Circuit.Analyze` and `TransientSolution.Solve`) allocates a lot of memory: more than a gigabyte
for a large amp. In the process running a simulation, that causes hundreds of garbage collections, and each one
pauses every thread running .NET code, including the audio thread, for 0.5-8 ms. Changing any garbage collector
setting didn't fix this (it was measured with 7 different settings).

So circuits are now solved in a helper process, `LiveSPICE.SolverHost`, which is started once and shared:

- The circuit is sent as XML (`Circuit.Serialize`), and the solution is sent back serialized with
  `SolutionSerializer`, which is exact: constants are exact rationals, and shared subexpressions are only stored once.
  The helper checks that each solution deserializes to an equal solution before sending it. The simulations of all
  of the test circuits are bit-identical with solutions solved in the helper.
- If the helper isn't available or fails, the circuit is solved in the process as before.
- The helper runs with low priority while a simulation is playing (it only competes with the audio for a new knob
  value), and normal priority when nothing is playing (loading a circuit).
- It exits when the process that started it exits.

This reduced the garbage collections in the simulating process from about 1600 to 64 for the same sequence of knob
changes. The remaining work in the simulating process (compiling the new simulation, about 15-25 MB of allocations)
runs in a no-GC region (`NoGCRegion`), so a collection doesn't happen while compiling, when it would be most
expensive.

Sparse Newton solver
--------------------

Each Newton iteration solves a linear system. The original solves it with a dense, vectorized Gauss-Jordan
elimination. These systems are sparse (often less than half of the entries are non-zero), so the new solver
generates code for the LU decomposition of only the non-zero entries (and their fill-in), with the pivots chosen at
compile time (`SparseSolve.cs`):

- The pivot order is chosen to keep fill-in low (Markowitz) while keeping pivots large, using an estimate of the
  matrix at the circuit's operating point.
- The generated code checks each pivot at run time. If a pivot is too small for the planned order, it tries other
  planned orders, and then the dense solver. Matrices that no plan could solve are recorded, and a plan is made for
  them in the background (up to 4 plans per system).
- New simulations are trained with a short synthetic guitar-like signal before they are used, so their plans cover
  the states the circuit is likely to be in.

Accuracy compared to the original
---------------------------------

With a 10 second guitar recording at 96 kHz, oversampling 2 and 32 iterations, the output of the new code was
compared sample by sample with the original's. The JCM800, the Orange Rockerverb and a large amp give the same
output (-71 to -88 dB, relative to the signal).

The MXR Phase 90 was different: -24 dB in the first 50 ms, growing to about -10 dB. Its internal LFO makes it very
sensitive, so this was investigated:

- With the dense solver, the new code is bit-identical to the original, so the difference comes from the sparse
  solver.
- Tightening the pivot threshold of the sparse solver didn't change it, so it isn't the accuracy of the sparse LU.
- With the Newton tolerance tightened (1e-10 instead of 1e-4) until both converge fully, the sparse and dense
  solvers give the same result (-237 dB).
- With the normal tolerance, the sparse solver's result is within -174 dB of that converged result, but the
  original dense solver's is only within -24 dB.

So on this circuit, the original dense solver stops iterating before it has converged, and the sparse solver's
result is the accurate one.

Splitting the simulation code into optimizable methods
------------------------------------------------------

LiveSPICE compiles each simulation into one method, with `System.Linq.Expressions`. The .NET JIT doesn't optimize
methods that are too large: in .NET 8, more than 60,000 bytes of IL, 20,000 IL instructions, 2,000 basic blocks,
2,000 locals or 8,000 local variable references. It compiles them with "MinOpts" instead (`DOTNET_JitDisasmSummary=1`
shows these methods as "Tier-0 switched MinOpts"), which keeps every variable in memory and calls functions such as
`Math.Abs` instead of inlining them. These limits can't be changed in release builds of the runtime. For circuits that fit,
the optimized code runs 2.5-2.9x faster than the MinOpts code. Large circuits didn't fit: the MXR Phase 90 (61 KB of
IL), the Fender 5e3 (51 KB, but over one of the other limits) and a large amp (101 KB) ran unoptimized.

For these circuits, the simulation is now compiled into several methods instead (`SimulationSplit.cs`):

- The variables of the simulation are kept in an array shared by the methods. Values that a method only reads are
  loaded into locals once.
- Each part of a timestep (linear solutions, the initial guesses of a Newton iteration, evaluating its system,
  solving it, the known deltas, the update) is its own method, split into chunks small enough to be optimized.
- Subexpressions of a Newton system that don't depend on its unknowns don't change during the iterations, so they
  are computed once per sample instead of once per iteration.
- Subexpressions that are computed while evaluating the system and needed again for the known deltas are stored
  instead of being computed again.
- A small loop written in C# calls the methods.

Simulations smaller than a threshold (about 9000 expression nodes) are still compiled into one method, which is
faster when it fits. The split code computes the same values: 48 of the 50 test circuits produce bit-identical
output, and the other two differ by less than the Newton tolerance (a different order of the same additions can
change the last bit of a value, which can change how many iterations it takes to converge).

Newton iterations
-----------------

The default maximum number of Newton iterations per sample was 8. With real guitar signals, some circuits don't
converge in 8 iterations on loud notes: for one large amp, the output with 8 iterations differed from the converged
output by -23 dB (RMS). With 32, the output is the same as with 64. This didn't cost any time: samples that don't
converge leave the next samples further from their solution, so the total number of iterations was actually lower
with 32. The default is now 32 everywhere.

The initial guess of each Newton iteration is now extrapolated linearly from the two previous samples, instead of
the previous sample, which takes 3-6% fewer iterations.

The VST3 plugin's safety buffer
-------------------------------

See [LiveSPICEVst3/README.md](../LiveSPICEVst3/README.md). With the safety buffer, the host's audio thread doesn't
run .NET code at all, so it can't be paused by garbage collection, and a worker thread runs the simulation ahead of
it.

How it was measured
-------------------

- CPU: the simulation (`Simulation.Run`) was timed on every block of 128 samples, running as fast as possible on one
  thread (so the numbers don't depend on how the OS schedules a thread that sleeps between blocks).
- Accuracy: outputs were compared sample by sample with the original, with the single method version, and with more
  iterations, with the same input.
- Real time behavior (dropouts, garbage collections, clicks): a minimal VST3 host (built with the SDK's hosting
  library) running the plugin on a real time thread joined to an audio work interval, like an audio device's thread,
  with the guitar recording as input, timing every call to `process`, and recording the output.
- The plugin was also tested by hand in REAPER on macOS.
