namespace Taslim.Api.Finance;

internal static class ProviderBillInputs
{
    public static string Reference(string? input, string field, int maxLength)
    {
        var value = input?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl))
            throw new FinanceWorkflowException(400, "bill_invalid_reference", $"Enter a valid {field} (up to {maxLength} characters).");
        return value;
    }

    public static void Period(DateOnly start, DateOnly end)
    {
        if (start == default || end < start || end.DayNumber - start.DayNumber >= 366
            || end > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new FinanceWorkflowException(400, "bill_invalid_period", "Choose up to 366 inclusive UTC dates through today.");
    }

    public static async Task<(string Provider, string AccountKey)> ScopeAsync(
        ProviderBillUsageService usage, string? provider, string? accountKey, CancellationToken ct)
    {
        var key = Reference(provider, "provider", 80).ToLowerInvariant();
        var account = Reference(accountKey, "account", 160);
        var scope = (await usage.ListScopesAsync(ct)).FirstOrDefault(x => x.Provider == key && x.AccountKey == account);
        if (scope is null)
            throw new FinanceWorkflowException(400, "bill_unknown_scope", "Select an available provider billing account.");
        return (scope.Provider, scope.AccountKey);
    }
}
