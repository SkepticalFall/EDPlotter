using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace EDPlotter.Services;

public sealed class AutoJumpAutomation : IDisposable
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventScanCode = 0x0008;
    private const uint MapVirtualKeyToScanCode = 0;
    private const int ShowWindowRestore = 9;
    private readonly CancellationTokenSource _lifetime = new();
    private int _autoHonkEnabled = 1;
    private int _autoMapEnabled = 1;
    private int _autoHonkVirtualKey = 0x43;
    private int _autoMapVirtualKey = 0x4D;
    private bool _disposed;

    public event EventHandler<string>? StatusUpdated;

    public bool AutoHonkEnabled
    {
        get => Volatile.Read(ref _autoHonkEnabled) == 1;
        set => Volatile.Write(ref _autoHonkEnabled, value ? 1 : 0);
    }

    public bool AutoMapEnabled
    {
        get => Volatile.Read(ref _autoMapEnabled) == 1;
        set => Volatile.Write(ref _autoMapEnabled, value ? 1 : 0);
    }

    public ushort AutoHonkVirtualKey
    {
        get => (ushort)Volatile.Read(ref _autoHonkVirtualKey);
        set => Volatile.Write(ref _autoHonkVirtualKey, value);
    }

    public ushort AutoMapVirtualKey
    {
        get => (ushort)Volatile.Read(ref _autoMapVirtualKey);
        set => Volatile.Write(ref _autoMapVirtualKey, value);
    }

    public string Status => $"Ready. Auto Honk {(AutoHonkEnabled ? $"on ({KeyInterop.KeyFromVirtualKey(AutoHonkVirtualKey)})" : "off")}; Auto Map {(AutoMapEnabled ? $"on ({KeyInterop.KeyFromVirtualKey(AutoMapVirtualKey)})" : "off")}.";

    public void TriggerJump()
    {
        if (_disposed || (!AutoHonkEnabled && !AutoMapEnabled))
        {
            return;
        }

        var honkRequested = AutoHonkEnabled;
        var mapRequested = AutoMapEnabled;
        var honkVirtualKey = AutoHonkVirtualKey;
        var mapVirtualKey = AutoMapVirtualKey;
        _ = Task.Run(async () =>
        {
            var token = _lifetime.Token;
            var honkHeld = false;
            try
            {
                StatusUpdated?.Invoke(this, "Jump detected. Automation starts in 4 seconds.");
                await Task.Delay(TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
                if (honkRequested && AutoHonkEnabled)
                {
                    if (!FocusEliteWindow())
                    {
                        StatusUpdated?.Invoke(this, "Auto Honk skipped because the Elite Dangerous window was not available.");
                        return;
                    }

                    if (!AutoHonkEnabled)
                    {
                        return;
                    }

                    if (!SendKey(honkVirtualKey, keyUp: false))
                    {
                        StatusUpdated?.Invoke(this, $"Auto Honk failed: Windows did not accept the {KeyInterop.KeyFromVirtualKey(honkVirtualKey)} key input.");
                        return;
                    }

                    honkHeld = true;
                    StatusUpdated?.Invoke(this, $"Auto Honk active. Holding {KeyInterop.KeyFromVirtualKey(honkVirtualKey)} for 6.5 seconds.");
                    await Task.Delay(TimeSpan.FromSeconds(6.5), token).ConfigureAwait(false);
                    SendKey(honkVirtualKey, keyUp: true);
                    honkHeld = false;
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }

                if (mapRequested && AutoMapEnabled)
                {
                    if (!FocusEliteWindow())
                    {
                        StatusUpdated?.Invoke(this, "Auto Map skipped because the Elite Dangerous window was not available.");
                        return;
                    }

                    if (!AutoMapEnabled)
                    {
                        return;
                    }

                    if (!SendKey(mapVirtualKey, keyUp: false))
                    {
                        StatusUpdated?.Invoke(this, $"Auto Map failed: Windows did not accept the {KeyInterop.KeyFromVirtualKey(mapVirtualKey)} key input.");
                        return;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
                    SendKey(mapVirtualKey, keyUp: true);
                }

                StatusUpdated?.Invoke(this, "Jump automation completed.");
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (honkHeld)
                {
                    SendKey(honkVirtualKey, keyUp: true);
                }
            }
        });
    }

    private static bool SendKey(ushort virtualKey, bool keyUp)
    {
        var scanCode = MapVirtualKey(virtualKey, MapVirtualKeyToScanCode);
        if (scanCode == 0)
        {
            return false;
        }

        var input = new Input
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = 0,
                    ScanCode = (ushort)scanCode,
                    Flags = KeyEventScanCode | (keyUp ? KeyEventKeyUp : 0),
                    Time = 0,
                    ExtraInfo = IntPtr.Zero
                }
            }
        };

        return SendInput(1, [input], Marshal.SizeOf<Input>()) == 1;
    }

    private static bool FocusEliteWindow()
    {
        try
        {
            using var process = Process.GetProcessesByName("EliteDangerous64")
                .FirstOrDefault(candidate => !candidate.HasExited);
            if (process is null)
            {
                return false;
            }

            IntPtr window = IntPtr.Zero;
            var processId = (uint)process.Id;
            EnumWindows((candidate, _) =>
            {
                GetWindowThreadProcessId(candidate, out var candidateProcessId);
                if (candidateProcessId == processId && IsWindowVisible(candidate) && GetWindow(candidate, 4) == IntPtr.Zero)
                {
                    window = candidate;
                    return false;
                }

                return true;
            }, IntPtr.Zero);
            if (window == IntPtr.Zero)
            {
                return false;
            }

            if (IsIconic(window))
            {
                ShowWindow(window, ShowWindowRestore);
            }

            var currentThread = GetCurrentThreadId();
            var foreground = GetForegroundWindow();
            var foregroundThread = foreground == IntPtr.Zero ? 0u : GetWindowThreadProcessId(foreground, out _);
            var targetThread = GetWindowThreadProcessId(window, out _);
            var attachedForeground = foregroundThread != 0 && foregroundThread != currentThread && AttachThreadInput(currentThread, foregroundThread, true);
            var attachedTarget = targetThread != 0 && targetThread != currentThread && AttachThreadInput(currentThread, targetThread, true);
            try
            {
                BringWindowToTop(window);
                SetForegroundWindow(window);
                SetFocus(window);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(currentThread, targetThread, false);
                if (attachedForeground) AttachThreadInput(currentThread, foregroundThread, false);
            }

            Thread.Sleep(250);
            return GetForegroundWindow() == window;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, [In] Input[] inputs, int inputSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachInput);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
