using ComputerAlgebra;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Util;

namespace Circuit
{
    /// <summary>
    /// Solves circuits (Circuit.Analyze and TransientSolution.Solve) in a separate helper process.
    ///
    /// Solving a circuit allocates a lot of memory (often more than a gigabyte for a large circuit). In the process
    /// running a simulation in real time, this causes many garbage collections, and each one pauses all threads,
    /// including the audio thread. Solving in another process keeps those pauses away from the audio. Only the
    /// result is sent back, serialized with SolutionSerializer.
    ///
    /// The helper process is LiveSPICE.SolverHost.dll, which must be next to Circuit.dll. If it isn't there or
    /// doesn't work, Shared is null or Solve throws, and the circuit should be solved in this process instead.
    /// </summary>
    public sealed class SolverProcess
    {
        /// <summary>
        /// File name of the helper process' assembly.
        /// </summary>
        public const string HostAssembly = "LiveSPICE.SolverHost.dll";

        // Messages to the helper.
        private const byte MsgSolve = 1;
        private const byte MsgCancel = 2;
        // Messages from the helper.
        private const byte MsgProgress = 1;
        private const byte MsgResult = 2;
        private const byte MsgError = 3;

        /// <summary>
        /// Set to false to always solve circuits in this process.
        /// </summary>
        public static bool Enabled { get; set; } = true;

        private static readonly object sharedLock = new object();
        private static SolverProcess shared = null;
        private static int failures = 0;
        // Stop trying to start the helper after this many failures.
        private const int MaxFailures = 3;

        /// <summary>
        /// The helper process shared by everything in this process, started if necessary. null if the helper isn't
        /// available.
        /// </summary>
        public static SolverProcess Shared
        {
            get
            {
                if (!Enabled)
                    return null;
                lock (sharedLock)
                {
                    if (shared != null && !shared.exited)
                        return shared;
                    shared = null;
                    if (failures >= MaxFailures)
                        return null;
                    try
                    {
                        shared = Start();
                    }
                    catch (Exception)
                    {
                        shared = null;
                    }
                    if (shared == null)
                        ++failures;
                    return shared;
                }
            }
        }

        /// <summary>
        /// Start the shared helper process in the background, so it is ready when it is first needed.
        /// </summary>
        public static void Prestart()
        {
            if (Enabled)
                ThreadPool.QueueUserWorkItem(state => { GC.KeepAlive(Shared); });
        }

        private readonly Process process;
        private readonly BinaryWriter writer;
        private readonly object writeLock = new object();
        private volatile bool exited = false;
        private long nextId = 0;

        private sealed class Request
        {
            public readonly TaskCompletionSource<byte[]> Result = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            public IProgress<BuildProgress> Progress;
        }
        private readonly ConcurrentDictionary<long, Request> requests = new ConcurrentDictionary<long, Request>();

        private SolverProcess(Process Process)
        {
            process = Process;
            writer = new BinaryWriter(process.StandardInput.BaseStream, Encoding.UTF8);
            Thread reader = new Thread(ReadResponses) { IsBackground = true, Name = "LiveSPICE solver process reader" };
            reader.Start();
        }

        private static SolverProcess Start()
        {
            string directory = Path.GetDirectoryName(typeof(SolverProcess).Assembly.Location);
            string host = Path.Combine(directory, HostAssembly);
            if (!File.Exists(host))
                return null;
            string dotnet = FindDotnet();
            if (dotnet == null)
                return null;

            ProcessStartInfo start = new ProcessStartInfo(dotnet)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                WorkingDirectory = directory,
            };
            start.Arguments = "exec \"" + host + "\"";
            Process process = Process.Start(start);
            if (process == null)
                return null;
            return new SolverProcess(process);
        }

