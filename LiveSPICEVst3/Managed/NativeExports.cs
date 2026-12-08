using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace LiveSPICEVst
{
    /// <summary>
    /// The C interface used by the native VST3 plugin (see ../Native/source/managedhost.h). Instances are passed as
    /// GCHandles. Exceptions must not escape these functions, so they all catch everything.
    /// </summary>
    public static unsafe class NativeExports
    {
        private static PluginInstance Get(IntPtr Handle) { return (PluginInstance)GCHandle.FromIntPtr(Handle).Target; }

        // Write a string as nul terminated UTF-8. Returns the number of bytes needed (excluding the terminator).
        private static int WriteString(string Value, byte* Buffer, int Capacity)
        {
            Value = Value ?? "";
            int needed = Encoding.UTF8.GetByteCount(Value);
            if (Buffer != null && Capacity > 0)
            {
                int n = Math.Min(needed, Capacity - 1);
                // Don't split a multi-byte character.
                byte[] bytes = Encoding.UTF8.GetBytes(Value);
                while (n > 0 && n < bytes.Length && (bytes[n] & 0xC0) == 0x80)
                    --n;
                for (int i = 0; i < n; ++i)
                    Buffer[i] = bytes[i];
                Buffer[n] = 0;
            }
            return needed;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static IntPtr Create()
        {
            try { return GCHandle.ToIntPtr(GCHandle.Alloc(new PluginInstance())); }
            catch (Exception) { return IntPtr.Zero; }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void Destroy(IntPtr Handle)
        {
            try { GCHandle.FromIntPtr(Handle).Free(); }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void Setup(IntPtr Handle, double SampleRate, int MaxBlockSize)
        {
            try { Get(Handle).Setup(SampleRate, MaxBlockSize); }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void ProcessFloat(IntPtr Handle, float* In, float* Out, int N)
        {
            try { Get(Handle).Process(In, Out, N); }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void ProcessDouble(IntPtr Handle, double* In, double* Out, int N)
        {
            try { Get(Handle).Process(In, Out, N); }
            catch (Exception) { }
        }

        /// <returns>1 if the schematic was loaded, 0 if there was an error (see GetText).</returns>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int LoadSchematic(IntPtr Handle, byte* Path)
        {
            PluginInstance instance = null;
            try
            {
                instance = Get(Handle);
                instance.LoadSchematic(Marshal.PtrToStringUTF8((IntPtr)Path));
                return 1;
            }
            catch (Exception Ex)
            {
                if (instance != null)
                    SetError(instance, Ex);
                return 0;
            }
        }

        private static void SetError(PluginInstance Instance, Exception Ex) { Instance.SetError(Ex.Message); }

        /// <summary>
        /// Get a text: 0 = name of the schematic, 1 = build status, 2 = last error (empty if none).
        /// </summary>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int GetText(IntPtr Handle, int Which, byte* Buffer, int Capacity)
        {
            try
            {
                PluginInstance instance = Get(Handle);
                string text;
                switch (Which)
                {
                    case 0: text = string.IsNullOrEmpty(instance.Processor.SchematicPath) ? "" : instance.Processor.SchematicName; break;
                    case 1: text = instance.Processor.BuildProgress.Message; break;
                    case 2: text = instance.Error ?? ""; break;
                    default: text = ""; break;
                }
                return WriteString(text, Buffer, Capacity);
            }
            catch (Exception)
            {
                return WriteString("", Buffer, Capacity);
            }
        }

        /// <returns>Progress of the build in [0, 1], or -1 if nothing is being built.</returns>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static double GetProgress(IntPtr Handle)
        {
            try
            {
                PluginInstance instance = Get(Handle);
                return instance.Processor.IsBuilding ? instance.Processor.BuildProgress.Progress : -1;
            }
            catch (Exception) { return -1; }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int GetControlsVersion(IntPtr Handle)
        {
            try { return Get(Handle).ControlsVersion; }
            catch (Exception) { return 0; }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int GetControlCount(IntPtr Handle)
        {
            try { return Get(Handle).Controls.Length; }
            catch (Exception) { return 0; }
        }

        /// <returns>The number of steps of the control (0 if continuous), or -1 if there is no such control.</returns>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int GetControlInfo(IntPtr Handle, int Index, byte* Name, int Capacity)
        {
            try
            {
                var controls = Get(Handle).Controls;
                if (Index < 0 || Index >= controls.Length)
                    return -1;
                WriteString(controls[Index].Name, Name, Capacity);
                return PluginInstance.ControlSteps(controls[Index]);
            }
            catch (Exception) { return -1; }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static double GetControl(IntPtr Handle, int Index)
        {
            try
            {
                var controls = Get(Handle).Controls;
                return Index >= 0 && Index < controls.Length ? PluginInstance.GetControl(controls[Index]) : 0;
            }
            catch (Exception) { return 0; }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void SetControl(IntPtr Handle, int Index, double Value)
        {
            try
            {
                var controls = Get(Handle).Controls;
                if (Index >= 0 && Index < controls.Length)
                    PluginInstance.SetControl(controls[Index], Value);
            }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int GetOversample(IntPtr Handle)
        {
            try { return Get(Handle).Processor.Oversample; }
            catch (Exception) { return 1; }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void SetOversample(IntPtr Handle, int Value)
        {
            try { Get(Handle).Processor.Oversample = Math.Max(1, Value); }
            catch (Exception) { }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int GetIterations(IntPtr Handle)
        {
            try { return Get(Handle).Processor.Iterations; }
            catch (Exception) { return 1; }
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static void SetIterations(IntPtr Handle, int Value)
        {
            try { Get(Handle).Processor.Iterations = Math.Max(1, Value); }
            catch (Exception) { }
        }

        /// <returns>The size of the state. If it is larger than Capacity, nothing is written.</returns>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int SaveState(IntPtr Handle, byte* Buffer, int Capacity)
        {
            try
            {
                byte[] state = Get(Handle).SaveState();
                if (Buffer != null && state.Length <= Capacity)
                    Marshal.Copy(state, 0, (IntPtr)Buffer, state.Length);
                return state.Length;
            }
            catch (Exception) { return 0; }
        }

        /// <returns>1 if the state was restored, 0 if there was an error.</returns>
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        public static int RestoreState(IntPtr Handle, byte* Buffer, int Size)
        {
            PluginInstance instance = null;
            try
            {
                instance = Get(Handle);
                byte[] state = new byte[Size];
                Marshal.Copy((IntPtr)Buffer, state, 0, Size);
                instance.RestoreState(state);
                return 1;
            }
            catch (Exception Ex)
            {
                if (instance != null)
                    SetError(instance, Ex);
                return 0;
            }
        }
    }
}
