using RetailCloud.BuildingBlocks.Application;
using RetailCloud.CustomerIdentity.Application;
using RetailCloud.Notifications.Application;

namespace RetailCloud.Workers;

/// <summary>
/// US-144 / DI-064: a notification names its recipient as <c>gc:&lt;globalCustomerId&gt;</c>; only when the SMS is sent is the number read from the
/// verified contact (decrypted in memory, never logged or stored). Any other reference has no address.
/// </summary>
public sealed class GlobalCustomerResolver(IUnitOfWork unitOfWork, ICustomerLinks links) : IRecipientAddressResolver
{
    public async Task<string?> ResolveAsync(Guid tenantId, string recipientRef, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recipientRef);
        if (!recipientRef.StartsWith("gc:", StringComparison.Ordinal) || !Guid.TryParseExact(recipientRef[3..], "N", out Guid customer))
        {
            return null;
        }

        return await unitOfWork.ExecuteWithoutTenantAsync(null, (s, c) => links.PhoneOfAsync(s, customer, c), cancellationToken);
    }
}
