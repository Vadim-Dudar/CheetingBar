using System.Text;

namespace CheetingBar.Core.Bridge;

/// <summary>
/// Incrementally strips inline &lt;think&gt;...&lt;/think&gt; blocks from streamed LLM deltas
/// (handling tags split arbitrarily across SSE chunks) so raw chain-of-thought never leaks
/// onto the teleprompter.
/// </summary>
public sealed class ThinkTagStreamFilter
{
    private const string OpenTag = "<think>";
    private const string CloseTag = "</think>";

    private readonly StringBuilder _pending = new();
    private bool _inThink;
    private bool _hasEmittedVisibleText;

    public bool IsInsideThink => _inThink;

    public string ProcessDelta(string? chunk)
    {
        if (string.IsNullOrEmpty(chunk))
        {
            return string.Empty;
        }

        string current;
        if (_pending.Length == 0)
        {
            current = chunk;
        }
        else
        {
            _pending.Append(chunk);
            current = _pending.ToString();
            _pending.Clear();
        }

        var output = new StringBuilder(current.Length);
        int pos = 0;

        while (pos < current.Length)
        {
            if (!_inThink)
            {
                int openIdx = current.IndexOf(OpenTag, pos, StringComparison.OrdinalIgnoreCase);
                if (openIdx >= 0)
                {
                    if (openIdx > pos)
                    {
                        AppendVisible(output, current.AsSpan(pos, openIdx - pos));
                    }

                    pos = openIdx + OpenTag.Length;
                    _inThink = true;
                    continue;
                }

                ReadOnlySpan<char> remaining = current.AsSpan(pos);
                int partialLen = SuffixPrefixMatchLength(remaining, OpenTag);
                int safeLen = remaining.Length - partialLen;
                if (safeLen > 0)
                {
                    AppendVisible(output, remaining.Slice(0, safeLen));
                    pos += safeLen;
                }

                break;
            }
            else
            {
                int closeIdx = current.IndexOf(CloseTag, pos, StringComparison.OrdinalIgnoreCase);
                if (closeIdx >= 0)
                {
                    pos = closeIdx + CloseTag.Length;
                    _inThink = false;
                    continue;
                }

                ReadOnlySpan<char> remaining = current.AsSpan(pos);
                int partialLen = SuffixPrefixMatchLength(remaining, CloseTag);
                int dropLen = remaining.Length - partialLen;
                if (dropLen > 0)
                {
                    pos += dropLen;
                }

                break;
            }
        }

        if (pos < current.Length)
        {
            _pending.Append(current, pos, current.Length - pos);
        }

        return output.ToString();
    }

    public string Flush()
    {
        if (_inThink || _pending.Length == 0)
        {
            _pending.Clear();
            return string.Empty;
        }

        var tail = _pending.ToString();
        _pending.Clear();
        var sb = new StringBuilder();
        AppendVisible(sb, tail.AsSpan());
        return sb.ToString();
    }

    private void AppendVisible(StringBuilder output, ReadOnlySpan<char> text)
    {
        if (!_hasEmittedVisibleText)
        {
            int start = 0;
            while (start < text.Length && (text[start] == '\r' || text[start] == '\n' || text[start] == ' '))
            {
                start++;
            }

            if (start == text.Length)
            {
                return;
            }

            text = text.Slice(start);
            _hasEmittedVisibleText = true;
        }

        output.Append(text);
    }

    private static int SuffixPrefixMatchLength(ReadOnlySpan<char> text, string tag)
    {
        int maxLen = Math.Min(text.Length, tag.Length - 1);
        for (int len = maxLen; len >= 1; len--)
        {
            if (text.Slice(text.Length - len).Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
            {
                return len;
            }
        }

        return 0;
    }
}
