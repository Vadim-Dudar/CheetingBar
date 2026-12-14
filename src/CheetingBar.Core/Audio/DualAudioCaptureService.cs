using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Native;
using CheetingBar.Core.Stt;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace CheetingBar.Core.Audio;

/// <summary>
/// Captures WASAPI loopback ([Викладач]) and microphone ([Я]), segments speech locally
/// via zero-dependency EnergySpeechVad + VadSpeechAccumulator, encodes segments to compact
/// 16 kHz PCM16 WAV, and transcribes them via Groq Whisper or OpenRouter Cloud STT.
/// </summary>
public sealed class DualAudioCaptureService : ISpeechTranscriptionPipeline
{
    public static readonly TimeSpan MinSttRequestInterval = TimeSpan.FromMilliseconds(3_000);
    public const int DefaultAdaptiveCoalesceTargetSamples = 160_000; // 10.0 s at 16 kHz (Groq 10 s minimum billing)
    public static readonly TimeSpan DefaultAdaptiveCoalesceMaxWait = TimeSpan.FromMilliseconds(5_500);

    /// <summary>
    /// Live VAD segmentation tuned with 2x longer pause/idle/max-chunk windows
    /// to cut cloud STT request frequency in half and stay comfortably below Groq RPM limits.
    /// </summary>
    public static readonly VadOptions LiveVadOptions = new(
        FrameSizeSamples: EnergySpeechVad.DefaultFrameSize,
        PreRollFrames: 8,
        SpeechStartThreshold: 0.50f,
        SpeechContinueThreshold: 0.32f,
        SilenceHangoverFrames: 28,    // ~896 ms (2x longer pause tolerance)
        MinSpeechFrames: 15,          // ~480 ms (skips brief clicks/coughs)
        MaxSegmentFrames: 875,        // ~28.0 s (2x longer continuous chunks, within Whisper 30s window)
        ForceFlushMinFrames: 5,       // ~160 ms (instant capture on AskNow hotkey)
        MaxTrailingSilenceFrames: 6,  // ~192 ms
        IdleTimeoutMs: 960);          // 960 ms (2x longer WASAPI loopback idle wait)

    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FlushWaitTimeout = TimeSpan.FromSeconds(5);
    private const long EchoGateHoldMs = 450;
    private const float SystemAudioActiveRmsThreshold = 0.004f;
    private const float MinSegmentRmsToTranscribe = 0.0045f;
    private const int MinSegmentSamplesToTranscribe = 4_800; // 300 ms at 16 kHz
    private const int EchoAbortMaxMicSpeechFrames = 12;

    private readonly ICloudSttClient _groqClient;
    private readonly ICloudSttClient _openRouterClient;
    private readonly bool _ownsSttClients;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _sttCtsLock = new();

    private WasapiLoopbackCapture? _loopbackCapture;
    private WasapiCapture? _microphoneCapture;
    private MMDevice? _loopbackDevice;
    private MMDevice? _microphoneDevice;

    private AudioResampler? _teacherResampler;
    private AudioResampler? _userResampler;
    private EnergySpeechVad? _teacherVad;
    private EnergySpeechVad? _userVad;
    private VadSpeechAccumulator? _teacherAccumulator;
    private VadSpeechAccumulator? _userAccumulator;

    private Channel<TranscriptionWorkItem>? _workChannel;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _activeSttCts;
    private Task? _workerTask;
    private Task? _idleTimerTask;

    private AppSettings _activeSettings = new();
    private long _sessionId;
    private long _lastSystemAudioActiveTicks = long.MinValue / 2;
    private int _inFlightSttItems;
    private string? _lastMicrophoneDeviceId;
    private volatile bool _suppressMicDuringSystemAudio = true;
    private volatile bool _microphoneEnabled = true;
    private volatile bool _isRunning;
    private volatile bool _isPaused;
    private bool _disposed;

    internal int AdaptiveCoalesceTargetSamples { get; set; } = DefaultAdaptiveCoalesceTargetSamples;
    internal TimeSpan AdaptiveCoalesceMaxWait { get; set; } = DefaultAdaptiveCoalesceMaxWait;
    internal TimeSpan? MinRequestIntervalOverride { get; set; }

