using System.Text.RegularExpressions;

namespace Taslim.Api.AcademicWorkflow;

internal static partial class AcademicPlanSearchQueries
{
    // Only decompose an explicitly nested scope. A multiword place, an unrecognised
    // language or a list of countries remains exactly as supplied.
    [GeneratedRegex(@"^(.+?)\s+(?:region|province|district|state|county|prefecture|governorate|territory)\s+of\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex NestedPlace();

    internal static IReadOnlyList<string> Build(AcademicWorkflowRequest brief)
    {
        var topics = new AcademicSearchTopics(brief.Keywords, brief.GeographicScope);
        var phrases = topics.SubjectPhrases;
        var lead = phrases.FirstOrDefault() ?? string.Join(" ", topics.QuestionSubjectWords(brief.ResearchQuestion).Take(12));
        if (lead.Length == 0) lead = brief.ResearchQuestion.Trim();

        string? secondary = phrases.Count > 1 ? string.Join(" ", phrases.Skip(1).Take(2)) : null;
        if (secondary is not null)
        {
            // Words recurring in independently supplied phrases can bridge a field and
            // a process even when a regional catalog uses different full keyword phrases.
            var recurring = phrases.SelectMany(phrase => topics.SubjectWords(phrase).Distinct(StringComparer.OrdinalIgnoreCase))
                .GroupBy(word => word, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).Take(3).ToArray();
            if (recurring.Length >= 2 && !recurring.SequenceEqual(topics.SubjectWords(lead), StringComparer.OrdinalIgnoreCase))
            {
                secondary = string.Join(" ", recurring);
                // A detached trailing adjective names a process in a compact catalog search.
                // Keep the student's literal phrases (such as "regulatory affairs") intact.
                if (recurring[^1] == "regulatory" && !phrases.Contains(secondary, StringComparer.OrdinalIgnoreCase))
                {
                    recurring[^1] = "regulation";
                    secondary = string.Join(" ", recurring);
                }
            }
        }

        var scope = brief.GeographicScope?.Trim();
        var queries = new List<string>();
        if (!string.IsNullOrEmpty(scope))
        {
            var nested = NestedPlace().Match(scope);
            var locality = nested.Success ? nested.Groups[1].Value : scope;
            Add(lead + " " + locality);
            if (secondary is not null || nested.Success)
            {
                var broaderScope = nested.Success ? nested.Groups[2].Value : scope;
                Add((secondary ?? lead) + " " + broaderScope);
            }
        }
        Add(lead);
        if (string.IsNullOrEmpty(scope) && secondary is not null) Add(secondary);
        return queries;

        void Add(string text)
        {
            var query = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (query.Length > 500)
            {
                var cut = query.LastIndexOf(' ', 499);
                query = query[..(cut > 0 ? cut : char.IsHighSurrogate(query[499]) ? 499 : 500)];
            }
            if (query.Length != 0 && !queries.Contains(query, StringComparer.OrdinalIgnoreCase)) queries.Add(query);
        }
    }
}
