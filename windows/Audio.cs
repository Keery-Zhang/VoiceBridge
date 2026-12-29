using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LiveCaptions;

enum CaptureMode { AllPlayback, Everything, OneMicrophone, AllMicrophones, OneApplication, AllApplications, OneTab, AllBrowsers }

sealed record Choice(string Id, string Label, uint? ProcessId = null)
{
    public override string ToString() => Label;
}

sealed class AudioCapture : IAsyncDisposable
{
    public const int SampleRate = 16000;
    private static readonly HashSet<string> BrowserNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "waterfox", "librewolf",
        "chromium", "arc", "browser", "zen"
    };
    private sealed class ActiveInput(WasapiRecorder recorder, ISampleProvider samples, MMDevice? device)
    {
        public WasapiRecorder Recorder { get; } = recorder;
        public ISampleProvider Samples { get; } = samples;
        public MMDevice? Device { get; } = device;
        public volatile bool Stopped;
    }
    private sealed record Source(string Id, string? DeviceId, bool Render, uint? ProcessId);
    private readonly Dictionary<string, ActiveInput> inputs = [];
    private readonly Dictionary<string, DateTime> retryAfter = [];
    private readonly Segmenter segmenter = new();
    private readonly object gate = new();
    private readonly float[] mix = new float[SampleRate / 20];
    private readonly float[] scratch = new float[SampleRate / 20];
    private PeriodicTimer? timer;
    private Task? pump;

    public uint InputCount { get { lock (gate) return (uint)inputs.Count; } }
    public int FailedCount { get; private set; }
    public List<string> Failures { get; } = [];
    public event Action<CapturedAudio>? AudioReady;
    public event Action<CaptionPreview> PreviewReady
    {
        add => segmenter.PreviewReady += value;
        remove => segmenter.PreviewReady -= value;
    }

    public static Choice[] Choices(CaptureMode mode)
    {
        using var devices = new MMDeviceEnumerator();
        if (mode == CaptureMode.OneMicrophone)
        {
            return Devices(devices, DataFlow.Capture).Select(device =>
            {
                using (device) return new Choice(device.ID, device.FriendlyName);
            }).ToArray();
        }
        if (mode != CaptureMode.OneApplication) return [];
        return ProcessSources(devices)
            .Where(item => !BrowserNames.Contains(item.Name))
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new Choice(group.Key, group.Key + ".exe", group.First().Pid))
            .ToArray();
    }

    private static IEnumerable<MMDevice> Devices(MMDeviceEnumerator devices, DataFlow direction)
    {
        return devices.EnumerateAudioEndPoints(direction, DeviceState.Active);
    }

    private static List<(uint Pid, string Name)> ProcessSources(MMDeviceEnumerator devices)
    {
        var result = new List<(uint, string)>();
        var seen = new HashSet<uint>();
        foreach (var device in Devices(devices, DataFlow.Render))
        {
            using (device)
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var index = 0; index < sessions.Count; index++)
                    {
                        using var session = sessions[index];
                        uint pid = session.GetProcessID;
                        if (pid == 0 || pid == Environment.ProcessId || !seen.Add(pid)) continue;
                        try
                        {
                            using var process = Process.GetProcessById((int)pid);
                            result.Add((pid, process.ProcessName));
                        }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                    }
                }
                catch (COMException) { }
            }
        }
        return result;
    }

    private static List<Source> CurrentSources(MMDeviceEnumerator devices, CaptureMode mode, string? selection)
    {
        var result = new List<Source>();
        if (mode is CaptureMode.Everything or CaptureMode.OneMicrophone or CaptureMode.AllMicrophones)
            AddDevices(devices, DataFlow.Capture, mode == CaptureMode.OneMicrophone ? selection : null, result);
        if (mode is CaptureMode.AllPlayback or CaptureMode.Everything)
            AddDevices(devices, DataFlow.Render, null, result);
        if (mode is CaptureMode.OneApplication or CaptureMode.AllApplications or CaptureMode.AllBrowsers)
        {
            foreach (var (pid, name) in ProcessSources(devices))
            {
                bool browser = BrowserNames.Contains(name);
                if (mode == CaptureMode.AllBrowsers ? !browser : browser) continue;
                if (mode == CaptureMode.OneApplication && !name.Equals(selection, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(new Source("p:" + pid, null, true, pid));
            }
        }
        return result;
    }

    private static void AddDevices(MMDeviceEnumerator devices, DataFlow flow, string? selection, List<Source> result)
    {
        foreach (var device in Devices(devices, flow))
        {
            using (device)
            {
                if (selection is null || device.ID == selection)
                    result.Add(new Source("d:" + device.ID, device.ID, flow == DataFlow.Render, null));
            }
        }
    }

    public async Task RefreshAsync(CaptureMode mode, string? selection, CancellationToken cancel)
    {
        using var devices = new MMDeviceEnumerator();
        var sources = CurrentSources(devices, mode, selection);
        var desired = sources.Select(source => source.Id).ToHashSet();
        foreach (var key in inputs.Keys.Where(key => !desired.Contains(key) || inputs[key].Stopped).ToArray())
            await RemoveAsync(key);
        FailedCount = 0;
        Failures.Clear();
        foreach (var source in sources)
        {
            cancel.ThrowIfCancellationRequested();
            if (inputs.ContainsKey(source.Id)) continue;
            if (retryAfter.TryGetValue(source.Id, out var nextTry) && nextTry > DateTime.UtcNow)
            {
                FailedCount++;
                continue;
            }
            try
            {
                await AddAsync(devices, source);
                retryAfter.Remove(source.Id);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException
                or NotSupportedException or ArgumentException)
            {
                retryAfter[source.Id] = DateTime.UtcNow.AddSeconds(4);
                FailedCount++;
                Failures.Add($"{(source.Render ? "render" : "capture")}: 0x{error.HResult:X8} {error.Message}");
            }
        }
        if (timer is null)
        {
            timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            pump = Task.Run(PumpAsync);
        }
    }

    private async Task AddAsync(MMDeviceEnumerator devices, Source source)
    {
        MMDevice? device = null;
        WasapiRecorder? recorder = null;
        try
        {
            var builder = new WasapiRecorderBuilder();
            if (source.ProcessId is uint pid)
                recorder = await builder.WithProcessLoopback(pid, ProcessLoopbackMode.IncludeTargetProcessTree).BuildAsync();
            else
            {
                device = devices.GetDevice(source.DeviceId!);
                builder.WithDevice(device);
                if (source.Render) builder.WithLoopbackCapture();
                recorder = builder.Build();
            }
            var buffer = new BufferedWaveProvider(recorder.WaveFormat, TimeSpan.FromSeconds(1))
            {
                DiscardOnBufferOverflow = true,
                ReadFully = false
            };
            ISampleProvider samples = buffer.ToSampleProvider();
            if (samples.WaveFormat.Channels != 1) samples = new MonoProvider(samples);
            if (samples.WaveFormat.SampleRate != SampleRate)
                samples = new WdlResamplingSampleProvider(samples, SampleRate);
            var active = new ActiveInput(recorder, samples, device);
            recorder.DataAvailable += (data, _, _, _) => buffer.AddSamples(data);
            recorder.RecordingStopped += (_, _) => active.Stopped = true;
            recorder.StartRecording();
            lock (gate) inputs.Add(source.Id, active);
        }
        catch
        {
            if (recorder is not null) await recorder.DisposeAsync();
            device?.Dispose();
            throw;
        }
    }

    private async Task RemoveAsync(string key)
    {
        ActiveInput? input;
        lock (gate) inputs.Remove(key, out input);
        if (input is null) return;
        await input.Recorder.DisposeAsync();
        input.Device?.Dispose();
    }

    private async Task PumpAsync()
    {
        while (await timer!.WaitForNextTickAsync())
        {
            Array.Clear(mix);
            int audible = 0;
            lock (gate)
            {
                foreach (var input in inputs.Values)
                {
                    int count = input.Samples.Read(scratch);
                    if (count == 0) continue;
                    if (!MixSource(scratch.AsSpan(0, count), mix)) continue;
                    audible++;
                }
            }
            if (audible > 1)
                for (int index = 0; index < mix.Length; index++)
                    mix[index] = Math.Clamp(mix[index] / MathF.Sqrt(audible), -1, 1);
            if (segmenter.Add(mix) is CapturedAudio audio) AudioReady?.Invoke(audio);
        }
    }

    private static bool MixSource(ReadOnlySpan<float> source, Span<float> destination)
    {
        float energy = 0;
        foreach (float sample in source) energy += sample * sample;
        if (energy / source.Length < 0.002f * 0.002f) return false;
        for (int index = 0; index < source.Length; index++) destination[index] += source[index];
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        timer?.Dispose();
        if (pump is not null) await pump;
        foreach (string key in inputs.Keys.ToArray()) await RemoveAsync(key);
        if (segmenter.Flush() is CapturedAudio audio) AudioReady?.Invoke(audio);
    }
}

sealed class MonoProvider(ISampleProvider source) : ISampleProvider
{
    private readonly int channels = source.WaveFormat.Channels;
    private float[] buffer = [];
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

    public int Read(Span<float> destination)
    {
        int requested = destination.Length * channels;
        if (buffer.Length < requested) buffer = new float[requested];
        int frames = source.Read(buffer.AsSpan(0, requested)) / channels;
        for (int frame = 0; frame < frames; frame++)
        {
            float sum = 0;
            for (int channel = 0; channel < channels; channel++) sum += buffer[frame * channels + channel];
            destination[frame] = sum / channels;
        }
        return frames;
    }
}

sealed record CapturedAudio(float[] Samples, int Sequence, bool ReachedLimit, bool HasOverlap);
sealed record CaptionPreview(float[] Samples, int Sequence, int Offset, bool HasOverlap);

sealed class Segmenter
{
    private const int Rate = AudioCapture.SampleRate;
    internal const int Limit = 34 * Rate / 10;
    private const int Overlap = 7 * Rate / 20;
    private readonly float[] segment = new float[Limit];
    private readonly float[] preRoll = new float[Rate / 5];
    private int length, silence, previous, voiced, sequence, previewOffset;
    private bool hasOverlap;
    public event Action<CaptionPreview>? PreviewReady;

    public CapturedAudio? Add(ReadOnlySpan<float> block)
    {
        float energy = 0;
        foreach (float sample in block) energy += sample * sample;
        bool voice = energy >= block.Length * 0.004f * 0.004f;
        if (length == 0)
        {
            if (!voice)
            {
                if (previous == preRoll.Length)
                {
                    preRoll.AsSpan(block.Length).CopyTo(preRoll);
                    previous -= block.Length;
                }
                block.CopyTo(preRoll.AsSpan(previous));
                previous += block.Length;
                return null;
            }
            preRoll.AsSpan(0, previous).CopyTo(segment);
            length = previous;
            previous = 0;
        }
        block.CopyTo(segment.AsSpan(length));
        length += block.Length;
        silence = voice ? 0 : silence + block.Length;
        if (voice) voiced += block.Length;
        if (length - previewOffset >= Rate / 5)
        {
            PreviewReady?.Invoke(new CaptionPreview(
                segment.AsSpan(previewOffset, length - previewOffset).ToArray(), sequence + 1, previewOffset, hasOverlap));
            previewOffset = length;
        }
        if (length >= 13 * Rate / 20 && silence >= 3 * Rate / 10) return Flush();
        if (length == Limit) return Flush(reachedLimit: silence < Rate / 10);
        return null;
    }

    public CapturedAudio? Flush(bool reachedLimit = false)
    {
        var result = voiced >= 3 * Rate / 20
            ? new CapturedAudio(segment.AsSpan(0, length).ToArray(), ++sequence, reachedLimit, hasOverlap)
            : null;
        if (result is not null && reachedLimit)
        {
            segment.AsSpan(length - Overlap, Overlap).CopyTo(segment);
            length = Overlap;
            hasOverlap = true;
        }
        else
        {
            length = 0;
            hasOverlap = false;
        }
        voiced = silence = previewOffset = 0;
        return result;
    }
}
