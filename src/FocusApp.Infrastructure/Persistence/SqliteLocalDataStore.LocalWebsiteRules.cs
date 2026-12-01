using FocusApp.Core;

namespace FocusApp.Infrastructure.Persistence;

public sealed partial class SqliteLocalDataStore : ILocalWebsiteRuleStore
{
    public Task ReplaceLocalWebsiteRulesAsync(IReadOnlyCollection<LocalWebsiteRule> rules,
        CancellationToken cancellationToken = default)
    {
        ValidateWebsiteRules(rules);
        return ExecuteWriteAsync((connection, transaction) =>
            WriteWebsiteRulesAsync(connection, transaction, rules, cancellationToken), cancellationToken);
    }
}
