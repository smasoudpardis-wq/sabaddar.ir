using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.CustomerIdentity.Application;
using RetailCloud.Receivables.Application;

namespace RetailCloud.Workers;

/// <summary>
/// US-147 / NFR-PRIV-003: erases the customers whose 30 days are over. Per request, each step in its own transaction so a stopped run is simply run again:
/// first nothing may be owed to any store (otherwise the request is Blocked with the reason and the customer keeps their identity), then every membership
/// ends in its store (consents withdrawn, audit written) and last the identity is anonymised. The stores' invoices stay: they hold only the membership id (BR-087).
/// The composition lives in the host: CustomerIdentity does not know Receivables (R3).
/// </summary>
public sealed class ErasureJob(IUnitOfWork unitOfWork, ICustomerErasures erasures, IMemberships memberships, ICreditLedger credit, IAuditLog audit, TimeProvider clock)
{
    public sealed record Result(int Erased, int Blocked);

    public async Task<Result> RunAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        IReadOnlyList<(Guid RequestId, Guid CustomerId)> due = await unitOfWork.ExecuteWithoutTenantAsync(null, (s, ct) => erasures.DueAsync(s, now, 100, ct), cancellationToken);
        int erased = 0, blocked = 0;
        foreach ((Guid requestId, Guid customerId) in due)
        {
            IReadOnlyList<(Guid TenantId, Guid MembershipId)> stores = await unitOfWork.ExecuteWithoutTenantAsync(null, (s, ct) => erasures.MembershipsOfAsync(s, customerId, ct), cancellationToken);
            bool owes = false;
            foreach ((Guid tenant, Guid membership) in stores)
            {
                if (await unitOfWork.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), (s, ct) => credit.OwedAsync(s, membership, ct), cancellationToken) > 0)
                {
                    owes = true;
                    break;
                }
            }

            if (owes)
            {
                await unitOfWork.ExecuteWithoutTenantAsync(null, async (s, ct) =>
                {
                    await erasures.BlockAsync(s, requestId, "outstanding-credit", now, ct);
                    return 0;
                }, cancellationToken);
                blocked++;
                continue;
            }

            foreach ((Guid tenant, Guid membership) in stores)
            {
                await unitOfWork.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), async (s, ct) =>
                {
                    if (await memberships.LeaveAsync(s, membership, customerId, now, ct))
                    {
                        await audit.WriteAsync(s, new AuditEntry("customer.erased", "Membership", membership.ToString(), "NFR-PRIV-003"), new AuditActor(null, "System", [], null, null, null), ct);
                    }

                    return 0;
                }, cancellationToken);
            }

            await unitOfWork.ExecuteWithoutTenantAsync(null, async (s, ct) =>
            {
                await erasures.FinishAsync(s, requestId, customerId, now, ct);
                return 0;
            }, cancellationToken);
            erased++;
        }

        return new Result(erased, blocked);
    }
}
