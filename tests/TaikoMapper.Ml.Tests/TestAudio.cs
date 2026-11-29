namespace TaikoMapper.Ml.Tests;

/// <summary>Synthetic songs for tests that need real audio files.</summary>
internal static class TestAudio
{
    public const int SampleRate = 44_100;

    /// <summary>Short decaying noise bursts on every beat — a broadband transient the onset detector picks up.</summary>
    public static float[] ClickTrack(double bpm, double offsetMs, double seconds)
    {
        var signal = new float[(int)(seconds * SampleRate)];
        var rng = new Random(1234);
        var period = 60.0 / bpm * SampleRate;
        var burst = (int)(0.010 * SampleRate);
        var decay = 0.002 * SampleRate;

        for (var pos = offsetMs / 1000.0 * SampleRate; pos < signal.Length; pos += period)
        {
            var start = (int)Math.Round(pos);
            for (var j = 0; j < burst && start + j < signal.Length; j++)
                signal[start + j] += (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Exp(-j / decay) * 0.8);
        }
        return signal;
    }

    /// <summary>Writes 16-bit mono PCM WAV.</summary>
    public static void WriteWav(string path, float[] samples)
    {
        using var writer = new BinaryWriter(File.Create(path));
        var dataBytes = samples.Length * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1); // PCM
        writer.Write((short)1); // mono
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        foreach (var sample in samples)
            writer.Write((short)Math.Clamp(sample * 32767f, -32768f, 32767f));
    }
}