    public DualAudioCaptureService(
        ICloudSttClient? groqClient = null,
        ICloudSttClient? openRouterClient = null)
    {
        if (groqClient is null && openRouterClient is null)
        {
            _groqClient = new GroqWhisperSttClient();
            _openRouterClient = new OpenRouterSttClient();
            _ownsSttClients = true;
        }
        else
        {
            _groqClient = groqClient ?? new GroqWhisperSttClient();
            _openRouterClient = openRouterClient ?? new OpenRouterSttClient();
            _ownsSttClients = false;
        }
    }

    public bool IsRunning => _isRunning;
    public bool IsPaused => _isPaused;
    public string ActiveBackend { get; private set; } = string.Empty;
    public string? LastError { get; private set; }

    public event Action<SpeakerChannel, string>? UtteranceTranscribed;
    public event Action<string>? StatusChanged;
    public event Action<string>? ErrorOccurred;

    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() =>
        EnumerateDevices(DataFlow.Render, Role.Multimedia);

    public IReadOnlyList<AudioDeviceInfo> GetInputDevices() =>
        EnumerateDevices(DataFlow.Capture, Role.Communications, Role.Multimedia);

    public async Task StartAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            LastError = null;
            _activeSettings = settings.Clone();

            ActiveBackend = settings.SttProvider == SttProvider.Groq
                ? "Groq Whisper"
                : "OpenRouter STT";

            if (!settings.HasActiveSttKey)
            {
                var missingMsg = settings.SttProvider == SttProvider.Groq
                    ? "Додай Groq API Key (або перемкни STT на OpenRouter) у Налаштуваннях."
                    : "Додай OpenRouter API Key у Налаштуваннях для розпізнавання мовлення.";
                LastError = missingMsg;
                StatusChanged?.Invoke("Немає ключа STT");
                return;
            }

            _teacherResampler = new AudioResampler();
            _userResampler = new AudioResampler();
            _teacherVad = new EnergySpeechVad(isLoopback: true);
            _userVad = new EnergySpeechVad(isLoopback: false);

            _teacherAccumulator = new VadSpeechAccumulator(
                pcm => _teacherVad.ScoreFrames(pcm),
                LiveVadOptions);
            _userAccumulator = new VadSpeechAccumulator(
                pcm => _userVad.ScoreFrames(pcm),
                LiveVadOptions);

            _workChannel = Channel.CreateUnbounded<TranscriptionWorkItem>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

            _runCts = new CancellationTokenSource();
            CancellationToken runToken = _runCts.Token;

            var activeClient = settings.SttProvider == SttProvider.Groq
                ? _groqClient
                : _openRouterClient;

            _workerTask = Task.Run(
                () => RunTranscriptionWorkerAsync(_workChannel.Reader, activeClient, _activeSettings, runToken),
                runToken);
            _idleTimerTask = Task.Run(() => RunIdleTimeoutLoopAsync(runToken), runToken);

            bool startedAny = false;
            if (settings.CaptureSystemAudio)
            {
                startedAny |= TryStartLoopbackCapture(settings.LoopbackDeviceId);
            }

            _lastMicrophoneDeviceId = settings.MicrophoneDeviceId;
            if (settings.CaptureMicrophone)
            {
                startedAny |= TryStartMicrophoneCapture(settings.MicrophoneDeviceId);
            }

            if (!startedAny && (settings.CaptureSystemAudio || settings.CaptureMicrophone))
            {
                ReportError("Не вдалося запустити жоден аудіопристрій. Перевір налаштування звуку.");
                await StopCoreAsync().ConfigureAwait(false);
                StatusChanged?.Invoke("Помилка аудіопристрою");
                return;
            }

