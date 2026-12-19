using Sidro.Core.Entities;

namespace Sidro.Core;

public sealed record PrivacyDecision(string AiAccess, string Why);

public sealed record PrivacyDefaults(
    string ManualDefault = AiAccessValues.Allow,
    string EmailDefault = AiAccessValues.Allow,
    string PdfDefault = AiAccessValues.Allow);

public static class PrivacyEvaluator
{
    public static PrivacyDecision Evaluate(
        bool explicitPrivate,
        string sourceType,
        string? senderEmail,
        string? subjectOrTitle,
        IReadOnlyList<PrivacyRuleEntity> rules,
        PrivacyDefaults? defaults = null)
    {
        // 1. Shift drop or !p -> deny
        if (explicitPrivate)
        {
            return new PrivacyDecision(AiAccessValues.Deny, "private_drop");
        }

        var normalizedEmail = (senderEmail ?? string.Empty).Trim().ToLowerInvariant();
        string? senderDomain = null;
        var atIdx = normalizedEmail.IndexOf('@');
        if (atIdx >= 0 && atIdx + 1 < normalizedEmail.Length)
        {
            senderDomain = normalizedEmail[(atIdx + 1)..];
        }
        var foldedTitle = TextFolding.FoldFull(subjectOrTitle);

        // 2. First matching privacy rule
        foreach (var rule in rules)
        {
            if (rule.IsDeleted || string.IsNullOrWhiteSpace(rule.Pattern))
                continue;

            var pattern = rule.Pattern.Trim();
            var matched = rule.MatchType switch
            {
                PrivacyMatchTypes.SenderEmail =>
                    !string.IsNullOrEmpty(normalizedEmail) &&
                    string.Equals(normalizedEmail, pattern.ToLowerInvariant(), StringComparison.Ordinal),

                PrivacyMatchTypes.SenderDomain =>
                    !string.IsNullOrEmpty(senderDomain) &&
                    (string.Equals(senderDomain, pattern.TrimStart('@').ToLowerInvariant(), StringComparison.Ordinal) ||
                     senderDomain.EndsWith("." + pattern.TrimStart('@').ToLowerInvariant(), StringComparison.Ordinal)),

                PrivacyMatchTypes.SubjectContains =>
                    !string.IsNullOrEmpty(foldedTitle) &&
                    foldedTitle.Contains(TextFolding.FoldFull(pattern), StringComparison.Ordinal),

                _ => false
            };

            if (matched)
            {
                var access = rule.AiAccess == AiAccessValues.Deny ? AiAccessValues.Deny : AiAccessValues.Allow;
                return new PrivacyDecision(access, $"rule:{rule.Id}");
            }
        }

        // 3. Default per source type
        var d = defaults ?? new PrivacyDefaults();
        var defaultAccess = sourceType switch
        {
            SourceTypes.Email => d.EmailDefault,
            SourceTypes.Pdf => d.PdfDefault,
            _ => d.ManualDefault
        };

        return new PrivacyDecision(
            defaultAccess == AiAccessValues.Deny ? AiAccessValues.Deny : AiAccessValues.Allow,
            "default");
    }
}
