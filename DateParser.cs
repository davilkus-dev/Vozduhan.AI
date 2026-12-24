using System.Globalization;
using System.Text.RegularExpressions;

namespace Vozduhan.AI;

public enum DateProblem { None, Missing, Invalid, Past, TooFar }

/// <summary>Date — null when there is a problem. Rest — the text without the date (also without a wrong one).</summary>
public sealed record ParsedText(DateOnly? Date, DateProblem Problem, string Rest);

/// <summary>Finds a date anywhere in a text: 24.12.2026, 24.12, 2026-12-24, 12 декабря, 12th december, завтра, в пятницу, 24-го.</summary>
public static partial class DateParser
{
    private const string Month =
        @"(?<month>янв(?:ар[ьяе])?|фев(?:рал[ьяе])?|мар(?:та?|те)?|апр(?:ел[ьяе])?|ма[йяе]|июн[ьяе]?|июл[ьяе]?|авг(?:уста?|усте)?|сен(?:т(?:ябр[ьяе])?)?|окт(?:ябр[ьяе])?|ноя(?:б(?:р[ьяе])?)?|дек(?:абр[ьяе])?" +
        @"|jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|june?|july?|aug(?:ust)?|sept?(?:ember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)\b\.?";
    private const string Ordinal = @"(?:\s?-?\s?(?:ого|го|е|ое|th|st|nd|rd)\b)?";
    private const string Year = @"(?:\s*,?\s*(?<year>\d{4})(?!\d)(?:\s*(?:года|год|г\b\.?))?)?";
    private const string Lead = @"(?:(?<!\w)(?:на|в|во|к|ко|до|on|for)\s+)?";
    private const RegexOptions Flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(Lead + @"(?<![\d.])(?<year>\d{4})[-./](?<m>\d{1,2})[-./](?<day>\d{1,2})(?![\d])", Flags)] private static partial Regex Iso();
    [GeneratedRegex(Lead + @"(?<![\d.])(?<day>\d{1,2})\s?[-./]\s?(?<m>\d{1,2})\s?[-./]\s?(?<year>\d{4}|\d{2})(?!\d)(?:\s*(?:года|год|г\b\.?))?", Flags)] private static partial Regex Full();
    [GeneratedRegex(Lead + @"(?<!\d)(?<day>\d{1,2})" + Ordinal + @"\s*(?:of\s+)?" + Month + Year, Flags)] private static partial Regex DayMonth();
    [GeneratedRegex(Lead + @"\b(?<!\d(?:-?(?:го|th|st|nd|rd))?\s*(?:of\s+)?)" + Month + @"\s*(?<day>\d{1,2})(?!\d)" + Ordinal + Year, Flags)] private static partial Regex MonthDay();
    [GeneratedRegex(Lead + @"\b(?<word>сегодня|завтра|послезавтра|today|tomorrow)\b", Flags)] private static partial Regex Relative();
    [GeneratedRegex(Lead + @"(?<![\d.])(?<day>\d{1,2})[./](?<m>\d{2})(?![\d]|\.\d)", Flags)] private static partial Regex Short();
    [GeneratedRegex(Lead + @"\b(?<word>понедельник|вторник|сред[ау]|четверг|пятниц[ау]|суббот[ау]|воскресенье|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b", Flags)] private static partial Regex Weekday();
    [GeneratedRegex(Lead + @"(?<!\d)(?<day>\d{1,2})(?:\s?-?\s?го|\s+числа|(?:th|st|nd|rd))\b(?:\s+числа\b)?", Flags)] private static partial Regex DayOnly();
    // «лаба 2.1» looks the same, so it counts only when nothing better is found.
    [GeneratedRegex(Lead + @"(?<![\d.])(?<day>\d{1,2})\.(?<m>\d)(?![\d]|\.\d)", Flags)] private static partial Regex Loose();

    /// <summary>
    /// From the most to the least certain. A wrong date of one group is not replaced by a guess of the next one: «31st november» is not «the nearest 31st».
    /// Inside a group a valid date beats a wrong one, and the last one in the text beats earlier ones.
    /// </summary>
    private static readonly Regex[][] Patterns = [[Iso(), Full(), DayMonth(), MonthDay()], [Relative(), Short(), Weekday()], [Typo()], [DayOnly(), Loose()]];

    private static readonly string[] Months = ["янв|jan", "фев|feb", "мар|mar", "апр|apr", "мая|май|мае|may", "июн|jun", "июл|jul", "авг|aug", "сен|sep", "окт|oct", "ноя|nov", "дек|dec"];
    private static readonly string[] Weekdays = ["пон|mon", "вто|tue", "сре|wed", "чет|thu", "пят|fri", "суб|sat", "вос|sun"];
    private static int IndexOf(string[] table, string word) => Array.FindIndex(table, x => x.Split('|').Contains(word[..3].ToLowerInvariant()));

    public static ParsedText Parse(string text, DateOnly today)
    {
        text = Spaces().Replace(text, " ").Trim();
        foreach (var group in Patterns)
        {
            (Match Match, DateProblem Problem)? wrong = null;
            foreach (var match in group.SelectMany(p => p.Matches(text).Reverse()))
            {
                if (match.Groups["typo"] is { Success: true, Value: var word } && !FullMonths.Any(x => Distance(x, word.ToLowerInvariant()) <= 2)) continue;
                var (date, problem) = Resolve(match, today);
                if (problem == DateProblem.None) return new(date, problem, Cut(text, match));
                wrong ??= (match, problem);
            }
            if (wrong is { } w) return new(null, w.Problem, Cut(text, w.Match));
        }
        return new(null, DateProblem.Missing, Clean(text));
    }
    // «12 дикабря»: not guessed, but recognized, so that it does not stay in the topic.
    [GeneratedRegex(Lead + @"(?<!\d)\d{1,2}" + Ordinal + @"\s*(?:of\s+)?(?<typo>\p{L}{5,})" + Year, Flags)] private static partial Regex Typo();
    private static readonly string[] FullMonths = ["января", "февраля", "апреля", "августа", "сентября", "октября", "ноября", "декабря",
        "january", "february", "april", "august", "september", "october", "november", "december"];
    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0]++;
            for (var j = 1; j <= b.Length; j++)
                (corner, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1)));
        }
        return row[^1];
    }

    private static (DateOnly?, DateProblem) Resolve(Match match, DateOnly today)
    {
        var g = match.Groups;
        if (g["typo"].Success) return (null, DateProblem.Missing);
        if (g["word"].Success)
        {
            var word = g["word"].Value.ToLowerInvariant();
            if (word is "сегодня" or "today") return (today, DateProblem.None);
            if (word is "завтра" or "tomorrow") return (today.AddDays(1), DateProblem.None);
            if (word is "послезавтра") return (today.AddDays(2), DateProblem.None);
            var ahead = (IndexOf(Weekdays, word) + 1 - (int)today.DayOfWeek + 7) % 7; // Monday = 1, Sunday = 7
            return (today.AddDays(ahead == 0 ? 7 : ahead), DateProblem.None);
        }
        var day = int.Parse(g["day"].Value, CultureInfo.InvariantCulture);
        if (!g["month"].Success && !g["m"].Success)
        {
            // «24-го»: the nearest such day.
            for (var i = 0; i < 3; i++)
            {
                var first = new DateOnly(today.Year, today.Month, 1).AddMonths(i);
                if (Make(first.Year, first.Month, day) is { } near && near >= today) return (near, DateProblem.None);
            }
            return (null, DateProblem.Invalid);
        }
        var month = g["month"].Success ? IndexOf(Months, g["month"].Value) + 1 : int.Parse(g["m"].Value, CultureInfo.InvariantCulture);
        if (g["year"].Success)
        {
            var year = int.Parse(g["year"].Value, CultureInfo.InvariantCulture);
            if (Make(year < 100 ? 2000 + year : year, month, day) is not { } exact) return (null, DateProblem.Invalid);
            return exact < today ? (null, DateProblem.Past) : exact > today.AddYears(1) ? (null, DateProblem.TooFar) : (exact, DateProblem.None);
        }
        var current = Make(today.Year, month, day);
        if (current >= today) return (current, DateProblem.None);
        // In December «15.01» is the next year; «20.12» said on the 24th is a mistake, not a queue for the next winter.
        if (Make(today.Year + 1, month, day) is { } next && next <= today.AddMonths(6)) return (next, DateProblem.None);
        return (null, current is null ? DateProblem.Invalid : DateProblem.Past);
    }
    private static DateOnly? Make(int year, int month, int day) =>
        year is >= 1 and <= 9998 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;

    private static string Cut(string text, Match match) => Clean(text[..match.Index] + " " + text[(match.Index + match.Length)..]);
    /// <summary>One line without separators left at the edges.</summary>
    public static string Clean(string text) => Spaces().Replace(text, " ").Trim(' ', ',', ';', ':', '.', '-', '–', '—');
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
}
