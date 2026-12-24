using System.Runtime.InteropServices;
using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Platform.Windows;

public sealed class WindowsPcActivity : IPcActivity
{
    private const int QuietMs = 5000;
    private long _checked = -SlowCheckMs;
    private volatile bool _suitable;

    /// <summary>The battery and the full screen change rarely and cost more to ask.</summary>
    private const int SlowCheckMs = 2000;

    public bool IsFree
    {
        get
        {
            var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
            if (!GetLastInputInfo(ref input) || unchecked((uint)Environment.TickCount - input.Time) < QuietMs) return false;
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _checked) < SlowCheckMs) return _suitable;
            _suitable = !IsOnBattery() && !IsScreenTaken();
            Interlocked.Exchange(ref _checked, now);
            return _suitable;
        }
    }

    /// <summary>Unplugged, or saving energy.</summary>
    private static bool IsOnBattery() => GetSystemPowerStatus(out var power) && (power.Mains == 0 || power.Saver == 1);

    /// <summary>Full-screen application (2), full-screen game (3) or presentation (4).</summary>
    private static bool IsScreenTaken() => SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Power
    {
        public byte Mains;
        public byte BatteryFlag;
        public byte BatteryPercent;
        public byte Saver;
        public uint SecondsLeft;
        public uint SecondsFull;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInput input);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out Power power);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHQueryUserNotificationState(out int state);
}
