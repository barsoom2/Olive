using System.Runtime.InteropServices;

namespace Olive;

public enum TypewriterSound { Clack, Bell, Ratchet, Suck }

/// <summary>
/// Plays the noises of a typewriter. They are synthesised, and each voice has its own open output
/// so that sounds overlap instead of cutting one another short.
/// </summary>
public sealed class TypewriterSounds : IDisposable
{
    public const int LongestRatchetMs = 640, RatchetToothMs = 16;
    const int Rate = 44100;
    const uint WaveMapper = 0xFFFFFFFF, InQueue = 0x10;
    static readonly int HeaderSize = Marshal.SizeOf<WaveHeader>();

    sealed record Voice(IntPtr Device, IntPtr Header, IntPtr Data, int Bytes);

    readonly object _lock = new();
    readonly Dictionary<TypewriterSound, List<Voice>> _voices = [];
    int _next;
    bool _opening, _disposed;
    long _retryAt;

    public TypewriterSounds() => OpenInBackground();

    /// <summary>
    /// Starts a sound and returns at once. False if there is nothing to play it on.
    /// A length in milliseconds cuts the sound short.
    /// </summary>
    public bool Play(TypewriterSound sound, int milliseconds = int.MaxValue)
    {
        // Never make typing wait for the audio devices to open.
        if (!Monitor.TryEnter(_lock)) return false;
        try
        {
            if (!_voices.TryGetValue(sound, out var voices))
            {
                OpenInBackground();
                return false;
            }
            Voice voice = voices[_next++ % voices.Count];
            if (IsPlaying(voice)) return true;   // that many are already sounding
            int bytes = (int)Math.Min(voice.Bytes, (long)milliseconds * Rate / 1000 * 2);
            Marshal.WriteInt32(voice.Header, FieldOffset(nameof(WaveHeader.Length)), bytes);
            if (waveOutWrite(voice.Device, voice.Header, HeaderSize) == 0) return true;
            CloseAll();   // e.g. headphones unplugged; reopened on a later keystroke
            return false;
        }
        finally { Monitor.Exit(_lock); }
    }

    static bool IsPlaying(Voice voice) =>
        ((uint)Marshal.ReadInt32(voice.Header, FieldOffset(nameof(WaveHeader.Flags))) & InQueue) != 0;

    static int FieldOffset(string field) => (int)Marshal.OffsetOf<WaveHeader>(field);

    void OpenInBackground()
    {
        if (_opening || _disposed || _voices.Count > 0 || Environment.TickCount64 < _retryAt) return;
        _opening = true;
        _retryAt = Environment.TickCount64 + 2000;
        Task.Run(() =>
        {
            // Each voice is usable as soon as it is open, clacks first.
            for (int i = 0; i < 6; i++) Add(TypewriterSound.Clack, Clack(i));
            for (int i = 0; i < 2; i++) Add(TypewriterSound.Bell, Bell());
            for (int i = 0; i < 2; i++) Add(TypewriterSound.Ratchet, Ratchet());
            Add(TypewriterSound.Suck, Suck());
            lock (_lock) _opening = false;
        });
    }

    void Add(TypewriterSound sound, short[] samples)
    {
        if (Open(samples) is not { } voice) return;
        lock (_lock)
        {
            if (_disposed)
            {
                Close(voice);
                return;
            }
            if (!_voices.TryGetValue(sound, out var voices)) _voices[sound] = voices = [];
            voices.Add(voice);
        }
    }

    static Voice? Open(short[] samples)
    {
        var format = new WaveFormat
        {
            Tag = 1, Channels = 1, Rate = Rate, BytesPerSecond = Rate * 2, BlockAlign = 2, Bits = 16
        };
        if (waveOutOpen(out IntPtr device, WaveMapper, ref format, 0, 0, 0) != 0) return null;
        IntPtr data = Marshal.AllocHGlobal(samples.Length * 2);
        Marshal.Copy(samples, 0, data, samples.Length);
        IntPtr header = Marshal.AllocHGlobal(HeaderSize);
        Marshal.StructureToPtr(new WaveHeader { Data = data, Length = (uint)samples.Length * 2 }, header, false);
        var voice = new Voice(device, header, data, samples.Length * 2);
        if (waveOutPrepareHeader(device, header, HeaderSize) == 0) return voice;
        Close(voice);
        return null;
    }

