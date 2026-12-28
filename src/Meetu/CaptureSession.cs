using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using NAudio.CoreAudioApi;

namespace Meetu;

public sealed record SessionStatus(string State, string? SessionDirectory = null, long PendingBytes = 0,
    double OldestAudioSeconds = 0, string? Error = null);

// Lifecycle metadata in each session directory. Contains no spoken content.
public sealed record SessionMetadata(DateTimeOffset StartedUtc, string State)
{
    public const string FileName = "session.json";
    public string? MicrophoneId { get; init; }
    public string? PlaybackId { get; init; }
    public int? MaxSessionMinutes { get; init; }
    public string? SpeechModel { get; init; }
    public bool AutoSummarize { get; init; }
    public bool? EstimatedMicrophoneTiming { get; init; }
    public bool? EstimatedPlaybackTiming { get; init; }
    public DateTimeOffset? EndedUtc { get; init; }
    public double? CaptureSeconds { get; init; }
    public string? Error { get; init; }
    public object? CaptureDiagnostics { get; init; }

    public static void Write(string sessionDirectory, SessionMetadata metadata) =>
        JsonFiles.Write(Path.Combine(sessionDirectory, FileName), metadata);
    public static SessionMetadata Read(string sessionDirectory) =>
        JsonFiles.Read<SessionMetadata>(Path.Combine(sessionDirectory, FileName));
}

public sealed class CaptureSession
{
    private readonly AppConfig config;
    private readonly StatePaths paths;
    private readonly Action<SessionStatus>? statusChanged;
    private readonly Func<AppConfig, ISessionAudioCapture> openCapture;
    private readonly Func<AppConfig, IClipRecognizer> openRecognizer;
    private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> fault = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly PendingBudget budget = new();
    // Audio awaiting deletion is no longer waiting for transcription.
    private readonly ConcurrentDictionary<string, byte> pendingDeletes = new();
    private SessionStatus status = new("Starting");
    public SessionStatus Status
    {
        get
        {
            var pending = budget.Snapshot(Stopwatch.GetTimestamp());
            return Volatile.Read(ref status) with { PendingBytes = pending.Bytes, OldestAudioSeconds = pending.AgeSeconds };
        }
    }
    public void Stop() => stop.TrySetResult();

    public CaptureSession(AppConfig config, StatePaths paths, Action<SessionStatus>? statusChanged = null)
        : this(config, paths, c => new SessionAudioCapture(c), c => new Recognizer(c), statusChanged) { }

    internal CaptureSession(AppConfig config, StatePaths paths, Func<AppConfig, ISessionAudioCapture> openCapture,
        Func<AppConfig, IClipRecognizer> openRecognizer, Action<SessionStatus>? statusChanged = null)
    {
        this.config = config; this.paths = paths; this.statusChanged = statusChanged;
        this.openCapture = openCapture; this.openRecognizer = openRecognizer;
    }

