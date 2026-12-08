using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiveSPICE.SolverHost
{
    /// <summary>
    /// Solves circuits for another process, see Circuit.SolverProcess. Requests are read from stdin and responses are
    /// written to stdout. Exits when stdin is closed.
    /// </summary>
    public static class Program
    {
        public static int Main()
        {
            var input = Console.OpenStandardInput();
            var output = Console.OpenStandardOutput();
            // stdout carries the responses, anything else written to the console goes to stderr.
            Console.SetOut(Console.Error);
            Circuit.SolverProcess.RunHost(input, output, SetBackground);
            // Don't wait for solves still running for a process that is gone.
            Environment.Exit(0);
            return 0;
        }

        // Solving uses several cores. When the process that started this is running a simulation, solve with low
        // priority, so the solver doesn't take time from its audio thread (solving takes longer).
        private static void SetBackground(bool Background)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                    // Background priority runs on the efficiency cores, when there are any.
                    setpriority(PRIO_DARWIN_PROCESS, 0, Background ? PRIO_DARWIN_BG : 0);
                else
                    Process.GetCurrentProcess().PriorityClass = Background ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
            }
            catch (Exception) { }
        }

        private const int PRIO_DARWIN_PROCESS = 4;
        private const int PRIO_DARWIN_BG = 0x1000;
        [DllImport("libc")]
        private static extern int setpriority(int which, int who, int prio);
    }
}
