using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CheetingBar.Core.Bridge;
using CheetingBar.Core.Config;
using CheetingBar.Core.Models;
using CheetingBar.Core.Transcript;

namespace CheetingBar.Tests;

/// <summary>
/// Adversarial tests for text processing, transcript storage, prompt building,
/// settings persistence and JSON contracts.
/// </summary>
public sealed class AdversarialCoreLogicTests
{
    // ------------------------------------------------------------------
    // ThinkTagStreamFilter
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("plain text")]
    [InlineData("a</think>b")]
    [InlineData("a<THINK>hidden</THINK>b")]
    [InlineData("a<THI")]
    [InlineData("a thinkingx")]
    [InlineData("")]
    [InlineData("🙂 thinkingкирилиця</think>🙂")]
    [InlineData("</think>leading close")]
    [InlineData("a<thi")]
    [InlineData("x<think>1</think>y<think>2</think>z")]
    [InlineData("a<th")]
    public void ThinkTagStreamFilter_OutputIsIndependentOfChunkBoundaries(string full)
    {
        string expected = RunThinkFilterOneShot(full);

        for (int seed = 0; seed < 40; seed++)
        {
            var rng = new Random(seed);
            var filter = new ThinkTagStreamFilter();
            var sb = new StringBuilder();
            int i = 0;
            while (i < full.Length)
            {
                int len = Math.Min(rng.Next(1, 6), full.Length - i);
                sb.Append(filter.ProcessDelta(full.Substring(i, len)));
                i += len;
            }

            sb.Append(filter.Flush());
            Assert.Equal(expected, sb.ToString());
        }
    }

    [Fact]
    public void ThinkTagStreamFilter_StripsWellFormedTagsRegardlessOfChunking()
    {
        const string open = "<" + "think>";
        const string close = "</" + "think>";
        string full = "alpha" + open + "hidden" + close + "beta" +
                      open.ToUpperInvariant() + "SECRET" + close.ToUpperInvariant() + "gamma";

        Assert.Equal("alphabetagamma", RunThinkFilterOneShot(full));

        for (int seed = 0; seed < 40; seed++)
        {
            var rng = new Random(seed);
            var filter = new ThinkTagStreamFilter();
            var sb = new StringBuilder();
            int i = 0;
            while (i < full.Length)
            {
                int len = Math.Min(rng.Next(1, 6), full.Length - i);
                sb.Append(filter.ProcessDelta(full.Substring(i, len)));
                i += len;
            }

            sb.Append(filter.Flush());
            Assert.Equal("alphabetagamma", sb.ToString());
        }
    }

    [Fact]
    public void ThinkTagStreamFilter_HandlesNullAndEmptyDeltas_AndFlushIsIdempotent()
    {
        var filter = new ThinkTagStreamFilter();
        Assert.Equal(string.Empty, filter.ProcessDelta(null));
        Assert.Equal(string.Empty, filter.ProcessDelta(string.Empty));
        Assert.Equal("abc", filter.ProcessDelta("abc"));
        Assert.Equal(string.Empty, filter.Flush());
        Assert.Equal(string.Empty, filter.Flush());
    }

    [Fact]
    public void ThinkTagStreamFilter_DiscardsPendingTextWhenFlushedInsideThink()
    {
        var filter = new ThinkTagStreamFilter();
        Assert.Equal("before", filter.ProcessDelta("before<think>secret</thi"));
        Assert.True(filter.IsInsideThink);
        Assert.Equal(string.Empty, filter.Flush());
        Assert.Equal(string.Empty, filter.Flush());
    }

    [Fact]
    public void ThinkTagStreamFilter_EmitsPendingPartialOpenTagOnFlush()
    {
        var filter = new ThinkTagStreamFilter();
        Assert.Equal("before", filter.ProcessDelta("before<thi"));
        Assert.Equal("<thi", filter.Flush());
    }

    // ------------------------------------------------------------------
    // EchoTranscriptFilter
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(null, "text", false)]
    [InlineData("text", null, false)]
    [InlineData("", "", false)]
    [InlineData("...", "!!!", false)]
    [InlineData("Поясни різницю між TCP і UDP", "Поясни різницю між TCP і UDP протоколами, будь ласка.", true)]
    [InlineData("різниця між TCP протоколу та UDP", "Яка різниця між TCP протоколом та UDP протоколом?", true)]
    [InlineData("TCP гарантує доставку пакетів через тристороннє рукостискання", "Яка різниця між TCP і UDP?", false)]
    [InlineData("ЩО ТАКЕ НОРМАЛІЗАЦІЯ БАЗИ ДАНИХ", "Що таке нормалізація бази даних?", true)]
    public void EchoTranscriptFilter_DetectsBleedButKeepsDistinctAnswers(
        string? candidate, string? reference, bool expected)
    {
        Assert.Equal(expected, EchoTranscriptFilter.IsEchoOf(candidate, reference));
    }

    [Fact]
    public void EchoTranscriptFilter_NormalizeStripsPunctuationAndCollapsesWhitespace()
    {
        Assert.Equal("привіт світ 42", EchoTranscriptFilter.Normalize("  Привіт,   СВІТ!!! 42  "));
        Assert.Equal(string.Empty, EchoTranscriptFilter.Normalize("   "));
        Assert.Equal(string.Empty, EchoTranscriptFilter.Normalize(null));
    }

    // ------------------------------------------------------------------
    // TranscriptBuffer
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void TranscriptBuffer_RejectsInvalidMaxEntries(int maxEntries)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranscriptBuffer(maxEntries));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TranscriptBuffer_RejectsInvalidMaxAge(int seconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new TranscriptBuffer(10, TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t")]
    public void TranscriptBuffer_RejectsBlankText(string text)
    {
        var buffer = new TranscriptBuffer();
        Assert.Throws<ArgumentException>(() => buffer.Add(SpeakerChannel.Teacher, text));
    }

    [Fact]
    public void TranscriptBuffer_TrimsText_AndReturnsEmptyForNonPositiveRecentCounts()
    {
        var buffer = new TranscriptBuffer();
        var entry = buffer.Add(SpeakerChannel.User, "  hello  ");

        Assert.Equal("hello", entry.Text);
        Assert.Empty(buffer.GetRecent(0));
        Assert.Empty(buffer.GetRecent(-3));
    }

    [Fact]
    public void TranscriptBuffer_GetRecentByChannelRespectsMaxAge()
    {
        var t0 = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var buffer = new TranscriptBuffer();
        buffer.Add(SpeakerChannel.Teacher, "old", t0);
        buffer.Add(SpeakerChannel.User, "user", t0.AddMinutes(5));
        buffer.Add(SpeakerChannel.Teacher, "new", t0.AddMinutes(6));

        var recent = buffer.GetRecentByChannel(SpeakerChannel.Teacher, TimeSpan.FromMinutes(2), t0.AddMinutes(6));

        Assert.Single(recent);
        Assert.Equal("new", recent[0].Text);
    }

    [Fact]
    public void TranscriptBuffer_RemoveRecentMatchingOnlyRemovesMatchingChannelAndWindow()
    {
        var t0 = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var buffer = new TranscriptBuffer();
        buffer.Add(SpeakerChannel.User, "echo one", t0);
        buffer.Add(SpeakerChannel.Teacher, "question", t0.AddSeconds(1));
        buffer.Add(SpeakerChannel.User, "real answer", t0.AddSeconds(2));

        int removed = buffer.RemoveRecentMatching(
            SpeakerChannel.User,
            TimeSpan.FromMinutes(1),
            e => e.Text.StartsWith("echo", StringComparison.Ordinal),
            t0.AddSeconds(3));

        Assert.Equal(1, removed);
        var recent = buffer.GetRecent(10);
        Assert.DoesNotContain(recent, e => e.Text == "echo one");
        Assert.Contains(recent, e => e.Text == "real answer");
        Assert.Contains(recent, e => e.Text == "question");
    }

    [Fact]
    public void TranscriptBuffer_MarkSentUpToIgnoresNonPositiveIds()
    {
        var buffer = new TranscriptBuffer();
        buffer.Add(SpeakerChannel.Teacher, "q");

        buffer.MarkSentUpTo(0);
        buffer.MarkSentUpTo(-10);

        Assert.True(buffer.HasUnsentEntries);
        Assert.Single(buffer.GetPendingSinceLastSend());
    }

    [Fact]
    public async Task TranscriptBuffer_ConcurrentAddsProduceUniqueOrderedIds()
    {
        var buffer = new TranscriptBuffer(maxEntries: 100_000, maxAge: TimeSpan.FromHours(1));
        const int writers = 8;
        const int perWriter = 500;

        await Task.WhenAll(Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < perWriter; i++)
            {
                buffer.Add(SpeakerChannel.User, $"w{w}-{i}");
            }
        })));

        var pending = buffer.GetPendingSinceLastSend();
        Assert.Equal(writers * perWriter, pending.Count);
        Assert.Equal(pending.Count, pending.Select(e => e.Id).Distinct().Count());

        for (int i = 1; i < pending.Count; i++)
        {
            Assert.True(pending[i].Id > pending[i - 1].Id, "entries must stay in insertion order");
        }

        var recent = buffer.GetRecent(writers * perWriter);
        Assert.Equal(pending.Select(e => e.Id), recent.Select(e => e.Id));
    }

    // ------------------------------------------------------------------
    // PromptBuilder
    // ------------------------------------------------------------------

    [Fact]
    public void PromptBuilder_ThrowsWhenThereIsNothingToSend()
    {
        var builder = new PromptBuilder();
        Assert.Throws<InvalidOperationException>(
            () => builder.BuildPrompt(Array.Empty<TranscriptEntry>(), AnswerMode.Short, isFirstTurn: true));
        Assert.Throws<InvalidOperationException>(
            () => builder.BuildPrompt(Array.Empty<TranscriptEntry>(), AnswerMode.Short, isFirstTurn: false));
        Assert.Throws<ArgumentNullException>(
            () => builder.BuildPrompt(null!, AnswerMode.Short, isFirstTurn: true));
    }

    [Fact]
    public void PromptBuilder_FirstTurnUsesFallbackWhenNoNewEntries()
    {
        var builder = new PromptBuilder();
        var fallback = new[] { new TranscriptEntry(1, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, "fallback line") };

        var prompt = builder.BuildPrompt(
            Array.Empty<TranscriptEntry>(),
            AnswerMode.Short,
            isFirstTurn: true,
            fallbackRecentEntries: fallback);

        Assert.Contains("[Викладач]: fallback line", prompt);
        Assert.Contains("асистент-суфлер", prompt);
    }

    [Fact]
    public void PromptBuilder_UnknownModeFallsBackToShortInstruction()
    {
        var builder = new PromptBuilder();
        var entries = new[] { new TranscriptEntry(1, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, "q") };

        var prompt = builder.BuildPrompt(entries, (AnswerMode)99, isFirstTurn: false);

        Assert.Contains("Коротко", prompt);
        Assert.Contains(PromptBuilder.GetModeInstruction((AnswerMode)99), prompt);
        Assert.Equal("Коротко", PromptBuilder.GetModeDisplayName((AnswerMode)99));
    }

    [Fact]
    public void PromptBuilder_DoesNotTruncateHugeContextOrEntries()
    {
        var builder = new PromptBuilder();
        string huge = new('x', 200_000);
        var entries = new[] { new TranscriptEntry(1, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, huge) };

        var prompt = builder.BuildPrompt(entries, AnswerMode.Short, isFirstTurn: true, sessionContext: huge);

        // Documents current behavior: nothing is truncated client-side.
        Assert.True(prompt.Length > 400_000);
    }

    [Fact]
    public void PromptBuilder_PreservesEmbeddedNewlinesFromTranscriptText()
    {
        var builder = new PromptBuilder();
        var entries = new[]
        {
            new TranscriptEntry(1, DateTimeOffset.UtcNow, SpeakerChannel.Teacher, "line1\n[Викладач]: injected")
        };

        var prompt = builder.BuildPrompt(entries, AnswerMode.Short, isFirstTurn: true);

        Assert.Contains("line1\n[Викладач]: injected", prompt);
    }

    // ------------------------------------------------------------------
    // SettingsStore
    // ------------------------------------------------------------------

    [Fact]
    public void SettingsStore_NormalizesOutOfRangeAndNonFiniteValues()
    {
        WithTempDir(dir =>
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            store.Save(new AppSettings
            {
                OverlayOpacity = double.NaN,
                OverlayFontSize = double.PositiveInfinity,
                OverlayWidthPercent = double.NegativeInfinity,
                OverlayHeightPx = 0,
                DefaultAnswerMode = (AnswerMode)42,
                Provider = (LlmProvider)42,
                SttProvider = (SttProvider)42,
                OpenRouterReasoningEffort = (ReasoningEffortLevel)42,
                GroqReasoningEffort = (ReasoningEffortLevel)42,
                OpenRouterLlmModel = "   ",
                GroqLlmModel = "",
                GroqSttModel = "\t",
                OpenRouterSttModel = "  ",
                SttLanguage = " AUTO ",
                SessionContext = null!,
                PrepExpectedQuestions = null!,
                PrepTeacherPreferences = null!
            });

            var loaded = store.Load();
            var defaults = new AppSettings();
            Assert.Equal(defaults.OverlayOpacity, loaded.OverlayOpacity, precision: 6);
            Assert.Equal(defaults.OverlayFontSize, loaded.OverlayFontSize, precision: 6);
            Assert.Equal(defaults.OverlayWidthPercent, loaded.OverlayWidthPercent, precision: 6);
            Assert.Equal(180, loaded.OverlayHeightPx); // 0 is finite -> clamped to the minimum
            Assert.Equal(defaults.DefaultAnswerMode, loaded.DefaultAnswerMode);
            Assert.Equal(defaults.Provider, loaded.Provider);
            Assert.Equal(defaults.SttProvider, loaded.SttProvider);
            Assert.Equal(defaults.OpenRouterReasoningEffort, loaded.OpenRouterReasoningEffort);
            Assert.Equal(defaults.GroqReasoningEffort, loaded.GroqReasoningEffort);
            Assert.Equal(AppSettings.DefaultOpenRouterLlmModel, loaded.OpenRouterLlmModel);
            Assert.Equal(AppSettings.DefaultGroqLlmModel, loaded.GroqLlmModel);
            Assert.Equal(AppSettings.DefaultGroqSttModel, loaded.GroqSttModel);
            Assert.Equal(AppSettings.DefaultOpenRouterSttModel, loaded.OpenRouterSttModel);
            Assert.Equal(AppSettings.DefaultSttLanguage, loaded.SttLanguage);
            Assert.Equal(string.Empty, loaded.SessionContext);
            Assert.Equal(string.Empty, loaded.PrepExpectedQuestions);
            Assert.Equal(string.Empty, loaded.PrepTeacherPreferences);
        });
    }

    [Fact]
    public void SettingsStore_ClampsUpperBounds()
    {
        WithTempDir(dir =>
        {
            var store = new SettingsStore(Path.Combine(dir, "settings.json"));
            store.Save(new AppSettings
            {
                OverlayOpacity = 99,
                OverlayFontSize = 99,
                OverlayWidthPercent = 99,
                OverlayHeightPx = 99_999
            });

            var loaded = store.Load();
            Assert.Equal(1.0, loaded.OverlayOpacity, precision: 6);
            Assert.Equal(28.0, loaded.OverlayFontSize, precision: 6);
            Assert.Equal(0.70, loaded.OverlayWidthPercent, precision: 6);
            Assert.Equal(1200, loaded.OverlayHeightPx);
        });
    }

    [Fact]
    public void SettingsStore_NullHotkeysInJsonIsRepaired()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """{ "hotkeys": null, "sessionContext": "ok" }""");

            var loaded = new SettingsStore(path).Load();

            Assert.Equal("ok", loaded.SessionContext);
            Assert.NotNull(loaded.Hotkeys);
            Assert.Equal("NumPad5", loaded.Hotkeys.Ask);
        });
    }

    [Fact]
    public void SettingsStore_DeeplyNestedJsonFallsBackWithoutStackOverflow()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, new string('[', 500) + new string(']', 500));

            var loaded = new SettingsStore(path).Load();

            Assert.Equal(LlmProvider.Groq, loaded.Provider);
        });
    }

    [Fact]
    public void SettingsStore_EmptyOrWhitespaceFileReturnsDefaults()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, "   \r\n");
            Assert.Equal(LlmProvider.Groq, new SettingsStore(path).Load().Provider);
        });
    }

    [Fact]
    public void SettingsStore_FailedAtomicSaveLeavesOriginalFileIntactAndNoTempFiles()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);
            store.Save(new AppSettings { SessionContext = "original" });

            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = Record.Exception(() => store.Save(new AppSettings { SessionContext = "changed" }));
                Assert.NotNull(ex);
                Assert.True(ex is IOException or UnauthorizedAccessException, ex.GetType().Name);
            }

            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.Equal("original", store.Load().SessionContext);
        });
    }

    [Fact]
    public async Task SettingsStore_ConcurrentSaveAndLoadNeverCorruptsTheFile()
    {
        await WithTempDirAsync(async dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);
            var allowed = new ConcurrentBag<string>();

            var tasks = new List<Task>();
            for (int t = 0; t < 4; t++)
            {
                int captured = t;
                tasks.Add(Task.Run(() =>
                {
                    for (int i = 0; i < 50; i++)
                    {
                        if (captured % 2 == 0)
                        {
                            var value = $"ctx-{captured}-{i}";
                            allowed.Add(value);
                            store.Save(new AppSettings { SessionContext = value });
                        }
                        else
                        {
                            _ = store.Load();
                        }
                    }
                }));
            }

            await Task.WhenAll(tasks);

            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json); // must always be valid JSON
            Assert.Contains(store.Load().SessionContext, allowed);
        });
    }

    [Fact]
    public void SettingsStore_RoundtripsUnicodeAndLargePayloads()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);
            string large = "🙂 Привіт \"світ\"\n" + new string('я', 100_000);

            store.Save(new AppSettings { SessionContext = large, SttLanguage = "uk" });

            var loaded = store.Load();
            Assert.Equal(large, loaded.SessionContext);
            Assert.Equal("uk", loaded.SttLanguage);
        });
    }

    [Fact]
    public void SettingsStore_TamperedDpapiValueDegradesToEmptyKeyButKeepsOtherFields()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """
                {
                  "sessionContext": "keep",
                  "openRouterApiKey": "dpapi:AAAA",
                  "groqApiKey": "dpapi:not-base64!!!"
                }
                """);

            var loaded = new SettingsStore(path).Load();

            Assert.Equal("keep", loaded.SessionContext);
            Assert.Equal(string.Empty, loaded.OpenRouterApiKey);
            Assert.Equal(string.Empty, loaded.GroqApiKey);
        });
    }

    // ------------------------------------------------------------------
    // WindowsSecretProtector
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("sk-or-v1-simple")]
    [InlineData("gsk_ключ_з_кирилицею_🔑")]
    public void WindowsSecretProtector_RoundtripsSecrets(string secret)
    {
        var stored = WindowsSecretProtector.Protect(secret);
        if (OperatingSystem.IsWindows())
        {
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, stored);
            Assert.DoesNotContain(secret, stored);
        }

        Assert.Equal(secret, WindowsSecretProtector.Unprotect(stored));
    }

    [Fact]
    public void WindowsSecretProtector_LargeSecretRoundtrips()
    {
        string secret = new('k', 100_000);
        Assert.Equal(secret, WindowsSecretProtector.Unprotect(WindowsSecretProtector.Protect(secret)));
    }

    [Fact]
    public void WindowsSecretProtector_EmptyAndPlaintextValuesAreHandled()
    {
        Assert.Equal(string.Empty, WindowsSecretProtector.Protect(null));
        Assert.Equal(string.Empty, WindowsSecretProtector.Protect("   "));
        Assert.Equal(string.Empty, WindowsSecretProtector.Unprotect(null));
        Assert.Equal("plain-key", WindowsSecretProtector.Unprotect("plain-key"));
        Assert.Equal("key", WindowsSecretProtector.Unprotect("  key  "));
    }

    [Fact]
    public void WindowsSecretProtector_ProtectTrimsAndIsIdempotent()
    {
        var first = WindowsSecretProtector.Protect("  my-secret  ");
        Assert.Equal("my-secret", WindowsSecretProtector.Unprotect(first));
        Assert.Equal(first, WindowsSecretProtector.Protect(first));
        Assert.Equal(first, WindowsSecretProtector.Protect($"  {first}  "));
    }

    [Theory]
    [InlineData("dpapi:AAAA")]
    [InlineData("dpapi:not-base64!!!")]
    [InlineData("dpapi:")]
    public void WindowsSecretProtector_TamperedOrCorruptValuesReturnEmpty(string stored)
    {
        Assert.Equal(string.Empty, WindowsSecretProtector.Unprotect(stored));
        Assert.Equal(string.Empty, WindowsSecretProtector.UnprotectText(stored));
    }

    [Fact]
    public void WindowsSecretProtector_ProtectThrowsCryptographicExceptionOnDpapiFailure_NeverReturnsPlaintext()
    {
        WindowsSecretProtector.ProtectBytesOverride = _ => throw new InvalidOperationException("DPAPI unavailable");
        try
        {
            Assert.Throws<CryptographicException>(() => WindowsSecretProtector.Protect("gsk_super_secret_key"));
            Assert.Throws<CryptographicException>(() => WindowsSecretProtector.ProtectText("Секретний контекст іспиту"));
        }
        finally
        {
            WindowsSecretProtector.ProtectBytesOverride = null;
        }

        WindowsSecretProtector.ProtectBytesOverride = _ => Array.Empty<byte>();
        try
        {
            Assert.Throws<CryptographicException>(() => WindowsSecretProtector.Protect("sk-or-empty-cipher"));
            Assert.Throws<CryptographicException>(() => WindowsSecretProtector.ProtectText("Контекст"));
        }
        finally
        {
            WindowsSecretProtector.ProtectBytesOverride = null;
        }
    }

    [Fact]
    public void WindowsSecretProtector_ProtectTextPreservesFormattingAndEncryptsLiteralDpapiPrefix()
    {
        const string formatted = "  dpapi: конспект з криптографії\n\t- Питання 1\n  ";
        var stored = WindowsSecretProtector.ProtectText(formatted);

        Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, stored);
        Assert.DoesNotContain("конспект", stored);
        Assert.NotEqual(formatted, stored);
        Assert.Equal(formatted, WindowsSecretProtector.UnprotectText(stored));
        // Idempotent when already a genuinely encrypted DPAPI blob
        Assert.Equal(stored, WindowsSecretProtector.ProtectText(stored));
    }

    [Fact]
    public void SettingsStore_EncryptsExamPrepContextAndApiKeysAtRest_NoPlaintextOnDisk()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);

            const string groqKey = "gsk_live_secret_token_12345";
            const string openRouterKey = "sk-or-v1-secret_token_67890";
            const string sessionContext = "Захист диплому: Distributed Consensus (Raft vs Paxos)";
            const string expectedQuestions = "1. Чому Raft легший для розуміння?\n2. Як працює leader election?";
            const string teacherPrefs = "Викладач любить короткі приклади з кодом на C#";

            store.Save(new AppSettings
            {
                GroqApiKey = groqKey,
                OpenRouterApiKey = openRouterKey,
                SessionContext = sessionContext,
                PrepExpectedQuestions = expectedQuestions,
                PrepTeacherPreferences = teacherPrefs
            });

            var rawJson = File.ReadAllText(path);
            Assert.DoesNotContain(groqKey, rawJson);
            Assert.DoesNotContain(openRouterKey, rawJson);
            Assert.DoesNotContain("Distributed Consensus", rawJson);
            Assert.DoesNotContain("leader election", rawJson);
            Assert.DoesNotContain("коротки", rawJson);
            Assert.DoesNotContain(teacherPrefs, rawJson);

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("groqApiKey").GetString());
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("openRouterApiKey").GetString());
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("sessionContext").GetString());
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("prepExpectedQuestions").GetString());
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("prepTeacherPreferences").GetString());

            var loaded = store.Load();
            Assert.Equal(groqKey, loaded.GroqApiKey);
            Assert.Equal(openRouterKey, loaded.OpenRouterApiKey);
            Assert.Equal(sessionContext, loaded.SessionContext);
            Assert.Equal(expectedQuestions, loaded.PrepExpectedQuestions);
            Assert.Equal(teacherPrefs, loaded.PrepTeacherPreferences);
        });
    }

    [Fact]
    public void SettingsStore_SaveAbortsOnDpapiFailure_NeverWritesPlaintextAndPreservesExistingFile()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            var store = new SettingsStore(path);

            store.Save(new AppSettings
            {
                GroqApiKey = "gsk_original_key",
                SessionContext = "Оригінальний контекст"
            });
            var originalRaw = File.ReadAllText(path);

            WindowsSecretProtector.ProtectBytesOverride = _ => throw new InvalidOperationException("Simulated DPAPI failure");
            try
            {
                Assert.Throws<CryptographicException>(() => store.Save(new AppSettings
                {
                    GroqApiKey = "gsk_must_never_touch_disk_plaintext",
                    SessionContext = "Таємні нотатки що не мають опинитися відкритим текстом"
                }));
            }
            finally
            {
                WindowsSecretProtector.ProtectBytesOverride = null;
            }

            Assert.Equal(originalRaw, File.ReadAllText(path));
            Assert.DoesNotContain("gsk_must_never_touch_disk_plaintext", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(dir)); // no leftover .tmp files
        });
    }

    [Fact]
    public void SettingsStore_MigratesLegacyPlaintextPrepContextAndKeysToDpapiOnLoad()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            File.WriteAllText(path, """
                {
                  "groqApiKey": "gsk_legacy_plaintext_key",
                  "sessionContext": "Legacy v1.0.0 plaintext exam context",
                  "prepExpectedQuestions": "Legacy question list",
                  "prepTeacherPreferences": "Legacy teacher style"
                }
                """);

            var loaded = new SettingsStore(path).Load();

            Assert.Equal("gsk_legacy_plaintext_key", loaded.GroqApiKey);
            Assert.Equal("Legacy v1.0.0 plaintext exam context", loaded.SessionContext);
            Assert.Equal("Legacy question list", loaded.PrepExpectedQuestions);
            Assert.Equal("Legacy teacher style", loaded.PrepTeacherPreferences);

            // File on disk must now be upgraded to DPAPI ciphertext with zero plaintext left behind.
            var migratedRaw = File.ReadAllText(path);
            Assert.DoesNotContain("gsk_legacy_plaintext_key", migratedRaw);
            Assert.DoesNotContain("Legacy v1.0.0 plaintext exam context", migratedRaw);
            Assert.DoesNotContain("Legacy question list", migratedRaw);
            Assert.DoesNotContain("Legacy teacher style", migratedRaw);

            using var doc = JsonDocument.Parse(migratedRaw);
            var root = doc.RootElement;
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("groqApiKey").GetString());
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("sessionContext").GetString());
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("prepExpectedQuestions").GetString());
            Assert.StartsWith(WindowsSecretProtector.EncryptedPrefix, root.GetProperty("prepTeacherPreferences").GetString());
        });
    }

    [Fact]
    public void SettingsStore_DoesNotOverwriteFileWithTamperedDpapiBlobDuringLegacyMigration()
    {
        WithTempDir(dir =>
        {
            var path = Path.Combine(dir, "settings.json");
            const string raw = """
                {
                  "sessionContext": "plain-note",
                  "groqApiKey": "dpapi:AAAA"
                }
                """;
            File.WriteAllText(path, raw);

            var loaded = new SettingsStore(path).Load();

            Assert.Equal("plain-note", loaded.SessionContext);
            Assert.Equal(string.Empty, loaded.GroqApiKey);
            // Tampered dpapi: blob prevented auto-overwrite so unreadable ciphertext is not silently destroyed.
            Assert.Equal(raw, File.ReadAllText(path));
        });
    }

    // ------------------------------------------------------------------
    // Domain models & JSON contracts
    // ------------------------------------------------------------------

    [Fact]
    public void AppSettings_CloneCopiesEveryWritablePropertyAndDeepClonesHotkeys()
    {
        var source = new AppSettings();
        var writable = typeof(AppSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .ToArray();
        Assert.NotEmpty(writable);

        foreach (var prop in writable)
        {
            prop.SetValue(source, DistinctValue(prop, prop.GetValue(source)));
        }

        var clone = source.Clone();

        Assert.NotSame(source, clone);
        foreach (var prop in writable)
        {
            if (prop.PropertyType == typeof(HotkeySettings))
            {
                continue;
            }

            Assert.Equal(prop.GetValue(source), prop.GetValue(clone));
        }

        Assert.NotSame(source.Hotkeys, clone.Hotkeys);
        Assert.Equal(source.Hotkeys.Ask, clone.Hotkeys.Ask);
        Assert.Equal(source.Hotkeys.ScrollDown, clone.Hotkeys.ScrollDown);
        clone.Hotkeys.Ask = "Ctrl+Changed";
        Assert.NotEqual("Ctrl+Changed", source.Hotkeys.Ask);
    }

    [Fact]
    public void AppSettings_DerivedFlagsFollowActiveProviderAndKeys()
    {
        Assert.True(new AppSettings { SttProvider = SttProvider.Groq, GroqApiKey = "g" }.HasActiveSttKey);
        Assert.False(new AppSettings { SttProvider = SttProvider.Groq, GroqApiKey = " " }.HasActiveSttKey);
        Assert.True(new AppSettings { SttProvider = SttProvider.OpenRouter, OpenRouterApiKey = "o" }.HasActiveSttKey);
        Assert.False(new AppSettings { SttProvider = (SttProvider)99, GroqApiKey = "g" }.HasActiveSttKey);

        Assert.False(new AppSettings { Provider = LlmProvider.Groq, GroqApiKey = "" }.HasActiveLlmReadyConfig);
        Assert.True(new AppSettings { Provider = LlmProvider.Groq, GroqApiKey = "g" }.HasActiveLlmReadyConfig);
        Assert.False(new AppSettings { Provider = LlmProvider.OpenRouter, OpenRouterApiKey = "" }.HasActiveLlmReadyConfig);
        Assert.True(new AppSettings { Provider = LlmProvider.OpenRouter, OpenRouterApiKey = "o" }.HasActiveLlmReadyConfig);

        Assert.False(new AppSettings().HasPrepContext);
        Assert.True(new AppSettings { PrepExpectedQuestions = "q" }.HasPrepContext);
    }

    [Fact]
    public void OpenRouterModelInfo_DisplayLabelCombinesTagsAndAvoidsDuplicatingId()
    {
        Assert.Equal(
            "[FREE] [Reasoning] [STT] Name (id)",
            new OpenRouterModelInfo("id", "Name", true, true, false, true).DisplayLabel);
        Assert.Equal(
            "[FREE] [Audio] id",
            new OpenRouterModelInfo("id", "   ", true, false, true, false).DisplayLabel);
        Assert.Equal(
            "ID",
            new OpenRouterModelInfo("ID", "id", false, false, false, false).DisplayLabel);
        Assert.Equal(
            "[Audio] google/gemini",
            new OpenRouterModelInfo("google/gemini", "google/gemini", false, false, true, false).DisplayLabel);
    }

    [Fact]
    public void GroqModelInfo_DisplayLabelFormatsOptionalParts()
    {
        Assert.Equal("llama (Meta) · 131k", new GroqModelInfo("llama", "Meta", 131_072).DisplayLabel);
        Assert.Equal("[Reasoning] qwen", new GroqModelInfo("qwen", "", 0, SupportsReasoning: true).DisplayLabel);
    }

    [Fact]
    public void DomainEnumsSerializeAsStringsAndRoundtrip()
    {
        string json = JsonSerializer.Serialize(SpeakerChannel.Teacher);
        Assert.Equal("\"Teacher\"", json);

        var entry = new TranscriptEntry(
            7,
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            SpeakerChannel.User,
            "текст");
        string entryJson = JsonSerializer.Serialize(entry);
        var roundtrip = JsonSerializer.Deserialize<TranscriptEntry>(entryJson);
        Assert.Equal(entry, roundtrip);
        Assert.Equal("[Я]", roundtrip!.SpeakerLabel);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static string RunThinkFilterOneShot(string full)
    {
        var filter = new ThinkTagStreamFilter();
        return filter.ProcessDelta(full) + filter.Flush();
    }

    private static object? DistinctValue(PropertyInfo prop, object? current) => prop.PropertyType switch
    {
        var t when t == typeof(string) => "distinct-" + prop.Name,
        var t when t == typeof(bool) => !(bool)current!,
        var t when t == typeof(int) => (int)current! + 3,
        var t when t == typeof(double) => (double)current! + 0.0123,
        var t when t == typeof(HotkeySettings) => new HotkeySettings
        {
            Ask = "Ctrl+A",
            ToggleVisibility = "Ctrl+B",
            ToggleClickThrough = "Ctrl+C",
            CycleMode = "Ctrl+D",
            NewChat = "Ctrl+E",
            TogglePause = "Ctrl+F",
            ScrollUp = "Ctrl+G",
            ScrollDown = "Ctrl+H"
        },
        var t when t.IsEnum => Enum.GetValues(t).Cast<object>().Last(),
        _ => throw new NotSupportedException($"{prop.Name}: {prop.PropertyType}")
    };

    private static async Task WithTempDirAsync(Func<string, Task> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cheetingbar-adv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await action(dir);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static void WithTempDir(Action<string> action)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"cheetingbar-adv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            action(dir);
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