    public async Task RunAsync()
    {
        TranscriptStore? transcripts = null;
        var sessionId = Guid.NewGuid().ToString("N");
        var startedUtc = DateTimeOffset.UtcNow;
        var packets = new PacketQueue();
        var pending = Channel.CreateBounded<PendingWork>(new BoundedChannelOptions(1500)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        using var cancelInference = new CancellationTokenSource();
        using var cancelMonitor = new CancellationTokenSource();
        var sessionClock = Stopwatch.StartNew();
        double captureSeconds = 0;
        Task? assembleTask = null;
        Task? recognitionTask = null;
        Task? monitorTask = null;
        ClipWorkspace? workspace = null;
        IClipRecognizer? recognizer = null;
        ISessionAudioCapture? capture = null;
        CaptureDiagnostics? diagnostics = null;
        SessionMetadata? metadata = null;
        try
        {
            if (stop.Task.IsCompleted) { Update(new SessionStatus("Complete")); return; }
            config.Validate();
            PrivateDirectory.Create(config.ResolvedOutputDirectory);
            workspace = new ClipWorkspace(paths.AudioRoot, sessionId);
            recognizer = openRecognizer(config);
            if (stop.Task.IsCompleted) { Update(new SessionStatus("Complete")); return; }
            capture = openCapture(config);
            var directory = Path.Combine(config.ResolvedOutputDirectory, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + sessionId);
            transcripts = new TranscriptStore(directory);
            startedUtc = DateTimeOffset.UtcNow;
            metadata = new SessionMetadata(startedUtc, "Capturing")
            { MicrophoneId = capture.MicrophoneId, PlaybackId = capture.PlaybackId,
                MaxSessionMinutes = config.MaxSessionMinutes, SpeechModel = config.SelectedSpeechModel?.Name ?? Path.GetFileName(config.ResolvedModelPath),
                AutoSummarize = config.SummarizeAutomatically };
            SessionMetadata.Write(directory, metadata);
            var startedTimestamp = Stopwatch.GetTimestamp();
            diagnostics = new CaptureDiagnostics(startedTimestamp);
            var localClock = new CaptureTimeline(startedTimestamp, 100);
            var remoteClock = new CaptureTimeline(startedTimestamp, 100);
            sessionClock.Restart();

            void Receive(AudioSource source, ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long position, long qpc)
            {
                // The library lends the native buffer only until this callback returns.
                // No disk, inference, blocking queue writes, or logging occur here.
                if (buffer.Length > 32000 || buffer.Length % 2 != 0)
                { fault.TrySetResult("Capture returned an invalid or oversized audio packet."); return; }
                var arrival = Stopwatch.GetTimestamp();
                diagnostics.Received(source, buffer.Length, flags, position, qpc, arrival, packets.Count, packets.Bytes);
                // WASAPI can report no available frames. This is not an audio packet and its
                // unset timing fields must not replace the previous real packet's timeline.
                if (buffer.IsEmpty) { diagnostics.CallbackCompleted(source, arrival); return; }
                var discontinuity = (flags & AudioClientBufferFlags.DataDiscontinuity) != 0;
                var clock = source == AudioSource.Local ? localClock : remoteClock;
                var timing = clock.Stamp(buffer.Length / 2, qpc,
                    (flags & AudioClientBufferFlags.TimestampError) == 0, discontinuity, arrival);
                if (!packets.TryWrite(new AudioPacket(source, buffer.ToArray(), timing.StartSeconds,
                    discontinuity, timing.CapturedTimestamp)))
                    fault.TrySetResult("Audio capture queue filled. Capture stopped to protect meeting responsiveness.");
                diagnostics.CallbackCompleted(source, arrival);
            }
            assembleTask = AssembleAsync(packets, pending.Writer, workspace.DirectoryPath, diagnostics);
            recognitionTask = RecognizeAsync(pending.Reader, recognizer, transcripts, diagnostics, cancelInference.Token);
            monitorTask = MonitorAsync(capture, workspace, cancelMonitor.Token);
            using var captureDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(config.MaxSessionMinutes));
            using var deadlineRegistration = captureDeadline.Token.Register(Stop);
            capture.Start(Receive, error => fault.TrySetResult(error));
            Update(new SessionStatus("Capturing", directory));
            await Task.WhenAny(stop.Task, fault.Task);
            Stop();
            captureSeconds = sessionClock.Elapsed.TotalSeconds;
            Update(Status with { State = "Finishing", Error = fault.Task.IsCompleted ? await fault.Task : null });
            await capture.StopAsync();
            packets.Complete();
            await assembleTask;
            await recognitionTask;
            cancelMonitor.Cancel();
            await monitorTask;
            var error = fault.Task.IsCompleted ? await fault.Task : null;
            if (error is not null)
            {
                foreach (var source in Enum.GetValues<AudioSource>())
                    transcripts.Commit(new TranscriptRecord(Guid.NewGuid().ToString("N"), source, 0,
                        captureSeconds, [], "Session incomplete: capture stopped after a failure. Some speech may be missing."));
            }
            Update(Status with { State = error is null ? "Complete" : "Failed", Error = error });
            SessionMetadata.Write(directory, metadata with
            { EstimatedMicrophoneTiming = localClock.UsedEstimatedTiming, EstimatedPlaybackTiming = remoteClock.UsedEstimatedTiming,
                State = status.State, EndedUtc = DateTimeOffset.UtcNow, CaptureSeconds = captureSeconds, Error = error,
                CaptureDiagnostics = diagnostics.Snapshot() });
        }
        catch (Exception exception)
        {
            if (captureSeconds == 0) captureSeconds = sessionClock.Elapsed.TotalSeconds;
            cancelInference.Cancel(); cancelMonitor.Cancel();
            if (capture is not null) await capture.StopAsync();
            packets.Complete(); pending.Writer.TryComplete();
            if (assembleTask is not null) { try { await assembleTask; } catch { /* failure recorded below */ } }
            if (recognitionTask is not null) { try { await recognitionTask; } catch { /* failure recorded below */ } }
            if (monitorTask is not null) { try { await monitorTask; } catch { /* failure recorded below */ } }
            var error = fault.Task.IsCompleted ? await fault.Task
                : $"Session failed ({exception.GetType().Name}). Check models, audio sources, and writable storage.";
            foreach (var source in Enum.GetValues<AudioSource>())
            {
                try { transcripts?.Commit(new TranscriptRecord(Guid.NewGuid().ToString("N"), source, 0,
                    captureSeconds, [], "Session incomplete; some audio may not have been transcribed.")); }
                catch { /* A storage failure must not conceal the original failure. */ }
            }
            Update(Status with { State = "Failed", Error = error });
            if (transcripts is not null)
            {
                try { SessionMetadata.Write(transcripts.DirectoryPath, (metadata ?? new SessionMetadata(startedUtc, "Failed")) with
                { State = "Failed", EndedUtc = DateTimeOffset.UtcNow, CaptureSeconds = captureSeconds, Error = error,
                    CaptureDiagnostics = diagnostics?.Snapshot() }); }
                catch { /* An unavailable destination is already reported in status. */ }
            }
        }
        finally
        {
            try { if (capture is not null) await capture.DisposeAsync(); }
            catch { Volatile.Write(ref status, Status with { State = "Failed", Error = "Audio device cleanup failed; committed text is preserved." }); }
            try { if (recognizer is not null) await recognizer.DisposeAsync(); }
            catch { Volatile.Write(ref status, Status with { State = "Failed", Error = "Model cleanup failed; committed text is preserved." }); }
            try { workspace?.Dispose(); budget.Clear(); }
            catch
            {
                // Cleanup can fail after a normal Stop. Preserve the transcript outcome and any earlier failure.
                const string warning = "Some temporary audio may remain. Close anything using the files. The app retries cleanup when it next opens or a recording starts.";
                var previous = Status;
                Volatile.Write(ref status, previous with { Error = previous.Error is null ? warning : $"{previous.Error} {warning}" });
            }
            Update(Status);
        }
    }

