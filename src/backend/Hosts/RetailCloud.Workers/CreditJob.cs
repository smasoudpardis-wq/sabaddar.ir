using System.Globalization;
using Npgsql;
using RetailCloud.BuildingBlocks.Application;
using RetailCloud.BuildingBlocks.Domain;
using RetailCloud.BuildingBlocks.Infrastructure;
using RetailCloud.CustomerIdentity.Application;
using RetailCloud.Notifications.Application;
using RetailCloud.Receivables.Application;

namespace RetailCloud.Workers;

/// <summary>
/// Nightly upkeep of credit accounts (US-125), store by store, each in its own transaction: reminders about invoices that are near their due
/// date or late (CRD-007; operational consent checked, off until the store chooses days) and the automatic block of an account whose invoice
/// is too late (CRD-008; a manager lifts it with credit.account.manage). The composition lives in the host: the Receivables module does not know
/// Notifications or CustomerIdentity (R3).
/// </summary>
public sealed class CreditJob(IUnitOfWork unitOfWork, ICreditPolicies policies, ICreditUpkeep upkeep, INotifications notifications, IAuditLog audit, IConsentCheck? consent = null)
{
    public sealed record Result(int Reminders, int Blocked);

    public async Task<Result> RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> tenants = await unitOfWork.ExecuteWithoutTenantAsync<IReadOnlyList<Guid>>(null, async (s, ct) =>
        {
            await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)s).Command("SELECT * FROM core.list_tenant_ids()");
            await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<Guid>();
            while (await r.ReadAsync(ct)) list.Add(r.GetGuid(0));
            return list;
        }, cancellationToken);

        int reminders = 0, blocked = 0;
        foreach (Guid tenant in tenants)
        {
            (int r, int b) = await unitOfWork.ExecuteAsync(new FixedTenantContext(new TenantId(tenant)), (s, ct) => RunForTenantAsync(s, ct), cancellationToken);
            (reminders, blocked) = (reminders + r, blocked + b);
        }

        return new Result(reminders, blocked);
    }

    private async Task<(int Reminders, int Blocked)> RunForTenantAsync(IUnitOfWorkScope scope, CancellationToken ct)
    {
        CreditPolicy policy = await policies.GetAsync(scope, ct);
        if (policy == CreditPolicy.Off) return (0, 0);
        DateOnly today = await upkeep.TodayAsync(scope, ct);

        int blocked = 0;
        if (policy.AutoBlockDays is { } days)
        {
            IReadOnlyList<Guid> accounts = await upkeep.AutoBlockAsync(scope, today, days, ct);
            blocked = accounts.Count;
            foreach (Guid account in accounts)
            {
                await audit.WriteAsync(scope, new AuditEntry("credit.account.auto-suspended", "CreditAccount", account.ToString(), "CRD-008", new { days }), AuditActor.System, ct);
            }
        }

        int reminders = 0;
        if ((policy.RemindBeforeDays is not null || policy.RemindAfterDays is not null) && consent is not null)
        {
            string store = await StoreNameAsync(scope, ct);
            foreach (DueCharge due in await upkeep.DueForReminderAsync(scope, today, policy, ct))
            {
                string source = "DueReminder:" + due.Kind;
                if ((await notifications.ListBySourceAsync(scope, source, due.ChargeId, ct)).Count > 0) continue;   // once per invoice and kind
                if (await GlobalCustomerAsync(scope, due.TenantCustomerId, ct) is not { } customer) continue;
                if (!await consent.AllowsAsync(scope, customer, "DueReminder", "Sms", ct)) continue;   // DI-065 again when it is about to go out
                await notifications.EnqueueAsync(scope, new NotificationRequest("DueReminder", "Sms", "gc:" + customer.ToString("N", CultureInfo.InvariantCulture), "due-reminder", 1,
                    new Dictionary<string, string>
                    {
                        ["storeName"] = store,
                        ["amount"] = due.OpenAmount.ToString(CultureInfo.InvariantCulture),
                        ["dueDate"] = Jalali(due.DueDate),
                    }, source, due.ChargeId), ct);
                reminders++;
            }
        }

        return (reminders, blocked);
    }

    private static string Jalali(DateOnly date)
    {
        var calendar = new PersianCalendar();
        DateTime d = date.ToDateTime(TimeOnly.MinValue);
        return $"{calendar.GetYear(d):0000}/{calendar.GetMonth(d):00}/{calendar.GetDayOfMonth(d):00}";
    }

    private static async Task<string> StoreNameAsync(IUnitOfWorkScope scope, CancellationToken ct)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("SELECT legal_name FROM platform.tenant WHERE id = core.current_tenant()");
        return await cmd.ExecuteScalarAsync(ct) as string ?? "";
    }

    private static async Task<Guid?> GlobalCustomerAsync(IUnitOfWorkScope scope, Guid tenantCustomerId, CancellationToken ct)
    {
        await using NpgsqlCommand cmd = ((PostgresUnitOfWorkScope)scope).Command("SELECT global_customer_id FROM cid.tenant_customer_membership WHERE id = $1 AND status = 'Active'");
        cmd.Parameters.Add(new NpgsqlParameter { Value = tenantCustomerId });
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }
}
