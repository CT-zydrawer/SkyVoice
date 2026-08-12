using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace SkyVoice.Core.Audio;

/// <summary>音频设备枚举（MME 索引体系，与 WaveInEvent/WaveOutEvent 一致）。</summary>
public static class AudioDeviceUtil
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct WaveOutCaps
    {
        public ushort WMid;
        public ushort WPid;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string ProductName;
        public uint Formats;
        public ushort Channels;
        public ushort Reserved1;
        public uint Support;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Ansi)]
    private static extern int waveOutGetDevCaps(IntPtr deviceId, ref WaveOutCaps caps, uint size);

    public static IReadOnlyList<string> GetInputDevices()
    {
        var result = new List<string>();
        try
        {
            int count = WaveInEvent.DeviceCount;
            for (int i = 0; i < count; i++)
            {
                result.Add(WaveInEvent.GetCapabilities(i).ProductName);
            }
        }
        catch (Exception)
        {
            // 无可用设备
        }

        return result;
    }

    public static IReadOnlyList<string> GetOutputDevices()
    {
        var result = new List<string>();
        try
        {
            uint count = waveOutGetNumDevs();
            for (uint i = 0; i < count; i++)
            {
                var caps = new WaveOutCaps();
                waveOutGetDevCaps(new IntPtr(i), ref caps, (uint)Marshal.SizeOf<WaveOutCaps>());
                result.Add(caps.ProductName);
            }
        }
        catch (Exception)
        {
            // 无可用设备
        }

        return result;
    }

    public static int ResolveInputIndex(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return 0;
        }

        IReadOnlyList<string> devices = GetInputDevices();
        int index = devices.ToList().IndexOf(name);
        return index < 0 ? 0 : index;
    }

    public static int ResolveOutputIndex(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return 0;
        }

        IReadOnlyList<string> devices = GetOutputDevices();
        int index = devices.ToList().IndexOf(name);
        return index < 0 ? 0 : index;
    }
}
