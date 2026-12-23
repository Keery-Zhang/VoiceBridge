using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace LiveCaptions;

sealed partial class CaptionsWindow
{
    private async Task StartModelAsync()
    {
        try
        {
            int port = FreePort();
            int speakerPort = FreePort();
            while (speakerPort == port) speakerPort = FreePort();
            string speakerToken = Guid.NewGuid().ToString("N");
            baseUri = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
            speakerProcess = StartEngine("speaker-worker.mjs", port, speakerPort, speakerToken);
            modelProcess = StartEngine("server.mjs", port, speakerPort, speakerToken, distinguishSpeakers);
            for (int attempt = 0; attempt < 120; attempt++)
            {
                if (modelProcess.HasExited) throw new InvalidOperationException(L("The caption engine exited. Run the launcher again to repair missing components."));
                await Task.Delay(500, shutdown.Token);
                string? phase;
                try
                {
                    using var response = await http.GetAsync(new Uri(baseUri, "status"), shutdown.Token);
                    await using var content = await response.Content.ReadAsStreamAsync(shutdown.Token);
                    using var message = await JsonDocument.ParseAsync(content, cancellationToken: shutdown.Token);
                    phase = message.RootElement.GetProperty("phase").GetString();
                }
                catch (HttpRequestException) { continue; }
                if (phase == "failed") throw new InvalidOperationException(L("Could not load the caption engine. Run the launcher again to repair missing components."));
                if (phase == "ready")
                {
                    modelReady = true;
                    captureStatus = L("The local models are ready.");
                    await UpdateSpeakerModeAsync();
                    _ = TrackCaptionEventsAsync();
                    await StartCaptureAsync();
                    return;
                }
            }
            throw new TimeoutException(L("Timed out while loading the local models."));
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception error)
        {
            captureStatus = error.Message;
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }

    private static Process StartEngine(string script, int port, int speakerPort, string speakerToken, bool speakers = true)
    {
        string runtime = Path.Combine(AppContext.BaseDirectory, "engine");
        var options = new ProcessStartInfo(Path.Combine(runtime, "node.exe"))
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = runtime
        };
        options.ArgumentList.Add(script);
        options.Environment["CAPTION_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        options.Environment["CAPTION_SPEAKER_PORT"] = speakerPort.ToString(CultureInfo.InvariantCulture);
        options.Environment["CAPTION_SPEAKER_TOKEN"] = speakerToken;
        options.Environment["CAPTION_DISTINGUISH_SPEAKERS"] = speakers ? "1" : "0";
        return Process.Start(options) ?? throw new InvalidOperationException("Could not start the caption engine.");
    }

    private static async Task SetSpeakerModeAsync(HttpClient client, Uri endpoint, bool enabled, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(endpoint, enabled ? "speaker-control?enabled=1" : "speaker-control?enabled=0"));
        request.Headers.TryAddWithoutValidation("Origin", endpoint.GetLeftPart(UriPartial.Authority));
        using var response = await client.SendAsync(request, cancel);
        response.EnsureSuccessStatusCode();
    }

    private async Task UpdateSpeakerModeAsync()
    {
        try
        {
            await speakerModeUpdates.WaitAsync(shutdown.Token);
            try { await SetSpeakerModeAsync(http, baseUri!, distinguishSpeakers, shutdown.Token); }
            finally { speakerModeUpdates.Release(); }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            captureStatus = L("Could not update speaker detection.");
        }
    }

