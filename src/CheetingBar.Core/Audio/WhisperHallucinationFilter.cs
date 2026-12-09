using System.Text;
using CheetingBar.Core.Stt;

namespace CheetingBar.Core.Audio;

/// <summary>
/// Filters common Whisper / cloud STT silence hallucinations, prompt echoes,
/// repetition loops, and non-Ukrainian/non-English foreign-language artifacts
/// so noise bursts do not pollute the live transcript buffer or footer ticker.
/// </summary>
public static class WhisperHallucinationFilter
{
    private static readonly HashSet<string> ExactHallucinations = new(StringComparer.OrdinalIgnoreCase)
    {
        // English silence hallucinations
        "thank you",
        "thank you.",
        "thanks",
        "thanks.",
        "thank you for watching",
        "thank you for watching.",
        "thanks for watching",
        "thanks for watching.",
        "please subscribe",
        "subscribe",
        "you",
        "you.",
        "bye",
        "bye.",
        "mbc",
        "amara.org",
        "music",
        "silence",
        "blank_audio",
        "inaudible",

        // Ukrainian silence hallucinations
        "дякую за перегляд",
        "дякую за перегляд.",
        "дякую за увагу",
        "дякую за увагу.",
        "підписуйтесь на канал",
        "підписуйтесь на канал.",
        "підписуйтеся на канал",
        "субтитри зробив",
        "музика",
        "весела музика",
        "спокійна музика",
        "динамічна музика",
        "аплодисменти",
        "сміх",

        // Russian silence hallucinations
        "спасибо за просмотр",
        "спасибо за просмотр.",
        "спасибо за внимание",
        "благодарю за внимание",
        "подписывайтесь на канал",
        "субтитры сделал",
        "субтитры создавал",
        "продолжение следует",
        "продолжение следует.",
        "музыка",
        "веселая музыка",
        "спокойная музыка",
        "аплодисменты",

        // Spanish / Romance / Germanic / Polish silence hallucinations
        "gracias",
        "gracias.",
        "muchas gracias",
        "muchas gracias.",
        "gracias por ver",
        "gracias por ver el video",
        "gracias por su atencion",
        "suscribete",
        "subtitulos",
        "si",
        "bueno",
        "hola",
        "adios",
        "hasta luego",
        "de nada",
        "por favor",
        "musica",
        "silencio",
        "merci",
        "merci beaucoup",
        "musique",
        "vielen dank",
        "danke",
        "musik",
        "obrigado",
        "obrigada",
        "grazie",
        "dziekuje",
        "muzyka"
    };

    private static readonly string[] HallucinationSubstrings =
    [
        "subtitles by",
        "captioned by",
        "transcribed by",
        "amara.org",
        "субтитри зробив",
        "субтитри підготував",
        "субтитры сделал",
        "субтитры создавал",
        "субтитры добавил",
        "редактор субтитров",
        "дякую за перегляд!",
        "дякую за перегляд.",
        "спасибо за просмотр!",
        "спасибо за просмотр.",
        "gracias por ver",
        "subtítulos",
        "sous-titres",
        "merci d'avoir",
        "danke fürs zuschauen",
        "untertitel",
        "napisy stworzone"
    ];