    // Closed clips and capture-gap records share one ordered queue. Exactly one field is set.
    private readonly record struct PendingWork(AudioClip? Clip, TranscriptRecord? Gap);

    private async Task AssembleAsync(PacketQueue packets, ChannelWriter<PendingWork> pending,
        string workspace, CaptureDiagnostics diagnostics)
    {
        // Assembly drains capture, so it never waits for transcript storage; recognition commits gaps too.
        void Enqueue(PendingWork work)
        {
            if (!pending.TryWrite(work)) throw new IOException("Pending clip queue filled.");
        }
        void Emit(AudioClip clip) => Enqueue(new PendingWork(clip, null));
        void Gap(TranscriptRecord record) => Enqueue(new PendingWork(null, record));
        using var local = new ClipAssembler(AudioSource.Local, workspace, budget, config.ClipSeconds, Emit, Gap);
        using var remote = new ClipAssembler(AudioSource.Remote, workspace, budget, config.ClipSeconds, Emit, Gap);
        try
        {
            await foreach (var packet in packets.ReadAllAsync())
            {
                var started = Stopwatch.GetTimestamp();
                (packet.Source == AudioSource.Local ? local : remote).Append(packet);
                diagnostics.AssemblyCompleted(started);
            }
            local.Finish(); remote.Finish();
        }
        catch
        {
            // Overload policy: stop capture but let already queued clips finish within their own deadlines.
            // Unfinished partial clips are deleted with the workspace; the session is marked incomplete.
            fault.TrySetResult("Audio storage or segmentation failed. Capture stopped; transcript may be incomplete.");
        }
        finally { pending.TryComplete(); }
    }

