using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace AlwaysRun.Services;

/// <summary>
/// Sends interactive control/input events to a managed Windows console process.
/// </summary>
internal static class ConsoleControlService
{
    private const uint CtrlCEvent = 0;
    private const short KeyEvent = 0x0001;
    private const ushort VirtualKeyY = 0x59;
    private const ushort VirtualKeyReturn = 0x0D;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;

    // AttachConsole and the "ignore Ctrl+C" flag apply to the whole AlwaysRun process.
    // This gate is held while attached to another app's console, so concurrent Ctrl+C
    // requests do not fail, and while creating child processes, so a new child never
    // inherits the attached console or the ignore-Ctrl+C flag.
    private static readonly SemaphoreSlim ConsoleGate = new(1, 1);

    /// <summary>
    /// Blocks until no Ctrl+C sequence is in progress. Dispose the result right after
    /// the child process has been created.
    /// </summary>
    public static IDisposable EnterProcessCreation()
    {
        ConsoleGate.Wait();
        return new GateReleaser();
    }

    /// <summary>
    /// Sends Ctrl+C, then Y and Enter, to the console of <paramref name="process"/>.
    /// Returns false if the keys could not be delivered.
    /// </summary>
    public static async Task<bool> SendCtrlCThenYAsync(
        Process process,
        ILogger logger,
        CancellationToken ct)
    {
        await ConsoleGate.WaitAsync(ct);
        var attached = false;
        var ctrlHandlerAdded = false;
        try
        {
            if (HasExited(process))
            {
                return true;
            }

            if (!AttachConsole((uint)process.Id))
            {
                var error = Marshal.GetLastWin32Error();
                if (HasExited(process))
                {
                    return true;
                }

                logger.LogWarning("Could not attach to PID {ProcessId} console: {Error}",
                    process.Id, new Win32Exception(error).Message);
                return false;
            }

            attached = true;

            // Prevent AlwaysRun itself from receiving the Ctrl+C event while it is
            // temporarily attached to the managed process's console.
            if (!SetConsoleCtrlHandler(IntPtr.Zero, add: true))
            {
                var error = Marshal.GetLastWin32Error();
                logger.LogWarning("Could not ignore Ctrl+C before signaling PID {ProcessId}: {Error}",
                    process.Id, new Win32Exception(error).Message);
                return false;
            }

            ctrlHandlerAdded = true;

            if (!GenerateConsoleCtrlEvent(CtrlCEvent, processGroupId: 0))
            {
                var error = Marshal.GetLastWin32Error();
                if (HasExited(process))
                {
                    return true;
                }

                logger.LogWarning("Could not send Ctrl+C to PID {ProcessId}: {Error}",
                    process.Id, new Win32Exception(error).Message);
                return false;
            }

            // Give cmd/PowerShell time to display its confirmation prompt, or return
            // immediately if the process already exited cleanly on Ctrl+C.
            using (var promptDelay = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                promptDelay.CancelAfter(TimeSpan.FromMilliseconds(750));
                try
                {
                    await process.WaitForExitAsync(promptDelay.Token);
                    return true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Process is still running after the brief pause; send Y + Enter.
                }
            }

            if (HasExited(process))
            {
                return true;
            }

            // Open the attached console's input buffer directly. The process's
            // standard input handle can still point at a console from an earlier
            // attach (or the console AlwaysRun was started from).
            using var inputHandle = CreateFile("CONIN$", GenericRead | GenericWrite,
                FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (inputHandle.IsInvalid)
            {
                if (HasExited(process))
                {
                    return true;
                }

                var error = Marshal.GetLastWin32Error();
                logger.LogWarning("Could not open the console input for PID {ProcessId}: {Error}",
                    process.Id, new Win32Exception(error).Message);
                return false;
            }

            var input = new[]
            {
                CreateKey(VirtualKeyY, 'y', keyDown: true),
                CreateKey(VirtualKeyY, 'y', keyDown: false),
                CreateKey(VirtualKeyReturn, '\r', keyDown: true),
                CreateKey(VirtualKeyReturn, '\r', keyDown: false)
            };

            if (!WriteConsoleInput(inputHandle, input, (uint)input.Length, out var written) ||
                written != input.Length)
            {
                if (HasExited(process))
                {
                    return true;
                }

                var error = Marshal.GetLastWin32Error();
                logger.LogWarning("Could not send Y+Enter to PID {ProcessId}: {Error}",
                    process.Id, new Win32Exception(error).Message);
                return false;
            }

            return true;
        }
        finally
        {
            if (attached)
            {
                FreeConsole();
            }

            if (ctrlHandlerAdded)
            {
                SetConsoleCtrlHandler(IntPtr.Zero, add: false);
            }

            ConsoleGate.Release();
        }
    }

    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static InputRecord CreateKey(ushort virtualKey, char character, bool keyDown) => new()
    {
        EventType = KeyEvent,
        KeyEvent = new KeyEventRecord
        {
            KeyDown = keyDown,
            RepeatCount = 1,
            VirtualKeyCode = virtualKey,
            UnicodeChar = character
        }
    };

    private sealed class GateReleaser : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                ConsoleGate.Release();
            }
        }
    }

    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode, Size = 20)]
    private struct InputRecord
    {
        [FieldOffset(0)] public short EventType;
        [FieldOffset(4)] public KeyEventRecord KeyEvent;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct KeyEventRecord
    {
        [MarshalAs(UnmanagedType.Bool)] public bool KeyDown;
        public ushort RepeatCount;
        public ushort VirtualKeyCode;
        public ushort VirtualScanCode;
        public char UnicodeChar;
        public uint ControlKeyState;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, bool add);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "WriteConsoleInputW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteConsoleInput(
        SafeFileHandle consoleInput,
        InputRecord[] buffer,
        uint length,
        out uint eventsWritten);
}