    internal static async Task CheckPackagedEnginesAsync()
    {
        int port = FreePort();
        int speakerPort = FreePort();
        while (speakerPort == port) speakerPort = FreePort();
        string token = Guid.NewGuid().ToString("N");
        Process? speaker = null;
        Process? captions = null;
        try
        {
            speaker = StartEngine("speaker-worker.mjs", port, speakerPort, token);
            captions = StartEngine("server.mjs", port, speakerPort, token, speakers: false);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(2),
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            bool speakerReady = false, captionsReady = false;
            var endpoint = new Uri($"http://127.0.0.1:{port}/");
            while (!speakerReady || !captionsReady)
            {
                if (speaker.HasExited || captions.HasExited) throw new InvalidOperationException("A packaged engine exited.");
                try
                {
                    if (!speakerReady)
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{speakerPort}/status");
                        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                        using var response = await client.SendAsync(request, deadline.Token);
                        if (response.IsSuccessStatusCode)
                        {
                            string body = await response.Content.ReadAsStringAsync(deadline.Token);
                            using var workerStatus = JsonDocument.Parse(body);
                            speakerReady = workerStatus.RootElement.GetProperty("preview").GetBoolean();
                            if (!speakerReady) throw new InvalidOperationException("The packaged streaming model did not load.");
                        }
                    }
                    if (!captionsReady)
                    {
                        string body = await client.GetStringAsync(new Uri(endpoint, "status"), deadline.Token);
                        using var payload = JsonDocument.Parse(body);
                        string? phase = payload.RootElement.GetProperty("phase").GetString();
                        if (phase == "failed") throw new InvalidOperationException("The caption model could not load.");
                        captionsReady = phase == "ready";
                        if (captionsReady && payload.RootElement.GetProperty("distinguishSpeakers").GetBoolean())
                            throw new InvalidOperationException("Saved speaker setting was not applied at engine startup.");
                        if (captionsReady && !payload.RootElement.GetProperty("previewAvailable").GetBoolean())
                            throw new InvalidOperationException("Caption server did not connect to the packaged preview model.");
                    }
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(250, deadline.Token);
            }
            await SetSpeakerModeAsync(client, endpoint, true, deadline.Token);
            string status = await client.GetStringAsync(new Uri(endpoint, "status"), deadline.Token);
            using var updated = JsonDocument.Parse(status);
            if (!updated.RootElement.GetProperty("distinguishSpeakers").GetBoolean())
                throw new InvalidOperationException("Unable to enable speaker analysis.");
        }
        finally
        {
            StopEngine(captions);
            StopEngine(speaker);
        }
    }

    private async Task StartCaptureAsync()
    {
        if (!modelReady || session is not null || baseUri is null || shutdown.IsCancellationRequested) return;
        if (Mode == CaptureMode.OneTab)
        {
            await RunBrowserTabAsync();
            return;
        }

        var current = new CaptureSession { Mode = Mode, Selection = selection };
        session = current;
        current.Audio.AudioReady += audio => current.Queue.Writer.TryWrite(audio);
        current.Audio.PreviewReady += preview => current.PreviewQueue.Writer.TryWrite(preview);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, current.StopCapture.Token);
        Task infer = ProcessSegmentsAsync(current);
        Task previewTask = SendPreviewsAsync(current, cancel.Token);
        try
        {
            while (true)
            {
                await current.Audio.RefreshAsync(current.Mode, current.Selection, cancel.Token);
                captureStatus = current.Audio.InputCount == 0
                    ? L("Waiting for available audio sources.")
                    : string.Format(L("Capturing {0} audio source(s) locally."), current.Audio.InputCount);
                if (current.Audio.FailedCount > 0) captureStatus += string.Format(L(" {0} source(s) are temporarily unavailable."), current.Audio.FailedCount);
                if (current.Skipped > 0) captureStatus += string.Format(L(" Skipped {0} audio segment(s) to keep up."), current.Skipped);
                await Task.Delay(1500, cancel.Token);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) { current.Error = error.Message; }
        finally
        {
            cancel.Cancel();
            if (!shutdown.IsCancellationRequested) captureStatus = L("Capture stopped. Finishing remaining captions…");
            try { await current.Audio.DisposeAsync(); }
            catch (Exception error) { current.Error ??= error.Message; }
            current.Queue.Writer.TryComplete();
            current.PreviewQueue.Writer.TryComplete();
            await previewTask;
            await infer;
            if (!shutdown.IsCancellationRequested)
            {
                try { await FinishCaptionStreamAsync(); }
                catch (Exception error) { current.Error ??= error.Message; }
            }
            session = null;
            current.StopCapture.Dispose();
            if (!shutdown.IsCancellationRequested) captureStatus = current.Error ?? L("Stopped.");
            current.Completion.TrySetResult();
        }
    }

    private async Task RunBrowserTabAsync()
    {
        var current = new CaptureSession { Mode = CaptureMode.OneTab };
        session = current;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, current.StopCapture.Token);
        try
        {
            await SetTabEnabledAsync(true, cancel.Token);
            Process.Start(new ProcessStartInfo(new Uri(baseUri!, "tab").AbsoluteUri) { UseShellExecute = true });
            captureStatus = L("Choose a tab and share its audio in the browser. Captions will appear here.");
            await Task.Delay(Timeout.Infinite, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) { current.Error = error.Message; }
        finally
        {
            if (!shutdown.IsCancellationRequested)
            {
                try { await SetTabEnabledAsync(false, shutdown.Token); }
                catch (Exception error) { current.Error ??= error.Message; }
                captureStatus = current.Error ?? L("Browser tab capture stopped.");
            }
            session = null;
            current.StopCapture.Dispose();
            current.Completion.TrySetResult();
        }
    }