    // The only transcript writer while a session runs; the final incomplete-session note follows its join.
    private async Task RecognizeAsync(ChannelReader<PendingWork> pending, IClipRecognizer recognizer,
        TranscriptStore transcripts, CaptureDiagnostics diagnostics, CancellationToken cancellationToken)
    {
        await foreach (var work in pending.ReadAllAsync())
        {
            try
            {
                var record = work.Gap ?? await TranscribeOrMarkMissingAsync(work.Clip!, recognizer, diagnostics, cancellationToken);
                var started = Stopwatch.GetTimestamp();
                transcripts.Commit(record);
                diagnostics.CommitCompleted(started);
            }
            catch
            {
                fault.TrySetResult("Local recognition or transcript storage failed. Capture stopped; transcript may be incomplete.");
                throw;
            }
            finally
            {
                if (work.Clip is { } clip) { DeleteProcessed(clip); budget.Remove(clip.Id); }
            }
        }
    }

    // Audio that stays on disk ends the recording, visibly, but not the transcription of clips already queued.
    // After Stop, a locked file alone does not mean any speech was lost.
    private void DeleteProcessed(AudioClip clip)
    {
        try { FileContention.Retry(() => File.Delete(clip.Path)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            pendingDeletes.TryAdd(clip.Id, 0);
            if (!stop.Task.IsCompleted)
                fault.TrySetResult("Transcribed audio could not be deleted. Capture stopped; close anything scanning or using the app's files.");
        }
    }

    private static async Task<TranscriptRecord> TranscribeOrMarkMissingAsync(AudioClip clip, IClipRecognizer recognizer,
        CaptureDiagnostics diagnostics, CancellationToken cancellationToken)
    {
        var remaining = PendingBudget.MaximumAge - PendingBudget.ExpiryMargin - Stopwatch.GetElapsedTime(clip.CreatedTimestamp);
        if (cancellationToken.IsCancellationRequested || remaining <= TimeSpan.Zero)
            return Missing(clip, cancellationToken.IsCancellationRequested);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(remaining);
        try
        {
            diagnostics.RecognitionStarted();
            return await recognizer.TranscribeAsync(clip, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { return Missing(clip, cancellationToken.IsCancellationRequested); }
        catch (FileNotFoundException) when (Stopwatch.GetElapsedTime(clip.CreatedTimestamp) >= PendingBudget.MaximumAge - PendingBudget.ExpiryMargin)
        { return Missing(clip, false); }
        finally { diagnostics.RecognitionEnded(); }
    }

    private static TranscriptRecord Missing(AudioClip clip, bool sessionFailure) => new(clip.Id, clip.Source,
        clip.StartSeconds, clip.EndSeconds, [], sessionFailure ? "Processing cancelled after a session failure." : "Pending audio reached its retention limit.");

    private async Task MonitorAsync(ISessionAudioCapture capture, ClipWorkspace workspace, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                // After a requested stop, device changes cannot lose speech and must not mark the session failed.
                if (!stop.Task.IsCompleted && !capture.DevicesActive)
                    fault.TrySetResult("Selected audio device is unavailable. Capture stopped without switching devices.");
                if (budget.Snapshot(Stopwatch.GetTimestamp()).AgeSeconds >= (PendingBudget.MaximumAge - PendingBudget.ExpiryMargin).TotalSeconds)
                {
                    fault.TrySetResult("Pending audio reached the one-hour limit. Capture stopped; gaps are marked in the transcripts.");
                    // Delete before the deadline rather than waiting for a native inference cancellation.
                    foreach (var id in budget.Expire(Stopwatch.GetTimestamp())) pendingDeletes.TryAdd(id, 0);
                }
                // Keep trying while the queue drains. One locked clip must not delay expiry of any other clip.
                foreach (var entry in pendingDeletes)
                    if (workspace.TryDeleteAudio(entry.Key)) pendingDeletes.TryRemove(entry.Key, out _);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { fault.TrySetResult("Audio device or retention monitoring failed. Capture stopped."); }
    }

    private void Update(SessionStatus value)
    {
        Volatile.Write(ref status, value);
        JsonFiles.Write(paths.StatusFile, value);
        statusChanged?.Invoke(value);
    }
}
