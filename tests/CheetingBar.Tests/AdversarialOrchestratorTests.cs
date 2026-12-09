using CheetingBar.Core.Bridge;
using CheetingBar.Core.Config;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;
using CheetingBar.Core.Orchestration;

namespace CheetingBar.Tests;

/// <summary>
/// Adversarial tests for AssistantOrchestrator: ask re-entrancy, failure recovery,
/// provider switching, settings-driven restarts and event routing.
/// </summary>
public sealed class AdversarialOrchestratorTests
{
    [Fact]
    public async Task ConcurrentAskNowSendsOnlyOneRequest()
    {
        await using var h = Harness.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OpenRouter.OnSend = async (_, _, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return "req-id";
        };

        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "question");

        var first = h.Orchestrator.AskNowAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = h.Orchestrator.AskNowAsync();
        await second.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(h.OpenRouter.SentAsks);

        release.TrySetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(h.OpenRouter.SentAsks);
    }

    [Fact]
    public async Task FailedSendDoesNotMarkTranscriptAsSent_SoRetryResendsIt()
    {
        await using var h = Harness.Create();
        int attempts = 0;
        h.OpenRouter.OnSend = (_, _, _) =>
        {
            attempts++;
            return attempts == 1
                ? Task.FromException<string>(new InvalidOperationException("network down"))
                : Task.FromResult("req-id");
        };

        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "uniquely-worded question");
        await h.Orchestrator.AskNowAsync();

        Assert.Contains(h.Errors, e => e.Contains("network down"));
        Assert.False(h.Orchestrator.IsStreaming);

        await h.Orchestrator.AskNowAsync();

        Assert.Equal(2, attempts);
        Assert.Equal(2, h.OpenRouter.SentAsks.Count);
        Assert.Contains("uniquely-worded question", h.OpenRouter.SentAsks[1].Prompt);
        Assert.True(h.OpenRouter.SentAsks[1].IsNewSession);
    }

    [Fact]
    public async Task FlushFailureIsReportedButAskStillProceeds()
    {
        await using var h = Harness.Create();
        h.Audio.ThrowOnFlush = new InvalidOperationException("flush broke");
        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "question");

        await h.Orchestrator.AskNowAsync();

        Assert.Contains(h.Errors, e => e.Contains("flush broke"));
        Assert.Single(h.OpenRouter.SentAsks);
    }

    [Fact]
    public async Task FlushCancellationAbortsAskAndReleasesTheGate()
    {
        await using var h = Harness.Create();
        h.Audio.ThrowOnFlush = new OperationCanceledException();
        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "question");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Orchestrator.AskNowAsync());
        Assert.Empty(h.OpenRouter.SentAsks);

        h.Audio.ThrowOnFlush = null;
        await h.Orchestrator.AskNowAsync();
        Assert.Single(h.OpenRouter.SentAsks);
    }

    [Fact]
    public async Task StartNewChatPurgesBufferEvenWhenBridgeFails()
    {
        await using var h = Harness.Create();
        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "old question");
        h.OpenRouter.ThrowOnNewChat = new InvalidOperationException("new chat exploded");

        await h.Orchestrator.StartNewChatAsync();

        Assert.Contains(h.Errors, e => e.Contains("new chat exploded"));
        Assert.Contains(h.Answers, a => a.IsFinal && a.FullText == string.Empty);

        await h.Orchestrator.AskNowAsync();
        Assert.Empty(h.OpenRouter.SentAsks);
        Assert.Contains(h.Errors, e => e.Contains("немає розпізнаних реплік", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task StartNewChatReportsUnacknowledgedNewChat()
    {
        await using var h = Harness.Create();
        h.OpenRouter.NewChatOk = false;

        await h.Orchestrator.StartNewChatAsync();

        Assert.Equal(1, h.OpenRouter.NewChatCalls);
        Assert.Contains(h.Errors, e => e.Contains("не вдалося підтвердити"));
    }

    [Fact]
    public async Task TogglePauseMicrophoneAndCycleModeBehaveAndRaiseEvents()
    {
        await using var h = Harness.Create();
        var modes = new List<AnswerMode>();
        var audioStatuses = new List<string>();
        h.Orchestrator.ModeChanged += m => { lock (modes) { modes.Add(m); } };
        h.Orchestrator.AudioStatusChanged += s => { lock (audioStatuses) { audioStatuses.Add(s); } };

        h.Orchestrator.TogglePause();
        Assert.True(h.Audio.IsPaused);
        h.Orchestrator.TogglePause();
        Assert.False(h.Audio.IsPaused);
        Assert.Contains("Пауза", audioStatuses);

        Assert.False(h.Orchestrator.ToggleMicrophone());
        Assert.False(h.Audio.MicrophoneEnabled);
        Assert.False(h.Store.Load().CaptureMicrophone);

        Assert.True(h.Orchestrator.ToggleMicrophone());
        Assert.True(h.Audio.MicrophoneEnabled);
        Assert.True(h.Store.Load().CaptureMicrophone);

        Assert.Equal(AnswerMode.Detailed, h.Orchestrator.CycleMode());
        Assert.Equal(AnswerMode.Code, h.Orchestrator.CycleMode());
        Assert.Equal(AnswerMode.Short, h.Orchestrator.CycleMode());
        Assert.Equal(new[] { AnswerMode.Detailed, AnswerMode.Code, AnswerMode.Short }, modes);
    }

    [Fact]
    public async Task UpdateSettingsRestartsAudioOnlyWhenAudioConfigurationChanged()
    {
        await using var h = Harness.Create();
        await h.Orchestrator.StartAsync();
        Assert.Equal(1, h.Audio.StartCount);

        var overlayOnly = h.Orchestrator.Settings.Clone();
        overlayOnly.OverlayOpacity = 0.5;
        await h.Orchestrator.UpdateSettingsAsync(overlayOnly);
        Assert.Equal(1, h.Audio.StartCount);
        Assert.Equal(0, h.Audio.StopCount);

        var sttChanged = h.Orchestrator.Settings.Clone();
        sttChanged.SttLanguage = "en";
        await h.Orchestrator.UpdateSettingsAsync(sttChanged);
        Assert.Equal(2, h.Audio.StartCount);
        Assert.Equal(1, h.Audio.StopCount);

        var micOff = h.Orchestrator.Settings.Clone();
        micOff.CaptureMicrophone = false;
        await h.Orchestrator.UpdateSettingsAsync(micOff);
        Assert.Equal(2, h.Audio.StartCount);
        Assert.False(h.Audio.MicrophoneEnabled);

        var micOn = h.Orchestrator.Settings.Clone();
        micOn.CaptureMicrophone = true;
        await h.Orchestrator.UpdateSettingsAsync(micOn);
        Assert.Equal(3, h.Audio.StartCount);
        Assert.True(h.Audio.MicrophoneEnabled);
    }

    [Fact]
    public async Task BlankUtterancesAreIgnoredButRealOnesRaiseTranscriptAdded()
    {
        await using var h = Harness.Create();
        var added = new List<TranscriptEntry>();
        h.Orchestrator.TranscriptAdded += e => { lock (added) { added.Add(e); } };

        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "");
        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "   ");
        h.Audio.EmitUtterance(SpeakerChannel.Teacher, "real question");

        Assert.Single(added);
        Assert.Equal("real question", added[0].Text);
        Assert.Equal("[Викладач]", added[0].SpeakerLabel);
    }

    [Fact]
    public async Task AudioEventsAreForwarded()
    {
        await using var h = Harness.Create();
        var statuses = new List<string>();
        var errors = new List<string>();
        h.Orchestrator.AudioStatusChanged += s => { lock (statuses) { statuses.Add(s); } };
        h.Orchestrator.ErrorOccurred += e => { lock (errors) { errors.Add(e); } };

        h.Audio.RaiseStatus("listening");
        h.Audio.RaiseError("audio boom");

        Assert.Contains("listening", statuses);
        Assert.Contains("audio boom", errors);
    }

    [Fact]
    public async Task EventsFromInactiveBridgeAreIgnored()
    {
        await using var h = Harness.Create(provider: LlmProvider.Groq);
        int answers = 0;
        int errors = 0;
        h.Orchestrator.AnswerUpdated += _ => Interlocked.Increment(ref answers);
        h.Orchestrator.ErrorOccurred += _ => Interlocked.Increment(ref errors);

        h.OpenRouter.RaiseAnswer(new AnswerStreamUpdate("x", "inactive", false));
        h.OpenRouter.RaiseError("x", "CODE", "inactive error");
        h.OpenRouter.RaiseStatus(BridgeStatus.Initial);

        Assert.Equal(0, Volatile.Read(ref answers));
        Assert.Equal(0, Volatile.Read(ref errors));

        h.Groq.RaiseAnswer(new AnswerStreamUpdate("y", "active", true));
        Assert.Equal(1, Volatile.Read(ref answers));
    }

    [Fact]
    public async Task SwitchingProviderWiresEventsAndPersistsTheChoice()
    {
        await using var h = Harness.Create(provider: LlmProvider.OpenRouter);
        await h.Orchestrator.StartAsync();
        var providers = new List<LlmProvider>();
        h.Orchestrator.ProviderChanged += p => { lock (providers) { providers.Add(p); } };

        await h.Orchestrator.SwitchProviderAsync(LlmProvider.Groq);

        Assert.Equal(LlmProvider.Groq, h.Orchestrator.CurrentProvider);
        Assert.Equal(1, h.OpenRouter.StopCount);
        Assert.Equal(1, h.Groq.StartCount);
        Assert.Equal(LlmProvider.Groq, h.Store.Load().Provider);

        // Switching to the same provider is a no-op for events/startup.
        await h.Orchestrator.SwitchProviderAsync(LlmProvider.Groq);
        Assert.Single(providers);
        Assert.Equal(1, h.Groq.StartCount);
    }

    [Fact]
    public async Task DisposeStopsAudioAndBridgesAndBlocksFurtherUse()
    {
        var h = Harness.Create();
        await h.Orchestrator.StartAsync();

        await h.Orchestrator.DisposeAsync();
        await h.Orchestrator.DisposeAsync();

        Assert.True(h.Audio.StopCount >= 1);
        Assert.True(h.Audio.Disposed);
        Assert.True(h.Groq.Stopped);
        Assert.True(h.OpenRouter.Stopped);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => h.Orchestrator.AskNowAsync());
        await h.CleanupAsync();
    }

    [Fact]
    public async Task StartSurfacesAudioFailureButStillStartsBridge()
    {
        await using var h = Harness.Create();
        h.Audio.ThrowOnStart = new InvalidOperationException("WASAPI missing");

        await h.Orchestrator.StartAsync();

        Assert.True(h.OpenRouter.Started);
        Assert.Contains(h.Errors, e => e.Contains("WASAPI missing"));
    }

    // ------------------------------------------------------------------
    // Harness & fakes
    // ------------------------------------------------------------------

    private sealed class Harness : IAsyncDisposable
    {
        public string Dir { get; }
        public SettingsStore Store { get; }
        public FakeAudio Audio { get; } = new();
        public FakeLlmBridge Groq { get; } = new();
        public FakeLlmBridge OpenRouter { get; } = new();
        public FakeCatalog Catalog { get; } = new();
        public AssistantOrchestrator Orchestrator { get; }
        public List<string> Errors { get; } = new();
        public List<AnswerStreamUpdate> Answers { get; } = new();

        private Harness(LlmProvider provider, Action<AppSettings>? customize)
        {
            Dir = Path.Combine(Path.GetTempPath(), $"cheetingbar-orch-adv-{Guid.NewGuid():N}");
            Store = new SettingsStore(Path.Combine(Dir, "settings.json"));
            var settings = new AppSettings
            {
                Provider = provider,
                OpenRouterApiKey = "sk-or-test",
                GroqApiKey = "gsk_test"
            };
            customize?.Invoke(settings);
            Store.Save(settings);

            Orchestrator = new AssistantOrchestrator(Audio, Groq, OpenRouter, Store, Catalog);
            Orchestrator.ErrorOccurred += e => { lock (Errors) { Errors.Add(e); } };
            Orchestrator.AnswerUpdated += a => { lock (Answers) { Answers.Add(a); } };
        }

        public static Harness Create(
            LlmProvider provider = LlmProvider.OpenRouter,
            Action<AppSettings>? customize = null) => new(provider, customize);

        public async ValueTask DisposeAsync()
        {
            await Orchestrator.DisposeAsync();
            await CleanupAsync();
        }

        public Task CleanupAsync()
        {
            try
            {
                if (Directory.Exists(Dir))
                {
                    Directory.Delete(Dir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeAudio : ISpeechTranscriptionPipeline
    {
        public bool IsRunning { get; private set; }
        public bool IsPaused { get; private set; }
        public bool MicrophoneEnabled { get; private set; } = true;
        public bool Disposed { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int FlushCount { get; private set; }
        public Exception? ThrowOnStart { get; set; }
        public Exception? ThrowOnFlush { get; set; }
        public Action? OnFlush { get; set; }
        public string ActiveBackend => "FakeBackend";
        public string? LastError { get; private set; }

        public event Action<SpeakerChannel, string>? UtteranceTranscribed;
        public event Action<string>? StatusChanged;
        public event Action<string>? ErrorOccurred;

        public void EmitUtterance(SpeakerChannel channel, string text) => UtteranceTranscribed?.Invoke(channel, text);
        public void RaiseStatus(string status) => StatusChanged?.Invoke(status);
        public void RaiseError(string error) => ErrorOccurred?.Invoke(error);

        public IReadOnlyList<AudioDeviceInfo> GetOutputDevices() => Array.Empty<AudioDeviceInfo>();
        public IReadOnlyList<AudioDeviceInfo> GetInputDevices() => Array.Empty<AudioDeviceInfo>();

        public Task StartAsync(AppSettings settings, CancellationToken ct = default)
        {
            StartCount++;
            if (ThrowOnStart is not null)
            {
                LastError = ThrowOnStart.Message;
                ErrorOccurred?.Invoke(ThrowOnStart.Message);
                throw ThrowOnStart;
            }

            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            StopCount++;
            IsRunning = false;
            return Task.CompletedTask;
        }

        public void SetPaused(bool paused) => IsPaused = paused;

        public void SetMicrophoneEnabled(bool enabled) => MicrophoneEnabled = enabled;

        public void SetSuppressMicDuringSystemAudio(bool suppress)
        {
        }

        public Task FlushPendingSpeechAsync(CancellationToken ct = default)
        {
            FlushCount++;
            if (ThrowOnFlush is not null)
            {
                return Task.FromException(ThrowOnFlush);
            }

            OnFlush?.Invoke();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsRunning = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeLlmBridge : IOpenRouterBridge, IGroqLlmBridge
    {
        public bool Started { get; private set; }
        public bool Stopped { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public int NewChatCalls { get; private set; }
        public bool NewChatOk { get; set; } = true;
        public Exception? ThrowOnNewChat { get; set; }
        public Func<string, bool, CancellationToken, Task<string>>? OnSend { get; set; }
        public List<(string Prompt, bool IsNewSession)> SentAsks { get; } = new();
        public string ConfiguredApiKey { get; private set; } = string.Empty;
        public string ConfiguredModel { get; private set; } = string.Empty;
        public ReasoningEffortLevel ConfiguredEffort { get; private set; }
        public BridgeStatus CurrentStatusValue { get; set; } = new(
            BridgeConnectionState.Ready,
            IsConnected: true,
            ActiveModel: "fake",
            Busy: false,
            Message: "fake ready");

        public BridgeStatus CurrentStatus => CurrentStatusValue;

        public event Action<BridgeStatus>? StatusChanged;
        public event Action<AnswerStreamUpdate>? AnswerUpdated;
        public event Action<string, string, string>? ErrorReceived;

        public void Configure(string apiKey, string model, ReasoningEffortLevel reasoningEffort)
        {
            ConfiguredApiKey = apiKey;
            ConfiguredModel = model;
            ConfiguredEffort = reasoningEffort;
        }

        public Task StartAsync(CancellationToken ct = default)
        {
            Started = true;
            Stopped = false;
            StartCount++;
            StatusChanged?.Invoke(CurrentStatusValue);
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            Stopped = true;
            Started = false;
            StopCount++;
            return Task.CompletedTask;
        }

        public Task<string> SendAskAsync(string prompt, bool isNewSession, CancellationToken ct = default)
        {
            SentAsks.Add((prompt, isNewSession));
            return OnSend?.Invoke(prompt, isNewSession, ct) ?? Task.FromResult("fake-request-id");
        }

        public Task<bool> SendNewChatAsync(CancellationToken ct = default)
        {
            NewChatCalls++;
            if (ThrowOnNewChat is not null)
            {
                return Task.FromException<bool>(ThrowOnNewChat);
            }

            return Task.FromResult(NewChatOk);
        }

        public void RaiseStatus(BridgeStatus status) => StatusChanged?.Invoke(status);
        public void RaiseAnswer(AnswerStreamUpdate update) => AnswerUpdated?.Invoke(update);
        public void RaiseError(string id, string code, string message) => ErrorReceived?.Invoke(id, code, message);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCatalog : IOpenRouterModelCatalogService
    {
        public Task<OpenRouterCatalogSnapshot> GetCatalogAsync(
            string? apiKey = null, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult(OpenRouterModelCatalogService.CreateFallbackSnapshot());

        public Task<IReadOnlyList<GroqModelInfo>> GetGroqChatModelsAsync(
            string? apiKey = null, bool forceRefresh = false, CancellationToken ct = default)
            => Task.FromResult(OpenRouterModelCatalogService.CreateFallbackGroqModels());

        public Task<ApiConnectionCheckResult> TestOpenRouterKeyAsync(string apiKey, CancellationToken ct = default)
            => Task.FromResult(new ApiConnectionCheckResult(!string.IsNullOrWhiteSpace(apiKey), "OK"));

        public Task<ApiConnectionCheckResult> TestGroqKeyAsync(string apiKey, CancellationToken ct = default)
            => Task.FromResult(new ApiConnectionCheckResult(!string.IsNullOrWhiteSpace(apiKey), "OK"));
    }
}