    private async Task SetTabEnabledAsync(bool enabled, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(baseUri!, enabled ? "tab-control?enabled=1" : "tab-control?enabled=0"));
        request.Headers.TryAddWithoutValidation("Origin", baseUri!.GetLeftPart(UriPartial.Authority));
        using var response = await http.SendAsync(request, cancel);
        response.EnsureSuccessStatusCode();
    }

    private async Task FinishCaptionStreamAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri!, "caption-finish"));
        request.Headers.TryAddWithoutValidation("Origin", baseUri!.GetLeftPart(UriPartial.Authority));
        using var response = await http.SendAsync(request, shutdown.Token);
        response.EnsureSuccessStatusCode();
    }

    private async Task TrackCaptionEventsAsync()
    {
        long cursor = 0;
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                try
                {
                    using var response = await http.GetAsync(new Uri(baseUri!, $"caption-events?after={cursor}"), shutdown.Token);
                    response.EnsureSuccessStatusCode();
                    await using var stream = await response.Content.ReadAsStreamAsync(shutdown.Token);
                    using var document = await JsonDocument.ParseAsync(stream, cancellationToken: shutdown.Token);
                    foreach (var entry in document.RootElement.EnumerateArray())
                    {
                        cursor = entry.GetProperty("id").GetInt64();
                        long lineId = entry.GetProperty("line").GetInt64();
                        if (entry.TryGetProperty("remove", out var remove) && remove.GetBoolean())
                        {
                            RemovePreview(lineId);
                            continue;
                        }
                        if (entry.TryGetProperty("clearTranslation", out var clearTranslation) && clearTranslation.GetBoolean())
                            ClearTranslation(lineId);
                        if (entry.TryGetProperty("original", out var en))
                        {
                            AddOriginal(en.GetString(), ReadSpeaker(entry), lineId);
                            if (session?.Mode == CaptureMode.OneTab) captureStatus = L("Showing local captions from the selected browser tab.");
                        }
                        if (entry.TryGetProperty("translation", out var zh)) AddTranslation(zh.GetString(), lineId);
                    }
                }
                catch (Exception error) when (error is HttpRequestException or JsonException)
                {
                    captureStatus = L("Caption service temporarily unavailable. Retrying…");
                    await Task.Delay(400, shutdown.Token);
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }

    private async Task SendPreviewsAsync(CaptureSession current, CancellationToken cancel)
    {
        try
        {
            await foreach (CaptionPreview frame in current.PreviewQueue.Reader.ReadAllAsync(cancel))
            {
                byte[] bytes = new byte[frame.Samples.Length * sizeof(float)];
                Buffer.BlockCopy(frame.Samples, 0, bytes, 0, bytes.Length);
                string target = $"caption-preview?seq={frame.Sequence}&offset={frame.Offset}&overlap={(frame.HasOverlap ? 1 : 0)}";
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri!, target));
                request.Headers.TryAddWithoutValidation("Origin", baseUri!.GetLeftPart(UriPartial.Authority));
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new("application/octet-stream");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(1300));
                try { using var response = await http.SendAsync(request, timeout.Token); }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    private async Task ProcessSegmentsAsync(CaptureSession current)
    {
        try
        {
            await foreach (CapturedAudio audio in current.Queue.Reader.ReadAllAsync(shutdown.Token))
            {
                byte[] bytes = new byte[audio.Samples.Length * sizeof(float)];
                Buffer.BlockCopy(audio.Samples, 0, bytes, 0, bytes.Length);
                string target = $"caption?seq={audio.Sequence}&limit={(audio.ReachedLimit ? 1 : 0)}&overlap={(audio.HasOverlap ? 1 : 0)}";
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri!, target));
                request.Headers.TryAddWithoutValidation("Origin", baseUri!.GetLeftPart(UriPartial.Authority));
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new("application/octet-stream");
                using var response = await http.SendAsync(request, shutdown.Token);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) continue;
                response.EnsureSuccessStatusCode();
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception error)
        {
            current.Error = error.Message;
            current.StopCapture.Cancel();
        }
    }

    private static int? ReadSpeaker(JsonElement entry) =>
        entry.TryGetProperty("speaker", out var speaker) && speaker.ValueKind == JsonValueKind.Number &&
        speaker.TryGetInt32(out int id) && id > 0 ? id : null;
}
