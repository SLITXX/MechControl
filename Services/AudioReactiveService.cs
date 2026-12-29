using System;
using NAudio.Dsp;
using NAudio.Wave;

namespace MechControl.Services;

/// <summary>
/// 系统音频回环采集：给“音乐律动”灯效提供 0–1 音量与 12 段频谱。
/// 只读默认播放设备的混音，不录音、不写文件。
/// </summary>
public sealed class AudioReactiveService : IDisposable
{
    private const int FftSize = 2048;
    private const int FftPower = 11;
    private const int SpectrumBands = 12;
    private const double MinHz = 40.0;
    private const double MaxHz = 16000.0;

    private readonly object _gate = new();
    private readonly float[] _spectrum = new float[SpectrumBands];
    private readonly Complex[] _fft = new Complex[FftSize];
    private WasapiLoopbackCapture? _capture;
    private double _level;
    private bool _disposed;

    public bool IsRunning { get; private set; }

    public string LastError { get; private set; } = string.Empty;

    public double Level
    {
        get
        {
            lock (_gate)
            {
                return _level;
            }
        }
    }

    /// <summary>12 段对数频谱，索引 0 低频、11 高频。</summary>
    public float[] GetSpectrum()
    {
        lock (_gate)
        {
            return (float[])_spectrum.Clone();
        }
    }

    /// <summary>无分配拷贝到调用方缓冲区；长度不足时补 0。</summary>
    public void CopySpectrum(float[] target)
    {
        lock (_gate)
        {
            int count = Math.Min(target.Length, _spectrum.Length);
            Array.Copy(_spectrum, target, count);
            for (int i = count; i < target.Length; i++)
            {
                target[i] = 0;
            }
        }
    }

    public void Start()
    {
        if (_disposed || IsRunning)
        {
            return;
        }

        try
        {
            var capture = new WasapiLoopbackCapture();
            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            capture.StartRecording();
            _capture = capture;
            IsRunning = true;
            LastError = string.Empty;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Cleanup();
        }
    }

    public void Stop()
    {
        Cleanup();
        lock (_gate)
        {
            _level = 0;
            Array.Clear(_spectrum);
        }
    }

    private void Cleanup()
    {
        WasapiLoopbackCapture? capture = _capture;
        _capture = null;
        IsRunning = false;
        if (capture is null)
        {
            return;
        }

        try
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            capture.StopRecording();
            capture.Dispose();
        }
        catch
        {
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            LastError = e.Exception.Message;
        }

        IsRunning = false;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        WaveFormat? format = _capture?.WaveFormat;
        if (format is null || e.BytesRecorded <= 0)
        {
            return;
        }

        int channels = Math.Max(1, format.Channels);
        int bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        int frameBytes = channels * bytesPerSample;
        int frameCount = e.BytesRecorded / frameBytes;
        if (frameCount <= 0)
        {
            return;
        }

        int frames = Math.Min(frameCount, FftSize);
        double sum = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            double mono = ReadMonoSample(e.Buffer, frame * frameBytes, format, channels, bytesPerSample);
            sum += mono * mono;
            double window = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * frame / (FftSize - 1)));
            _fft[frame].X = (float)(mono * window);
            _fft[frame].Y = 0;
        }

        for (int frame = frames; frame < FftSize; frame++)
        {
            _fft[frame].X = 0;
            _fft[frame].Y = 0;
        }

        double rms = Math.Sqrt(sum / frames);
        double targetLevel = Math.Clamp(Math.Pow(rms * 7.0, 0.62), 0.0, 1.0);

        FastFourierTransform.FFT(true, FftPower, _fft);

        double sampleRate = format.SampleRate > 0 ? format.SampleRate : 48000;
        int maxBin = Math.Min(FftSize / 2 - 1, FftSize - 1);
        for (int band = 0; band < SpectrumBands; band++)
        {
            double lowHz = MinHz * Math.Pow(MaxHz / MinHz, band / (double)SpectrumBands);
            double highHz = MinHz * Math.Pow(MaxHz / MinHz, (band + 1) / (double)SpectrumBands);
            int lowBin = Math.Clamp((int)Math.Floor(lowHz / (sampleRate / 2.0) * maxBin), 1, maxBin);
            int highBin = Math.Clamp((int)Math.Ceiling(highHz / (sampleRate / 2.0) * maxBin), lowBin, maxBin);

            double peak = 0;
            for (int bin = lowBin; bin <= highBin; bin++)
            {
                double magnitude = Math.Sqrt(
                    _fft[bin].X * _fft[bin].X + _fft[bin].Y * _fft[bin].Y);
                peak = Math.Max(peak, magnitude);
            }

            // NAudio 的 FFT 输出幅度远小于原始采样幅度，这里按实测压缩；
            // 0.0045 左右对应正常播放音量，压到 0.5–0.9 可见区间。
            double target = Math.Clamp(Math.Pow(peak * 90.0, 0.6), 0.0, 1.0);
            lock (_gate)
            {
                float old = _spectrum[band];
                _spectrum[band] = (float)(target > old
                    ? old * 0.32 + target * 0.68
                    : old * 0.88 + target * 0.12);
            }
        }

        lock (_gate)
        {
            _level = targetLevel > _level
                ? _level * 0.35 + targetLevel * 0.65
                : _level * 0.92 + targetLevel * 0.08;
        }
    }

    private static double ReadMonoSample(
        byte[] buffer, int offset, WaveFormat format, int channels, int bytesPerSample)
    {
        double sum = 0;
        for (int channel = 0; channel < channels; channel++)
        {
            int pos = offset + channel * bytesPerSample;
            if (pos + bytesPerSample > buffer.Length)
            {
                break;
            }

            if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
            {
                sum += BitConverter.ToSingle(buffer, pos);
            }
            else if (format.BitsPerSample == 16)
            {
                sum += BitConverter.ToInt16(buffer, pos) / 32768.0;
            }
            else if (format.BitsPerSample == 32)
            {
                sum += BitConverter.ToInt32(buffer, pos) / 2147483648.0;
            }
        }

        return channels > 0 ? sum / channels : 0;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