    public static bool IsLikelyHallucination(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var trimmed = text.Trim();

        // Pure bracketed/parenthesized annotations like [Music], (Музика), [BLANK_AUDIO]
        if ((trimmed.StartsWith('[') && trimmed.EndsWith(']')) ||
            (trimmed.StartsWith('(') && trimmed.EndsWith(')')))
        {
            return true;
        }

        if (GroqWhisperSttClient.IsPromptEcho(trimmed))
        {
            return true;
        }

        if (ContainsDisallowedForeignScript(trimmed))
        {
            return true;
        }

        var normalized = NormalizeForMatch(trimmed);
        if (string.IsNullOrEmpty(normalized))
        {
            return true;
        }

        if (ExactHallucinations.Contains(trimmed) || ExactHallucinations.Contains(normalized))
        {
            return true;
        }

        foreach (var fragment in HallucinationSubstrings)
        {
            if (trimmed.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (IsSingleWordRepetitionLoop(normalized))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Rejects transcripts containing scripts or language-specific letters outside Ukrainian and English
    /// (e.g. Spanish inverted punctuation/accents, Polish/German/French diacritics, CJK, Arabic, Korean,
    /// or clearly Russian-only text with no Ukrainian characters).
    /// </summary>
    internal static bool ContainsDisallowedForeignScript(string text)
    {
        int totalLetters = 0;
        int cyrillicLetters = 0;
        int ukrainianSpecificLetters = 0;
        int russianOnlyLetters = 0;
        int foreignDiacriticLatin = 0;
        int otherScriptLetters = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            // Spanish inverted punctuation never occurs in Ukrainian or English.
            if (c is '¿' or '¡')
            {
                return true;
            }

            if (!char.IsLetter(c))
            {
                continue;
            }

            totalLetters++;

            // Basic ASCII Latin (English words & technical abbreviations).
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))
            {
                continue;
            }

            // Ukrainian-specific Cyrillic letters.
            if (c is 'Є' or 'є' or 'І' or 'і' or 'Ї' or 'ї' or 'Ґ' or 'ґ')
            {
                cyrillicLetters++;
                ukrainianSpecificLetters++;
                continue;
            }

            // Russian-only Cyrillic letters (absent from standard Ukrainian alphabet).
            if (c is 'Ы' or 'ы' or 'Э' or 'э' or 'Ъ' or 'ъ' or 'Ё' or 'ё')
            {
                cyrillicLetters++;
                russianOnlyLetters++;
                continue;
            }

            // Shared Cyrillic block (А-Я, а-я).
            if ((c >= '\u0410' && c <= '\u044F'))
            {
                cyrillicLetters++;
                continue;
            }

            // Strict non-English Latin letters (Spanish ñ, German ß, Polish ł/ą/ę/ś/ć/ź/ż/ń, Portuguese ã/õ, French ç, Nordic ø/å/ð/þ).
            if (IsStrictNonEnglishLatin(c))
            {
                return true;
            }

            // Extended Latin letters with diacritics (e.g. Spanish á/é/í/ó/ú, French è/ê, German ä/ö/ü).
            if (IsExtendedLatin(c))
            {
                foreignDiacriticLatin++;
                continue;
            }

            // Any other writing system (CJK, Korean, Japanese, Arabic, Hebrew, Thai, Devanagari, etc.).
            otherScriptLetters++;
        }

        if (totalLetters == 0)
        {
            return false;
        }

        // Non-Latin/non-Cyrillic script (CJK, Korean, Arabic, etc.)
        if (otherScriptLetters >= 2 || otherScriptLetters * 4 >= totalLetters)
        {
            return true;
        }

        // Accented Latin (Spanish/French/German/Portuguese)
        if (foreignDiacriticLatin >= 2 || (foreignDiacriticLatin >= 1 && cyrillicLetters == 0))
        {
            return true;
        }

        // Clearly Russian-only output with multiple Russian-exclusive letters and zero Ukrainian markers
        if (russianOnlyLetters >= 2 && ukrainianSpecificLetters == 0)
        {
            return true;
        }

        return false;
    }

    private static bool IsStrictNonEnglishLatin(char c) =>
        c is 'ñ' or 'Ñ' or 'ß' or 'ç' or 'Ç' or
             'ł' or 'Ł' or 'ą' or 'Ą' or 'ę' or 'Ę' or
             'ś' or 'Ś' or 'ć' or 'Ć' or 'ź' or 'Ź' or 'ż' or 'Ż' or 'ń' or 'Ń' or
             'ã' or 'Ã' or 'õ' or 'Õ' or
             'ø' or 'Ø' or 'å' or 'Å' or 'ð' or 'Ð' or 'þ' or 'Þ';

    private static bool IsExtendedLatin(char c) =>
        (c >= '\u00C0' && c <= '\u024F') || (c >= '\u1E00' && c <= '\u1EFF');

    private static bool IsSingleWordRepetitionLoop(string normalized)
    {
        // Only run on typical utterance lengths so large benchmark strings stay O(1) here.
        if (normalized.Length > 512)
        {
            return false;
        }

        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 5)
        {
            return false;
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int maxCount = 0;
        for (int i = 0; i < words.Length; i++)
        {
            int next = counts.TryGetValue(words[i], out var c) ? c + 1 : 1;
            counts[words[i]] = next;
            if (next > maxCount)
            {
                maxCount = next;
            }
        }

        // e.g. "так так так так так" or "і і і і і і"
        return maxCount * 4 >= words.Length * 3;
    }

    private static string NormalizeForMatch(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevSpace = true;

        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                prevSpace = false;
            }
            else if (char.IsWhiteSpace(c) && !prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }
}
