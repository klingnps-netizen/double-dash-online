using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Ddo.Engine
{
    /// <summary>
    /// A Windows job object set to "kill every process in the job when the last handle to the job
    /// closes". The app holds the only handle, so when the app ends for ANY reason - closed, crashed,
    /// killed from Task Manager - Windows itself ends the Dolphin it started. No Dolphin is left
    /// running in the background holding the network port.
    /// </summary>
    internal sealed class JobObject : IDisposable
    {
        private readonly object gate = new object();
        private IntPtr handle;

        public JobObject()
        {
            handle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed");
            NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (!NativeMethods.SetInformationJobObject(handle, NativeMethods.JobObjectExtendedLimitInformation,
                ref info, Marshal.SizeOf(typeof(NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
            {
                int error = Marshal.GetLastWin32Error();
                NativeMethods.CloseHandle(handle);
                handle = IntPtr.Zero;
                throw new Win32Exception(error, "SetInformationJobObject failed");
            }
        }

        /// <summary>False (with the Windows error) when the process could not be put in the job.</summary>
        public bool Assign(IntPtr processHandle, out int error)
        {
            lock (gate)
            {
                error = 0;
                if (handle == IntPtr.Zero)
                {
                    error = 6;
                    return false;
                }
                if (NativeMethods.AssignProcessToJobObject(handle, processHandle)) return true;
                error = Marshal.GetLastWin32Error();
                return false;
            }
        }

        /// <summary>Ends every process in the job now. The job stays usable.</summary>
        public void TerminateAll()
        {
            lock (gate)
            {
                if (handle != IntPtr.Zero) NativeMethods.TerminateJobObject(handle, 1);
            }
        }

        /// <summary>Closes the job handle, which ends every process still in the job.</summary>
        public void Dispose()
        {
            lock (gate)
            {
                if (handle != IntPtr.Zero)
                {
                    NativeMethods.CloseHandle(handle);
                    handle = IntPtr.Zero;
                }
            }
        }
    }

    /// <summary>
    /// One process this app started and is responsible for: created suspended, put in the job, then
    /// let run - so it can never slip out of the job or start a child outside it. Everything is
    /// done through the handle Windows gave us at creation, so a recycled process id can never make
    /// us touch somebody else's process.
    /// </summary>
    internal sealed class GameProcess : IDisposable
    {
        private readonly object gate = new object();
        private IntPtr processHandle;
        private readonly int processId;
        private bool exited;
        private int exitCode = -1;

        /// <summary>False when the process runs but could not be tied to the job (reported, not fatal).</summary>
        public readonly bool InJob;
        public readonly int JobError;

        private GameProcess(IntPtr handle, int pid, bool inJob, int jobError)
        {
            processHandle = handle;
            processId = pid;
            InJob = inJob;
            JobError = jobError;
        }

        public int Id { get { return processId; } }

        /// <summary>
        /// Starts exePath with the given arguments. Throws Win32Exception if Windows refuses
        /// (file missing, blocked, not a program).
        /// </summary>
        public static GameProcess Start(string exePath, string[] args, string workingDir, JobObject job, bool hidden)
        {
            NativeMethods.STARTUPINFO si = new NativeMethods.STARTUPINFO();
            si.cb = Marshal.SizeOf(typeof(NativeMethods.STARTUPINFO));
            NativeMethods.PROCESS_INFORMATION pi;
            StringBuilder commandLine = new StringBuilder(LaunchCommand.FullCommandLine(exePath, args));
            // CreateProcess may write into the command-line buffer; give it room.
            commandLine.EnsureCapacity(commandLine.Length + 2);
            uint flags = NativeMethods.CREATE_SUSPENDED | NativeMethods.CREATE_UNICODE_ENVIRONMENT;
            if (hidden) flags |= NativeMethods.CREATE_NO_WINDOW;
            string dir = string.IsNullOrEmpty(workingDir) ? Path.GetDirectoryName(exePath) : workingDir;
            if (!NativeMethods.CreateProcess(exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, dir, ref si, out pi))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            bool inJob = false;
            int jobError = 0;
            if (job != null) inJob = job.Assign(pi.hProcess, out jobError);
            NativeMethods.ResumeThread(pi.hThread);
            NativeMethods.CloseHandle(pi.hThread);
            return new GameProcess(pi.hProcess, pi.dwProcessId, inJob, jobError);
        }

        public bool HasExited
        {
            get
            {
                lock (gate)
                {
                    if (exited) return true;
                    if (processHandle == IntPtr.Zero) return true;
                    if (NativeMethods.WaitForSingleObject(processHandle, 0) == NativeMethods.WAIT_OBJECT_0)
                    {
                        uint code;
                        if (NativeMethods.GetExitCodeProcess(processHandle, out code)) exitCode = unchecked((int)code);
                        exited = true;
                    }
                    return exited;
                }
            }
        }

        /// <summary>Meaningful once HasExited is true.</summary>
        public int ExitCode
        {
            get { lock (gate) { return exitCode; } }
        }

        /// <summary>Waits up to the given time (real time). True when the process has ended.</summary>
        public bool WaitForExit(int milliseconds)
        {
            IntPtr h;
            lock (gate)
            {
                if (exited || processHandle == IntPtr.Zero) return true;
                h = processHandle;
            }
            NativeMethods.WaitForSingleObject(h, (uint)Math.Max(0, milliseconds));
            return HasExited;
        }

        /// <summary>
        /// Asks the program to close the way clicking its window's X would. Returns how many windows
        /// were asked (0 = it has no window yet, so there is nobody to ask).
        /// </summary>
        public int RequestClose()
        {
            if (HasExited) return 0;
            List<IntPtr> windows = FindWindows();
            int asked = 0;
            for (int i = 0; i < windows.Count; i++)
            {
                if (NativeMethods.PostMessage(windows[i], NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) asked++;
            }
            return asked;
        }

        public bool HasWindow
        {
            get { return !HasExited && FindWindows().Count > 0; }
        }

        private List<IntPtr> FindWindows()
        {
            List<IntPtr> found = new List<IntPtr>();
            uint wanted = unchecked((uint)processId);
            NativeMethods.EnumWindowsProc callback = delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint pid;
                NativeMethods.GetWindowThreadProcessId(hWnd, out pid);
                if (pid == wanted && NativeMethods.IsWindowVisible(hWnd)) found.Add(hWnd);
                return true;
            };
            NativeMethods.EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            return found;
        }

        /// <summary>Ends this process now (by its handle). Safe when it has already ended.</summary>
        public void Kill()
        {
            lock (gate)
            {
                if (exited || processHandle == IntPtr.Zero) return;
                NativeMethods.TerminateProcess(processHandle, 1);
            }
        }

        /// <summary>Best effort: tell Windows not to slow this process down to save power.</summary>
        public void OptOutOfPowerThrottling()
        {
            lock (gate)
            {
                if (exited || processHandle == IntPtr.Zero) return;
                ProcessTuning.DisablePowerThrottling(processHandle);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (processHandle != IntPtr.Zero)
                {
                    if (!exited && NativeMethods.WaitForSingleObject(processHandle, 0) == NativeMethods.WAIT_OBJECT_0)
                    {
                        uint code;
                        if (NativeMethods.GetExitCodeProcess(processHandle, out code)) exitCode = unchecked((int)code);
                        exited = true;
                    }
                    NativeMethods.CloseHandle(processHandle);
                    processHandle = IntPtr.Zero;
                }
            }
        }
    }

    /// <summary>
    /// Small Windows performance switches (DESIGN 7.7.5). Public so the integrator can apply the
    /// same opt-out to the app's own process.
    /// </summary>
    public static class ProcessTuning
    {
        /// <summary>
        /// Tells Windows 10/11 not to put this app's process into "efficiency mode" (which adds
        /// scheduling delays that matter inside a 16 ms frame). Returns false if Windows refused or
        /// is too old to know the setting. Never throws.
        /// </summary>
        public static bool DisablePowerThrottlingForThisProcess()
        {
            try
            {
                return DisablePowerThrottling(NativeMethods.GetCurrentProcess());
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool DisablePowerThrottling(IntPtr processHandle)
        {
            try
            {
                NativeMethods.PROCESS_POWER_THROTTLING_STATE state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE();
                state.Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION;
                state.ControlMask = NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
                state.StateMask = 0; // controlled, and switched off
                return NativeMethods.SetProcessInformation(processHandle, NativeMethods.ProcessPowerThrottling,
                    ref state, Marshal.SizeOf(typeof(NativeMethods.PROCESS_POWER_THROTTLING_STATE)));
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
