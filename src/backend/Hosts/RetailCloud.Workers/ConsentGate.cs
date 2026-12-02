using RetailCloud.BuildingBlocks.Application;
using RetailCloud.CustomerIdentity.Application;
using RetailCloud.Notifications.Application;

namespace RetailCloud.Workers;

/// <summary>
/// DI-065: a notification to <c>gc:&lt;globalCustomerId&gt;</c> goes out only if that customer's consent in this store allows it at the moment of sending.
/// A reference of another kind (a store's own staff, a test reference) is not a customer: no consent applies.
/// </summary>
public sealed class ConsentGate(IConsentCheck check) : IConsentGate
{
    public Task<bool> AllowsAsync(IUnitOfWorkScope tenantScope, string recipientRef, string purpose, string channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recipientRef);
        return recipientRef.StartsWith("gc:", StringComparison.Ordinal) && Guid.TryParseExact(recipientRef[3..], "N", out Guid customer)
            ? check.AllowsAsync(tenantScope, customer, purpose, channel, cancellationToken)
            : Task.FromResult(true);
    }
}
