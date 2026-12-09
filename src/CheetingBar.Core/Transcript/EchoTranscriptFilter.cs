using System.Text;

namespace CheetingBar.Core.Transcript;

/// <summary>
/// Universal, speaker-independent acoustic echo / speaker-bleed filter.
/// Detects when a microphone utterance ([Я]) is actually echoed teacher speech ([Викладач])
/// picked up from laptop/desktop speakers, even under slight ASR wording or inflection differences.
/// </summary>
public static class EchoTranscriptFilter
{
    private const double MinWordOverlapRatio = 0.50;
    private const double MinTrigramOverlapRatio = 0.55;

    public static bool IsEchoOf(string? candidateUserText, string? teacherReferenceText)
    {
        var userNorm = Normalize(candidateUserText);
        var teacherNorm = Normalize(teacherReferenceText);

        if (string.IsNullOrEmpty(userNorm) || string.IsNullOrEmpty(teacherNorm))
        {
            return false;
        }

        // Direct containment for meaningful utterances (>= 4 chars)
        if (userNorm.Length >= 4 && teacherNorm.Contains(userNorm, StringComparison.Ordinal))
        {
            return true;
        }

        var userWords = SplitWords(userNorm);
        var teacherWords = SplitWords(teacherNorm);
        if (userWords.Count == 0 || teacherWords.Count == 0)
        {
            return false;
        }

        // Exact / prefix-fuzzy word containment (handles Ukrainian inflections & minor ASR glitches)
        var matchedWords = 0;
        for (var i = 0; i < userWords.Count; i++)
        {
            if (MatchesAnyWord(userWords[i], teacherWords))
            {
                matchedWords++;
            }
        }

        var wordRatio = (double)matchedWords / userWords.Count;
        if (wordRatio >= MinWordOverlapRatio)
        {
            return true;
        }

        // Character 3-gram containment (handles compound word splits or slightly muffled endings)
        if (userNorm.Length >= 6 && teacherNorm.Length >= 6)
        {
            var trigramRatio = ComputeTrigramContainment(userNorm, teacherNorm);
            if (trigramRatio >= MinTrigramOverlapRatio)
            {
                return true;
            }
        }

        return false;
    }

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        var prevSpace = true;

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }

        return sb.ToString().Trim();
    }

    private static List<string> SplitWords(string normalized)
    {
        var parts = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var words = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part.Length >= 2 || parts.Length == 1)
            {
                words.Add(part);
            }
        }

        return words;
    }

    private static bool MatchesAnyWord(string userWord, List<string> teacherWords)
    {
        for (var i = 0; i < teacherWords.Count; i++)
        {
            var tw = teacherWords[i];
            if (string.Equals(userWord, tw, StringComparison.Ordinal))
            {
                return true;
            }

            // Shared stem match for words of length >= 4 (e.g. "протоколу" vs "протокол")
            if (userWord.Length >= 4 && tw.Length >= 4)
            {
                var commonPrefix = CommonPrefixLength(userWord, tw);
                var minLen = Math.Min(userWord.Length, tw.Length);
                if (commonPrefix >= Math.Max(4, minLen - 2))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int CommonPrefixLength(string a, string b)
    {
        var len = Math.Min(a.Length, b.Length);
        var i = 0;
        while (i < len && a[i] == b[i])
        {
            i++;
        }

        return i;
    }

    private static double ComputeTrigramContainment(string needle, string haystack)
    {
        var hayTrigrams = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i <= haystack.Length - 3; i++)
        {
            hayTrigrams.Add(haystack.Substring(i, 3));
        }

        var total = needle.Length - 2;
        if (total <= 0)
        {
            return 0.0;
        }

        var hits = 0;
        for (var i = 0; i < total; i++)
        {
            if (hayTrigrams.Contains(needle.Substring(i, 3)))
            {
                hits++;
            }
        }

        return (double)hits / total;
    }
}
