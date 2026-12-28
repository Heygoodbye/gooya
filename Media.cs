using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Gooya;

/// <summary>The audio track of a video or audio file as 16 kHz mono, read piece by piece.
/// Uses ffmpeg when it is installed (every format), otherwise Windows Media Foundation (mp4, mov, mp3, wav, ...).</summary>
public sealed class Media : IDisposable
{
    public const int Rate = 16000;
    private Process? _ffmpeg;
    private MediaFoundationReader? _reader;
    private ISampleProvider? _samples;
    private readonly StringBuilder _errors = new();

    public double Seconds { get; private set; }   // total length; 0 when unknown

    public Media(string path)
    {
        var ffmpeg = Find("ffmpeg.exe");
        if (ffmpeg != null) StartFfmpeg(ffmpeg, path);
        else StartWindows(path);
    }

    private static string? Find(string exe) =>
        new[] { AppContext.BaseDirectory }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            .Select(dir => Path.Combine(dir.Trim('"'), exe))
            .FirstOrDefault(File.Exists);

    private void StartFfmpeg(string ffmpeg, string path)
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-hide_banner", "-nostats", "-nostdin", "-i", path, "-vn", "-ac", "1", "-ar", "16000", "-f", "f32le", "pipe:1" })
            info.ArgumentList.Add(a);
        _ffmpeg = Process.Start(info)!;
        _ffmpeg.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            var m = Regex.Match(e.Data, @"Duration: (\d+):(\d+):(\d+(\.\d+)?)");
            if (m.Success && Seconds == 0)
                Seconds = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60
                          + double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
            lock (_errors) _errors.AppendLine(e.Data);
        };
        _ffmpeg.BeginErrorReadLine();
    }

    private void StartWindows(string path)
    {
        _reader = new MediaFoundationReader(path);
        Seconds = _reader.TotalTime.TotalSeconds;
        ISampleProvider source = _reader.ToSampleProvider();
        if (source.WaveFormat.Channels > 1) source = new Downmix(source);
        _samples = new WdlResamplingSampleProvider(source, Rate);
    }

    /// <summary>One second at a time.</summary>
    public IEnumerable<float[]> Chunks()
    {
        if (_ffmpeg != null)
        {
            var output = _ffmpeg.StandardOutput.BaseStream;
            var bytes = new byte[Rate * sizeof(float)];
            long total = 0;
            while (true)
            {
                int n = output.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
                if (n < sizeof(float)) break;
                var pcm = new float[n / sizeof(float)];
                Buffer.BlockCopy(bytes, 0, pcm, 0, pcm.Length * sizeof(float));
                total += pcm.Length;
                yield return pcm;
            }
            _ffmpeg.WaitForExit();
            if (_ffmpeg.ExitCode != 0 && total == 0)
                lock (_errors) throw new InvalidDataException("این فایل صدا ندارد یا خوانده نشد.\n" + _errors.ToString().Trim().Split('\n').Last());
        }
        else
        {
            var buffer = new float[Rate];
            for (int n; (n = _samples!.Read(buffer, 0, buffer.Length)) > 0;)
                yield return buffer.AsSpan(0, n).ToArray();
        }
    }

    public void Dispose()
    {
        if (_ffmpeg != null)
        {
            try { if (!_ffmpeg.HasExited) _ffmpeg.Kill(); }
            catch (InvalidOperationException) { }
            _ffmpeg.Dispose();
        }
        _reader?.Dispose();
    }

    private sealed class Downmix : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private float[] _buffer = Array.Empty<float>();
        public Downmix(ISampleProvider source)
        {
            _source = source;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }
        public WaveFormat WaveFormat { get; }
        public int Read(float[] buffer, int offset, int count)
        {
            int channels = _source.WaveFormat.Channels;
            if (_buffer.Length < count * channels) _buffer = new float[count * channels];
            int frames = _source.Read(_buffer, 0, count * channels) / channels;
            for (int f = 0; f < frames; f++)
            {
                float sum = 0;
                for (int c = 0; c < channels; c++) sum += _buffer[f * channels + c];
                buffer[offset + f] = sum / channels;
            }
            return frames;
        }
    }
}
