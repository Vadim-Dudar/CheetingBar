using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;

namespace CheetingBar.Core.Config;

public sealed class SettingsStore : ISettingsStore
{
    private const double MinOpacity = 0.35;
    private const double MaxOpacity = 1.0;
    private const double MinFontSize = 11.0;
    private const double MaxFontSize = 28.0;
    private const double MinWidthPercent = 0.20;
    private const double MaxWidthPercent = 0.70;
    private const double MinHeightPx = 180.0;
    private const double MaxHeightPx = 1200.0;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly Dictionary<string, PropertyInfo> DeserializableProperties =
        typeof(AppSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

    private readonly object _sync = new();

    public string SettingsFilePath { get; }

    public SettingsStore(string? settingsFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(settingsFilePath))
        {
            SettingsFilePath = Path.GetFullPath(settingsFilePath);
        }
        else
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            SettingsFilePath = Path.Combine(appData, "CheetingBar", "settings.json");
        }
    }

    public AppSettings Load()
    {
        lock (_sync)
        {
            if (!File.Exists(SettingsFilePath))
            {
                return Normalize(new AppSettings());
            }

            try
            {
                var json = File.ReadAllText(SettingsFilePath);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return Normalize(new AppSettings());
                }

                var loaded = DeserializeResilient(json);
                var normalized = Normalize(loaded ?? new AppSettings());

                bool openRouterOk = WindowsSecretProtector.TryUnprotect(
                    normalized.OpenRouterApiKey,
                    out var openRouterKey,
                    out var openRouterWasEncrypted);
                bool groqOk = WindowsSecretProtector.TryUnprotect(
                    normalized.GroqApiKey,
                    out var groqKey,
                    out var groqWasEncrypted);
                bool contextOk = WindowsSecretProtector.TryUnprotectText(
                    normalized.SessionContext,
                    out var sessionContext,
                    out var contextWasEncrypted);
                bool questionsOk = WindowsSecretProtector.TryUnprotectText(
                    normalized.PrepExpectedQuestions,
                    out var expectedQuestions,
                    out var questionsWasEncrypted);
                bool prefsOk = WindowsSecretProtector.TryUnprotectText(
                    normalized.PrepTeacherPreferences,
                    out var teacherPreferences,
                    out var prefsWasEncrypted);
                bool sttTermsOk = WindowsSecretProtector.TryUnprotectText(
                    normalized.SttCustomTerms,
                    out var sttCustomTerms,
                    out var sttTermsWasEncrypted);

                normalized.OpenRouterApiKey = openRouterKey;
                normalized.GroqApiKey = groqKey;
                normalized.SessionContext = sessionContext;
                normalized.PrepExpectedQuestions = expectedQuestions;
                normalized.PrepTeacherPreferences = teacherPreferences;
                normalized.SttCustomTerms = sttCustomTerms;

                bool hasDecryptFailure = !openRouterOk || !groqOk || !contextOk || !questionsOk || !prefsOk || !sttTermsOk;
                bool hasLegacyPlaintext =
                    (!string.IsNullOrWhiteSpace(openRouterKey) && !openRouterWasEncrypted) ||
                    (!string.IsNullOrWhiteSpace(groqKey) && !groqWasEncrypted) ||
                    (!string.IsNullOrWhiteSpace(sessionContext) && !contextWasEncrypted) ||
                    (!string.IsNullOrWhiteSpace(expectedQuestions) && !questionsWasEncrypted) ||
                    (!string.IsNullOrWhiteSpace(teacherPreferences) && !prefsWasEncrypted) ||
                    (!string.IsNullOrWhiteSpace(sttCustomTerms) && !sttTermsWasEncrypted);

                bool migratedLegacyHotkeys = false;
                if (normalized.Hotkeys.IsLegacyAltDefaults())
                {
                    normalized.Hotkeys = HotkeySettings.CreateNumpadPreset();
                    migratedLegacyHotkeys = true;
                }

                if ((migratedLegacyHotkeys || hasLegacyPlaintext) && !hasDecryptFailure)
                {
                    try
                    {
                        SaveNormalizedUnsafe(normalized);
                    }
                    catch
                    {
                        // Non-fatal on Load (e.g. read-only settings file): still return loaded settings in memory.
                    }
                }

                return normalized;
            }
            catch
            {
                return Normalize(new AppSettings());
            }
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_sync)
        {
            var normalized = Normalize(settings.Clone());
            SaveNormalizedUnsafe(normalized);
        }
    }

    private void SaveNormalizedUnsafe(AppSettings normalized)
    {
        // Encrypt all sensitive fields BEFORE touching disk; fail-closed if DPAPI is unavailable.
        var toPersist = normalized.Clone();
        toPersist.OpenRouterApiKey = WindowsSecretProtector.Protect(toPersist.OpenRouterApiKey);
        toPersist.GroqApiKey = WindowsSecretProtector.Protect(toPersist.GroqApiKey);
        toPersist.SessionContext = WindowsSecretProtector.ProtectText(toPersist.SessionContext);
        toPersist.PrepExpectedQuestions = WindowsSecretProtector.ProtectText(toPersist.PrepExpectedQuestions);
        toPersist.PrepTeacherPreferences = WindowsSecretProtector.ProtectText(toPersist.PrepTeacherPreferences);
        toPersist.SttCustomTerms = WindowsSecretProtector.ProtectText(toPersist.SttCustomTerms);

        EnsureProtectedOrEmpty(toPersist.OpenRouterApiKey, nameof(toPersist.OpenRouterApiKey));
        EnsureProtectedOrEmpty(toPersist.GroqApiKey, nameof(toPersist.GroqApiKey));
        EnsureProtectedOrEmpty(toPersist.SessionContext, nameof(toPersist.SessionContext));
        EnsureProtectedOrEmpty(toPersist.PrepExpectedQuestions, nameof(toPersist.PrepExpectedQuestions));
        EnsureProtectedOrEmpty(toPersist.PrepTeacherPreferences, nameof(toPersist.PrepTeacherPreferences));
        EnsureProtectedOrEmpty(toPersist.SttCustomTerms, nameof(toPersist.SttCustomTerms));

        var directory = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{SettingsFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            var json = JsonSerializer.Serialize(toPersist, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsFilePath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignore cleanup errors on temp file.
            }

            throw;
        }
    }

    private static void EnsureProtectedOrEmpty(string? value, string fieldName)
    {
        if (!string.IsNullOrEmpty(value) &&
            !value.StartsWith(WindowsSecretProtector.EncryptedPrefix, StringComparison.Ordinal))
        {
            throw new CryptographicException(
                $"Відмова у збереженні незашифрованого поля '{fieldName}': потрібне шифрування Windows DPAPI.");
        }
    }

    private static AppSettings? DeserializeResilient(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
        }
        catch (JsonException)
        {
            // Fall back to per-property deserialization so a single invalid/obsolete field
            // (e.g. a removed enum value) never wipes valid saved settings or API keys.
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var result = new AppSettings();
        foreach (var jsonProp in doc.RootElement.EnumerateObject())
        {
            if (!DeserializableProperties.TryGetValue(jsonProp.Name, out var propInfo))
            {
                continue;
            }

            try
            {
                var value = JsonSerializer.Deserialize(jsonProp.Value.GetRawText(), propInfo.PropertyType, JsonOptions);
                if (value is not null || !propInfo.PropertyType.IsValueType || Nullable.GetUnderlyingType(propInfo.PropertyType) is not null)
                {
                    propInfo.SetValue(result, value);
                }
            }
            catch
            {
                // Keep default value for this malformed field while preserving all other fields.
            }
        }

        return result;
    }

    private static AppSettings Normalize(AppSettings settings)
    {
        var defaults = new AppSettings();

        settings.OverlayOpacity = ClampDouble(settings.OverlayOpacity, MinOpacity, MaxOpacity, defaults.OverlayOpacity);
        settings.OverlayFontSize = ClampDouble(settings.OverlayFontSize, MinFontSize, MaxFontSize, defaults.OverlayFontSize);
        settings.OverlayWidthPercent = ClampDouble(settings.OverlayWidthPercent, MinWidthPercent, MaxWidthPercent, defaults.OverlayWidthPercent);
        settings.OverlayHeightPx = ClampDouble(settings.OverlayHeightPx, MinHeightPx, MaxHeightPx, defaults.OverlayHeightPx);

        if (!Enum.IsDefined(typeof(AnswerMode), settings.DefaultAnswerMode))
        {
            settings.DefaultAnswerMode = defaults.DefaultAnswerMode;
        }

        if (!Enum.IsDefined(typeof(LlmProvider), settings.Provider))
        {
            settings.Provider = defaults.Provider;
        }

        if (!Enum.IsDefined(typeof(SttProvider), settings.SttProvider))
        {
            settings.SttProvider = defaults.SttProvider;
        }

        if (!Enum.IsDefined(typeof(ReasoningEffortLevel), settings.OpenRouterReasoningEffort))
        {
            settings.OpenRouterReasoningEffort = defaults.OpenRouterReasoningEffort;
        }

        if (!Enum.IsDefined(typeof(ReasoningEffortLevel), settings.GroqReasoningEffort))
        {
            settings.GroqReasoningEffort = defaults.GroqReasoningEffort;
        }

        settings.OpenRouterApiKey = (settings.OpenRouterApiKey ?? string.Empty).Trim();
        settings.OpenRouterLlmModel = NonEmptyOrDefault(settings.OpenRouterLlmModel, defaults.OpenRouterLlmModel);

        settings.GroqApiKey = (settings.GroqApiKey ?? string.Empty).Trim();
        settings.GroqLlmModel = NonEmptyOrDefault(settings.GroqLlmModel, defaults.GroqLlmModel);
        settings.GroqSttModel = NonEmptyOrDefault(settings.GroqSttModel, defaults.GroqSttModel);
        settings.OpenRouterSttModel = NonEmptyOrDefault(settings.OpenRouterSttModel, defaults.OpenRouterSttModel);
        settings.SttLanguage = NormalizeLanguage(settings.SttLanguage);
        settings.SttCustomTerms ??= string.Empty;

        settings.SessionContext ??= string.Empty;
        settings.PrepExpectedQuestions ??= string.Empty;
        settings.PrepTeacherPreferences ??= string.Empty;
        settings.Hotkeys ??= new HotkeySettings();

        var defaultHotkeys = defaults.Hotkeys;
        settings.Hotkeys.Ask = NonEmptyOrDefault(settings.Hotkeys.Ask, defaultHotkeys.Ask);
        settings.Hotkeys.ToggleVisibility = NonEmptyOrDefault(settings.Hotkeys.ToggleVisibility, defaultHotkeys.ToggleVisibility);
        settings.Hotkeys.ToggleClickThrough = NonEmptyOrDefault(settings.Hotkeys.ToggleClickThrough, defaultHotkeys.ToggleClickThrough);
        settings.Hotkeys.CycleMode = NonEmptyOrDefault(settings.Hotkeys.CycleMode, defaultHotkeys.CycleMode);
        settings.Hotkeys.NewChat = NonEmptyOrDefault(settings.Hotkeys.NewChat, defaultHotkeys.NewChat);
        settings.Hotkeys.TogglePause = NonEmptyOrDefault(settings.Hotkeys.TogglePause, defaultHotkeys.TogglePause);
        settings.Hotkeys.ScrollUp = NonEmptyOrDefault(settings.Hotkeys.ScrollUp, defaultHotkeys.ScrollUp);
        settings.Hotkeys.ScrollDown = NonEmptyOrDefault(settings.Hotkeys.ScrollDown, defaultHotkeys.ScrollDown);

        return settings;
    }

    private static double ClampDouble(double value, double min, double max, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return fallback;
        }

        return Math.Clamp(value, min, max);
    }

    private static string NonEmptyOrDefault(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string NormalizeLanguage(string? value)
        => AppSettings.NormalizeSttLanguage(value);
}
