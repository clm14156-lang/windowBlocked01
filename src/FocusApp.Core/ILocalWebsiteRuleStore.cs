namespace FocusApp.Core;

// Guest rules are durable local configuration, not pending cloud edits.
public interface ILocalWebsiteRuleStore
{
    Task ReplaceLocalWebsiteRulesAsync(IReadOnlyCollection<LocalWebsiteRule> rules,
        CancellationToken cancellationToken = default);
}
