using System.Net;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Models;

namespace CheetingBar.Tests;

/// <summary>
/// Adversarial tests for the streaming LLM bridges (OpenRouter & Groq) driven through
/// a stub HTTP handler: SSE edge cases, error mapping, cancellation, history caps.
/// </summary>
public sealed class AdversarialLlmBridgeTests
{
    private const string OneChunkSse =
        "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\ndata: [DONE]\n";

    // ------------------------------------------------------------------
    // OpenRouterLlmBridge
    // ------------------------------------------------------------------

    [Fact]
    public async Task OpenRouterLlmBridge_RejectsEmptyPromptAndMissingKeyWithoutHttp()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called"));

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);

        await Assert.ThrowsAsync<ArgumentException>(() => bridge.SendAskAsync("   ", true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.SendAskAsync("hi", true));
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_IgnoresCommentsEmptyDataAndMalformedJson()
    {
        string sse = string.Join("\r\n", new[]
        {
            ": OPENROUTER PROCESSING",
            "event: message",
            "data:",
            "data: not-json",
            "data: {\"choices\":[]}",
            "data: {\"choices\":[{}]}",
            "data: {\"choices\":[{\"delta\":{\"reasoning\":\"hmm\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"Г\"}}]}",
            "DATA: {\"choices\":[{\"delta\":{\"content\":\"отово\"}}]}",
            "data: {\"choices\":[{\"message\":{\"content\":\" tail\"}}]}",
            "data: [DONE]",
            "data: {\"choices\":[{\"delta\":{\"content\":\"IGNORED\"}}]}",
            ""
        });

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(TestHttp.Sse(sse)));
        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        AnswerStreamUpdate? final = null;
        bridge.AnswerUpdated += u =>
        {
            if (u.IsFinal)
            {
                final = u;
            }
        };

        await bridge.SendAskAsync("q", isNewSession: true);

        Assert.NotNull(final);
        Assert.Equal("Готово tail", final!.FullText);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "недійсний")]
    [InlineData(HttpStatusCode.Forbidden, "недійсний")]
    [InlineData(HttpStatusCode.PaymentRequired, "балансу")]
    [InlineData(HttpStatusCode.TooManyRequests, "Ліміт")]
    [InlineData(HttpStatusCode.NotFound, "не доступна")]
    [InlineData(HttpStatusCode.InternalServerError, "сервер зламався")]
    public async Task OpenRouterLlmBridge_MapsHttpErrorsToFriendlyMessages(
        HttpStatusCode status, string expectedFragment)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            TestHttp.Json("""{"error":{"message":"сервер зламався"}}""", status)));

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        var errors = new List<(string RequestId, string Code, string Message)>();
        bridge.ErrorReceived += (id, code, message) => errors.Add((id, code, message));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.SendAskAsync("q", isNewSession: true));

        Assert.Contains(expectedFragment, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BridgeConnectionState.Error, bridge.CurrentStatus.State);
        Assert.Single(errors);
        Assert.Equal("OPENROUTER_ERROR", errors[0].Code);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_SurfacesStreamErrorChunk()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            TestHttp.Sse("data: {\"error\":{\"message\":\"upstream exploded\"}}\n")));

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.SendAskAsync("q", isNewSession: true));

        Assert.Contains("upstream exploded", ex.Message);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_NonSseSuccessBodyYieldsEmptyAnswerWithoutThrowing()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            TestHttp.Text("<html>proxy error page</html>")));

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        AnswerStreamUpdate? final = null;
        bridge.AnswerUpdated += u =>
        {
            if (u.IsFinal)
            {
                final = u;
            }
        };

        await bridge.SendAskAsync("q", isNewSession: true);

        Assert.NotNull(final);
        Assert.Equal(string.Empty, final!.FullText);
    }

    [Fact]
    public async Task OpenRouterLlmBridge_CapsHistoryButKeepsTheFirstTurn()
    {
        var histories = new List<string[]>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            histories.Add(doc.RootElement.GetProperty("messages").EnumerateArray()
                .Select(m => m.GetProperty("content").GetString() ?? string.Empty)
                .ToArray());
            return TestHttp.Sse(OneChunkSse);
        });

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        const int turns = 30;
        for (int i = 0; i < turns; i++)
        {
            await bridge.SendAskAsync($"prompt-{i}", isNewSession: i == 0);
        }

        Assert.Equal(turns, histories.Count);
        Assert.All(histories, h => Assert.InRange(h.Length, 1, 9));
        Assert.Equal("prompt-25", histories[^1][0]);
        Assert.Equal("prompt-29", histories[^1][^1]);

        // history must stay as strict user/assistant pairs
        for (int i = 1; i < histories[^1].Length; i += 2)
        {
            Assert.Equal("ok", histories[^1][i]);
            Assert.StartsWith("prompt-", histories[^1][i - 1]);
        }
    }

    [Fact]
    public async Task OpenRouterLlmBridge_NewAskCancelsTheInFlightRequest()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;

        var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstStarted.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            return TestHttp.Sse(OneChunkSse);
        });

        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        var first = bridge.SendAskAsync("first", isNewSession: true);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var second = bridge.SendAskAsync("second", isNewSession: false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OpenRouterLlmBridge_PreCancelledTokenDoesNotPoisonTheGate()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(TestHttp.Sse(OneChunkSse)));
        using var http = new HttpClient(handler);
        await using var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => bridge.SendAskAsync("q", isNewSession: true, cts.Token));

        await bridge.SendAskAsync("q2", isNewSession: true).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task OpenRouterLlmBridge_DisposeIsIdempotentAndBlocksFurtherUse()
    {
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TestHttp.Sse(OneChunkSse))));
        var bridge = new OpenRouterLlmBridge(http);
        bridge.Configure("sk-or-key", "test-model", ReasoningEffortLevel.Auto);
        await bridge.StartAsync();

        await bridge.DisposeAsync();
        await bridge.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => bridge.SendAskAsync("q", isNewSession: true));
    }

    // ------------------------------------------------------------------
    // GroqLlmBridge
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("qwen/qwen3-32b", ReasoningEffortLevel.Low, true, "low")]
    [InlineData("qwen/qwen3-32b", ReasoningEffortLevel.Medium, true, "medium")]
    [InlineData("qwen/qwen3-32b", ReasoningEffortLevel.High, true, "high")]
    [InlineData("qwen/qwen3-32b", ReasoningEffortLevel.None, true, "none")]
    [InlineData("qwen/qwen3-32b", ReasoningEffortLevel.Auto, false, null)]
    [InlineData("llama-3.3-70b-versatile", ReasoningEffortLevel.High, false, null)]
    [InlineData("openai/gpt-oss-120b", ReasoningEffortLevel.Medium, true, "medium")]
    public async Task GroqLlmBridge_OnlySendsReasoningEffortWhenModelSupportsIt(
        string model, ReasoningEffortLevel effort, bool expectField, string? expectedValue)
    {
        string? captured = null;
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            captured = await req.Content!.ReadAsStringAsync(ct);
            return TestHttp.Sse(OneChunkSse);
        });

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_key", model, effort);
        await bridge.StartAsync();

        await bridge.SendAskAsync("q", isNewSession: true);

        using var doc = JsonDocument.Parse(captured!);
        var root = doc.RootElement;
        Assert.Equal(model, root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(0.35, root.GetProperty("temperature").GetDouble(), precision: 5);
        Assert.Equal(1024, root.GetProperty("max_completion_tokens").GetInt32());

        bool hasField = root.TryGetProperty("reasoning_effort", out var effortProp);
        Assert.Equal(expectField, hasField);
        if (hasField)
        {
            Assert.Equal(expectedValue, effortProp.GetString());
        }
    }

    [Fact]
    public async Task GroqLlmBridge_DoesNotRetryWithoutReasoningWhenNoneWasSent()
    {
        int calls = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(TestHttp.Json(
                """{"error":{"message":"bad request"}}""", HttpStatusCode.BadRequest));
        });

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_key", "llama-3.3-70b-versatile", ReasoningEffortLevel.High);
        await bridge.StartAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.SendAskAsync("q", isNewSession: true));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GroqLlmBridge_Second400AfterReasoningFallbackUsesFallbackErrorBody()
    {
        int calls = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            int n = Interlocked.Increment(ref calls);
            return Task.FromResult(TestHttp.Json(
                "{\"error\":{\"message\":\"attempt-" + n + " failed\"}}", HttpStatusCode.BadRequest));
        });

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_key", "qwen/qwen3-32b", ReasoningEffortLevel.Low);
        await bridge.StartAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.SendAskAsync("q", isNewSession: true));

        Assert.Equal(2, calls);
        Assert.Contains("attempt-2 failed", ex.Message);
    }

    [Fact]
    public async Task GroqLlmBridge_StripsUppercaseThinkTagsStreamedInPieces()
    {
        string sse = string.Join("\n", new[]
        {
            "data: {\"choices\":[{\"delta\":{\"content\":\"<TH\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"INK>secret</thi\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"NK>По суті, кеш швидкий.\"}}]}",
            "data: [DONE]",
            ""
        });

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(TestHttp.Sse(sse)));
        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_key", "llama-3.3-70b-versatile", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        AnswerStreamUpdate? final = null;
        bridge.AnswerUpdated += u =>
        {
            if (u.IsFinal)
            {
                final = u;
            }
        };

        await bridge.SendAskAsync("q", isNewSession: true);

        Assert.NotNull(final);
        Assert.Equal("По суті, кеш швидкий.", final!.FullText);
    }

    [Fact]
    public async Task GroqLlmBridge_SurfacesStreamErrorChunk()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(
            TestHttp.Sse("data: {\"error\":\"boom\"}\n")));

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_key", "llama-3.3-70b-versatile", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => bridge.SendAskAsync("q", isNewSession: true));

        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public async Task GroqLlmBridge_CapsHistoryAndKeepsTheFirstTurn()
    {
        var histories = new List<string[]>();
        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            string body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            histories.Add(doc.RootElement.GetProperty("messages").EnumerateArray()
                .Select(m => m.GetProperty("content").GetString() ?? string.Empty)
                .ToArray());
            return TestHttp.Sse(OneChunkSse);
        });

        using var http = new HttpClient(handler);
        await using var bridge = new GroqLlmBridge(http);
        bridge.Configure("gsk_key", "llama-3.3-70b-versatile", ReasoningEffortLevel.None);
        await bridge.StartAsync();

        for (int i = 0; i < 30; i++)
        {
            await bridge.SendAskAsync($"prompt-{i}", isNewSession: i == 0);
        }

        Assert.All(histories, h => Assert.InRange(h.Length, 1, 9));
        Assert.Equal("prompt-25", histories[^1][0]);
        Assert.Equal("prompt-29", histories[^1][^1]);
    }
}
