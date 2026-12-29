using System.Security.Principal;
using System.Windows.Threading;

namespace LiveCaptions;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args is ["--self-test", var report])
        {
            RunSelfTestAsync(report).GetAwaiter().GetResult();
            return;
        }
        RunCaptionWindow();
    }

    private static void RunCaptionWindow()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string prefix = @"Local\VoiceBridge-" + identity.User!.Value;
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, prefix + ".Activate");
        using var instance = new Mutex(false, prefix + ".Window");
        try
        {
            if (!instance.WaitOne(0))
            {
                activate.Set();
                return;
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous owner exited without releasing the mutex. This thread now owns it.
        }

        try
        {
            var application = new System.Windows.Application();
            var window = new CaptionsWindow();
            RegisteredWaitHandle listener = ThreadPool.RegisterWaitForSingleObject(
                activate, (_, _) =>
                {
                    if (!window.Dispatcher.HasShutdownStarted)
                        _ = window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)window.Reveal);
                }, null, Timeout.Infinite, executeOnlyOnce: false);
            try { application.Run(window); }
            finally { listener.Unregister(null); }
        }
        finally { instance.ReleaseMutex(); }
    }

    private static async Task RunSelfTestAsync(string path)
    {
        var results = new List<string>();
        try
        {
            File.WriteAllText(path, "initializing lyrics UI");
            var window = new CaptionsWindow(testMode: true);
            results.Add(window.CheckLyricsLayout(
                stage => File.WriteAllText(path, stage), Path.ChangeExtension(path, ".captions.txt")));
            string settingsPath = Path.ChangeExtension(path, ".settings.json");
            var saved = new CaptionSettings
            {
                FullText = true, Topmost = false, ShowTranslation = false, FontPoints = 32,
                DistinguishSpeakers = false, BackgroundIndex = 1, BackgroundTransparency = 37.5,
                Language = "zh-CN",
                Width = 830, WidthPreset = CaptionWidth.Wide, Left = 90, Top = 120,
                FullRows = 13, CompactRows = 5, CompactTranslationRows = 8,
            };
            if (!saved.Save(settingsPath)) throw new IOException("Test preferences could not be saved.");
            var restored = new CaptionsWindow(testMode: true, settingsFile: settingsPath);
            if (!restored.HasRestoredTestSettings()) throw new InvalidOperationException("Preferences were not restored.");
            restored.Close();
            foreach (var (index, expectedAlpha) in new (int, byte)[] { (3, 0), (4, 162) })
            {
                if (!new CaptionSettings { BackgroundIndex = index, Width = 830 }.Save(settingsPath))
                    throw new IOException("Legacy test preferences could not be saved.");
                var legacy = new CaptionsWindow(testMode: true, settingsFile: settingsPath);
                if (!legacy.HasMigratedBackground(expectedAlpha))
                    throw new InvalidOperationException("Legacy transparency settings could not be restored.");
                legacy.Close();
            }
            results.Add("settings: transparency, legacy appearance, position, width and independent display heights restored");
            SynchronizationContext.SetSynchronizationContext(null);
            var segmenter = new Segmenter();
            var previews = new List<CaptionPreview>();
            segmenter.PreviewReady += previews.Add;
            float[] block = Enumerable.Repeat(0.1f, AudioCapture.SampleRate / 20).ToArray();
            for (int index = 0; index < Segmenter.Limit / block.Length - 1; index++)
                if (segmenter.Add(block) is not null) throw new InvalidOperationException("Premature segment.");
            if (segmenter.Add(block) is not CapturedAudio { ReachedLimit: true, HasOverlap: false } first ||
                first.Samples.Length != Segmenter.Limit)
                throw new InvalidOperationException("Invalid segment length.");
            if (previews.Count < 2 || previews[0] is not { Sequence: 1, Offset: 0 } ||
                previews[0].Samples.Length != AudioCapture.SampleRate / 5 ||
                previews[1].Offset != previews[0].Samples.Length)
                throw new InvalidOperationException("Streaming frames did not precede the formal segment.");
            if (segmenter.Flush() is not null)
                throw new InvalidOperationException("Overlap-only audio was emitted as a new segment.");
            for (int index = 0; index < 9; index++) segmenter.Add(block);
            CapturedAudio? ended = null;
            for (int index = 0; index < 6; index++)
                ended = segmenter.Add(new float[block.Length]) ?? ended;
            if (ended is not { ReachedLimit: false, Sequence: 2 })
                throw new InvalidOperationException("A short pause did not flush the segment.");
            results.Add("segmenter: 200ms streaming frames, 300ms pause, 3.4s limit and overlap tested");
            if (Environment.GetEnvironmentVariable("VOICEBRIDGE_CI") != "1")
            {
                results.Add($"microphone choices: {AudioCapture.Choices(CaptureMode.OneMicrophone).Length}");
                results.Add($"application choices: {AudioCapture.Choices(CaptureMode.OneApplication).Length}");
                await using var capture = new AudioCapture();
                await capture.RefreshAsync(CaptureMode.AllPlayback, null, CancellationToken.None);
                await Task.Delay(250);
                results.Add($"WASAPI default: {capture.InputCount} opened, {capture.FailedCount} failed");
                results.AddRange(capture.Failures);
            }
            await CaptionsWindow.CheckPackagedEnginesAsync();
            results.Add("packaged engines: speech, translation and speaker services ready");
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            results.Add(error.ToString());
        }
        File.WriteAllLines(path, results);
    }
}