        // Find the dotnet host of the runtime running this process.
        private static string FindDotnet()
        {
            string exe = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet.exe" : "dotnet";
            // The runtime directory is <dotnet root>/shared/Microsoft.NETCore.App/<version>/.
            string runtime = RuntimeEnvironment.GetRuntimeDirectory();
            string[] candidates =
            {
                Path.GetFullPath(Path.Combine(runtime, "..", "..", "..", exe)),
                Environment.GetEnvironmentVariable("DOTNET_ROOT") is string root ? Path.Combine(root, exe) : null,
            };
            return candidates.FirstOrDefault(i => i != null && File.Exists(i));
        }

        /// <summary>
        /// Analyze and solve a circuit for a transient simulation in the helper process. This blocks until the
        /// solution is ready.
        /// </summary>
        /// <exception cref="OperationCanceledException">If Cancel is cancelled.</exception>
        /// <exception cref="Exception">Anything else means the circuit wasn't solved: solve it in this process instead,
        /// which also gives the usual errors for circuits that can't be solved.</exception>
        /// <param name="Background">Solve with low priority, so the solver doesn't take CPU time from a running
        /// simulation (it takes longer).</param>
        public TransientSolution Solve(Circuit Circuit, Expression TimeStep, bool SteadyState, bool Background, CancellationToken Cancel, IProgress<BuildProgress> Progress)
        {
            if (!(TimeStep is Constant h))
                throw new NotSupportedException("The time step must be a constant.");
            string circuit = Circuit.Serialize().ToString(SaveOptions.DisableFormatting);

            long id = Interlocked.Increment(ref nextId);
            Request request = new Request { Progress = Progress };
            requests[id] = request;
            try
            {
                Send(w =>
                {
                    w.Write(MsgSolve);
                    w.Write(id);
                    w.Write(circuit);
                    w.Write(h.Value.ToString());
                    w.Write(SteadyState);
                    w.Write(Background);
                });
                if (exited)
                    throw new IOException("The solver process exited.");

                using (Cancel.Register(() =>
                {
                    request.Result.TrySetCanceled();
                    try { Send(w => { w.Write(MsgCancel); w.Write(id); }); }
                    catch (Exception) { }
                }))
                {
                    byte[] data;
                    try
                    {
                        data = request.Result.Task.GetAwaiter().GetResult();
                    }
                    catch (TaskCanceledException)
                    {
                        throw new OperationCanceledException(Cancel);
                    }
                    return SolutionSerializer.Deserialize(data);
                }
            }
            finally
            {
                requests.TryRemove(id, out _);
            }
        }

        private void Send(Action<BinaryWriter> Write)
        {
            lock (writeLock)
            {
                Write(writer);
                writer.Flush();
            }
        }