            _isPaused = false;
            _suppressMicDuringSystemAudio = settings.SuppressMicDuringSystemAudio;
            _microphoneEnabled = settings.CaptureMicrophone;
            Interlocked.Exchange(ref _lastSystemAudioActiveTicks, long.MinValue / 2);
            _isRunning = true;
            StatusChanged?.Invoke($"Слухаю ({ActiveBackend})");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            StatusChanged?.Invoke("Зупинено");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void SetPaused(bool paused)
    {
        _isPaused = paused;

        if (paused)
        {
            _teacherAccumulator?.Reset();
            _userAccumulator?.Reset();
            _teacherResampler?.Reset();
            _userResampler?.Reset();
            _teacherVad?.Reset();
            _userVad?.Reset();
        }

        if (_isRunning)
        {
            StatusChanged?.Invoke(paused ? "Пауза" : $"Слухаю ({ActiveBackend})");
        }
    }

    public void SetMicrophoneEnabled(bool enabled)
    {
        _microphoneEnabled = enabled;
        if (!enabled)
        {
            _userAccumulator?.Reset();
            _userResampler?.Reset();
            _userVad?.Reset();
        }
        else if (_isRunning && _microphoneCapture is null)
        {
            TryStartMicrophoneCapture(_lastMicrophoneDeviceId);
        }
    }

    public void SetSuppressMicDuringSystemAudio(bool suppress)
    {
        _suppressMicDuringSystemAudio = suppress;
    }

    public void ResetSession()
    {
        long nextSession = Interlocked.Increment(ref _sessionId);

        CancellationTokenSource? ctsToCancel;
        lock (_sttCtsLock)
        {
            ctsToCancel = _activeSttCts;
        }

        if (ctsToCancel is not null)
        {
            try
            {
                ctsToCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed and disposed by TranscribeBatchAsync
            }
        }

        _teacherAccumulator?.Reset();
        _userAccumulator?.Reset();
        _teacherResampler?.Reset();
        _userResampler?.Reset();
        _teacherVad?.Reset();
        _userVad?.Reset();

        _workChannel?.Writer.TryWrite(TranscriptionWorkItem.CreateSessionReset(nextSession));
    }

    public async Task FlushPendingSpeechAsync(CancellationToken ct = default)
    {
        if (!_isRunning || _isPaused)
        {
            return;
        }

        Channel<TranscriptionWorkItem>? channel = _workChannel;
        if (channel is null)
        {
            return;
        }

        long sessionId = Volatile.Read(ref _sessionId);

        float[]? teacherTail = _teacherAccumulator?.ForceFlush();
        bool enqueuedAny = false;
        if (teacherTail is { Length: > 0 })
        {
            EnqueueSegment(channel, SpeakerChannel.Teacher, teacherTail, isForced: true, sessionId);
            enqueuedAny = true;
        }

        float[]? userTail = _microphoneEnabled ? _userAccumulator?.ForceFlush() : null;
        if (userTail is { Length: > 0 })
        {
            EnqueueSegment(channel, SpeakerChannel.User, userTail, isForced: true, sessionId);
            enqueuedAny = true;
        }

        // Fast-path: if no new speech tail was flushed and no STT call is in-flight,
        // return immediately (0 ms wait) so the LLM request fires at once.
        if (!enqueuedAny && Volatile.Read(ref _inFlightSttItems) == 0)
        {
            return;
        }

        var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!channel.Writer.TryWrite(TranscriptionWorkItem.CreateBarrier(barrier, sessionId)))
        {
            return;
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(FlushWaitTimeout);

        try
        {
            await barrier.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Do not block AskNow beyond the flush timeout.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopCoreAsync().ConfigureAwait(false);

            if (_ownsSttClients)
            {
                (_groqClient as IDisposable)?.Dispose();
                (_openRouterClient as IDisposable)?.Dispose();
            }
        }
        finally
        {
            _lifecycleLock.Release();
            _lifecycleLock.Dispose();
        }
    }