    /// <summary>
    /// A brief "shh" of paper, then type striking it: a short chord of low and high notes
    /// under a burst of white noise.
    /// </summary>
    public static short[] Clack(int variant)
    {
        var random = new Random(1000 + variant);
        double pitch = 1.07 + 0.10 * random.NextDouble();
        const double strikeAt = 0.024;
        double n1 = 0, n2 = 0;
        return Render(0.075, 0.6, t =>
        {
            double n0 = random.NextDouble() * 2 - 1;
            double hiss = n0 - n1;                  // high frequencies only
            double snap = n0 - 2 * n1 + n2;         // higher still
            (n1, n2) = (n0, n1);

            if (t < strikeAt) return 0.16 * hiss * Math.Pow(Math.Sin(Math.PI * t / strikeAt), 2);
            t -= strikeAt;
            // Flat and dry: full level at once, held briefly, then stopped dead. Notes that swell
            // in or ring on make it sound rounded, so they start at their peak and die quickly.
            double slap = t < 0.009 ? 1 : Math.Exp(-(t - 0.009) / 0.0025);
            double Note(double hz, double decay) =>
                Math.Cos(2 * Math.PI * hz * pitch * t) * Math.Exp(-t / decay);
            return 0.35 * snap * Math.Exp(-t / 0.0010)       // the hard edge
                 + 0.60 * n0 * slap                          // white noise
                 + 0.30 * Note(620, 0.0030)                  // low notes
                 + 0.28 * Note(930, 0.0028)
                 + 0.38 * Note(3720, 0.0026)                 // high notes
                 + 0.34 * Note(6200, 0.0022)
                 + 0.22 * Note(9300, 0.0018);
        });
    }

    /// <summary>The margin bell: a small struck bell whose upper partials die away first.</summary>
    public static short[] Bell() => Render(2.0, 0.5, t =>
        1.00 * Ring(t, 2490, 0.50) + 0.35 * Ring(t, 2497, 0.45)   // the pair shimmers slightly
      + 0.45 * Ring(t, 5230, 0.22) + 0.25 * Ring(t, 8310, 0.09)
      + 0.20 * Ring(t, 12100, 0.02));

    /// <summary>The carriage running back: one tiny high click per tooth of the ratchet.</summary>
    public static short[] Ratchet()
    {
        var random = new Random(7);
        int tooth = -1;
        double pitch = 1, level = 1, previous = 0;
        return Render(LongestRatchetMs / 1000.0, 0.4, t =>
        {
            int current = (int)(t * 1000 / RatchetToothMs);
            if (current != tooth)
            {
                tooth = current;
                pitch = 0.96 + 0.08 * random.NextDouble();
                level = 0.8 + 0.2 * random.NextDouble();
            }
            t -= tooth * RatchetToothMs / 1000.0;
            double noise = random.NextDouble() * 2 - 1, hiss = noise - previous;
            previous = noise;
            return level * (0.45 * hiss * Math.Exp(-t / 0.0008)
                          + 0.80 * Ring(t, 4700 * pitch, 0.0022)
                          + 0.45 * Ring(t, 7100 * pitch, 0.0016));
        });
    }

    /// <summary>
    /// A file being sucked into the disk: a rush of air that swells and rises in pitch as the
    /// gap narrows, is cut off sharply, and ends in a small soft pop.
    /// </summary>
    public static short[] Suck()
    {
        const double shutAt = 0.26;
        var random = new Random(11);
        double low = 0, band = 0;   // state of a resonant filter that is swept upwards
        return Render(0.33, 0.35, t =>
        {
            double progress = Math.Min(1, t / shutAt);
            double centre = 420 * Math.Pow(6.5, progress);
            double f = 2 * Math.Sin(Math.PI * centre / Rate);
            low += f * band;
            band += f * (random.NextDouble() * 2 - 1 - low - 0.30 * band);

            double swell = progress * progress * Math.Clamp((shutAt - t) / 0.008, 0, 1);
            double pop = t < shutAt ? 0 : 0.9 * Ring(t - shutAt, 210, 0.014);
            return band * swell + pop;
        });
    }

    static double Ring(double t, double hz, double decay) =>
        Math.Sin(2 * Math.PI * hz * t) * Math.Exp(-t / decay);

    static short[] Render(double seconds, double volume, Func<double, double> sampleAt)
    {
        var wave = new double[(int)(Rate * seconds)];
        for (int i = 0; i < wave.Length; i++)
            wave[i] = sampleAt((double)i / Rate) * Math.Min(1, (wave.Length - i) / 200.0);
        double peak = wave.Max(Math.Abs);
        return [.. wave.Select(v => (short)(v / peak * volume * short.MaxValue))];
    }

    static void Close(Voice voice)
    {
        waveOutReset(voice.Device);
        waveOutUnprepareHeader(voice.Device, voice.Header, HeaderSize);
        waveOutClose(voice.Device);
        Marshal.FreeHGlobal(voice.Header);
        Marshal.FreeHGlobal(voice.Data);
    }

    void CloseAll()
    {
        foreach (Voice voice in _voices.Values.SelectMany(v => v)) Close(voice);
        _voices.Clear();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            // Saving on the way out: let the file finish going in. The window has already gone.
            if (_voices.TryGetValue(TypewriterSound.Suck, out var saving))
                for (int i = 0; i < 40 && saving.Any(IsPlaying); i++) Thread.Sleep(10);
            CloseAll();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct WaveFormat
    {
        public ushort Tag, Channels;
        public uint Rate, BytesPerSecond;
        public ushort BlockAlign, Bits, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WaveHeader
    {
        public IntPtr Data;
        public uint Length, BytesRecorded;
        public IntPtr User;
        public uint Flags, Loops;
        public IntPtr Next, Reserved;
    }

    [DllImport("winmm.dll")]
    static extern int waveOutOpen(out IntPtr device, uint id, ref WaveFormat format, nint callback, nint instance, uint flags);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr device, IntPtr header, int size);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr device);
}
