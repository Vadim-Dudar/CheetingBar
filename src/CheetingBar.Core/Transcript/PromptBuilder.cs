using System.Text;
using CheetingBar.Core.Models;

namespace CheetingBar.Core.Transcript;

public sealed class PromptBuilder
{
    private const string SystemRoleInstruction =
        "Ти — живий асистент-суфлер, з якого студент прямо зараз зачитує усну відповідь викладачу в камеру. " +
        "Аналізуй репліки [Викладач] і [Я] та відповідай саме на останнє запитання викладача. " +
        "Пиши виключно готовий розмовний текст від першої особи, який можна одразу читати вголос — без жодних списків, булітів, крапочок, нумерації, заголовків, привітань чи канцеляризмів. " +
        "Використовуй короткі природні фрази й живі зв'язки («По суті...», «Тут ідея в тому, що...», «Далі ми...», «Тобто...»), зберігаючи точність технічних термінів. " +
        "Розбивай відповідь на зручні міні-абзаци по 1–2 речення, щоб погляд легко читав з екрана. " +
        "Відповідай українською (або англійською, якщо викладач ставить запитання англійською).";

    public string BuildPrompt(
        IReadOnlyList<TranscriptEntry> newEntries,
        AnswerMode mode,
        bool isFirstTurn,
        string? sessionContext = null,
        IReadOnlyList<TranscriptEntry>? fallbackRecentEntries = null,
        string? expectedQuestions = null,
        string? teacherPreferences = null,
        string? screenContext = null,
        bool hasScreenImage = false)
    {
        ArgumentNullException.ThrowIfNull(newEntries);

        var hasNew = newEntries.Count > 0;
        var hasFallback = fallbackRecentEntries is { Count: > 0 };
        var hasScreenText = !string.IsNullOrWhiteSpace(screenContext);

        if (!hasNew && !hasFallback && !hasScreenText && !hasScreenImage)
        {
            throw new InvalidOperationException("Немає реплік для побудови запиту.");
        }

        var sb = new StringBuilder(512);

        if (isFirstTurn)
        {
            sb.Append(SystemRoleInstruction).Append('\n');

            if (!string.IsNullOrWhiteSpace(sessionContext))
            {
                sb.Append("Контекст предмету / теми: ");
                sb.Append(sessionContext.Trim()).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(expectedQuestions))
            {
                sb.Append("Про що можуть питати та корисні факти:\n");
                sb.Append(expectedQuestions.Trim()).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(teacherPreferences))
            {
                sb.Append("Як викладач хоче чути відповідь (обов'язково враховуй цей стиль і акценти):\n");
                sb.Append(teacherPreferences.Trim()).Append('\n');
            }

            sb.Append('\n');
            sb.Append(GetModeInstruction(mode)).Append('\n');
            if (hasNew || hasFallback)
            {
                sb.Append('\n');
                sb.Append("Діалог:\n");
                AppendDialogueLines(sb, hasNew ? newEntries : fallbackRecentEntries!);
            }
        }
        else if (hasNew)
        {
            sb.Append(GetModeInstruction(mode)).Append('\n');
            sb.Append('\n');
            sb.Append("Нові репліки з останнього запиту:\n");
            AppendDialogueLines(sb, newEntries);
        }
        else if (hasFallback)
        {
            sb.Append(GetModeInstruction(mode)).Append('\n');
            sb.Append('\n');
            sb.Append("Нових реплік не було. Переформулюй або розкрий відповідь на останнє запитання викладача в режимі «");
            sb.Append(GetModeDisplayName(mode));
            sb.Append("».\n");
            sb.Append('\n');
            sb.Append("Останні репліки для орієнтиру:\n");
            AppendDialogueLines(sb, fallbackRecentEntries!);
        }
        else
        {
            sb.Append(GetModeInstruction(mode)).Append('\n');
        }

        if (hasScreenText)
        {
            sb.Append('\n');
            sb.Append("Вміст екрана (витягнуто зі скріншота):\n");
            sb.Append(screenContext!.Trim()).Append('\n');
        }
        else if (hasScreenImage)
        {
            sb.Append('\n');
            sb.Append("До запиту додано скріншот екрана. Проаналізуй задачу, код або помилку на зображенні та дай розв'язок.\n");
        }

        return sb.ToString().TrimEnd();
    }

    public static string GetModeInstruction(AnswerMode mode) => mode switch
    {
        AnswerMode.Short =>
            "Формат «Коротко»: дай 2 короткі розмовні міні-абзаци (разом 3–5 речень) живою студентською мовою від першої особи для миттєвого зачитування вголос. Без жодних списків, булітів чи заголовків.",
        AnswerMode.Detailed =>
            "Формат «Детально»: дай 3–4 зв'язні розмовні міні-абзаци по 1–2 речення з простим живим прикладом і природним підсумком для зачитування вголос. Без жодних списків, булітів чи заголовків.",
        AnswerMode.Code =>
            "Формат «Код»: спочатку 1–2 короткі розмовні речення від першої особи для зачитування вголос (без списків), а нижче — чистий, готовий приклад коду у Markdown-блоці.",
        _ =>
            "Формат «Коротко»: дай 2 короткі розмовні міні-абзаци (разом 3–5 речень) живою студентською мовою від першої особи без списків і заголовків."
    };

    public static string GetModeDisplayName(AnswerMode mode) => mode switch
    {
        AnswerMode.Short => "Коротко",
        AnswerMode.Detailed => "Детально",
        AnswerMode.Code => "Код",
        _ => "Коротко"
    };

    private static void AppendDialogueLines(StringBuilder sb, IReadOnlyList<TranscriptEntry> entries)
    {
        foreach (var entry in entries)
        {
            sb.Append(entry.SpeakerLabel);
            sb.Append(": ");
            sb.Append(entry.Text).Append('\n');
        }
    }
}