    private bool TryStartLoopbackCapture(string? deviceId)
    {
        try
        {
            MMDevice? device = FindDevice(DataFlow.Render, deviceId, Role.Multimedia);
            if (device is null)
            {
                ReportError("Не знайдено пристрій відтворення для системного звуку.");
                return false;
            }

            _loopbackDevice = device;
            var capture = new WasapiLoopbackCapture(device);
            capture.DataAvailable += OnLoopbackDataAvailable;
            capture.RecordingStopped += OnLoopbackRecordingStopped;
            capture.StartRecording();
            _loopbackCapture = capture;
            return true;
        }
        catch (Exception ex)
        {
            ReportError($"Помилка захоплення системного звуку: {ex.Message}");
            _loopbackDevice?.Dispose();
            _loopbackDevice = null;
            return false;
        }
    }

    private bool TryStartMicrophoneCapture(string? deviceId)
    {
        try
        {
            MMDevice? device = FindDevice(DataFlow.Capture, deviceId, Role.Communications, Role.Multimedia);
            if (device is null)
            {
                ReportError("Не знайдено мікрофон для запису.");
                return false;
            }

            _microphoneDevice = device;
            var capture = new WasapiCapture(device);
            capture.DataAvailable += OnMicrophoneDataAvailable;
            capture.RecordingStopped += OnMicrophoneRecordingStopped;
            capture.StartRecording();
            _microphoneCapture = capture;
            return true;
        }
        catch (Exception ex)
        {
            ReportError($"Помилка захоплення мікрофона: {ex.Message}");
            _microphoneDevice?.Dispose();
            _microphoneDevice = null;
            return false;
        }
    }