        private void ReadResponses()
        {
            try
            {
                BinaryReader reader = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8);
                while (true)
                {
                    byte type = reader.ReadByte();
                    long id = reader.ReadInt64();
                    requests.TryGetValue(id, out Request request);
                    switch (type)
                    {
                        case MsgProgress:
                            BuildStage stage = (BuildStage)reader.ReadInt32();
                            double progress = reader.ReadDouble();
                            string message = reader.ReadString();
                            request?.Progress?.Report(new BuildProgress(stage, progress, message));
                            break;
                        case MsgResult:
                            byte[] data = reader.ReadBytes(reader.ReadInt32());
                            request?.Result.TrySetResult(data);
                            break;
                        case MsgError:
                            bool cancelled = reader.ReadBoolean();
                            string error = reader.ReadString();
                            if (cancelled)
                                request?.Result.TrySetCanceled();
                            else
                                request?.Result.TrySetException(new Exception(error));
                            break;
                        default:
                            throw new InvalidDataException("Unknown message from the solver process.");
                    }
                }
            }
            catch (Exception)
            {
                // The process exited, or the stream is broken.
            }
            exited = true;
            foreach (Request i in requests.Values)
                i.Result.TrySetException(new IOException("The solver process exited."));
            try { process.Kill(); } catch (Exception) { }
        }

        /// <summary>
        /// The main loop of the helper process: reads requests from Input and writes responses to Output, until Input
        /// is closed (when the process using the helper exits).
        /// </summary>
        /// <param name="SetBackground">Called to set the priority of the process: true for low priority (when only
        /// background requests are being solved), false for normal priority.</param>
        public static void RunHost(Stream Input, Stream Output, Action<bool> SetBackground = null)
        {
            // Number of requests running that aren't background requests.
            int foreground = 0;
            object priorityLock = new object();
            void UpdatePriority(int Change)
            {
                lock (priorityLock)
                {
                    foreground += Change;
                    SetBackground?.Invoke(foreground == 0);
                }
            }
            UpdatePriority(0);

            BinaryReader reader = new BinaryReader(Input, Encoding.UTF8);
            BinaryWriter writer = new BinaryWriter(Output, Encoding.UTF8);
            object writeLock = new object();
            var running = new ConcurrentDictionary<long, CancellationTokenSource>();

            void Send(Action<BinaryWriter> Write)
            {
                lock (writeLock)
                {
                    Write(writer);
                    writer.Flush();
                }
            }

            while (true)
            {
                byte type;
                long id;
                try
                {
                    type = reader.ReadByte();
                    id = reader.ReadInt64();
                }
                catch (EndOfStreamException)
                {
                    return;
                }

                if (type == MsgCancel)
                {
                    if (running.TryGetValue(id, out CancellationTokenSource cancel))
                        cancel.Cancel();
                    continue;
                }
                if (type != MsgSolve)
                    throw new InvalidDataException("Unknown message " + type);

                string circuitXml = reader.ReadString();
                string timeStep = reader.ReadString();
                bool steadyState = reader.ReadBoolean();
                bool background = reader.ReadBoolean();
                CancellationTokenSource cts = new CancellationTokenSource();
                if (!background)
                    UpdatePriority(1);
                running[id] = cts;
                Task.Run(() =>
                {
                    try
                    {
                        CancellationToken token = cts.Token;
                        IProgress<BuildProgress> progress = new Reporter(p => Send(w =>
                        {
                            w.Write(MsgProgress);
                            w.Write(id);
                            w.Write((int)p.Stage);
                            w.Write(p.StageProgress);
                            w.Write(p.Message ?? "");
                        }));
                        progress.Report(new BuildProgress(BuildStage.Analyzing, 0, "Analyzing circuit"));
                        Circuit circuit = (Circuit)Component.Deserialize(XElement.Parse(circuitXml));
                        Analysis analysis = circuit.Analyze();
                        token.ThrowIfCancellationRequested();
                        TransientSolution solution = TransientSolution.Solve(
                            analysis, Constant.New(SolutionSerializer.ParseReal(timeStep)), new Arrow[] { }, new NullLog(), token, progress, SteadyState: steadyState);
                        token.ThrowIfCancellationRequested();
                        byte[] data = SolutionSerializer.SerializeVerified(solution);
                        Send(w =>
                        {
                            w.Write(MsgResult);
                            w.Write(id);
                            w.Write(data.Length);
                            w.Write(data);
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        Send(w => { w.Write(MsgError); w.Write(id); w.Write(true); w.Write(""); });
                    }
                    catch (Exception Ex)
                    {
                        Send(w => { w.Write(MsgError); w.Write(id); w.Write(false); w.Write(Ex.GetType().Name + ": " + Ex.Message); });
                    }
                    finally
                    {
                        running.TryRemove(id, out _);
                        cts.Dispose();
                        if (!background)
                            UpdatePriority(-1);
                    }
                });
            }
        }

        private sealed class Reporter : IProgress<BuildProgress>
        {
            private readonly Action<BuildProgress> report;
            public Reporter(Action<BuildProgress> Report) { report = Report; }
            public void Report(BuildProgress Value) { report(Value); }
        }
    }
}