    private void OnLoopbackDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isRunning || _isPaused || e.BytesRecorded <= 0)
        {
            return;
        }

        WasapiLoopbackCapture? capture = _loopbackCapture;
        AudioResampler? resampler = _teacherResampler;
        VadSpeechAccumulator? accumulator = _teacherAccumulator;
        Channel<TranscriptionWorkItem>? channel = _workChannel;

        if (capture is null || resampler is null || accumulator is null || channel is null)
        {
            return;
        }

        ProcessCapturedBuffer(SpeakerChannel.Teacher, e.Buffer, e.BytesRecorded, capture.WaveFormat, resampler, accumulator, channel);
    }

    private void OnMicrophoneDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isRunning || _isPaused || !_microphoneEnabled || e.BytesRecorded <= 0)
        {
            return;
        }

        WasapiCapture? capture = _microphoneCapture;
        AudioResampler? resampler = _userResampler;
        VadSpeechAccumulator? accumulator = _userAccumulator;
        Channel<TranscriptionWorkItem>? channel = _workChannel;

        if (capture is null || resampler is null || accumulator is null || channel is null)
        {
            return;
        }

        if (_suppressMicDuringSystemAudio && _loopbackCapture is not null && IsSystemAudioEchoGateActive())
        {
            if (accumulator.ActiveSpeechFrames < EchoAbortMaxMicSpeechFrames)
            {
                accumulator.Reset();
                _userVad?.Reset();
            }

            return;
        }

        ProcessCapturedBuffer(SpeakerChannel.User, e.Buffer, e.BytesRecorded, capture.WaveFormat, resampler, accumulator, channel);
    }

    private void ProcessCapturedBuffer(
        SpeakerChannel speaker,
        byte[] buffer,
        int bytesRecorded,
        WaveFormat format,
        AudioResampler resampler,
        VadSpeechAccumulator accumulator,
        Channel<TranscriptionWorkItem> channel)
    {
        try
        {
            float[] pcm16k = resampler.Process(buffer, bytesRecorded, format);
            if (pcm16k.Length == 0)
            {
                return;
            }

            if (speaker == SpeakerChannel.Teacher)
            {
                if (ComputeRms(pcm16k) >= SystemAudioActiveRmsThreshold)
                {
                    Interlocked.Exchange(ref _lastSystemAudioActiveTicks, Environment.TickCount64);
                }
            }

            IReadOnlyList<float[]> segments = accumulator.Feed(pcm16k, DateTimeOffset.UtcNow);

            if (speaker == SpeakerChannel.Teacher && accumulator.IsInSpeech)
            {
                Interlocked.Exchange(ref _lastSystemAudioActiveTicks, Environment.TickCount64);
            }

            for (int i = 0; i < segments.Count; i++)
            {
                EnqueueSegment(channel, speaker, segments[i]);
            }
        }
        catch (Exception ex)
        {
            ReportError($"Помилка обробки аудіо ({speaker}): {ex.Message}");
        }
    }

    private bool IsSystemAudioEchoGateActive()
    {
        if (_teacherAccumulator?.IsInSpeech == true)
        {
            return true;
        }

        long lastTicks = Interlocked.Read(ref _lastSystemAudioActiveTicks);
        return (Environment.TickCount64 - lastTicks) <= EchoGateHoldMs;
    }

    internal static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0f;
        }

        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }

        return (float)Math.Sqrt(sumSq / samples.Length);
    }

    private void OnLoopbackRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null && _isRunning)
        {
            ReportError($"Захоплення системного звуку перервано: {e.Exception.Message}");
        }
    }

    private void OnMicrophoneRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null && _isRunning)
        {
            ReportError($"Захоплення мікрофона перервано: {e.Exception.Message}");
        }
    }

    private async Task RunIdleTimeoutLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(IdleCheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (!_isRunning || _isPaused)
                {
                    continue;
                }

                Channel<TranscriptionWorkItem>? channel = _workChannel;
                if (channel is null)
                {
                    continue;
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;

                float[]? teacherIdle = _teacherAccumulator?.CheckIdleTimeout(now);
                if (teacherIdle is { Length: > 0 })
                {
                    EnqueueSegment(channel, SpeakerChannel.Teacher, teacherIdle);
                }

                float[]? userIdle = _userAccumulator?.CheckIdleTimeout(now);
                if (userIdle is { Length: > 0 })
                {
                    EnqueueSegment(channel, SpeakerChannel.User, userIdle);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private async Task RunTranscriptionWorkerAsync(
        ChannelReader<TranscriptionWorkItem> reader,
        ICloudSttClient sttClient,
        AppSettings settingsSnapshot,
        CancellationToken ct)
    {
        var batchQueue = new SttSegmentBatchQueue();
        var pendingBarriers = new List<TaskCompletionSource<bool>>();
        long lastSendTicks = long.MinValue / 2;
        long workerSessionId = Volatile.Read(ref _sessionId);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                DrainAvailableWorkItems(reader, batchQueue, pendingBarriers, ref workerSessionId);

                // AskNow / FlushPendingSpeechAsync bypasses pacing & coalescing immediately so LLM answers stay instant.
                if (pendingBarriers.Count > 0)
                {
                    while (batchQueue.TryDequeue(out var forcedBatch))
                    {
                        if (Volatile.Read(ref _sessionId) != workerSessionId)
                        {
                            Interlocked.Add(ref _inFlightSttItems, -forcedBatch.SourceSegmentCount);
                            break;
                        }

                        lastSendTicks = Environment.TickCount64;
                        bool keepRunning = await TranscribeBatchAsync(forcedBatch, workerSessionId, sttClient, settingsSnapshot, ct)
                            .ConfigureAwait(false);
                        if (!keepRunning)
                        {
                            return;
                        }
                    }

                    bool sessionStillValid = Volatile.Read(ref _sessionId) == workerSessionId;
                    CompleteBarriers(pendingBarriers, result: sessionStillValid);
                    continue;
                }

                if (batchQueue.TryPeekHead(out _, out int totalSamples, out long firstEnqueuedTicks))
                {
                    long minIntervalMs = Math.Max(0, (long)(MinRequestIntervalOverride ?? MinSttRequestInterval).TotalMilliseconds);
                    int targetSamples = Math.Max(0, AdaptiveCoalesceTargetSamples);
                    long maxHoldMs = Math.Max(0, (long)AdaptiveCoalesceMaxWait.TotalMilliseconds);

                    long nowTicks = Environment.TickCount64;
                    long remainingPaceMs = Math.Max(0, minIntervalMs - (nowTicks - lastSendTicks));
                    long remainingCoalesceMs = (batchQueue.PendingBatchCount > 1 || totalSamples >= targetSamples)
                        ? 0
                        : Math.Max(0, maxHoldMs - (nowTicks - firstEnqueuedTicks));
                    long waitMs = Math.Max(remainingPaceMs, remainingCoalesceMs);

                    if (waitMs <= 0)
                    {
                        if (batchQueue.TryDequeue(out var readyBatch))
                        {
                            if (Volatile.Read(ref _sessionId) != workerSessionId)
                            {
                                Interlocked.Add(ref _inFlightSttItems, -readyBatch.SourceSegmentCount);
                                continue;
                            }

                            lastSendTicks = Environment.TickCount64;
                            bool keepRunning = await TranscribeBatchAsync(readyBatch, workerSessionId, sttClient, settingsSnapshot, ct)
                                .ConfigureAwait(false);
                            if (!keepRunning)
                            {
                                return;
                            }
                        }

                        continue;
                    }

                    // Adaptive coalescing + pacing window: wait for new segments, speaker switch, AskNow barriers, or timeout.
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter((int)Math.Min(waitMs, int.MaxValue));
                    try
                    {
                        bool hasMore = await reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false);
                        if (!hasMore)
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Coalescing/pacing interval elapsed — loop will re-check and transmit if ready.
                    }

                    continue;
                }

                if (!await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        finally
        {
            int droppedFromBatches = batchQueue.Clear();
            if (droppedFromBatches > 0)
            {
                Interlocked.Add(ref _inFlightSttItems, -droppedFromBatches);
            }

            CompleteBarriers(pendingBarriers, result: false);

            while (reader.TryRead(out TranscriptionWorkItem leftover))
            {
                if (leftover.Audio is not null)
                {
                    Interlocked.Decrement(ref _inFlightSttItems);
                }

                leftover.Barrier?.TrySetResult(false);
            }
        }
    }

    private void DrainAvailableWorkItems(
        ChannelReader<TranscriptionWorkItem> reader,
        SttSegmentBatchQueue batchQueue,
        List<TaskCompletionSource<bool>> pendingBarriers,
        ref long workerSessionId)
    {
        long currentSessionId = Volatile.Read(ref _sessionId);

        while (reader.TryRead(out TranscriptionWorkItem item))
        {
            if (item.IsSessionReset)
            {
                if (item.SessionId > workerSessionId)
                {
                    workerSessionId = item.SessionId;
                }

                int dropped = batchQueue.Clear();
                if (dropped > 0)
                {
                    Interlocked.Add(ref _inFlightSttItems, -dropped);
                }

                CompleteBarriers(pendingBarriers, result: false);
                currentSessionId = Volatile.Read(ref _sessionId);
                continue;
            }

            if (item.SessionId < currentSessionId)
            {
                if (item.Audio is not null)
                {
                    Interlocked.Decrement(ref _inFlightSttItems);
                }

                item.Barrier?.TrySetResult(false);
                continue;
            }

            if (item.SessionId > workerSessionId)
            {
                int dropped = batchQueue.Clear();
                if (dropped > 0)
                {
                    Interlocked.Add(ref _inFlightSttItems, -dropped);
                }

                CompleteBarriers(pendingBarriers, result: false);
                workerSessionId = item.SessionId;
            }

            if (item.Barrier is not null)
            {
                pendingBarriers.Add(item.Barrier);
                continue;
            }

            if (item.Audio is null)
            {
                continue;
            }

            bool tooShort = item.IsForced
                ? item.Audio.Length == 0
                : item.Audio.Length < MinSegmentSamplesToTranscribe;

            if (tooShort || ComputeRms(item.Audio) < MinSegmentRmsToTranscribe)
            {
                Interlocked.Decrement(ref _inFlightSttItems);
                continue;
            }

            batchQueue.Enqueue(item.Channel, item.Audio);
        }

        long latestSessionId = Volatile.Read(ref _sessionId);
        if (workerSessionId < latestSessionId)
        {
            int dropped = batchQueue.Clear();
            if (dropped > 0)
            {
                Interlocked.Add(ref _inFlightSttItems, -dropped);
            }

            CompleteBarriers(pendingBarriers, result: false);
            workerSessionId = latestSessionId;
        }
    }

    private async Task<bool> TranscribeBatchAsync(
        SttSegmentBatch batch,
        long batchSessionId,
        ICloudSttClient sttClient,
        AppSettings settingsSnapshot,
        CancellationToken ct)
    {
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_sttCtsLock)
            {
                if (batchSessionId != Volatile.Read(ref _sessionId))
                {
                    return true;
                }

                _activeSttCts = linkedCts;
            }

            try
            {
                byte[] wavBytes = Pcm16WavEncoder.Encode(batch.Audio);
                string rawText = await sttClient
                    .TranscribeWavAsync(wavBytes, settingsSnapshot, linkedCts.Token)
                    .ConfigureAwait(false);

                if (batchSessionId != Volatile.Read(ref _sessionId))
                {
                    return true;
                }

                string cleaned = CleanTranscriptText(rawText);
                if (!string.IsNullOrEmpty(cleaned) && !WhisperHallucinationFilter.IsLikelyHallucination(cleaned))
                {
                    UtteranceTranscribed?.Invoke(batch.Channel, cleaned);
                }

                return true;
            }
            finally
            {
                lock (_sttCtsLock)
                {
                    if (ReferenceEquals(_activeSttCts, linkedCts))
                    {
                        _activeSttCts = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            // Session was reset — abort this in-flight STT request while keeping the worker alive.
            return true;
        }
        catch (Exception ex)
        {
            if (batchSessionId == Volatile.Read(ref _sessionId))
            {
                ReportError(ex.Message);
            }

            return true;
        }
        finally
        {
            Interlocked.Add(ref _inFlightSttItems, -batch.SourceSegmentCount);
        }
    }

    private static void CompleteBarriers(List<TaskCompletionSource<bool>> barriers, bool result)
    {
        for (int i = 0; i < barriers.Count; i++)
        {
            barriers[i].TrySetResult(result);
        }

        barriers.Clear();
    }

    private async Task StopCoreAsync()
    {
        _isRunning = false;
        _isPaused = false;

        StopAndDisposeCapture(ref _loopbackCapture, OnLoopbackDataAvailable, OnLoopbackRecordingStopped);
        StopAndDisposeCapture(ref _microphoneCapture, OnMicrophoneDataAvailable, OnMicrophoneRecordingStopped);

        _loopbackDevice?.Dispose();
        _loopbackDevice = null;
        _microphoneDevice?.Dispose();
        _microphoneDevice = null;

        _workChannel?.Writer.TryComplete();

        if (_runCts is not null)
        {
            try
            {
                _runCts.Cancel();
            }
            catch
            {
                // Ignore cancellation exceptions
            }
        }

        if (_idleTimerTask is not null)
        {
            await AwaitWithTimeoutAsync(_idleTimerTask, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            _idleTimerTask = null;
        }

        if (_workerTask is not null)
        {
            await AwaitWithTimeoutAsync(_workerTask, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            _workerTask = null;
        }

        _runCts?.Dispose();
        _runCts = null;
        _workChannel = null;

        Interlocked.Exchange(ref _inFlightSttItems, 0);
        _teacherAccumulator = null;
        _userAccumulator = null;
        _teacherVad = null;
        _userVad = null;
        _teacherResampler = null;
        _userResampler = null;
    }

    private static void StopAndDisposeCapture<T>(
        ref T? capture,
        EventHandler<WaveInEventArgs> dataHandler,
        EventHandler<StoppedEventArgs> stoppedHandler)
        where T : class, IWaveIn, IDisposable
    {
        T? instance = capture;
        capture = null;
        if (instance is null)
        {
            return;
        }

        try
        {
            instance.DataAvailable -= dataHandler;
            instance.RecordingStopped -= stoppedHandler;
            instance.StopRecording();
        }
        catch
        {
            // Device may already be stopped or disconnected
        }
        finally
        {
            try
            {
                instance.Dispose();
            }
            catch
            {
                // Ignore dispose errors on disconnected WASAPI endpoints
            }
        }
    }

    private static async Task AwaitWithTimeoutAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            // Ignore cancellation/timeout during teardown
        }
    }

    internal void EnqueueSegmentForTesting(SpeakerChannel speaker, float[] audio, bool isForced = false)
    {
        Channel<TranscriptionWorkItem>? channel = _workChannel;
        if (channel is not null)
        {
            EnqueueSegment(channel, speaker, audio, isForced);
        }
    }

    private void EnqueueSegment(
        Channel<TranscriptionWorkItem> channel,
        SpeakerChannel speaker,
        float[] audio,
        bool isForced = false,
        long? sessionIdOverride = null)
    {
        long sessionId = sessionIdOverride ?? Volatile.Read(ref _sessionId);
        Interlocked.Increment(ref _inFlightSttItems);
        if (!channel.Writer.TryWrite(new TranscriptionWorkItem(speaker, audio, null, sessionId, isForced)))
        {
            Interlocked.Decrement(ref _inFlightSttItems);
        }
    }

    private void ReportError(string message)
    {
        LastError = message;
        ErrorOccurred?.Invoke(message);
    }

    private static IReadOnlyList<AudioDeviceInfo> EnumerateDevices(DataFlow flow, params Role[] defaultRoles)
    {
        var result = new List<AudioDeviceInfo>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;

            foreach (Role role in defaultRoles)
            {
                try
                {
                    using MMDevice def = enumerator.GetDefaultAudioEndpoint(flow, role);
                    defaultId = def.ID;
                    break;
                }
                catch (COMException)
                {
                    // Try next role
                }
            }

            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (device)
                {
                    result.Add(new AudioDeviceInfo(
                        Id: device.ID,
                        Name: device.FriendlyName,
                        IsDefault: string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
                }
            }
        }
        catch (COMException)
        {
            // No audio service or devices available
        }
        catch (Exception)
        {
            // Graceful fallback
        }

        return result;
    }

    private static MMDevice? FindDevice(DataFlow flow, string? preferredId, params Role[] defaultRoles)
    {
        using var enumerator = new MMDeviceEnumerator();

        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            try
            {
                MMDevice specific = enumerator.GetDevice(preferredId);
                if (specific.State == DeviceState.Active && specific.DataFlow == flow)
                {
                    return specific;
                }

                specific.Dispose();
            }
            catch (COMException)
            {
                // Fall back to default device if saved device was unplugged
            }
        }

        foreach (Role role in defaultRoles)
        {
            try
            {
                return enumerator.GetDefaultAudioEndpoint(flow, role);
            }
            catch (COMException)
            {
                // Try next role
            }
        }

        return null;
    }

    public static string CleanTranscriptText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        bool prevWhitespace = true;
        bool hasAlphanumeric = false;

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsWhiteSpace(c))
            {
                if (!prevWhitespace)
                {
                    sb.Append(' ');
                    prevWhitespace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevWhitespace = false;
                if (char.IsLetterOrDigit(c))
                {
                    hasAlphanumeric = true;
                }
            }
        }

        if (!hasAlphanumeric)
        {
            return string.Empty;
        }

        string trimmed = sb.ToString().Trim();
        if (trimmed.Equals("[BLANK_AUDIO]", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("(silence)", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("[silence]", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return trimmed;
    }

    private readonly record struct TranscriptionWorkItem(
        SpeakerChannel Channel,
        float[]? Audio,
        TaskCompletionSource<bool>? Barrier,
        long SessionId,
        bool IsForced = false,
        bool IsSessionReset = false)
    {
        public static TranscriptionWorkItem CreateBarrier(TaskCompletionSource<bool> barrier, long sessionId) =>
            new(SpeakerChannel.Teacher, null, barrier, sessionId, IsForced: false, IsSessionReset: false);

        public static TranscriptionWorkItem CreateSessionReset(long sessionId) =>
            new(SpeakerChannel.Teacher, null, null, sessionId, IsForced: false, IsSessionReset: true);
    }
}
